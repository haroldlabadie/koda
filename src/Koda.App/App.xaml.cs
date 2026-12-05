using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Koda.App.Services;
using Koda.App.Windows;
using Koda.Core.Diagnostics;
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
    private VoiceHudWindow? _hud;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless visual preview capture mode: renders all views cleanly without touching BLE/ETW
        int previewIdx = Array.IndexOf(e.Args, "--render-preview");
        if (previewIdx >= 0 && previewIdx + 1 < e.Args.Length)
        {
            RunPreviewCapture(e.Args[previewIdx + 1]);
            Shutdown(0);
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
        _hud = new VoiceHudWindow();
        _mainWindow = new MainWindow(_controller, _hud);
        MainWindow = _mainWindow;

        _tray = new TrayIconManager();
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _tray.ReconnectRequested += () => _ = _controller.ReconnectNowAsync();
        _tray.MappingToggled += enabled => _controller.ConfigStore.Update(c => c.CustomMappingEnabled = enabled);
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

        _controller.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            bool rec = _controller.Link.Phase is VoicePhase.Opening or VoicePhase.Streaming;
            _tray.UpdateState(_controller.Link.IsReady, rec, _controller.Config.CustomMappingEnabled);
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
        var store = new Koda.Core.Config.ConfigStore(tempCfg);
        var sink = new NullAudioSink();
        var link = new NullG9N9NLink();
        var etw = new Koda.Windows.Input.G9N9NEtwReceiver();
        var injector = new NullKeyInjector();
        using var ctrl = new KodaController(store, sink, link, etw, injector, Dispatcher);
        var hud = new VoiceHudWindow();
        var win = new MainWindow(ctrl, hud)
        {
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        win.PopulateMockPreviewState();
        win.Show();

        RenderWindowToPng(win, "remote", Path.Combine(outputDir, "remote.png"));
        RenderWindowToPng(win, "voice", Path.Combine(outputDir, "voice.png"));
        RenderWindowToPng(win, "diag", Path.Combine(outputDir, "diag.png"));

        hud.Left = -20000;
        hud.Top = -20000;
        hud.Show();
        hud.UpdateLevel(0.68f);
        hud.UpdateLayout();
        RenderVisualToPng(hud, Path.Combine(outputDir, "hud.png"));

        hud.Close();
        win.ForceExit();
        try { File.Delete(tempCfg); } catch { }
    }

    private static void RenderWindowToPng(MainWindow win, string tab, string filePath)
    {
        win.SwitchTabForPreview(tab);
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
        _hud?.Close();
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
        public VoicePhase Phase => VoicePhase.Idle;
        public ulong ConnectedAddress => 0x3991F5556026;
        public string ConnectedName => "Chromecast Remote";
        public ushort? ProductVersion => 0x011B;
        public string? FirmwareRevision => "26.5";
        public string? Manufacturer => "Google";
        public int BatteryPercent => 86;
        public Koda.Core.Interfaces.EtwFilterHints EtwHints => default;
        public NativeVoiceMode NativeVoiceMode { get; set; }
        public float LinearGain { get; set; }
        public int AutoStopMinutes { get; set; }
        public bool AutoRecoverSilentStream { get; set; }
        public event Action<bool, string>? ConnectionChanged { add { } remove { } }
        public event Action<VoicePhase>? PhaseChanged { add { } remove { } }
        public event Action<float>? AudioLevelChanged { add { } remove { } }
        public event Action? VoiceStarted { add { } remove { } }
        public event Action<VoiceSessionTelemetry?>? VoiceEnded { add { } remove { } }
        public event Action<string>? DiagnosticNotice { add { } remove { } }
        public event Action? DeviceInfoUpdated { add { } remove { } }
        public Task<IReadOnlyList<Koda.Core.Interfaces.DiscoveredRemote>> FindPairedRemotesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Koda.Core.Interfaces.DiscoveredRemote>>([]);
        public Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task ProbeGattMarkerAsync(Guid marker, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> StartVoiceAsync(string triggerSource = "Host") => Task.FromResult(true);
        public Task<bool> StopVoiceAsync(bool skipRemoteCloseWait = false) => Task.FromResult(true);
        public void Dispose() { }
    }
}
