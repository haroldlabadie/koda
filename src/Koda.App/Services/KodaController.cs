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
        HashSet<G9N9NButton> PureSmartVoiceButtons);

    private sealed class DictationSessionState
    {
        public readonly int Generation;
        public readonly string Shortcut;
        public readonly DictationTriggerStyle Style;
        public readonly DictationEngine Engine;
        public readonly long StartedTick;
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
    private readonly SemaphoreSlim _connectWake = new(0, 1);

    private readonly object _fastLock = new();
    private volatile FastSmartVoiceSnapshot _fastSnapshot = new(true, 550, []);
    private readonly Dictionary<G9N9NButton, long> _fastVoicePressTick = new();
    private readonly HashSet<G9N9NButton> _fastStopConsumedButtons = [];

    private readonly object _dictationLock = new();
    private int _dictationGen;
    private DictationSessionState? _activeDictation;
    private System.Threading.Timer? _dictationSyncTimer;
    private int _dictationPollInFlight;
    private Task _dictationQueue = Task.CompletedTask;

    private CancellationTokenSource? _reconnectCts;
    private ulong _probeRound;
    private int _consecutiveConnectFailures;
    private int _etwRecoveryAttempts;
    private int _etwRecoveryInFlight;
    private int _reconnectInFlight;
    private bool _mappingPausedForCapture;
    private bool _disposed;

    public ConfigStore ConfigStore => _configStore;
    public KodaConfig Config => _configStore.Current;
    public IG9N9NLink Link => _link;
    public IAudioSink AudioSink => _audioSink;
    public bool IsEtwRunning => _etw.IsRunning;
    public bool IsEtwBound => _etw.IsBound;
    public bool IsUsbKeyboardReady => (_keyInjector as UsbKeyboardInjector)?.IsUsbBackendActive ?? true;
    public AudioHealthState AudioHealth { get; private set; } = AudioHealthState.Ready;
    public string AudioHealthDetail { get; private set; } = "检测中…";
    public VoiceSessionTelemetry? LastTelemetry { get; private set; }
    public GainAdvice CurrentGainAdvice => _gainAdvisor.Evaluate(Config.Voice.GainDb);
    public int SilentHealCount { get; private set; }
    public int TotalSessionCount { get; private set; }
    public bool IsMappingPausedForCapture
    {
        get => _mappingPausedForCapture;
        set => _mappingPausedForCapture = value;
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
        _link.AudioLevelChanged += lvl => AudioLevelChanged?.Invoke(lvl);
        _link.VoiceStarted += OnLinkVoiceStarted;
        _link.VoiceEnded += OnLinkVoiceEnded;
        _link.DiagnosticNotice += msg => NoticeRaised?.Invoke(msg);
        _link.DeviceInfoUpdated += OnLinkDeviceInfoUpdated;

        _etw.ButtonEvent += OnEtwButtonEvent;
        _etw.SourceBound += _ =>
        {
            Interlocked.Exchange(ref _etwRecoveryAttempts, 0);
            StateChanged?.Invoke();
        };
        _etw.DeviceDisconnected += addr => { _ = _link.DisconnectAsync(); };
        _etw.RedactedPacketDetected += _ => NoticeRaised?.Invoke(KodaStrings.T(
            "Windows 拦截了遥控器按键信号，请重启蓝牙或重启电脑以使设置生效",
            "Windows redacted BLE HID packets. Restart Bluetooth or reboot to restore key capture."));
        _etw.UnexpectedStop += OnEtwUnexpectedStop;

        if (_bleWatcher != null)
        {
            _bleWatcher.DeviceOsConnected += OnBleWatcherDeviceOnline;
            _bleWatcher.BluetoothRadioRestored += OnBleWatcherRadioRestored;
        }

        _configStore.Saved += ApplyConfigToServices;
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
        _keyGuard.Install();
        _bleWatcher?.EnsureStarted();
        _ = Task.Run(() =>
        {
            RefreshAudioHealth();
            _keyInjector.WarmUp();
            StateChanged?.Invoke();
        });

        _reconnectCts = new CancellationTokenSource();
        _ = RunConnectionLoopAsync(_reconnectCts.Token);
    }

    public AudioHealthState RefreshAudioHealth()
    {
        AudioHealth = _audioSink.ProbeHealth(out string detail);
        AudioHealthDetail = detail;
        StateChanged?.Invoke();
        return AudioHealth;
    }

    public async Task<IReadOnlyList<DiscoveredRemote>> ScanPairedRemotesAsync(CancellationToken ct = default) =>
        await _link.FindPairedRemotesAsync(ct).ConfigureAwait(false);

    public async Task<bool> ConnectRemoteAsync(ulong address, string? name = null, CancellationToken ct = default)
    {
        if (address == 0) return false;
        _configStore.Update(cfg =>
        {
            cfg.Remote ??= new RemoteRecord();
            cfg.Remote.BluetoothAddress = address;
            if (!string.IsNullOrWhiteSpace(name)) cfg.Remote.Name = name;
        });
        return await _link.ConnectAsync(address, ct).ConfigureAwait(false);
    }

    public Task ReconnectNowAsync()
    {
        if (Interlocked.Exchange(ref _reconnectInFlight, 1) != 0)
            return Task.CompletedTask;

        // Hop off the caller thread (WPF UI thread) immediately before touching BLE/audio state.
        return Task.Run(async () =>
        {
            try
            {
                ulong addr = Config.Remote?.BluetoothAddress ?? 0;
                if (addr != 0)
                {
                    if (await _link.ConnectAsync(addr).ConfigureAwait(false))
                    {
                        _consecutiveConnectFailures = 0;
                        return;
                    }
                }

                var found = await _link.FindPairedRemotesAsync().ConfigureAwait(false);
                if (found.Count > 0)
                {
                    var preferred = found.FirstOrDefault(r => r.IsConnected);
                    var target = preferred.BluetoothAddress != 0 ? preferred : found[0];
                    await ConnectRemoteAsync(target.BluetoothAddress, target.Name).ConfigureAwait(false);
                }
                else
                {
                    NoticeRaised?.Invoke(KodaStrings.T(
                        "未发现已配对的 Chromecast 遥控器，请先在 Windows 蓝牙中配对",
                        "No paired Chromecast Remote found. Pair it in Windows Bluetooth settings first."));
                }
            }
            catch (Exception ex)
            {
                KodaLog.Warn("Controller", $"ReconnectNowAsync error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _reconnectInFlight, 0);
            }
        });
    }

    public void ApplyConfigToServices()
    {
        var cfg = Config;
        int holdMs = Math.Clamp(cfg.Voice.HoldThresholdMs, 250, 1500);
        _link.NativeVoiceMode = cfg.Voice.NativeVoiceMode;
        _link.LinearGain = AudioProcessor.DbToLinear(cfg.Voice.GainDb);
        _link.AutoStopMinutes = cfg.Voice.AutoStopMinutes;
        _link.AutoRecoverSilentStream = cfg.Voice.AutoRecoverSilentStream;
        _link.NativeHoldThresholdMs = holdMs;

        var smartSet = new HashSet<G9N9NButton>();
        foreach (var b in cfg.Bindings)
        {
            if (b.IsPureSmartVoice) smartSet.Add(b.Button);
        }

        _fastSnapshot = new FastSmartVoiceSnapshot(
            cfg.CustomMappingEnabled,
            holdMs,
            smartSet);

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
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_link.IsReady)
                {
                    ulong target = Config.Remote?.BluetoothAddress ?? 0;
                    string? targetName = Config.Remote?.Name;

                    if (target == 0 || _consecutiveConnectFailures >= 3)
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
                            _consecutiveConnectFailures = 0;
                        }
                    }

                    if (target != 0)
                    {
                        bool ok = await _link.ConnectAsync(target, ct).ConfigureAwait(false);
                        _consecutiveConnectFailures = ok ? 0 : _consecutiveConnectFailures + 1;
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { KodaLog.Warn("Controller", $"Auto-connect cycle error: {ex.Message}"); }

            try
            {
                await _connectWake.WaitAsync(5000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void SignalConnectWake()
    {
        if (_disposed) return;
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
        if (_disposed || _link.IsReady) return;
        ulong saved = Config.Remote?.BluetoothAddress ?? 0;
        if (saved != 0 && saved != address) return;
        KodaLog.Info("Controller", $"BLE watcher detected remote online (0x{address:X12}, {source}); waking auto-connect");
        SignalConnectWake();
    }

    private void OnBleWatcherRadioRestored()
    {
        if (_disposed || _link.IsReady) return;
        KodaLog.Info("Controller", "Bluetooth radio restored; waking auto-connect");
        SignalConnectWake();
    }

    private void OnEtwUnexpectedStop(string reason)
    {
        KodaLog.Warn("Controller", $"ETW receiver stopped unexpectedly: {reason}");
        StateChanged?.Invoke();
        if (_disposed || !_link.IsReady) return;
        _ = RecoverEtwAsync(reason);
    }

    internal async Task<bool> RecoverEtwAsync(string reason, int? overrideDelayMs = null)
    {
        if (Interlocked.Exchange(ref _etwRecoveryInFlight, 1) != 0) return false;
        try
        {
            if (_disposed || !_link.IsReady) return false;
            int attempt = Interlocked.Increment(ref _etwRecoveryAttempts);
            if (attempt > 5)
            {
                KodaLog.Warn("Controller", $"ETW auto-recovery paused after {attempt - 1} attempts ({reason})");
                NoticeRaised?.Invoke(KodaStrings.T(
                    "按键监听意外中断且自动恢复失败，请点击「重连」或重启 Koda",
                    "Key capture stopped and auto-recovery failed. Click Reconnect or restart Koda."));
                return false;
            }

            int delayMs = overrideDelayMs ?? attempt switch
            {
                1 => 400,
                2 => 1000,
                _ => 2000
            };
            if (delayMs > 0)
                await Task.Delay(delayMs).ConfigureAwait(false);

            if (_disposed || !_link.IsReady) return false;
            ulong addr = _link.ConnectedAddress;
            if (addr == 0) return false;

            var marker = Guid.NewGuid();
            var hints = _link.EtwHints;
            KodaLog.Info("Controller", $"Attempting ETW auto-recovery #{attempt} for 0x{addr:X12}");
            if (_etw.Start(addr, marker, hints))
            {
                await ProbeEtwAsync(marker).ConfigureAwait(false);
                StateChanged?.Invoke();
                return true;
            }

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
        if (connected)
        {
            Interlocked.Exchange(ref _etwRecoveryAttempts, 0);
            ulong addr = _link.ConnectedAddress;
            var marker = Guid.NewGuid();
            var hints = _link.EtwHints;
            if (_etw.Start(addr, marker, hints))
            {
                _ = ProbeEtwAsync(marker);
            }
        }
        else
        {
            ReleaseDictationIfHeld();
        }

        ConnectionChanged?.Invoke(connected, message);
        StateChanged?.Invoke();
    }

    private async Task ProbeEtwAsync(Guid marker)
    {
        ulong round = Interlocked.Increment(ref _probeRound);
        _etw.BeginProbe(round);
        try
        {
            await _link.ProbeGattMarkerAsync(marker).ConfigureAwait(false);
        }
        finally
        {
            _etw.EndProbe(round);
            StateChanged?.Invoke();
        }
    }

    private void OnLinkDeviceInfoUpdated()
    {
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
        StateChanged?.Invoke();
    }

    private void OnLinkPhaseChanged(VoicePhase phase)
    {
        VoicePhaseChanged?.Invoke(phase);
        StateChanged?.Invoke();
    }

    private void OnLinkVoiceStarted()
    {
        var voice = Config.Voice;
        string shortcut = voice.Shortcut?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(shortcut)) return;

        bool isHoldStyle = voice.TriggerStyle == DictationTriggerStyle.HoldToTalk;
        DictationEngine engine = voice.Engine;
        lock (_dictationLock)
        {
            if (_activeDictation != null) return;
            var session = new DictationSessionState(++_dictationGen, shortcut, voice.TriggerStyle, engine, Environment.TickCount64);
            _activeDictation = session;
            _keyGuard.BeginShortcutHold(shortcut, isHoldStyle);
            _dictationQueue = _dictationQueue.ContinueWith(_ =>
            {
                if (_disposed) return;

                bool kodaForegroundForIme = engine is DictationEngine.WeChatInput or DictationEngine.DoubaoInput
                    && SafeIsOwnProcessForeground();

                if (isHoldStyle)
                {
                    if (kodaForegroundForIme) NotifyKodaForegroundUipi(engine);
                    _keyInjector.SendDown(shortcut);
                    return;
                }

                bool skipStartClick = false;
                if (_dictationMonitor != null)
                {
                    var snap = SafeProbeDictation(engine);
                    if (snap.Supported && snap.EngineActiveAny)
                    {
                        skipStartClick = true;
                        lock (_dictationLock)
                        {
                            session.SawEngineActive = true;
                        }
                        KodaLog.Info("Controller", $"Dictation engine ({engine}) is already active; skipping start toggle shortcut to stay in sync");
                    }
                }

                if (!skipStartClick)
                {
                    if (kodaForegroundForIme) NotifyKodaForegroundUipi(engine);
                    _keyInjector.SendClick(shortcut);
                }

                StartDictationSyncTimer(session);
            }, TaskScheduler.Default);
        }
    }

    private void OnLinkVoiceEnded(VoiceSessionTelemetry? telemetry)
    {
        ReleaseDictationIfHeld();

        if (telemetry != null)
        {
            LastTelemetry = telemetry;
            TotalSessionCount++;
            if (telemetry.HadSilenceWarning) SilentHealCount++;
            _gainAdvisor.RecordSession(telemetry);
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
                try
                {
                    if (!string.IsNullOrEmpty(session.Shortcut))
                    {
                        if (session.Style == DictationTriggerStyle.HoldToTalk)
                        {
                            _keyInjector.Release();
                        }
                        else
                        {
                            bool suppressStop;
                            bool sawEngineActive;
                            lock (_dictationLock)
                            {
                                suppressStop = session.SuppressStopToggle;
                                sawEngineActive = session.SawEngineActive;
                            }

                            if (!suppressStop)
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
                                    _keyInjector.SendClick(session.Shortcut);
                                }
                            }
                        }
                    }
                }
                finally
                {
                    _keyGuard.EndShortcutHold();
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
            if (_disposed || !ReferenceEquals(_activeDictation, session)) return;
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
                if (_disposed || !ReferenceEquals(_activeDictation, session)) return;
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
                if (_disposed || !ReferenceEquals(_activeDictation, session)) return;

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

            if (warnWrongMic)
            {
                KodaLog.Warn("Controller", $"Dictation engine ({session.Engine}) is capturing from a non-VB-CABLE microphone");
                NoticeRaised?.Invoke(KodaStrings.T(
                    "检测到语音输入法未使用 CABLE Output 麦克风，可能导致输入声音太小，请在系统或输入法中切换麦克风为 CABLE Output",
                    "Dictation app is not capturing from CABLE Output. Switch its microphone to CABLE Output in Windows or app settings."));
            }

            if (autoStopLink)
            {
                KodaLog.Info("Controller", $"Dictation engine ({session.Engine}) stopped capturing externally; stopping Koda voice session to stay in sync");
                _ = _link.StopVoiceAsync();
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
        bool handledFast = TryHandleFastSmartVoice(button, isDown);

        _dispatcher.BeginInvoke(() =>
        {
            RemoteButtonActivity?.Invoke(button, isDown);

            if (_mappingPausedForCapture)
            {
                if (handledFast && isDown) _ = _link.StopVoiceAsync();
                return;
            }

            if (handledFast || !Config.CustomMappingEnabled) return;

            var binding = Config.GetOrCreateBinding(button);
            if (isDown) _gestures.HandleDown(binding);
            else _gestures.HandleUp(button);
        });
    }

    internal bool TryHandleFastSmartVoice(G9N9NButton button, bool isDown)
    {
        var snap = _fastSnapshot;
        if (!snap.MappingEnabled || _mappingPausedForCapture || !snap.PureSmartVoiceButtons.Contains(button))
            return false;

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
                _ = _link.StopVoiceAsync();
                return true;
            }

            lock (_fastLock)
            {
                _fastStopConsumedButtons.Remove(button);
                _fastVoicePressTick[button] = now;
            }
            _ = _link.StartVoiceAsync($"Button:{button}");
            return true;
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

            if (wasStop || !hadPress) return true;

            long heldMs = now - pressTick;
            if (heldMs >= snap.HoldThresholdMs && _link.Phase is VoicePhase.Streaming or VoicePhase.Opening)
            {
                _ = _link.StopVoiceAsync();
            }
            return true;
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
                if (_link.Phase is VoicePhase.Streaming or VoicePhase.Opening) _ = _link.StopVoiceAsync();
                else _ = _link.StartVoiceAsync($"Gesture:{button}");
                return;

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
        if (_disposed) return;
        _disposed = true;
        try { _reconnectCts?.Cancel(); } catch { }
        _reconnectCts?.Dispose();
        if (_bleWatcher != null)
        {
            _bleWatcher.DeviceOsConnected -= OnBleWatcherDeviceOnline;
            _bleWatcher.BluetoothRadioRestored -= OnBleWatcherRadioRestored;
            _bleWatcher.Dispose();
        }
        _connectWake.Dispose();
        _gestures.Reset();
        try { ReleaseDictationIfHeld().Wait(250); } catch { }
        Win32InputSender.ReleaseAllHeldKeys();
        _keyGuard.Dispose();
        _etw.UnexpectedStop -= OnEtwUnexpectedStop;
        _etw.Dispose();
        _link.Dispose();
        _keyInjector.Dispose();
        _audioSink.Dispose();
    }
}
