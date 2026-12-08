using Koda.Core.Audio;
using Koda.Windows.Audio;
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
    public void AudioProcessor_AppliesFirGainClampingAndMetering()
    {
        var processor = new AudioProcessor();
        Assert.InRange(AudioProcessor.DbToLinear(0.0), 0.99f, 1.01f);
        Assert.InRange(AudioProcessor.DbToLinear(6.0), 1.98f, 2.02f);

        // Constant signal passes 3-tap binomial FIR unchanged and scales linearly
        short[] samples = [1000, 1000, 1000, 1000];
        processor.Process(samples, 2.0f, out float rms, out float peak);

        Assert.All(samples, s => Assert.Equal((short)2000, s));
        Assert.True(rms > 0f);
        Assert.InRange(peak, 2000f / 32768f - 0.001f, 2000f / 32768f + 0.001f);

        // Extreme gain clamps cleanly without overflow
        processor.Reset();
        short[] loud = [20000, 20000, 20000];
        processor.Process(loud, 10.0f, out _, out float loudPeak);
        Assert.All(loud, s => Assert.Equal(short.MaxValue, s));
        Assert.InRange(loudPeak, 0.99f, 1.0f);
    }

    [Theory]
    [InlineData("CABLE Input (VB-Audio Virtual Cable)", true)]
    [InlineData("CABLE In 16ch (VB-Audio Virtual Cable)", true)]
    [InlineData("扬声器 (Realtek(R) Audio)", false)]
    [InlineData("1 - P27QBA-RA (AMD High Definition Audio Device)", false)]
    [InlineData("", false)]
    public void VbCableAudioSink_IdentifiesVirtualCablePlaybackEndpoints(string name, bool expected)
    {
        Assert.Equal(expected, VbCableAudioSink.IsVirtualCablePlaybackName(name));
    }
}
