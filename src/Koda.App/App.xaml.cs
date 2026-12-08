using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Koda.App.Services;
using Koda.App.Windows;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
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
    private KodaController? _controller;
    private TrayIconManager? _tray;
    private MainWindow? _mainWindow;
    private bool _exiting;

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
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch { }
            Shutdown(0);
            return;
        }

        KodaLog.Initialize();
        KodaLog.Info("App", "Koda starting");

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _ipcCts = new CancellationTokenSource();
        StartShowWindowListener(_ipcCts.Token);

        _controller = KodaController.CreateLive(Dispatcher);
        ThemeManager.Apply(_controller.Config.Theme);

        _mainWindow = new MainWindow(_controller);
        _mainWindow.ExitRequested += ExitApplication;
        MainWindow = _mainWindow;

        _tray = new TrayIconManager();
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _tray.ReconnectRequested += () => _ = _controller.ReconnectNowAsync();
        _tray.MappingToggled += enabled => _controller.ConfigStore.Update(c => c.CustomMappingEnabled = enabled);
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

        void SyncTrayState()
        {
            bool rec = _controller.Link.Phase is VoicePhase.Opening or VoicePhase.Streaming;
            _tray.UpdateState(_controller.Link.ConnectionState, rec, _controller.Config.CustomMappingEnabled);
        }

        SyncTrayState();
        _controller.StateChanged += () => Dispatcher.BeginInvoke(SyncTrayState);
        _controller.ConnectionChanged += (_, _) => Dispatcher.BeginInvoke(SyncTrayState);
        _controller.VoicePhaseChanged += _ => Dispatcher.BeginInvoke(SyncTrayState);
        _controller.NoticeRaised += msg => Dispatcher.BeginInvoke(() =>
        {
            if (_mainWindow == null || !_mainWindow.IsVisible || _mainWindow.WindowState == WindowState.Minimized)
            {
                bool isErr = msg.Contains("失败") || msg.Contains("故障") || msg.Contains("异常") || msg.Contains("无响应") || msg.Contains("静音");
                _tray.ShowNotice(msg, isError: isErr);
            }
        });

        _controller.StartBackgroundServices();

        bool startMinimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private void RunPreviewCapture(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        string tempCfg = Path.Combine(outputDir, "_preview_cfg.json");
        var store = new ConfigStore(tempCfg);
        var sink = new NullAudioSink();
        var link = new NullG9N9NLink();
        var etw = new Koda.Windows.Input.G9N9NEtwReceiver();
        var injector = new NullKeyInjector();
        using var ctrl = new KodaController(store, sink, link, etw, injector, Dispatcher);

        ThemeManager.Apply(AppThemeMode.Dark);
        var win = new MainWindow(ctrl)
        {
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        win.Show();
        win.PopulateMockPreviewState();
        FlushDispatcher();

        // Dark Theme captures
        RenderWindowToPng(win, "remote", Path.Combine(outputDir, "remote.png"));
        RenderWindowToPng(win, "voice", Path.Combine(outputDir, "voice.png"));
        RenderWindowToPng(win, "diag", Path.Combine(outputDir, "diag.png"));

        var trayMenu = new TrayMenuWindow
        {
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        trayMenu.UpdateState(connected: true, recording: false, mappingEnabled: true);
        trayMenu.Show();
        FlushDispatcher();
        trayMenu.UpdateLayout();
        RenderVisualToPng(trayMenu, Path.Combine(outputDir, "tray-dark.png"));

        // Switch live to Light Theme and capture every view
        ThemeManager.Apply(AppThemeMode.Light);
        FlushDispatcher();
        win.PopulateMockPreviewState();
        FlushDispatcher();

        RenderWindowToPng(win, "remote", Path.Combine(outputDir, "remote-light.png"));
        RenderWindowToPng(win, "voice", Path.Combine(outputDir, "voice-light.png"));
        RenderWindowToPng(win, "diag", Path.Combine(outputDir, "diag-light.png"));

        trayMenu.UpdateState(connected: true, recording: false, mappingEnabled: true);
        FlushDispatcher();
        trayMenu.UpdateLayout();
        RenderVisualToPng(trayMenu, Path.Combine(outputDir, "tray-light.png"));

        trayMenu.Close();
        win.ForceExit();
        try { File.Delete(tempCfg); } catch { }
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

            ThemeManager.Apply(AppThemeMode.Dark);
            var win = new MainWindow(ctrl)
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

            // 7. Verify Sliders & Voice tab settings (including GainAdvisor inline advice & one-click apply)
            win.TabVoice.IsChecked = true;
            FlushDispatcher();
            Assert(win.FindName("ToggleVoiceHud") == null, "Removed Voice HUD toggle must not exist");
            Assert(win.BtnApplyGainAdvice.Visibility == Visibility.Collapsed, "Gain apply button should stay hidden before any recorded session");
            win.SliderGain.Value = 10;
            FlushDispatcher();
            link.EmitVoiceEndedForTest(new VoiceSessionTelemetry(
                DateTime.Now, 24, 65, 5000, 300, 1.0f, 0, "Button:Netflix", false, RawSpeechPeak: 0.42f));
            FlushDispatcher();
            Assert(win.BtnApplyGainAdvice.Visibility == Visibility.Visible, "Gain apply button must appear when recent session clipped");
            Assert(win.BtnApplyGainAdvice.Content?.ToString() == "应用 +5 dB", $"Expected '+5 dB' gain recommendation, got '{win.BtnApplyGainAdvice.Content}'");
            win.BtnApplyGainAdvice.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            FlushDispatcher();
            Assert(Math.Abs(ctrl.Config.Voice.GainDb - 5) < 0.01 && win.LabelGainValue.Text == "+5 dB", "Clicking Apply gain advice must persist recommended gain");
            Assert(win.BtnApplyGainAdvice.Visibility == Visibility.Collapsed, "Gain apply button should hide once recommended gain is applied");
            Assert(win.TextGainAdvice.Text.Contains("合适"), $"Expected optimal gain message after apply, got '{win.TextGainAdvice.Text}'");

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

            // Verify MainWindow header uses Koda logo image instead of red BrandDot
            Assert(win.BrandLogo.Source != null && win.BrandLogo.Visibility == Visibility.Visible, "MainWindow BrandLogo must be visible with loaded source");
            Assert(win.FindName("BrandDot") == null, "Legacy red BrandDot must be removed");

            // Test TrayMenuWindow state updates, crisp non-rasterized text surface, & theme rendering
            var trayWin = new TrayMenuWindow { Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
            trayWin.UpdateState(connected: true, recording: false, mappingEnabled: true);
            trayWin.Show();
            FlushDispatcher();
            Assert(trayWin.StatusLabel.Text == "已连接遥控器", $"TrayMenuWindow status label mismatch: {trayWin.StatusLabel.Text}");
            Assert(trayWin.MenuSurface.Effect == null, "TrayMenuWindow content surface must not carry DropShadowEffect (causes blurry text)");
            Assert(trayWin.ShadowLayer.Effect != null && !trayWin.ShadowLayer.IsHitTestVisible, "TrayMenuWindow shadow must live on non-hit-testable sibling layer");
            trayWin.Close();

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
        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { ev, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles) == 0)
                    Dispatcher.BeginInvoke(ShowMainWindow);
            }
        }, ct);
    }

    private void ShowMainWindow()
    {
        if (_mainWindow == null) return;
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
        try { _ipcCts?.Cancel(); } catch { }
        _ipcCts?.Dispose();
        _showEvent?.Dispose();
        _tray?.Dispose();
        _controller?.Dispose();
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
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
        public string? FirmwareRevision => "26.5";
        public string? Manufacturer => "Google";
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
