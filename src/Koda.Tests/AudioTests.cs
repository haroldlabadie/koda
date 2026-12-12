using Koda.Core.Audio;
using Koda.Core.Diagnostics;
using Xunit;

namespace Koda.Tests;

public sealed class AudioTests
{
    [Fact]
    public void ImaAdpcmDecoder_DecodesPredictablyAndSynchronizes()
    {
        var decoder = new ImaAdpcmDecoder();
        decoder.Reset(0, 0);

        byte[] encoded = [0x00, 0x07, 0x8F];
        short[] decoded = new short[encoded.Length * 2];
        int count = decoder.Decode(encoded, decoded);

        Assert.Equal(6, count);
        Assert.True(decoded[0] == 0);
        Assert.True(decoded[3] > decoded[2]); // positive nibble 7 increments predictor
        Assert.True(decoded[5] < decoded[4]); // negative nibble 0xF decrements predictor

        decoder.Synchronize(1000, 10);
        short[] afterSync = new short[2];
        decoder.Decode([0x00], afterSync);
        Assert.InRange(afterSync[0], (short)990, (short)1020);
    }

    [Fact]
    public void AudioProcessor_AppliesFirGainSoftLimiterAndRawMetering()
    {
        var processor = new AudioProcessor();
        Assert.InRange(AudioProcessor.DbToLinear(0.0), 0.99f, 1.01f);
        Assert.InRange(AudioProcessor.DbToLinear(6.0), 1.98f, 2.02f);

        // Constant signal below soft-knee threshold passes 3-tap binomial FIR unchanged and scales linearly
        short[] samples = [1000, 1000, 1000, 1000];
        processor.Process(samples, 2.0f, out float rms, out float peak, out float rawRms, out float rawPeak);

        Assert.All(samples, s => Assert.Equal((short)2000, s));
        Assert.True(rms > 0f);
        Assert.InRange(peak, 2000f / 32768f - 0.001f, 2000f / 32768f + 0.001f);
        Assert.InRange(rawPeak, 1000f / 32768f - 0.001f, 1000f / 32768f + 0.001f);
        Assert.InRange(rawRms, 1000f / 32768f - 0.001f, 1000f / 32768f + 0.001f);

        // Moderately hot signal engages soft-knee limiter smoothly instead of harsh flat clipping
        processor.Reset();
        short[] hot = [11000, 11000, 11000];
        processor.Process(hot, 3.162f, out _, out float hotPeak, out _, out float hotRawPeak);
        Assert.All(hot, s => Assert.InRange(s, (short)31500, (short)32760));
        Assert.InRange(hotPeak, 0.96f, 0.9999f);
        Assert.InRange(hotRawPeak, 11000f / 32768f - 0.002f, 11000f / 32768f + 0.002f);

        // Extreme gain saturates cleanly at short.MaxValue without overflow
        processor.Reset();
        short[] loud = [20000, 20000, 20000];
        processor.Process(loud, 10.0f, out _, out float loudPeak);
        Assert.All(loud, s => Assert.Equal(short.MaxValue, s));
        Assert.InRange(loudPeak, 0.99f, 1.0f);
    }

    [Fact]
    public void GainAdvisor_RecommendsOptimalGainAndReactsToSliderChanges()
    {
        var advisor = new GainAdvisor();

        // Pending before any valid sessions
        var pending = advisor.Evaluate(10);
        Assert.Equal(GainAdviceKind.Pending, pending.Kind);
        Assert.Null(pending.RecommendedDb);

        // Very short or silent sessions are ignored
        Assert.False(advisor.RecordSession(new VoiceSessionTelemetry(DateTime.Now, 20, 60, 500, 20, 0.8f, 0, "Netflix", false, RawSpeechPeak: 0.40f)));
        Assert.False(advisor.RecordSession(new VoiceSessionTelemetry(DateTime.Now, 20, 60, 4000, 240, 0.0f, 0, "Netflix", false, RawSpeechPeak: 0.001f)));
        Assert.Equal(0, advisor.SampleCount);

        // Valid loud sessions at rawPeak ~0.42 -> at +10 dB clips hard; recommends +5 dB
        Assert.True(advisor.RecordSession(new VoiceSessionTelemetry(DateTime.Now, 20, 60, 5000, 300, 1.0f, 0, "Netflix", false, RawSpeechPeak: 0.42f)));
        var loudAdvice = advisor.Evaluate(10);
        Assert.Equal(GainAdviceKind.TooLoud, loudAdvice.Kind);
        Assert.Equal(5.0, loudAdvice.RecommendedDb);

        // Once user applies +5 dB, advisor immediately confirms healthy range
        var optimal = advisor.Evaluate(5);
        Assert.Equal(GainAdviceKind.Optimal, optimal.Kind);
        Assert.Null(optimal.RecommendedDb);
        Assert.InRange(optimal.EstimatedPeakPercent, 65, 85);

        // If user turns gain way down to -4 dB, advisor recommends raising back to +5 dB
        var quiet = advisor.Evaluate(-4);
        Assert.Equal(GainAdviceKind.TooQuiet, quiet.Kind);
        Assert.Equal(5.0, quiet.RecommendedDb);

        // Median smoothing ignores a single quiet outlier among loud sessions
        advisor.RecordSession(new VoiceSessionTelemetry(DateTime.Now, 20, 60, 5000, 300, 1.0f, 0, "Netflix", false, RawSpeechPeak: 0.40f));
        advisor.RecordSession(new VoiceSessionTelemetry(DateTime.Now, 20, 60, 5000, 300, 0.2f, 0, "Netflix", false, RawSpeechPeak: 0.08f));
        var smoothed = advisor.Evaluate(10);
        Assert.Equal(GainAdviceKind.TooLoud, smoothed.Kind);
        Assert.InRange(smoothed.RecommendedDb!.Value, 4.0, 6.0);
    }

