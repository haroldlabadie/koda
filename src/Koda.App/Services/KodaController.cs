using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Koda.Core.Audio;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Core.Localization;
using Koda.Core.Mapping;
using Koda.Core.Protocol;
using Koda.Windows.Audio;
using Koda.Windows.Bluetooth;
using Koda.Windows.Input;
using Koda.Windows.Integration;

namespace Koda.App.Services;

public sealed class KodaController : IDisposable
{
    internal sealed record FastSmartVoiceSnapshot(
        bool MappingEnabled,
        int HoldThresholdMs,
        HashSet<G9N9NButton> PureSmartVoiceButtons,
        string BindingsFingerprint);

    private sealed record AudioHealthSnapshot(AudioHealthState State, string Detail);

    private enum FastVoiceResult
    {
        None,
        Started,
        Stopped,
        Ignored
    }

    private sealed class DictationSessionState
    {
        public readonly int Generation;
        public readonly string Shortcut;
        public readonly DictationTriggerStyle Style;
        public readonly DictationEngine Engine;
        public readonly long StartedTick;
        public bool StartDispatched;
        public bool GuardBegun;
        public bool SawEngineActive;
        public long InactiveSinceTick;
        public long WrongMicSinceTick;
        public bool WrongMicWarned;
        public bool SuppressStopToggle;

        public DictationSessionState(int generation, string shortcut, DictationTriggerStyle style, DictationEngine engine, long startedTick)
        {
            Generation = generation;
            Shortcut = shortcut;
            Style = style;
            Engine = engine;
            StartedTick = startedTick;
        }
    }

    private readonly ConfigStore _configStore;
    private readonly IAudioSink _audioSink;
    private readonly IG9N9NLink _link;
    private readonly G9N9NEtwReceiver _etw;
    private readonly IKeyInjector _keyInjector;
    private readonly IDictationStateMonitor? _dictationMonitor;
    private readonly BleConnectionWatcher? _bleWatcher;
    private readonly Func<bool> _isOwnProcessForeground;
    private readonly int _dictationSyncPollMs;
    private readonly int _dictationInactiveStopMs;
    private readonly int _dictationStopGraceMs;
    private readonly VoiceKeyGuard _keyGuard;
    private readonly Dispatcher _dispatcher;
    private readonly GestureEngine _gestures;
    private readonly GainAdvisor _gainAdvisor = new();
    private readonly object _telemetryLock = new();
    private readonly SemaphoreSlim _connectWake = new(0, 1);
    private readonly SemaphoreSlim _connectOpsLock = new(1, 1);

    private readonly object _fastLock = new();
    private volatile FastSmartVoiceSnapshot _fastSnapshot = new(true, 550, [], string.Empty);
    private readonly Dictionary<G9N9NButton, long> _fastVoicePressTick = new();
    private readonly HashSet<G9N9NButton> _fastStopConsumedButtons = [];
    private bool _configAppliedOnce;

    private readonly object _dictationLock = new();
    private int _dictationGen;
    private DictationSessionState? _activeDictation;
    private System.Threading.Timer? _dictationSyncTimer;
    private int _dictationPollInFlight;
    private Task _dictationQueue = Task.CompletedTask;

    private volatile AudioHealthSnapshot _audioHealth = new(AudioHealthState.Ready, "检测中…");
    private VoiceSessionTelemetry? _lastTelemetry;
    private int _silentHealCount;
    private int _totalSessionCount;

    private CancellationTokenSource? _reconnectCts;
    private Task? _connectionLoopTask;
    private long _connectionGen;
    private ulong _probeRound;
    private int _consecutiveConnectFailures;
    private int _etwRecoveryAttempts;
    private int _etwRecoveryInFlight;
    private int _reconnectInFlight;
    private volatile bool _mappingPausedForCapture;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ConfigStore ConfigStore => _configStore;
    public KodaConfig Config => _configStore.Current;
    public IG9N9NLink Link => _link;
    public IAudioSink AudioSink => _audioSink;
    public bool IsEtwRunning => _etw.IsRunning;
    public bool IsEtwBound => _etw.IsBound;
    public bool IsUsbKeyboardReady => (_keyInjector as UsbKeyboardInjector)?.IsUsbBackendActive ?? true;
    internal VoiceKeyGuard KeyGuardForTest => _keyGuard;
    public AudioHealthState AudioHealth => _audioHealth.State;
    public string AudioHealthDetail => _audioHealth.Detail;
    public VoiceSessionTelemetry? LastTelemetry { get { lock (_telemetryLock) return _lastTelemetry; } }
    public GainAdvice CurrentGainAdvice { get { lock (_telemetryLock) return _gainAdvisor.Evaluate(Config.Voice.GainDb); } }
    public int SilentHealCount { get { lock (_telemetryLock) return _silentHealCount; } }
    public int TotalSessionCount { get { lock (_telemetryLock) return _totalSessionCount; } }
    public bool IsMappingPausedForCapture
    {
        get => _mappingPausedForCapture;
        set
        {
            if (_mappingPausedForCapture == value) return;
            _mappingPausedForCapture = value;
            if (value) ResetGestureAndFastState();
        }
    }

    public event Action<bool, string>? ConnectionChanged;
    public event Action<VoicePhase>? VoicePhaseChanged;
    public event Action<float>? AudioLevelChanged;
    public event Action<G9N9NButton, bool>? RemoteButtonActivity;
    public event Action<VoiceSessionTelemetry>? SessionCompleted;
    public event Action? StateChanged;
    public event Action<string>? NoticeRaised;

