using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Koda.Windows.Input;

public static class Win32InputSender
{
    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const int WHEEL_DELTA = 120;
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;

    public const ushort VK_LCONTROL = 0xA2;
    public const ushort VK_RCONTROL = 0xA3;
    public const ushort VK_LSHIFT = 0xA0;
    public const ushort VK_RSHIFT = 0xA1;
    public const ushort VK_LMENU = 0xA4;
    public const ushort VK_RMENU = 0xA5;
    public const ushort VK_LWIN = 0x5B;
    public const ushort VK_RWIN = 0x5C;
    public const ushort VK_BACK = 0x08;
    public const ushort VK_TAB = 0x09;
    public const ushort VK_RETURN = 0x0D;
    public const ushort VK_PAUSE = 0x13;
    public const ushort VK_CAPITAL = 0x14;
    public const ushort VK_ESCAPE = 0x1B;
    public const ushort VK_SPACE = 0x20;
    public const ushort VK_PRIOR = 0x21;
    public const ushort VK_NEXT = 0x22;
    public const ushort VK_END = 0x23;
    public const ushort VK_HOME = 0x24;
    public const ushort VK_LEFT = 0x25;
    public const ushort VK_UP = 0x26;
    public const ushort VK_RIGHT = 0x27;
    public const ushort VK_DOWN = 0x28;
    public const ushort VK_SNAPSHOT = 0x2C;
    public const ushort VK_INSERT = 0x2D;
    public const ushort VK_DELETE = 0x2E;
    public const ushort VK_APPS = 0x5D;
    public const ushort VK_NUMPAD0 = 0x60;
    public const ushort VK_MULTIPLY = 0x6A;
    public const ushort VK_ADD = 0x6B;
    public const ushort VK_SUBTRACT = 0x6D;
    public const ushort VK_DECIMAL = 0x6E;
    public const ushort VK_DIVIDE = 0x6F;
    public const ushort VK_F1 = 0x70;
    public const ushort VK_F5 = 0x74;
    public const ushort VK_NUMLOCK = 0x90;
    public const ushort VK_SCROLL = 0x91;
    public const ushort VK_VOLUME_MUTE = 0xAD;
    public const ushort VK_VOLUME_DOWN = 0xAE;
    public const ushort VK_VOLUME_UP = 0xAF;
    public const ushort VK_MEDIA_NEXT_TRACK = 0xB0;
    public const ushort VK_MEDIA_PREV_TRACK = 0xB1;
    public const ushort VK_MEDIA_PLAY_PAUSE = 0xB3;

