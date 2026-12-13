using System.Diagnostics;
using HIDMaestro;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Windows.Timing;

namespace Koda.Windows.Input;

/// <summary>
/// Hardware-level virtual USB keyboard via HIDMaestro USB/IP driver, with transparent
/// Win32 SendInput fallback if the USB/IP driver is unavailable.
/// </summary>
public sealed class UsbKeyboardInjector : IKeyInjector
{
    private const string ProfileId = "koda-usb-keyboard";
    private readonly object _sync = new();
    private HMContext? _context;
    private HMController? _keyboard;
    private bool _usbHeld;
    private string? _fallbackHeldShortcut;
    private bool _usbAvailable;
    private bool _disposed;

    public bool IsUsbBackendActive
    {
        get { lock (_sync) return _usbAvailable && _keyboard != null; }
    }

    public bool WarmUp()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (_keyboard != null) return true;

            var sw = Stopwatch.StartNew();
            try
            {
                EnsureKeyboardLocked();
                _usbAvailable = true;
                KodaLog.Info("UsbKeyboard", $"USB/IP virtual keyboard ready in {sw.ElapsedMilliseconds}ms");
                return true;
            }
            catch (Exception ex)
            {
                _usbAvailable = false;
                KodaLog.Warn("UsbKeyboard", $"USB/IP unavailable ({sw.ElapsedMilliseconds}ms), falling back to SendInput: {ex.Message}");
                ResetControllerLocked();
                return false;
            }
        }
    }

    public bool SendDown(string shortcut)
    {
        bool canUsb = TryEncodeUsbShortcut(shortcut, out byte modifiers, out byte key);

        lock (_sync)
        {
            if (_disposed) return false;
            ReleaseFallbackLocked();

            if (canUsb)
            {
                try
                {
                    EnsureKeyboardLocked();
                    _usbAvailable = true;
                    HMKey[] keys = key == 0 ? [] : [(HMKey)key];
                    _keyboard!.SubmitKeyboard((HMKeyModifiers)modifiers, keys);
                    _usbHeld = true;
                    return true;
                }
                catch (Exception ex)
                {
                    KodaLog.Warn("UsbKeyboard", $"USB/IP SendDown failed, using SendInput fallback: {ex.Message}");
                    ResetControllerLocked();
                    _usbAvailable = false;
                }
            }

            ReleaseUsbLocked();
            if (Win32InputSender.SendShortcutDown(shortcut))
            {
                _fallbackHeldShortcut = shortcut;
                return true;
            }
            return false;
        }
    }

    public bool Release()
    {
        lock (_sync)
        {
            ReleaseFallbackLocked();
            ReleaseUsbLocked();
        }
        return true;
    }

    public bool SendClick(string shortcut)
    {
        if (!SendDown(shortcut)) return false;
        HighResolutionDelay.Sleep(30);
        return Release();
    }

    private void ReleaseFallbackLocked()
    {
        if (_fallbackHeldShortcut != null)
        {
            string toRelease = _fallbackHeldShortcut;
            _fallbackHeldShortcut = null;
            Win32InputSender.SendShortcutUp(toRelease);
        }
    }

    private void ReleaseUsbLocked()
    {
        if (_usbHeld && _keyboard != null)
        {
            try
            {
                _keyboard.SubmitKeyboard(HMKeyModifiers.None, []);
                _usbHeld = false;
            }
            catch (Exception ex)
            {
                KodaLog.Warn("UsbKeyboard", $"USB/IP Release failed: {ex.Message}");
                ResetControllerLocked();
                _usbAvailable = false;
            }
        }
    }

    private void EnsureKeyboardLocked()
    {
        if (_keyboard != null) return;

        _context = new HMContext(HMBackend.Usbip);
        string dir = Directory.CreateTempSubdirectory("koda-usb-kbd-").FullName;
        string path = Path.Combine(dir, "keyboard.json");
        try
        {
            File.WriteAllText(path, """
                {
                  "id": "koda-usb-keyboard",
                  "name": "Koda Virtual Keyboard",
                  "vendor": "Koda",
                  "vid": "0xFFFF",
                  "pid": "0x0002",
                  "productString": "Koda Virtual Keyboard",
                  "manufacturerString": "Koda",
                  "type": "keyboard",
                  "connection": "usb",
                  "backend": "usbip",
                  "descriptor": "05010906a101050719e029e7150025019508750181029501750881010507190029ff150026ff00950675088100050819012905950575019102950175039101c0"
                }
                """);
            _context.LoadProfilesFromDirectory(dir);
            var profile = _context.GetProfile(ProfileId)
                ?? throw new InvalidOperationException("Failed to load Koda USB keyboard profile.");
            _keyboard = _context.CreateController(profile, ProfileId, HMBackend.Usbip);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    internal static bool TryEncodeUsbShortcut(string shortcut, out byte modifiers, out byte key)
    {
        modifiers = 0;
        key = 0;
        if (!Win32InputSender.TryParseShortcut(shortcut, out var vMods, out ushort vKey))
            return false;

        foreach (ushort mod in vMods)
        {
            modifiers |= (byte)(mod switch
            {
                0xA2 => 0x01,
                0xA0 => 0x02,
                0xA4 => 0x04,
                0x5B => 0x08,
                0xA3 => 0x10,
                0xA1 => 0x20,
                0xA5 => 0x40,
                0x5C => 0x80,
                _ => 0
            });
        }

        key = vKey switch
        {
            >= 'A' and <= 'Z' => (byte)(0x04 + vKey - 'A'),
            >= '1' and <= '9' => (byte)(0x1E + vKey - '1'),
            '0' => 0x27,
            >= 0x70 and <= 0x7B => (byte)(0x3A + vKey - 0x70),
            >= 0x7C and <= 0x87 => (byte)(0x68 + vKey - 0x7C),
            0x0D => 0x28, 0x1B => 0x29, 0x08 => 0x2A, 0x09 => 0x2B, 0x20 => 0x2C,
            0xBD => 0x2D, 0xBB => 0x2E, 0xDB => 0x2F, 0xDD => 0x30, 0xDC => 0x31,
            0xBA => 0x33, 0xDE => 0x34, 0xC0 => 0x35, 0xBC => 0x36, 0xBE => 0x37, 0xBF => 0x38,
            0x14 => 0x39, // CapsLock
            0x2C => 0x46, // PrintScreen
            0x91 => 0x47, // ScrollLock
            0x13 => 0x48, // Pause
            0x2D => 0x49, 0x24 => 0x4A, 0x21 => 0x4B, 0x2E => 0x4C, 0x23 => 0x4D, 0x22 => 0x4E,
            0x27 => 0x4F, 0x25 => 0x50, 0x28 => 0x51, 0x26 => 0x52,
            0x90 => 0x53, // NumLock
            0x6F => 0x54, // NumPad /
            0x6A => 0x55, // NumPad *
            0x6D => 0x56, // NumPad -
            0x6B => 0x57, // NumPad +
            >= 0x61 and <= 0x69 => (byte)(0x59 + vKey - 0x61), // NumPad 1..9
            0x60 => 0x62, // NumPad 0
            0x6E => 0x63, // NumPad .
            0x5D => 0x65,
            _ => 0
        };
        return vKey == 0 ? modifiers != 0 : key != 0;
    }

    private void ResetControllerLocked()
    {
        var kbd = _keyboard;
        var ctx = _context;
        _keyboard = null;
        _context = null;
        try
        {
            if (_usbHeld) kbd?.SubmitKeyboard(HMKeyModifiers.None, []);
            kbd?.Dispose();
        }
        catch { }
        finally
        {
            _usbHeld = false;
            ctx?.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            ReleaseFallbackLocked();
            ResetControllerLocked();
        }
    }
}