    public KodaController(
        ConfigStore configStore,
        IAudioSink audioSink,
        IG9N9NLink link,
        G9N9NEtwReceiver etw,
        IKeyInjector keyInjector,
        Dispatcher dispatcher,
        IDictationStateMonitor? dictationMonitor = null,
        int dictationSyncPollMs = 250,
        int dictationInactiveStopMs = 700,
        int dictationStopGraceMs = 1000,
        BleConnectionWatcher? bleWatcher = null,
        Func<bool>? isOwnProcessForeground = null)
    {
        _configStore = configStore;
        _audioSink = audioSink;
        _link = link;
        _etw = etw;
        _keyInjector = keyInjector;
        _dictationMonitor = dictationMonitor;
        _bleWatcher = bleWatcher;
        _isOwnProcessForeground = isOwnProcessForeground ?? Win32InputSender.IsCurrentProcessForeground;
        _dictationSyncPollMs = Math.Max(20, dictationSyncPollMs);
        _dictationInactiveStopMs = Math.Max(50, dictationInactiveStopMs);
        _dictationStopGraceMs = Math.Max(0, dictationStopGraceMs);
        _dispatcher = dispatcher;
        _keyGuard = new VoiceKeyGuard(() => _link.Phase is VoicePhase.Opening or VoicePhase.Streaming or VoicePhase.Draining);
        _gestures = new GestureEngine(ScheduleOnDispatcher, ExecuteAction);

        ApplyConfigToServices();

        _link.ConnectionChanged += OnLinkConnectionChanged;
        _link.PhaseChanged += OnLinkPhaseChanged;
        _link.AudioLevelChanged += OnLinkAudioLevelChanged;
        _link.VoiceStarted += OnLinkVoiceStarted;
        _link.VoiceEnded += OnLinkVoiceEnded;
        _link.DiagnosticNotice += OnLinkDiagnosticNotice;
        _link.DeviceInfoUpdated += OnLinkDeviceInfoUpdated;

        _etw.ButtonEvent += OnEtwButtonEvent;
        _etw.SourceBound += OnEtwSourceBound;
        _etw.DeviceDisconnected += OnEtwDeviceDisconnected;
        _etw.RedactedPacketDetected += OnEtwRedactedPacketDetected;
        _etw.UnexpectedStop += OnEtwUnexpectedStop;

        if (_bleWatcher != null)
        {
            _bleWatcher.DeviceOsConnected += OnBleWatcherDeviceOnline;
            _bleWatcher.BluetoothRadioRestored += OnBleWatcherRadioRestored;
        }

        _configStore.Saved += ApplyConfigToServices;
        _configStore.SaveFailed += OnConfigSaveFailed;
    }

    private void OnConfigSaveFailed(string error)
    {
        if (IsDisposed) return;
        NoticeRaised?.Invoke(KodaStrings.T(
            $"配置已生效但未能写入磁盘：{error}",
            $"Settings applied in memory, but failed to save to disk: {error}"));
    }

    private void OnLinkAudioLevelChanged(float lvl)
    {
        if (!IsDisposed) AudioLevelChanged?.Invoke(lvl);
    }

    private void OnLinkDiagnosticNotice(string msg)
    {
        if (!IsDisposed) NoticeRaised?.Invoke(msg);
    }

    private void OnEtwSourceBound(ulong _)
    {
        if (IsDisposed) return;
        Interlocked.Exchange(ref _etwRecoveryAttempts, 0);
        StateChanged?.Invoke();
    }

    private void OnEtwDeviceDisconnected(ulong address)
    {
        if (IsDisposed || address == 0) return;
        if (!_link.IsReady || _link.ConnectedAddress != address)
            return;
        FireAndForget(_link.DisconnectAsync(), "DisconnectOnEtwHciDrop");
    }

    private void OnEtwRedactedPacketDetected(ulong _)
    {
        if (IsDisposed) return;
        NoticeRaised?.Invoke(KodaStrings.T(
            "Windows 拦截了遥控器按键信号，请重启蓝牙或重启电脑以使设置生效",
            "Windows redacted BLE HID packets. Restart Bluetooth or reboot to restore key capture."));
    }

