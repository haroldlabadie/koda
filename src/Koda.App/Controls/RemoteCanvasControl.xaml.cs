using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Koda.Core.Config;
using Koda.Core.Mapping;
using Koda.Core.Protocol;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using UserControl = System.Windows.Controls.UserControl;

namespace Koda.App.Controls;

public partial class RemoteCanvasControl : UserControl
{
    private static readonly SolidColorBrush IdleFill = new(Color.FromRgb(0x21, 0x24, 0x2B));
    private static readonly SolidColorBrush DpadIdleFill = new(Colors.Transparent);
    private static readonly SolidColorBrush OkIdleFill = new(Color.FromRgb(0x25, 0x29, 0x32));
    private static readonly SolidColorBrush IdleBorder = new(Color.FromRgb(0x34, 0x39, 0x44));
    private static readonly SolidColorBrush SelectedFill = new(Color.FromRgb(0x2F, 0x20, 0x1E));
    private static readonly SolidColorBrush SelectedBorder = new(Color.FromRgb(0xE5, 0x59, 0x3C));
    private static readonly SolidColorBrush PressedFill = new(Color.FromRgb(0xE5, 0x59, 0x3C));
    private static readonly SolidColorBrush SmartVoiceBorder = new(Color.FromRgb(0x9C, 0x45, 0x34));
    private static readonly SolidColorBrush LedIdle = new(Color.FromRgb(0x3B, 0x40, 0x4C));
    private static readonly SolidColorBrush LedConnected = new(Color.FromRgb(0x46, 0xB8, 0x7A));
    private static readonly SolidColorBrush LedRecording = new(Color.FromRgb(0xE5, 0x59, 0x3C));

    private readonly Dictionary<G9N9NButton, Border> _buttons;
    private readonly HashSet<G9N9NButton> _pressed = [];
    private readonly HashSet<G9N9NButton> _smartVoiceButtons = [];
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
        RefreshVisuals();
    }

    public void UpdateFromConfig(KodaConfig config)
    {
        _smartVoiceButtons.Clear();
        foreach (var b in config.Bindings)
        {
            if (b.SingleClick.Kind == ActionKind.SmartVoice || b.LongPress.Kind == ActionKind.SmartVoice)
                _smartVoiceButtons.Add(b.Button);
        }
        RefreshVisuals();
    }

    public void SetHardwareStatus(bool connected, bool recording)
    {
        _isConnected = connected;
        _isRecording = recording;
        MicLed.Fill = recording ? LedRecording : (connected ? LedConnected : LedIdle);
        RemoteShell.BorderBrush = recording
            ? SelectedBorder
            : new SolidColorBrush(Color.FromRgb(0x31, 0x36, 0x40));
    }

    public void SetButtonPressed(G9N9NButton button, bool isDown)
    {
        if (isDown) _pressed.Add(button);
        else _pressed.Remove(button);
        RefreshVisuals();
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
        foreach (var (btn, el) in _buttons)
        {
            bool isPressed = _pressed.Contains(btn);
            bool isSelected = btn == _selected;
            bool isSmartVoice = _smartVoiceButtons.Contains(btn);
            bool isDpadEdge = btn is G9N9NButton.Up or G9N9NButton.Down or G9N9NButton.Left or G9N9NButton.Right;
            bool isVolume = btn is G9N9NButton.VolumeUp or G9N9NButton.VolumeDown;

            if (isPressed)
            {
                el.Background = PressedFill;
                if (!isVolume) el.BorderBrush = SelectedBorder;
                continue;
            }

            if (isSelected)
            {
                el.Background = SelectedFill;
                if (!isVolume)
                {
                    el.BorderBrush = SelectedBorder;
                    el.BorderThickness = new Thickness(1.3);
                }
                continue;
            }

            el.Background = isDpadEdge || isVolume
                ? DpadIdleFill
                : (btn == G9N9NButton.Ok ? OkIdleFill : IdleFill);

            if (!isVolume)
            {
                el.BorderBrush = isSmartVoice ? SmartVoiceBorder : (isDpadEdge ? DpadIdleFill : IdleBorder);
                el.BorderThickness = new Thickness(isDpadEdge ? 0 : 1);
            }
        }
    }
}
