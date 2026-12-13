namespace Koda.Core.Audio;

public enum RenewalTriggerReason
{
    None,
    SpeechPause,
    BreathPause,
    HardDeadline
}

/// <summary>
/// Schedules proactive 0x011B 60-second audio window renewals during natural speech pauses
/// instead of cutting mid-word at a fixed timestamp.
/// </summary>
public sealed class VoiceRenewalPolicy
{
    public const long SoftWindowStartMs = 42_000;
    public const long UrgentWindowStartMs = 52_000;
    public const long HardDeadlineMs = 57_500;
    public const long SoftPauseRequiredMs = 450;
    public const long UrgentPauseRequiredMs = 260;

    private const float InitialNoiseFloor = 0.002f;
    private const float MinNoiseFloor = 0.0003f;
    private const float MaxNoiseFloor = 0.030f;
    private const float MinQuietThreshold = 0.0022f;
    private const float MaxQuietThreshold = 0.065f;
    private const float NoiseFloorMultiplier = 2.4f;

    private readonly object _gate = new();
    private bool _initialized;
    private long _windowStartedTick;
    private long? _quietSinceTick;
    private float _noiseFloor = InitialNoiseFloor;
    private bool _hasFrames;

    public float CurrentQuietThreshold
    {
        get
        {
            lock (_gate) return ComputeQuietThresholdLocked();
        }
    }

    public void Reset(long windowStartedTick)
    {
        lock (_gate)
        {
            _initialized = true;
            _windowStartedTick = windowStartedTick;
            _quietSinceTick = null;
            _noiseFloor = InitialNoiseFloor;
            _hasFrames = false;
        }
    }

    public void ObserveFrame(float rawRms, long nowTick)
    {
        float rms = float.IsFinite(rawRms) ? Math.Clamp(rawRms, 0f, 1f) : 0f;
        lock (_gate)
        {
            if (!_hasFrames)
            {
                _noiseFloor = Math.Clamp(rms, MinNoiseFloor, MaxNoiseFloor);
                _hasFrames = true;
            }
            else if (rms < _noiseFloor)
            {
                _noiseFloor = Math.Clamp(_noiseFloor * 0.85f + rms * 0.15f, MinNoiseFloor, MaxNoiseFloor);
            }
            else if (rms < _noiseFloor * 1.8f)
            {
                _noiseFloor = Math.Clamp(_noiseFloor * 0.992f + rms * 0.008f, MinNoiseFloor, MaxNoiseFloor);
            }

            float threshold = ComputeQuietThresholdLocked();
            if (rms <= threshold)
            {
                if (!_quietSinceTick.HasValue)
                    _quietSinceTick = nowTick;
            }
            else
            {
                _quietSinceTick = null;
            }
        }
    }

    public bool ShouldRenew(long nowTick, out RenewalTriggerReason reason, out long pauseDurationMs)
    {
        lock (_gate)
        {
            if (!_initialized)
            {
                reason = RenewalTriggerReason.None;
                pauseDurationMs = 0;
                return false;
            }

            long elapsedMs = nowTick - _windowStartedTick;
            pauseDurationMs = _quietSinceTick.HasValue ? Math.Max(0, nowTick - _quietSinceTick.Value) : 0;

            if (elapsedMs < SoftWindowStartMs)
            {
                reason = RenewalTriggerReason.None;
                return false;
            }

            if (elapsedMs >= HardDeadlineMs)
            {
                reason = RenewalTriggerReason.HardDeadline;
                return true;
            }

            if (elapsedMs >= UrgentWindowStartMs && _quietSinceTick.HasValue && pauseDurationMs >= UrgentPauseRequiredMs)
            {
                reason = RenewalTriggerReason.BreathPause;
                return true;
            }

            if (_quietSinceTick.HasValue && pauseDurationMs >= SoftPauseRequiredMs)
            {
                reason = RenewalTriggerReason.SpeechPause;
                return true;
            }

            reason = RenewalTriggerReason.None;
            return false;
        }
    }

    private float ComputeQuietThresholdLocked() =>
        Math.Clamp(_noiseFloor * NoiseFloorMultiplier, MinQuietThreshold, MaxQuietThreshold);
}
