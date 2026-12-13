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
/// All COM / WASAPI teardown and volume-guard calls run outside <c>_lock</c> to avoid
/// Core Audio lock-order deadlocks and ThreadPool exhaustion.
/// </summary>
public sealed class VbCableAudioSink : IAudioSink
{
    private const int PreRollBytes = 1024; // 32 ms @ 16 kHz 16-bit mono
    private const int DrainPollMs = 4;
    private const int DrainTailMs = 16;
    private const int MaxRecoveryAttempts = 2;
    private const int TeardownWaitMs = 500;

    private readonly WaveFormat _format = new(16000, 16, 1);
    private readonly object _lock = new();
    private readonly object _notifyLock = new();
    private WasapiOut? _wasapiOut;
    private EventHandler<StoppedEventArgs>? _playbackStoppedHandler;
    private MMDevice? _ownedDevice;
    private BufferedWaveProvider? _buffer;
    private PreRollWaveProvider? _preRoll;
    private bool _preparedBufferClaimed;
    private byte[] _scratch = new byte[4096];
    private volatile string? _cachedInputId;
    private volatile string? _activeDeviceId;
    private MMDeviceEnumerator? _notifyEnum;
    private EndpointClient? _notifyClient;
    private Timer? _volumeGuardTimer;
    private int _volumeGuardInFlight;
    private int _streamGen;
    private int _ownerGen;
    private volatile bool _stopRequested;
    private volatile bool _disposed;
    private int _recoveryAttempts;

    public event Action<string>? PlaybackRecoveryFailed;

    public bool IsPlaying
    {
        get { lock (_lock) return _wasapiOut is { PlaybackState: PlaybackState.Playing }; }
    }

    public int StreamGeneration
    {
        get { lock (_lock) return _ownerGen; }
    }

    public VbCableAudioSink()
    {
        // Register Core Audio endpoint notifications on an MTA thread so COM callbacks
        // are never marshaled onto the WPF STA UI thread.
        _ = Task.Run(RegisterEndpointNotifications);
    }

