using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Koda.App.Services;
using Koda.App.Windows;
using Koda.Core.Audio;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Localization;
using Koda.Core.Mapping;
using Koda.Core.Protocol;
using Application = System.Windows.Application;

namespace Koda.App;

public partial class App : Application
{
    private const string MutexName = @"Local\Koda.App.SingleInstance";
    private const string ShowEventName = @"Local\Koda.App.ShowWindow";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _ipcCts;
    private Task? _ipcListenerTask;
    private KodaController? _controller;
    private TrayIconManager? _tray;
    private MainWindow? _mainWindow;
    private volatile bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless visual preview capture mode: renders Dark & Light views cleanly without touching BLE/ETW
        int previewIdx = Array.IndexOf(e.Args, "--render-preview");
        if (previewIdx >= 0 && previewIdx + 1 < e.Args.Length)
        {
            RunPreviewCapture(e.Args[previewIdx + 1]);
            Shutdown(0);
            return;
        }

        // Headless extra verification shots (recording pill, top notice overlay, gain advice states)
        int verifyIdx = Array.IndexOf(e.Args, "--render-verify");
        if (verifyIdx >= 0 && verifyIdx + 1 < e.Args.Length)
        {
            RunVerifyCapture(e.Args[verifyIdx + 1]);
            Shutdown(0);
            return;
        }

        // Automated live WPF UI self-test mode (exercises real controls, theme switching, popups, lifecycle)
        if (e.Args.Contains("--self-test-ui", StringComparer.OrdinalIgnoreCase))
        {
            int code = RunUiSelfTest();
            Shutdown(code);
            return;
        }

