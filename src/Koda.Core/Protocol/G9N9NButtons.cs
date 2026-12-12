using System.Buffers.Binary;
using Koda.Core.Localization;

namespace Koda.Core.Protocol;

public enum G9N9NButton
{
    None = 0,
    Up,
    Down,
    Left,
    Right,
    Ok,
    Back,
    Assistant,
    Home,
    Mute,
    YouTube,
    Netflix,
    Power,
    Input,
    VolumeUp,
    VolumeDown
}

public static class G9N9NProtocol
{
    public const ushort VendorId = 0x18D1;
    public const ushort ProductId = 0x9450;
    public const ushort ZhuhaiJieli011BRevision = 0x011B;

    public static readonly G9N9NButton[] MappableButtons =
    [
        G9N9NButton.Up,
        G9N9NButton.Down,
        G9N9NButton.Left,
        G9N9NButton.Right,
        G9N9NButton.Ok,
        G9N9NButton.Back,
        G9N9NButton.Home,
        G9N9NButton.Mute,
        G9N9NButton.YouTube,
        G9N9NButton.Netflix,
        G9N9NButton.Power,
        G9N9NButton.Input,
        G9N9NButton.VolumeUp,
        G9N9NButton.VolumeDown
    ];

    public static readonly Dictionary<ushort, G9N9NButton> ConsumerUsages = new()
    {
        [0x0042] = G9N9NButton.Up,
        [0x0043] = G9N9NButton.Down,
        [0x0044] = G9N9NButton.Left,
        [0x0045] = G9N9NButton.Right,
        [0x0041] = G9N9NButton.Ok,
        [0x0224] = G9N9NButton.Back,
        [0x0223] = G9N9NButton.Home,
        [0x00E9] = G9N9NButton.VolumeUp,
        [0x00EA] = G9N9NButton.VolumeDown,
        [0x00E2] = G9N9NButton.Mute,
        [0x0077] = G9N9NButton.YouTube,
        [0x0078] = G9N9NButton.Netflix,
        [0x0189] = G9N9NButton.Input,
        [0x0089] = G9N9NButton.Input,
        [0x019E] = G9N9NButton.Power,
        [0x0221] = G9N9NButton.Assistant
    };

    private static readonly ushort[] IndexedUsages =
    [
        0x019E, // 1: Power
        0x0000, // 2: Play/Pause (not physical on G9N9N)
        0x0042, // 3: Up
        0x0043, // 4: Down
        0x0044, // 5: Left
        0x0045, // 6: Right
        0x0041, // 7: Ok
        0x00E2, // 8: Mute
        0x0221, // 9: Assistant
        0x0223, // 10: Home
        0x0224, // 11: Back
        0x00E9, // 12: VolumeUp
        0x00EA, // 13: VolumeDown
        0x0077, // 14: YouTube
        0x0078, // 15: Netflix
        0x0000, // 16: Custom (GY3LE)
        0x0089  // 17: Input
    ];