    [Fact]
    public void VoiceRenewalPolicy_WaitsForNaturalSpeechPauseAndRespectsDeadline()
    {
        var policy = new VoiceRenewalPolicy();
        policy.Reset(0);

        // Establish room noise floor around 0.006 and active speech around 0.12
        policy.ObserveFrame(0.006f, 1_000);
        policy.ObserveFrame(0.006f, 2_000);
        policy.ObserveFrame(0.12f, 30_000);

        // Never renews before 42s even during long silence
        policy.ObserveFrame(0.006f, 35_000);
        Assert.False(policy.ShouldRenew(41_900, out var r0, out _));
        Assert.Equal(RenewalTriggerReason.None, r0);

        // Active speech at 43s resets quiet timer -> does not renew mid-word
        policy.ObserveFrame(0.14f, 43_000);
        Assert.False(policy.ShouldRenew(43_200, out _, out _));

        // Brief 250ms comma pause at 44s is ignored in soft window (needs >= 450ms)
        policy.ObserveFrame(0.006f, 44_000);
        Assert.False(policy.ShouldRenew(44_250, out _, out _));

        // Natural 460ms sentence pause at 44.46s triggers SpeechPause renewal
        Assert.True(policy.ShouldRenew(44_460, out var r1, out long p1));
        Assert.Equal(RenewalTriggerReason.SpeechPause, r1);
        Assert.True(p1 >= 450);

        // After reset, urgent window (52s..57.5s) accepts shorter 260ms breath pause
        policy.Reset(100_000);
        policy.ObserveFrame(0.005f, 101_000);
        policy.ObserveFrame(0.15f, 152_000);
        policy.ObserveFrame(0.006f, 152_500);
        Assert.False(policy.ShouldRenew(152_700, out _, out _));
        Assert.True(policy.ShouldRenew(152_780, out var r2, out long p2));
        Assert.Equal(RenewalTriggerReason.BreathPause, r2);
        Assert.True(p2 >= 260);

        // Continuous non-stop speech still force-renews at HardDeadline (57.5s)
        policy.Reset(200_000);
        for (long t = 200_100; t <= 257_400; t += 100)
            policy.ObserveFrame(0.18f, t);
        Assert.False(policy.ShouldRenew(257_400, out _, out _));
        Assert.True(policy.ShouldRenew(257_500, out var r3, out _));
        Assert.Equal(RenewalTriggerReason.HardDeadline, r3);
    }

    [Fact]
    public void VoiceRenewalPolicy_IgnoresUninitializedStateAndHandlesZeroTickSilence()
    {
        var policy = new VoiceRenewalPolicy();
        Assert.False(policy.ShouldRenew(100_000, out var uninitReason, out long uninitPause));
        Assert.Equal(RenewalTriggerReason.None, uninitReason);
        Assert.Equal(0, uninitPause);

        // Quiet starting exactly at tick 0 must still be tracked as silence
        policy.Reset(0);
        policy.ObserveFrame(0.005f, 0);
        Assert.True(policy.ShouldRenew(45_000, out var reason, out long pauseMs));
        Assert.Equal(RenewalTriggerReason.SpeechPause, reason);
        Assert.Equal(45_000, pauseMs);
    }

    [Fact]
    public void GainAdvisor_HandlesNonFiniteCurrentGainSafely()
    {
        var advisor = new GainAdvisor();
        advisor.RecordSession(new VoiceSessionTelemetry(DateTime.Now, 20, 60, 5000, 300, 0.8f, 0, "Netflix", false, RawSpeechPeak: 0.42f));

        var nanAdvice = advisor.Evaluate(double.NaN);
        Assert.NotEqual(GainAdviceKind.Pending, nanAdvice.Kind);
        Assert.InRange(nanAdvice.EstimatedPeakPercent, 0, 100);

        var infAdvice = advisor.Evaluate(double.PositiveInfinity);
        Assert.NotEqual(GainAdviceKind.Pending, infAdvice.Kind);
        Assert.InRange(infAdvice.EstimatedPeakPercent, 0, 100);
    }
}