    private static void FireAndForget(Task task, string operation)
    {
        _ = task.ContinueWith(
            t =>
            {
                var ex = t.Exception?.GetBaseException();
                if (ex is not null and not OperationCanceledException and not ObjectDisposedException)
                    KodaLog.Warn("Controller", $"{operation} failed: {ex.Message}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ClearFastVoiceState()
    {
        lock (_fastLock)
        {
            _fastVoicePressTick.Clear();
            _fastStopConsumedButtons.Clear();
        }
    }

    private void ResetGestureAndFastState()
    {
        ClearFastVoiceState();
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished || _dispatcher.CheckAccess())
        {
            _gestures.Reset();
        }
        else
        {
            try { _ = _dispatcher.BeginInvoke(() => _gestures.Reset()); }
            catch { _gestures.Reset(); }
        }
    }

    public static KodaController CreateLive(Dispatcher dispatcher)
    {
        var store = new ConfigStore();
        var sink = new VbCableAudioSink();
        var link = new G9N9NBluetoothLink(sink);
        var etw = new G9N9NEtwReceiver();
        var injector = new UsbKeyboardInjector();
        var dictationMonitor = new WasapiDictationMonitor();
        var bleWatcher = new BleConnectionWatcher();
        return new KodaController(store, sink, link, etw, injector, dispatcher, dictationMonitor, bleWatcher: bleWatcher);
    }

    public void StartBackgroundServices()
    {
        if (IsDisposed) return;
        _keyGuard.Install();
        _bleWatcher?.EnsureStarted();
        FireAndForget(Task.Run(() =>
        {
            if (IsDisposed) return;
            RefreshAudioHealth();
            if (IsDisposed) return;
            _keyInjector.WarmUp();
            if (!IsDisposed) StateChanged?.Invoke();
        }), "BackgroundWarmup");

        _reconnectCts = new CancellationTokenSource();
        _connectionLoopTask = RunConnectionLoopAsync(_reconnectCts.Token);
    }

    public AudioHealthState RefreshAudioHealth()
    {
        var state = _audioSink.ProbeHealth(out string detail);
        _audioHealth = new AudioHealthSnapshot(state, detail);
        if (!IsDisposed) StateChanged?.Invoke();
        return state;
    }

    public async Task<IReadOnlyList<DiscoveredRemote>> ScanPairedRemotesAsync(CancellationToken ct = default) =>
        await _link.FindPairedRemotesAsync(ct).ConfigureAwait(false);

    public async Task<bool> ConnectRemoteAsync(ulong address, string? name = null, CancellationToken ct = default)
    {
        if (IsDisposed || address == 0) return false;
        using var linkedCts = _reconnectCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, _reconnectCts.Token)
            : null;
        var effectiveCt = linkedCts?.Token ?? ct;

        bool acquired = false;
        try
        {
            await _connectOpsLock.WaitAsync(effectiveCt).ConfigureAwait(false);
            acquired = true;
            if (IsDisposed || effectiveCt.IsCancellationRequested) return false;

            _configStore.Update(cfg =>
            {
                cfg.Remote ??= new RemoteRecord();
                cfg.Remote.BluetoothAddress = address;
                if (!string.IsNullOrWhiteSpace(name)) cfg.Remote.Name = name;
            });

            bool ok = await _link.ConnectAsync(address, effectiveCt).ConfigureAwait(false);
            if (ok) Interlocked.Exchange(ref _consecutiveConnectFailures, 0);
            return ok;
        }
        catch (OperationCanceledException) { return false; }
        catch (ObjectDisposedException) { return false; }
        finally
        {
            if (acquired)
            {
                try { _connectOpsLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public Task ReconnectNowAsync()
    {
        if (IsDisposed) return Task.CompletedTask;
        if (Interlocked.Exchange(ref _reconnectInFlight, 1) != 0)
            return Task.CompletedTask;

        var ct = _reconnectCts?.Token ?? CancellationToken.None;

        // Hop off the caller thread (WPF UI thread) immediately before touching BLE/audio state.
        return Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await _connectOpsLock.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;
                if (IsDisposed || ct.IsCancellationRequested) return;

                ulong addr = Config.Remote?.BluetoothAddress ?? 0;
                if (addr != 0)
                {
                    if (await _link.ConnectAsync(addr, ct).ConfigureAwait(false))
                    {
                        Interlocked.Exchange(ref _consecutiveConnectFailures, 0);
                        return;
                    }
                }

                if (IsDisposed || ct.IsCancellationRequested) return;
                var found = await _link.FindPairedRemotesAsync(ct).ConfigureAwait(false);
                if (found.Count > 0)
                {
                    var preferred = found.FirstOrDefault(r => r.IsConnected);
                    var target = preferred.BluetoothAddress != 0 ? preferred : found[0];
                    _configStore.Update(cfg =>
                    {
                        cfg.Remote ??= new RemoteRecord();
                        cfg.Remote.BluetoothAddress = target.BluetoothAddress;
                        if (!string.IsNullOrWhiteSpace(target.Name)) cfg.Remote.Name = target.Name;
                    });
                    if (await _link.ConnectAsync(target.BluetoothAddress, ct).ConfigureAwait(false))
                    {
                        Interlocked.Exchange(ref _consecutiveConnectFailures, 0);
                    }
                }
                else if (!IsDisposed)
                {
                    NoticeRaised?.Invoke(KodaStrings.T(
                        "未发现已配对的 Chromecast 遥控器，请先在 Windows 蓝牙中配对",
                        "No paired Chromecast Remote found. Pair it in Windows Bluetooth settings first."));
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                KodaLog.Warn("Controller", $"ReconnectNowAsync error: {ex.Message}");
            }
            finally
            {
                if (acquired)
                {
                    try { _connectOpsLock.Release(); } catch (ObjectDisposedException) { }
                }
                Interlocked.Exchange(ref _reconnectInFlight, 0);
            }
        });
    }

    public void ApplyConfigToServices()
    {
        if (IsDisposed) return;
        var cfg = Config;
        int holdMs = Math.Clamp(cfg.Voice.HoldThresholdMs, 250, 1500);
        _link.NativeVoiceMode = cfg.Voice.NativeVoiceMode;
        _link.LinearGain = AudioProcessor.DbToLinear(cfg.Voice.GainDb);
        _link.AutoStopMinutes = cfg.Voice.AutoStopMinutes;
        _link.AutoRecoverSilentStream = cfg.Voice.AutoRecoverSilentStream;
        _link.NativeHoldThresholdMs = holdMs;

        var bindings = _configStore.ReadBindingsSnapshot();
        var smartSet = new HashSet<G9N9NButton>();
        var fpParts = new List<string>(bindings.Count);
        foreach (var b in bindings)
        {
            if (b.IsPureSmartVoice) smartSet.Add(b.Button);
            fpParts.Add($"{(int)b.Button}:{(int)b.SingleClick.Kind}/{b.SingleClick.Shortcut}/{b.SingleClick.Text}/{b.SingleClick.Url}:{(int)b.DoubleClick.Kind}/{b.DoubleClick.Shortcut}/{b.DoubleClick.Text}/{b.DoubleClick.Url}:{(int)b.LongPress.Kind}/{b.LongPress.Shortcut}/{b.LongPress.Text}/{b.LongPress.Url}");
        }
        string fingerprint = string.Join("|", fpParts);

        var prev = _fastSnapshot;
        bool mappingOrBindingsChanged = _configAppliedOnce &&
            (prev.MappingEnabled != cfg.CustomMappingEnabled || !string.Equals(prev.BindingsFingerprint, fingerprint, StringComparison.Ordinal));
        _configAppliedOnce = true;

        _fastSnapshot = new FastSmartVoiceSnapshot(
            cfg.CustomMappingEnabled,
            holdMs,
            smartSet,
            fingerprint);

        if (mappingOrBindingsChanged || !cfg.CustomMappingEnabled)
        {
            ResetGestureAndFastState();
        }

        StateChanged?.Invoke();
    }

    public bool ApplyStartupSetting(bool enabled)
    {
        if (StartupRegistry.SetEnabled(enabled))
        {
            _configStore.Update(c => c.LaunchAtStartup = enabled);
            return true;
        }
        NoticeRaised?.Invoke(KodaStrings.T(
            "更新开机自启任务失败，请确认已使用管理员权限运行 Koda",
            "Failed to update startup task. Make sure Koda is running as Administrator."));
        return false;
    }

    public void ResetBindingsToDefault()
    {
        _configStore.Update(c => c.Bindings = KodaConfig.CreateDefaultBindings());
    }

    private async Task RunConnectionLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !IsDisposed)
        {
            bool acquired = false;
            try
            {
                if (!_link.IsReady)
                {
                    await _connectOpsLock.WaitAsync(ct).ConfigureAwait(false);
                    acquired = true;

                    if (!ct.IsCancellationRequested && !IsDisposed && !_link.IsReady)
                    {
                        ulong target = Config.Remote?.BluetoothAddress ?? 0;
                        string? targetName = Config.Remote?.Name;

                        if (target == 0 || Volatile.Read(ref _consecutiveConnectFailures) >= 3)
                        {
                            var paired = await _link.FindPairedRemotesAsync(ct).ConfigureAwait(false);
                            if (paired.Count > 0)
                            {
                                var preferred = paired.FirstOrDefault(r => r.IsConnected);
                                var chosen = preferred.BluetoothAddress != 0 ? preferred : paired[0];
                                target = chosen.BluetoothAddress;
                                targetName = chosen.Name;
                                _configStore.Update(c => c.Remote = new RemoteRecord
                                {
                                    BluetoothAddress = target,
                                    Name = targetName
                                });
                                Interlocked.Exchange(ref _consecutiveConnectFailures, 0);
                            }
                        }

                        if (target != 0 && !ct.IsCancellationRequested && !IsDisposed)
                        {
                            bool ok = await _link.ConnectAsync(target, ct).ConfigureAwait(false);
                            if (ok) Interlocked.Exchange(ref _consecutiveConnectFailures, 0);
                            else Interlocked.Increment(ref _consecutiveConnectFailures);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { KodaLog.Warn("Controller", $"Auto-connect cycle error: {ex.Message}"); }
            finally
            {
                if (acquired)
                {
                    try { _connectOpsLock.Release(); } catch (ObjectDisposedException) { }
                }
            }

            try
            {
                await _connectWake.WaitAsync(5000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
        }
    }

    internal void SignalConnectWake()
    {
        if (IsDisposed) return;
        try
        {
            if (_connectWake.CurrentCount == 0)
                _connectWake.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void OnBleWatcherDeviceOnline(ulong address, string source)
    {
        if (IsDisposed || _link.IsReady) return;
        ulong saved = Config.Remote?.BluetoothAddress ?? 0;
        if (saved != 0 && saved != address) return;
        KodaLog.Info("Controller", $"BLE watcher detected remote online (0x{address:X12}, {source}); waking auto-connect");
        SignalConnectWake();
    }

    private void OnBleWatcherRadioRestored()
    {
        if (IsDisposed || _link.IsReady) return;
        KodaLog.Info("Controller", "Bluetooth radio restored; waking auto-connect");
        SignalConnectWake();
    }

    private void OnEtwUnexpectedStop(string reason)
    {
        KodaLog.Warn("Controller", $"ETW receiver stopped unexpectedly: {reason}");
        if (!IsDisposed) StateChanged?.Invoke();
        if (IsDisposed || !_link.IsReady) return;
        FireAndForget(RecoverEtwAsync(reason), "RecoverEtw");
    }

    internal async Task<bool> RecoverEtwAsync(string reason, int? overrideDelayMs = null)
    {
        if (Interlocked.Exchange(ref _etwRecoveryInFlight, 1) != 0) return false;
        long startGen = Volatile.Read(ref _connectionGen);
        var ct = _reconnectCts?.Token ?? CancellationToken.None;
        try
        {
            while (!IsDisposed && !ct.IsCancellationRequested)
            {
                if (!_link.IsReady || _etw.IsRunning || Volatile.Read(ref _connectionGen) != startGen)
                    return false;

                int attempt = Interlocked.Increment(ref _etwRecoveryAttempts);
                if (attempt > 5)
                {
                    KodaLog.Warn("Controller", $"ETW auto-recovery paused after {attempt - 1} attempts ({reason})");
                    if (!IsDisposed)
                    {
                        NoticeRaised?.Invoke(KodaStrings.T(
                            "按键监听意外中断且自动恢复失败，请点击「重连」或重启 Koda",
                            "Key capture stopped and auto-recovery failed. Click Reconnect or restart Koda."));
                    }
                    return false;
                }

                int delayMs = overrideDelayMs ?? attempt switch
                {
                    1 => 400,
                    2 => 1000,
                    _ => 2000
                };
                if (delayMs > 0)
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);

                if (IsDisposed || ct.IsCancellationRequested || !_link.IsReady || _etw.IsRunning ||
                    Volatile.Read(ref _connectionGen) != startGen)
                {
                    return false;
                }

                ulong addr = _link.ConnectedAddress;
                if (addr == 0) return false;

                var marker = Guid.NewGuid();
                var hints = _link.EtwHints;
                KodaLog.Info("Controller", $"Attempting ETW auto-recovery #{attempt} for 0x{addr:X12}");
                if (_etw.Start(addr, marker, hints))
                {
                    await ProbeEtwAsync(marker, ct).ConfigureAwait(false);
                    if (!IsDisposed) StateChanged?.Invoke();
                    return true;
                }
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            KodaLog.Warn("Controller", $"ETW auto-recovery error: {ex.Message}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _etwRecoveryInFlight, 0);
        }
    }

    private void OnLinkConnectionChanged(bool connected, string message)
    {
        if (IsDisposed) return;
        Interlocked.Increment(ref _connectionGen);

        if (connected)
        {
            Interlocked.Exchange(ref _etwRecoveryAttempts, 0);
            ulong addr = _link.ConnectedAddress;
            var marker = Guid.NewGuid();
            var hints = _link.EtwHints;
            if (_etw.Start(addr, marker, hints))
            {
                FireAndForget(ProbeEtwAsync(marker, _reconnectCts?.Token ?? CancellationToken.None), "ProbeEtwOnConnect");
            }
            else
            {
                KodaLog.Warn("Controller", $"Initial ETW start failed for 0x{addr:X12}; scheduling auto-recovery");
                FireAndForget(RecoverEtwAsync("InitialStartFailed"), "RecoverEtwOnConnect");
            }
        }
        else
        {
            _etw.UnbindTarget();
            ResetGestureAndFastState();
            ReleaseDictationIfHeld();
        }

        ConnectionChanged?.Invoke(connected, message);
        StateChanged?.Invoke();
    }

    private async Task ProbeEtwAsync(Guid marker, CancellationToken ct = default)
    {
        ulong round = Interlocked.Increment(ref _probeRound);
        _etw.BeginProbe(round);
        try
        {
            await _link.ProbeGattMarkerAsync(marker, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            KodaLog.Warn("Controller", $"ETW probe error: {ex.Message}");
        }
        finally
        {
            _etw.EndProbe(round);
            if (!IsDisposed) StateChanged?.Invoke();
        }
    }

    private void OnLinkDeviceInfoUpdated()
    {
        if (IsDisposed) return;
        if (_link.ConnectedAddress != 0)
        {
            _configStore.Update(c =>
            {
                c.Remote ??= new RemoteRecord { BluetoothAddress = _link.ConnectedAddress, Name = _link.ConnectedName };
                c.Remote.ProductVersion = _link.ProductVersion;
                c.Remote.FirmwareRevision = _link.FirmwareRevision;
                c.Remote.Manufacturer = _link.Manufacturer;
            });
        }
        if (!IsDisposed) StateChanged?.Invoke();
    }

    private void OnLinkPhaseChanged(VoicePhase phase)
    {
        if (IsDisposed) return;
        VoicePhaseChanged?.Invoke(phase);
        StateChanged?.Invoke();
    }

    private void OnLinkVoiceStarted()
    {
        if (IsDisposed) return;
        var voice = Config.Voice;
        string shortcut = voice.Shortcut?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(shortcut)) return;

        bool isHoldStyle = voice.TriggerStyle == DictationTriggerStyle.HoldToTalk;
        DictationEngine engine = voice.Engine;
        lock (_dictationLock)
        {
            if (IsDisposed || _activeDictation != null) return;
            var session = new DictationSessionState(++_dictationGen, shortcut, voice.TriggerStyle, engine, Environment.TickCount64);
            _activeDictation = session;
            _dictationQueue = _dictationQueue.ContinueWith(_ =>
            {
                try
                {
                    if (IsDisposed) return;

                    if (isHoldStyle)
                    {
                        bool useHoldGuard = IsUsbKeyboardReady;
                        lock (_dictationLock)
                        {
                            if (IsDisposed || !ReferenceEquals(_activeDictation, session)) return;
                            session.StartDispatched = true;
                            session.GuardBegun = useHoldGuard;
                        }

                        if (useHoldGuard)
                            _keyGuard.BeginShortcutHold(shortcut, isHoldToTalk: true);
                        bool kodaForegroundForImeHold = engine is DictationEngine.WeChatInput or DictationEngine.DoubaoInput
                            && SafeIsOwnProcessForeground();
                        if (kodaForegroundForImeHold) NotifyKodaForegroundUipi(engine);
                        bool sentDown = _keyInjector.SendDown(shortcut);
                        if (useHoldGuard && (!sentDown || !IsUsbKeyboardReady))
                        {
                            _keyGuard.EndShortcutHold();
                            lock (_dictationLock) session.GuardBegun = false;
                        }
                        return;
                    }

                    DictationCaptureSnapshot snap = default;
                    if (_dictationMonitor != null)
                    {
                        snap = SafeProbeDictation(engine);
                    }

                    bool skipStartClick = false;
                    bool useClickGuard = false;
                    lock (_dictationLock)
                    {
                        if (IsDisposed || !ReferenceEquals(_activeDictation, session)) return;
                        session.StartDispatched = true;
                        if (snap.Supported && snap.EngineActiveAny)
                        {
                            skipStartClick = true;
                            session.SawEngineActive = true;
                        }
                        else
                        {
                            useClickGuard = IsUsbKeyboardReady;
                            session.GuardBegun = useClickGuard;
                        }
                    }

                    if (skipStartClick)
                    {
                        KodaLog.Info("Controller", $"Dictation engine ({engine}) is already active; skipping start toggle shortcut to stay in sync");
                    }
                    else
                    {
                        if (useClickGuard)
                            _keyGuard.BeginShortcutHold(shortcut, isHoldToTalk: false);
                        bool kodaForegroundForIme = engine is DictationEngine.WeChatInput or DictationEngine.DoubaoInput
                            && SafeIsOwnProcessForeground();
                        if (kodaForegroundForIme) NotifyKodaForegroundUipi(engine);
                        bool sentClick = _keyInjector.SendClick(shortcut);
                        if (useClickGuard)
                        {
                            if (sentClick && IsUsbKeyboardReady)
                                _keyGuard.CompleteShortcutRelease();
                            else
                                _keyGuard.EndShortcutHold();
                            lock (_dictationLock) session.GuardBegun = false;
                        }
                    }

                    StartDictationSyncTimer(session);
                }
                catch (Exception ex)
                {
                    KodaLog.Warn("Controller", $"Dictation start task error: {ex.Message}");
                }
            }, TaskScheduler.Default);
        }
    }

    private void OnLinkVoiceEnded(VoiceSessionTelemetry? telemetry)
    {
        if (IsDisposed) return;
        ReleaseDictationIfHeld();

        if (telemetry != null)
        {
            lock (_telemetryLock)
            {
                _lastTelemetry = telemetry;
                _totalSessionCount++;
                if (telemetry.HadSilenceWarning) _silentHealCount++;
                _gainAdvisor.RecordSession(telemetry);
            }
            SessionCompleted?.Invoke(telemetry);
        }
        StateChanged?.Invoke();
    }

    private Task ReleaseDictationIfHeld()
    {
        DictationSessionState? session;
        Task pending;
        lock (_dictationLock)
        {
            _dictationSyncTimer?.Dispose();
            _dictationSyncTimer = null;

            session = _activeDictation;
            if (session == null) return _dictationQueue;
            _activeDictation = null;

            _dictationQueue = _dictationQueue.ContinueWith(_ =>
            {
                bool startDispatched;
                bool guardBegun;
                bool suppressStop;
                bool sawEngineActive;
                lock (_dictationLock)
                {
                    startDispatched = session.StartDispatched;
                    guardBegun = session.GuardBegun;
                    suppressStop = session.SuppressStopToggle;
                    sawEngineActive = session.SawEngineActive;
                }

                bool useReleaseGrace = false;
                try
                {
                    if (startDispatched && !string.IsNullOrEmpty(session.Shortcut))
                    {
                        if (session.Style == DictationTriggerStyle.HoldToTalk)
                        {
                            if (guardBegun && IsUsbKeyboardReady)
                                _keyGuard.PrepareHoldRelease();
                            bool released = _keyInjector.Release();
                            useReleaseGrace = guardBegun && released && IsUsbKeyboardReady;
                        }
                        else if (!suppressStop)
                        {
                            bool shouldSendStop = true;
                            if (_dictationMonitor != null)
                            {
                                var snap = SafeProbeDictation(session.Engine);
                                long elapsedMs = Environment.TickCount64 - session.StartedTick;
                                if (snap.Supported && !snap.EngineActiveAny &&
                                    (sawEngineActive || (snap.EnginePresent && elapsedMs >= _dictationStopGraceMs)))
                                {
                                    shouldSendStop = false;
                                    KodaLog.Info("Controller", $"Dictation engine ({session.Engine}) is already inactive; skipping stop toggle shortcut to avoid state inversion");
                                }
                            }

                            if (shouldSendStop)
                            {
                                bool useStopGuard = IsUsbKeyboardReady;
                                if (useStopGuard)
                                {
                                    _keyGuard.BeginShortcutHold(session.Shortcut, isHoldToTalk: false);
                                    guardBegun = true;
                                }
                                bool sentStop = _keyInjector.SendClick(session.Shortcut);
                                useReleaseGrace = useStopGuard && sentStop && IsUsbKeyboardReady;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    KodaLog.Warn("Controller", $"Dictation stop task error: {ex.Message}");
                }
                finally
                {
                    if (guardBegun)
                    {
                        if (useReleaseGrace)
                            _keyGuard.CompleteShortcutRelease();
                        else
                            _keyGuard.EndShortcutHold();
                    }
                }
            }, TaskScheduler.Default);
            pending = _dictationQueue;
        }
        return pending;
    }

    internal Task WaitForDictationQueueAsync()
    {
        lock (_dictationLock) return _dictationQueue;
    }

    private void StartDictationSyncTimer(DictationSessionState session)
    {
        if (_dictationMonitor == null) return;
        lock (_dictationLock)
        {
            if (IsDisposed || !ReferenceEquals(_activeDictation, session)) return;
            _dictationSyncTimer?.Dispose();
            _dictationSyncTimer = new System.Threading.Timer(
                _ => PollDictationSync(session),
                null,
                _dictationSyncPollMs,
                _dictationSyncPollMs);
        }
    }

    private void PollDictationSync(DictationSessionState session)
    {
        if (Interlocked.Exchange(ref _dictationPollInFlight, 1) != 0) return;
        try
        {
            lock (_dictationLock)
            {
                if (IsDisposed || !ReferenceEquals(_activeDictation, session)) return;
            }

            var snap = SafeProbeDictation(session.Engine);
            if (!snap.Supported)
            {
                lock (_dictationLock)
                {
                    if (ReferenceEquals(_activeDictation, session))
                    {
                        _dictationSyncTimer?.Dispose();
                        _dictationSyncTimer = null;
                    }
                }
                return;
            }

            bool warnWrongMic = false;
            bool autoStopLink = false;
            long now = Environment.TickCount64;

            lock (_dictationLock)
            {
                if (IsDisposed || !ReferenceEquals(_activeDictation, session)) return;

                if (snap.EngineActiveAny)
                {
                    session.SawEngineActive = true;
                    session.InactiveSinceTick = 0;

                    if (!snap.EngineActiveOnCable)
                    {
                        if (session.WrongMicSinceTick == 0)
                        {
                            session.WrongMicSinceTick = now;
                        }
                        else if (!session.WrongMicWarned && now - session.WrongMicSinceTick >= 1200)
                        {
                            session.WrongMicWarned = true;
                            warnWrongMic = true;
                        }
                    }
                    else
                    {
                        session.WrongMicSinceTick = 0;
                    }
                }
                else
                {
                    session.WrongMicSinceTick = 0;
                    if (session.SawEngineActive)
                    {
                        if (session.InactiveSinceTick == 0)
                        {
                            session.InactiveSinceTick = now;
                        }
                        else if (now - session.InactiveSinceTick >= _dictationInactiveStopMs)
                        {
                            session.SuppressStopToggle = true;
                            _dictationSyncTimer?.Dispose();
                            _dictationSyncTimer = null;
                            autoStopLink = true;
                        }
                    }
                }
            }

            if (warnWrongMic && !IsDisposed)
            {
                KodaLog.Warn("Controller", $"Dictation engine ({session.Engine}) is capturing from a non-VB-CABLE microphone");
                NoticeRaised?.Invoke(KodaStrings.T(
                    "检测到语音输入法未使用 CABLE Output 麦克风，可能导致输入声音太小，请在系统或输入法中切换麦克风为 CABLE Output",
                    "Dictation app is not capturing from CABLE Output. Switch its microphone to CABLE Output in Windows or app settings."));
            }

            if (autoStopLink && !IsDisposed)
            {
                KodaLog.Info("Controller", $"Dictation engine ({session.Engine}) stopped capturing externally; stopping Koda voice session to stay in sync");
                FireAndForget(_link.StopVoiceAsync(), "AutoStopOnDictationInactive");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _dictationPollInFlight, 0);
        }
    }

    private DictationCaptureSnapshot SafeProbeDictation(DictationEngine engine)
    {
        if (_dictationMonitor == null) return default;
        try { return _dictationMonitor.Probe(engine); }
        catch { return default; }
    }

    private bool SafeIsOwnProcessForeground()
    {
        try { return _isOwnProcessForeground(); }
        catch { return false; }
    }

    private void NotifyKodaForegroundUipi(DictationEngine engine)
    {
        string engineName = KodaStrings.EngineName(engine);
        KodaLog.Info("Controller", $"Koda elevated window is currently foreground; Windows UIPI prevents {engine} from popping up while Koda has focus");
        NoticeRaised?.Invoke(KodaStrings.T(
            $"当前焦点在管理员权限的 Koda 窗口，Windows 安全隔离会阻止{engineName}弹出语音条；请先点击要输入文字的窗口再按语音键",
            $"Koda is elevated and currently focused. Windows UIPI blocks {engineName} from opening here — click your target text window first."));
    }

    /// <summary>
    /// Handles real-time ETW button edges. Pure SmartVoice buttons execute directly on the
    /// ETW callback thread (zero dispatcher hop) to hit the ~15 ms post-HID BLE radio window.
    /// </summary>
    internal void OnEtwButtonEvent(ulong address, G9N9NButton button, bool isDown)
    {
        if (IsDisposed) return;
        FastVoiceResult fastResult = TryHandleFastSmartVoiceCore(button, isDown);

        _dispatcher.BeginInvoke(() =>
        {
            if (IsDisposed) return;
            RemoteButtonActivity?.Invoke(button, isDown);

            if (_mappingPausedForCapture)
            {
                if (fastResult == FastVoiceResult.Started)
                {
                    ClearFastVoiceState();
                    FireAndForget(_link.StopVoiceAsync(), "StopVoiceAfterCapturePause");
                }
                return;
            }

            if (fastResult != FastVoiceResult.None || !Config.CustomMappingEnabled) return;

            var binding = _configStore.ReadBinding(button);
            if (isDown) _gestures.HandleDown(binding);
            else _gestures.HandleUp(button);
        });
    }

    internal bool TryHandleFastSmartVoice(G9N9NButton button, bool isDown) =>
        TryHandleFastSmartVoiceCore(button, isDown) != FastVoiceResult.None;

    private FastVoiceResult TryHandleFastSmartVoiceCore(G9N9NButton button, bool isDown)
    {
        if (IsDisposed) return FastVoiceResult.None;
        var snap = _fastSnapshot;
        if (!snap.MappingEnabled || _mappingPausedForCapture || !snap.PureSmartVoiceButtons.Contains(button))
            return FastVoiceResult.None;

        long now = Environment.TickCount64;
        if (isDown)
        {
            VoicePhase phase = _link.Phase;
            if (phase is VoicePhase.Streaming or VoicePhase.Opening)
            {
                lock (_fastLock)
                {
                    _fastVoicePressTick.Remove(button);
                    _fastStopConsumedButtons.Add(button);
                }
                FireAndForget(_link.StopVoiceAsync(), "FastStopVoice");
                return FastVoiceResult.Stopped;
            }

            if (phase == VoicePhase.Draining)
            {
                lock (_fastLock)
                {
                    _fastVoicePressTick.Remove(button);
                    _fastStopConsumedButtons.Add(button);
                }
                return FastVoiceResult.Ignored;
            }

            lock (_fastLock)
            {
                _fastStopConsumedButtons.Remove(button);
                _fastVoicePressTick[button] = now;
            }
            FireAndForget(_link.StartVoiceAsync($"Button:{button}"), "FastStartVoice");
            return FastVoiceResult.Started;
        }
        else
        {
            bool wasStop;
            long pressTick;
            bool hadPress;
            lock (_fastLock)
            {
                wasStop = _fastStopConsumedButtons.Remove(button);
                hadPress = _fastVoicePressTick.Remove(button, out pressTick);
            }

            if (wasStop || !hadPress) return FastVoiceResult.Ignored;

            long heldMs = now - pressTick;
            if (heldMs >= snap.HoldThresholdMs && _link.Phase is VoicePhase.Streaming or VoicePhase.Opening)
            {
                FireAndForget(_link.StopVoiceAsync(), "FastHoldReleaseStopVoice");
                return FastVoiceResult.Stopped;
            }
            return FastVoiceResult.Ignored;
        }
    }

    private Action ScheduleOnDispatcher(int delayMs, Action callback)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(10, delayMs))
        };
        bool cancelled = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!cancelled) callback();
        };
        timer.Start();
        return () =>
        {
            cancelled = true;
            timer.Stop();
        };
    }

    private void ExecuteAction(G9N9NButton button, ActionSpec spec)
    {
        switch (spec.Kind)
        {
            case ActionKind.None:
            case ActionKind.RepeatSingleClick:
                return;

            case ActionKind.SmartVoice:
            {
                var phase = _link.Phase;
                if (phase is VoicePhase.Streaming or VoicePhase.Opening)
                    FireAndForget(_link.StopVoiceAsync(), "GestureStopVoice");
                else if (phase == VoicePhase.Idle)
                    FireAndForget(_link.StartVoiceAsync($"Gesture:{button}"), "GestureStartVoice");
                return;
            }

            case ActionKind.DeleteLine:
                Win32InputSender.SendDeleteLine();
                return;

            case ActionKind.ScrollUp:
                Win32InputSender.SendMouseWheel(3);
                return;

            case ActionKind.ScrollDown:
                Win32InputSender.SendMouseWheel(-3);
                return;

            case ActionKind.PlayPause:
                Win32InputSender.SendKeyTap(Win32InputSender.VK_MEDIA_PLAY_PAUSE);
                return;

            case ActionKind.NextTrack:
                Win32InputSender.SendKeyTap(Win32InputSender.VK_MEDIA_NEXT_TRACK);
                return;

            case ActionKind.PreviousTrack:
                Win32InputSender.SendKeyTap(Win32InputSender.VK_MEDIA_PREV_TRACK);
                return;

            case ActionKind.VolumeUp:
                Win32InputSender.SendKeyTap(Win32InputSender.VK_VOLUME_UP);
                return;

            case ActionKind.VolumeDown:
                Win32InputSender.SendKeyTap(Win32InputSender.VK_VOLUME_DOWN);
                return;

            case ActionKind.VolumeMute:
                Win32InputSender.SendKeyTap(Win32InputSender.VK_VOLUME_MUTE);
                return;

            case ActionKind.MinimizeWindow:
                Win32InputSender.TryMinimizeForegroundWindow();
                return;

            case ActionKind.LockScreen:
                Win32InputSender.TryLockWorkStation();
                return;

            case ActionKind.CustomShortcut:
                if (!string.IsNullOrWhiteSpace(spec.Shortcut))
                    Win32InputSender.SendShortcutClick(spec.Shortcut);
                return;

            case ActionKind.TextSnippet:
                if (!string.IsNullOrWhiteSpace(spec.Text))
                    Win32InputSender.SendUnicodeText(spec.Text);
                return;

            case ActionKind.OpenUrl:
                Win32InputSender.TryOpenSafeUrl(spec.Url);
                return;

            default:
                var desc = ActionCatalog.Get(spec.Kind);
                if (!string.IsNullOrEmpty(desc.Shortcut))
                    Win32InputSender.SendShortcutClick(desc.Shortcut);
                return;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // 0. Unhook the global WH_KEYBOARD_LL keyboard hook BEFORE any blocking waits or
        //    injected key releases on the UI thread, so shutdown cannot stall system input.
        _keyGuard.Dispose();

        // 1. Unsubscribe all event sources and stop external input/watcher callbacks first
        _configStore.Saved -= ApplyConfigToServices;
        _configStore.SaveFailed -= OnConfigSaveFailed;
        if (_bleWatcher != null)
        {
            _bleWatcher.DeviceOsConnected -= OnBleWatcherDeviceOnline;
            _bleWatcher.BluetoothRadioRestored -= OnBleWatcherRadioRestored;
            _bleWatcher.Dispose();
        }

        _etw.ButtonEvent -= OnEtwButtonEvent;
        _etw.SourceBound -= OnEtwSourceBound;
        _etw.DeviceDisconnected -= OnEtwDeviceDisconnected;
        _etw.RedactedPacketDetected -= OnEtwRedactedPacketDetected;
        _etw.UnexpectedStop -= OnEtwUnexpectedStop;
        _etw.Dispose();

        _link.ConnectionChanged -= OnLinkConnectionChanged;
        _link.PhaseChanged -= OnLinkPhaseChanged;
        _link.AudioLevelChanged -= OnLinkAudioLevelChanged;
        _link.VoiceStarted -= OnLinkVoiceStarted;
        _link.VoiceEnded -= OnLinkVoiceEnded;
        _link.DiagnosticNotice -= OnLinkDiagnosticNotice;
        _link.DeviceInfoUpdated -= OnLinkDeviceInfoUpdated;

        // 2. Cancel background connection loop and let it exit before disposing its synchronization primitives
        try { _reconnectCts?.Cancel(); } catch { }
        try { if (_connectWake.CurrentCount == 0) _connectWake.Release(); } catch { }
        try { _connectionLoopTask?.Wait(500); } catch { }
        _connectionLoopTask = null;

        // 3. Reset gesture timers and drain dictation queue before disposing key injector and link
        ResetGestureAndFastState();
        try { ReleaseDictationIfHeld().Wait(1500); } catch { }
        Win32InputSender.ReleaseAllHeldKeys();

        _link.Dispose();
        _keyInjector.Dispose();
        _audioSink.Dispose();
        _connectWake.Dispose();
        _connectOpsLock.Dispose();
        _reconnectCts?.Dispose();
        _reconnectCts = null;
    }
}
