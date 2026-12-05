using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Koda.Core.Audio;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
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

    private readonly ConfigStore _configStore;
    private readonly IAudioSink _audioSink;
    private readonly IG9N9NLink _link;
    private readonly G9N9NEtwReceiver _etw;
    private readonly IKeyInjector _keyInjector;
    private readonly VoiceKeyGuard _keyGuard;
    private readonly Dispatcher _dispatcher;
    private readonly GestureEngine _gestures;

    private readonly object _fastLock = new();
    private volatile FastSmartVoiceSnapshot _fastSnapshot = new(true, 550, []);
    private readonly Dictionary<G9N9NButton, long> _fastVoicePressTick = new();
    private readonly HashSet<G9N9NButton> _fastStopConsumedButtons = [];

    private readonly object _dictationLock = new();
    private bool _dictationActive;
    private string? _dictationShortcut;
    private DictationTriggerStyle _dictationStyle;
    private Task _dictationQueue = Task.CompletedTask;

    private CancellationTokenSource? _reconnectCts;
    private ulong _probeRound;
    private int _consecutiveConnectFailures;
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
        Dispatcher dispatcher)
    {
        _configStore = configStore;
        _audioSink = audioSink;
        _link = link;
        _etw = etw;
        _keyInjector = keyInjector;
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
        _etw.SourceBound += _ => StateChanged?.Invoke();
        _etw.DeviceDisconnected += addr => { _ = _link.DisconnectAsync(); };
        _etw.RedactedPacketDetected += _ => NoticeRaised?.Invoke("Windows 隐藏了按键报文，请重启蓝牙适配器或重启电脑以使 BthPort 注册表生效");

        _configStore.Saved += ApplyConfigToServices;
    }

    public static KodaController CreateLive(Dispatcher dispatcher)
    {
        var store = new ConfigStore();
        var sink = new VbCableAudioSink();
        var link = new G9N9NBluetoothLink(sink);
        var etw = new G9N9NEtwReceiver();
        var injector = new UsbKeyboardInjector();
        return new KodaController(store, sink, link, etw, injector, dispatcher);
    }

    public void StartBackgroundServices()
    {
        _keyGuard.Install();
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

    public async Task ReconnectNowAsync()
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
            NoticeRaised?.Invoke("未发现已配对的 Chromecast 遥控器，请先在 Windows 蓝牙中配对");
        }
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
        NoticeRaised?.Invoke("更新开机自启任务失败，请确认已使用管理员权限运行 Koda");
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

            try { await Task.Delay(5000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void OnLinkConnectionChanged(bool connected, string message)
    {
        if (connected)
        {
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
        lock (_dictationLock)
        {
            if (_dictationActive) return;
            _dictationActive = true;
            _dictationShortcut = shortcut;
            _dictationStyle = voice.TriggerStyle;
            _keyGuard.BeginShortcutHold(shortcut, isHoldStyle);
            _dictationQueue = _dictationQueue.ContinueWith(_ =>
            {
                if (_disposed) return;
                if (isHoldStyle) _keyInjector.SendDown(shortcut);
                else _keyInjector.SendClick(shortcut);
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
            SessionCompleted?.Invoke(telemetry);
        }
        StateChanged?.Invoke();
    }

    private Task ReleaseDictationIfHeld()
    {
        string? shortcut;
        DictationTriggerStyle style;
        Task pending;
        lock (_dictationLock)
        {
            if (!_dictationActive) return _dictationQueue;
            _dictationActive = false;
            shortcut = _dictationShortcut;
            style = _dictationStyle;
            _dictationShortcut = null;
            _dictationQueue = _dictationQueue.ContinueWith(_ =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(shortcut))
                    {
                        if (style == DictationTriggerStyle.HoldToTalk) _keyInjector.Release();
                        else _keyInjector.SendClick(shortcut);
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
        _gestures.Reset();
        try { ReleaseDictationIfHeld().Wait(250); } catch { }
        Win32InputSender.ReleaseAllHeldKeys();
        _keyGuard.Dispose();
        _etw.Dispose();
        _link.Dispose();
        _keyInjector.Dispose();
        _audioSink.Dispose();
    }
}
