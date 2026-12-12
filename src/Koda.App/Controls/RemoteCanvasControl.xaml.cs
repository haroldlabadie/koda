using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Koda.App.Services;
using Koda.Core.Config;
using Koda.Core.Localization;
using Koda.Core.Mapping;
using Koda.Core.Protocol;
using Brush = System.Windows.Media.Brush;
using UserControl = System.Windows.Controls.UserControl;

namespace Koda.App.Controls;

public partial class RemoteCanvasControl : UserControl
{
    private readonly Dictionary<G9N9NButton, Border> _buttons;
    private readonly HashSet<G9N9NButton> _pressed = [];
    private readonly HashSet<G9N9NButton> _smartVoiceButtons = [];
    private IReadOnlyList<ButtonBinding> _lastBindings = [];
    private G9N9NButton _selected = G9N9NButton.Netflix;
    private bool _isConnected;
    private bool _isRecording;

    public event Action<G9N9NButton>? ButtonSelected;

    public G9N9NButton SelectedButton
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            RefreshVisuals();
        }
    }

    public RemoteCanvasControl()
    {
        InitializeComponent();
        _buttons = new Dictionary<G9N9NButton, Border>
        {
            [G9N9NButton.Up] = BtnUp,
            [G9N9NButton.Down] = BtnDown,
            [G9N9NButton.Left] = BtnLeft,
            [G9N9NButton.Right] = BtnRight,
            [G9N9NButton.Ok] = BtnOk,
            [G9N9NButton.Back] = BtnBack,
            [G9N9NButton.Assistant] = BtnAssistant,
            [G9N9NButton.Home] = BtnHome,
            [G9N9NButton.Mute] = BtnMute,
            [G9N9NButton.YouTube] = BtnYouTube,
            [G9N9NButton.Netflix] = BtnNetflix,
            [G9N9NButton.Power] = BtnPower,
            [G9N9NButton.Input] = BtnInput,
            [G9N9NButton.VolumeUp] = BtnVolumeUp,
            [G9N9NButton.VolumeDown] = BtnVolumeDown
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        RefreshStaticTooltips();
        ApplyBindingTooltips();
        RefreshAllThemeVisuals();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        KodaStrings.LanguageChanged -= OnLanguageChanged;
        KodaStrings.LanguageChanged += OnLanguageChanged;
        RefreshStaticTooltips();
        ApplyBindingTooltips();
        RefreshAllThemeVisuals();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        KodaStrings.LanguageChanged -= OnLanguageChanged;
    }

    private void OnThemeChanged(AppThemeMode _) => Dispatcher.BeginInvoke(() =>
    {
        if (IsLoaded) RefreshAllThemeVisuals();
    });

    private void OnLanguageChanged(AppLanguage _) => Dispatcher.BeginInvoke(() =>
    {
        if (!IsLoaded) return;
        RefreshStaticTooltips();
        ApplyBindingTooltips();
    });

    private void RefreshStaticTooltips()
    {
        BtnAssistant.ToolTip = KodaStrings.T("语音键（遥控器自带）", "Assistant (built-in voice key)");
        StatusLedDot.ToolTip = KodaStrings.T("状态指示灯", "Status LED");
    }

    public void UpdateFromConfig(KodaConfig config) => UpdateFromConfig(config.Bindings);

    public void UpdateFromConfig(IReadOnlyList<ButtonBinding> bindings)
    {
        _lastBindings = bindings;
        _smartVoiceButtons.Clear();
        foreach (var b in bindings)
        {
            if (b != null && b.IsPureSmartVoice)
                _smartVoiceButtons.Add(b.Button);
        }

        RefreshStaticTooltips();
        ApplyBindingTooltips();
        RefreshVisuals();
    }

    private void ApplyBindingTooltips()
    {
        var byButton = new Dictionary<G9N9NButton, ButtonBinding>(_lastBindings.Count);
        foreach (var b in _lastBindings)
        {
            if (b != null && !byButton.ContainsKey(b.Button))
                byButton[b.Button] = b;
        }

        foreach (var (btn, el) in _buttons)
        {
            if (btn == G9N9NButton.Assistant) continue;
            if (byButton.TryGetValue(btn, out var b))
            {
                el.ToolTip = KodaStrings.T(
                    $"{G9N9NProtocol.DisplayName(btn)} · 单击：{ActionCatalog.Summarize(b.SingleClick)}",
                    $"{G9N9NProtocol.DisplayName(btn)} · Tap: {ActionCatalog.Summarize(b.SingleClick)}");
            }
            else
            {
                el.ToolTip = KodaStrings.T(
                    $"{G9N9NProtocol.DisplayName(btn)} · 未配置",
                    $"{G9N9NProtocol.DisplayName(btn)} · Unassigned");
            }
        }
    }

    public void SetHardwareStatus(bool connected, bool recording)
    {
        _isConnected = connected;
        _isRecording = recording;
        bool clearedPressed = !connected && _pressed.Count > 0;
        if (clearedPressed)
            _pressed.Clear();
        ApplyHardwareStatusVisuals();
        if (clearedPressed)
            RefreshVisuals();
    }

    public void ClearPressedButtons()
    {
        if (_pressed.Count == 0) return;
        _pressed.Clear();
        RefreshVisuals();
    }

    public void SetButtonPressed(G9N9NButton button, bool isDown)
    {
        if (isDown) _pressed.Add(button);
        else _pressed.Remove(button);
        RefreshVisuals();
    }

    public void RefreshAllThemeVisuals()
    {
        ApplyHardwareStatusVisuals();
        RefreshVisuals();
    }

    private void ApplyHardwareStatusVisuals()
    {
        // Keep the remote shell border calm and neutral;
        // the center status LED between Power and Input reflects connection/recording state.
        StatusLedDot.Background = _isRecording
            ? Res("AccentBrush")
            : (_isConnected ? Res("OkBrush") : Res("RemoteLedIdle"));
        RemoteShell.BorderBrush = Res("RemoteShellBorder");
    }

    private void OnButtonClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border b && b.Tag is string tag && Enum.TryParse<G9N9NButton>(tag, out var btn))
        {
            _selected = btn;
            RefreshVisuals();
            ButtonSelected?.Invoke(btn);
        }
    }

    private void RefreshVisuals()
    {
        Brush idleFill = Res("RemoteKeyFill");
        Brush okIdleFill = Res("RemoteKeyOkFill");
        Brush assistantIdleFill = Res("RemoteAssistantFill");
        Brush assistantIdleBorder = Res("RemoteAssistantBorder");
        Brush idleBorder = Res("RemoteKeyBorder");
        Brush selectedFill = Res("RemoteSelectedFill");
        Brush accent = Res("AccentBrush");
        Brush smartBorder = Res("RemoteSmartVoiceBorder");
        Brush transparent = System.Windows.Media.Brushes.Transparent;
        Brush pressedInk = System.Windows.Media.Brushes.White;
        Brush keyGlyph = Res("RemoteKeyGlyph");
        Brush keyGlyphStrong = Res("RemoteKeyGlyphStrong");
        Brush assistantGlyph = Res("RemoteAssistantGlyph");

        foreach (var (btn, el) in _buttons)
        {
            bool isPressed = _pressed.Contains(btn);
            bool isSelected = btn == _selected;
            bool isSmartVoice = _smartVoiceButtons.Contains(btn);
            bool isDpadEdge = btn is G9N9NButton.Up or G9N9NButton.Down or G9N9NButton.Left or G9N9NButton.Right;
            bool isVolume = btn is G9N9NButton.VolumeUp or G9N9NButton.VolumeDown;
            bool isAssistant = btn == G9N9NButton.Assistant;

            Brush glyphBrush = isPressed
                ? pressedInk
                : isAssistant
                    ? assistantGlyph
                    : (btn == G9N9NButton.Netflix ? keyGlyphStrong : keyGlyph);
            ApplyButtonGlyphBrush(el, glyphBrush);

            if (isPressed)
            {
                el.Background = accent;
                el.BorderBrush = accent;
                el.BorderThickness = new Thickness(1.3);
                continue;
            }

            if (isSelected)
            {
                el.Background = isAssistant ? assistantIdleFill : selectedFill;
                el.BorderBrush = accent;
                el.BorderThickness = new Thickness(isVolume ? 1.4 : 1.6);
                continue;
            }

            if (isDpadEdge || isVolume)
                el.Background = transparent;
            else if (isAssistant)
                el.Background = assistantIdleFill;
            else if (btn == G9N9NButton.Ok)
                el.Background = okIdleFill;
            else
                el.Background = idleFill;

            if (isVolume)
            {
                el.BorderBrush = isSmartVoice ? smartBorder : transparent;
                el.BorderThickness = new Thickness(isSmartVoice ? 1.1 : 0);
            }
            else if (isSmartVoice)
            {
                el.BorderBrush = smartBorder;
                el.BorderThickness = new Thickness(1.2);
            }
            else if (isDpadEdge)
            {
                el.BorderBrush = transparent;
                el.BorderThickness = new Thickness(0);
            }
            else if (isAssistant)
            {
                el.BorderBrush = assistantIdleBorder;
                el.BorderThickness = new Thickness(1);
            }
            else
            {
                el.BorderBrush = idleBorder;
                el.BorderThickness = new Thickness(1);
            }
        }
    }

    private static void ApplyButtonGlyphBrush(Border container, Brush brush)
    {
        switch (container.Child)
        {
            case Path path:
                path.Stroke = brush;
                break;
            case TextBlock tb:
                tb.Foreground = brush;
                break;
            case Canvas canvas:
                foreach (var child in canvas.Children)
                {
                    if (child is Ellipse ellipse) ellipse.Fill = brush;
                }
                break;
        }
    }

    private Brush Res(string key) =>
        TryFindResource(key) as Brush ?? System.Windows.Media.Brushes.Transparent;
}
