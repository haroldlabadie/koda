using System.Buffers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Channels;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Security.Cryptography;
using Koda.Core.Audio;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Core.Protocol;
using Koda.Windows.Audio;
using Koda.Windows.Timing;

namespace Koda.Windows.Bluetooth;

/// <summary>
/// Dedicated WinRT BLE ATVV transport for Chromecast with Google TV Voice Remote (G9N9N).
/// Built specifically for the 0x011B Zhuhai Jieli firmware quirks:
/// - Immediate MIC_OPEN write inside the ~15 ms post-HID radio wake window
/// - Concurrent WASAPI playback start + immediate endpoint volume/mute guard
/// - Speech-pause-aware proactive audio window renewal across the ~60 s firmware cutoff
/// - Native Assistant button SmartToggle &amp; 0x011B delayed-tap / fast hold-to-talk release
/// - Silent-stream watchdog &amp; automatic in-session mic recovery ("音量过小" defense)
/// </summary>
public sealed class G9N9NBluetoothLink : IG9N9NLink
{
    private static readonly Guid DeviceInfoServiceUuid = new("0000180A-0000-1000-8000-00805F9B34FB");
    private static readonly Guid BatteryServiceUuid = new("0000180F-0000-1000-8000-00805F9B34FB");
    private static readonly Guid BatteryLevelUuid = new("00002A19-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HidServiceUuid = new("00001812-0000-1000-8000-00805F9B34FB");
    private static readonly Guid ModelNumberUuid = new("00002A24-0000-1000-8000-00805F9B34FB");
    private static readonly Guid FirmwareRevUuid = new("00002A26-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HardwareRevUuid = new("00002A27-0000-1000-8000-00805F9B34FB");
    private static readonly Guid ManufacturerUuid = new("00002A29-0000-1000-8000-00805F9B34FB");
    private static readonly Guid PnpIdUuid = new("00002A50-0000-1000-8000-00805F9B34FB");

    private const ushort ZhuhaiJieli011B = 0x011B;
    private const int BatteryPollIntervalMs = 10 * 60 * 1000;
    private const long RenewalTimeoutMs = 3_000;
    private const int RenewalStopAckTimeoutMs = 150;
    private const int RenewalGapMs = 24;
    private const int WatchdogIntervalMs = 100;
    private const int KeepAliveIntervalMs = 8_000;
    private const int MaxConsecutiveExtendFailures = 2;
    private const long HoldReleaseSilenceMs = 240;
    private const long NoPacketTimeoutMs = 4_000;
    private const long SilentHealCheckDelayMs = 1_100;
    private const long PureZeroHealDelayMs = 1_450;
    private const float PureZeroThreshold = 0.0005f;
    private const int MaxQueuedAudioPackets = 256;
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMilliseconds(2_500);
    private static readonly TimeSpan AudioStartTimeout = TimeSpan.FromMilliseconds(2_500);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PairedScanTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(10);

    private enum WorkKind { Audio, Sync, Reset, Flush, PacketLoss }

    private readonly record struct AudioWork(
        WorkKind Kind,
        int AudioGen,
        byte[]? Pooled,
        int Length,
        int FrameSize,
        int SampleRate,
        float Gain,
        short Predictor,
        byte StepIndex,
        ushort FrameNumber,
        TaskCompletionSource<bool>? Completion);

    private readonly IAudioSink _audioSink;
    private readonly Action<string>? _playbackRecoveryHandler;
    private readonly ImaAdpcmDecoder _decoder = new();
    private readonly AudioProcessor _processor = new();
    private readonly AtvvFrameAccumulator _accumulator = new();
    private readonly NativeSmartToggleState _nativeToggle = new();
    private readonly VoiceRenewalPolicy _renewalPolicy = new();
    private readonly Channel<AudioWork> _audioChannel = Channel.CreateUnbounded<AudioWork>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Task _audioWorker;
    private readonly object _lock = new();
    private readonly object _metricsLock = new();
    private short[] _pcmScratch = new short[1024];
    private short[] _upsampleScratch = new short[2048];
    private short _lastUpsampleSample;
    private int _queuedAudioPackets;
    private int _packetLossPending;

    private BluetoothLEDevice? _device;
    private GattSession? _gattSession;
    private GattDeviceService? _atvvService;
    private GattDeviceService? _batteryService;
    private GattCharacteristic? _txChar;
    private GattCharacteristic? _audioChar;
    private GattCharacteristic? _controlChar;
    private GattCharacteristic? _batteryChar;
    private CancellationTokenSource? _connCts;

    private AtvvCapabilities? _caps;
    private int _frameSize = 120;
    private int _activeSampleRate = 16000;
    private ulong _connectedAddress;
    private string _connectedName = string.Empty;
    private volatile VoicePhase _phase = VoicePhase.Idle;
    private volatile ConnectionState _connectionState = ConnectionState.Disconnected;
    private string _connectionDetail = "等待遥控器连接";
    private volatile int _connGen;
    private int _sessionGen;
    private volatile int _audioGen;
    private int _activeSinkGen;
    private int _disposed;

    private TaskCompletionSource<AtvvCapabilities?>? _capsTcs;
    private TaskCompletionSource<bool>? _audioStartTcs;
    private TaskCompletionSource<bool>? _audioStopTcs;
    private TaskCompletionSource<bool>? _renewalStopTcs;
    private Timer? _watchdogTimer;
    private Timer? _keepAliveTimer;
    private Timer? _batteryPollTimer;
    private int _keepAliveInFlight;
    private int _batteryRefreshInFlight;
    private int _consecutiveExtendFailures;

    // Session metrics & self-heal state
    private byte? _sessionId;
    private bool _voiceStartedEmitted;
    private bool _cancelOpenPending;
    private bool _openCanceledByUser;
    private bool _remoteHoldToTalk;
    private bool _awaitingRenewal;
    private bool _awaitingNativeReopen;
    private ulong _expectedNativeReopenGen;
    private bool _awaitingFirstRenewalPacket;
    private long _renewalSentTick;
    private long _renewalCycleStartTick;
    private long _renewalAudioStartTick;
    private int _renewalStopAckMs = -1;
    private int _renewalCount;
    private bool _silentHealAttempted;
    private bool _awaitingSilentHeal;
    private bool _hadSilenceWarning;
    private DateTime _sessionStartedAt;
    private long _sessionOpenStartTick;
    private long _sessionOpenLatencyMs;
    private long _streamingStartedTick;
    private long _windowStartedTick;
    private long _lastPacketTick;
    private long _packetCount;
    private float _peakSessionLevel;
    private float _topRawPeak1;
    private float _topRawPeak2;
    private float _topRawPeak3;
    private string _triggerSource = "Host";

    public bool IsConnected
    {
        get
        {
            BluetoothLEDevice? dev;
            lock (_lock) dev = _device;
            if (dev == null) return false;
            try { return dev.ConnectionStatus == BluetoothConnectionStatus.Connected; }
            catch { return false; }
        }
    }
    public bool IsReady { get; private set; }
    public ConnectionState ConnectionState => _connectionState;
    public string ConnectionDetail => _connectionDetail;
    public VoicePhase Phase => _phase;
    public ulong ConnectedAddress { get { lock (_lock) return _connectedAddress; } }
    public string ConnectedName { get { lock (_lock) return _connectedName; } }
    public ushort? ProductVersion { get; private set; }
    public string? FirmwareRevision { get; private set; }
    public string? Manufacturer { get; private set; }
    public int BatteryPercent { get; private set; } = -1;
    public EtwFilterHints EtwHints { get; private set; }

    public NativeVoiceMode NativeVoiceMode { get; set; } = NativeVoiceMode.SmartToggle;
    public float LinearGain { get; set; } = AudioProcessor.DbToLinear(10.0);
    public int AutoStopMinutes { get; set; } = 5;
    public bool AutoRecoverSilentStream { get; set; } = true;
    public int NativeHoldThresholdMs { get; set; } = 550;

    public event Action<bool, string>? ConnectionChanged;
    public event Action<VoicePhase>? PhaseChanged;
    public event Action<float>? AudioLevelChanged;
    public event Action? VoiceStarted;
    public event Action<VoiceSessionTelemetry?>? VoiceEnded;
    public event Action<string>? DiagnosticNotice;
    public event Action? DeviceInfoUpdated;

    private bool Is011B => ProductVersion == ZhuhaiJieli011B || ProductVersion == null;
    private ushort AtvvVersion => _caps?.Version ?? 0x0100;
    private byte SelectedCodec => _caps?.SelectedCodec ?? AtvvProtocol.CodecAdpcm16k;

    public G9N9NBluetoothLink(IAudioSink audioSink)
    {
        _audioSink = audioSink;
        if (_audioSink is VbCableAudioSink vb)
        {
            _playbackRecoveryHandler = OnPlaybackRecoveryFailed;
            vb.PlaybackRecoveryFailed += _playbackRecoveryHandler;
        }
        _audioWorker = Task.Run(RunAudioWorkerAsync);
    }

    private void OnPlaybackRecoveryFailed(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        DiagnosticNotice?.Invoke($"音频输出中断: {reason}");
        _ = StopVoiceAsync();
    }

    public async Task<IReadOnlyList<DiscoveredRemote>> FindPairedRemotesAsync(CancellationToken ct = default)
    {
        var list = new List<DiscoveredRemote>();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(PairedScanTimeout);
        var scanToken = timeoutCts.Token;
        try
        {
            var infos = await AwaitWinRtAsync(
                DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)),
                scanToken).ConfigureAwait(false);
            foreach (var info in infos)
            {
                if (!G9N9NProtocol.IsG9N9NName(info.Name)) continue;
                using var dev = await AwaitWinRtAsync(BluetoothLEDevice.FromIdAsync(info.Id), scanToken).ConfigureAwait(false);
                if (dev == null) continue;
                list.Add(new DiscoveredRemote(
                    dev.BluetoothAddress,
                    info.Name,
                    IsPaired: true,
                    IsConnected: dev.ConnectionStatus == BluetoothConnectionStatus.Connected,
                    Rssi: null));
            }
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
                KodaLog.Warn("BLE", "Paired device scan timed out");
        }
        catch (Exception ex)
        {
            KodaLog.Warn("BLE", $"Paired device scan failed: {ex.Message}");
        }
        return list;
    }