    public static bool IsG9N9NName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string clean = name.Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        return clean.Contains("chromecast") || clean.Contains("g9n9n") || clean.Contains("google tv");
    }

    public static string GetDisplayName(G9N9NButton button) => button switch
    {
        G9N9NButton.Up => "方向上",
        G9N9NButton.Down => "方向下",
        G9N9NButton.Left => "方向左",
        G9N9NButton.Right => "方向右",
        G9N9NButton.Ok => "确认",
        G9N9NButton.Back => "返回",
        G9N9NButton.Assistant => "语音键",
        G9N9NButton.Home => "主页",
        G9N9NButton.Mute => "静音",
        G9N9NButton.YouTube => "YouTube",
        G9N9NButton.Netflix => "Netflix",
        G9N9NButton.Power => "电源",
        G9N9NButton.Input => "输入源",
        G9N9NButton.VolumeUp => "音量 +",
        G9N9NButton.VolumeDown => "音量 −",
        _ => "无"
    };

    public static string GetShortLabel(G9N9NButton button) => button switch
    {
        G9N9NButton.Up => "↑",
        G9N9NButton.Down => "↓",
        G9N9NButton.Left => "←",
        G9N9NButton.Right => "→",
        G9N9NButton.Ok => "OK",
        G9N9NButton.Back => "Back",
        G9N9NButton.Assistant => "Mic",
        G9N9NButton.Home => "Home",
        G9N9NButton.Mute => "Mute",
        G9N9NButton.YouTube => "YT",
        G9N9NButton.Netflix => "NF",
        G9N9NButton.Power => "Pwr",
        G9N9NButton.Input => "In",
        G9N9NButton.VolumeUp => "Vol+",
        G9N9NButton.VolumeDown => "Vol−",
        _ => ""
    };

    /// <summary>
    /// Parses a BLE HID GATT notification payload from G9N9N (including 0x011B Zhuhai Jieli firmware).
    /// Returns true when the payload is a valid button press or release report.
    /// </summary>
    public static bool TryParseReport(ReadOnlySpan<byte> report, out G9N9NButton button, out bool isDown)
    {
        button = G9N9NButton.None;
        isDown = false;
        if (report.IsEmpty) return false;

        // 8-byte indexed format: [index, 0, 0, 0, 0, 0, 0, 0].
        // Keep this before the 0x0A/0x03 filters so 8-byte indexed Home (0x0A) and Up (0x03) still decode;
        // ATVV AudioSync is 7 bytes and pointer reports are not 8-byte zero-padded.
        if (report is [_, 0, 0, 0, 0, 0, 0, 0])
            return TryDecodeIndex(report[0], out button, out isDown);

        // Reject ATVV AudioSync (0x0A...) and pointer/mouse reports (Report ID 3)
        if (report.Length >= 7 && report[0] == AtvvProtocol.OpcodeAudioSync) return false;
        if (report.Length >= 3 && report[0] == 0x03) return false;

        if (report.Length == 1)
            return TryDecodeIndex(report[0], out button, out isDown);

        if (report.Length == 2)
        {
            if (report[0] == 0 && report[1] == 0)
                return true; // release

            // 2-byte indexed (only when byte0 >= 1 so ATVV AudioStop [00 02] is never misread)
            if (report[0] >= 1 && report[0] <= IndexedUsages.Length && report[1] <= IndexedUsages.Length)
                return TryDecodeIndex(report[0], out button, out isDown);

            ushort usage = BinaryPrimitives.ReadUInt16LittleEndian(report);
            if (ConsumerUsages.TryGetValue(usage, out button))
            {
                isDown = true;
                return true;
            }
            return false;
        }

        if (report.Length == 3)
        {
            if (report is [0, 0, 0]) return true;

            if (report[0] == 0x02)
            {
                ushort usage = BinaryPrimitives.ReadUInt16LittleEndian(report[1..]);
                if (usage == 0) return true;
                if (ConsumerUsages.TryGetValue(usage, out button))
                {
                    isDown = true;
                    return true;
                }
                return false;
            }

            if (report[0] == 0x01)
                return TryDecodeIndex(report[1], out button, out isDown);

            if (report[2] == 0)
            {
                ushort usage = BinaryPrimitives.ReadUInt16LittleEndian(report);
                if (ConsumerUsages.TryGetValue(usage, out button))
                {
                    isDown = true;
                    return true;
                }
            }
        }

        return false;
    }

    public static string DisplayName(G9N9NButton button) => button switch
    {
        G9N9NButton.Up => KodaStrings.T("方向上", "D-Pad Up"),
        G9N9NButton.Down => KodaStrings.T("方向下", "D-Pad Down"),
        G9N9NButton.Left => KodaStrings.T("方向左", "D-Pad Left"),
        G9N9NButton.Right => KodaStrings.T("方向右", "D-Pad Right"),
        G9N9NButton.Ok => KodaStrings.T("确认 (OK)", "Select (OK)"),
        G9N9NButton.Back => KodaStrings.T("返回", "Back"),
        G9N9NButton.Assistant => KodaStrings.T("语音键", "Assistant"),
        G9N9NButton.Home => KodaStrings.T("主页", "Home"),
        G9N9NButton.Mute => KodaStrings.T("静音", "Mute"),
        G9N9NButton.YouTube => "YouTube",
        G9N9NButton.Netflix => "Netflix",
        G9N9NButton.Power => KodaStrings.T("电源", "Power"),
        G9N9NButton.Input => KodaStrings.T("输入源", "Input"),
        G9N9NButton.VolumeUp => KodaStrings.T("音量 +", "Volume +"),
        G9N9NButton.VolumeDown => KodaStrings.T("音量 −", "Volume −"),
        _ => KodaStrings.T("未选择", "None")
    };

    private static bool TryDecodeIndex(byte code, out G9N9NButton button, out bool isDown)
    {
        button = G9N9NButton.None;
        isDown = false;
        if (code == 0) return true;
        if (code > IndexedUsages.Length) return false;
        ushort usage = IndexedUsages[code - 1];
        if (usage == 0 || !ConsumerUsages.TryGetValue(usage, out button)) return false;
        isDown = true;
        return true;
    }
}
