using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Windows.Timing;

namespace Koda.Windows.Audio;

internal sealed class PreRollWaveProvider : IWaveProvider
{
    private readonly BufferedWaveProvider _inner;
    private readonly int _preRollBytes;
    private readonly object _gate = new();
    private bool _released;

    public PreRollWaveProvider(BufferedWaveProvider inner, int preRollBytes)
    {
        _inner = inner;
        _preRollBytes = Math.Max(0, preRollBytes);
        _released = _preRollBytes == 0;
    }

    public WaveFormat WaveFormat => _inner.WaveFormat;
    public int BufferedBytes => _inner.BufferedBytes;

    public void ReleasePreRoll()
    {
        lock (_gate) _released = true;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _inner.ClearBuffer();
            _released = _preRollBytes == 0;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        bool allow;
        lock (_gate)
        {
            if (!_released && _inner.BufferedBytes >= _preRollBytes)
                _released = true;
            allow = _released;
        }

        if (!allow)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }
        return _inner.Read(buffer, offset, count);
    }
}

/// <summary>
/// Dedicated VB-CABLE WASAPI audio sink for 16 kHz 16-bit mono voice injection.
/// Keeps both CABLE Input (render), CABLE Output (capture), and Koda's own audio session
/// unmuted at 100% volume to prevent intermittent silent/low-volume capture failures.
/// </summary>
public sealed class VbCableAudioSink : IAudioSink
{
    private const int PreRollBytes = 1024; // 32 ms @ 16 kHz 16-bit mono
    private const int DrainPollMs = 4;
    private const int DrainTailMs = 16;
    private const int MaxRecoveryAttempts = 2;

    private readonly WaveFormat _format = new(16000, 16, 1);
    private readonly object _lock = new();
    private WasapiOut? _wasapiOut;
    private MMDevice? _ownedDevice;
    private BufferedWaveProvider? _buffer;
    private PreRollWaveProvider? _preRoll;
    private byte[] _scratch = new byte[4096];
    private string? _cachedInputId;
    private MMDeviceEnumerator? _notifyEnum;
    private EndpointClient? _notifyClient;
    private Timer? _volumeGuardTimer;
    private volatile bool _stopRequested;
    private volatile bool _disposed;
    private int _recoveryAttempts;

    public event Action<string>? PlaybackRecoveryFailed;
    public event Action<string>? DefaultPlaybackRoutedToCable;

    public bool IsPlaying
    {
        get { lock (_lock) return _wasapiOut is { PlaybackState: PlaybackState.Playing }; }
    }

    public VbCableAudioSink()
    {
        RegisterEndpointNotifications();
    }

