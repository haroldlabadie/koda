using Koda.Core.Protocol;
using Xunit;

namespace Koda.Tests;

public sealed class ProtocolTests
{
    [Theory]
    [InlineData(new byte[] { 0x0F }, G9N9NButton.Netflix, true)]
    [InlineData(new byte[] { 0x0E }, G9N9NButton.YouTube, true)]
    [InlineData(new byte[] { 0x00 }, G9N9NButton.None, false)]
    [InlineData(new byte[] { 0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }, G9N9NButton.Assistant, true)]
    [InlineData(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }, G9N9NButton.None, false)]
    [InlineData(new byte[] { 0x78, 0x00 }, G9N9NButton.Netflix, true)]
    [InlineData(new byte[] { 0x24, 0x02 }, G9N9NButton.Back, true)]
    [InlineData(new byte[] { 0x00, 0x00 }, G9N9NButton.None, false)]
    [InlineData(new byte[] { 0x02, 0x23, 0x02 }, G9N9NButton.Home, true)]
    [InlineData(new byte[] { 0x02, 0x00, 0x00 }, G9N9NButton.None, false)]
    [InlineData(new byte[] { 0x01, 0x07, 0x00 }, G9N9NButton.Ok, true)]
    [InlineData(new byte[] { 0x00, 0x00, 0x00 }, G9N9NButton.None, false)]
    public void G9N9NProtocol_ParsesValidReports(byte[] payload, G9N9NButton expectedButton, bool expectedDown)
    {
        bool parsed = G9N9NProtocol.TryParseReport(payload, out var button, out bool isDown);

        Assert.True(parsed);
        Assert.Equal(expectedButton, button);
        Assert.Equal(expectedDown, isDown);
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x00, 0x02 })] // ATVV AudioStop must not be misread as indexed key
    [InlineData(new byte[] { 0x0A, 0x00, 0x00, 0x01, 0x12, 0x34, 0x05 })] // ATVV AudioSync
    [InlineData(new byte[] { 0x03, 0x01, 0x02 })] // Mouse/pointer Report ID 3
    public void G9N9NProtocol_RejectsNonButtonPayloads(byte[] payload)
    {
        Assert.False(G9N9NProtocol.TryParseReport(payload, out _, out _));
    }

    [Fact]
    public void AtvvProtocol_ParsesV1CapabilitiesAndSync()
    {
        byte[] capPacket = [0x0B, 0x01, 0x00, 0x03, 0x03, 0x00, 0x78];
        var caps = AtvvProtocol.ParseCapabilities(capPacket);

        Assert.NotNull(caps);
        Assert.Equal((ushort)0x0100, caps!.Version);
        Assert.Equal(120, caps.FrameSize);
        Assert.Equal(AtvvProtocol.CodecAdpcm16k, caps.SelectedCodec);
        Assert.Equal(16000, caps.SampleRate);

        byte[] startPacket = [0x04, 0x03, 0x02, 0x07];
        Assert.True(AtvvProtocol.ParseAudioStart(startPacket, out byte interaction, out byte codec, out byte sessionId));
        Assert.Equal((byte)0x03, interaction);
        Assert.Equal((byte)0x02, codec);
        Assert.Equal((byte)0x07, sessionId);

        byte[] syncPacket = [0x0A, 0x00, 0x00, 0x04, 0xFE, 0xDC, 0x1A];
        Assert.True(AtvvProtocol.ParseAudioSync(syncPacket, out short predictor, out byte stepIndex, out ushort frameNumber));
        Assert.Equal((ushort)4, frameNumber);
        Assert.Equal(unchecked((short)0xFEDC), predictor);
        Assert.Equal((byte)0x1A, stepIndex);
    }

    [Fact]
    public void AtvvFrameAccumulator_AlignsSyncAndResyncsAfterPacketLoss()
    {
        var acc = new AtvvFrameAccumulator();
        var frames = new List<byte[]>();

        acc.Synchronize(1234, 12, 1);
        acc.Append(new byte[40], 40, f => frames.Add(f.ToArray()));
        Assert.Single(frames);
        Assert.False(acc.TryConsumeSyncForNextFrame(out _, out _)); // delta was 1 -> consumed on next frame

        Assert.True(acc.TryConsumeSyncForNextFrame(out short pred, out byte step));
        Assert.Equal((short)1234, pred);
        Assert.Equal((byte)12, step);

        acc.NotifyPacketLoss();
        Assert.True(acc.IsAwaitingResync);
        acc.Append(new byte[40], 40, f => frames.Add(f.ToArray()));
        Assert.Single(frames); // dropped while awaiting resync

        acc.Synchronize(-500, 20, 9);
        Assert.False(acc.IsAwaitingResync);
        Assert.True(acc.TryConsumeSyncForNextFrame(out pred, out step));
        Assert.Equal((short)-500, pred);
        Assert.Equal((byte)20, step);

        acc.Append(new byte[25], 40, f => frames.Add(f.ToArray()));
        acc.Flush(40, f => frames.Add(f.ToArray()));
        Assert.Equal(2, frames.Count);
        Assert.Equal(25, frames[1].Length);
    }

    [Fact]
    public void NativeSmartToggleState_HandlesShortTapHoldAnd011BDelayedTap()
    {
        var state = new NativeSmartToggleState();

        // Short tap (< 700 ms) reopens into HandsFree
        state.BeginPhysicalPress(1000);
        Assert.True(state.TryBeginReopenOnStop(isRemoteStop: true, localCloseRequested: false, nowMs: 1300, is011BFirmware: true, out ulong gen));
        Assert.True(state.IsAwaitingReopen);
        Assert.True(state.IsCurrentGeneration(gen));
        Assert.True(state.TryEnterHandsFree());
        Assert.True(state.IsHandsFree);

        // Second press (interaction 0x03) triggers stop
        Assert.True(state.ShouldStopOnIncomingAudioStart(0x03, activeSessionId: 1, incomingSessionId: 1));
        Assert.True(state.TryEnterClosing());
        Assert.True(state.IsClosing);
        state.Reset();

        // Long hold (>= 700 ms with audio) stays hold-to-talk (no reopen)
        state.BeginPhysicalPress(2000);
        state.RecordAudioPacket();
        Assert.False(state.TryBeginReopenOnStop(isRemoteStop: true, localCloseRequested: false, nowMs: 3200, is011BFirmware: true, out _));
        state.Reset();

        // 0x011B delayed-tap compensation (1000..1500 ms with NO audio received)
        state.BeginPhysicalPress(4000);
        Assert.True(state.TryBeginReopenOnStop(isRemoteStop: true, localCloseRequested: false, nowMs: 5250, is011BFirmware: true, out ulong reopenGen));
        Assert.True(state.IsAwaitingReopen);
        Assert.False(state.TryEnterHandsFree(reopenGen + 1));
        Assert.True(state.IsAwaitingReopen);
        Assert.True(state.TryEnterHandsFree(reopenGen));
        Assert.True(state.IsHandsFree);
        Assert.False(state.IsCurrentGeneration(reopenGen));
    }

    [Fact]
    public void AtvvProtocol_RejectsTruncatedAudioStartAndBoundsAccumulatorBuffer()
    {
        // 1-byte AudioStart is valid legacy header; 2-byte truncated header must be rejected
        Assert.True(AtvvProtocol.ParseAudioStart([0x04], out byte i1, out byte c1, out byte s1));
        Assert.Equal(0, i1);
        Assert.Equal(AtvvProtocol.CodecAdpcm16k, c1);
        Assert.Equal(0, s1);
        Assert.False(AtvvProtocol.ParseAudioStart([0x04, 0x03], out _, out _, out _));

        // Oversized chunk triggers packet loss resync rather than unbounded growth
        var acc = new AtvvFrameAccumulator();
        int emitted = 0;
        acc.Append(new byte[AtvvFrameAccumulator.MaxBufferBytes + 1], 120, _ => emitted++);
        Assert.True(acc.IsAwaitingResync);
        Assert.Equal(0, acc.PendingCount);
        Assert.Equal(0, emitted);
    }

    [Fact]
    public void AtvvProtocol_BuildsMicOpenForV1ModesAndLegacy()
    {
        Assert.Equal([0x0C, 0x00], AtvvProtocol.BuildMicOpen(0x0100, AtvvProtocol.CodecAdpcm16k));
        Assert.Equal([0x0C, 0x01], AtvvProtocol.BuildMicOpen(0x0100, AtvvProtocol.CodecAdpcm16k, AtvvProtocol.MicOpenModeCapture));
        Assert.Equal([0x0C, 0x00, AtvvProtocol.CodecAdpcm16k], AtvvProtocol.BuildMicOpen(0x0004, AtvvProtocol.CodecAdpcm16k, AtvvProtocol.MicOpenModeCapture));
    }

    [Fact]
    public void AtvvStreamGuard_SuppressesTrailingStartSearchAndTracksDeferredClose()
    {
        var guard = new AtvvStreamGuard();

        // Trailing START_SEARCH after remote-initiated AUDIO_START is consumed once within 1000 ms
        guard.MarkRemoteAudioStart(1_000);
        Assert.True(guard.ShouldIgnoreStartSearch(1_500));
        Assert.False(guard.ShouldIgnoreStartSearch(1_550));

        // Expired window does not suppress later genuine START_SEARCH
        guard.MarkRemoteAudioStart(2_000);
        Assert.False(guard.ShouldIgnoreStartSearch(3_001));

        // Explicit clear cancels suppression immediately
        guard.MarkRemoteAudioStart(4_000);
        guard.ClearSearchFollow();
        Assert.False(guard.ShouldIgnoreStartSearch(4_100));

        // Deferred close-on-stop returns the exact session ID once
        guard.DeferCloseOnStop(0x07);
        Assert.True(guard.TryTakePendingCloseOnStop(out byte pendingSid));
        Assert.Equal((byte)0x07, pendingSid);
        Assert.False(guard.TryTakePendingCloseOnStop(out _));

        guard.DeferCloseOnStop(0x02);
        guard.Reset();
        Assert.False(guard.TryTakePendingCloseOnStop(out _));
    }

    [Fact]
    public void AtvvStreamGuard_GuardsLateAudioStartAndSelectsFirmwareReopenModes()
    {
        var guard = new AtvvStreamGuard();

        guard.MarkCancelledOpen(5_000);
        Assert.True(guard.ShouldCloseLateAudioStart(6_400));
        Assert.False(guard.ShouldCloseLateAudioStart(6_450));

        guard.MarkCancelledOpen(7_000);
        Assert.False(guard.ShouldCloseLateAudioStart(8_600));

        guard.MarkCancelledOpen(9_000);
        guard.ClearCancelledOpen();
        Assert.False(guard.ShouldCloseLateAudioStart(9_100));

        Assert.Equal([AtvvProtocol.MicOpenModeOnRequest], AtvvStreamGuard.GetReopenModes(is011BFirmware: true));
        Assert.Equal(
            [AtvvProtocol.MicOpenModeOnRequest, AtvvProtocol.MicOpenModeCapture, AtvvProtocol.MicOpenModeOnRequest],
            AtvvStreamGuard.GetReopenModes(is011BFirmware: false));
    }
}
