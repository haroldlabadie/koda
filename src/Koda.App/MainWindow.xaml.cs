using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Koda.App.Controls;
using Koda.App.Services;
using Koda.App.Windows;
using Koda.Core.Audio;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Core.Mapping;
using Koda.Core.Protocol;
using Koda.Windows.Integration;
using Brush = System.Windows.Media.Brush;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBox = System.Windows.Controls.TextBox;

namespace Koda.App;

public partial class MainWindow : Window
{
    private sealed record ActionItem(ActionKind Kind, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ChoiceItem<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly KodaController _controller;
    private readonly DispatcherTimer _noticeTimer;
    private readonly ShortcutRecorder _shortcutRecorder = new();
    private bool _suppressUiEvents;
    private bool _forceClose;
    private bool _mockPreviewMode;
    private double? _pendingRecommendedGainDb;

    public event Action? ExitRequested;

    public MainWindow(KodaController controller)
    {
        _controller = controller;
        _suppressUiEvents = true;
        InitializeComponent();

        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); NoticeBanner.Visibility = Visibility.Collapsed; };

        PopulateDropdowns();
        BindControllerEvents();
        LoadConfigIntoUi();
        SelectButton(G9N9NButton.Netflix);
        UpdateThemeUi(ThemeManager.CurrentTheme);
        RefreshStatusUi();
        RefreshLogTail();
    }

    public void ForceExit()
    {
        _forceClose = true;
        Close();
    }

    public void SwitchTabForPreview(string tab)
    {
        switch (tab)
        {
            case "remote": TabRemote.IsChecked = true; break;
            case "voice": TabVoice.IsChecked = true; break;
            case "diag": TabDiag.IsChecked = true; break;
        }
        UpdateVisibleTab();
    }

    public void SelectButtonForPreview(G9N9NButton button) => SelectButton(button);

    public void PopulateMockPreviewState()
    {
        _mockPreviewMode = true;
        ApplyMockPreviewVisuals();
    }

    private void ApplyMockPreviewVisuals()
    {
        HeaderBleDot.Fill = Res("OkBrush");
        HeaderRemoteText.Text = "Chromecast Remote";
        HeaderMetaText.Text = "电量 86%";
        HeaderRecordingPill.Visibility = Visibility.Collapsed;
        DotBle.Fill = Res("OkBrush");
        DotEtw.Fill = Res("OkBrush");
        DotAudio.Fill = Res("OkBrush");
        PhaseDot.Visibility = Visibility.Collapsed;
        PhaseBadgeText.Text = "就绪";
        PhaseBadgeText.Foreground = Res("InkSecondary");
        LiveLevelTrack.Visibility = Visibility.Hidden;
        LiveLevelFill.Width = 0;
        RemoteCanvas.SetHardwareStatus(connected: true, recording: false);
        MetricOpenMs.Text = "42 ms";
        MetricCloseMs.Text = "68 ms";
        MetricPeak.Text = "74%";
        MetricHeals.Text = "0";
        ApplyGainAdviceVisual(new GainAdvice(
            GainAdviceKind.Optimal,
            null,
            74,
            3,
            "当前音量合适（估算峰值 74%）"));
        DiagAudioText.Text = "VB-CABLE 就绪";
        DiagEtwText.Text = "已就绪（4 ms 低延迟）";
        DiagUsbText.Text = "虚拟键盘驱动就绪";
        DiagFirmwareText.Text = "固件 26.5 · 电量 86%";
        LogTailBox.Text =
            "[23:18:02.114] [INFO] [BLE] Connected 'Chromecast Remote' (0x3991F5556026), frame=120B, ATVV=0x0100\n" +
            "[23:18:02.248] [INFO] [ETW] BthPort ETW receiver started (Koda_BthEtw_S1, flush=4ms)\n" +
            "[23:18:02.410] [INFO] [ETW] Bound G9N9N 0x3991F5556026 -> ACL 0x0040 (ATT 0x01)\n" +
            "[23:18:02.502] [INFO] [UsbKeyboard] USB/IP virtual keyboard ready in 19ms\n" +
            "[23:19:15.042] [INFO] [BLE] Voice streaming started (Button:Netflix, open=42ms)\n" +
            "[23:19:21.310] [INFO] [BLE] Voice ended (Button:Netflix, open=42ms, close=68ms, pkts=312, peak=0.74, renewals=0, heal=False)";
    }

    private void PopulateDropdowns()
    {
        var singleItems = ActionCatalog.All
            .Where(d => d.Kind != ActionKind.RepeatSingleClick)
            .Select(d => new ActionItem(d.Kind, d.Label))
            .ToList();

        var doubleItems = ActionCatalog.All
            .Where(d => d.Kind != ActionKind.RepeatSingleClick)
            .Select(d => new ActionItem(d.Kind, d.Label))
            .ToList();

        var longItems = ActionCatalog.All
            .Select(d => new ActionItem(d.Kind, d.Label))
            .ToList();

        ComboSingle.ItemsSource = singleItems;
        ComboDouble.ItemsSource = doubleItems;
        ComboLong.ItemsSource = longItems;

        ComboNativeVoiceMode.ItemsSource = new ChoiceItem<NativeVoiceMode>[]
        {
            new(NativeVoiceMode.SmartToggle, "智能语音（按一下说话 / 按住说话）"),
            new(NativeVoiceMode.HoldToTalk, "按住说话")
        };

        ComboEngine.ItemsSource = new ChoiceItem<DictationEngine>[]
        {
            new(DictationEngine.WeChatInput, "微信输入法"),
            new(DictationEngine.DoubaoInput, "豆包输入法"),
            new(DictationEngine.WindowsDictation, "Windows 语音输入"),
            new(DictationEngine.Custom, "其他自定义软件")
        };

        ComboTriggerStyle.ItemsSource = new ChoiceItem<DictationTriggerStyle>[]
        {
            new(DictationTriggerStyle.ClickToToggle, "按一下开始、再按一下结束（微信输入法 / 系统语音输入）"),
            new(DictationTriggerStyle.HoldToTalk, "录音期间持续按住快捷键（豆包输入法）")
        };

        ComboAutoStop.ItemsSource = new ChoiceItem<int>[]
        {
            new(2, "2 分钟"),
            new(5, "5 分钟"),
            new(10, "10 分钟"),
            new(0, "不限制时长")
        };
    }

    private void BindControllerEvents()
    {
        RemoteCanvas.ButtonSelected += OnRemoteCanvasButtonSelected;
        StateChanged += OnWindowStateChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;

        _controller.StateChanged += OnControllerStateChanged;
        _controller.ConnectionChanged += OnControllerConnectionChanged;
        _controller.RemoteButtonActivity += OnControllerRemoteButtonActivity;
        _controller.AudioLevelChanged += OnControllerAudioLevelChanged;
        _controller.VoicePhaseChanged += OnControllerVoicePhaseChanged;
        _controller.NoticeRaised += OnControllerNoticeRaised;
        KodaLog.EntryAdded += OnLogEntryAdded;
    }

    private void UnbindControllerEvents()
    {
        RemoteCanvas.ButtonSelected -= OnRemoteCanvasButtonSelected;
        StateChanged -= OnWindowStateChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;

        _controller.StateChanged -= OnControllerStateChanged;
        _controller.ConnectionChanged -= OnControllerConnectionChanged;
        _controller.RemoteButtonActivity -= OnControllerRemoteButtonActivity;
        _controller.AudioLevelChanged -= OnControllerAudioLevelChanged;
        _controller.VoicePhaseChanged -= OnControllerVoicePhaseChanged;
        _controller.NoticeRaised -= OnControllerNoticeRaised;
        KodaLog.EntryAdded -= OnLogEntryAdded;
    }

    private void OnControllerStateChanged() => Dispatcher.BeginInvoke(RefreshStatusUi);
    private void OnControllerConnectionChanged(bool connected, string detail) => Dispatcher.BeginInvoke(() =>
    {
        RefreshStatusUi();
        if (!connected && _controller.Link.ConnectionState == ConnectionState.Error && !string.IsNullOrWhiteSpace(detail))
            ShowNotice($"遥控器连接故障：{detail}");
    });
    private void OnControllerRemoteButtonActivity(G9N9NButton btn, bool down) => Dispatcher.BeginInvoke(() => RemoteCanvas.SetButtonPressed(btn, down));
    private void OnControllerAudioLevelChanged(float lvl) => Dispatcher.BeginInvoke(() =>
    {
        double maxW = LiveLevelTrack.ActualWidth > 0 ? LiveLevelTrack.ActualWidth : 108;
        LiveLevelFill.Width = Math.Clamp(lvl, 0f, 1f) * maxW;
    });
    private void OnControllerVoicePhaseChanged(VoicePhase phase) => Dispatcher.BeginInvoke(() => OnVoicePhaseUpdated(phase));
    private void OnControllerNoticeRaised(string msg) => Dispatcher.BeginInvoke(() => ShowNotice(msg));
    private void OnLogEntryAdded(LogEntry _) => Dispatcher.BeginInvoke(() => RefreshLogTail(force: false));

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // Compensate for Windows invisible resize border when WindowStyle=None is maximized
        if (WindowState == WindowState.Maximized)
        {
            RootFrame.Margin = new Thickness(7);
            RootFrame.BorderThickness = new Thickness(0);
        }
        else
        {
            RootFrame.Margin = new Thickness(0);
            RootFrame.BorderThickness = new Thickness(1);
        }
    }

    private void OnThemeChanged(AppThemeMode mode)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateThemeUi(mode);
            if (_mockPreviewMode) ApplyMockPreviewVisuals();
            else RefreshStatusUi();
        });
    }

    private void UpdateThemeUi(AppThemeMode mode)
    {
        bool isLight = mode == AppThemeMode.Light;
        IconSun.Visibility = isLight ? Visibility.Collapsed : Visibility.Visible;
        IconMoon.Visibility = isLight ? Visibility.Visible : Visibility.Collapsed;
        BtnThemeToggle.ToolTip = isLight ? "切换为深色主题" : "切换为浅色主题";

        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        RadioThemeDark.IsChecked = !isLight;
        RadioThemeLight.IsChecked = isLight;
        _suppressUiEvents = prev;
    }

    private void LoadConfigIntoUi()
    {
        _suppressUiEvents = true;
        try
        {
            var cfg = _controller.Config;
            ToggleMapping.IsChecked = cfg.CustomMappingEnabled;
            ApplyMappingEditorState(cfg.CustomMappingEnabled);
            SelectChoice(ComboNativeVoiceMode, cfg.Voice.NativeVoiceMode);
            SelectChoice(ComboEngine, cfg.Voice.Engine);
            SelectChoice(ComboTriggerStyle, cfg.Voice.TriggerStyle);
            BoxDictationShortcut.Text = cfg.Voice.Shortcut;
            SliderGain.Value = Math.Clamp(cfg.Voice.GainDb, -6, 24);
            LabelGainValue.Text = FormatGain(cfg.Voice.GainDb);
            SliderHoldMs.Value = Math.Clamp(cfg.Voice.HoldThresholdMs, 300, 1000);
            LabelHoldValue.Text = $"{cfg.Voice.HoldThresholdMs} ms";
            SelectChoice(ComboAutoStop, cfg.Voice.AutoStopMinutes);
            ToggleSilentHeal.IsChecked = cfg.Voice.AutoRecoverSilentStream;
            ToggleStartup.IsChecked = StartupRegistry.IsEnabled();
            ToggleTrayClose.IsChecked = cfg.MinimizeToTrayOnClose;
            UpdateCloseButtonTooltip(cfg.MinimizeToTrayOnClose);
            RemoteCanvas.UpdateFromConfig(cfg);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnRemoteCanvasButtonSelected(G9N9NButton button)
    {
        if (TabRemote.IsChecked != true)
        {
            TabRemote.IsChecked = true;
            UpdateVisibleTab();
        }
        SelectButton(button);
    }

    private void SelectButton(G9N9NButton button)
    {
        _suppressUiEvents = true;
        try
        {
            RemoteCanvas.SelectedButton = button;
            SelectedBtnTitle.Text = G9N9NProtocol.DisplayName(button);

            if (button == G9N9NButton.Assistant)
            {
                PanelAssistantInfo.Visibility = Visibility.Visible;
                PanelButtonEditor.Visibility = Visibility.Collapsed;
                return;
            }

            PanelAssistantInfo.Visibility = Visibility.Collapsed;
            PanelButtonEditor.Visibility = Visibility.Visible;

            var binding = _controller.Config.GetOrCreateBinding(button);

            SelectActionCombo(ComboSingle, ParamSingle, binding.SingleClick);
            SelectActionCombo(ComboDouble, ParamDouble, binding.DoubleClick);
            SelectActionCombo(ComboLong, ParamLong, binding.LongPress);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private static void SelectActionCombo(System.Windows.Controls.ComboBox combo, TextBox paramBox, ActionSpec spec)
    {
        if (combo.ItemsSource is IEnumerable<ActionItem> items)
        {
            combo.SelectedItem = items.FirstOrDefault(i => i.Kind == spec.Kind) ?? items.First();
        }
        UpdateParamBox(paramBox, spec);
    }

    private static void UpdateParamBox(TextBox box, ActionSpec spec)
    {
        switch (spec.Kind)
        {
            case ActionKind.CustomShortcut:
                box.Visibility = Visibility.Visible;
                box.Text = spec.Shortcut ?? string.Empty;
                box.Tag = "shortcut";
                TextBoxAssist.SetPlaceholder(box, "点击后按下组合键，如 Ctrl+Shift+K（Backspace 清空）");
                box.ToolTip = "点击此处后直接按下组合键，例如 Ctrl+Shift+K（按 Backspace 清空）";
                break;
            case ActionKind.TextSnippet:
                box.Visibility = Visibility.Visible;
                box.Text = spec.Text ?? string.Empty;
                box.Tag = "text";
                TextBoxAssist.SetPlaceholder(box, "输入按下后要自动键入的文本…");
                box.ToolTip = "输入要自动键入的文本内容";
                break;
            case ActionKind.OpenUrl:
                box.Visibility = Visibility.Visible;
                box.Text = spec.Url ?? string.Empty;
                box.Tag = "url";
                TextBoxAssist.SetPlaceholder(box, "输入 https:// 开头的网址…");
                box.ToolTip = "输入 https:// 开头的网址";
                break;
            default:
                box.Visibility = Visibility.Collapsed;
                box.Text = string.Empty;
                box.Tag = null;
                TextBoxAssist.SetPlaceholder(box, string.Empty);
                break;
        }
    }

    private void OnBindingComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SaveCurrentButtonBinding(updateParamVisibility: true);
    }

    private void OnBindingParamChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SaveCurrentButtonBinding(updateParamVisibility: false);
    }

    private void SaveCurrentButtonBinding(bool updateParamVisibility)
    {
        var btn = RemoteCanvas.SelectedButton;
        if (btn == G9N9NButton.Assistant) return;

        var sKind = (ComboSingle.SelectedItem as ActionItem)?.Kind ?? ActionKind.None;
        var dKind = (ComboDouble.SelectedItem as ActionItem)?.Kind ?? ActionKind.None;
        var lKind = (ComboLong.SelectedItem as ActionItem)?.Kind ?? ActionKind.None;

        _controller.ConfigStore.Update(cfg =>
        {
            var binding = cfg.GetOrCreateBinding(btn);
            binding.SingleClick = BuildSpec(sKind, ParamSingle, binding.SingleClick, updateParamVisibility);
            binding.DoubleClick = BuildSpec(dKind, ParamDouble, binding.DoubleClick, updateParamVisibility);
            binding.LongPress = BuildSpec(lKind, ParamLong, binding.LongPress, updateParamVisibility);
        });

        var updated = _controller.Config.GetOrCreateBinding(btn);
        if (updateParamVisibility)
        {
            _suppressUiEvents = true;
            UpdateParamBox(ParamSingle, updated.SingleClick);
            UpdateParamBox(ParamDouble, updated.DoubleClick);
            UpdateParamBox(ParamLong, updated.LongPress);
            _suppressUiEvents = false;
        }

        RemoteCanvas.UpdateFromConfig(_controller.Config);
    }

    private static ActionSpec BuildSpec(ActionKind kind, TextBox box, ActionSpec prev, bool kindChanged)
    {
        var spec = new ActionSpec { Kind = kind };
        if (kind == ActionKind.CustomShortcut) spec.Shortcut = kindChanged ? prev.Shortcut : box.Text.Trim();
        else if (kind == ActionKind.TextSnippet) spec.Text = kindChanged ? prev.Text : box.Text;
        else if (kind == ActionKind.OpenUrl) spec.Url = kindChanged ? prev.Url : box.Text.Trim();
        return spec;
    }

    private void OnShortcutBoxGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender == BoxDictationShortcut || (sender is TextBox tb && Equals(tb.Tag, "shortcut")))
        {
            _shortcutRecorder.Reset();
            _controller.IsMappingPausedForCapture = true;
        }
    }

    private void OnShortcutBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _shortcutRecorder.Reset();
        _controller.IsMappingPausedForCapture = false;
        if (sender == BoxDictationShortcut)
        {
            bool prev = _suppressUiEvents;
            _suppressUiEvents = true;
            BoxDictationShortcut.Text = _controller.Config.Voice.Shortcut ?? string.Empty;
            _suppressUiEvents = prev;
        }
    }

    private void OnShortcutBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || !Equals(box.Tag, "shortcut")) return;
        HandleShortcutKeyDown(box, e, persistDictation: false);
    }

    private void OnShortcutBoxPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || !Equals(box.Tag, "shortcut")) return;
        HandleShortcutKeyUp(box, e, persistDictation: false);
    }

    private void OnDictationShortcutKeyDown(object sender, KeyEventArgs e)
    {
        HandleShortcutKeyDown(BoxDictationShortcut, e, persistDictation: true);
    }

    private void OnDictationShortcutKeyUp(object sender, KeyEventArgs e)
    {
        HandleShortcutKeyUp(BoxDictationShortcut, e, persistDictation: true);
    }

    private void HandleShortcutKeyDown(TextBox box, KeyEventArgs e, bool persistDictation)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Back or Key.Delete)
        {
            _shortcutRecorder.Reset();
            bool prev = _suppressUiEvents;
            _suppressUiEvents = true;
            box.Text = string.Empty;
            _suppressUiEvents = prev;
            if (persistDictation) _controller.ConfigStore.Update(c => c.Voice.Shortcut = string.Empty);
            else SaveCurrentButtonBinding(updateParamVisibility: false);
            e.Handled = true;
            return;
        }

        if (_shortcutRecorder.OnKeyDown(e.Key, e.SystemKey, Keyboard.Modifiers, out string? preview, out string? committed))
        {
            if (committed != null)
            {
                bool prev = _suppressUiEvents;
                _suppressUiEvents = true;
                box.Text = committed;
                box.CaretIndex = committed.Length;
                _suppressUiEvents = prev;
                if (persistDictation) _controller.ConfigStore.Update(c => c.Voice.Shortcut = committed);
                else SaveCurrentButtonBinding(updateParamVisibility: false);
            }
            else if (preview != null)
            {
                // Show live held-modifier preview without prematurely saving partial chord
                bool prev = _suppressUiEvents;
                _suppressUiEvents = true;
                box.Text = preview;
                box.CaretIndex = preview.Length;
                _suppressUiEvents = prev;
            }
            e.Handled = true;
        }
    }

    private void HandleShortcutKeyUp(TextBox box, KeyEventArgs e, bool persistDictation)
    {
        if (_shortcutRecorder.OnKeyUp(e.Key, e.SystemKey, out string? committed) && committed != null)
        {
            bool prev = _suppressUiEvents;
            _suppressUiEvents = true;
            box.Text = committed;
            box.CaretIndex = committed.Length;
            _suppressUiEvents = prev;

            if (persistDictation)
                _controller.ConfigStore.Update(c => c.Voice.Shortcut = committed);
            else
                SaveCurrentButtonBinding(updateParamVisibility: false);

            e.Handled = true;
        }
    }

    private void OnDictationShortcutTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        string text = BoxDictationShortcut.Text.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            _controller.ConfigStore.Update(c => c.Voice.Shortcut = text);
        }
    }

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.CurrentTheme == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark;
        ApplyAndPersistTheme(next);
    }

    private void OnThemeRadioChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var next = RadioThemeLight.IsChecked == true ? AppThemeMode.Light : AppThemeMode.Dark;
        ApplyAndPersistTheme(next);
    }

    private void ApplyAndPersistTheme(AppThemeMode mode)
    {
        _controller.ConfigStore.Update(c => c.Theme = mode);
        ThemeManager.Apply(mode);
    }

    private void OnNativeVoiceModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (ComboNativeVoiceMode.SelectedItem is ChoiceItem<NativeVoiceMode> item)
            _controller.ConfigStore.Update(c => c.Voice.NativeVoiceMode = item.Value);
    }

    private void OnMappingToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool enabled = ToggleMapping.IsChecked == true;
        _controller.ConfigStore.Update(c => c.CustomMappingEnabled = enabled);
        ApplyMappingEditorState(enabled);
    }

    private void ApplyMappingEditorState(bool enabled)
    {
        if (PanelButtonEditor == null) return;
        PanelButtonEditor.Opacity = enabled ? 1.0 : 0.52;
    }

    private void OnResetBindingsClick(object sender, RoutedEventArgs e)
    {
        _controller.ResetBindingsToDefault();
        RemoteCanvas.UpdateFromConfig(_controller.Config);
        SelectButton(RemoteCanvas.SelectedButton);
        ShowNotice("已恢复默认按键映射");
    }

    private void OnVoiceSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;

        if (sender == ComboEngine && ComboEngine.SelectedItem is ChoiceItem<DictationEngine> eng)
        {
            string? presetShortcut = eng.Value switch
            {
                DictationEngine.WeChatInput => "Shift+Ctrl+Win",
                DictationEngine.DoubaoInput => "Alt+Space",
                DictationEngine.WindowsDictation => "Win+H",
                _ => null
            };
            DictationTriggerStyle? presetStyle = eng.Value switch
            {
                DictationEngine.WeChatInput => DictationTriggerStyle.ClickToToggle,
                DictationEngine.DoubaoInput => DictationTriggerStyle.HoldToTalk,
                DictationEngine.WindowsDictation => DictationTriggerStyle.ClickToToggle,
                _ => null
            };

            _controller.ConfigStore.Update(c =>
            {
                c.Voice.Engine = eng.Value;
                if (presetShortcut != null) c.Voice.Shortcut = presetShortcut;
                if (presetStyle.HasValue) c.Voice.TriggerStyle = presetStyle.Value;
            });

            _suppressUiEvents = true;
            BoxDictationShortcut.Text = _controller.Config.Voice.Shortcut;
            SelectChoice(ComboTriggerStyle, _controller.Config.Voice.TriggerStyle);
            _suppressUiEvents = false;
            return;
        }

        if (sender == ComboTriggerStyle && ComboTriggerStyle.SelectedItem is ChoiceItem<DictationTriggerStyle> st)
            _controller.ConfigStore.Update(c => c.Voice.TriggerStyle = st.Value);

        if (sender == ComboAutoStop && ComboAutoStop.SelectedItem is ChoiceItem<int> mins)
            _controller.ConfigStore.Update(c => c.Voice.AutoStopMinutes = mins.Value);
    }

    private void OnGainSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LabelGainValue == null) return;
        double db = Math.Round(e.NewValue);
        LabelGainValue.Text = FormatGain(db);
        if (_suppressUiEvents) return;
        _controller.ConfigStore.Update(c => c.Voice.GainDb = db);
        RefreshGainAdviceUi();
    }

    private void OnApplyGainAdviceClick(object sender, RoutedEventArgs e)
    {
        if (_pendingRecommendedGainDb is not double targetDb) return;
        SliderGain.Value = Math.Clamp(Math.Round(targetDb), SliderGain.Minimum, SliderGain.Maximum);
        ShowNotice($"已将麦克风增益调整为 {FormatGain(SliderGain.Value)}");
    }

    private void RefreshGainAdviceUi()
    {
        if (_mockPreviewMode || TextGainAdvice == null) return;
        ApplyGainAdviceVisual(_controller.CurrentGainAdvice);
    }

    private void ApplyGainAdviceVisual(GainAdvice advice)
    {
        if (TextGainAdvice == null || GainAdviceDot == null || BtnApplyGainAdvice == null) return;

        _pendingRecommendedGainDb = advice.RecommendedDb;
        TextGainAdvice.Text = advice.Summary;

        switch (advice.Kind)
        {
            case GainAdviceKind.Optimal:
                GainAdviceDot.Fill = Res("OkBrush");
                TextGainAdvice.Foreground = Res("InkSecondary");
                break;
            case GainAdviceKind.TooLoud:
            case GainAdviceKind.TooQuiet:
                GainAdviceDot.Fill = Res("WarnBrush");
                TextGainAdvice.Foreground = Res("InkPrimary");
                break;
            default:
                GainAdviceDot.Fill = Res("InkMuted");
                TextGainAdvice.Foreground = Res("InkMuted");
                break;
        }

        if (advice.RecommendedDb is double recDb)
        {
            BtnApplyGainAdvice.Content = $"应用 {FormatGain(recDb)}";
            BtnApplyGainAdvice.Visibility = Visibility.Visible;
        }
        else
        {
            BtnApplyGainAdvice.Visibility = Visibility.Collapsed;
        }
    }

    private void OnHoldSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LabelHoldValue == null) return;
        int ms = (int)Math.Round(e.NewValue);
        LabelHoldValue.Text = $"{ms} ms";
        if (_suppressUiEvents) return;
        _controller.ConfigStore.Update(c => c.Voice.HoldThresholdMs = ms);
    }

    private void OnVoiceSwitchChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _controller.ConfigStore.Update(c =>
        {
            c.Voice.AutoRecoverSilentStream = ToggleSilentHeal.IsChecked == true;
        });
    }

    private void OnSystemSwitchChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender == ToggleStartup)
        {
            bool target = ToggleStartup.IsChecked == true;
            if (!_controller.ApplyStartupSetting(target))
            {
                bool prev = _suppressUiEvents;
                _suppressUiEvents = true;
                ToggleStartup.IsChecked = StartupRegistry.IsEnabled();
                _suppressUiEvents = prev;
            }
        }
        else if (sender == ToggleTrayClose)
        {
            bool minimizeToTray = ToggleTrayClose.IsChecked == true;
            _controller.ConfigStore.Update(c => c.MinimizeToTrayOnClose = minimizeToTray);
            UpdateCloseButtonTooltip(minimizeToTray);
        }
    }

    private void UpdateCloseButtonTooltip(bool minimizeToTray)
    {
        if (BtnClose != null)
            BtnClose.ToolTip = minimizeToTray ? "隐藏到托盘" : "退出 Koda";
    }

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateVisibleTab();
    }

    private void UpdateVisibleTab()
    {
        if (ViewRemote == null) return;
        ViewRemote.Visibility = TabRemote.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewVoice.Visibility = TabVoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewDiag.Visibility = TabDiag.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (ViewDiag.Visibility == Visibility.Visible && !_mockPreviewMode)
            RefreshLogTail(force: true);
    }

    private void OnVoicePhaseUpdated(VoicePhase phase)
    {
        bool recording = phase is VoicePhase.Opening or VoicePhase.Streaming;
        RemoteCanvas.SetHardwareStatus(_controller.Link.IsReady, recording);
        UpdateRecordingVisuals(phase, _controller.Link.IsReady);

        if (phase == VoicePhase.Idle)
        {
            LiveLevelFill.Width = 0;
        }
    }

    private void UpdateRecordingVisuals(VoicePhase phase, bool connected)
    {
        bool recording = phase is VoicePhase.Opening or VoicePhase.Streaming;
        bool draining = phase == VoicePhase.Draining;

        HeaderRecordingPill.Visibility = recording || draining ? Visibility.Visible : Visibility.Collapsed;
        HeaderRecordingText.Text = phase switch
        {
            VoicePhase.Opening => "开麦中…",
            VoicePhase.Streaming => "录音中",
            VoicePhase.Draining => "收尾中…",
            _ => "录音中"
        };

        PhaseBadgeText.Text = FormatPhaseLabel(phase, connected, _controller.Link.ConnectionState);
        PhaseBadgeText.Foreground = recording ? Res("AccentBrush") : Res("InkSecondary");
        PhaseDot.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        PhaseDot.Fill = Res("AccentBrush");
        LiveLevelTrack.Visibility = recording || draining ? Visibility.Visible : Visibility.Hidden;
        if (!recording && !draining) LiveLevelFill.Width = 0;
    }

    private static string FormatPhaseLabel(VoicePhase phase, bool isReady, ConnectionState connState) => phase switch
    {
        VoicePhase.Opening => "正在开麦…",
        VoicePhase.Streaming => "正在录音",
        VoicePhase.Draining => "收尾中…",
        _ => isReady
            ? "就绪"
            : connState switch
            {
                ConnectionState.Connecting => "正在连接…",
                ConnectionState.Error => "连接故障",
                _ => "未连接"
            }
    };

    private Brush ConnectionStateBrush(ConnectionState state, bool connected) => connected
        ? Res("OkBrush")
        : state switch
        {
            ConnectionState.Connecting => Res("WarnBrush"),
            ConnectionState.Error => Res("ErrBrush"),
            _ => Res("InkMuted")
        };

    private void RefreshStatusUi()
    {
        bool connected = _controller.Link.IsReady;
        var connState = _controller.Link.ConnectionState;
        bool recording = _controller.Link.Phase is VoicePhase.Opening or VoicePhase.Streaming;

        // Top connection pill strictly reflects BLE connection state: Green=Connected, Yellow=Connecting, Gray=Disconnected, Red=Error
        Brush connBrush = ConnectionStateBrush(connState, connected);
        HeaderBleDot.Fill = connBrush;

        if (connected)
        {
            HeaderRemoteText.Text = _controller.Link.ConnectedName;
            HeaderMetaText.Text = _controller.Link.BatteryPercent >= 0
                ? $"电量 {_controller.Link.BatteryPercent}%"
                : string.Empty;
            var tipParts = new List<string> { $"遥控器已连接 · {_controller.Link.ConnectedName}" };
            if (!string.IsNullOrWhiteSpace(_controller.Link.FirmwareRevision))
                tipParts.Add($"固件 {_controller.Link.FirmwareRevision}");
            if (_controller.Link.ProductVersion is ushort pv)
                tipParts.Add($"硬件 0x{pv:X4}");
            HeaderStatusPill.ToolTip = string.Join(" · ", tipParts);
        }
        else
        {
            HeaderRemoteText.Text = connState switch
            {
                ConnectionState.Connecting => "正在连接遥控器…",
                ConnectionState.Error => "遥控器连接故障",
                _ => "未连接遥控器"
            };
            HeaderMetaText.Text = string.Empty;
            HeaderStatusPill.ToolTip = string.IsNullOrWhiteSpace(_controller.Link.ConnectionDetail)
                ? "遥控器未连接，请按遥控器任意键唤醒或点击重连"
                : _controller.Link.ConnectionDetail;
        }

        UpdateRecordingVisuals(_controller.Link.Phase, connected);

        // Keep global mapping toggle synchronized with Tray menu changes
        bool mappingEnabled = _controller.Config.CustomMappingEnabled;
        if (ToggleMapping.IsChecked != mappingEnabled)
        {
            bool prev = _suppressUiEvents;
            _suppressUiEvents = true;
            ToggleMapping.IsChecked = mappingEnabled;
            _suppressUiEvents = prev;
        }
        ApplyMappingEditorState(mappingEnabled);

        DotBle.Fill = connBrush;
        DotEtw.Fill = _controller.IsEtwBound ? Res("OkBrush") : (_controller.IsEtwRunning ? Res("WarnBrush") : Res("InkMuted"));
        DotAudio.Fill = _controller.AudioHealth == AudioHealthState.Ready ? Res("OkBrush") : Res("ErrBrush");

        RemoteCanvas.SetHardwareStatus(connected, recording);

        if (_controller.LastTelemetry is { } t)
        {
            MetricOpenMs.Text = $"{t.OpenLatencyMs} ms";
            MetricCloseMs.Text = $"{t.CloseLatencyMs} ms";
            MetricPeak.Text = $"{t.PeakLevel * 100:F0}%";
        }
        MetricHeals.Text = _controller.SilentHealCount.ToString();
        RefreshGainAdviceUi();

        DiagAudioText.Text = _controller.AudioHealthDetail;
        DiagAudioText.ToolTip = _controller.AudioHealthDetail;
        DiagEtwText.Text = _controller.IsEtwBound
            ? "已就绪（4 ms 低延迟）"
            : (_controller.IsEtwRunning ? "已启动，等待遥控器响应" : "未启动");
        DiagEtwText.ToolTip = DiagEtwText.Text;
        DiagUsbText.Text = _controller.IsUsbKeyboardReady ? "虚拟键盘驱动就绪" : "系统按键模式";
        DiagFirmwareText.Text = connected
            ? $"固件 {_controller.Link.FirmwareRevision ?? "-"} · 电量 {(_controller.Link.BatteryPercent >= 0 ? $"{_controller.Link.BatteryPercent}%" : "-")}"
            : _controller.Link.ConnectionDetail;
        DiagFirmwareText.ToolTip = connected && _controller.Link.ProductVersion is ushort ver
            ? $"{DiagFirmwareText.Text}（硬件 0x{ver:X4}）"
            : DiagFirmwareText.Text;
    }

    private void RefreshLogTail(bool force = false)
    {
        if (!force && ViewDiag != null && ViewDiag.Visibility != Visibility.Visible)
            return;

        bool stickToBottom = LogTailBox.ExtentHeight <= LogTailBox.ViewportHeight + 4 ||
                             LogTailBox.VerticalOffset + LogTailBox.ViewportHeight >= LogTailBox.ExtentHeight - 24;
        double prevOffset = LogTailBox.VerticalOffset;

        var entries = KodaLog.Snapshot();
        var sb = new StringBuilder();
        int start = Math.Max(0, entries.Count - 40);
        for (int i = start; i < entries.Count; i++)
        {
            var e = entries[i];
            sb.Append('[').Append(e.Timestamp.ToString("HH:mm:ss.fff")).Append("] [")
              .Append(e.Level).Append("] [").Append(e.Source).Append("] ")
              .AppendLine(e.Message);
        }
        LogTailBox.Text = sb.ToString();
        if (stickToBottom) LogTailBox.ScrollToEnd();
        else LogTailBox.ScrollToVerticalOffset(prevOffset);
    }

    private void ShowNotice(string message)
    {
        NoticeText.Text = message;
        NoticeBanner.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        BtnReconnect.IsEnabled = false;
        try { await _controller.ReconnectNowAsync(); }
        finally { BtnReconnect.IsEnabled = true; }
    }

    private async void OnRefreshHealthClick(object sender, RoutedEventArgs e)
    {
        _controller.RefreshAudioHealth();
        if (!_controller.Link.IsReady)
            await _controller.ReconnectNowAsync();
        RefreshStatusUi();
        ShowNotice($"检测完成：{_controller.AudioHealthDetail} · {(_controller.Link.IsReady ? "遥控器已连接" : "遥控器未连接")}");
    }

    private void OnOpenLogFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? dir = Path.GetDirectoryName(KodaLog.LogFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (_controller.Config.MinimizeToTrayOnClose)
        {
            Hide();
        }
        else
        {
            RequestFullExit();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceClose && _controller.Config.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        UnbindControllerEvents();
        base.OnClosed(e);
        if (!_forceClose)
        {
            ExitRequested?.Invoke();
        }
    }

    private void RequestFullExit()
    {
        if (ExitRequested != null)
        {
            ExitRequested.Invoke();
        }
        else
        {
            ForceExit();
        }
    }

    private Brush Res(string key) =>
        TryFindResource(key) as Brush ?? System.Windows.Media.Brushes.Transparent;

    private static void SelectChoice<T>(System.Windows.Controls.ComboBox combo, T value)
    {
        if (combo.ItemsSource is IEnumerable<ChoiceItem<T>> items)
        {
            combo.SelectedItem = items.FirstOrDefault(i => EqualityComparer<T>.Default.Equals(i.Value, value));
        }
    }

    private static string FormatGain(double db) => db >= 0 ? $"+{db:0} dB" : $"{db:0} dB";
}