    private sealed class EndpointClient(VbCableAudioSink owner) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => owner.InvalidateDeviceCache();
        public void OnDeviceAdded(string pwstrDeviceId) => owner.InvalidateDeviceCache();
        public void OnDeviceRemoved(string deviceId) => owner.InvalidateDeviceCache();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow != DataFlow.Render || role != Role.Multimedia) return;
            _ = Task.Run(() => owner.NotifyIfDefaultPlaybackIsCable());
        }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            string? cached;
            lock (owner._lock) cached = owner._cachedInputId;
            if (!string.IsNullOrEmpty(cached) && string.Equals(pwstrDeviceId, cached, StringComparison.OrdinalIgnoreCase))
                owner.InvalidateDeviceCache();
        }
    }

    private void RegisterEndpointNotifications()
    {
        try
        {
            var en = new MMDeviceEnumerator();
            var client = new EndpointClient(this);
            if (en.RegisterEndpointNotificationCallback(client) == 0)
            {
                _notifyEnum = en;
                _notifyClient = client;
            }
            else
            {
                en.Dispose();
            }
        }
        catch (Exception ex)
        {
            KodaLog.Info("AudioSink", $"Endpoint notification registration skipped: {ex.Message}");
        }
    }

    public void InvalidateDeviceCache()
    {
        lock (_lock) _cachedInputId = null;
    }

    public bool Prepare()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            _stopRequested = false;
            _recoveryAttempts = 0;

            if (_wasapiOut != null && _buffer != null && _wasapiOut.PlaybackState == PlaybackState.Playing)
            {
                _preRoll?.Reset();
                return true;
            }

            if (_wasapiOut != null) CleanupStreamLocked(preserveBuffer: false);

            if (_buffer == null || _preRoll == null)
            {
                _buffer = new BufferedWaveProvider(_format)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(500),
                    DiscardOnBufferOverflow = true
                };
                _preRoll = new PreRollWaveProvider(_buffer, PreRollBytes);
            }
            else
            {
                _preRoll.Reset();
            }
            return true;
        }
    }

    public bool Start(bool preservePreparedBuffer = false)
    {
        return StartInternal(resetRecovery: true, preservePreparedBuffer);
    }

    private bool StartInternal(bool resetRecovery, bool preservePreparedBuffer)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (resetRecovery)
            {
                _stopRequested = false;
                _recoveryAttempts = 0;
            }
            else if (_stopRequested)
            {
                return false;
            }

            var device = ResolveCableInputLocked();
            if (device == null)
            {
                KodaLog.Warn("AudioSink", "CABLE Input render endpoint not found");
                CleanupStreamLocked(preserveBuffer: false);
                return false;
            }

            EnsureCableEndpointsFullVolume(device);

            if (_wasapiOut != null && _buffer != null && _wasapiOut.PlaybackState == PlaybackState.Playing)
            {
                device.Dispose();
                if (!preservePreparedBuffer) _preRoll?.Reset();
                EnsureProcessSessionUnmuted(device: _ownedDevice);
                return true;
            }

            bool reusePrepared = preservePreparedBuffer && _wasapiOut == null && _buffer != null && _preRoll != null;
            CleanupStreamLocked(preserveBuffer: reusePrepared);
            _ownedDevice = device;

            try
            {
                var wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
                var buf = reusePrepared && _buffer != null
                    ? _buffer
                    : new BufferedWaveProvider(_format)
                    {
                        BufferDuration = TimeSpan.FromMilliseconds(500),
                        DiscardOnBufferOverflow = true
                    };
                var pre = reusePrepared && _preRoll != null
                    ? _preRoll
                    : new PreRollWaveProvider(buf, PreRollBytes);

                wasapiOut.PlaybackStopped += OnPlaybackStopped;
                wasapiOut.Init(pre);
                wasapiOut.Play();

                _wasapiOut = wasapiOut;
                _buffer = buf;
                _preRoll = pre;

                EnsureProcessSessionUnmuted(device);
                StartVolumeGuardLocked();
                return true;
            }
            catch (Exception ex)
            {
                KodaLog.Error("AudioSink", "Failed to start WASAPI playback on CABLE Input", ex);
                InvalidateDeviceCache();
                CleanupStreamLocked(preserveBuffer: false);
                return false;
            }
        }
    }

    public void EnsureLevelsHealthy()
    {
        lock (_lock)
        {
            if (_disposed) return;
            EnsureCableEndpointsFullVolume(_ownedDevice);
            EnsureProcessSessionUnmuted(_ownedDevice);
        }
    }

    public void WriteSamples(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return;
        lock (_lock)
        {
            if (_disposed || _buffer == null) return;
            int byteCount = samples.Length * 2;
            if (_scratch.Length < byteCount) _scratch = new byte[Math.Max(byteCount, _scratch.Length * 2)];
            global::System.Buffer.BlockCopy(samples.ToArray(), 0, _scratch, 0, byteCount);
            _buffer.AddSamples(_scratch, 0, byteCount);
        }
    }

    public void WriteSamples(short[] samples, int sampleCount)
    {
        if (sampleCount <= 0) return;
        lock (_lock)
        {
            if (_disposed || _buffer == null) return;
            int byteCount = sampleCount * 2;
            if (_scratch.Length < byteCount) _scratch = new byte[Math.Max(byteCount, _scratch.Length * 2)];
            global::System.Buffer.BlockCopy(samples, 0, _scratch, 0, byteCount);
            _buffer.AddSamples(_scratch, 0, byteCount);
        }
    }

    public async Task DrainAsync(int maxTimeoutMs = 200, CancellationToken ct = default)
    {
        PreRollWaveProvider? pre;
        lock (_lock)
        {
            pre = _preRoll;
            pre?.ReleasePreRoll();
        }

        if (pre == null) return;

        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.ElapsedMilliseconds < maxTimeoutMs && !ct.IsCancellationRequested)
            {
                int buffered;
                bool playing;
                lock (_lock)
                {
                    buffered = _preRoll?.BufferedBytes ?? 0;
                    playing = _wasapiOut is { PlaybackState: PlaybackState.Playing };
                }
                if (!playing || buffered <= 0) break;
                await HighResolutionDelay.DelayAsync(DrainPollMs, ct).ConfigureAwait(false);
            }

            int remaining = maxTimeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining > 0 && !ct.IsCancellationRequested)
            {
                await HighResolutionDelay.DelayAsync(Math.Min(DrainTailMs, remaining), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _stopRequested = true;
            CleanupStreamLocked(preserveBuffer: false);
        }
    }

    public bool IsDefaultPlaybackRoutedToCable(out string? deviceName)
    {
        deviceName = null;
        try
        {
            using var en = new MMDeviceEnumerator();
            using var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            string name = def.FriendlyName;
            if (IsVirtualCablePlaybackName(name))
            {
                deviceName = name;
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static bool IsVirtualCablePlaybackName(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName) &&
        (friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
         friendlyName.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase));

    private void NotifyIfDefaultPlaybackIsCable()
    {
        if (_disposed) return;
        if (IsDefaultPlaybackRoutedToCable(out string? name) && name != null)
        {
            KodaLog.Warn("AudioSink", $"Windows default playback endpoint switched to virtual cable: {name}");
            DefaultPlaybackRoutedToCable?.Invoke(name);
        }
    }

    public AudioHealthState ProbeHealth(out string detail)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var input = FindEndpoint(en, DataFlow.Render, "CABLE Input");
            if (input == null)
            {
                bool disabled = HasDisabledEndpoint(en, DataFlow.Render, "CABLE Input");
                detail = disabled ? "CABLE Input 已被禁用" : "未检测到 VB-CABLE 虚拟声卡";
                return disabled ? AudioHealthState.CableDisabled : AudioHealthState.CableMissing;
            }

            EnsureEndpointFullVolume(input);

            using var output = FindEndpoint(en, DataFlow.Capture, "CABLE Output");
            if (output == null)
            {
                bool disabled = HasDisabledEndpoint(en, DataFlow.Capture, "CABLE Output");
                detail = disabled ? "CABLE Output 麦克风已被禁用" : "未找到 CABLE Output 录制设备";
                return disabled ? AudioHealthState.CableOutputDisabled : AudioHealthState.CableMissing;
            }

            EnsureEndpointFullVolume(output);
            var mix = input.AudioClient.MixFormat;
            detail = $"VB-CABLE 就绪 ({mix.SampleRate}Hz {mix.Channels}ch)";
            return AudioHealthState.Ready;
        }
        catch (Exception ex)
        {
            detail = $"音频探测失败: {ex.Message}";
            return AudioHealthState.Error;
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed || _stopRequested) return;
        if (e.Exception == null) return;

        KodaLog.Warn("AudioSink", $"WASAPI playback interrupted: {e.Exception.Message}");
        _ = Task.Run(() =>
        {
            int attempt;
            lock (_lock)
            {
                if (_disposed || _stopRequested) return;
                attempt = ++_recoveryAttempts;
            }

            if (attempt > MaxRecoveryAttempts)
            {
                PlaybackRecoveryFailed?.Invoke(e.Exception.Message);
                return;
            }

            InvalidateDeviceCache();
            if (!StartInternal(resetRecovery: false, preservePreparedBuffer: false))
            {
                PlaybackRecoveryFailed?.Invoke(e.Exception.Message);
            }
        });
    }

    private void StartVolumeGuardLocked()
    {
        _volumeGuardTimer?.Dispose();
        _volumeGuardTimer = new Timer(_ =>
        {
            lock (_lock)
            {
                if (_disposed || _stopRequested || _ownedDevice == null) return;
                EnsureEndpointFullVolume(_ownedDevice);
                EnsureProcessSessionUnmuted(_ownedDevice);
            }
        }, null, 1500, 3000);
    }

    private MMDevice? ResolveCableInputLocked()
    {
        using var en = new MMDeviceEnumerator();
        if (!string.IsNullOrEmpty(_cachedInputId))
        {
            try
            {
                var cached = en.GetDevice(_cachedInputId);
                if (cached.State == DeviceState.Active) return cached;
                cached.Dispose();
            }
            catch { }
            _cachedInputId = null;
        }

        var found = FindEndpoint(en, DataFlow.Render, "CABLE Input");
        if (found != null) _cachedInputId = found.ID;
        return found;
    }

    private static MMDevice? FindEndpoint(MMDeviceEnumerator en, DataFlow flow, string needle)
    {
        var devices = en.EnumerateAudioEndPoints(flow, DeviceState.Active);
        MMDevice? best = null;
        foreach (var dev in devices)
        {
            try
            {
                if (best == null && dev.FriendlyName.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    best = dev;
                    continue;
                }
            }
            catch { }
            dev.Dispose();
        }
        return best;
    }

    private static bool HasDisabledEndpoint(MMDeviceEnumerator en, DataFlow flow, string needle)
    {
        bool disabled = false;
        foreach (var dev in en.EnumerateAudioEndPoints(flow, DeviceState.Disabled))
        {
            try
            {
                if (dev.FriendlyName.Contains(needle, StringComparison.OrdinalIgnoreCase)) disabled = true;
            }
            catch { }
            finally { dev.Dispose(); }
        }
        return disabled;
    }

    private static void EnsureCableEndpointsFullVolume(MMDevice? renderDevice)
    {
        EnsureEndpointFullVolume(renderDevice);
        try
        {
            using var en = new MMDeviceEnumerator();
            using var capture = FindEndpoint(en, DataFlow.Capture, "CABLE Output");
            EnsureEndpointFullVolume(capture);
        }
        catch { }
    }

    private static void EnsureEndpointFullVolume(MMDevice? device)
    {
        if (device == null) return;
        try
        {
            var vol = device.AudioEndpointVolume;
            if (vol == null) return;
            if (vol.Mute)
            {
                vol.Mute = false;
                KodaLog.Info("AudioSink", $"Unmuted endpoint: {device.FriendlyName}");
            }
            if (vol.MasterVolumeLevelScalar < 0.99f)
            {
                vol.MasterVolumeLevelScalar = 1.0f;
                KodaLog.Info("AudioSink", $"Restored endpoint volume to 100%: {device.FriendlyName}");
            }
        }
        catch { }
    }

    private static void EnsureProcessSessionUnmuted(MMDevice? device)
    {
        if (device == null) return;
        try
        {
            uint pid = (uint)Environment.ProcessId;
            var sessions = device.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.GetProcessID != pid) continue;
                var sv = session.SimpleAudioVolume;
                if (sv.Mute)
                {
                    sv.Mute = false;
                    KodaLog.Info("AudioSink", "Unmuted Koda WASAPI playback session");
                }
                if (sv.Volume < 0.99f)
                {
                    sv.Volume = 1.0f;
                    KodaLog.Info("AudioSink", "Restored Koda WASAPI session volume to 100%");
                }
                break;
            }
        }
        catch { }
    }

    private void CleanupStreamLocked(bool preserveBuffer)
    {
        _volumeGuardTimer?.Dispose();
        _volumeGuardTimer = null;

        if (_wasapiOut != null)
        {
            _wasapiOut.PlaybackStopped -= OnPlaybackStopped;
            try { _wasapiOut.Stop(); } catch { }
            try { _wasapiOut.Dispose(); } catch { }
            _wasapiOut = null;
        }

        if (_ownedDevice != null)
        {
            try { _ownedDevice.Dispose(); } catch { }
            _ownedDevice = null;
        }

        if (!preserveBuffer)
        {
            _buffer?.ClearBuffer();
            _buffer = null;
            _preRoll = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _stopRequested = true;
            CleanupStreamLocked(preserveBuffer: false);

            if (_notifyEnum != null)
            {
                try
                {
                    if (_notifyClient != null) _notifyEnum.UnregisterEndpointNotificationCallback(_notifyClient);
                }
                catch { }
                try { _notifyEnum.Dispose(); } catch { }
                _notifyEnum = null;
                _notifyClient = null;
            }
        }
    }
}
