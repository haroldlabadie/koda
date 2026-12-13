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

namespace Koda.Windows.Bluetooth;

/// <summary>
/// Dedicated WinRT BLE ATVV transport for Chromecast with Google TV Voice Remote (G9N9N).
/// Supports both the tested Zhuhai Jieli (<c>0x011B</c>) firmware quirks and standard ATVV 1.0 /
/// genuine Google G9N9N (<c>0x0110</c>) stream-ID semantics.
/// Split across partial files by concern:
/// - <c>G9N9NBluetoothLink.cs</c>: GATT lifecycle, discovery, DIS/Battery metadata, ETW hints.
/// - <c>G9N9NBluetoothLink.VoiceControl.cs</c>: ATVV control channel, voice start/stop, SmartToggle reopen.
/// - <c>G9N9NBluetoothLink.Renewal.cs</c>: Watchdog, MIC_EXTEND keepalive, 60s pause-aware renewal, silent self-heal.
/// - <c>G9N9NBluetoothLink.AudioPipeline.cs</c>: Audio worker channel, ADPCM decode/DSP, metrics, bounded sink ops.
/// </summary>
public sealed partial class G9N9NBluetoothLink : IG9N9NLink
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
    private readonly AtvvStreamGuard _streamGuard = new();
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
    private bool _micOpenErrorReceived;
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

    private bool IsGenuineGoogle =>
        string.Equals(Manufacturer, "Google", StringComparison.OrdinalIgnoreCase) ||
        (ProductVersion.HasValue && ProductVersion.Value != ZhuhaiJieli011B);

    private bool Is011B =>
        ProductVersion == ZhuhaiJieli011B ||
        string.Equals(Manufacturer, "zhuhai_jieli", StringComparison.OrdinalIgnoreCase) ||
        (ProductVersion == null && !IsGenuineGoogle);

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
            _sessionId = null;
            phaseChanged = TrySetPhaseLocked(VoicePhase.Idle);
            _watchdogTimer?.Dispose(); _watchdogTimer = null;
            _keepAliveTimer?.Dispose(); _keepAliveTimer = null;
            _batteryPollTimer?.Dispose(); _batteryPollTimer = null;
            _consecutiveExtendFailures = 0;
            _nativeToggle.Reset();
            _streamGuard.Reset();
            _voiceStartedEmitted = false;
            _awaitingRenewal = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _awaitingSilentHeal = false;
            _cancelOpenPending = false;
            _openCanceledByUser = false;
            _micOpenErrorReceived = false;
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