    public async Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;

        try
        {
            await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0) return false;

            int gen;
            CancellationToken connToken;
            await DisconnectAsync().ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested) return false;

            lock (_lock)
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                gen = ++_connGen;
                _connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connToken = _connCts.Token;
                _connectionState = ConnectionState.Connecting;
                _connectionDetail = "正在连接遥控器…";
            }
            ConnectionChanged?.Invoke(false, "正在连接遥控器…");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(connToken);
            timeoutCts.CancelAfter(ConnectTimeout);
            var stepToken = timeoutCts.Token;

            BluetoothLEDevice? localDevice = null;
            GattSession? localSession = null;
            GattDeviceService? localService = null;

            try
            {
                localDevice = await AwaitWinRtAsync(BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress), stepToken).ConfigureAwait(false);
                if (localDevice == null)
                {
                    SetConnectionFailureIfCurrent(gen, ConnectionState.Disconnected, "未找到蓝牙遥控器");
                    return false;
                }

                try
                {
                    localSession = await AwaitWinRtAsync(GattSession.FromDeviceIdAsync(localDevice.BluetoothDeviceId), stepToken).ConfigureAwait(false);
                    localSession.MaintainConnection = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    KodaLog.Info("BLE", $"GattSession.MaintainConnection skipped: {ex.Message}");
                }

                var svcResult = await AwaitWinRtAsync(localDevice.GetGattServicesForUuidAsync(AtvvProtocol.ServiceUuid, BluetoothCacheMode.Uncached), stepToken).ConfigureAwait(false);
                if (svcResult.Status != GattCommunicationStatus.Success || svcResult.Services.Count == 0)
                {
                    SetConnectionFailureIfCurrent(gen, ConnectionState.Disconnected, "遥控器休眠或未就绪（请按任意键唤醒）");
                    return false;
                }

                localService = svcResult.Services[0];
                for (int i = 1; i < svcResult.Services.Count; i++)
                {
                    try { svcResult.Services[i].Dispose(); } catch { }
                }

                var tx = await GetCharAsync(localService, AtvvProtocol.TxUuid, stepToken).ConfigureAwait(false);
                var audio = await GetCharAsync(localService, AtvvProtocol.AudioUuid, stepToken).ConfigureAwait(false);
                var ctrl = await GetCharAsync(localService, AtvvProtocol.ControlUuid, stepToken).ConfigureAwait(false);

                if (tx == null || audio == null || ctrl == null)
                {
                    SetConnectionFailureIfCurrent(gen, ConnectionState.Error, "遥控器语音通道不完整");
                    return false;
                }

                string deviceName = localDevice.Name ?? string.Empty;
                ulong deviceAddr = localDevice.BluetoothAddress;
                var capsTcs = new TaskCompletionSource<AtvvCapabilities?>(TaskCreationOptions.RunContinuationsAsynchronously);
                BluetoothLEDevice device;
                GattDeviceService service;
                lock (_lock)
                {
                    if (gen != _connGen || Volatile.Read(ref _disposed) != 0)
                        return false;

                    device = localDevice; localDevice = null;
                    service = localService; localService = null;
                    _device = device;
                    _connectedAddress = deviceAddr;
                    _connectedName = deviceName;
                    _gattSession = localSession; localSession = null;
                    _atvvService = service;
                    _txChar = tx;
                    _audioChar = audio;
                    _controlChar = ctrl;
                    _capsTcs = capsTcs;
                }

                device.ConnectionStatusChanged += OnConnectionStatusChanged;
                audio.ValueChanged += OnAudioNotification;
                ctrl.ValueChanged += OnControlNotification;

                bool stillOwnedAfterSub;
                lock (_lock) stillOwnedAfterSub = gen == _connGen && ReferenceEquals(_device, device);
                if (!stillOwnedAfterSub)
                {
                    try { audio.ValueChanged -= OnAudioNotification; } catch { }
                    try { ctrl.ValueChanged -= OnControlNotification; } catch { }
                    try { device.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
                    return false;
                }

                var aSub = await AwaitWinRtAsync(audio.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify), stepToken).ConfigureAwait(false);
                var cSub = await AwaitWinRtAsync(ctrl.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify), stepToken).ConfigureAwait(false);
                if (aSub != GattCommunicationStatus.Success || cSub != GattCommunicationStatus.Success)
                {
                    await DisconnectCoreAsync(gen, ConnectionState.Error, "订阅语音通知失败", emitAlways: true).ConfigureAwait(false);
                    return false;
                }

                var capWrite = await WriteTxAsync(tx, AtvvProtocol.BuildGetCapabilities(), WriteTimeout, stepToken).ConfigureAwait(false);
                if (capWrite != GattCommunicationStatus.Success)
                {
                    await DisconnectCoreAsync(gen, ConnectionState.Error, "遥控器语音初始化失败", emitAlways: true).ConfigureAwait(false);
                    return false;
                }

                using var capsDelayCts = CancellationTokenSource.CreateLinkedTokenSource(stepToken);
                var completed = await Task.WhenAny(capsTcs.Task, Task.Delay(3000, capsDelayCts.Token)).ConfigureAwait(false);
                capsDelayCts.Cancel();
                var caps = completed == capsTcs.Task ? capsTcs.Task.Result : null;
                if (caps == null)
                {
                    await DisconnectCoreAsync(gen, ConnectionState.Error, "遥控器语音初始化超时", emitAlways: true).ConfigureAwait(false);
                    return false;
                }

                var hints = await DiscoverEtwHintsAsync(device, service, tx.AttributeHandle, audio.AttributeHandle, ctrl.AttributeHandle, stepToken).ConfigureAwait(false);

                lock (_lock)
                {
                    if (gen != _connGen) return false;
                    _caps = caps;
                    _frameSize = caps.FrameSize;
                    _activeSampleRate = caps.SampleRate;
                    EtwHints = hints;
                    IsReady = true;
                    _connectionState = ConnectionState.Connected;
                    _connectionDetail = deviceName;
                }

                KodaLog.Info("BLE", $"Connected '{deviceName}' (0x{bluetoothAddress:X12}), frame={_frameSize}B, ATVV=0x{caps.Version:X4}");
                ConnectionChanged?.Invoke(true, deviceName);
                _ = LoadHardwareAndBatteryAsync(device, gen, connToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                if (gen != _connGen)
                    return false;
                if (connToken.IsCancellationRequested)
                {
                    await DisconnectCoreAsync(gen, ConnectionState.Disconnected, "连接已取消", emitAlways: true).ConfigureAwait(false);
                    return false;
                }

                KodaLog.Warn("BLE", $"Connect timed out for 0x{bluetoothAddress:X12}");
                await DisconnectCoreAsync(gen, ConnectionState.Disconnected, "连接遥控器超时（请按任意键唤醒后重试）", emitAlways: true).ConfigureAwait(false);
                return false;
            }
            catch (Exception ex)
            {
                if (gen != _connGen) return false;
                KodaLog.Error("BLE", $"Connect failed for 0x{bluetoothAddress:X12}", ex);
                await DisconnectCoreAsync(gen, ConnectionState.Error, $"连接异常: {ex.Message}", emitAlways: true).ConfigureAwait(false);
                return false;
            }
            finally
            {
                try { localService?.Dispose(); } catch { }
                try { if (localSession != null) localSession.MaintainConnection = false; } catch { }
                try { localSession?.Dispose(); } catch { }
                try { localDevice?.Dispose(); } catch { }
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private void SetConnectionFailureIfCurrent(int expectedGen, ConnectionState state, string detail)
    {
        bool shouldEmit = false;
        lock (_lock)
        {
            if (_connGen == expectedGen)
            {
                _connectionState = state;
                _connectionDetail = detail;
                shouldEmit = true;
            }
        }
        if (shouldEmit) ConnectionChanged?.Invoke(false, detail);
    }

    public Task DisconnectAsync() =>
        DisconnectCoreAsync(expectedGen: null, ConnectionState.Disconnected, "遥控器已断开", emitAlways: false);

    private async Task DisconnectCoreAsync(int? expectedGen, ConnectionState nextState, string nextDetail, bool emitAlways)
    {
        bool hadDevice;
        bool phaseChanged;
        int sinkGenToStop;
        string emitDetail;
        CancellationTokenSource? connCts;
        GattDeviceService? atvvService;
        GattDeviceService? batteryService;
        GattSession? gattSession;
        BluetoothLEDevice? device;
        GattCharacteristic? audioChar;
        GattCharacteristic? controlChar;
        GattCharacteristic? batteryChar;

        lock (_lock)
        {
            if (expectedGen.HasValue && _connGen != expectedGen.Value)
                return;

            bool wasConnecting = _connectionState == ConnectionState.Connecting;
            hadDevice = _device != null || IsReady || wasConnecting;
            emitDetail = emitAlways || string.IsNullOrEmpty(_connectedName) ? nextDetail : _connectedName;
            sinkGenToStop = _audioSink.StreamGeneration;
            _connGen++;
            _sessionGen++;
            _audioGen++;
            IsReady = false;
            _connectedAddress = 0;
            _connectedName = string.Empty;
            _connectionState = nextState;
            _connectionDetail = nextDetail;
            ProductVersion = null;
            FirmwareRevision = null;
            Manufacturer = null;
            BatteryPercent = -1;
            phaseChanged = TrySetPhaseLocked(VoicePhase.Idle);
            _watchdogTimer?.Dispose(); _watchdogTimer = null;
            _keepAliveTimer?.Dispose(); _keepAliveTimer = null;
            _batteryPollTimer?.Dispose(); _batteryPollTimer = null;
            _consecutiveExtendFailures = 0;
            _nativeToggle.Reset();
            _voiceStartedEmitted = false;
            _awaitingRenewal = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _awaitingSilentHeal = false;
            _cancelOpenPending = false;
            _openCanceledByUser = false;
            _renewalStopTcs?.TrySetResult(false);
            _renewalStopTcs = null;

            connCts = _connCts; _connCts = null;
            audioChar = _audioChar; _audioChar = null;
            controlChar = _controlChar; _controlChar = null;
            batteryChar = _batteryChar; _batteryChar = null;
            atvvService = _atvvService; _atvvService = null;
            batteryService = _batteryService; _batteryService = null;
            gattSession = _gattSession; _gattSession = null;
            device = _device; _device = null;
            _txChar = null;
            _caps = null;
            _audioStartTcs?.TrySetResult(false);
            _audioStopTcs?.TrySetResult(true);
            _capsTcs?.TrySetResult(null);
        }

        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Idle);

        try { connCts?.Cancel(); } catch { }
        try { connCts?.Dispose(); } catch { }

        // Stop audio sink first (guarded by generation so a late cleanup can never kill a newer session),
        // then dispose WinRT BLE objects off the caller thread with a bounded wait.
        var cleanupTask = Task.Run(() =>
        {
            try { _audioSink.Stop(sinkGenToStop); } catch { }

            if (audioChar != null) { try { audioChar.ValueChanged -= OnAudioNotification; } catch { } }
            if (controlChar != null) { try { controlChar.ValueChanged -= OnControlNotification; } catch { } }
            if (batteryChar != null) { try { batteryChar.ValueChanged -= OnBatteryNotification; } catch { } }
            if (device != null) { try { device.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { } }

            try { atvvService?.Dispose(); } catch { }
            try { batteryService?.Dispose(); } catch { }
            try { if (gattSession != null) gattSession.MaintainConnection = false; } catch { }
            try { gattSession?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
        });

        using var cleanupDelayCts = new CancellationTokenSource();
        var done = await Task.WhenAny(cleanupTask, Task.Delay(1000, cleanupDelayCts.Token)).ConfigureAwait(false);
        cleanupDelayCts.Cancel();
        if (done != cleanupTask)
        {
            KodaLog.Warn("BLE", "Disconnect cleanup exceeded 1000ms; continuing teardown in background");
        }

        if (hadDevice || emitAlways) ConnectionChanged?.Invoke(false, emitDetail);
    }

    public async Task ProbeGattMarkerAsync(Guid marker, CancellationToken ct = default)
    {
        BluetoothLEDevice? dev;
        int gen;
        lock (_lock) { dev = _device; gen = _connGen; }
        if (dev == null) return;

        try
        {
            await Task.Delay(120, ct).ConfigureAwait(false);
            if (gen != _connGen) return;
            var res = await AwaitWinRtAsync(dev.GetGattServicesForUuidAsync(marker, BluetoothCacheMode.Uncached), ct).ConfigureAwait(false);
            foreach (var s in res.Services) s.Dispose();
            if (res.Status != GattCommunicationStatus.Success && gen == _connGen)
            {
                await Task.Delay(220, ct).ConfigureAwait(false);
                if (gen != _connGen) return;
                var retry = await AwaitWinRtAsync(dev.GetGattServicesForUuidAsync(marker, BluetoothCacheMode.Uncached), ct).ConfigureAwait(false);
                foreach (var s in retry.Services) s.Dispose();
            }
        }
        catch { }
    }

    public Task<bool> StartVoiceAsync(string triggerSource = "Host") =>
        StartVoiceCoreAsync(triggerSource, remoteHoldToTalk: false, beginNativeSmartToggle: false);

    private async Task<bool> StartVoiceCoreAsync(string triggerSource, bool remoteHoldToTalk, bool beginNativeSmartToggle)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;

        GattCharacteristic? tx;
        ushort version;
        byte codec;
        int connGen, sessGen, audioGen, sinkGen;
        TaskCompletionSource<bool> startTcs;
        CancellationToken connToken;
        bool phaseChanged;

        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _phase != VoicePhase.Idle || !IsReady || _txChar == null)
                return false;

            tx = _txChar;
            version = AtvvVersion;
            codec = SelectedCodec;
            connGen = _connGen;
            sessGen = ++_sessionGen;
            audioGen = ++_audioGen;
            connToken = _connCts?.Token ?? CancellationToken.None;

            _audioSink.Prepare();
            sinkGen = _audioSink.StreamGeneration;
            _activeSinkGen = sinkGen;
            EnqueueAudio(new AudioWork(WorkKind.Reset, audioGen, null, 0, 0, _activeSampleRate, 0, 0, 0, 0, null));

            phaseChanged = TrySetPhaseLocked(VoicePhase.Opening);
            _remoteHoldToTalk = remoteHoldToTalk;
            _cancelOpenPending = false;
            _openCanceledByUser = false;
            _voiceStartedEmitted = false;
            _awaitingRenewal = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _renewalStopTcs?.TrySetResult(false);
            _renewalStopTcs = null;
            _renewalCount = 0;
            _silentHealAttempted = false;
            _awaitingSilentHeal = false;
            _hadSilenceWarning = false;
            _packetCount = 0;
            ResetSessionAudioMetrics();
            _triggerSource = triggerSource;
            _sessionStartedAt = DateTime.Now;
            long openStartTick = Environment.TickCount64;
            _sessionOpenStartTick = openStartTick;
            if (beginNativeSmartToggle)
                _nativeToggle.BeginPhysicalPress(openStartTick);
            else
                _nativeToggle.Reset();
            _audioStartTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            startTcs = _audioStartTcs;
        }

        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Opening);

        try
        {
            // Fire MIC_OPEN immediately — hits the ~15 ms post-HID BLE radio wake window
            byte[] micOpenPayload = AtvvProtocol.BuildMicOpen(version, codec);
            var writeTask = WriteTxAsync(tx, micOpenPayload, WriteTimeout, connToken);
            var audioStartTask = StartAudioSinkBoundedAsync(preservePreparedBuffer: true, timeoutMs: 2500);

            var writeStatus = await writeTask.ConfigureAwait(false);
            bool audioReady = await audioStartTask.ConfigureAwait(false);

            bool sessionStale;
            bool shouldStopSink;
            VoicePhase currentPhase;
            lock (_lock)
            {
                sessionStale = connGen != _connGen || sessGen != _sessionGen;
                currentPhase = _phase;
                shouldStopSink = (sessionStale || currentPhase == VoicePhase.Idle) && _phase == VoicePhase.Idle;
            }
            if (sessionStale || currentPhase is VoicePhase.Idle or VoicePhase.Draining)
            {
                if (shouldStopSink && audioReady)
                    await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: sinkGen).ConfigureAwait(false);
                return false;
            }

            if (writeStatus != GattCommunicationStatus.Success || !audioReady)
            {
                KodaLog.Warn("BLE", $"StartVoice aborted: gatt={writeStatus}, audioReady={audioReady}, phase={currentPhase}");
                if (currentPhase == VoicePhase.Streaming)
                    await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
                else
                    await AbortOpeningAsync(connGen, sessGen).ConfigureAwait(false);
                DiagnosticNotice?.Invoke(!audioReady ? "VB-CABLE 音频输出未就绪" : $"开麦指令发送失败 ({writeStatus})");
                return false;
            }

            using var startDelayCts = CancellationTokenSource.CreateLinkedTokenSource(connToken);
            var waited = await Task.WhenAny(startTcs.Task, Task.Delay(AudioStartTimeout, startDelayCts.Token)).ConfigureAwait(false);
            startDelayCts.Cancel();
            bool started = waited == startTcs.Task && startTcs.Task.Result;
            if (!started)
            {
                bool canceledByUser;
                VoicePhase phaseNow;
                lock (_lock)
                {
                    canceledByUser = _openCanceledByUser;
                    phaseNow = _phase;
                }
                if (phaseNow == VoicePhase.Opening)
                {
                    await AbortOpeningAsync(connGen, sessGen).ConfigureAwait(false);
                }
                else if (phaseNow == VoicePhase.Streaming && !canceledByUser)
                {
                    await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
                }

                if (!canceledByUser && !connToken.IsCancellationRequested)
                {
                    KodaLog.Warn("BLE", "Timed out waiting for ATVV AUDIO_START");
                    DiagnosticNotice?.Invoke("遥控器未响应开麦请求，请重试或点击重连");
                }
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                KodaLog.Warn("BLE", $"StartVoice unexpected failure: {ex.Message}");
            }
            VoicePhase phaseNow;
            lock (_lock) phaseNow = _phase;
            if (phaseNow == VoicePhase.Streaming)
                await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
            else
                await AbortOpeningAsync(connGen, sessGen).ConfigureAwait(false);
            return false;
        }
    }

    public async Task<bool> StopVoiceAsync(bool skipRemoteCloseWait = false)
    {
        GattCharacteristic? tx;
        byte sessionId;
        ushort version;
        int connGen, sessGen, audioGen, sinkGen, frameSize, sampleRate;
        float gain;
        TaskCompletionSource<bool> stopTcs;
        long closeStart = Environment.TickCount64;
        bool phaseChanged;

        lock (_lock)
        {
            if (_phase == VoicePhase.Idle) return false;
            if (_phase == VoicePhase.Opening)
            {
                _cancelOpenPending = true;
                return true;
            }
            if (_phase == VoicePhase.Draining) return true;

            phaseChanged = TrySetPhaseLocked(VoicePhase.Draining);
            _watchdogTimer?.Dispose(); _watchdogTimer = null;
            _keepAliveTimer?.Dispose(); _keepAliveTimer = null;
            _consecutiveExtendFailures = 0;
            _nativeToggle.Reset();
            _awaitingRenewal = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _awaitingSilentHeal = false;
            _renewalStopTcs?.TrySetResult(false);
            _renewalStopTcs = null;

            tx = _txChar;
            sessionId = _sessionId ?? 0;
            version = AtvvVersion;
            connGen = _connGen;
            sessGen = _sessionGen;
            audioGen = _audioGen;
            sinkGen = _activeSinkGen;
            frameSize = _frameSize;
            sampleRate = _activeSampleRate;
            gain = LinearGain;
            _audioStopTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            stopTcs = _audioStopTcs;
        }

        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Draining);

        try
        {
            if (tx != null)
            {
                byte[] closePayload = AtvvProtocol.BuildMicClose(sessionId, version);
                _ = WriteTxAsync(tx, closePayload, TimeSpan.FromMilliseconds(1200), CancellationToken.None);
                if (!skipRemoteCloseWait)
                {
                    using var stopDelayCts = new CancellationTokenSource();
                    await Task.WhenAny(stopTcs.Task, HighResolutionDelay.DelayAsync(150, stopDelayCts.Token)).ConfigureAwait(false);
                    stopDelayCts.Cancel();
                }
            }

            try
            {
                await FlushAudioWorkerAsync(audioGen, frameSize, sampleRate, gain).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                KodaLog.Warn("BLE", $"FlushAudioWorker error during stop: {ex.Message}");
            }

            try
            {
                var drainTask = _audioSink.DrainAsync(maxTimeoutMs: 180);
                using var drainDelayCts = new CancellationTokenSource();
                var drainDone = await Task.WhenAny(drainTask, Task.Delay(350, drainDelayCts.Token)).ConfigureAwait(false);
                drainDelayCts.Cancel();
                if (drainDone != drainTask)
                {
                    KodaLog.Warn("BLE", "Audio sink drain exceeded 350ms; forcing stop");
                }
            }
            catch (Exception ex)
            {
                KodaLog.Warn("BLE", $"Audio sink drain error during stop: {ex.Message}");
            }

            await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: sinkGen).ConfigureAwait(false);
        }
        finally
        {
            VoiceSessionTelemetry? telemetry = null;
            bool emitEnd = false;
            bool idleChanged = false;
            lock (_lock)
            {
                if (connGen == _connGen && sessGen == _sessionGen)
                {
                    long now = Environment.TickCount64;
                    GetSessionAudioMetrics(out float sessionPeak, out float rawSpeechPeak);
                    telemetry = new VoiceSessionTelemetry(
                        _sessionStartedAt,
                        (int)_sessionOpenLatencyMs,
                        (int)(now - closeStart),
                        _streamingStartedTick > 0 ? (int)(now - _streamingStartedTick) : 0,
                        _packetCount,
                        sessionPeak,
                        _renewalCount,
                        _triggerSource,
                        _hadSilenceWarning,
                        rawSpeechPeak);
                    emitEnd = _voiceStartedEmitted;
                    _voiceStartedEmitted = false;
                    _awaitingRenewal = false;
                    _awaitingNativeReopen = false;
                    _expectedNativeReopenGen = 0;
                    _awaitingFirstRenewalPacket = false;
                    _awaitingSilentHeal = false;
                    _renewalStopTcs?.TrySetResult(false);
                    _renewalStopTcs = null;
                    _sessionGen++;
                    idleChanged = TrySetPhaseLocked(VoicePhase.Idle);
                }
            }

            if (idleChanged) PhaseChanged?.Invoke(VoicePhase.Idle);
            AudioLevelChanged?.Invoke(0f);
            if (emitEnd)
            {
                KodaLog.Info("BLE", $"Voice ended ({telemetry?.TriggerSource}, open={telemetry?.OpenLatencyMs}ms, close={telemetry?.CloseLatencyMs}ms, pkts={telemetry?.AudioPackets}, peak={telemetry?.PeakLevel:F2}, rawPeak={telemetry?.RawSpeechPeak:F2}, renewals={telemetry?.Renewals}, heal={telemetry?.HadSilenceWarning})");
                VoiceEnded?.Invoke(telemetry);
            }
        }
        return true;
    }

    private async Task<bool> StartAudioSinkBoundedAsync(bool preservePreparedBuffer, int timeoutMs)
    {
        var startTask = Task.Run(() =>
        {
            try { return _audioSink.Start(preservePreparedBuffer); }
            catch (Exception ex)
            {
                KodaLog.Warn("BLE", $"Audio sink Start() threw: {ex.Message}");
                return false;
            }
        });

        using var delayCts = new CancellationTokenSource();
        var completed = await Task.WhenAny(startTask, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
        delayCts.Cancel();
        if (completed != startTask)
        {
            KodaLog.Warn("BLE", $"Audio sink Start() exceeded {timeoutMs}ms; aborting audio start to avoid hang");
            return false;
        }

        return await startTask.ConfigureAwait(false);
    }

    private async Task StopAudioSinkBoundedAsync(int timeoutMs, int? expectedSinkGen = null)
    {
        var stopTask = Task.Run(() =>
        {
            try
            {
                if (expectedSinkGen.HasValue)
                    _audioSink.Stop(expectedSinkGen.Value);
                else
                    _audioSink.Stop();
            }
            catch (Exception ex) { KodaLog.Warn("BLE", $"Audio sink stop threw: {ex.Message}"); }
        });

        using var delayCts = new CancellationTokenSource();
        var completed = await Task.WhenAny(stopTask, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
        delayCts.Cancel();
        if (completed != stopTask)
        {
            KodaLog.Warn("BLE", $"Audio sink Stop() exceeded {timeoutMs}ms; releasing Draining state to avoid hang");
        }
    }

    internal void SetStreamingStateForTest(string triggerSource = "Test")
    {
        bool phaseChanged;
        lock (_lock)
        {
            _sessionGen++;
            _audioGen++;
            _activeSinkGen = _audioSink.StreamGeneration;
            _triggerSource = triggerSource;
            _sessionStartedAt = DateTime.Now;
            _streamingStartedTick = Environment.TickCount64;
            _voiceStartedEmitted = true;
            phaseChanged = TrySetPhaseLocked(VoicePhase.Streaming);
        }
        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Streaming);
    }

    internal void SetConnectingStateForTest()
    {
        lock (_lock)
        {
            _connGen++;
            _connectionState = ConnectionState.Connecting;
            _connectionDetail = "正在连接遥控器…";
        }
    }

    private async Task AbortOpeningAsync(int connGen, int sessGen)
    {
        bool emitEnd = false;
        bool phaseChanged = false;
        int sinkGen;
        lock (_lock)
        {
            if (connGen != _connGen || sessGen != _sessionGen || _phase != VoicePhase.Opening) return;
            _watchdogTimer?.Dispose(); _watchdogTimer = null;
            _keepAliveTimer?.Dispose(); _keepAliveTimer = null;
            _consecutiveExtendFailures = 0;
            _nativeToggle.Reset();
            sinkGen = _activeSinkGen;
            emitEnd = _voiceStartedEmitted;
            _voiceStartedEmitted = false;
            _cancelOpenPending = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _renewalStopTcs?.TrySetResult(false);
            _renewalStopTcs = null;
            _audioStartTcs?.TrySetResult(false);
            _sessionGen++;
            phaseChanged = TrySetPhaseLocked(VoicePhase.Idle);
        }
        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Idle);
        await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: sinkGen).ConfigureAwait(false);
        AudioLevelChanged?.Invoke(0f);
        if (emitEnd) VoiceEnded?.Invoke(null);
    }

    private void OnControlNotification(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        bool isCurrent;
        lock (_lock) isCurrent = ReferenceEquals(_controlChar, sender);
        if (!isCurrent) return;

        CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out byte[] data);
        if (data == null || data.Length == 0) return;

        switch (data[0])
        {
            case AtvvProtocol.OpcodeCapabilitiesResp:
                _capsTcs?.TrySetResult(AtvvProtocol.ParseCapabilities(data));
                break;

            case AtvvProtocol.OpcodeAudioStart:
                HandleAudioStart(data);
                break;

            case AtvvProtocol.OpcodeAudioStop:
                HandleAudioStop(data);
                break;

            case AtvvProtocol.OpcodeStartSearch:
                HandleNativeAssistantButton();
                break;

            case AtvvProtocol.OpcodeAudioSync:
                if (AtvvProtocol.ParseAudioSync(data, out short pred, out byte step, out ushort frameNo))
                {
                    int aGen = _audioGen;
                    EnqueueAudio(new AudioWork(WorkKind.Sync, aGen, null, 0, 0, 0, 0, pred, step, frameNo, null));
                }
                break;

            case 0x0F: // MIC_OPEN_ERROR
                KodaLog.Warn("BLE", $"Remote returned MIC_OPEN_ERROR ({Convert.ToHexString(data)})");
                _audioStartTcs?.TrySetResult(false);
                break;
        }
    }

    private void HandleNativeAssistantButton()
    {
        VoicePhase phase;
        lock (_lock) phase = _phase;

        if (phase == VoicePhase.Streaming && NativeVoiceMode == NativeVoiceMode.SmartToggle)
        {
            KodaLog.Info("BLE", "Native Assistant second press -> stopping voice");
            _ = StopVoiceAsync();
            return;
        }

        if (phase != VoicePhase.Idle) return;

        if (NativeVoiceMode == NativeVoiceMode.SmartToggle)
        {
            _ = StartVoiceCoreAsync("Assistant-Native", remoteHoldToTalk: false, beginNativeSmartToggle: true);
        }
        else
        {
            _ = StartVoiceCoreAsync("Assistant-Hold", remoteHoldToTalk: true, beginNativeSmartToggle: false);
        }
    }

    private void HandleAudioStart(byte[] data)
    {
        if (!AtvvProtocol.ParseAudioStart(data, out byte interaction, out byte audioCodec, out byte sessionId, SelectedCodec))
            return;

        int negotiatedSampleRate = audioCodec == AtvvProtocol.CodecAdpcm8k ? 8000 : 16000;
        bool emitStart = false;
        bool shouldCancel = false;
        bool shouldStopHandsFree = false;
        bool startRemoteSinkAsync = false;
        bool phaseChanged = false;
        int connGen = 0;
        int sessGen = 0;
        int sinkGen = 0;
        string? renewalLog = null;

        lock (_lock)
        {
            if (_phase == VoicePhase.Streaming && !_awaitingRenewal && !_awaitingSilentHeal &&
                NativeVoiceMode == NativeVoiceMode.SmartToggle &&
                _nativeToggle.ShouldStopOnIncomingAudioStart(interaction, _sessionId, sessionId))
            {
                _nativeToggle.TryEnterClosing();
                shouldStopHandsFree = true;
            }
            else if (_phase == VoicePhase.Streaming && (_awaitingRenewal || _awaitingSilentHeal))
            {
                bool wasHeal = _awaitingSilentHeal;
                bool wasNativeReopen = _awaitingNativeReopen;
                ulong expectedNativeGen = _expectedNativeReopenGen;
                long now = Environment.TickCount64;
                _sessionId = sessionId;
                _activeSampleRate = negotiatedSampleRate;
                _awaitingRenewal = false;
                _awaitingNativeReopen = false;
                _expectedNativeReopenGen = 0;
                _awaitingSilentHeal = false;
                _consecutiveExtendFailures = 0;
                if (wasNativeReopen)
                    _nativeToggle.TryEnterHandsFree(expectedNativeGen);
                else
                    _nativeToggle.TryEnterHandsFree();
                _windowStartedTick = now;
                _lastPacketTick = now;
                _renewalPolicy.Reset(now);
                int startAckMs = _renewalCycleStartTick > 0 ? (int)(now - _renewalCycleStartTick) : -1;
                int stopAckMs = _renewalStopAckMs;
                if (!wasHeal && _renewalCycleStartTick > 0)
                {
                    _renewalAudioStartTick = now;
                    _awaitingFirstRenewalPacket = true;
                }
                int aGen = ++_audioGen;
                EnqueueAudio(new AudioWork(WorkKind.Reset, aGen, null, 0, 0, negotiatedSampleRate, 0, 0, 0, 0, null));
                string stopAckLabel = stopAckMs >= 0 ? $"{stopAckMs}ms" : "timeout";
                renewalLog = wasHeal
                    ? "Silent-stream recovery succeeded: fresh AUDIO_START received without interrupting dictation"
                    : $"Audio window renewed (#{_renewalCount}) cleanly (stopAck={stopAckLabel}, startAck={startAckMs}ms)";
            }
            else
            {
                _sessionId = sessionId;
                _activeSampleRate = negotiatedSampleRate;
                if (_phase != VoicePhase.Opening)
                {
                    if (_phase == VoicePhase.Idle && IsReady)
                    {
                        // Prepare buffer under lock without blocking WinRT GATT callback thread on WASAPI init
                        if (!_audioSink.Prepare()) return;
                        sinkGen = _audioSink.StreamGeneration;
                        _activeSinkGen = sinkGen;
                        startRemoteSinkAsync = true;
                        _sessionGen++;
                        int aGen = ++_audioGen;
                        EnqueueAudio(new AudioWork(WorkKind.Reset, aGen, null, 0, 0, negotiatedSampleRate, 0, 0, 0, 0, null));
                        _remoteHoldToTalk = false;
                        _cancelOpenPending = false;
                        _openCanceledByUser = false;
                        _voiceStartedEmitted = false;
                        _awaitingRenewal = false;
                        _awaitingNativeReopen = false;
                        _expectedNativeReopenGen = 0;
                        _awaitingFirstRenewalPacket = false;
                        _renewalStopTcs?.TrySetResult(false);
                        _renewalStopTcs = null;
                        _renewalCount = 0;
                        _silentHealAttempted = false;
                        _awaitingSilentHeal = false;
                        _hadSilenceWarning = false;
                        _packetCount = 0;
                        ResetSessionAudioMetrics();
                        _triggerSource = "Remote";
                        _sessionStartedAt = DateTime.Now;
                        long openNow = Environment.TickCount64;
                        _sessionOpenStartTick = openNow;
                        if (NativeVoiceMode == NativeVoiceMode.SmartToggle)
                        {
                            _nativeToggle.BeginPhysicalPress(openNow);
                        }
                        else
                        {
                            _nativeToggle.Reset();
                        }
                    }
                    else return;
                }

                long now = Environment.TickCount64;
                _streamingStartedTick = now;
                _windowStartedTick = now;
                _lastPacketTick = now;
                _renewalPolicy.Reset(now);
                _sessionOpenLatencyMs = Math.Max(0, now - _sessionOpenStartTick);
                phaseChanged = TrySetPhaseLocked(VoicePhase.Streaming);
                shouldCancel = _cancelOpenPending;
                _cancelOpenPending = false;
                connGen = _connGen;
                sessGen = _sessionGen;

                if (shouldCancel)
                {
                    _openCanceledByUser = true;
                    _audioStartTcs?.TrySetResult(false);
                }
                else
                {
                    if (!_voiceStartedEmitted)
                    {
                        _voiceStartedEmitted = true;
                        emitStart = true;
                    }
                    _audioStartTcs?.TrySetResult(true);
                    StartWatchdogLocked(connGen, sessGen);
                    StartKeepAliveLocked(connGen, sessGen);
                }
            }
        }

        if (renewalLog != null)
        {
            KodaLog.Info("BLE", renewalLog);
            return;
        }

        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Streaming);

        if (startRemoteSinkAsync && !shouldCancel)
        {
            _ = StartRemoteAudioSinkAsync(connGen, sessGen, sinkGen);
        }

        if (shouldStopHandsFree)
        {
            KodaLog.Info("BLE", "Incoming AUDIO_START during hands-free -> stopping voice");
            _ = StopVoiceAsync();
            return;
        }

        if (shouldCancel)
        {
            _ = StopVoiceAsync();
            return;
        }

        if (emitStart)
        {
            KodaLog.Info("BLE", $"Voice streaming started ({_triggerSource}, open={_sessionOpenLatencyMs}ms, rate={negotiatedSampleRate}Hz)");
            VoiceStarted?.Invoke();
        }
    }

    private async Task StartRemoteAudioSinkAsync(int expectedConnGen, int expectedSessGen, int expectedSinkGen)
    {
        bool started = await StartAudioSinkBoundedAsync(preservePreparedBuffer: true, timeoutMs: 2500).ConfigureAwait(false);

        bool stillCurrent;
        lock (_lock)
        {
            stillCurrent = expectedConnGen == _connGen && expectedSessGen == _sessionGen && _phase == VoicePhase.Streaming;
        }

        if (!stillCurrent)
        {
            if (started)
            {
                bool anyActive;
                lock (_lock) anyActive = _phase is VoicePhase.Opening or VoicePhase.Streaming or VoicePhase.Draining;
                if (!anyActive) await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: expectedSinkGen).ConfigureAwait(false);
            }
            return;
        }

        if (!started)
        {
            KodaLog.Warn("BLE", "Remote-initiated audio sink start failed -> rolling back voice session");
            DiagnosticNotice?.Invoke("虚拟麦克风启动失败，请检查 CABLE Input 状态");
            _ = StopVoiceAsync(skipRemoteCloseWait: true);
        }
    }

    private void HandleAudioStop(byte[] data)
    {
        byte reason = data.Length >= 2 ? data[1] : (byte)0;
        bool reopenNative = false;
        int connGen;
        int sessGen;

        lock (_lock)
        {
            if (_phase == VoicePhase.Streaming && (_awaitingRenewal || _awaitingSilentHeal))
            {
                _renewalStopTcs?.TrySetResult(true);
                return;
            }

            if (_phase == VoicePhase.Draining)
            {
                _audioStopTcs?.TrySetResult(true);
                return;
            }

            if (_phase != VoicePhase.Streaming) return;

            long now = Environment.TickCount64;
            if (NativeVoiceMode == NativeVoiceMode.SmartToggle &&
                _nativeToggle.TryBeginReopenOnStop(isRemoteStop: true, localCloseRequested: false, now, Is011B, out ulong nativeGen, NativeHoldThresholdMs))
            {
                reopenNative = true;
                _awaitingRenewal = true;
                _awaitingNativeReopen = true;
                _expectedNativeReopenGen = nativeGen;
                _renewalSentTick = now;
                _renewalCycleStartTick = 0;
            }
            connGen = _connGen;
            sessGen = _sessionGen;
        }

        if (reopenNative)
        {
            KodaLog.Info("BLE", $"Native Assistant short tap detected (pkts={_packetCount}) -> reopening hands-free");
            _ = ReopenHandsFreeAsync(connGen, sessGen);
            return;
        }

        KodaLog.Info("BLE", $"Remote sent AUDIO_STOP (reason=0x{reason:X2}) -> stopping voice");
        _ = StopVoiceAsync(skipRemoteCloseWait: true);
    }

    private async Task ReopenHandsFreeAsync(int expectedConnGen, int expectedSessGen)
    {
        GattCharacteristic? tx;
        ushort version;
        byte codec;
        CancellationToken connToken;
        lock (_lock)
        {
            if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            tx = _txChar;
            version = AtvvVersion;
            codec = SelectedCodec;
            connToken = _connCts?.Token ?? CancellationToken.None;
        }
        if (tx == null) return;

        try
        {
            await HighResolutionDelay.DelayAsync(20, connToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_lock)
        {
            if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming || !_awaitingRenewal)
                return;
        }

        var st = await WriteTxAsync(tx, AtvvProtocol.BuildMicOpen(version, codec), WriteTimeout, connToken).ConfigureAwait(false);
        if (st != GattCommunicationStatus.Success)
        {
            bool shouldStop = false;
            lock (_lock)
            {
                if (expectedConnGen == _connGen && expectedSessGen == _sessionGen && _phase == VoicePhase.Streaming)
                {
                    _awaitingRenewal = false;
                    _awaitingNativeReopen = false;
                    _expectedNativeReopenGen = 0;
                    shouldStop = true;
                }
            }
            if (shouldStop)
                await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
        }
    }

    private void OnAudioNotification(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        int audioGen, frameSize, sampleRate;
        float gain;
        bool logRenewalResume = false;
        int resumedRenewalNo = 0;
        long totalGapMs = 0;
        long postStartMs = 0;
        lock (_lock)
        {
            if (!ReferenceEquals(_audioChar, sender) || _phase != VoicePhase.Streaming) return;
            long now = Environment.TickCount64;
            _lastPacketTick = now;
            _packetCount++;
            _nativeToggle.RecordAudioPacket();
            if (_awaitingFirstRenewalPacket)
            {
                _awaitingFirstRenewalPacket = false;
                logRenewalResume = true;
                resumedRenewalNo = _renewalCount;
                totalGapMs = now - _renewalCycleStartTick;
                postStartMs = now - _renewalAudioStartTick;
            }
            audioGen = _audioGen;
            frameSize = _frameSize;
            sampleRate = _activeSampleRate;
            gain = LinearGain;
        }

        if (logRenewalResume)
        {
            KodaLog.Info("BLE", $"Audio packets resumed after renewal (#{resumedRenewalNo}): totalGap={totalGapMs}ms, postStart={postStartMs}ms");
        }

        int len = (int)args.CharacteristicValue.Length;
        if (len <= 0) return;

        if (Interlocked.Increment(ref _queuedAudioPackets) > MaxQueuedAudioPackets)
        {
            Interlocked.Decrement(ref _queuedAudioPackets);
            if (Interlocked.Exchange(ref _packetLossPending, 1) == 0)
            {
                EnqueueAudio(new AudioWork(WorkKind.PacketLoss, audioGen, null, 0, 0, 0, 0, 0, 0, 0, null));
            }
            return;
        }

        byte[] pooled = ArrayPool<byte>.Shared.Rent(len);
        args.CharacteristicValue.CopyTo(0, pooled, 0, len);

        var work = new AudioWork(WorkKind.Audio, audioGen, pooled, len, frameSize, sampleRate, gain, 0, 0, 0, null);
        if (!_audioChannel.Writer.TryWrite(work))
        {
            Interlocked.Decrement(ref _queuedAudioPackets);
            ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    private void StartWatchdogLocked(int connGen, int sessGen)
    {
        _watchdogTimer?.Dispose();
        _watchdogTimer = new Timer(_ => WatchdogTick(connGen, sessGen), null, WatchdogIntervalMs, WatchdogIntervalMs);
    }

    private void StartKeepAliveLocked(int connGen, int sessGen)
    {
        _keepAliveTimer?.Dispose();
        _keepAliveTimer = null;
        _consecutiveExtendFailures = 0;
        if (AtvvVersion < 0x0100) return;

        _keepAliveTimer = new Timer(
            _ => _ = SendMicExtendAsync(connGen, sessGen),
            null,
            KeepAliveIntervalMs,
            KeepAliveIntervalMs);
    }

    private async Task SendMicExtendAsync(int expectedConnGen, int expectedSessGen)
    {
        if (Interlocked.Exchange(ref _keepAliveInFlight, 1) != 0) return;
        try
        {
            GattCharacteristic? tx;
            byte sid;
            CancellationToken connToken;
            lock (_lock)
            {
                if (expectedConnGen != _connGen || expectedSessGen != _sessionGen ||
                    _phase != VoicePhase.Streaming || _awaitingRenewal || _awaitingSilentHeal)
                {
                    return;
                }
                tx = _txChar;
                sid = _sessionId ?? 0;
                connToken = _connCts?.Token ?? CancellationToken.None;
            }
            if (tx == null) return;

            var status = await WriteTxAsync(tx, AtvvProtocol.BuildMicExtend(sid), WriteTimeout, connToken).ConfigureAwait(false);
            bool shouldStop = false;
            int failures = 0;
            lock (_lock)
            {
                if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming)
                    return;

                if (status == GattCommunicationStatus.Success)
                {
                    _consecutiveExtendFailures = 0;
                }
                else
                {
                    failures = ++_consecutiveExtendFailures;
                    shouldStop = failures >= MaxConsecutiveExtendFailures;
                }
            }

            if (status != GattCommunicationStatus.Success)
            {
                KodaLog.Warn("BLE", $"MIC_EXTEND failed ({status}, consecutive={failures}/{MaxConsecutiveExtendFailures})");
            }
            if (shouldStop)
            {
                DiagnosticNotice?.Invoke("蓝牙音频保活连续失败，录音已自动停止");
                _ = StopVoiceAsync(skipRemoteCloseWait: true);
            }
        }
        catch (Exception ex)
        {
            KodaLog.Warn("BLE", $"MIC_EXTEND error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _keepAliveInFlight, 0);
        }
    }

    private void WatchdogTick(int connGen, int sessGen)
    {
        bool triggerRenewal = false;
        RenewalTriggerReason renewalReason = RenewalTriggerReason.None;
        long renewalPauseMs = 0;
        double renewalElapsedSec = 0;
        bool triggerSilentHeal = false;
        bool triggerStop = false;
        string? stopReason = null;

        lock (_lock)
        {
            if (connGen != _connGen || sessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            long now = Environment.TickCount64;

            if ((_awaitingRenewal || _awaitingSilentHeal) && now - _renewalSentTick > RenewalTimeoutMs)
            {
                triggerStop = true;
                stopReason = "蓝牙音频保活超时";
            }
            else if (AutoStopMinutes > 0 && now - _streamingStartedTick > AutoStopMinutes * 60_000L)
            {
                triggerStop = true;
                stopReason = $"达到最长录音时长 ({AutoStopMinutes} 分钟)";
            }
            else if (AutoRecoverSilentStream && !_silentHealAttempted && !_awaitingRenewal && !_awaitingSilentHeal)
            {
                long elapsed = now - _streamingStartedTick;
                GetSessionAudioMetrics(out float currentPeak, out _);
                bool noPacketsYet = _packetCount == 0 && elapsed >= SilentHealCheckDelayMs;
                bool pureZeroAudio = _packetCount > 0 && currentPeak < PureZeroThreshold && elapsed >= PureZeroHealDelayMs;
                if (noPacketsYet || pureZeroAudio)
                {
                    _silentHealAttempted = true;
                    _awaitingSilentHeal = true;
                    _hadSilenceWarning = true;
                    _renewalSentTick = now;
                    _renewalCycleStartTick = now;
                    _renewalStopAckMs = -1;
                    triggerSilentHeal = true;
                }
            }

            if (!triggerStop && !triggerSilentHeal && !_awaitingRenewal && !_awaitingSilentHeal)
            {
                if (now - _lastPacketTick > NoPacketTimeoutMs)
                {
                    triggerStop = true;
                    stopReason = "遥控器音频流中断";
                }
                else if (_remoteHoldToTalk && _packetCount > 0 && now - _lastPacketTick >= HoldReleaseSilenceMs)
                {
                    triggerStop = true;
                    stopReason = "按住说话释放";
                }
                else if (Is011B && _renewalPolicy.ShouldRenew(now, out renewalReason, out renewalPauseMs))
                {
                    _awaitingRenewal = true;
                    _awaitingNativeReopen = false;
                    _expectedNativeReopenGen = 0;
                    _renewalSentTick = now;
                    _renewalCycleStartTick = now;
                    _renewalStopAckMs = -1;
                    _renewalCount++;
                    renewalElapsedSec = (now - _windowStartedTick) / 1000.0;
                    triggerRenewal = true;
                }
            }
        }

        if (triggerSilentHeal)
        {
            KodaLog.Warn("BLE", "Silent stream detected shortly after AUDIO_START -> running seamless mic & WASAPI self-heal");
            DiagnosticNotice?.Invoke("检测到静音/无音频流，正在自动恢复麦克风");
            _ = PerformSeamlessMicCycleAsync(connGen, sessGen, ensureAudioLevels: true);
        }
        else if (triggerRenewal)
        {
            string pauseNote = renewalReason == RenewalTriggerReason.HardDeadline
                ? "reason=HardDeadline"
                : $"reason={renewalReason}, pause={renewalPauseMs}ms";
            KodaLog.Info("BLE", $"Proactively renewing 0x011B 60s audio window (#{_renewalCount}) at {renewalElapsedSec:F1}s ({pauseNote})");
            _ = PerformSeamlessMicCycleAsync(connGen, sessGen, ensureAudioLevels: false);
        }
        else if (triggerStop)
        {
            KodaLog.Info("BLE", $"Watchdog stopping voice: {stopReason}");
            if (!string.IsNullOrEmpty(stopReason) && stopReason != "按住说话释放")
                DiagnosticNotice?.Invoke($"录音已自动停止：{stopReason}");
            _ = StopVoiceAsync(skipRemoteCloseWait: true);
        }
    }

    private async Task PerformSeamlessMicCycleAsync(int expectedConnGen, int expectedSessGen, bool ensureAudioLevels)
    {
        GattCharacteristic? tx;
        byte sid;
        ushort version;
        byte codec;
        int audioGen, frameSize, sampleRate;
        float gain;
        CancellationToken connToken;
        var stopTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            tx = _txChar;
            sid = _sessionId ?? 0;
            version = AtvvVersion;
            codec = SelectedCodec;
            audioGen = _audioGen;
            frameSize = _frameSize;
            sampleRate = _activeSampleRate;
            gain = LinearGain;
            connToken = _connCts?.Token ?? CancellationToken.None;
            _renewalStopTcs = stopTcs;
        }
        if (tx == null) return;

        bool IsCurrentStreaming()
        {
            lock (_lock)
            {
                return expectedConnGen == _connGen && expectedSessGen == _sessionGen && _phase == VoicePhase.Streaming;
            }
        }

        if (ensureAudioLevels && _audioSink is VbCableAudioSink vb)
        {
            var healthTask = Task.Run(() => { try { vb.EnsureLevelsHealthy(); } catch { } });
            using var healthDelayCts = new CancellationTokenSource();
            await Task.WhenAny(healthTask, Task.Delay(800, healthDelayCts.Token)).ConfigureAwait(false);
            healthDelayCts.Cancel();

            if (!IsCurrentStreaming()) return;
            if (!vb.IsPlaying)
            {
                bool started = await StartAudioSinkBoundedAsync(preservePreparedBuffer: false, timeoutMs: 1500).ConfigureAwait(false);
                if (!IsCurrentStreaming())
                {
                    if (started)
                    {
                        bool anyActive;
                        lock (_lock) anyActive = _phase is VoicePhase.Opening or VoicePhase.Streaming or VoicePhase.Draining;
                        if (!anyActive) await StopAudioSinkBoundedAsync(timeoutMs: 800).ConfigureAwait(false);
                    }
                    return;
                }
            }
        }

        await FlushAudioWorkerAsync(audioGen, frameSize, sampleRate, gain, timeoutMs: 25).ConfigureAwait(false);
        if (!IsCurrentStreaming()) return;

        long closeSentTick = Environment.TickCount64;
        await WriteTxAsync(tx, AtvvProtocol.BuildMicClose(sid, version), TimeSpan.FromMilliseconds(1000), connToken).ConfigureAwait(false);

        using var ackDelayCts = CancellationTokenSource.CreateLinkedTokenSource(connToken);
        var stopWait = await Task.WhenAny(stopTcs.Task, HighResolutionDelay.DelayAsync(RenewalStopAckTimeoutMs, ackDelayCts.Token)).ConfigureAwait(false);
        ackDelayCts.Cancel();
        bool gotStopAck = stopWait == stopTcs.Task && stopTcs.Task.Result;
        int stopAckMs = gotStopAck ? (int)(Environment.TickCount64 - closeSentTick) : -1;

        lock (_lock)
        {
            if (ReferenceEquals(_renewalStopTcs, stopTcs)) _renewalStopTcs = null;
            if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            _renewalStopAckMs = stopAckMs;
        }

        try
        {
            await HighResolutionDelay.DelayAsync(RenewalGapMs, connToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!IsCurrentStreaming()) return;

        var st = await WriteTxAsync(tx, AtvvProtocol.BuildMicOpen(version, codec), WriteTimeout, connToken).ConfigureAwait(false);
        if (st != GattCommunicationStatus.Success)
        {
            if (!IsCurrentStreaming()) return;
            KodaLog.Warn("BLE", $"Seamless MIC_OPEN cycle failed: {st}");
            await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
        }
    }

    private void EnqueueAudio(AudioWork item) => _audioChannel.Writer.TryWrite(item);

    private async Task FlushAudioWorkerAsync(int audioGen, int frameSize, int sampleRate, float gain, int timeoutMs = 120)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new AudioWork(WorkKind.Flush, audioGen, null, 0, frameSize, sampleRate, gain, 0, 0, 0, tcs);
        if (_audioChannel.Writer.TryWrite(work))
        {
            using var delayCts = new CancellationTokenSource();
            await Task.WhenAny(tcs.Task, HighResolutionDelay.DelayAsync(timeoutMs, delayCts.Token)).ConfigureAwait(false);
            delayCts.Cancel();
        }
    }

    private async Task RunAudioWorkerAsync()
    {
        await foreach (var item in _audioChannel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                switch (item.Kind)
                {
                    case WorkKind.Reset:
                        _decoder.Reset();
                        _processor.Reset();
                        _accumulator.Reset();
                        _lastUpsampleSample = 0;
                        Interlocked.Exchange(ref _packetLossPending, 0);
                        break;

                    case WorkKind.Sync:
                        if (item.AudioGen == _audioGen)
                            _accumulator.Synchronize(item.Predictor, item.StepIndex, item.FrameNumber);
                        break;

                    case WorkKind.PacketLoss:
                        Interlocked.Exchange(ref _packetLossPending, 0);
                        if (item.AudioGen == _audioGen)
                            _accumulator.NotifyPacketLoss();
                        break;

                    case WorkKind.Audio when item.Pooled != null:
                        Interlocked.Decrement(ref _queuedAudioPackets);
                        if (item.AudioGen == _audioGen)
                        {
                            float gain = item.Gain;
                            int rate = item.SampleRate;
                            _accumulator.Append(item.Pooled.AsSpan(0, item.Length), item.FrameSize, frame =>
                            {
                                if (_accumulator.TryConsumeSyncForNextFrame(out short pred, out byte step))
                                    _decoder.Synchronize(pred, step);
                                DecodeAndWriteFrame(frame, gain, rate);
                            });
                        }
                        break;

                    case WorkKind.Flush:
                        if (item.AudioGen == _audioGen)
                        {
                            float gain = item.Gain;
                            int rate = item.SampleRate;
                            _accumulator.Flush(item.FrameSize, partial =>
                            {
                                if (_accumulator.TryConsumeSyncForNextFrame(out short pred, out byte step))
                                    _decoder.Synchronize(pred, step);
                                DecodeAndWriteFrame(partial, gain, rate);
                            });
                        }
                        item.Completion?.TrySetResult(true);
                        break;
                }
            }
            catch (Exception ex)
            {
                KodaLog.Warn("AudioWorker", $"Frame error: {ex.Message}");
                item.Completion?.TrySetResult(false);
            }
            finally
            {
                if (item.Pooled != null) ArrayPool<byte>.Shared.Return(item.Pooled);
            }
        }
    }

    private void DecodeAndWriteFrame(ReadOnlySpan<byte> frame, float gain, int sampleRate)
    {
        int needed = frame.Length * 2;
        if (_pcmScratch.Length < needed) _pcmScratch = new short[needed];
        int decoded = _decoder.Decode(frame, _pcmScratch);
        if (decoded <= 0) return;

        short[] outBuf = _pcmScratch;
        int outCount = decoded;
        if (sampleRate == 8000)
        {
            outCount = decoded * 2;
            if (_upsampleScratch.Length < outCount) _upsampleScratch = new short[outCount];
            short prev = _lastUpsampleSample;
            for (int i = 0; i < decoded; i++)
            {
                short cur = _pcmScratch[i];
                _upsampleScratch[i * 2] = (short)((prev + cur) >> 1);
                _upsampleScratch[i * 2 + 1] = cur;
                prev = cur;
            }
            _lastUpsampleSample = prev;
            outBuf = _upsampleScratch;
        }

        _processor.Process(outBuf.AsSpan(0, outCount), gain, out float rms, out float peak, out float rawRms, out float rawPeak);
        _renewalPolicy.ObserveFrame(rawRms, Environment.TickCount64);
        RecordSessionAudioMetrics(peak, rawPeak);

        if (_audioSink is VbCableAudioSink vb)
            vb.WriteSamples(outBuf, outCount);
        else
            _audioSink.WriteSamples(outBuf.AsSpan(0, outCount));

        AudioLevelChanged?.Invoke(rms);
    }

    private void ResetSessionAudioMetrics()
    {
        lock (_metricsLock)
        {
            _peakSessionLevel = 0f;
            _topRawPeak1 = 0f;
            _topRawPeak2 = 0f;
            _topRawPeak3 = 0f;
        }
    }

    private void RecordSessionAudioMetrics(float postGainPeak, float rawPeak)
    {
        lock (_metricsLock)
        {
            if (postGainPeak > _peakSessionLevel) _peakSessionLevel = postGainPeak;

            if (rawPeak >= _topRawPeak1)
            {
                _topRawPeak3 = _topRawPeak2;
                _topRawPeak2 = _topRawPeak1;
                _topRawPeak1 = rawPeak;
            }
            else if (rawPeak >= _topRawPeak2)
            {
                _topRawPeak3 = _topRawPeak2;
                _topRawPeak2 = rawPeak;
            }
            else if (rawPeak > _topRawPeak3)
            {
                _topRawPeak3 = rawPeak;
            }
        }
    }

    private void GetSessionAudioMetrics(out float peakLevel, out float rawSpeechPeak)
    {
        lock (_metricsLock)
        {
            peakLevel = _peakSessionLevel;
            rawSpeechPeak = _topRawPeak3 > 0f ? _topRawPeak3 : _topRawPeak1;
        }
    }

    private bool TrySetPhaseLocked(VoicePhase next)
    {
        if (_phase == next) return false;
        _phase = next;
        return true;
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        bool isCurrent;
        string name;
        lock (_lock)
        {
            isCurrent = ReferenceEquals(_device, sender);
            name = _connectedName;
        }
        if (!isCurrent) return;

        if (sender.ConnectionStatus != BluetoothConnectionStatus.Connected)
        {
            KodaLog.Info("BLE", $"Remote '{name}' disconnected");
            _ = DisconnectAsync();
        }
    }

    private async Task LoadHardwareAndBatteryAsync(BluetoothLEDevice dev, int gen, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MetadataTimeout);
        var metaToken = timeoutCts.Token;

        try
        {
            var dis = await AwaitWinRtAsync(dev.GetGattServicesForUuidAsync(DeviceInfoServiceUuid), metaToken).ConfigureAwait(false);
            if (dis.Status == GattCommunicationStatus.Success && dis.Services.Count > 0)
            {
                using var svc = dis.Services[0];
                for (int i = 1; i < dis.Services.Count; i++)
                {
                    try { dis.Services[i].Dispose(); } catch { }
                }

                var fw = await ReadCharBytesAsync(svc, FirmwareRevUuid, metaToken).ConfigureAwait(false);
                var mfr = await ReadCharBytesAsync(svc, ManufacturerUuid, metaToken).ConfigureAwait(false);
                var model = await ReadCharBytesAsync(svc, ModelNumberUuid, metaToken).ConfigureAwait(false);
                var hw = await ReadCharBytesAsync(svc, HardwareRevUuid, metaToken).ConfigureAwait(false);
                var pnp = await ReadCharBytesAsync(svc, PnpIdUuid, metaToken).ConfigureAwait(false);

                if (gen == _connGen)
                {
                    FirmwareRevision = DecodeAscii(fw);
                    Manufacturer = DecodeAscii(mfr);
                    string? modelStr = DecodeAscii(model);
                    string? hwStr = DecodeAscii(hw);
                    ushort vid = 0, pid = 0;
                    if (pnp is { Length: >= 7 })
                    {
                        vid = (ushort)(pnp[1] | (pnp[2] << 8));
                        pid = (ushort)(pnp[3] | (pnp[4] << 8));
                        ProductVersion = (ushort)(pnp[5] | (pnp[6] << 8));
                    }
                    KodaLog.Info("BLE",
                        $"Hardware info: mfr='{Manufacturer}', model='{modelStr}', fw='{FirmwareRevision}', hw='{hwStr}', vid=0x{vid:X4}, pid=0x{pid:X4}, ver=0x{ProductVersion ?? 0:X4}");
                }
            }

            var bat = await AwaitWinRtAsync(dev.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Uncached), metaToken).ConfigureAwait(false);
            if (bat.Status == GattCommunicationStatus.Success && bat.Services.Count > 0)
            {
                var batSvc = bat.Services[0];
                for (int i = 1; i < bat.Services.Count; i++)
                {
                    try { bat.Services[i].Dispose(); } catch { }
                }

                var bChar = await GetCharAsync(batSvc, BatteryLevelUuid, metaToken).ConfigureAwait(false);
                bool keepSvc = false;
                if (bChar != null && gen == _connGen)
                {
                    lock (_lock)
                    {
                        if (gen == _connGen)
                        {
                            _batteryService = batSvc;
                            _batteryChar = bChar;
                            keepSvc = true;
                        }
                    }

                    if (keepSvc)
                    {
                        var val = await AwaitWinRtAsync(bChar.ReadValueAsync(BluetoothCacheMode.Uncached), metaToken).ConfigureAwait(false);
                        if (gen == _connGen && val.Status == GattCommunicationStatus.Success && val.Value is { Length: >= 1 })
                        {
                            CryptographicBuffer.CopyToByteArray(val.Value, out byte[] bytes);
                            BatteryPercent = Math.Clamp((int)bytes[0], 0, 100);
                            KodaLog.Info("BLE", $"Battery level (uncached): {BatteryPercent}%");
                        }

                        bool stillOwned;
                        lock (_lock) stillOwned = gen == _connGen && ReferenceEquals(_batteryChar, bChar);
                        if (stillOwned)
                        {
                            bChar.ValueChanged += OnBatteryNotification;
                            bool recheckOwned;
                            lock (_lock) recheckOwned = gen == _connGen && ReferenceEquals(_batteryChar, bChar);
                            if (!recheckOwned)
                            {
                                try { bChar.ValueChanged -= OnBatteryNotification; } catch { }
                                return;
                            }

                            try
                            {
                                await AwaitWinRtAsync(
                                    bChar.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify),
                                    metaToken).ConfigureAwait(false);
                            }
                            catch { }

                            lock (_lock)
                            {
                                if (gen == _connGen)
                                {
                                    _batteryPollTimer?.Dispose();
                                    _batteryPollTimer = new Timer(
                                        _ => _ = RefreshBatteryAsync(),
                                        null,
                                        BatteryPollIntervalMs,
                                        BatteryPollIntervalMs);
                                }
                            }
                        }
                    }
                }
                if (!keepSvc)
                {
                    try { batSvc.Dispose(); } catch { }
                }
            }

            if (gen == _connGen) DeviceInfoUpdated?.Invoke();
        }
        catch { }
    }

    public async Task RefreshBatteryAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _batteryRefreshInFlight, 1) != 0) return;
        try
        {
            GattCharacteristic? bChar;
            int gen;
            CancellationToken connToken;
            lock (_lock)
            {
                if (!IsReady || _phase != VoicePhase.Idle || _batteryChar == null) return;
                bChar = _batteryChar;
                gen = _connGen;
                connToken = _connCts?.Token ?? CancellationToken.None;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, connToken);
            linked.CancelAfter(TimeSpan.FromSeconds(3));
            var val = await AwaitWinRtAsync(bChar.ReadValueAsync(BluetoothCacheMode.Uncached), linked.Token).ConfigureAwait(false);
            if (gen != _connGen || val.Status != GattCommunicationStatus.Success || val.Value is not { Length: >= 1 })
                return;

            CryptographicBuffer.CopyToByteArray(val.Value, out byte[] bytes);
            int nextPct = Math.Clamp((int)bytes[0], 0, 100);
            int prevPct = BatteryPercent;
            BatteryPercent = nextPct;
            if (prevPct != nextPct)
            {
                KodaLog.Info("BLE", $"Battery level updated (uncached): {prevPct}% -> {nextPct}%");
                DeviceInfoUpdated?.Invoke();
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _batteryRefreshInFlight, 0);
        }
    }

    private void OnBatteryNotification(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        bool isCurrent;
        lock (_lock) isCurrent = ReferenceEquals(_batteryChar, sender);
        if (!isCurrent) return;

        if (args.CharacteristicValue.Length < 1) return;
        CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out byte[] bytes);
        int nextPct = Math.Clamp((int)bytes[0], 0, 100);
        if (BatteryPercent != nextPct)
        {
            KodaLog.Info("BLE", $"Battery notification: {BatteryPercent}% -> {nextPct}%");
            BatteryPercent = nextPct;
            DeviceInfoUpdated?.Invoke();
        }
    }

    private static async Task<EtwFilterHints> DiscoverEtwHintsAsync(
        BluetoothLEDevice dev, GattDeviceService activeAtvv, ushort txH, ushort audioH, ushort ctrlH, CancellationToken ct)
    {
        var excluded = new SortedSet<ushort>();
        foreach (ushort h in new[] { txH, audioH, ctrlH })
        {
            if (h == 0) continue;
            excluded.Add(h);
            if (h < ushort.MaxValue) excluded.Add((ushort)(h + 1));
        }

        try
        {
            var res = await AwaitWinRtAsync(dev.GetGattServicesAsync(BluetoothCacheMode.Cached), ct).ConfigureAwait(false);
            if (res.Status != GattCommunicationStatus.Success || res.Services.Count == 0)
                return new EtwFilterHints(0, 0, [.. excluded]);

            var sorted = res.Services.Where(s => s.AttributeHandle > 0).OrderBy(s => s.AttributeHandle).ToList();
            ushort hidStart = 0, hidEnd = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                ushort end = i + 1 < sorted.Count && sorted[i + 1].AttributeHandle > sorted[i].AttributeHandle
                    ? (ushort)(sorted[i + 1].AttributeHandle - 1)
                    : ushort.MaxValue;
                if (sorted[i].Uuid == HidServiceUuid && hidStart == 0)
                {
                    hidStart = sorted[i].AttributeHandle;
                    hidEnd = end;
                }
                else if (sorted[i].Uuid == AtvvProtocol.ServiceUuid && end - sorted[i].AttributeHandle < 32)
                {
                    for (uint h = sorted[i].AttributeHandle; h <= end; h++) excluded.Add((ushort)h);
                }
            }

            foreach (var svc in res.Services)
            {
                if (!ReferenceEquals(svc, activeAtvv) && svc.Uuid != AtvvProtocol.ServiceUuid)
                {
                    try { svc.Dispose(); } catch { }
                }
            }
            return new EtwFilterHints(hidStart, hidEnd, [.. excluded]);
        }
        catch
        {
            return new EtwFilterHints(0, 0, [.. excluded]);
        }
    }

    private static async Task<GattCharacteristic?> GetCharAsync(GattDeviceService svc, Guid uuid, CancellationToken ct)
    {
        var res = await AwaitWinRtAsync(svc.GetCharacteristicsForUuidAsync(uuid), ct).ConfigureAwait(false);
        return res.Status == GattCommunicationStatus.Success && res.Characteristics.Count > 0 ? res.Characteristics[0] : null;
    }

    private static async Task<T> AwaitWinRtAsync<T>(IAsyncOperation<T> op, CancellationToken ct)
    {
        var task = op.AsTask();
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { op.Cancel(); } catch { }
            throw;
        }
    }

    private static async Task<byte[]?> ReadCharBytesAsync(GattDeviceService svc, Guid uuid, CancellationToken ct)
    {
        var ch = await GetCharAsync(svc, uuid, ct).ConfigureAwait(false);
        if (ch == null) return null;
        var val = await AwaitWinRtAsync(ch.ReadValueAsync(), ct).ConfigureAwait(false);
        if (val.Status != GattCommunicationStatus.Success || val.Value == null) return null;
        CryptographicBuffer.CopyToByteArray(val.Value, out byte[] bytes);
        return bytes;
    }

    private static async Task<GattCommunicationStatus> WriteTxAsync(GattCharacteristic tx, byte[] payload, TimeSpan timeout, CancellationToken ct)
    {
        IAsyncOperation<GattCommunicationStatus>? op = null;
        try
        {
            var opt = tx.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;
            var buf = CryptographicBuffer.CreateFromByteArray(payload);
            op = tx.WriteValueAsync(buf, opt);
            var task = op.AsTask();
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            return await task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { op?.Cancel(); } catch { }
            return GattCommunicationStatus.Unreachable;
        }
        catch (Exception ex)
        {
            KodaLog.Warn("BLE", $"GATT write failed: {ex.Message}");
            return GattCommunicationStatus.Unreachable;
        }
    }

    private static string? DecodeAscii(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        string s = Encoding.UTF8.GetString(bytes).Trim('\0', ' ');
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_audioSink is VbCableAudioSink vb && _playbackRecoveryHandler != null)
        {
            vb.PlaybackRecoveryFailed -= _playbackRecoveryHandler;
        }
        _ = DisconnectAsync();
        _audioChannel.Writer.TryComplete();
    }
}
