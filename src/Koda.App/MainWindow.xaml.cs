using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Koda.App.Services;
using Koda.App.Windows;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Core.Mapping;
using Koda.Core.Protocol;
using Koda.Windows.Integration;
using Color = System.Windows.Media.Color;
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

    private static readonly SolidColorBrush OkBrush = new(Color.FromRgb(0x46, 0xB8, 0x7A));
    private static readonly SolidColorBrush WarnBrush = new(Color.FromRgb(0xDD, 0xA0, 0x3E));
    private static readonly SolidColorBrush ErrBrush = new(Color.FromRgb(0xD9, 0x4C, 0x4C));
    private static readonly SolidColorBrush AccentBrush = new(Color.FromRgb(0xE5, 0x59, 0x3C));
    private static readonly SolidColorBrush MutedBrush = new(Color.FromRgb(0x5B, 0x62, 0x6E));

    private readonly KodaController _controller;
    private readonly VoiceHudWindow _hud;
    private readonly DispatcherTimer _noticeTimer;
    private bool _suppressUiEvents;
    private bool _forceClose;

    public MainWindow(KodaController controller, VoiceHudWindow hud)
    {
        _controller = controller;
        _hud = hud;
        _suppressUiEvents = true;
        InitializeComponent();

        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); NoticeBanner.Visibility = Visibility.Collapsed; };

        PopulateDropdowns();
        BindControllerEvents();
        LoadConfigIntoUi();
        SelectButton(G9N9NButton.Netflix);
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

    public void PopulateMockPreviewState()
    {
        HeaderBleDot.Fill = OkBrush;
        HeaderRemoteText.Text = "Chromecast Remote";
        HeaderMetaText.Text = "0x011B · 86%";
        DotBle.Fill = OkBrush;
        DotEtw.Fill = OkBrush;
        DotAudio.Fill = OkBrush;
        PhaseBadgeText.Text = "就绪 · 16 kHz";
        LiveLevelFill.Width = 54;
        RemoteCanvas.SetHardwareStatus(connected: true, recording: false);
        MetricOpenMs.Text = "42 ms";
        MetricCloseMs.Text = "68 ms";
        MetricPeak.Text = "0.74";
        MetricHeals.Text = "0";
        DiagAudioText.Text = "VB-CABLE 就绪 (48000Hz 2ch)";
        DiagEtwText.Text = "已绑定 ACL · 4 ms 高精度轮询";
        DiagUsbText.Text = "HIDMaestro USB/IP 就绪";
        DiagFirmwareText.Text = "FW 26.5 · Rev 0x011B · 电量 86%";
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
            new(NativeVoiceMode.SmartToggle, "智能切换（短按免提开关 / 长按松手即停）"),
            new(NativeVoiceMode.HoldToTalk, "纯按住说话（按住录音，松手立即停止）")
        };

        ComboEngine.ItemsSource = new ChoiceItem<DictationEngine>[]
        {
            new(DictationEngine.WeChatInput, "微信输入法"),
            new(DictationEngine.DoubaoInput, "豆包输入法"),
            new(DictationEngine.WindowsDictation, "Windows 系统听写"),
            new(DictationEngine.Custom, "自定义听写工具")
        };

        ComboTriggerStyle.ItemsSource = new ChoiceItem<DictationTriggerStyle>[]
        {
            new(DictationTriggerStyle.ClickToToggle, "单击切换（开始按一次，结束再按一次）"),
            new(DictationTriggerStyle.HoldToTalk, "按住触发（录音期间持续按住快捷键）")
        };

        ComboAutoStop.ItemsSource = new ChoiceItem<int>[]
        {
            new(2, "2 分钟"),
            new(5, "5 分钟（推荐）"),
            new(10, "10 分钟"),
            new(0, "不限制（自动续期）")
        };
    }

    private void BindControllerEvents()
    {
        RemoteCanvas.ButtonSelected += SelectButton;

        _controller.StateChanged += () => Dispatcher.BeginInvoke(RefreshStatusUi);
        _controller.RemoteButtonActivity += (btn, down) => Dispatcher.BeginInvoke(() => RemoteCanvas.SetButtonPressed(btn, down));
        _controller.AudioLevelChanged += lvl => Dispatcher.BeginInvoke(() =>
        {
            double maxW = 148;
            LiveLevelFill.Width = Math.Clamp(lvl, 0f, 1f) * maxW;
            if (_hud.IsVisible) _hud.UpdateLevel(lvl);
        });
        _controller.VoicePhaseChanged += phase => Dispatcher.BeginInvoke(() => OnVoicePhaseUpdated(phase));
        _controller.NoticeRaised += msg => Dispatcher.BeginInvoke(() => ShowNotice(msg));
        KodaLog.EntryAdded += _ => Dispatcher.BeginInvoke(RefreshLogTail);
    }

    private void LoadConfigIntoUi()
    {
        _suppressUiEvents = true;
        try
        {
            var cfg = _controller.Config;
            ToggleMapping.IsChecked = cfg.CustomMappingEnabled;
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
            ToggleVoiceHud.IsChecked = cfg.ShowVoiceHud;
            ToggleStartup.IsChecked = StartupRegistry.IsEnabled();
            ToggleTrayClose.IsChecked = cfg.MinimizeToTrayOnClose;
            RemoteCanvas.UpdateFromConfig(cfg);
        }
        finally
        {
            _suppressUiEvents = false;
        }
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
                FastPathChip.Visibility = Visibility.Collapsed;
                SelectedBtnSub.Text = "物理 ATVV 语音键 · 自动抑制 Windows F5 残留按键";
                return;
            }

            PanelAssistantInfo.Visibility = Visibility.Collapsed;
            PanelButtonEditor.Visibility = Visibility.Visible;

            var binding = _controller.Config.GetOrCreateBinding(button);
            FastPathChip.Visibility = binding.IsPureSmartVoice ? Visibility.Visible : Visibility.Collapsed;
            SelectedBtnSub.Text = $"单击：{ActionCatalog.Summarize(binding.SingleClick)}   ·   长按：{ActionCatalog.Summarize(binding.LongPress)}";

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
                box.ToolTip = "点击此处后直接按下组合键，例如 Ctrl+Shift+K";
                break;
            case ActionKind.TextSnippet:
                box.Visibility = Visibility.Visible;
                box.Text = spec.Text ?? string.Empty;
                box.Tag = "text";
                box.ToolTip = "输入要自动键入的文本内容";
                break;
            case ActionKind.OpenUrl:
                box.Visibility = Visibility.Visible;
                box.Text = spec.Url ?? string.Empty;
                box.Tag = "url";
                box.ToolTip = "输入 https:// 开头的网址";
                break;
            default:
                box.Visibility = Visibility.Collapsed;
                box.Text = string.Empty;
                box.Tag = null;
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

        FastPathChip.Visibility = updated.IsPureSmartVoice ? Visibility.Visible : Visibility.Collapsed;
        SelectedBtnSub.Text = $"单击：{ActionCatalog.Summarize(updated.SingleClick)}   ·   长按：{ActionCatalog.Summarize(updated.LongPress)}";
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

    private void OnShortcutBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || !Equals(box.Tag, "shortcut")) return;
        if (TryCaptureShortcut(e, out string chord))
        {
            box.Text = chord;
            e.Handled = true;
        }
    }

    private void OnDictationShortcutKeyDown(object sender, KeyEventArgs e)
    {
        if (TryCaptureShortcut(e, out string chord))
        {
            BoxDictationShortcut.Text = chord;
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

    private static bool TryCaptureShortcut(KeyEventArgs e, out string formatted)
    {
        formatted = string.Empty;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Back or Key.Tab) return false;

        var parts = new List<string>();
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

        bool isModKey = key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;
        if (!isModKey)
        {
            parts.Add(FormatWpfKey(key));
        }
        else if (parts.Count < 2)
        {
            return false;
        }

        if (parts.Count == 0) return false;
        formatted = string.Join("+", parts);
        return true;
    }

    private static string FormatWpfKey(Key key) => key switch
    {
        Key.Return => "Enter",
        Key.Escape => "Esc",
        Key.Prior => "PageUp",
        Key.Next => "PageDown",
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        _ => key.ToString()
    };

    private void OnNativeVoiceModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (ComboNativeVoiceMode.SelectedItem is ChoiceItem<NativeVoiceMode> item)
            _controller.ConfigStore.Update(c => c.Voice.NativeVoiceMode = item.Value);
    }

    private void OnMappingToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _controller.ConfigStore.Update(c => c.CustomMappingEnabled = ToggleMapping.IsChecked == true);
    }

    private void OnResetBindingsClick(object sender, RoutedEventArgs e)
    {
        _controller.ResetBindingsToDefault();
        RemoteCanvas.UpdateFromConfig(_controller.Config);
        SelectButton(RemoteCanvas.SelectedButton);
        ShowNotice("已恢复 G9N9N 默认按键映射");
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
            c.ShowVoiceHud = ToggleVoiceHud.IsChecked == true;
        });
    }

    private void OnSystemSwitchChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender == ToggleStartup)
            _controller.ApplyStartupSetting(ToggleStartup.IsChecked == true);
        else if (sender == ToggleTrayClose)
            _controller.ConfigStore.Update(c => c.MinimizeToTrayOnClose = ToggleTrayClose.IsChecked == true);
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
    }

    private void OnVoicePhaseUpdated(VoicePhase phase)
    {
        bool recording = phase is VoicePhase.Opening or VoicePhase.Streaming;
        RemoteCanvas.SetHardwareStatus(_controller.Link.IsReady, recording);

        PhaseBadgeText.Text = phase switch
        {
            VoicePhase.Opening => "正在开麦…",
            VoicePhase.Streaming => "正在录音",
            VoicePhase.Draining => "收尾中…",
            _ => _controller.Link.IsReady ? "就绪 · 16 kHz" : "等待遥控器"
        };
        PhaseBadgeText.Foreground = recording ? AccentBrush : new SolidColorBrush(Color.FromRgb(0x8D, 0x95, 0xA2));

        if (phase == VoicePhase.Streaming && _controller.Config.ShowVoiceHud)
            _hud.ShowListening("聆听中");
        else if (phase == VoicePhase.Idle)
        {
            LiveLevelFill.Width = 0;
            _hud.HideHud();
        }
    }

    private void RefreshStatusUi()
    {
        bool connected = _controller.Link.IsReady;
        bool recording = _controller.Link.Phase is VoicePhase.Opening or VoicePhase.Streaming;

        HeaderBleDot.Fill = recording ? AccentBrush : (connected ? OkBrush : MutedBrush);
        HeaderRemoteText.Text = connected
            ? _controller.Link.ConnectedName
            : (_controller.Config.Remote?.Name ?? "未连接 G9N9N");

        var metaParts = new List<string>();
        if (_controller.Link.ProductVersion is ushort pv) metaParts.Add($"0x{pv:X4}");
        if (_controller.Link.BatteryPercent >= 0) metaParts.Add($"{_controller.Link.BatteryPercent}%");
        HeaderMetaText.Text = string.Join(" · ", metaParts);

        DotBle.Fill = connected ? OkBrush : MutedBrush;
        DotEtw.Fill = _controller.IsEtwBound ? OkBrush : (_controller.IsEtwRunning ? WarnBrush : MutedBrush);
        DotAudio.Fill = _controller.AudioHealth == AudioHealthState.Ready ? OkBrush : ErrBrush;

        RemoteCanvas.SetHardwareStatus(connected, recording);

        if (_controller.LastTelemetry is { } t)
        {
            MetricOpenMs.Text = $"{t.OpenLatencyMs} ms";
            MetricCloseMs.Text = $"{t.CloseLatencyMs} ms";
            MetricPeak.Text = $"{t.PeakLevel:F2}";
        }
        MetricHeals.Text = _controller.SilentHealCount.ToString();

        DiagAudioText.Text = _controller.AudioHealthDetail;
        DiagEtwText.Text = _controller.IsEtwBound
            ? "已绑定 ACL · 4 ms 高精度轮询"
            : (_controller.IsEtwRunning ? "已启动，等待遥控器响应" : "未启动");
        DiagUsbText.Text = _controller.IsUsbKeyboardReady ? "HIDMaestro USB/IP 就绪" : "SendInput 回退模式";
        DiagFirmwareText.Text = connected
            ? $"FW {_controller.Link.FirmwareRevision ?? "-"} · Rev 0x{_controller.Link.ProductVersion ?? 0:X4} · 电量 {(_controller.Link.BatteryPercent >= 0 ? $"{_controller.Link.BatteryPercent}%" : "-")}"
            : "等待遥控器连接";
    }

    private void RefreshLogTail()
    {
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
        LogTailBox.ScrollToEnd();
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

    private void OnRefreshHealthClick(object sender, RoutedEventArgs e)
    {
        _controller.RefreshAudioHealth();
        ShowNotice($"自检完成：{_controller.AudioHealthDetail}");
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
        if (_controller.Config.MinimizeToTrayOnClose) Hide();
        else ForceExit();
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

    private static void SelectChoice<T>(System.Windows.Controls.ComboBox combo, T value)
    {
        if (combo.ItemsSource is IEnumerable<ChoiceItem<T>> items)
        {
            combo.SelectedItem = items.FirstOrDefault(i => EqualityComparer<T>.Default.Equals(i.Value, value));
        }
    }

    private static string FormatGain(double db) => db >= 0 ? $"+{db:0} dB" : $"{db:0} dB";
}
