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
    public const int DefaultReleaseGraceMs = 500;

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    private IntPtr _hook;
    private HookProc? _callback;
    private volatile bool _ownsF5;
    private volatile bool _disposed;
    private long _holdStartedTick;
    private long _releaseDeadlineTick;
    private volatile ushort[] _requiredModifiers = [];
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
        if (_disposed) return false;
        if (Volatile.Read(ref _hook) != IntPtr.Zero) return true;
        _callback = OnKeyboard;
        IntPtr hook = SetWindowsHookExW(13, _callback, GetModuleHandleW(null), 0);
        if (hook == IntPtr.Zero)
        {
            KodaLog.Warn("VoiceKeyGuard", "Failed to install low-level keyboard hook");
            return false;
        }
        if (Interlocked.CompareExchange(ref _hook, hook, IntPtr.Zero) != IntPtr.Zero)
        {
            UnhookWindowsHookEx(hook);
        }
        return true;
    }

    public void BeginShortcutHold(string shortcut, bool isHoldToTalk)
    {
        if (_disposed) return;
        _ownsF5 = false;
        Volatile.Write(ref _releaseDeadlineTick, 0);
        if (Win32InputSender.TryParseShortcut(shortcut, out var mods, out ushort key) && key == Win32InputSender.VK_F5)
        {
            _requiredModifiers = mods.ToArray();
            Volatile.Write(ref _allowedUsbDowns, 1);
            Volatile.Write(ref _allowedUsbUps, isHoldToTalk ? 0 : 1);
            Volatile.Write(ref _holdStartedTick, Environment.TickCount64);
            _ownsF5 = true;
        }
        else
        {
            _requiredModifiers = [];
            Volatile.Write(ref _allowedUsbDowns, 0);
            Volatile.Write(ref _allowedUsbUps, 0);
            Volatile.Write(ref _holdStartedTick, Environment.TickCount64);
        }
    }

    /// <summary>
    /// Grants one outgoing USB/IP F5 KeyUp token before releasing a HoldToTalk F5 dictation shortcut.
    /// </summary>
    public void PrepareHoldRelease()
    {
        if (_disposed || !_ownsF5) return;
        Volatile.Write(ref _releaseDeadlineTick, 0);
        Interlocked.Increment(ref _allowedUsbUps);
    }

    /// <summary>
    /// Keeps any remaining synthetic USB/IP F5 tokens alive for a short delivery grace window
    /// after SendClick/Release returns, then clears ownership once consumed or expired.
    /// </summary>
    public void CompleteShortcutRelease(int graceMs = DefaultReleaseGraceMs) =>
        CompleteShortcutReleaseAt(Environment.TickCount64, graceMs);

    internal void CompleteShortcutReleaseAt(long nowTick, int graceMs = DefaultReleaseGraceMs)
    {
        if (_disposed || !_ownsF5) return;
        if (Volatile.Read(ref _allowedUsbDowns) <= 0 && Volatile.Read(ref _allowedUsbUps) <= 0)
        {
            EndShortcutHold();
            return;
        }

        long deadline = nowTick + Math.Max(0, graceMs);
        Volatile.Write(ref _releaseDeadlineTick, deadline == 0 ? 1 : deadline);
    }

    public void EndShortcutHold()
    {
        _ownsF5 = false;
        _requiredModifiers = [];
        Volatile.Write(ref _allowedUsbDowns, 0);
        Volatile.Write(ref _allowedUsbUps, 0);
        Volatile.Write(ref _releaseDeadlineTick, 0);
    }

    private static bool TryConsumeToken(ref int counter)
    {
        while (true)
        {
            int current = Volatile.Read(ref counter);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref counter, current - 1, current) == current) return true;
        }
    }

    private bool AreRequiredModifiersDown(Func<ushort, bool> isKeyDown)
    {
        var mods = _requiredModifiers;
        for (int i = 0; i < mods.Length; i++)
        {
            if (!isKeyDown(mods[i])) return false;
        }
        return true;
    }

    internal bool ShouldBlockF5(bool isUp, bool isInjected, long nowTick, Func<ushort, bool>? isModifierDown = null)
    {
        if (isInjected) return false;

        if (_ownsF5)
        {
            long deadline = Volatile.Read(ref _releaseDeadlineTick);
            long heldMs = nowTick - Volatile.Read(ref _holdStartedTick);

            if (deadline != 0 && nowTick > deadline)
            {
                EndShortcutHold();
            }
            else if (deadline == 0 && heldMs > StaleHoldTimeoutMs && !isVoiceActive())
            {
                EndShortcutHold();
            }
            else
            {
                // Expire any stale unconsumed KeyDown token after StaleHoldTimeoutMs without
                // revoking _ownsF5 while voice is still active (supports 10-min / unlimited holds).
                if (deadline == 0 && heldMs > StaleHoldTimeoutMs)
                {
                    Volatile.Write(ref _allowedUsbDowns, 0);
                }

                if (isUp)
                {
                    if (TryConsumeToken(ref _allowedUsbUps))
                    {
                        if (deadline != 0 &&
                            Volatile.Read(ref _allowedUsbDowns) <= 0 &&
                            Volatile.Read(ref _allowedUsbUps) <= 0)
                        {
                            EndShortcutHold();
                        }
                        return false;
                    }
                }
                else if (Volatile.Read(ref _allowedUsbDowns) > 0 &&
                         AreRequiredModifiersDown(isModifierDown ?? Win32InputSender.IsKeyPhysicallyDown) &&
                         TryConsumeToken(ref _allowedUsbDowns))
                {
                    if (deadline != 0 &&
                        Volatile.Read(ref _allowedUsbDowns) <= 0 &&
                        Volatile.Read(ref _allowedUsbUps) <= 0)
                    {
                        EndShortcutHold();
                    }
                    return false;
                }
                return true;
            }
        }

        return isVoiceActive();
    }

    private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
    {
        IntPtr hook = Volatile.Read(ref _hook);
        try
        {
            if (code >= 0)
            {
                int vk = Marshal.ReadInt32(data);
                if (vk == Win32InputSender.VK_F5)
                {
                    uint flags = (uint)Marshal.ReadInt32(data, 8);
                    bool isInjected = (flags & 0x10) != 0;
                    bool isUp = message.ToInt64() is 0x101 or 0x105;
                    if (ShouldBlockF5(isUp, isInjected, Environment.TickCount64))
                    {
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch { }

        return CallNextHookEx(hook, code, message, data);
    }

    private void CleanupHook()
    {
        IntPtr hook = Interlocked.Exchange(ref _hook, IntPtr.Zero);
        if (hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(hook);
        }
    }

    ~VoiceKeyGuard() => CleanupHook();

    public void Dispose()
    {
        _disposed = true;
        EndShortcutHold();
        CleanupHook();
        GC.KeepAlive(_callback);
        GC.SuppressFinalize(this);
    }
}
