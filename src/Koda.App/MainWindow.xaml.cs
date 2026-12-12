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
using Koda.Core.Localization;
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

        KodaStrings.Apply(_controller.Config.Language);
        PopulateDropdowns();
        BindControllerEvents();
        ApplyLocalization();
        LoadConfigIntoUi();
        SelectButton(G9N9NButton.Netflix);
        UpdateThemeUi(ThemeManager.CurrentTheme);
        UpdateLanguageUi(KodaStrings.CurrentLanguage);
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
        HeaderMetaText.Text = "86%";
        HeaderRecordingPill.Visibility = Visibility.Collapsed;
        DotBle.Fill = Res("OkBrush");
        DotEtw.Fill = Res("OkBrush");
        DotAudio.Fill = Res("OkBrush");
        PhaseDot.Visibility = Visibility.Collapsed;
        PhaseBadgeText.Text = KodaStrings.T("就绪", "Ready");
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
            KodaStrings.T("当前音量合适（估算峰值 74%）", "Level looks good (est. peak 74%)")));
        DiagAudioText.Text = KodaStrings.T("VB-CABLE 就绪", "VB-CABLE ready");
        DiagEtwText.Text = KodaStrings.T("已就绪（4 ms 低延迟）", "Ready (4 ms low-latency)");
        DiagUsbText.Text = KodaStrings.T("虚拟键盘驱动就绪", "Virtual keyboard ready");
        DiagFirmwareText.Text = KodaStrings.T("固件 0.0.1 · 电量 86% (0x011B)", "FW 0.0.1 · Battery 86% (0x011B)");
        LogTailBox.Text =
            "[23:18:02.114] [INFO] [BLE] Connected 'Chromecast Remote' (0x3991F5556026), frame=247B, ATVV=0x0100\n" +
            "[23:18:02.152] [INFO] [BLE] Hardware info: mfr='zhuhai_jieli', fw='0.0.1', vid=0x18D1, pid=0x9450, ver=0x011B\n" +
            "[23:18:02.248] [INFO] [ETW] BthPort ETW receiver started (Koda_BthEtw_S1, flush=4ms)\n" +
            "[23:18:02.410] [INFO] [ETW] Bound G9N9N 0x3991F5556026 -> ACL 0x0040 (ATT 0x01)\n" +
            "[23:19:15.042] [INFO] [BLE] Voice streaming started (Button:Netflix, open=16ms)\n" +
            "[23:19:21.310] [INFO] [BLE] Voice ended (Button:Netflix, open=16ms, close=68ms, pkts=312, peak=0.74, rawPeak=0.23, renewals=0, heal=False)";
    }

    private void PopulateDropdowns()
    {
        var singleItems = ActionCatalog.All
            .Where(d => d.Kind != ActionKind.RepeatSingleClick)
            .Select(d => new ActionItem(d.Kind, d.LocalizedLabel))
            .ToList();

        var doubleItems = ActionCatalog.All
            .Where(d => d.Kind != ActionKind.RepeatSingleClick)
            .Select(d => new ActionItem(d.Kind, d.LocalizedLabel))
            .ToList();

        var longItems = ActionCatalog.All
            .Select(d => new ActionItem(d.Kind, d.LocalizedLabel))
            .ToList();

        ComboSingle.ItemsSource = singleItems;
        ComboDouble.ItemsSource = doubleItems;
        ComboLong.ItemsSource = longItems;

        ComboNativeVoiceMode.ItemsSource = new ChoiceItem<NativeVoiceMode>[]
        {
            new(NativeVoiceMode.SmartToggle, KodaStrings.T("智能语音（按一下说话 / 按住说话）", "Smart Voice (Tap / Hold to Talk)")),
            new(NativeVoiceMode.HoldToTalk, KodaStrings.T("按住说话", "Hold to Talk"))
        };

        ComboEngine.ItemsSource = new ChoiceItem<DictationEngine>[]
        {
            new(DictationEngine.WeChatInput, KodaStrings.EngineName(DictationEngine.WeChatInput)),
            new(DictationEngine.DoubaoInput, KodaStrings.EngineName(DictationEngine.DoubaoInput)),
            new(DictationEngine.WindowsDictation, KodaStrings.EngineName(DictationEngine.WindowsDictation)),
            new(DictationEngine.Custom, KodaStrings.EngineName(DictationEngine.Custom))
        };

        ComboTriggerStyle.ItemsSource = new ChoiceItem<DictationTriggerStyle>[]
        {
            new(DictationTriggerStyle.ClickToToggle, KodaStrings.T("按一下开始、再按一下结束（微信输入法 / 系统语音输入）", "Tap to Start / Stop (WeChat Input / Windows Voice Typing)")),
            new(DictationTriggerStyle.HoldToTalk, KodaStrings.T("录音期间持续按住快捷键（豆包输入法）", "Hold Shortcut While Recording (Doubao Input)"))
        };

        ComboAutoStop.ItemsSource = new ChoiceItem<int>[]
        {
            new(2, KodaStrings.T("2 分钟", "2 min")),
            new(5, KodaStrings.T("5 分钟", "5 min")),
            new(10, KodaStrings.T("10 分钟", "10 min")),
            new(0, KodaStrings.T("不限制时长", "Unlimited"))
        };
    }

    private void BindControllerEvents()
    {
        RemoteCanvas.ButtonSelected += OnRemoteCanvasButtonSelected;
        StateChanged += OnWindowStateChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        KodaStrings.LanguageChanged += OnLanguageChanged;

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
        KodaStrings.LanguageChanged -= OnLanguageChanged;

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
            ShowNotice(KodaStrings.T($"遥控器连接故障：{detail}", $"Remote connection error: {detail}"));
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
        BtnThemeToggle.ToolTip = isLight
            ? KodaStrings.T("切换为深色主题", "Switch to Dark theme")
            : KodaStrings.T("切换为浅色主题", "Switch to Light theme");

        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        RadioThemeDark.IsChecked = !isLight;
        RadioThemeLight.IsChecked = isLight;
        _suppressUiEvents = prev;
    }

    private void UpdateLanguageUi(AppLanguage language)
    {
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        RadioLangZh.IsChecked = language == AppLanguage.ZhCn;
        RadioLangEn.IsChecked = language == AppLanguage.EnUs;
        _suppressUiEvents = prev;
    }

    private void OnLanguageChanged(AppLanguage language)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateLanguageUi(language);
            ApplyLocalization();
            if (_mockPreviewMode) ApplyMockPreviewVisuals();
            else RefreshStatusUi();
        });
    }

    private void OnLanguageRadioChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var next = RadioLangEn.IsChecked == true ? AppLanguage.EnUs : AppLanguage.ZhCn;
        _controller.ConfigStore.Update(c => c.Language = next);
        KodaStrings.Apply(next);
    }

    public void ApplyLocalization()
    {
        // Header & Chrome
        TabRemote.Content = KodaStrings.T("遥控器", "Remote");
        TabVoice.Content = KodaStrings.T("语音", "Voice");
        TabDiag.Content = KodaStrings.T("设置", "Settings");
        HeaderRecordingPill.ToolTip = KodaStrings.T("正在采集遥控器语音", "Streaming audio from remote microphone");
        BtnMinimize.ToolTip = KodaStrings.T("最小化", "Minimize");
        BtnDismissNotice.ToolTip = KodaStrings.T("关闭提示", "Dismiss");
        UpdateThemeUi(ThemeManager.CurrentTheme);
        UpdateCloseButtonTooltip(_controller.Config.MinimizeToTrayOnClose);

        // Left Telemetry Strip
        BtnReconnect.Content = KodaStrings.T("重连", "Reconnect");
        LblSubBle.Text = KodaStrings.T("蓝牙连接", "BLE Link");
        LblSubEtw.Text = KodaStrings.T("按键监听", "Key Hook");
        LblSubAudio.Text = KodaStrings.T("虚拟麦克风", "Virtual Mic");
        StatusBlePanel.ToolTip = KodaStrings.T("遥控器蓝牙连接状态（绿=已连接，黄=连接中，灰=未连接，红=异常）", "BLE remote connection status (green=connected, yellow=connecting, gray=idle, red=error)");
        StatusEtwPanel.ToolTip = KodaStrings.T("遥控器按键捕获通道状态（4 ms 低延迟监听）", "ETW BLE HID packet capture status (4 ms low-latency)");
        StatusAudioPanel.ToolTip = KodaStrings.T("VB-CABLE 虚拟麦克风通道状态", "VB-CABLE virtual microphone audio path status");

        // View 1: Remote Mapping
        LblRemoteSection.Text = KodaStrings.T("按键映射", "BUTTON MAPPING");
        LblEnableMapping.Text = KodaStrings.T("启用按键映射", "Enable Mapping");
        MappingTogglePanel.ToolTip = KodaStrings.T("关闭后暂时停用所有自定义按键映射（不影响遥控器自带语音键）", "Temporarily pause custom button mappings (hardware Assistant key still works)");
        LblAssistantTitle.Text = KodaStrings.T("遥控器自带语音键", "Built-in Assistant Key");
        LblAssistantDesc.Text = KodaStrings.T(
            "这颗键由遥控器硬件直接唤起麦克风，不能改成其他普通按键；可以在下方选择它的录音方式：",
            "This key triggers the remote microphone in hardware and cannot be remapped to ordinary shortcuts. Choose its voice mode below:");
        LblTriggerSingle.Text = KodaStrings.T("单击", "Single Click");
        LblTriggerSingleSub.Text = KodaStrings.T("Single", "TAP");
        LblTriggerDouble.Text = KodaStrings.T("双击", "Double Click");
        LblTriggerDoubleSub.Text = KodaStrings.T("Double", "DOUBLE");
        LblTriggerLong.Text = KodaStrings.T("长按", "Long Press");
        LblTriggerLongSub.Text = KodaStrings.T("Hold", "HOLD");
        BtnResetBindings.Content = KodaStrings.T("恢复默认", "Reset Defaults");

        // View 2: Voice Settings
        LblVoiceSection.Text = KodaStrings.T("语音输入设置", "VOICE & DICTATION");
        LblVoiceTitle.Text = KodaStrings.T("语音输入", "Voice Input");
        LblVoiceEngine.Text = KodaStrings.T("语音输入法", "Dictation App");
        LblVoiceShortcut.Text = KodaStrings.T("输入法快捷键", "App Shortcut");
        TextBoxAssist.SetPlaceholder(BoxDictationShortcut, KodaStrings.T(
            "点击此处按住组合键（如 Ctrl+Shift+Win）松手录入，Backspace 清空",
            "Click and press shortcut (e.g. Win+H), Backspace to clear"));
        BoxDictationShortcut.ToolTip = KodaStrings.T(
            "点击输入框，按住输入法的语音快捷键（如 Ctrl+Shift+Win）松手即可录入，按 Backspace 清空",
            "Click here, hold your dictation app shortcut (e.g. Win+H), then release; press Backspace to clear");
        LblVoiceTriggerStyle.Text = KodaStrings.T("输入法唤起方式", "App Trigger Mode");
        LblVoiceTriggerStyle.ToolTip = KodaStrings.T("对应电脑端输入法自身的快捷键规则，不影响遥控器手势", "Matches how your desktop dictation app responds to its hotkey");
        LblVoiceTriggerHint.Text = KodaStrings.T(
            "提示：以上是电脑端输入法软件本身的快捷键规则（微信输入法为按一下开/关），不影响遥控器手势；遥控器始终同时支持按一下说话与按住说话。",
            "Note: This matches your desktop dictation app's hotkey style. Your remote always supports both tap-to-talk and hold-to-talk.");
        LblMicGain.Text = KodaStrings.T("麦克风增益", "Mic Gain");
        LblMicGain.ToolTip = KodaStrings.T("调整麦克风放大倍数，内置防爆音保护；录音后会自动给出建议值", "Adjust microphone gain with built-in soft peak limiting and automatic level advice");
        LblHoldThreshold.Text = KodaStrings.T("长按判定时长", "Hold Threshold");
        LblHoldThreshold.ToolTip = KodaStrings.T("按住超过该时长视为「按住说话」（松手即停），短于该时长视为「按一下说话」（再按一下停止）", "Presses longer than this act as hold-to-talk; shorter taps toggle recording");
        LblAutoStop.Text = KodaStrings.T("单次最长录音", "Max Recording");
        LblSilentHealTitle.Text = KodaStrings.T("无声异常自动恢复", "Auto-Recover Silent Stream");
        LblSilentHealDesc.Text = KodaStrings.T(
            "开始录音后若收不到声音或虚拟麦克风被静音，自动重新激活麦克风，不打断当前语音输入",
            "Automatically re-triggers the mic and unmutes VB-CABLE if audio starts silent, without interrupting dictation");

        // View 3: Diagnostics & System
        LblDiagSection.Text = KodaStrings.T("设备状态与系统设置", "DIAGNOSTICS & PREFERENCES");
        LblDiagTitle.Text = KodaStrings.T("状态与设置", "Status & Settings");
        BtnRecheck.Content = KodaStrings.T("重新检测", "Recheck");
        BtnOpenLogs.Content = KodaStrings.T("打开日志目录", "Open Logs");
        LblMetricOpen.Text = KodaStrings.T("开麦耗时", "MIC OPEN");
        TileOpenMs.ToolTip = KodaStrings.T("最近一次按下语音键到麦克风就绪的耗时", "Time from button press to remote microphone ready");
        LblMetricClose.Text = KodaStrings.T("结束耗时", "MIC CLOSE");
        TileCloseMs.ToolTip = KodaStrings.T("最近一次停止录音到音频发送完毕的耗时", "Time from stop trigger to final audio drain");
        LblMetricPeak.Text = KodaStrings.T("最大音量", "PEAK LEVEL");
        TilePeak.ToolTip = KodaStrings.T("最近一次录音检测到的最高音量百分比", "Peak audio level recorded during the last voice session");
        LblMetricHeals.Text = KodaStrings.T("自动恢复", "SELF-HEALS");
        TileHeals.ToolTip = KodaStrings.T("本次运行中自动修复无声异常的次数", "Automatic silent-stream recoveries during this run");
        LblDiagAudio.Text = KodaStrings.T("虚拟麦克风 (VB-CABLE)", "Virtual Mic (VB-CABLE)");
        LblDiagEtw.Text = KodaStrings.T("按键监听通道", "Key Capture (ETW)");
        LblDiagUsb.Text = KodaStrings.T("快捷键发送通道", "Shortcut Injector");
        LblDiagRemote.Text = KodaStrings.T("遥控器信息", "Remote Info");
        LblPrefTheme.Text = KodaStrings.T("界面外观", "Appearance");
        RadioThemeDark.Content = KodaStrings.T("深色", "Dark");
        RadioThemeLight.Content = KodaStrings.T("浅色", "Light");
        LblPrefLang.Text = KodaStrings.T("界面语言", "Language");
        LblPrefStartup.Text = KodaStrings.T("开机自动启动（静默驻留托盘）", "Launch at Windows Startup (Tray)");
        LblPrefTrayClose.Text = KodaStrings.T("关闭主窗口时最小化到托盘", "Minimize to Tray on Close");
        LblLogTitle.Text = KodaStrings.T("运行日志", "LIVE LOG");

        // Refresh dropdown item labels & re-select current values cleanly
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            PopulateDropdowns();
            var cfg = _controller.Config;
            SelectChoice(ComboNativeVoiceMode, cfg.Voice.NativeVoiceMode);
            SelectChoice(ComboEngine, cfg.Voice.Engine);
            SelectChoice(ComboTriggerStyle, cfg.Voice.TriggerStyle);
            SelectChoice(ComboAutoStop, cfg.Voice.AutoStopMinutes);
            SelectButton(RemoteCanvas.SelectedButton);
            RemoteCanvas.UpdateFromConfig(cfg);
            RefreshGainAdviceUi();
        }
        finally
        {
            _suppressUiEvents = prev;
        }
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
                TextBoxAssist.SetPlaceholder(box, KodaStrings.T("点击后按下组合键，如 Ctrl+Shift+K（Backspace 清空）", "Click and press shortcut, e.g. Ctrl+Shift+K (Backspace to clear)"));
                box.ToolTip = KodaStrings.T("点击此处后直接按下组合键，例如 Ctrl+Shift+K（按 Backspace 清空）", "Click here and press a shortcut chord, e.g. Ctrl+Shift+K (Backspace to clear)");
                break;
            case ActionKind.TextSnippet:
                box.Visibility = Visibility.Visible;
                box.Text = spec.Text ?? string.Empty;
                box.Tag = "text";
                TextBoxAssist.SetPlaceholder(box, KodaStrings.T("输入按下后要自动键入的文本…", "Enter text to type when triggered…"));
                box.ToolTip = KodaStrings.T("输入要自动键入的文本内容", "Text to insert automatically");
                break;
            case ActionKind.OpenUrl:
                box.Visibility = Visibility.Visible;
                box.Text = spec.Url ?? string.Empty;
                box.Tag = "url";
                TextBoxAssist.SetPlaceholder(box, KodaStrings.T("输入 https:// 开头的网址…", "Enter URL starting with https://…"));
                box.ToolTip = KodaStrings.T("输入 https:// 开头的网址", "URL starting with https://");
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
        ShowNotice(KodaStrings.T("已恢复默认按键映射", "Button mappings reset to defaults"));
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
        string formatted = FormatGain(SliderGain.Value);
        ShowNotice(KodaStrings.T($"已将麦克风增益调整为 {formatted}", $"Microphone gain set to {formatted}"));
    }

    private void RefreshGainAdviceUi()
    {
        if (_mockPreviewMode || TextGainAdvice == null) return;
        ApplyGainAdviceVisual(_controller.CurrentGainAdvice);
    }

    internal void ApplyGainAdviceVisual(GainAdvice advice)
    {
        if (TextGainAdvice == null || GainAdviceDot == null || BtnApplyGainAdvice == null) return;

        _pendingRecommendedGainDb = advice.RecommendedDb;
        TextGainAdvice.Text = KodaStrings.FormatGainAdvice(advice);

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
            BtnApplyGainAdvice.Content = KodaStrings.T($"应用 {FormatGain(recDb)}", $"Apply {FormatGain(recDb)}");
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
            BtnClose.ToolTip = minimizeToTray
                ? KodaStrings.T("隐藏到托盘", "Hide to tray")
                : KodaStrings.T("退出 Koda", "Exit Koda");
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
            VoicePhase.Opening => KodaStrings.T("开麦中…", "Opening…"),
            VoicePhase.Streaming => KodaStrings.T("录音中", "Live"),
            VoicePhase.Draining => KodaStrings.T("收尾中…", "Ending…"),
            _ => KodaStrings.T("录音中", "Live")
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
        VoicePhase.Opening => KodaStrings.T("正在开麦…", "Opening mic…"),
        VoicePhase.Streaming => KodaStrings.T("正在录音", "Recording"),
        VoicePhase.Draining => KodaStrings.T("收尾中…", "Finishing…"),
        _ => isReady
            ? KodaStrings.T("就绪", "Ready")
            : connState switch
            {
                ConnectionState.Connecting => KodaStrings.T("正在连接…", "Connecting…"),
                ConnectionState.Error => KodaStrings.T("连接故障", "Link error"),
                _ => KodaStrings.T("未连接", "Disconnected")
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
                ? $"{_controller.Link.BatteryPercent}%"
                : string.Empty;
            var tipParts = new List<string> { KodaStrings.T($"遥控器已连接 · {_controller.Link.ConnectedName}", $"Connected · {_controller.Link.ConnectedName}") };
            if (_controller.Link.BatteryPercent >= 0)
                tipParts.Add(KodaStrings.T($"电量 {_controller.Link.BatteryPercent}%", $"Battery {_controller.Link.BatteryPercent}%"));
            if (!string.IsNullOrWhiteSpace(_controller.Link.FirmwareRevision))
                tipParts.Add(KodaStrings.T($"固件 {_controller.Link.FirmwareRevision}", $"FW {_controller.Link.FirmwareRevision}"));
            if (_controller.Link.ProductVersion is ushort pv)
                tipParts.Add(KodaStrings.T($"硬件 0x{pv:X4}", $"REV 0x{pv:X4}"));
            HeaderStatusPill.ToolTip = string.Join(" · ", tipParts);
        }
        else
        {
            HeaderRemoteText.Text = connState switch
            {
                ConnectionState.Connecting => KodaStrings.T("正在连接遥控器…", "Connecting…"),
                ConnectionState.Error => KodaStrings.T("遥控器连接故障", "Connection error"),
                _ => KodaStrings.T("未连接遥控器", "Remote disconnected")
            };
            HeaderMetaText.Text = string.Empty;
            HeaderStatusPill.ToolTip = string.IsNullOrWhiteSpace(_controller.Link.ConnectionDetail)
                ? KodaStrings.T("遥控器未连接，请按遥控器任意键唤醒或点击重连", "Remote disconnected — press any remote button to wake or click Reconnect")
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

        string localizedAudioDetail = KodaStrings.FormatAudioHealth(_controller.AudioHealth, _controller.AudioHealthDetail);
        DiagAudioText.Text = localizedAudioDetail;
        DiagAudioText.ToolTip = localizedAudioDetail;
        DiagEtwText.Text = _controller.IsEtwBound
            ? KodaStrings.T("已就绪（4 ms 低延迟）", "Ready (4 ms low-latency)")
            : (_controller.IsEtwRunning
                ? KodaStrings.T("已启动，等待遥控器响应", "Running, waiting for remote")
                : KodaStrings.T("未启动", "Stopped"));
        DiagEtwText.ToolTip = DiagEtwText.Text;
        DiagUsbText.Text = _controller.IsUsbKeyboardReady
            ? KodaStrings.T("虚拟键盘驱动就绪", "Virtual keyboard ready")
            : KodaStrings.T("系统按键模式", "System SendInput fallback");
        string batText = _controller.Link.BatteryPercent >= 0 ? $"{_controller.Link.BatteryPercent}%" : "-";
        DiagFirmwareText.Text = connected
            ? KodaStrings.T(
                $"固件 {_controller.Link.FirmwareRevision ?? "-"} · 电量 {batText}",
                $"FW {_controller.Link.FirmwareRevision ?? "-"} · Battery {batText}")
            : KodaStrings.T("等待连接", "Waiting for remote");
        DiagFirmwareText.ToolTip = connected && _controller.Link.ProductVersion is ushort ver
            ? KodaStrings.T($"{DiagFirmwareText.Text}（硬件 0x{ver:X4}）", $"{DiagFirmwareText.Text} (REV 0x{ver:X4})")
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

    internal void ShowNotice(string message)
    {
        NoticeText.Text = message;
        NoticeBanner.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void OnDismissNoticeClick(object sender, RoutedEventArgs e)
    {
        _noticeTimer.Stop();
        NoticeBanner.Visibility = Visibility.Collapsed;
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        BtnReconnect.IsEnabled = false;
        try { await _controller.ReconnectNowAsync(); }
        finally { BtnReconnect.IsEnabled = true; }
    }

    private async void OnRefreshHealthClick(object sender, RoutedEventArgs e)
    {
        BtnRecheck.IsEnabled = false;
        try
        {
            await Task.Run(() => _controller.RefreshAudioHealth());
            if (!_controller.Link.IsReady)
                await _controller.ReconnectNowAsync();
            else
                await _controller.Link.RefreshBatteryAsync();
            RefreshStatusUi();
            string audioStatus = KodaStrings.FormatAudioHealth(_controller.AudioHealth, _controller.AudioHealthDetail);
            string linkStatus = _controller.Link.IsReady
                ? KodaStrings.T("遥控器已连接", "Remote connected")
                : KodaStrings.T("遥控器未连接", "Remote disconnected");
            ShowNotice(KodaStrings.T($"检测完成：{audioStatus} · {linkStatus}", $"Check complete: {audioStatus} · {linkStatus}"));
        }
        finally
        {
            BtnRecheck.IsEnabled = true;
        }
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