    public static readonly UIntPtr SyntheticMarker = new(0x4B4F4441); // "KODA"
    private static readonly ConcurrentDictionary<ushort, byte> HeldKeys = new();

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint window, int command);

    public static bool IsKeyPhysicallyDown(ushort vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public static bool IsExtendedKey(ushort vk) => vk is
        VK_LWIN or VK_RWIN or VK_APPS or VK_RCONTROL or VK_RMENU or
        VK_LEFT or VK_UP or VK_RIGHT or VK_DOWN or
        VK_PRIOR or VK_NEXT or VK_END or VK_HOME or VK_INSERT or VK_DELETE or
        VK_SNAPSHOT or VK_DIVIDE or VK_NUMLOCK or
        VK_VOLUME_MUTE or VK_VOLUME_DOWN or VK_VOLUME_UP or
        VK_MEDIA_NEXT_TRACK or VK_MEDIA_PREV_TRACK or VK_MEDIA_PLAY_PAUSE;

    public static INPUT CreateKeyInput(ushort vk, bool isKeyUp)
    {
        uint flags = isKeyUp ? KEYEVENTF_KEYUP : 0;
        if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)(MapVirtualKeyW(vk, 0) & 0xFF);
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = flags,
                    dwExtraInfo = SyntheticMarker
                }
            }
        };
    }

    public static bool SendKey(ushort vk, bool isKeyUp)
    {
        var inputs = new[] { CreateKeyInput(vk, isKeyUp) };
        uint sent = SendInput(1, inputs, Marshal.SizeOf<INPUT>());
        if (sent == 1 && vk != 0)
        {
            if (isKeyUp) HeldKeys.TryRemove(vk, out _);
            else HeldKeys.TryAdd(vk, 0);
        }
        return sent == 1;
    }

    public static bool SendKeyTap(ushort vk)
    {
        var inputs = new[] { CreateKeyInput(vk, false), CreateKeyInput(vk, true) };
        uint sent = SendInput(2, inputs, Marshal.SizeOf<INPUT>());
        if (sent == 1) SendKey(vk, true);
        return sent == 2;
    }

    private static void RollbackPartialKeyDowns(INPUT[] inputs, uint sent)
    {
        if (sent == 0 || sent >= inputs.Length) return;
        var pressed = new List<ushort>();
        for (int i = 0; i < sent; i++)
        {
            if (inputs[i].type != INPUT_KEYBOARD) continue;
            var ki = inputs[i].u.ki;
            if ((ki.dwFlags & KEYEVENTF_UNICODE) != 0 || ki.wVk == 0) continue;
            if ((ki.dwFlags & KEYEVENTF_KEYUP) != 0)
            {
                int idx = pressed.LastIndexOf(ki.wVk);
                if (idx >= 0) pressed.RemoveAt(idx);
            }
            else
            {
                pressed.Add(ki.wVk);
            }
        }
        if (pressed.Count == 0) return;

        var release = new INPUT[pressed.Count];
        for (int i = 0; i < pressed.Count; i++)
        {
            release[i] = CreateKeyInput(pressed[pressed.Count - 1 - i], true);
        }
        uint released = SendInput((uint)release.Length, release, Marshal.SizeOf<INPUT>());
        for (int i = (int)released; i < release.Length; i++)
        {
            HeldKeys.TryAdd(release[i].u.ki.wVk, 0);
        }
    }

    public static bool SendModifiedTap(ushort modifierVk, ushort keyVk)
    {
        var inputs = new[]
        {
            CreateKeyInput(modifierVk, false),
            CreateKeyInput(keyVk, false),
            CreateKeyInput(keyVk, true),
            CreateKeyInput(modifierVk, true)
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent == inputs.Length) return true;
        RollbackPartialKeyDowns(inputs, sent);
        return false;
    }

    public static bool TryParseShortcut(string shortcut, out List<ushort> modifiers, out ushort mainKey)
    {
        modifiers = [];
        mainKey = 0;
        if (string.IsNullOrWhiteSpace(shortcut)) return false;

        string[] parts = shortcut.Split('+', StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (part.Length == 0) return false;
            string upper = part.ToUpperInvariant();
            ushort mod = upper switch
            {
                "CTRL" or "CONTROL" or "LCTRL" or "LEFTCTRL" or "LEFTCONTROL" => VK_LCONTROL,
                "RCTRL" or "RIGHTCTRL" or "RIGHTCONTROL" => VK_RCONTROL,
                "SHIFT" or "LSHIFT" or "LEFTSHIFT" => VK_LSHIFT,
                "RSHIFT" or "RIGHTSHIFT" => VK_RSHIFT,
                "ALT" or "LALT" or "LEFTALT" => VK_LMENU,
                "RALT" or "RIGHTALT" => VK_RMENU,
                "WIN" or "WINDOWS" or "LWIN" or "LEFTWIN" => VK_LWIN,
                "RWIN" or "RIGHTWIN" => VK_RWIN,
                _ => 0
            };
            if (mod != 0)
            {
                if (!modifiers.Contains(mod)) modifiers.Add(mod);
                continue;
            }
            {
                ushort key = upper switch
                {
                    "ENTER" or "RETURN" => VK_RETURN,
                    "ESC" or "ESCAPE" => VK_ESCAPE,
                    "TAB" => VK_TAB,
                    "SPACE" => VK_SPACE,
                    "BACK" or "BACKSPACE" => VK_BACK,
                    "DEL" or "DELETE" => VK_DELETE,
                    "UP" => VK_UP,
                    "DOWN" => VK_DOWN,
                    "LEFT" => VK_LEFT,
                    "RIGHT" => VK_RIGHT,
                    "HOME" => VK_HOME,
                    "END" => VK_END,
                    "PAGEUP" or "PGUP" => VK_PRIOR,
                    "PAGEDOWN" or "PGDN" => VK_NEXT,
                    "INSERT" or "INS" => VK_INSERT,
                    "APPS" or "MENU" => VK_APPS,
                    "CAPSLOCK" or "CAPS" or "CAPITAL" => VK_CAPITAL,
                    "PRINTSCREEN" or "PRTSC" or "SNAPSHOT" => VK_SNAPSHOT,
                    "SCROLLLOCK" or "SCROLL" => VK_SCROLL,
                    "PAUSE" => VK_PAUSE,
                    "NUMLOCK" => VK_NUMLOCK,
                    "NUMPADMULTIPLY" or "MULTIPLY" => VK_MULTIPLY,
                    "NUMPADADD" or "ADD" => VK_ADD,
                    "NUMPADSUBTRACT" or "SUBTRACT" => VK_SUBTRACT,
                    "NUMPADDECIMAL" or "DECIMAL" => VK_DECIMAL,
                    "NUMPADDIVIDE" or "DIVIDE" => VK_DIVIDE,
                    "," or "COMMA" or "OEMCOMMA" => 0xBC,
                    "." or "PERIOD" or "OEMPERIOD" => 0xBE,
                    "/" or "SLASH" or "OEM2" or "OEMQUESTION" => 0xBF,
                    "[" or "OEM4" or "OEMOPENBRACKETS" => 0xDB,
                    "]" or "OEM6" or "OEMCLOSEBRACKETS" => 0xDD,
                    ";" or "SEMICOLON" or "OEM1" or "OEMSEMICOLON" => 0xBA,
                    "'" or "APOSTROPHE" or "OEM7" or "OEMQUOTES" => 0xDE,
                    "-" or "MINUS" or "OEMMINUS" => 0xBD,
                    "=" or "EQUALS" or "PLUS" or "OEMPLUS" => 0xBB,
                    "\\" or "BACKSLASH" or "OEM5" or "OEMPIPE" => 0xDC,
                    "`" or "GRAVE" or "TILDE" or "OEM3" or "OEMTILDE" => 0xC0,
                    _ when upper.StartsWith("NUMPAD", StringComparison.Ordinal) && upper.Length == 7 && upper[6] is >= '0' and <= '9' => (ushort)(VK_NUMPAD0 + (upper[6] - '0')),
                    _ when upper.StartsWith('F') && int.TryParse(upper[1..], out int f) && f is >= 1 and <= 24 => (ushort)(VK_F1 + f - 1),
                    _ when upper.Length == 1 && upper[0] is (>= 'A' and <= 'Z') or (>= '0' and <= '9') => upper[0],
                    _ => 0
                };
                if (key == 0 || mainKey != 0) return false;
                mainKey = key;
            }
        }

        return mainKey != 0 || modifiers.Count > 0;
    }

    public static bool SendShortcutClick(string shortcut)
    {
        if (!TryParseShortcut(shortcut, out var modifiers, out ushort mainKey)) return false;

        var owned = modifiers.Where(m => !(IsKeyPhysicallyDown(m) && !HeldKeys.ContainsKey(m))).ToList();
        var inputs = new List<INPUT>(owned.Count * 2 + 2);
        foreach (ushort mod in owned) inputs.Add(CreateKeyInput(mod, false));
        if (mainKey != 0)
        {
            inputs.Add(CreateKeyInput(mainKey, false));
            inputs.Add(CreateKeyInput(mainKey, true));
        }
        for (int i = owned.Count - 1; i >= 0; i--) inputs.Add(CreateKeyInput(owned[i], true));

        var arr = inputs.ToArray();
        uint sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        if (sent == arr.Length)
        {
            foreach (ushort mod in owned) HeldKeys.TryRemove(mod, out _);
            if (mainKey != 0) HeldKeys.TryRemove(mainKey, out _);
            return true;
        }
        RollbackPartialKeyDowns(arr, sent);
        return false;
    }

    public static bool SendShortcutDown(string shortcut)
    {
        if (!TryParseShortcut(shortcut, out var modifiers, out ushort mainKey)) return false;
        var inputs = new List<INPUT>(modifiers.Count + 1);
        foreach (ushort mod in modifiers) inputs.Add(CreateKeyInput(mod, false));
        if (mainKey != 0) inputs.Add(CreateKeyInput(mainKey, false));
        var arr = inputs.ToArray();
        uint sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        if (sent == arr.Length)
        {
            for (int i = 0; i < arr.Length; i++) HeldKeys.TryAdd(arr[i].u.ki.wVk, 0);
            return true;
        }
        RollbackPartialKeyDowns(arr, sent);
        return false;
    }

    public static bool SendShortcutUp(string shortcut)
    {
        if (!TryParseShortcut(shortcut, out var modifiers, out ushort mainKey)) return false;
        var inputs = new List<INPUT>(modifiers.Count + 1);
        if (mainKey != 0) inputs.Add(CreateKeyInput(mainKey, true));
        for (int i = modifiers.Count - 1; i >= 0; i--) inputs.Add(CreateKeyInput(modifiers[i], true));
        var arr = inputs.ToArray();
        uint sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        for (int i = 0; i < sent; i++) HeldKeys.TryRemove(arr[i].u.ki.wVk, out _);
        return sent == arr.Length;
    }

    public static bool SendUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string normalized = text.Replace("\r\n", "\r").Replace("\n", "\r");
        var inputs = new List<INPUT>(normalized.Length * 2);
        foreach (char c in normalized)
        {
            if (c == '\r')
            {
                inputs.Add(CreateKeyInput(VK_RETURN, false));
                inputs.Add(CreateKeyInput(VK_RETURN, true));
                continue;
            }
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE, dwExtraInfo = SyntheticMarker } }
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, dwExtraInfo = SyntheticMarker } }
            });
        }
        var arr = inputs.ToArray();
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>()) == arr.Length;
    }

    public static bool SendMouseWheel(int lines)
    {
        if (lines == 0) return false;
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                u = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        mouseData = unchecked((uint)(lines * WHEEL_DELTA)),
                        dwFlags = MOUSEEVENTF_WHEEL,
                        dwExtraInfo = SyntheticMarker
                    }
                }
            }
        };
        return SendInput(1, inputs, Marshal.SizeOf<INPUT>()) == 1;
    }

    public static bool SendDeleteLine()
    {
        var inputs = new[]
        {
            CreateKeyInput(VK_LSHIFT, false),
            CreateKeyInput(VK_HOME, false),
            CreateKeyInput(VK_HOME, true),
            CreateKeyInput(VK_LSHIFT, true),
            CreateKeyInput(VK_BACK, false),
            CreateKeyInput(VK_BACK, true)
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent == inputs.Length) return true;
        RollbackPartialKeyDowns(inputs, sent);
        return false;
    }

    public static bool IsCurrentProcessForeground()
    {
        nint hwnd = GetForegroundWindow();
        if (hwnd == 0) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != 0 && pid == (uint)Environment.ProcessId;
    }

    public static bool TryMinimizeForegroundWindow()
    {
        nint hwnd = GetForegroundWindow();
        if (hwnd == 0) return false;
        const int GWL_STYLE = -16;
        const int WS_MINIMIZEBOX = 0x00020000;
        if ((GetWindowLongW(hwnd, GWL_STYLE) & WS_MINIMIZEBOX) == 0) return false;
        return ShowWindowAsync(hwnd, 6);
    }

    public static bool TryLockWorkStation()
    {
        try { return LockWorkStation(); } catch { return false; }
    }

    public static bool TryOpenSafeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    public static void ReleaseAllHeldKeys()
    {
        var keys = HeldKeys.Keys.ToArray();
        if (keys.Length == 0) return;
        var inputs = keys.Select(k => CreateKeyInput(k, true)).ToArray();
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        for (int i = 0; i < sent; i++)
        {
            HeldKeys.TryRemove(keys[i], out _);
        }
    }
}
