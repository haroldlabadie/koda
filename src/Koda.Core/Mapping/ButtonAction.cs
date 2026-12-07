using System.Text.Json.Serialization;
using Koda.Core.Protocol;

namespace Koda.Core.Mapping;

public enum ButtonTrigger
{
    SingleClick,
    DoubleClick,
    LongPress
}

public enum ActionCategory
{
    Voice,
    Keys,
    Navigation,
    Media,
    System,
    Custom
}

public enum ActionKind
{
    None = 0,
    RepeatSingleClick = 1,

    // Voice
    SmartVoice = 10,

    // Editing & Basic Keys
    Enter = 20,
    CtrlEnter = 21,
    ShiftEnter = 22,
    Escape = 23,
    Space = 24,
    Tab = 25,
    Backspace = 26,
    DeleteLine = 27,
    Copy = 28,
    Paste = 29,
    Cut = 30,
    SelectAll = 31,
    Undo = 32,
    Redo = 33,
    Save = 34,
    Find = 35,
    Refresh = 36,

    // Navigation
    ArrowUp = 40,
    ArrowDown = 41,
    ArrowLeft = 42,
    ArrowRight = 43,
    PageUp = 44,
    PageDown = 45,
    ScrollUp = 46,
    ScrollDown = 47,

    // Media
    PlayPause = 50,
    NextTrack = 51,
    PreviousTrack = 52,
    VolumeUp = 53,
    VolumeDown = 54,
    VolumeMute = 55,

    // System
    TaskView = 60,
    AppSwitcher = 61,
    ShowDesktop = 62,
    CloseWindow = 63,
    MinimizeWindow = 64,
    DesktopLeft = 65,
    DesktopRight = 66,
    Screenshot = 67,
    LockScreen = 68,

    // Custom
    CustomShortcut = 80,
    TextSnippet = 81,
    OpenUrl = 82
}

public sealed record ActionDescriptor(
    ActionKind Kind,
    ActionCategory Category,
    string Label,
    string? Shortcut = null,
    bool CanRepeat = false);

public sealed class ActionSpec : IEquatable<ActionSpec>
{
    public ActionKind Kind { get; set; } = ActionKind.None;
    public string? Shortcut { get; set; }
    public string? Text { get; set; }
    public string? Url { get; set; }

    public static ActionSpec Empty => new() { Kind = ActionKind.None };

    public ActionSpec Clone() => new()
    {
        Kind = Kind,
        Shortcut = Shortcut,
        Text = Text,
        Url = Url
    };

    public bool Equals(ActionSpec? other) =>
        other is not null &&
        Kind == other.Kind &&
        Shortcut == other.Shortcut &&
        Text == other.Text &&
        Url == other.Url;

    public override bool Equals(object? obj) => Equals(obj as ActionSpec);
    public override int GetHashCode() => HashCode.Combine(Kind, Shortcut, Text, Url);
}

public sealed class ButtonBinding
{
    public G9N9NButton Button { get; set; }
    public ActionSpec SingleClick { get; set; } = ActionSpec.Empty;
    public ActionSpec DoubleClick { get; set; } = ActionSpec.Empty;
    public ActionSpec LongPress { get; set; } = ActionSpec.Empty;

    [JsonIgnore]
    public bool IsPureSmartVoice =>
        SingleClick.Kind == ActionKind.SmartVoice &&
        DoubleClick.Kind is ActionKind.None or ActionKind.RepeatSingleClick &&
        LongPress.Kind is ActionKind.None or ActionKind.RepeatSingleClick;

    public ActionSpec GetAction(ButtonTrigger trigger) => trigger switch
    {
        ButtonTrigger.SingleClick => SingleClick,
        ButtonTrigger.DoubleClick => DoubleClick,
        ButtonTrigger.LongPress => LongPress,
        _ => ActionSpec.Empty
    };

    public void SetAction(ButtonTrigger trigger, ActionSpec spec)
    {
        switch (trigger)
        {
            case ButtonTrigger.SingleClick: SingleClick = spec; break;
            case ButtonTrigger.DoubleClick: DoubleClick = spec; break;
            case ButtonTrigger.LongPress: LongPress = spec; break;
        }
    }

    public ButtonBinding Clone() => new()
    {
        Button = Button,
        SingleClick = SingleClick.Clone(),
        DoubleClick = DoubleClick.Clone(),
        LongPress = LongPress.Clone()
    };
}

