using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Protocol;

namespace Koda.Core.Interfaces;

public readonly record struct DiscoveredRemote(ulong BluetoothAddress, string Name, bool IsPaired, bool IsConnected, short? Rssi);

public readonly record struct EtwFilterHints(ushort HidHandleStart, ushort HidHandleEnd, ushort[] ExcludedAttributes);

public enum AudioHealthState
{
    Ready,
    CableMissing,
    CableDisabled,
    CableOutputDisabled,
    Error
}

public interface IAudioSink : IDisposable
{
    bool IsPlaying { get; }
    int StreamGeneration => 0;
    int BufferedDurationMs => 0;
    bool HasActiveCaptureListener => false;
    bool Prepare();
    bool Start(bool preservePreparedBuffer = false);
    void WriteSamples(ReadOnlySpan<short> samples);
    Task DrainAsync(int maxTimeoutMs = 200, CancellationToken ct = default);
    void Stop();
    void Stop(int expectedGeneration) => Stop();
    AudioHealthState ProbeHealth(out string detail);
}

public interface IKeyInjector : IDisposable
{
    bool WarmUp();
    bool SendClick(string shortcut);
    bool SendDown(string shortcut);
    bool Release();
}

public readonly record struct DictationCaptureSnapshot(
    bool Supported,
    bool EngineActiveAny,
    bool EngineActiveOnCable,
    bool AnyActiveOnCable,
    bool EnginePresent);

public interface IDictationStateMonitor
{
    DictationCaptureSnapshot Probe(DictationEngine engine);
}

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Error
}

public interface IG9N9NLink : IDisposable
{
    bool IsConnected { get; }
    bool IsReady { get; }
    ConnectionState ConnectionState { get; }
    string ConnectionDetail { get; }
    VoicePhase Phase { get; }
    ulong ConnectedAddress { get; }
    string ConnectedName { get; }
    ushort? ProductVersion { get; }
    string? FirmwareRevision { get; }
    string? Manufacturer { get; }
    int BatteryPercent { get; }
    EtwFilterHints EtwHints { get; }

    NativeVoiceMode NativeVoiceMode { get; set; }
    float LinearGain { get; set; }
    int AutoStopMinutes { get; set; }
    bool AutoRecoverSilentStream { get; set; }
    int NativeHoldThresholdMs { get; set; }

    event Action<bool, string>? ConnectionChanged;
    event Action<VoicePhase>? PhaseChanged;
    event Action<float>? AudioLevelChanged;
    event Action? VoiceStarted;
    event Action<VoiceSessionTelemetry?>? VoiceEnded;
    event Action<string>? DiagnosticNotice;
    event Action? DeviceInfoUpdated;

    Task<IReadOnlyList<DiscoveredRemote>> FindPairedRemotesAsync(CancellationToken ct = default);
    Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default);
    Task DisconnectAsync();
    Task ProbeGattMarkerAsync(Guid marker, CancellationToken ct = default);
    Task RefreshBatteryAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task<bool> StartVoiceAsync(string triggerSource = "Host");
    Task<bool> StopVoiceAsync(bool skipRemoteCloseWait = false);
}
