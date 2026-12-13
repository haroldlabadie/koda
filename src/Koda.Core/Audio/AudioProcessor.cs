namespace Koda.Core.Audio;

/// <summary>
/// Zero-allocation 16 kHz mono voice conditioning pipeline:
/// 90 Hz 2nd-order Butterworth HPF (DC/rumble rejection) +
/// 4.5 kHz 4th-order Butterworth LPF (ADPCM hiss and out-of-band BLE RF harmonic rejection) +
/// 20 ms mic-open cosine fade-in + digital gain + transparent soft-knee peak limiter +
/// pre/post-gain RMS/peak metering.
/// </summary>
public sealed class AudioProcessor
{
    private const double SampleRate = 16_000.0;
    private const double HighPassCutoffHz = 90.0;
    private const double LowPassCutoffHz = 4_500.0;
    private const int MicOpenFadeInSamples = 320; // 20 ms cosine ramp suppresses mic-open DC step click
    private const float SoftLimiterKnee = 28836f; // ~0.88 full scale; bit-exact linear below this threshold
    private const float SoftLimiterHeadroom = 32767f - SoftLimiterKnee;

    private readonly struct BiquadCoeffs
    {
        public readonly double B0, B1, B2, A1, A2;

        public BiquadCoeffs(double b0, double b1, double b2, double a1, double a2)
        {
            B0 = b0;
            B1 = b1;
            B2 = b2;
            A1 = a1;
            A2 = a2;
        }
    }

    private struct BiquadState
    {
        public double Z1, Z2;

        public double Step(double x, in BiquadCoeffs c)
        {
            double y = c.B0 * x + Z1;
            Z1 = c.B1 * x - c.A1 * y + Z2;
            Z2 = c.B2 * x - c.A2 * y;
            return y;
        }

        public void Reset()
        {
            Z1 = 0.0;
            Z2 = 0.0;
        }
    }

    private static readonly BiquadCoeffs HpCoeffs = DesignHighPass(HighPassCutoffHz, 1.0 / Math.Sqrt(2.0));
    // 4th-order Butterworth LPF split into two cascaded 2nd-order sections (lower Q first to keep internal headroom clean)
    private static readonly BiquadCoeffs Lp1Coeffs = DesignLowPass(LowPassCutoffHz, 1.0 / (2.0 * Math.Cos(Math.PI / 8.0)));
    private static readonly BiquadCoeffs Lp2Coeffs = DesignLowPass(LowPassCutoffHz, 1.0 / (2.0 * Math.Cos(3.0 * Math.PI / 8.0)));
    private static readonly double[] FadeInRamp = BuildFadeInRamp();

    private BiquadState _hp;
    private BiquadState _lp1;
    private BiquadState _lp2;
    private int _fadeSamplesApplied;

    public void Reset()
    {
        _hp.Reset();
        _lp1.Reset();
        _lp2.Reset();
        _fadeSamplesApplied = 0;
    }

    public static float DbToLinear(double gainDb) =>
        (float)Math.Pow(10.0, Math.Clamp(gainDb, -6.0, 24.0) / 20.0);

    public void Process(Span<short> samples, float linearGain, out float rmsLevel, out float peakLevel) =>
        Process(samples, linearGain, out rmsLevel, out peakLevel, out _, out _);

    public void Process(
        Span<short> samples,
        float linearGain,
        out float rmsLevel,
        out float peakLevel,
        out float rawRmsLevel,
        out float rawPeakLevel)
    {
        if (samples.IsEmpty)
        {
            rmsLevel = 0f;
            peakLevel = 0f;
            rawRmsLevel = 0f;
            rawPeakLevel = 0f;
            return;
        }

        float gain = float.IsFinite(linearGain) ? Math.Clamp(linearGain, 0.25f, 16.0f) : 1.0f;
        double sumSq = 0;
        double rawSumSq = 0;
        int maxAbs = 0;
        double rawMaxAbs = 0;

        for (int i = 0; i < samples.Length; i++)
        {
            double x = samples[i] / 32768.0;
            double y = _hp.Step(x, in HpCoeffs);
            y = _lp1.Step(y, in Lp1Coeffs);
            y = _lp2.Step(y, in Lp2Coeffs);

            if (_fadeSamplesApplied < MicOpenFadeInSamples)
            {
                y *= FadeInRamp[_fadeSamplesApplied];
                _fadeSamplesApplied++;
            }

            if (!double.IsFinite(y)) y = 0.0;

            double rawAbs = Math.Abs(y);
            if (rawAbs > rawMaxAbs) rawMaxAbs = rawAbs;
            rawSumSq += y * y;

            float amplified = (float)(y * 32768.0) * gain;
            float absAmp = MathF.Abs(amplified);
            float limited;
            if (absAmp <= SoftLimiterKnee)
            {
                limited = amplified;
            }
            else
            {
                float excess = (absAmp - SoftLimiterKnee) / SoftLimiterHeadroom;
                float shaped = SoftLimiterKnee + SoftLimiterHeadroom * MathF.Tanh(excess);
                limited = MathF.CopySign(shaped, amplified);
            }

            int scaled = Math.Clamp((int)MathF.Round(limited), short.MinValue, short.MaxValue);
            samples[i] = (short)scaled;

            int abs = Math.Abs(scaled);
            if (abs > maxAbs) maxAbs = abs;
            double norm = scaled / 32768.0;
            sumSq += norm * norm;
        }

        rmsLevel = Math.Clamp((float)Math.Sqrt(sumSq / samples.Length) * 2.8f, 0f, 1f);
        peakLevel = Math.Clamp(maxAbs / 32768f, 0f, 1f);
        rawRmsLevel = Math.Clamp((float)Math.Sqrt(rawSumSq / samples.Length), 0f, 1f);
        rawPeakLevel = Math.Clamp((float)rawMaxAbs, 0f, 1f);
    }

    private static BiquadCoeffs DesignHighPass(double cutoffHz, double q)
    {
        double w0 = 2.0 * Math.PI * cutoffHz / SampleRate;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double a0 = 1.0 + alpha;
        return new BiquadCoeffs(
            b0: (1.0 + cosW0) * 0.5 / a0,
            b1: -(1.0 + cosW0) / a0,
            b2: (1.0 + cosW0) * 0.5 / a0,
            a1: -2.0 * cosW0 / a0,
            a2: (1.0 - alpha) / a0);
    }

    private static BiquadCoeffs DesignLowPass(double cutoffHz, double q)
    {
        double w0 = 2.0 * Math.PI * cutoffHz / SampleRate;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double a0 = 1.0 + alpha;
        return new BiquadCoeffs(
            b0: (1.0 - cosW0) * 0.5 / a0,
            b1: (1.0 - cosW0) / a0,
            b2: (1.0 - cosW0) * 0.5 / a0,
            a1: -2.0 * cosW0 / a0,
            a2: (1.0 - alpha) / a0);
    }

    private static double[] BuildFadeInRamp()
    {
        var ramp = new double[MicOpenFadeInSamples];
        for (int i = 0; i < MicOpenFadeInSamples; i++)
            ramp[i] = 0.5 * (1.0 - Math.Cos(Math.PI * i / MicOpenFadeInSamples));
        return ramp;
    }
}
