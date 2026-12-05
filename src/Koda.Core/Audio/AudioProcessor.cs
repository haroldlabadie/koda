namespace Koda.Core.Audio;

/// <summary>
/// 3-tap causal binomial FIR de-stepping filter + digital gain + RMS/peak metering.
/// </summary>
public sealed class AudioProcessor
{
    private int? _prev1;
    private int? _prev2;

    public void Reset()
    {
        _prev1 = null;
        _prev2 = null;
    }

    public static float DbToLinear(double gainDb) =>
        (float)Math.Pow(10.0, Math.Clamp(gainDb, -6.0, 24.0) / 20.0);

    public void Process(Span<short> samples, float linearGain, out float rmsLevel, out float peakLevel)
    {
        if (samples.IsEmpty)
        {
            rmsLevel = 0f;
            peakLevel = 0f;
            return;
        }

        float gain = float.IsFinite(linearGain) ? Math.Clamp(linearGain, 0.25f, 16.0f) : 1.0f;
        double sumSq = 0;
        int maxAbs = 0;

        for (int i = 0; i < samples.Length; i++)
        {
            int cur = samples[i];
            int p1 = _prev1 ?? cur;
            int p2 = _prev2 ?? p1;
            int filtered = (p2 + 2 * p1 + cur) >> 2;
            _prev2 = p1;
            _prev1 = cur;

            int scaled = Math.Clamp((int)MathF.Round(filtered * gain), short.MinValue, short.MaxValue);
            samples[i] = (short)scaled;

            int abs = Math.Abs(scaled);
            if (abs > maxAbs) maxAbs = abs;
            double norm = scaled / 32768.0;
            sumSq += norm * norm;
        }

        rmsLevel = Math.Clamp((float)Math.Sqrt(sumSq / samples.Length) * 2.8f, 0f, 1f);
        peakLevel = Math.Clamp(maxAbs / 32768f, 0f, 1f);
    }
}
