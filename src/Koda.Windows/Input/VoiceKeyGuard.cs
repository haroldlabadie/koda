using System.Runtime.InteropServices;
using Koda.Core.Diagnostics;

namespace Koda.Windows.Input;

/// <summary>
/// Suppresses G9N9N physical Assistant-button F5 bleed during active voice sessions while
/// letting synthetic dictation shortcuts that intentionally use F5 pass through cleanly.
/// </summary>
public sealed class VoiceKeyGuard(Func<bool> isVoiceActive) : IDisposable
{
    private const long StaleHoldTimeoutMs = 5_000;
    private const long HardHoldCapMs = 310_000;

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    private IntPtr _hook;
    private HookProc? _callback;
    private volatile bool _ownsF5;
    private long _holdStartedTick;
    private ushort[] _requiredModifiers = [];
    private int _allowedUsbDowns;
    private int _allowedUsbUps;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int id, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? module);

    public bool Install()
    {
        if (_hook != IntPtr.Zero) return true;
        _callback = OnKeyboard;
        _hook = SetWindowsHookExW(13, _callback, GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero)
            KodaLog.Warn("VoiceKeyGuard", "Failed to install low-level keyboard hook");
        return _hook != IntPtr.Zero;
    }

    public void BeginShortcutHold(string shortcut, bool isHoldToTalk)
    {
        if (Win32InputSender.TryParseShortcut(shortcut, out var mods, out ushort key) && key == Win32InputSender.VK_F5)
        {
            _requiredModifiers = mods.ToArray();
            Volatile.Write(ref _allowedUsbDowns, 1);
            Volatile.Write(ref _allowedUsbUps, isHoldToTalk ? 0 : 1);
            _ownsF5 = true;
        }
        else
        {
            _requiredModifiers = [];
            Volatile.Write(ref _allowedUsbDowns, 0);
            Volatile.Write(ref _allowedUsbUps, 0);
            _ownsF5 = false;
        }
        Volatile.Write(ref _holdStartedTick, Environment.TickCount64);
    }

    public void EndShortcutHold()
    {
        _ownsF5 = false;
        _requiredModifiers = [];
        Volatile.Write(ref _allowedUsbDowns, 0);
        Volatile.Write(ref _allowedUsbUps, 0);
    }

    private bool AreRequiredModifiersDown()
    {
        var mods = _requiredModifiers;
        for (int i = 0; i < mods.Length; i++)
        {
            if (!Win32InputSender.IsKeyPhysicallyDown(mods[i])) return false;
        }
        return true;
    }

    private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
    {
        try
        {
            if (code >= 0)
            {
                int vk = Marshal.ReadInt32(data);
                if (vk == Win32InputSender.VK_F5)
                {
                    uint flags = (uint)Marshal.ReadInt32(data, 8);
                    if ((flags & 0x10) == 0) // non-injected (hardware or USB/IP)
                    {
                        if (_ownsF5)
                        {
                            long heldMs = Environment.TickCount64 - Volatile.Read(ref _holdStartedTick);
                            if ((heldMs > HardHoldCapMs && !isVoiceActive()) || (heldMs > StaleHoldTimeoutMs && !isVoiceActive()))
                            {
                                _ownsF5 = false;
                            }
                            else
                            {
                                bool isUp = message.ToInt64() is 0x101 or 0x105;
                                if (isUp)
                                {
                                    if (Interlocked.Decrement(ref _allowedUsbUps) >= 0)
                                        return CallNextHookEx(_hook, code, message, data);
                                    Interlocked.Increment(ref _allowedUsbUps);
                                }
                                else if (Volatile.Read(ref _allowedUsbDowns) > 0 &&
                                         AreRequiredModifiersDown() &&
                                         Interlocked.Decrement(ref _allowedUsbDowns) >= 0)
                                {
                                    return CallNextHookEx(_hook, code, message, data);
                                }
                                return (IntPtr)1;
                            }
                        }

                        if (isVoiceActive())
                        {
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }
        catch { }

        return CallNextHookEx(_hook, code, message, data);
    }

    public void Dispose()
    {
        EndShortcutHold();
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        GC.KeepAlive(_callback);
        GC.SuppressFinalize(this);
    }
}
