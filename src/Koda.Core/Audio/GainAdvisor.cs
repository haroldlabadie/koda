using Koda.Core.Diagnostics;

namespace Koda.Core.Audio;

public enum GainAdviceKind
{
    Pending,
    Optimal,
    TooLoud,
    TooQuiet
}

public sealed record GainAdvice(
    GainAdviceKind Kind,
    double? RecommendedDb,
    int EstimatedPeakPercent,
    int SampleCount,
    string Summary);

/// <summary>
/// Tracks pre-gain speech peaks from recent voice sessions and recommends an optimal
/// microphone gain setting (targeting ~72% peak with clean headroom below the soft limiter).
/// </summary>
public sealed class GainAdvisor
{
    public const double MinGainDb = -6.0;
    public const double MaxGainDb = 24.0;
    private const double TargetPeak = 0.72;
    private const double TooLoudProjectedPeak = 0.90;
    private const double TooQuietProjectedPeak = 0.42;
    private const double MinRecommendedDeltaDb = 2.0;
    private const int MaxWindowSamples = 5;
    private const int MinSessionDurationMs = 1000;
    private const long MinSessionPackets = 40;
    private const float MinValidRawPeak = 0.004f;

    private readonly object _gate = new();
    private readonly Queue<float> _rawPeaks = new(MaxWindowSamples + 1);

    public int SampleCount
    {
        get { lock (_gate) return _rawPeaks.Count; }
    }

    public bool RecordSession(VoiceSessionTelemetry telemetry)
    {
        if (telemetry.DurationMs < MinSessionDurationMs ||
            telemetry.AudioPackets < MinSessionPackets ||
            !float.IsFinite(telemetry.RawSpeechPeak) ||
            telemetry.RawSpeechPeak < MinValidRawPeak)
        {
            return false;
        }

        float clamped = Math.Clamp(telemetry.RawSpeechPeak, MinValidRawPeak, 1.0f);
        lock (_gate)
        {
            if (_rawPeaks.Count >= MaxWindowSamples)
                _rawPeaks.Dequeue();
            _rawPeaks.Enqueue(clamped);
        }
        return true;
    }

    public void Reset()
    {
        lock (_gate) _rawPeaks.Clear();
    }

    public GainAdvice Evaluate(double currentGainDb)
    {
        float[] snapshot;
        lock (_gate)
        {
            if (_rawPeaks.Count == 0)
            {
                return new GainAdvice(
                    GainAdviceKind.Pending,
                    null,
                    0,
                    0,
                    "录音后将根据实际音量自动给出增益建议");
            }
            snapshot = _rawPeaks.ToArray();
        }

        Array.Sort(snapshot);
        float medianRaw = snapshot[snapshot.Length / 2];

        double safeCurrent = double.IsFinite(currentGainDb) ? currentGainDb : 0.0;
        double clampedCurrent = Math.Clamp(Math.Round(safeCurrent), MinGainDb, MaxGainDb);
        double idealDb = Math.Clamp(Math.Round(20.0 * Math.Log10(TargetPeak / medianRaw)), MinGainDb, MaxGainDb);
        double projectedPeak = medianRaw * AudioProcessor.DbToLinear(clampedCurrent);
        int estimatedPct = Math.Clamp((int)Math.Round(projectedPeak * 100.0), 0, 100);

        if (projectedPeak >= TooLoudProjectedPeak)
        {
            if (idealDb <= clampedCurrent - MinRecommendedDeltaDb)
            {
                return new GainAdvice(
                    GainAdviceKind.TooLoud,
                    idealDb,
                    estimatedPct,
                    snapshot.Length,
                    $"最近录音偏大，建议调至 {FormatDb(idealDb)}");
            }

            if (clampedCurrent <= MinGainDb)
            {
                return new GainAdvice(
                    GainAdviceKind.TooLoud,
                    null,
                    100,
                    snapshot.Length,
                    "输入音量仍然偏大，建议说话时离遥控器稍远一点");
            }
        }

        if (projectedPeak <= TooQuietProjectedPeak)
        {
            if (idealDb >= clampedCurrent + MinRecommendedDeltaDb)
            {
                return new GainAdvice(
                    GainAdviceKind.TooQuiet,
                    idealDb,
                    estimatedPct,
                    snapshot.Length,
                    $"最近录音偏小，建议调至 {FormatDb(idealDb)}");
            }

            if (clampedCurrent >= MaxGainDb)
            {
                return new GainAdvice(
                    GainAdviceKind.TooQuiet,
                    null,
                    estimatedPct,
                    snapshot.Length,
                    "输入音量仍然偏小，建议靠近顶部麦克风说话");
            }
        }

        return new GainAdvice(
            GainAdviceKind.Optimal,
            null,
            estimatedPct,
            snapshot.Length,
            $"当前音量合适（估算峰值 {estimatedPct}%）");
    }

    public static string FormatDb(double db) => db >= 0 ? $"+{db:0} dB" : $"{db:0} dB";
}
