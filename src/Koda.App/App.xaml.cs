using System.Windows;
using Koda.App.Diagnostics;
using Koda.App.Services;
using Koda.Core.Diagnostics;
using Koda.Core.Localization;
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

        if (UiDiagnosticsRunner.TryHandleCliArgs(e.Args, Dispatcher, out int exitCode))
        {
            Shutdown(exitCode);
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
}
