namespace Koda.Core.Audio;

public enum LeadInReleaseReason
{
    None,
    PreRollReady,
    CaptureListenerActive,
    WaitTimeout,
    Manual
}

/// <summary>
/// Pure, thread-safe lead-in gate for virtual microphone playback.
/// Holds the opening PCM frames of a voice session until an external dictation app opens
/// the virtual microphone capture side (<c>CABLE Output</c>), preventing the first syllables
/// from being swallowed during dictation startup while enforcing a hard wait deadline.
/// </summary>
public sealed class AudioLeadInGate
{
    public const int DefaultMinPreRollBytes = 1024; // 32 ms @ 16 kHz 16-bit mono
    public const int DefaultMaxWaitMs = 1500;

    private readonly object _gate = new();
    private readonly int _minPreRollBytes;
    private readonly int _maxWaitMs;
    private bool _holdForListener;
    private bool _listenerActive;
    private bool _released;
    private long _armedTickMs;
    private long _firstAudioTickMs = -1;
    private LeadInReleaseReason _releaseReason = LeadInReleaseReason.None;
    private long _waitedMs;

    public AudioLeadInGate(int minPreRollBytes = DefaultMinPreRollBytes, int maxWaitMs = DefaultMaxWaitMs)
    {
        _minPreRollBytes = Math.Max(0, minPreRollBytes);
        _maxWaitMs = Math.Max(0, maxWaitMs);
        _released = _minPreRollBytes == 0;
    }

    public bool IsReleased { get { lock (_gate) return _released; } }
    public bool IsWaitingForListener { get { lock (_gate) return !_released && _holdForListener && !_listenerActive; } }
    public bool SawCaptureListener { get { lock (_gate) return _listenerActive; } }
    public LeadInReleaseReason ReleaseReason { get { lock (_gate) return _releaseReason; } }
    public long WaitedMs { get { lock (_gate) return _waitedMs; } }

    public void Reset(long nowMs, bool holdForListener, bool listenerAlreadyActive = false)
    {
        lock (_gate)
        {
            _holdForListener = holdForListener && _maxWaitMs > 0;
            _listenerActive = listenerAlreadyActive;
            _armedTickMs = nowMs;
            _firstAudioTickMs = -1;
            _waitedMs = 0;
            _releaseReason = LeadInReleaseReason.None;
            _released = _minPreRollBytes == 0 && (!_holdForListener || _listenerActive);
            if (_released && _minPreRollBytes == 0)
            {
                _releaseReason = _listenerActive
                    ? LeadInReleaseReason.CaptureListenerActive
                    : LeadInReleaseReason.PreRollReady;
            }
        }
    }

    public void NotifyAudioBuffered(long nowMs)
    {
        lock (_gate)
        {
            if (_firstAudioTickMs < 0)
                _firstAudioTickMs = nowMs;
        }
    }

    public void SetCaptureListenerActive(bool active)
    {
        lock (_gate)
        {
            if (active)
                _listenerActive = true;
        }
    }

    public void DisableListenerHold()
    {
        lock (_gate)
        {
            _holdForListener = false;
        }
    }

    public void Release(long nowMs)
    {
        lock (_gate)
        {
            if (_released) return;
            _released = true;
            _releaseReason = LeadInReleaseReason.Manual;
            _waitedMs = ComputeWaitedMsLocked(nowMs);
        }
    }

    /// <summary>
    /// Evaluates whether buffered PCM may now be read out to the virtual microphone.
    /// Returns <see langword="true"/> once released; <paramref name="releasedNow"/> is non-None
    /// only on the single transition from held to released so callers can log cleanly once.
    /// </summary>
    public bool ShouldAllowPlayback(int bufferedBytes, long nowMs, out LeadInReleaseReason releasedNow, out long waitedMs)
    {
        lock (_gate)
        {
            if (_released)
            {
                releasedNow = LeadInReleaseReason.None;
                waitedMs = _waitedMs;
                return true;
            }

            if (bufferedBytes > 0 && _firstAudioTickMs < 0)
                _firstAudioTickMs = nowMs;

            if (!_holdForListener)
            {
                if (bufferedBytes >= _minPreRollBytes)
                {
                    _released = true;
                    _releaseReason = LeadInReleaseReason.PreRollReady;
                    _waitedMs = ComputeWaitedMsLocked(nowMs);
                    releasedNow = _releaseReason;
                    waitedMs = _waitedMs;
                    return true;
                }
                releasedNow = LeadInReleaseReason.None;
                waitedMs = 0;
                return false;
            }

            if (_listenerActive && bufferedBytes >= _minPreRollBytes)
            {
                _released = true;
                _releaseReason = LeadInReleaseReason.CaptureListenerActive;
                _waitedMs = ComputeWaitedMsLocked(nowMs);
                releasedNow = _releaseReason;
                waitedMs = _waitedMs;
                return true;
            }

            long waitOrigin = _firstAudioTickMs >= 0 ? _firstAudioTickMs : _armedTickMs;
            if (_firstAudioTickMs >= 0 && nowMs - waitOrigin >= _maxWaitMs)
            {
                _released = true;
                _releaseReason = LeadInReleaseReason.WaitTimeout;
                _waitedMs = Math.Max(0, nowMs - waitOrigin);
                releasedNow = _releaseReason;
                waitedMs = _waitedMs;
                return true;
            }

            releasedNow = LeadInReleaseReason.None;
            waitedMs = 0;
            return false;
        }
    }

    private long ComputeWaitedMsLocked(long nowMs)
    {
        long origin = _firstAudioTickMs >= 0 ? _firstAudioTickMs : _armedTickMs;
        return Math.Max(0, nowMs - origin);
    }
}