    private sealed class EndpointClient(VbCableAudioSink owner) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => owner.InvalidateDeviceCache();
        public void OnDeviceAdded(string pwstrDeviceId) => owner.InvalidateDeviceCache();
        public void OnDeviceRemoved(string deviceId) => owner.InvalidateDeviceCache();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            string? cached = owner._cachedInputId;
            if (!string.IsNullOrEmpty(cached) && string.Equals(pwstrDeviceId, cached, StringComparison.OrdinalIgnoreCase))
                owner.InvalidateDeviceCache();
        }
    }

    private void RegisterEndpointNotifications()
    {
        if (_disposed) return;
        MMDeviceEnumerator? en = null;
        EndpointClient? client = null;
        try
        {
            en = new MMDeviceEnumerator();
            client = new EndpointClient(this);
            if (en.RegisterEndpointNotificationCallback(client) != 0)
            {
                en.Dispose();
                return;
            }

            lock (_notifyLock)
            {
                if (_disposed)
                {
                    try { en.UnregisterEndpointNotificationCallback(client); } catch { }
                    try { en.Dispose(); } catch { }
                    return;
                }
                _notifyEnum = en;
                _notifyClient = client;
            }
        }
        catch (Exception ex)
        {
            try { en?.Dispose(); } catch { }
            KodaLog.Info("AudioSink", $"Endpoint notification registration skipped: {ex.Message}");
        }
    }

    public void InvalidateDeviceCache()
    {
        _cachedInputId = null;
    }

    public bool Prepare()
    {
        WasapiOut? oldOut = null;
        EventHandler<StoppedEventArgs>? oldHandler = null;
        MMDevice? oldDev = null;
        Timer? oldTimer = null;

        lock (_lock)
        {
            if (_disposed) return false;
            _ownerGen++;
            _stopRequested = false;
            _recoveryAttempts = 0;

            if (_wasapiOut != null && _buffer != null && _wasapiOut.PlaybackState == PlaybackState.Playing)
            {
                _preRoll?.Reset();
                return true;
            }

            if (_wasapiOut != null || _ownedDevice != null || _volumeGuardTimer != null)
            {
                DetachStreamLocked(preserveBuffer: false, out oldOut, out oldHandler, out oldDev, out oldTimer);
            }

            if (_buffer == null || _preRoll == null || _preparedBufferClaimed)
            {
                _buffer = new BufferedWaveProvider(_format)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(500),
                    DiscardOnBufferOverflow = true
                };
                _preRoll = new PreRollWaveProvider(_buffer, PreRollBytes);
                _preparedBufferClaimed = false;
            }
            else
            {
                _preRoll.Reset();
            }
        }

        DisposeStreamResources(oldOut, oldHandler, oldDev, oldTimer, waitForTeardown: false);
        return true;
    }

    public bool Start(bool preservePreparedBuffer = false)
    {
        return StartInternal(resetRecovery: true, preservePreparedBuffer);
    }

    private static T RunOnMta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            return action();
        return Task.Run(action).GetAwaiter().GetResult();
    }

    private bool StartInternal(bool resetRecovery, bool preservePreparedBuffer)
    {
        WasapiOut? oldOut = null;
        EventHandler<StoppedEventArgs>? oldHandler = null;
        MMDevice? oldDev = null;
        Timer? oldTimer = null;
        BufferedWaveProvider? preparedBuf = null;
        PreRollWaveProvider? preparedPre = null;
        bool alreadyPlaying = false;
        string? existingDeviceId = null;
        int myGen;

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

            if (_wasapiOut != null && _buffer != null && _wasapiOut.PlaybackState == PlaybackState.Playing)
            {
                if (!preservePreparedBuffer)
                {
                    if (resetRecovery) _ownerGen++;
                    _preRoll?.Reset();
                }
                existingDeviceId = _activeDeviceId;
                alreadyPlaying = true;
                myGen = _streamGen;
            }
            else
            {
                bool reusePrepared = preservePreparedBuffer && _wasapiOut == null && _buffer != null && _preRoll != null && !_preparedBufferClaimed;
                if (reusePrepared)
                {
                    preparedBuf = _buffer;
                    preparedPre = _preRoll;
                    _preparedBufferClaimed = true;
                }
                else if (resetRecovery)
                {
                    _ownerGen++;
                }
                DetachStreamLocked(preserveBuffer: reusePrepared, out oldOut, out oldHandler, out oldDev, out oldTimer);
                myGen = _streamGen;
            }
        }

        if (alreadyPlaying)
        {
            RunOnMta(() => { EnsureCableEndpointsAndSessionHealthy(existingDeviceId); return true; });
            return true;
        }

        DisposeStreamResources(oldOut, oldHandler, oldDev, oldTimer);

        return RunOnMta(() => CreateAndStartStreamOnMta(preparedBuf, preparedPre, myGen));
    }

    private bool CreateAndStartStreamOnMta(BufferedWaveProvider? preparedBuf, PreRollWaveProvider? preparedPre, int myGen)
    {
        MMDevice? device = null;
        WasapiOut? wasapiOut = null;
        EventHandler<StoppedEventArgs>? stoppedHandler = null;
        try
        {
            device = ResolveCableInput();
            if (device == null)
            {
                KodaLog.Warn("AudioSink", "CABLE Input render endpoint not found");
                ClearPreparedBuffersIfCurrent(myGen);
                return false;
            }

            string deviceId = device.ID;
            EnsureCableEndpointsFullVolume(device);

            var buf = preparedBuf ?? new BufferedWaveProvider(_format)
            {
                BufferDuration = TimeSpan.FromMilliseconds(500),
                DiscardOnBufferOverflow = true
            };
            var pre = preparedPre ?? new PreRollWaveProvider(buf, PreRollBytes);

            // Prevent NAudio WasapiOut from capturing a SynchronizationContext.
            var prevCtx = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }

            stoppedHandler = (s, e) => OnPlaybackStopped(s, e, myGen);
            wasapiOut.PlaybackStopped += stoppedHandler;
            wasapiOut.Init(pre);
            wasapiOut.Play();

            bool committed = false;
            lock (_lock)
            {
                if (!_disposed && !_stopRequested && _streamGen == myGen &&
                    wasapiOut.PlaybackState == PlaybackState.Playing)
                {
                    _wasapiOut = wasapiOut;
                    _playbackStoppedHandler = stoppedHandler;
                    _ownedDevice = device;
                    _activeDeviceId = deviceId;
                    _buffer = buf;
                    _preRoll = pre;
                    _preparedBufferClaimed = false;
                    StartVolumeGuardLocked(myGen);
                    committed = true;
                }
            }

            if (!committed)
            {
                DisposeStreamResources(wasapiOut, stoppedHandler, device, null);
                ClearPreparedBuffersIfCurrent(myGen);
                return false;
            }

            EnsureProcessSessionUnmutedById(deviceId);
            return true;
        }
        catch (Exception ex)
        {
            KodaLog.Error("AudioSink", "Failed to start WASAPI playback on CABLE Input", ex);
            InvalidateDeviceCache();
            DisposeStreamResources(wasapiOut, stoppedHandler, device, null);
            ClearPreparedBuffersIfCurrent(myGen);
            return false;
        }
    }

    public void EnsureLevelsHealthy()
    {
        if (_disposed) return;
        EnsureCableEndpointsAndSessionHealthy(_activeDeviceId ?? _cachedInputId);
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
        StopCore(expectedGeneration: null);
    }

    public void Stop(int expectedGeneration)
    {
        StopCore(expectedGeneration);
    }

    private void StopCore(int? expectedGeneration)
    {
        WasapiOut? wasapiOut;
        EventHandler<StoppedEventArgs>? stoppedHandler;
        MMDevice? ownedDevice;
        Timer? volumeGuardTimer;

        lock (_lock)
        {
            if (expectedGeneration.HasValue && _ownerGen != expectedGeneration.Value)
                return;

            _ownerGen++;
            _stopRequested = true;
            DetachStreamLocked(preserveBuffer: false, out wasapiOut, out stoppedHandler, out ownedDevice, out volumeGuardTimer);
        }

        DisposeStreamResources(wasapiOut, stoppedHandler, ownedDevice, volumeGuardTimer);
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

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e, int expectedGen)
    {
        if (_disposed || _stopRequested) return;
        if (e.Exception == null) return;

        lock (_lock)
        {
            if (_disposed || _stopRequested || _streamGen != expectedGen || !ReferenceEquals(_wasapiOut, sender))
                return;
        }

        KodaLog.Warn("AudioSink", $"WASAPI playback interrupted: {e.Exception.Message}");
        _ = Task.Run(() =>
        {
            int attempt;
            lock (_lock)
            {
                if (_disposed || _stopRequested || _streamGen != expectedGen || !ReferenceEquals(_wasapiOut, sender))
                    return;
                attempt = ++_recoveryAttempts;
            }

            if (attempt > MaxRecoveryAttempts)
            {
                if (!_disposed && !_stopRequested)
                    PlaybackRecoveryFailed?.Invoke(e.Exception.Message);
                return;
            }

            InvalidateDeviceCache();
            if (!StartInternal(resetRecovery: false, preservePreparedBuffer: false))
            {
                if (!_disposed && !_stopRequested)
                    PlaybackRecoveryFailed?.Invoke(e.Exception.Message);
            }
        });
    }

    private void StartVolumeGuardLocked(int expectedGen)
    {
        _volumeGuardTimer?.Dispose();
        _volumeGuardTimer = new Timer(_ => RunVolumeGuardTick(expectedGen), null, 1500, 3000);
    }

    private void RunVolumeGuardTick(int expectedGen)
    {
        if (_disposed || _stopRequested) return;
        if (Interlocked.Exchange(ref _volumeGuardInFlight, 1) != 0) return;
        try
        {
            string? deviceId;
            lock (_lock)
            {
                if (_disposed || _stopRequested || _streamGen != expectedGen) return;
                deviceId = _activeDeviceId;
            }

            if (string.IsNullOrEmpty(deviceId)) return;

            using var en = new MMDeviceEnumerator();
            using var dev = en.GetDevice(deviceId);
            if (dev.State == DeviceState.Active)
            {
                EnsureEndpointFullVolume(dev);
                EnsureProcessSessionUnmuted(dev);
            }

            using var capture = FindEndpoint(en, DataFlow.Capture, "CABLE Output");
            EnsureEndpointFullVolume(capture);
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _volumeGuardInFlight, 0);
        }
    }

    private void ClearPreparedBuffersIfCurrent(int expectedGen)
    {
        lock (_lock)
        {
            if (_streamGen != expectedGen || _wasapiOut != null) return;
            _buffer?.ClearBuffer();
            _buffer = null;
            _preRoll = null;
            _preparedBufferClaimed = false;
        }
    }

    private MMDevice? ResolveCableInput()
    {
        using var en = new MMDeviceEnumerator();
        string? cachedId = _cachedInputId;
        if (!string.IsNullOrEmpty(cachedId))
        {
            MMDevice? cached = null;
            try
            {
                cached = en.GetDevice(cachedId);
                if (cached.State == DeviceState.Active) return cached;
                cached.Dispose();
                cached = null;
            }
            catch
            {
                try { cached?.Dispose(); } catch { }
            }
            _cachedInputId = null;
        }

        var found = FindEndpoint(en, DataFlow.Render, "CABLE Input");
        if (found != null) _cachedInputId = found.ID;
        return found;
    }

    private static void EnsureCableEndpointsAndSessionHealthy(string? renderDeviceId)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            MMDevice? render = null;
            if (!string.IsNullOrEmpty(renderDeviceId))
            {
                MMDevice? dev = null;
                try
                {
                    dev = en.GetDevice(renderDeviceId);
                    if (dev.State == DeviceState.Active)
                    {
                        render = dev;
                        dev = null;
                    }
                }
                catch { }
                finally
                {
                    try { dev?.Dispose(); } catch { }
                }
            }
            render ??= FindEndpoint(en, DataFlow.Render, "CABLE Input");
            using (render)
            {
                EnsureEndpointFullVolume(render);
                EnsureProcessSessionUnmuted(render);
            }

            using var capture = FindEndpoint(en, DataFlow.Capture, "CABLE Output");
            EnsureEndpointFullVolume(capture);
        }
        catch { }
    }

    private static void EnsureProcessSessionUnmutedById(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return;
        try
        {
            using var en = new MMDeviceEnumerator();
            using var dev = en.GetDevice(deviceId);
            if (dev.State == DeviceState.Active)
                EnsureProcessSessionUnmuted(dev);
        }
        catch { }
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
                using var session = sessions[i];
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

    private void DetachStreamLocked(
        bool preserveBuffer,
        out WasapiOut? wasapiOut,
        out EventHandler<StoppedEventArgs>? stoppedHandler,
        out MMDevice? ownedDevice,
        out Timer? volumeGuardTimer)
    {
        _streamGen++;
        volumeGuardTimer = _volumeGuardTimer;
        _volumeGuardTimer = null;

        wasapiOut = _wasapiOut;
        _wasapiOut = null;

        stoppedHandler = _playbackStoppedHandler;
        _playbackStoppedHandler = null;

        ownedDevice = _ownedDevice;
        _ownedDevice = null;
        _activeDeviceId = null;

        if (!preserveBuffer)
        {
            _buffer?.ClearBuffer();
            _buffer = null;
            _preRoll = null;
            _preparedBufferClaimed = false;
        }
    }

    private void DisposeStreamResources(
        WasapiOut? wasapiOut,
        EventHandler<StoppedEventArgs>? stoppedHandler,
        MMDevice? ownedDevice,
        Timer? volumeGuardTimer,
        bool waitForTeardown = true)
    {
        try { volumeGuardTimer?.Dispose(); } catch { }

        if (wasapiOut == null && ownedDevice == null) return;

        if (wasapiOut != null && stoppedHandler != null)
        {
            try { wasapiOut.PlaybackStopped -= stoppedHandler; } catch { }
        }

        var cleanup = Task.Run(() =>
        {
            if (wasapiOut != null)
            {
                try { wasapiOut.Stop(); } catch { }
                try { wasapiOut.Dispose(); } catch { }
            }
            if (ownedDevice != null)
            {
                try { ownedDevice.Dispose(); } catch { }
            }
        });

        if (!waitForTeardown) return;

        try
        {
            if (!cleanup.Wait(TeardownWaitMs))
            {
                KodaLog.Warn("AudioSink", $"WASAPI stream teardown exceeded {TeardownWaitMs}ms; continuing cleanup in background");
            }
        }
        catch { }
    }

    public void Dispose()
    {
        WasapiOut? wasapiOut;
        EventHandler<StoppedEventArgs>? stoppedHandler;
        MMDevice? ownedDevice;
        Timer? volumeGuardTimer;

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _ownerGen++;
            _stopRequested = true;
            DetachStreamLocked(preserveBuffer: false, out wasapiOut, out stoppedHandler, out ownedDevice, out volumeGuardTimer);
        }

        DisposeStreamResources(wasapiOut, stoppedHandler, ownedDevice, volumeGuardTimer);

        MMDeviceEnumerator? notifyEnum;
        EndpointClient? notifyClient;
        lock (_notifyLock)
        {
            notifyEnum = _notifyEnum;
            notifyClient = _notifyClient;
            _notifyEnum = null;
            _notifyClient = null;
        }

        if (notifyEnum != null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (notifyClient != null) notifyEnum.UnregisterEndpointNotificationCallback(notifyClient);
                }
                catch { }
                try { notifyEnum.Dispose(); } catch { }
            });
        }
    }
}
