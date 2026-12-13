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
    public void AudioProcessor_AppliesBandPassFadeInGainSoftLimiterAndRawMetering()
    {
        var processor = new AudioProcessor();
        Assert.InRange(AudioProcessor.DbToLinear(0.0), 0.99f, 1.01f);
        Assert.InRange(AudioProcessor.DbToLinear(6.0), 1.98f, 2.02f);

        // 90 Hz Butterworth HPF rejects DC offset, and 20 ms cosine fade-in eliminates sample-0 step click
        short[] dc = new short[2400]; // 150 ms at 16 kHz
        Array.Fill(dc, (short)3000);
        processor.Process(dc, 1.0f, out _, out _, out _, out _);
        Assert.Equal((short)0, dc[0]);
        Assert.True(MaxAbs(dc.AsSpan(0, 64)) < 500, $"Expected smooth mic-open fade-in, got peak {MaxAbs(dc.AsSpan(0, 64))}");
        Assert.InRange(Math.Abs((int)dc[^1]), 0, 5);

        // 1 kHz speech-band tone passes with flat unity gain after the 20 ms fade-in
        processor.Reset();
        short[] warmup1k = GenerateSine(1000.0, 2000, 512);
        processor.Process(warmup1k, 2.0f, out _, out _, out _, out _);
        short[] tone1k = GenerateSine(1000.0, 2000, 1024);
        processor.Process(tone1k, 2.0f, out float rms, out float peak, out float rawRms, out float rawPeak);
        double tailPeak1k = MaxAbs(tone1k.AsSpan(512));
        Assert.InRange(tailPeak1k, 3950, 4050);
        Assert.True(rms > 0f);
        Assert.InRange(peak, 4000f / 32768f - 0.01f, 4000f / 32768f + 0.01f);
        Assert.InRange(rawPeak, 2000f / 32768f - 0.01f, 2000f / 32768f + 0.01f);
        Assert.InRange(rawRms, (2000f / MathF.Sqrt(2f)) / 32768f - 0.005f, (2000f / MathF.Sqrt(2f)) / 32768f + 0.005f);

        // 3.5 kHz consonant band stays flat (~-0.18 dB), 4.0 kHz stays clean (~-0.81 dB)
        // Measure via steady-state RMS (phase-invariant even at fs/4 = 4 kHz where sample peaks depend on phase)
        Assert.InRange(MeasureGainDb(processor, 3500.0), -0.35, -0.05);
        Assert.InRange(MeasureGainDb(processor, 4000.0), -1.0, -0.6);

        // 4.5 kHz 4th-order Butterworth LPF strongly attenuates out-of-band BLE RF harmonic (5689 Hz: -18.1 dB) and hiss (6500 Hz: -34.6 dB)
        Assert.InRange(MeasureGainDb(processor, 5689.0), -19.0, -17.2);
        Assert.InRange(MeasureGainDb(processor, 6500.0), -36.0, -33.0);

        // Moderately hot 1 kHz signal engages soft-knee limiter smoothly instead of harsh flat clipping
        processor.Reset();
        short[] hotWarmup = GenerateSine(1000.0, 11000, 512);
        processor.Process(hotWarmup, 3.162f, out _, out _, out _, out _);
        short[] hot = GenerateSine(1000.0, 11000, 1024);
        processor.Process(hot, 3.162f, out _, out float hotPeak, out _, out float hotRawPeak);
        int hotTailMax = MaxAbs(hot.AsSpan(256));
        Assert.InRange(hotTailMax, 31500, 32760);
        Assert.InRange(hotPeak, 0.96f, 0.9999f);
        Assert.InRange(hotRawPeak, 11000f / 32768f - 0.01f, 11000f / 32768f + 0.01f);

        // Extreme gain saturates cleanly at short.MaxValue without overflow
        processor.Reset();
        short[] loud = GenerateSine(1000.0, 20000, 1024);
        processor.Process(loud, 10.0f, out _, out float loudPeak);
        Assert.Equal(short.MaxValue, MaxAbs(loud.AsSpan(512)));
        Assert.InRange(loudPeak, 0.99f, 1.0f);

        // Reset clears filter memory and restarts mic-open fade-in
        processor.Reset();
        short[] zeros = new short[512];
        processor.Process(zeros, 1.0f, out float zRms, out float zPeak);
        Assert.Equal(0f, zRms);
        Assert.Equal(0f, zPeak);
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

    [Fact]
    public void VoiceRenewalPolicy_DoesNotFalseTriggerOnLowLevel011BSpeech()
    {
        var policy = new VoiceRenewalPolicy();
        policy.Reset(0);

        // Establish realistic 0x011B post-bandpass noise floor (~0.0005..0.0012)
        for (long t = 0; t < 2_000; t += 16)
            policy.ObserveFrame(0.0008f, t);

        // Soft-to-normal raw speech on 0x011B (~0.006..0.012, below legacy 0.014 floor) must NOT trigger at 42s
        for (long t = 2_000; t <= 44_000; t += 16)
        {
            policy.ObserveFrame(0.0075f, t);
            Assert.False(policy.ShouldRenew(t, out _, out _));
        }

        // Real pause (0.0008) for >= 450 ms triggers SpeechPause cleanly
        for (long t = 44_016; t <= 44_420; t += 16)
        {
            policy.ObserveFrame(0.0008f, t);
            Assert.False(policy.ShouldRenew(t, out _, out _));
        }
        policy.ObserveFrame(0.0008f, 44_500);
        Assert.True(policy.ShouldRenew(44_500, out var reason, out long pauseMs));
        Assert.Equal(RenewalTriggerReason.SpeechPause, reason);
        Assert.True(pauseMs >= 450);
    }

    [Fact]
    public void AudioLeadInGate_HoldsUntilCaptureListenerActiveAndReleasesOnce()
    {
        var gate = new AudioLeadInGate(minPreRollBytes: 1024, maxWaitMs: 1500);
        gate.Reset(1_000, holdForListener: true, listenerAlreadyActive: false);

        Assert.True(gate.IsWaitingForListener);
        Assert.False(gate.IsReleased);

        gate.NotifyAudioBuffered(1_050);
        Assert.False(gate.ShouldAllowPlayback(2048, 1_200, out var r1, out _));
        Assert.Equal(LeadInReleaseReason.None, r1);

        gate.SetCaptureListenerActive(true);
        Assert.False(gate.IsWaitingForListener);
        Assert.True(gate.SawCaptureListener);

        // Still respects minimum pre-roll before releasing
        Assert.False(gate.ShouldAllowPlayback(512, 1_250, out _, out _));

        // Releases once minimum pre-roll is met and reports elapsed wait from first buffered audio
        Assert.True(gate.ShouldAllowPlayback(2048, 1_300, out var r2, out long waited));
        Assert.Equal(LeadInReleaseReason.CaptureListenerActive, r2);
        Assert.Equal(250, waited);

        // Subsequent reads stay allowed and only report the transition once
        Assert.True(gate.ShouldAllowPlayback(2048, 1_320, out var r3, out _));
        Assert.Equal(LeadInReleaseReason.None, r3);
    }

    [Fact]
    public void AudioLeadInGate_ReleasesImmediatelyWhenListenerAlreadyActiveOrHoldDisabled()
    {
        var gate = new AudioLeadInGate(minPreRollBytes: 1024, maxWaitMs: 1500);

        // Already-active listener (e.g. always-listening capture app) releases at minPreRoll with zero wait
        gate.Reset(2_000, holdForListener: true, listenerAlreadyActive: true);
        Assert.False(gate.IsWaitingForListener);
        gate.NotifyAudioBuffered(2_010);
        Assert.True(gate.ShouldAllowPlayback(1024, 2_010, out var r1, out long w1));
        Assert.Equal(LeadInReleaseReason.CaptureListenerActive, r1);
        Assert.Equal(0, w1);

        // Disabling hold mid-wait (CABLE Output probe unavailable) falls back cleanly to PreRollReady
        gate.Reset(3_000, holdForListener: true, listenerAlreadyActive: false);
        gate.NotifyAudioBuffered(3_020);
        Assert.False(gate.ShouldAllowPlayback(2048, 3_050, out _, out _));
        gate.DisableListenerHold();
        Assert.False(gate.IsWaitingForListener);
        Assert.True(gate.ShouldAllowPlayback(2048, 3_060, out var r2, out _));
        Assert.Equal(LeadInReleaseReason.PreRollReady, r2);

        // Non-listener mode releases purely on minPreRoll
        gate.Reset(4_000, holdForListener: false);
        Assert.False(gate.ShouldAllowPlayback(512, 4_010, out _, out _));
        Assert.True(gate.ShouldAllowPlayback(1024, 4_020, out var r3, out _));
        Assert.Equal(LeadInReleaseReason.PreRollReady, r3);
    }

    [Fact]
    public void AudioLeadInGate_AutoReleasesOnWaitTimeoutAndSupportsManualRelease()
    {
        var gate = new AudioLeadInGate(minPreRollBytes: 1024, maxWaitMs: 1500);
        gate.Reset(0, holdForListener: true, listenerAlreadyActive: false);

        // Wait deadline must not start before the first buffered audio frame arrives
        Assert.False(gate.ShouldAllowPlayback(0, 2_000, out _, out _));

        gate.NotifyAudioBuffered(2_000);
        Assert.False(gate.ShouldAllowPlayback(4096, 3_499, out var rBefore, out _));
        Assert.Equal(LeadInReleaseReason.None, rBefore);

        Assert.True(gate.ShouldAllowPlayback(4096, 3_500, out var rTimeout, out long waited));
        Assert.Equal(LeadInReleaseReason.WaitTimeout, rTimeout);
        Assert.Equal(1500, waited);

        // Manual release during DrainAsync opens the gate immediately
        gate.Reset(5_000, holdForListener: true, listenerAlreadyActive: false);
        gate.NotifyAudioBuffered(5_050);
        gate.Release(5_200);
        Assert.True(gate.IsReleased);
        Assert.Equal(LeadInReleaseReason.Manual, gate.ReleaseReason);
        Assert.Equal(150, gate.WaitedMs);
        Assert.True(gate.ShouldAllowPlayback(256, 5_210, out var rManual, out _));
        Assert.Equal(LeadInReleaseReason.None, rManual);
    }

    private static short[] GenerateSine(double freqHz, double amplitude, int count)
    {
        var samples = new short[count];
        for (int i = 0; i < count; i++)
            samples[i] = (short)Math.Round(amplitude * Math.Sin(2.0 * Math.PI * freqHz * i / 16_000.0));
        return samples;
    }

    private static double MeasureGainDb(AudioProcessor processor, double freqHz)
    {
        processor.Reset();
        short[] input = GenerateSine(freqHz, 4000, 1536);
        double inRms = Rms(input.AsSpan(512));
        processor.Process(input, 1.0f, out _, out _, out _, out _);
        double outRms = Rms(input.AsSpan(512));
        return 20.0 * Math.Log10(outRms / inRms);
    }

    private static double Rms(ReadOnlySpan<short> samples)
    {
        double sumSq = 0;
        foreach (short s in samples)
            sumSq += (double)s * s;
        return Math.Sqrt(sumSq / samples.Length);
    }

    private static int MaxAbs(ReadOnlySpan<short> samples)
    {
        int max = 0;
        foreach (short s in samples)
            max = Math.Max(max, Math.Abs((int)s));
        return max;
    }
}