public static class ActionCatalog
{
    public static readonly IReadOnlyList<ActionDescriptor> All =
    [
        new(ActionKind.None, ActionCategory.Keys, "无操作"),
        new(ActionKind.RepeatSingleClick, ActionCategory.Keys, "按住连发（重复单击操作）"),

        new(ActionKind.SmartVoice, ActionCategory.Voice, "智能语音（短按免提 / 长按松停）"),

        new(ActionKind.Enter, ActionCategory.Keys, "回车 (Enter)", "Enter", CanRepeat: true),
        new(ActionKind.CtrlEnter, ActionCategory.Keys, "发送 (Ctrl+Enter)", "Ctrl+Enter"),
        new(ActionKind.ShiftEnter, ActionCategory.Keys, "换行 (Shift+Enter)", "Shift+Enter"),
        new(ActionKind.Escape, ActionCategory.Keys, "取消 (Esc)", "Escape"),
        new(ActionKind.Space, ActionCategory.Keys, "空格 (Space)", "Space", CanRepeat: true),
        new(ActionKind.Tab, ActionCategory.Keys, "制表符 (Tab)", "Tab", CanRepeat: true),
        new(ActionKind.Backspace, ActionCategory.Keys, "退格 (Backspace)", "Backspace", CanRepeat: true),
        new(ActionKind.DeleteLine, ActionCategory.Keys, "删除整行"),
        new(ActionKind.Copy, ActionCategory.Keys, "复制 (Ctrl+C)", "Ctrl+C"),
        new(ActionKind.Paste, ActionCategory.Keys, "粘贴 (Ctrl+V)", "Ctrl+V"),
        new(ActionKind.Cut, ActionCategory.Keys, "剪切 (Ctrl+X)", "Ctrl+X"),
        new(ActionKind.SelectAll, ActionCategory.Keys, "全选 (Ctrl+A)", "Ctrl+A"),
        new(ActionKind.Undo, ActionCategory.Keys, "撤销 (Ctrl+Z)", "Ctrl+Z", CanRepeat: true),
        new(ActionKind.Redo, ActionCategory.Keys, "重做 (Ctrl+Y)", "Ctrl+Y", CanRepeat: true),
        new(ActionKind.Save, ActionCategory.Keys, "保存 (Ctrl+S)", "Ctrl+S"),
        new(ActionKind.Find, ActionCategory.Keys, "查找 (Ctrl+F)", "Ctrl+F"),
        new(ActionKind.Refresh, ActionCategory.Keys, "刷新 (Ctrl+R)", "Ctrl+R"),

        new(ActionKind.ArrowUp, ActionCategory.Navigation, "方向上 (↑)", "Up", CanRepeat: true),
        new(ActionKind.ArrowDown, ActionCategory.Navigation, "方向下 (↓)", "Down", CanRepeat: true),
        new(ActionKind.ArrowLeft, ActionCategory.Navigation, "方向左 (←)", "Left", CanRepeat: true),
        new(ActionKind.ArrowRight, ActionCategory.Navigation, "方向右 (→)", "Right", CanRepeat: true),
        new(ActionKind.PageUp, ActionCategory.Navigation, "上一页 (PageUp)", "PageUp", CanRepeat: true),
        new(ActionKind.PageDown, ActionCategory.Navigation, "下一页 (PageDown)", "PageDown", CanRepeat: true),
        new(ActionKind.ScrollUp, ActionCategory.Navigation, "滚轮向上", CanRepeat: true),
        new(ActionKind.ScrollDown, ActionCategory.Navigation, "滚轮向下", CanRepeat: true),

        new(ActionKind.PlayPause, ActionCategory.Media, "播放 / 暂停"),
        new(ActionKind.NextTrack, ActionCategory.Media, "下一曲"),
        new(ActionKind.PreviousTrack, ActionCategory.Media, "上一曲"),
        new(ActionKind.VolumeUp, ActionCategory.Media, "音量 +", CanRepeat: true),
        new(ActionKind.VolumeDown, ActionCategory.Media, "音量 −", CanRepeat: true),
        new(ActionKind.VolumeMute, ActionCategory.Media, "静音切换"),

        new(ActionKind.TaskView, ActionCategory.System, "任务视图 (Win+Tab)", "Win+Tab"),
        new(ActionKind.AppSwitcher, ActionCategory.System, "切换窗口 (Alt+Tab)", "Alt+Tab"),
        new(ActionKind.ShowDesktop, ActionCategory.System, "显示桌面 (Win+D)", "Win+D"),
        new(ActionKind.CloseWindow, ActionCategory.System, "关闭窗口 (Alt+F4)", "Alt+F4"),
        new(ActionKind.MinimizeWindow, ActionCategory.System, "最小化当前窗口"),
        new(ActionKind.DesktopLeft, ActionCategory.System, "左侧桌面 (Ctrl+Win+Left)", "Ctrl+Win+Left"),
        new(ActionKind.DesktopRight, ActionCategory.System, "右侧桌面 (Ctrl+Win+Right)", "Ctrl+Win+Right"),
        new(ActionKind.Screenshot, ActionCategory.System, "截图 (Win+Shift+S)", "Win+Shift+S"),
        new(ActionKind.LockScreen, ActionCategory.System, "锁定屏幕"),

        new(ActionKind.CustomShortcut, ActionCategory.Custom, "自定义快捷键"),
        new(ActionKind.TextSnippet, ActionCategory.Custom, "输入文本片段"),
        new(ActionKind.OpenUrl, ActionCategory.Custom, "打开网页链接")
    ];

    private static readonly Dictionary<ActionKind, ActionDescriptor> ByKind = All.ToDictionary(d => d.Kind);

    public static ActionDescriptor Get(ActionKind kind) =>
        ByKind.TryGetValue(kind, out var desc) ? desc : ByKind[ActionKind.None];

    public static string Summarize(ActionSpec spec) => spec.Kind switch
    {
        ActionKind.None => "未分配",
        ActionKind.CustomShortcut => string.IsNullOrWhiteSpace(spec.Shortcut) ? "自定义快捷键" : spec.Shortcut.Trim(),
        ActionKind.TextSnippet => string.IsNullOrWhiteSpace(spec.Text) ? "文本片段" : $"\"{TrimPreview(spec.Text, 14)}\"",
        ActionKind.OpenUrl => string.IsNullOrWhiteSpace(spec.Url) ? "打开链接" : TrimPreview(spec.Url, 18),
        _ => Get(spec.Kind).Label
    };

    private static string TrimPreview(string value, int maxLen)
    {
        string clean = value.Trim().ReplaceLineEndings(" ");
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "…";
    }
}
