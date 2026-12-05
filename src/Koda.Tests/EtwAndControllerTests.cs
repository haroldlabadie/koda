using System.Buffers.Binary;
using System.IO;
using System.Windows.Threading;
using Koda.App.Services;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Core.Protocol;
using Koda.Windows.Input;
using Xunit;

namespace Koda.Tests;

public sealed class EtwAndControllerTests
{
    private static byte[] BuildAclAttPacket(ushort connHandle, byte[] attPayload)
    {
        byte[] packet = new byte[8 + attPayload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), connHandle);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), (ushort)(attPayload.Length + 4));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), (ushort)attPayload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6, 2), 0x0004); // ATT CID
        attPayload.CopyTo(packet, 8);
        return packet;
    }

    private static byte[] BuildRedactedNotification(ushort connHandle, ushort attrHandle, int omittedReportLen)
    {
        int l2Len = 3 + omittedReportLen;
        byte[] packet = new byte[11]; // 8-byte ACL/L2CAP + 3-byte ATT notification header, report bytes truncated
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), connHandle);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), (ushort)(l2Len + 4));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), (ushort)l2Len);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6, 2), 0x0004);
        packet[8] = 0x1B;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9, 2), attrHandle);
        return packet;
    }

    [Fact]
    public void EtwReceiver_BindsViaProbeEmitsButtonEdgesAndDetectsRedaction()
    {
        using var receiver = new G9N9NEtwReceiver();
        var marker = Guid.NewGuid();
        const ulong remoteAddr = 0xAABBCCDDEEFFUL;
        const ushort aclConn = 0x0041;

        var boundAddresses = new List<ulong>();
        var edges = new List<(G9N9NButton Button, bool Down)>();
        var redacted = new List<ulong>();
        var disconnected = new List<ulong>();

        receiver.SourceBound += a => boundAddresses.Add(a);
        receiver.ButtonEvent += (_, btn, down) => edges.Add((btn, down));
        receiver.RedactedPacketDetected += a => redacted.Add(a);
        receiver.DeviceDisconnected += a => disconnected.Add(a);

        receiver.ConfigureTarget(remoteAddr, marker, new EtwFilterHints(0x0020, 0x0050, []));
        receiver.BeginProbe(1);

        // Outgoing ATT FindByTypeValue probe (128-bit UUID in BLE little-endian wire order)
        byte[] probeAtt = new byte[23];
        probeAtt[0] = 0x06;
        probeAtt[1] = 0x01; probeAtt[2] = 0x00;
        probeAtt[3] = 0xFF; probeAtt[4] = 0xFF;
        probeAtt[5] = 0x00; probeAtt[6] = 0x28;
        var uuidSpan = probeAtt.AsSpan(7);
        marker.TryWriteBytes(uuidSpan, bigEndian: true, out _);
        uuidSpan.Reverse();
        receiver.ProcessPacket(4, BuildAclAttPacket(aclConn, probeAtt));

        // Incoming ATT Error Response (Attribute Not Found for opcode 0x06) completes bind
        receiver.ProcessPacket(3, BuildAclAttPacket(aclConn, [0x01, 0x06, 0x01, 0x00, 0x0A]));
        receiver.EndProbe(1);

        Assert.Equal([remoteAddr], boundAddresses);
        Assert.True(receiver.IsBound);

        // Netflix press & release on attr 0x0029
        receiver.ProcessPacket(3, BuildAclAttPacket(aclConn, [0x1B, 0x29, 0x00, 0x78, 0x00]));
        receiver.ProcessPacket(3, BuildAclAttPacket(aclConn, [0x1B, 0x29, 0x00, 0x00, 0x00]));
        Assert.Equal([(G9N9NButton.Netflix, true), (G9N9NButton.Netflix, false)], edges);

        // Redacted 2-byte notification raises RedactedPacketDetected
        receiver.ProcessPacket(3, BuildRedactedNotification(aclConn, 0x0029, omittedReportLen: 2));
        Assert.Equal([remoteAddr], redacted);

        // HCI Disconnection Complete unbinds and notifies
        receiver.ProcessPacket(2, [0x05, 0x04, 0x00, 0x41, 0x00, 0x13]);
        Assert.Equal([remoteAddr], disconnected);
        Assert.False(receiver.IsBound);
    }

    [Fact]
    public void KodaController_FastSmartVoicePathHandlesTapAndSecondPressStop()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-ctrl-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();

            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher);

            // Non-SmartVoice button returns false from fast path
            Assert.False(controller.TryHandleFastSmartVoice(G9N9NButton.Back, true));

            // Netflix (default pure SmartVoice): first down starts voice
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, true));
            Assert.Equal(1, link.StartCalls);
            Assert.Equal(VoicePhase.Streaming, link.Phase);

            // Quick release keeps hands-free running
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, false));
            Assert.Equal(0, link.StopCalls);

            // Second down stops hands-free
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, true));
            Assert.Equal(1, link.StopCalls);
            Assert.Equal(VoicePhase.Idle, link.Phase);

            // Release after stop press does not re-trigger start
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, false));
            Assert.Equal(1, link.StartCalls);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NativeSmartToggleState_RespectsCustomHoldThreshold()
    {
        var state = new NativeSmartToggleState();

        // With 750ms threshold, releasing at 620ms still counts as a short tap (hands-free reopen)
        state.BeginPhysicalPress(1000);
        Assert.True(state.TryBeginReopenOnStop(isRemoteStop: true, localCloseRequested: false, nowMs: 1620, is011BFirmware: true, out _, holdThresholdMs: 750));
        Assert.True(state.TryEnterHandsFree());
        Assert.True(state.IsHandsFree);

        // With 400ms threshold, releasing at 460ms counts as hold-to-talk (stops immediately)
        state.Reset();
        state.BeginPhysicalPress(2000);
        Assert.False(state.TryBeginReopenOnStop(isRemoteStop: true, localCloseRequested: false, nowMs: 2460, is011BFirmware: true, out _, holdThresholdMs: 400));
        Assert.False(state.IsHandsFree);
    }

    private sealed class FakeAudioSink : IAudioSink
    {
        public bool IsPlaying => false;
        public bool Prepare() => true;
        public bool Start(bool preservePreparedBuffer = false) => true;
        public void WriteSamples(ReadOnlySpan<short> samples) { }
        public Task DrainAsync(int maxTimeoutMs = 200, CancellationToken ct = default) => Task.CompletedTask;
        public void Stop() { }
        public AudioHealthState ProbeHealth(out string detail) { detail = "ok"; return AudioHealthState.Ready; }
        public void Dispose() { }
    }

    private sealed class FakeKeyInjector : IKeyInjector
    {
        public bool WarmUp() => true;
        public bool SendClick(string shortcut) => true;
        public bool SendDown(string shortcut) => true;
        public bool Release() => true;
        public void Dispose() { }
    }

    private sealed class FakeLink : IG9N9NLink
    {
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool IsConnected => true;
        public bool IsReady => true;
        public ConnectionState ConnectionState => ConnectionState.Connected;
        public string ConnectionDetail => "Chromecast Remote";
        public VoicePhase Phase { get; private set; } = VoicePhase.Idle;
        public ulong ConnectedAddress => 0x112233445566UL;
        public string ConnectedName => "Chromecast Remote";
        public ushort? ProductVersion => 0x011B;
        public string? FirmwareRevision => "26.6";
        public string? Manufacturer => "Google";
        public int BatteryPercent => 90;
        public EtwFilterHints EtwHints => new(0x0020, 0x0050, []);
        public NativeVoiceMode NativeVoiceMode { get; set; } = NativeVoiceMode.SmartToggle;
        public int NativeHoldThresholdMs { get; set; } = 550;
        public float LinearGain { get; set; } = 3.16f;
        public int AutoStopMinutes { get; set; } = 5;
        public bool AutoRecoverSilentStream { get; set; } = true;

        public event Action<bool, string>? ConnectionChanged;
        public event Action<VoicePhase>? PhaseChanged;
        public event Action<float>? AudioLevelChanged;
        public event Action? VoiceStarted;
        public event Action<VoiceSessionTelemetry?>? VoiceEnded;
        public event Action<string>? DiagnosticNotice;
        public event Action? DeviceInfoUpdated;

        public Task<IReadOnlyList<DiscoveredRemote>> FindPairedRemotesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredRemote>>([]);
        public Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task ProbeGattMarkerAsync(Guid marker, CancellationToken ct = default) => Task.CompletedTask;

        public Task<bool> StartVoiceAsync(string triggerSource = "Host")
        {
            StartCalls++;
            Phase = VoicePhase.Streaming;
            PhaseChanged?.Invoke(Phase);
            VoiceStarted?.Invoke();
            return Task.FromResult(true);
        }

        public Task<bool> StopVoiceAsync(bool skipRemoteCloseWait = false)
        {
            StopCalls++;
            Phase = VoicePhase.Idle;
            PhaseChanged?.Invoke(Phase);
            VoiceEnded?.Invoke(null);
            return Task.FromResult(true);
        }

        public void Dispose()
        {
            _ = ConnectionChanged;
            _ = AudioLevelChanged;
            _ = DiagnosticNotice;
            _ = DeviceInfoUpdated;
        }
    }
}