        _singleInstanceMutex = new Mutex(true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                    ev.Set();
                    break;
                }
                catch (WaitHandleCannotBeOpenedException) when (attempt < 2)
                {
                    Thread.Sleep(50);
                }
                catch
                {
                    break;
                }
            }
            Shutdown(0);
            return;
        }

        // Create the IPC event immediately after acquiring the single-instance mutex (before log I/O)
        // to eliminate the TOCTOU window where a secondary instance fails to open it.
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        KodaLog.Initialize();
        KodaLog.Info("App", "Koda starting");

        _ipcCts = new CancellationTokenSource();
        StartShowWindowListener(_ipcCts.Token);

        _controller = KodaController.CreateLive(Dispatcher);
        ThemeManager.Apply(_controller.Config.Theme);
        KodaStrings.Apply(_controller.Config.Language);

        _mainWindow = new MainWindow(_controller);
        _mainWindow.ExitRequested += ExitApplication;
        MainWindow = _mainWindow;

        _tray = new TrayIconManager();
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _tray.ReconnectRequested += () => { if (!_exiting) _ = _controller?.ReconnectNowAsync(); };
        _tray.MappingToggled += enabled => { if (!_exiting) _controller?.ConfigStore.Update(c => c.CustomMappingEnabled = enabled); };
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

        SyncTrayState();
        _controller.StateChanged += OnControllerStateChanged;
        _controller.ConnectionChanged += OnControllerConnectionChanged;
        _controller.VoicePhaseChanged += OnControllerVoicePhaseChanged;
        _controller.NoticeRaised += OnControllerNoticeRaised;

        _controller.StartBackgroundServices();

        bool startMinimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private void SyncTrayState()
    {
        if (_exiting) return;
        var ctrl = _controller;
        var tray = _tray;
        if (ctrl == null || tray == null) return;
        bool rec = ctrl.Link.Phase is VoicePhase.Opening or VoicePhase.Streaming;
        tray.UpdateState(ctrl.Link.ConnectionState, rec, ctrl.Config.CustomMappingEnabled);
    }

    private void OnControllerStateChanged()
    {
        if (!_exiting) Dispatcher.BeginInvoke(SyncTrayState);
    }

    private void OnControllerConnectionChanged(bool _, string __)
    {
        if (!_exiting) Dispatcher.BeginInvoke(SyncTrayState);
    }

    private void OnControllerVoicePhaseChanged(VoicePhase _)
    {
        if (!_exiting) Dispatcher.BeginInvoke(SyncTrayState);
    }

    private void OnControllerNoticeRaised(string msg)
    {
        if (_exiting) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_exiting || _tray == null) return;
            if (_mainWindow == null || !_mainWindow.IsVisible || _mainWindow.WindowState == WindowState.Minimized)
            {
                bool isErr = msg.Contains("失败") || msg.Contains("故障") || msg.Contains("异常") || msg.Contains("无响应") || msg.Contains("静音") ||
                             msg.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                             msg.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                             msg.Contains("muted", StringComparison.OrdinalIgnoreCase) ||
                             msg.Contains("silent", StringComparison.OrdinalIgnoreCase) ||
                             msg.Contains("not responding", StringComparison.OrdinalIgnoreCase) ||
                             msg.Contains("blocks", StringComparison.OrdinalIgnoreCase);
                _tray.ShowNotice(msg, isError: isErr);
            }
        });
    }

    private void RunPreviewCapture(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        string zhDir = Path.Combine(outputDir, "zh");
        Directory.CreateDirectory(zhDir);

        string tempCfg = Path.Combine(outputDir, "_preview_cfg.json");
        try
        {
            var store = new ConfigStore(tempCfg);
            var sink = new NullAudioSink();
            var link = new NullG9N9NLink();
            var etw = new Koda.Windows.Input.G9N9NEtwReceiver();
            var injector = new NullKeyInjector();
            using var ctrl = new KodaController(store, sink, link, etw, injector, Dispatcher);

            MainWindow? win = null;
            TrayMenuWindow? trayMenu = null;
            try
            {
                ThemeManager.Apply(AppThemeMode.Dark);
                KodaStrings.Apply(AppLanguage.EnUs);
                ctrl.ConfigStore.Update(c => { c.Theme = AppThemeMode.Dark; c.Language = AppLanguage.EnUs; });

                win = new MainWindow(ctrl)
                {
                    Left = -20000,
                    Top = -20000,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                win.Show();

                trayMenu = new TrayMenuWindow
                {
                    Left = -20000,
                    Top = -20000,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                trayMenu.Show();

                void CaptureLanguageSet(AppLanguage lang, string targetDir)
                {
                    KodaStrings.Apply(lang);
                    ctrl.ConfigStore.Update(c => c.Language = lang);

                    // Dark Theme captures
                    ThemeManager.Apply(AppThemeMode.Dark);
                    FlushDispatcher();
                    win.PopulateMockPreviewState();
                    FlushDispatcher();

                    RenderWindowToPng(win, "remote", Path.Combine(targetDir, "remote.png"));
                    RenderWindowToPng(win, "voice", Path.Combine(targetDir, "voice.png"));
                    RenderWindowToPng(win, "diag", Path.Combine(targetDir, "diag.png"));

                    trayMenu.UpdateState(connected: true, recording: false, mappingEnabled: true);
                    FlushDispatcher();
                    trayMenu.UpdateLayout();
                    RenderVisualToPng(trayMenu, Path.Combine(targetDir, "tray-dark.png"));

                    // Light Theme captures
                    ThemeManager.Apply(AppThemeMode.Light);
                    FlushDispatcher();
                    win.PopulateMockPreviewState();
                    FlushDispatcher();

                    RenderWindowToPng(win, "remote", Path.Combine(targetDir, "remote-light.png"));
                    RenderWindowToPng(win, "voice", Path.Combine(targetDir, "voice-light.png"));
                    RenderWindowToPng(win, "diag", Path.Combine(targetDir, "diag-light.png"));

                    trayMenu.UpdateState(connected: true, recording: false, mappingEnabled: true);
                    FlushDispatcher();
                    trayMenu.UpdateLayout();
                    RenderVisualToPng(trayMenu, Path.Combine(targetDir, "tray-light.png"));
                }

                CaptureLanguageSet(AppLanguage.EnUs, outputDir);
                CaptureLanguageSet(AppLanguage.ZhCn, zhDir);
            }
            finally
            {
                try { trayMenu?.ForceClose(); } catch { }
                try { win?.ForceExit(); } catch { }
            }
        }
        finally
        {
            try { File.Delete(tempCfg); } catch { }
        }
    }

    private void RunVerifyCapture(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        string tempCfg = Path.Combine(outputDir, "_verify_cfg.json");
        try
        {
            var store = new ConfigStore(tempCfg);
            var sink = new NullAudioSink();
            var link = new NullG9N9NLink();
            var etw = new Koda.Windows.Input.G9N9NEtwReceiver();
            var injector = new NullKeyInjector();
            using var ctrl = new KodaController(store, sink, link, etw, injector, Dispatcher);

            MainWindow? win = null;
            try
            {
                ThemeManager.Apply(AppThemeMode.Dark);
                KodaStrings.Apply(AppLanguage.ZhCn);
                ctrl.ConfigStore.Update(c => { c.Theme = AppThemeMode.Dark; c.Language = AppLanguage.ZhCn; });

                win = new MainWindow(ctrl)
                {
                    Left = -20000,
                    Top = -20000,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                win.Show();
                win.PopulateMockPreviewState();
                FlushDispatcher();

                // 1. Dark + Recording pill + Top floating notice overlay
                win.HeaderRecordingPill.Visibility = Visibility.Visible;
                win.HeaderRecordingText.Text = "录音中";
                win.ShowNotice("当前焦点在管理员权限的 Koda 窗口，Windows 安全隔离会阻止微信输入法弹出语音条；请先点击要输入文字的窗口再按语音键");
                RenderWindowToPng(win, "remote", Path.Combine(outputDir, "verify-rec-notice-dark-zh.png"));

                // 2. Light + Recording pill + Top floating notice overlay
                ThemeManager.Apply(AppThemeMode.Light);
                FlushDispatcher();
                win.PopulateMockPreviewState();
                win.HeaderRecordingPill.Visibility = Visibility.Visible;
                win.HeaderRecordingText.Text = "录音中";
                win.ShowNotice("当前焦点在管理员权限的 Koda 窗口，Windows 安全隔离会阻止微信输入法弹出语音条；请先点击要输入文字的窗口再按语音键");
                RenderWindowToPng(win, "remote", Path.Combine(outputDir, "verify-rec-notice-light-zh.png"));

                // 3. Voice tab with Apply gain advice button visible (Dark)
                win.NoticeBanner.Visibility = Visibility.Collapsed;
                win.HeaderRecordingPill.Visibility = Visibility.Collapsed;
                ThemeManager.Apply(AppThemeMode.Dark);
                FlushDispatcher();
                win.PopulateMockPreviewState();
                win.SliderGain.Value = 18;
                win.ApplyGainAdviceVisual(new GainAdvice(GainAdviceKind.TooQuiet, 24, 28, 3, string.Empty));
                RenderWindowToPng(win, "voice", Path.Combine(outputDir, "verify-voice-advice-dark-zh.png"));

                // 4. English + Recording pill + Top notice overlay (Dark)
                KodaStrings.Apply(AppLanguage.EnUs);
                ctrl.ConfigStore.Update(c => c.Language = AppLanguage.EnUs);
                FlushDispatcher();
                win.PopulateMockPreviewState();
                win.HeaderRecordingPill.Visibility = Visibility.Visible;
                win.HeaderRecordingText.Text = "Live";
                win.ShowNotice("Focus is on the elevated Koda window. Click a text input field in a normal app before triggering dictation.");
                RenderWindowToPng(win, "remote", Path.Combine(outputDir, "verify-rec-notice-dark-en.png"));

                // 5-6. Separated Smart Voice (Netflix) vs Selected (Mute) state in Light & Dark
                win.NoticeBanner.Visibility = Visibility.Collapsed;
                win.HeaderRecordingPill.Visibility = Visibility.Collapsed;
                KodaStrings.Apply(AppLanguage.ZhCn);
                ctrl.ConfigStore.Update(c => c.Language = AppLanguage.ZhCn);
                win.PopulateMockPreviewState();
                win.SelectButtonForPreview(G9N9NButton.Mute);
                FlushDispatcher();
                RenderWindowToPng(win, "remote", Path.Combine(outputDir, "verify-split-state-dark-zh.png"));

                ThemeManager.Apply(AppThemeMode.Light);
                FlushDispatcher();
                win.PopulateMockPreviewState();
                win.SelectButtonForPreview(G9N9NButton.Mute);
                FlushDispatcher();
                RenderWindowToPng(win, "remote", Path.Combine(outputDir, "verify-split-state-light-zh.png"));
            }
            finally
            {
                try { win?.ForceExit(); } catch { }
            }
        }
        finally
        {
            try { File.Delete(tempCfg); } catch { }
        }
    }

    private int RunUiSelfTest()
    {
        string tempCfg = Path.Combine(Path.GetTempPath(), $"koda_ui_selftest_{Guid.NewGuid():N}.json");
        var failures = new List<string>();
        void Assert(bool cond, string msg) { if (!cond) failures.Add(msg); }

        try
        {
            var store = new ConfigStore(tempCfg);
            var sink = new NullAudioSink();
            var link = new NullG9N9NLink();
            var etw = new Koda.Windows.Input.G9N9NEtwReceiver();
            var injector = new NullKeyInjector();
            using var ctrl = new KodaController(store, sink, link, etw, injector, Dispatcher);
            MainWindow? win = null;
            TrayMenuWindow? trayWin = null;
            try
            {
            ThemeManager.Apply(AppThemeMode.Dark);
            KodaStrings.Apply(AppLanguage.ZhCn);
            ctrl.ConfigStore.Update(c => c.Language = AppLanguage.ZhCn);
            win = new MainWindow(ctrl)
            {
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false
            };

            bool exitRaised = false;
            win.ExitRequested += () => exitRaised = true;
            win.Show();
            FlushDispatcher();

            // 1. Verify initial Remote tab state & Netflix selection
            Assert(win.SelectedBtnTitle.Text == "Netflix", $"Expected Netflix selected, got {win.SelectedBtnTitle.Text}");
            Assert(win.FindName("FastPathChip") == null, "FastPathChip must be removed");
            Assert(win.FindName("SmartVoiceHintText") == null, "SmartVoiceHintText must be removed");
            Assert(win.FindName("SelectedBtnSub") == null, "Redundant SelectedBtnSub must be removed");
            Assert(win.PhaseBadgeText.Text == "就绪", $"PhaseBadgeText should sync from Link.IsReady, got '{win.PhaseBadgeText.Text}'");
            Assert(win.RemoteCanvas.FindName("TopMicPort") == null, "TopMicPort must not be drawn on front face");
            Assert(win.RemoteCanvas.FindName("StatusLedDot") != null, "StatusLedDot must exist between Power and Input");
            Assert(win.RemoteCanvas.FindName("MicSlotPill") == null, "Legacy bottom MicSlotPill must be removed");
            Assert(win.HeaderRecordingPill.Visibility == Visibility.Collapsed, "HeaderRecordingPill must stay hidden while idle");
            Assert(win.LiveLevelTrack.Visibility != Visibility.Visible, "LiveLevelTrack must stay hidden while idle");

            // 1a. Verify Smart Voice fill and Selected border are strictly orthogonal (no overlap)
            // and neither state alters the neutral button glyph color.
            {
                var smartVoiceFill = (win.TryFindResource("RemoteSmartVoiceFill") as SolidColorBrush)?.Color;
                var keyIdleFill = (win.TryFindResource("RemoteKeyFill") as SolidColorBrush)?.Color;
                var keyIdleBorder = (win.TryFindResource("RemoteKeyBorder") as SolidColorBrush)?.Color;
                var accentColor = (win.TryFindResource("AccentBrush") as SolidColorBrush)?.Color;
                var keyGlyphStrong = (win.TryFindResource("RemoteKeyGlyphStrong") as SolidColorBrush)?.Color;
                var keyGlyph = (win.TryFindResource("RemoteKeyGlyph") as SolidColorBrush)?.Color;

                // Default Netflix is BOTH Smart Voice and Selected -> red-tinted fill + red border + neutral glyph
                Assert((win.RemoteCanvas.BtnNetflix.Background as SolidColorBrush)?.Color == smartVoiceFill,
                    "Selected Smart Voice key (Netflix) must keep RemoteSmartVoiceFill background");
                Assert((win.RemoteCanvas.BtnNetflix.BorderBrush as SolidColorBrush)?.Color == accentColor,
                    "Selected Smart Voice key (Netflix) must show AccentBrush border");
                Assert((win.RemoteCanvas.NetflixLabel.Foreground as SolidColorBrush)?.Color == keyGlyphStrong,
                    "Selected Smart Voice key (Netflix) must preserve neutral RemoteKeyGlyphStrong text color");

                // Selecting Mute (non-Smart-Voice) -> Mute gets neutral fill + red border; Netflix keeps fill + neutral border
                win.SelectButtonForPreview(G9N9NButton.Mute);
                FlushDispatcher();
                Assert((win.RemoteCanvas.BtnMute.Background as SolidColorBrush)?.Color == keyIdleFill,
                    "Selected non-Smart-Voice key (Mute) must keep neutral RemoteKeyFill background");
                Assert((win.RemoteCanvas.BtnMute.BorderBrush as SolidColorBrush)?.Color == accentColor,
                    "Selected non-Smart-Voice key (Mute) must show AccentBrush border");
                Assert(((win.RemoteCanvas.BtnMute.Child as System.Windows.Shapes.Path)?.Stroke as SolidColorBrush)?.Color == keyGlyph,
                    "Selected key (Mute) must preserve neutral RemoteKeyGlyph icon color");
                Assert((win.RemoteCanvas.BtnNetflix.Background as SolidColorBrush)?.Color == smartVoiceFill,
                    "Unselected Smart Voice key (Netflix) must show RemoteSmartVoiceFill background");
                Assert((win.RemoteCanvas.BtnNetflix.BorderBrush as SolidColorBrush)?.Color == keyIdleBorder,
                    "Unselected Smart Voice key (Netflix) must use neutral RemoteKeyBorder (not red border)");
                Assert((win.RemoteCanvas.NetflixLabel.Foreground as SolidColorBrush)?.Color == keyGlyphStrong,
                    "Unselected Smart Voice key (Netflix) must preserve neutral RemoteKeyGlyphStrong text color");

                // Restore default Netflix selection
                win.SelectButtonForPreview(G9N9NButton.Netflix);
                FlushDispatcher();
            }

            // 1b. Verify HeaderNavPill does NOT shift horizontally when HeaderRecordingPill appears/disappears (ZH)
            // and HeaderRecordingPill stays chrome-hit-testable and never overlaps HeaderNavPill at MinWidth
            Assert(WindowChrome.GetIsHitTestVisibleInChrome(win.HeaderRecordingPill),
                "HeaderRecordingPill must set WindowChrome.IsHitTestVisibleInChrome=True for tooltip");
            double origWidth = win.Width;
            win.Width = win.MinWidth;
            FlushDispatcher();
            win.UpdateLayout();
            double navXIdleZh = win.HeaderNavPill.TranslatePoint(new System.Windows.Point(0, 0), win).X;
            win.HeaderRecordingPill.Visibility = Visibility.Visible;
            FlushDispatcher();
            win.UpdateLayout();
            double navXRecZh = win.HeaderNavPill.TranslatePoint(new System.Windows.Point(0, 0), win).X;
            double recRightZh = win.HeaderRecordingPill.TranslatePoint(new System.Windows.Point(win.HeaderRecordingPill.ActualWidth, 0), win).X;
            Assert(Math.Abs(navXRecZh - navXIdleZh) < 0.5, $"HeaderNavPill shifted on recording (ZH): idle={navXIdleZh:F1}, rec={navXRecZh:F1}");
            Assert(recRightZh <= navXRecZh + 0.5, $"HeaderRecordingPill overlapped HeaderNavPill at MinWidth (ZH): recRight={recRightZh:F1}, navLeft={navXRecZh:F1}");
            win.HeaderRecordingPill.Visibility = Visibility.Collapsed;
            win.Width = origWidth;
            FlushDispatcher();

            // 1c. Verify top floating NoticeBanner causes zero layout reflow on ViewRemote and dismisses cleanly
            double remoteTopBefore = win.PanelButtonEditor.TranslatePoint(new System.Windows.Point(0, 0), win).Y;
            double remoteHeightBefore = win.ViewRemote.ActualHeight;
            win.ShowNotice("测试悬浮提示条不挤压页面内容");
            FlushDispatcher();
            win.UpdateLayout();
            Assert(win.NoticeBanner.Visibility == Visibility.Visible, "NoticeBanner must show when ShowNotice is called");
            double remoteTopDuring = win.PanelButtonEditor.TranslatePoint(new System.Windows.Point(0, 0), win).Y;
            double remoteHeightDuring = win.ViewRemote.ActualHeight;
            Assert(Math.Abs(remoteTopDuring - remoteTopBefore) < 0.5, $"Top notice shifted content vertically: before={remoteTopBefore:F1}, during={remoteTopDuring:F1}");
            Assert(Math.Abs(remoteHeightDuring - remoteHeightBefore) < 0.5, $"Top notice resized ViewRemote: before={remoteHeightBefore:F1}, during={remoteHeightDuring:F1}");
            win.BtnDismissNotice.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            FlushDispatcher();
            Assert(win.NoticeBanner.Visibility == Visibility.Collapsed, "BtnDismissNotice must dismiss NoticeBanner");

            // 2. Verify clicking remote button while on Voice/Diag tab switches back to Remote tab
            win.TabVoice.IsChecked = true;
            FlushDispatcher();
            Assert(win.ViewVoice.Visibility == Visibility.Visible, "ViewVoice should be visible");

            win.RemoteCanvas.BtnYouTube.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent
            });
            FlushDispatcher();
            Assert(win.TabRemote.IsChecked == true && win.ViewRemote.Visibility == Visibility.Visible,
                "Clicking a remote button from Voice tab must switch back to Remote tab");
            Assert(win.SelectedBtnTitle.Text == "YouTube", $"Expected YouTube selected, got {win.SelectedBtnTitle.Text}");
            Assert(win.ComboDouble.SelectedItem?.ToString() == "下一曲", $"Expected YouTube DoubleClick=下一曲, got '{win.ComboDouble.SelectedItem}'");

            // 3. Verify clicking every single G9N9N button (including Assistant, VolumeUp, VolumeDown, Power, Input, D-pad)
            foreach (G9N9NButton btn in Enum.GetValues<G9N9NButton>())
            {
                win.SelectButtonForPreview(btn);
                FlushDispatcher();
                Assert(win.SelectedBtnTitle.Text == G9N9NProtocol.DisplayName(btn), $"Button {btn} title mismatch");
                if (btn == G9N9NButton.Assistant)
                {
                    Assert(win.PanelAssistantInfo.Visibility == Visibility.Visible, "Assistant panel should be visible");
                    Assert(win.PanelButtonEditor.Visibility == Visibility.Collapsed, "Editor panel should hide for Assistant");
                }
                else
                {
                    Assert(win.PanelButtonEditor.Visibility == Visibility.Visible, $"Editor panel should be visible for {btn}");
                }
            }

            // 4. Verify ComboBox opens, selects CustomShortcut -> ParamSingle appears, and closes cleanly
            win.SelectButtonForPreview(G9N9NButton.Back);
            FlushDispatcher();
            win.ComboSingle.IsDropDownOpen = true;
            FlushDispatcher();
            Assert(win.ComboSingle.IsDropDownOpen, "ComboSingle dropdown should open");
            var customItem = win.ComboSingle.Items.Cast<object>().First(i => i.ToString()!.Contains("自定义快捷键"));
            win.ComboSingle.SelectedItem = customItem;
            win.ComboSingle.IsDropDownOpen = false;
            FlushDispatcher();
            Assert(!win.ComboSingle.IsDropDownOpen, "ComboSingle dropdown should close");
            Assert(win.ParamSingle.Visibility == Visibility.Visible, "ParamSingle must show for CustomShortcut");
            Assert(!InputMethod.GetIsInputMethodEnabled(win.ParamSingle), "ParamSingle must disable IME when capturing CustomShortcut");

            // 4b. Verify blurring ParamSingle with uncommitted preview restores saved shortcut without leaking
            ctrl.ConfigStore.Update(c =>
            {
                var b = c.GetOrCreateBinding(G9N9NButton.Back);
                b.SingleClick.Kind = ActionKind.CustomShortcut;
                b.SingleClick.Shortcut = "Ctrl+Alt+B";
            });
            win.SelectButtonForPreview(G9N9NButton.Back);
            FlushDispatcher();
            win.ParamSingle.Text = "Ctrl+";
            win.ParamSingle.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, win.ParamSingle, null)
            {
                RoutedEvent = Keyboard.LostKeyboardFocusEvent
            });
            FlushDispatcher();
            Assert(win.ParamSingle.Text == "Ctrl+Alt+B", $"ParamSingle blur must restore saved shortcut, got '{win.ParamSingle.Text}'");
            Assert(ctrl.ConfigStore.ReadBinding(G9N9NButton.Back).SingleClick.Shortcut == "Ctrl+Alt+B", "ParamSingle blur must not corrupt saved shortcut");

            // 4c. Verify selecting an unassigned button does NOT mutate Config.Bindings and clears stuck pressed state on disconnect
            ctrl.ConfigStore.Update(c => c.Bindings.RemoveAll(b => b.Button == G9N9NButton.Power));
            FlushDispatcher();
            int bindingCountBeforeSelect = ctrl.Config.Bindings.Count;
            win.SelectButtonForPreview(G9N9NButton.Power);
            FlushDispatcher();
            Assert(ctrl.Config.Bindings.Count == bindingCountBeforeSelect, "Selecting an unassigned button must not mutate Config.Bindings");
            Assert((win.RemoteCanvas.BtnPower.ToolTip?.ToString() ?? string.Empty).Contains("未配置"),
                $"Unassigned Power button tooltip should localize in ZH, got '{win.RemoteCanvas.BtnPower.ToolTip}'");
            win.RemoteCanvas.SetButtonPressed(G9N9NButton.Netflix, true);
            win.RemoteCanvas.SetHardwareStatus(connected: false, recording: false);
            var accentBrush = win.TryFindResource("AccentBrush") as SolidColorBrush;
            var netflixBg = win.RemoteCanvas.BtnNetflix.Background as SolidColorBrush;
            Assert(accentBrush == null || netflixBg == null || netflixBg.Color != accentBrush.Color,
                "Disconnect hardware status must clear stuck pressed button highlight");
            ctrl.ResetBindingsToDefault();
            FlushDispatcher();

            // 5. Verify Theme toggling (Dark -> Light -> Dark) updates ResourceDictionary and persists config
            win.BtnThemeToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            FlushDispatcher();
            Assert(ThemeManager.CurrentTheme == AppThemeMode.Light, "Theme should switch to Light");
            Assert(ctrl.Config.Theme == AppThemeMode.Light, "Light theme should persist to config");
            Assert(win.IconMoon.Visibility == Visibility.Visible && win.IconSun.Visibility == Visibility.Collapsed, "Moon icon should show in Light theme");
            Assert(win.RadioThemeLight.IsChecked == true, "Diag light radio should sync");

            var lightBg = (win.TryFindResource("BgCanvas") as SolidColorBrush)?.Color;
            Assert(lightBg == System.Windows.Media.Color.FromRgb(0xF5, 0xF5, 0xF2), $"Light BgCanvas mismatch: {lightBg}");

            win.RadioThemeDark.IsChecked = true;
            FlushDispatcher();
            Assert(ThemeManager.CurrentTheme == AppThemeMode.Dark, "Theme should switch back to Dark via radio");
            Assert(ctrl.Config.Theme == AppThemeMode.Dark, "Dark theme should persist to config");

            // 6. Verify Mapping toggle visual feedback, Tray->MainWindow sync & persistence
            win.ToggleMapping.IsChecked = false;
            FlushDispatcher();
            Assert(!ctrl.Config.CustomMappingEnabled, "CustomMappingEnabled should persist false");
            Assert(win.PanelButtonEditor.Opacity < 0.8, "Editor card should dim when mapping disabled");
            // Simulate Tray toggling mapping back on via ConfigStore
            ctrl.ConfigStore.Update(c => c.CustomMappingEnabled = true);
            FlushDispatcher();
            Assert(win.ToggleMapping.IsChecked == true, "ToggleMapping must re-sync when updated externally (e.g. Tray)");
            Assert(win.PanelButtonEditor.Opacity > 0.9, "Editor card opacity must restore when mapping re-enabled");

            // 7. Verify Sliders & Voice tab settings (including GainAdvisor inline advice, zero layout shift & one-click apply)
            win.TabVoice.IsChecked = true;
            FlushDispatcher();
            win.UpdateLayout();
            Assert(win.FindName("ToggleVoiceHud") == null, "Removed Voice HUD toggle must not exist");
            Assert(win.BtnApplyGainAdvice.Visibility == Visibility.Collapsed, "Gain apply button should stay hidden before any recorded session");
            double holdSliderYBeforeAdvice = win.SliderHoldMs.TranslatePoint(new System.Windows.Point(0, 0), win).Y;
            double adviceRowHBefore = win.GainAdviceRow.ActualHeight;
            win.SliderGain.Value = 10;
            FlushDispatcher();
            link.EmitVoiceEndedForTest(new VoiceSessionTelemetry(
                DateTime.Now, 24, 65, 5000, 300, 1.0f, 0, "Button:Netflix", false, RawSpeechPeak: 0.42f));
            FlushDispatcher();
            win.UpdateLayout();
            Assert(win.BtnApplyGainAdvice.Visibility == Visibility.Visible, "Gain apply button must appear when recent session clipped");
            Assert(win.BtnApplyGainAdvice.Content?.ToString() == "应用 +5 dB", $"Expected '+5 dB' gain recommendation, got '{win.BtnApplyGainAdvice.Content}'");
            win.Width = win.MinWidth;
            FlushDispatcher();
            win.UpdateLayout();
            double adviceTextRight = win.TextGainAdvice.TranslatePoint(new System.Windows.Point(win.TextGainAdvice.ActualWidth, 0), win).X;
            double adviceBtnLeft = win.BtnApplyGainAdvice.TranslatePoint(new System.Windows.Point(0, 0), win).X;
            Assert(adviceTextRight <= adviceBtnLeft + 0.5,
                $"TextGainAdvice overlapped BtnApplyGainAdvice at MinWidth: textRight={adviceTextRight:F1}, btnLeft={adviceBtnLeft:F1}");
            win.Width = origWidth;
            FlushDispatcher();
            win.UpdateLayout();
            double holdSliderYWithAdvice = win.SliderHoldMs.TranslatePoint(new System.Windows.Point(0, 0), win).Y;
            double adviceRowHWith = win.GainAdviceRow.ActualHeight;
            Assert(Math.Abs(holdSliderYWithAdvice - holdSliderYBeforeAdvice) < 0.5,
                $"GainAdvice button shifted SliderHoldMs: before={holdSliderYBeforeAdvice:F1}, with={holdSliderYWithAdvice:F1}");
            Assert(Math.Abs(adviceRowHWith - adviceRowHBefore) < 0.5,
                $"GainAdviceRow changed height: before={adviceRowHBefore:F1}, with={adviceRowHWith:F1}");
            win.BtnApplyGainAdvice.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            FlushDispatcher();
            win.UpdateLayout();
            Assert(Math.Abs(ctrl.Config.Voice.GainDb - 5) < 0.01 && win.LabelGainValue.Text == "+5 dB", "Clicking Apply gain advice must persist recommended gain");
            Assert(win.BtnApplyGainAdvice.Visibility == Visibility.Collapsed, "Gain apply button should hide once recommended gain is applied");
            Assert(win.TextGainAdvice.Text.Contains("合适"), $"Expected optimal gain message after apply, got '{win.TextGainAdvice.Text}'");
            double holdSliderYAfterApply = win.SliderHoldMs.TranslatePoint(new System.Windows.Point(0, 0), win).Y;
            Assert(Math.Abs(holdSliderYAfterApply - holdSliderYBeforeAdvice) < 0.5,
                $"Hiding GainAdvice button shifted SliderHoldMs: before={holdSliderYBeforeAdvice:F1}, after={holdSliderYAfterApply:F1}");

            win.SliderGain.Value = 16;
            win.SliderHoldMs.Value = 700;
            FlushDispatcher();
            Assert(win.LabelGainValue.Text == "+16 dB" && Math.Abs(ctrl.Config.Voice.GainDb - 16) < 0.01, "Gain slider failed");
            Assert(win.LabelHoldValue.Text == "700 ms" && ctrl.Config.Voice.HoldThresholdMs == 700, "Hold slider failed");
            Assert(link.NativeHoldThresholdMs == 700, $"HoldThresholdMs should sync to Link.NativeHoldThresholdMs, got {link.NativeHoldThresholdMs}");

            // Verify Backspace in BoxDictationShortcut clears persisted shortcut
            win.BoxDictationShortcut.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Back)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            });
            FlushDispatcher();
            Assert(string.IsNullOrEmpty(ctrl.Config.Voice.Shortcut), $"Backspace should clear Voice.Shortcut, got '{ctrl.Config.Voice.Shortcut}'");

            // Verify newly supported NumPad5 shortcut commits cleanly, and unsupported BrowserHome is rejected with notice
            win.BoxDictationShortcut.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.NumPad5)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            });
            FlushDispatcher();
            Assert(ctrl.Config.Voice.Shortcut == "NumPad5" && win.BoxDictationShortcut.Text == "NumPad5",
                $"NumPad5 should commit and persist, got config='{ctrl.Config.Voice.Shortcut}', box='{win.BoxDictationShortcut.Text}'");

            win.BoxDictationShortcut.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.BrowserHome)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            });
            FlushDispatcher();
            Assert(ctrl.Config.Voice.Shortcut == "NumPad5" && win.BoxDictationShortcut.Text == "NumPad5",
                $"Unsupported BrowserHome must not overwrite saved shortcut, got config='{ctrl.Config.Voice.Shortcut}', box='{win.BoxDictationShortcut.Text}'");
            Assert(win.NoticeBanner.Visibility == Visibility.Visible, "Rejecting unsupported shortcut must display a notice banner");

            // Test sequential Ctrl -> Shift -> Win -> release commits "Ctrl+Shift+Win" (not truncated at Ctrl+Shift)
            var rec = new ShortcutRecorder();
            Assert(rec.OnKeyDown(Key.LeftCtrl, Key.None, ModifierKeys.None, out var p1, out var c1) && p1 == "Ctrl" && c1 == null, "Step 1 Ctrl preview failed");
            Assert(rec.OnKeyDown(Key.LeftShift, Key.None, ModifierKeys.Control, out var p2, out var c2) && p2 == "Ctrl+Shift" && c2 == null, "Step 2 Ctrl+Shift preview failed");
            Assert(rec.OnKeyDown(Key.LWin, Key.None, ModifierKeys.Control | ModifierKeys.Shift, out var p3, out var c3) && p3 == "Ctrl+Shift+Win" && c3 == null, "Step 3 Ctrl+Shift+Win preview failed");
            Assert(rec.OnKeyUp(Key.LWin, Key.None, out var committedChord) && committedChord == "Ctrl+Shift+Win", $"Expected Ctrl+Shift+Win on release, got '{committedChord}'");
            // Verify subsequent key-ups of remaining modifiers in the same release sequence do not overwrite
            Assert(!rec.OnKeyUp(Key.LeftShift, Key.None, out _), "Second modifier release should be ignored");
            Assert(!rec.OnKeyUp(Key.LeftCtrl, Key.None, out _), "Third modifier release should be ignored");
            // Verify normal modifier+key (e.g. Win+H) commits immediately on keydown and ignores Win keyup
            Assert(rec.OnKeyDown(Key.LWin, Key.None, ModifierKeys.None, out _, out var w1) && w1 == null, "Win hold should preview only");
            Assert(rec.OnKeyDown(Key.H, Key.None, ModifierKeys.Windows, out _, out var w2) && w2 == "Win+H", $"Expected Win+H, got '{w2}'");
            Assert(!rec.OnKeyUp(Key.LWin, Key.None, out _), "Win release after Win+H should be ignored");

            // 7b. Verify live bilingual switching (ZH -> EN -> ZH) + zero HeaderNavPill shift in EN
            win.TabDiag.IsChecked = true;
            FlushDispatcher();
            win.RadioLangEn.IsChecked = true;
            FlushDispatcher();
            win.UpdateLayout();
            Assert(KodaStrings.CurrentLanguage == AppLanguage.EnUs, "KodaStrings should switch to EnUs");
            Assert(ctrl.Config.Language == AppLanguage.EnUs, "Language=EnUs should persist to config");
            Assert(win.TabRemote.Content?.ToString() == "Remote", $"Expected 'Remote' tab in EN, got '{win.TabRemote.Content}'");
            Assert(win.TabVoice.Content?.ToString() == "Voice", $"Expected 'Voice' tab in EN, got '{win.TabVoice.Content}'");
            Assert(win.TabDiag.Content?.ToString() == "Settings", $"Expected 'Settings' tab in EN, got '{win.TabDiag.Content}'");
            win.Width = win.MinWidth;
            FlushDispatcher();
            win.UpdateLayout();
            double navXIdleEn = win.HeaderNavPill.TranslatePoint(new System.Windows.Point(0, 0), win).X;
            win.HeaderRecordingPill.Visibility = Visibility.Visible;
            FlushDispatcher();
            win.UpdateLayout();
            double navXRecEn = win.HeaderNavPill.TranslatePoint(new System.Windows.Point(0, 0), win).X;
            double recRightEn = win.HeaderRecordingPill.TranslatePoint(new System.Windows.Point(win.HeaderRecordingPill.ActualWidth, 0), win).X;
            Assert(Math.Abs(navXRecEn - navXIdleEn) < 0.5, $"HeaderNavPill shifted on recording (EN): idle={navXIdleEn:F1}, rec={navXRecEn:F1}");
            Assert(recRightEn <= navXRecEn + 0.5, $"HeaderRecordingPill overlapped HeaderNavPill at MinWidth (EN): recRight={recRightEn:F1}, navLeft={navXRecEn:F1}");
            win.HeaderRecordingPill.Visibility = Visibility.Collapsed;
            win.Width = origWidth;
            FlushDispatcher();
            Assert((win.RemoteCanvas.BtnBack.ToolTip?.ToString() ?? string.Empty).Contains("Tap:"),
                $"RemoteCanvas button tooltip should refresh on EN switch, got '{win.RemoteCanvas.BtnBack.ToolTip}'");

            win.RadioLangZh.IsChecked = true;
            FlushDispatcher();
            Assert(KodaStrings.CurrentLanguage == AppLanguage.ZhCn && ctrl.Config.Language == AppLanguage.ZhCn, "Switching back to ZhCn failed");
            Assert(win.TabRemote.Content?.ToString() == "遥控器", $"Expected '遥控器' tab in ZH, got '{win.TabRemote.Content}'");

            // Verify MainWindow header uses Koda logo image instead of red BrandDot
            Assert(win.BrandLogo.Source != null && win.BrandLogo.Visibility == Visibility.Visible, "MainWindow BrandLogo must be visible with loaded source");
            Assert(win.FindName("BrandDot") == null, "Legacy red BrandDot must be removed");

            // Test TrayMenuWindow state updates, crisp non-rasterized text surface, close-to-hide protection & theme rendering
            trayWin = new TrayMenuWindow { Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
            trayWin.UpdateState(connected: true, recording: false, mappingEnabled: true);
            trayWin.Show();
            FlushDispatcher();
            Assert(trayWin.StatusLabel.Text == "已连接遥控器", $"TrayMenuWindow status label mismatch: {trayWin.StatusLabel.Text}");
            Assert(trayWin.MenuSurface.Effect == null, "TrayMenuWindow content surface must not carry DropShadowEffect (causes blurry text)");
            Assert(trayWin.ShadowLayer.Effect != null && !trayWin.ShadowLayer.IsHitTestVisible, "TrayMenuWindow shadow must live on non-hit-testable sibling layer");
            // Calling Close() (e.g. Alt+F4) must hide instead of permanently closing the singleton popup
            trayWin.Close();
            FlushDispatcher();
            Assert(!trayWin.IsVisible, "TrayMenuWindow.Close() should hide the popup");
            trayWin.Show();
            FlushDispatcher();
            Assert(trayWin.IsVisible, "TrayMenuWindow must remain reusable after Close()/Alt+F4");
            trayWin.ForceClose();
            trayWin = null;

            // Verify TrayIconManager uses a fixed Koda icon that never changes across states
            using (var trayMgr = new TrayIconManager())
            {
                var initialIcon = trayMgr.CurrentIcon;
                Assert(initialIcon != null && initialIcon.Width > 0 && initialIcon.Height > 0, "Tray icon failed to load");
                trayMgr.UpdateState(Koda.Core.Interfaces.ConnectionState.Connecting, recording: false, mappingEnabled: true);
                Assert(ReferenceEquals(initialIcon, trayMgr.CurrentIcon), "Tray icon must remain fixed while connecting");
                trayMgr.UpdateState(Koda.Core.Interfaces.ConnectionState.Connected, recording: false, mappingEnabled: true);
                Assert(ReferenceEquals(initialIcon, trayMgr.CurrentIcon), "Tray icon must remain fixed when connected");
                trayMgr.UpdateState(Koda.Core.Interfaces.ConnectionState.Connected, recording: true, mappingEnabled: true);
                Assert(ReferenceEquals(initialIcon, trayMgr.CurrentIcon), "Tray icon must remain fixed while recording");
                trayMgr.UpdateState(Koda.Core.Interfaces.ConnectionState.Error, recording: false, mappingEnabled: false);
                Assert(ReferenceEquals(initialIcon, trayMgr.CurrentIcon), "Tray icon must remain fixed on error");
            }

            // 8. Verify Close behavior when MinimizeToTrayOnClose = true (hides, doesn't exit, can re-show)
            ctrl.ConfigStore.Update(c => c.MinimizeToTrayOnClose = true);
            win.BtnClose.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            FlushDispatcher();
            Assert(!win.IsVisible && !exitRaised, "Close with MinimizeToTrayOnClose=true should hide without exiting");
            win.Show();
            FlushDispatcher();
            Assert(win.IsVisible, "Window should cleanly re-show after hide");

            // 9. Verify Close behavior when MinimizeToTrayOnClose = false (triggers ExitRequested cleanly)
            win.TabDiag.IsChecked = true;
            FlushDispatcher();
            win.ToggleTrayClose.IsChecked = false;
            FlushDispatcher();
            Assert(!ctrl.Config.MinimizeToTrayOnClose, "ToggleTrayClose=false should persist");
            win.BtnClose.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            FlushDispatcher();
            Assert(exitRaised, "Close with MinimizeToTrayOnClose=false must raise ExitRequested (no zombie process)");

            win.ForceExit();
            win = null;
            }
            finally
            {
                try { trayWin?.ForceClose(); } catch { }
                try { win?.ForceExit(); } catch { }
            }
        }
        catch (Exception ex)
        {
            failures.Add($"Unhandled exception: {ex}");
        }
        finally
        {
            try { File.Delete(tempCfg); } catch { }
        }

        if (failures.Count > 0)
        {
            Console.Error.WriteLine("UI SELF-TEST FAILED:");
            foreach (var f in failures) Console.Error.WriteLine("  - " + f);
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), "koda_ui_selftest_result.txt"), failures);
            return 1;
        }

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "koda_ui_selftest_result.txt"), "PASS");
        return 0;
    }

    private static void FlushDispatcher()
    {
        Application.Current.Dispatcher.Invoke(static () => { }, DispatcherPriority.Render);
        Application.Current.Dispatcher.Invoke(static () => { }, DispatcherPriority.Background);
    }

    private static void RenderWindowToPng(MainWindow win, string tab, string filePath)
    {
        win.SwitchTabForPreview(tab);
        FlushDispatcher();
        win.UpdateLayout();
        RenderVisualToPng(win, filePath);
    }

    private static void RenderVisualToPng(Window window, string filePath)
    {
        int w = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private void StartShowWindowListener(CancellationToken ct)
    {
        var ev = _showEvent!;
        _ipcListenerTask = Task.Run(() =>
        {
            var handles = new WaitHandle[] { ev, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (WaitHandle.WaitAny(handles) == 0 && !_exiting)
                        Dispatcher.BeginInvoke(ShowMainWindow);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (AbandonedMutexException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    KodaLog.Warn("App", $"Show-window IPC listener stopped: {ex.Message}");
                    break;
                }
            }
        });
    }

    private void ShowMainWindow()
    {
        if (_exiting || _mainWindow == null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        _mainWindow?.ForceExit();
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;

        var ctrl = _controller;
        _controller = null;
        if (ctrl != null)
        {
            ctrl.StateChanged -= OnControllerStateChanged;
            ctrl.ConnectionChanged -= OnControllerConnectionChanged;
            ctrl.VoicePhaseChanged -= OnControllerVoicePhaseChanged;
            ctrl.NoticeRaised -= OnControllerNoticeRaised;
            ctrl.Dispose();
        }

        var tray = _tray;
        _tray = null;
        tray?.Dispose();

        try { _ipcCts?.Cancel(); } catch { }
        try { _ipcListenerTask?.Wait(300); } catch { }
        _ipcListenerTask = null;
        _showEvent?.Dispose();
        _showEvent = null;
        _ipcCts?.Dispose();
        _ipcCts = null;

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }

    private sealed class NullAudioSink : Koda.Core.Interfaces.IAudioSink
    {
        public bool IsPlaying => false;
        public bool Prepare() => true;
        public bool Start(bool preservePreparedBuffer = false) => true;
        public void WriteSamples(ReadOnlySpan<short> samples) { }
        public Task DrainAsync(int maxTimeoutMs = 200, CancellationToken ct = default) => Task.CompletedTask;
        public void Stop() { }
        public Koda.Core.Interfaces.AudioHealthState ProbeHealth(out string detail) { detail = "Preview"; return Koda.Core.Interfaces.AudioHealthState.Ready; }
        public void Dispose() { }
    }

    private sealed class NullKeyInjector : Koda.Core.Interfaces.IKeyInjector
    {
        public bool WarmUp() => true;
        public bool SendClick(string shortcut) => true;
        public bool SendDown(string shortcut) => true;
        public bool Release() => true;
        public void Dispose() { }
    }

    private sealed class NullG9N9NLink : Koda.Core.Interfaces.IG9N9NLink
    {
        public bool IsConnected => true;
        public bool IsReady => true;
        public Koda.Core.Interfaces.ConnectionState ConnectionState => Koda.Core.Interfaces.ConnectionState.Connected;
        public string ConnectionDetail => "Chromecast Remote";
        public VoicePhase Phase => VoicePhase.Idle;
        public ulong ConnectedAddress => 0x3991F5556026;
        public string ConnectedName => "Chromecast Remote";
        public ushort? ProductVersion => 0x011B;
        public string? FirmwareRevision => "0.0.1";
        public string? Manufacturer => "zhuhai_jieli";
        public int BatteryPercent => 86;
        public Koda.Core.Interfaces.EtwFilterHints EtwHints => default;
        public NativeVoiceMode NativeVoiceMode { get; set; }
        public int NativeHoldThresholdMs { get; set; } = 550;
        public float LinearGain { get; set; }
        public int AutoStopMinutes { get; set; }
        public bool AutoRecoverSilentStream { get; set; }
        public event Action<bool, string>? ConnectionChanged { add { } remove { } }
        public event Action<VoicePhase>? PhaseChanged { add { } remove { } }
        public event Action<float>? AudioLevelChanged { add { } remove { } }
        public event Action? VoiceStarted { add { } remove { } }
        public event Action<VoiceSessionTelemetry?>? VoiceEnded;
        public event Action<string>? DiagnosticNotice { add { } remove { } }
        public event Action? DeviceInfoUpdated { add { } remove { } }
        public void EmitVoiceEndedForTest(VoiceSessionTelemetry telemetry) => VoiceEnded?.Invoke(telemetry);
        public Task<IReadOnlyList<Koda.Core.Interfaces.DiscoveredRemote>> FindPairedRemotesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Koda.Core.Interfaces.DiscoveredRemote>>([]);
        public Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task ProbeGattMarkerAsync(Guid marker, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> StartVoiceAsync(string triggerSource = "Host") => Task.FromResult(true);
        public Task<bool> StopVoiceAsync(bool skipRemoteCloseWait = false) => Task.FromResult(true);
        public void Dispose() { }
    }
}
