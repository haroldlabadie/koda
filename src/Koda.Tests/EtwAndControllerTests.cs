using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Koda.App.Services;
using Koda.Core.Config;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Core.Localization;
using Koda.Core.Protocol;
using Koda.Windows.Audio;
using Koda.Windows.Bluetooth;
using Koda.Windows.Input;
using Xunit;
using Xunit.Abstractions;

namespace Koda.Tests;

[Collection("Localization")]
public sealed class EtwAndControllerTests(ITestOutputHelper output)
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

    [Fact]
    public async Task KodaController_DictationSync_NormalStartAndStopSendsTwoClicks()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var monitor = new FakeDictationMonitor(new DictationCaptureSnapshot(true, false, false, false, true));

            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher, monitor,
                dictationSyncPollMs: 30, dictationInactiveStopMs: 120, dictationStopGraceMs: 100);

            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(1, injector.ClickCount);

            monitor.Current = new DictationCaptureSnapshot(true, true, true, true, true);
            await Task.Delay(70);

            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(2, injector.ClickCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KodaController_DictationSync_AlreadyActiveEngineSkipsStartClick()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var monitor = new FakeDictationMonitor(new DictationCaptureSnapshot(true, true, true, true, true));

            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher, monitor,
                dictationSyncPollMs: 30, dictationInactiveStopMs: 120, dictationStopGraceMs: 100);

            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(0, injector.ClickCount);

            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(1, injector.ClickCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KodaController_DictationSync_ExternalCloseAutoStopsWithoutResendingToggle()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var monitor = new FakeDictationMonitor(new DictationCaptureSnapshot(true, false, false, false, true));

            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher, monitor,
                dictationSyncPollMs: 25, dictationInactiveStopMs: 80, dictationStopGraceMs: 100);

            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(1, injector.ClickCount);

            // Dictation engine opens and begins capturing
            monitor.Current = new DictationCaptureSnapshot(true, true, true, true, true);
            await Task.Delay(70);
            Assert.Equal(VoicePhase.Streaming, link.Phase);

            // Dictation engine closes itself (e.g. Enter / Esc / silence timeout)
            monitor.Current = new DictationCaptureSnapshot(true, false, false, false, true);

            long deadline = Environment.TickCount64 + 1500;
            while (link.Phase != VoicePhase.Idle && Environment.TickCount64 < deadline)
                await Task.Delay(20);

            await controller.WaitForDictationQueueAsync();
            Assert.Equal(VoicePhase.Idle, link.Phase);
            Assert.Equal(1, link.StopCalls);
            Assert.Equal(1, injector.ClickCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KodaController_DictationSync_EngineNeverOpenedSkipsStopClickAfterGracePeriod()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var monitor = new FakeDictationMonitor(new DictationCaptureSnapshot(true, false, false, false, true));

            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher, monitor,
                dictationSyncPollMs: 25, dictationInactiveStopMs: 80, dictationStopGraceMs: 60);

            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(1, injector.ClickCount);

            await Task.Delay(100);
            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();

            Assert.Equal(1, injector.ClickCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KodaController_DictationSync_FastCancelBeforeGraceStillSendsStopClick()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var monitor = new FakeDictationMonitor(new DictationCaptureSnapshot(true, false, false, false, true));

            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher, monitor,
                dictationSyncPollMs: 50, dictationInactiveStopMs: 200, dictationStopGraceMs: 2000);

            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();

            Assert.Equal(2, injector.ClickCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WasapiDictationMonitor_MatchesKnownEnginesAndVbCableName()
    {
        Assert.True(WasapiDictationMonitor.MatchesEngineText(DictationEngine.WeChatInput, @"\Device\HarddiskVolume3\Program Files\Tencent\WeType\2.0.0.1066\wetype_update.exe"));
        Assert.True(WasapiDictationMonitor.MatchesEngineText(DictationEngine.DoubaoInput, "DoubaoIME"));
        Assert.True(WasapiDictationMonitor.MatchesEngineText(DictationEngine.WindowsDictation, "TextInputHost.exe"));
        Assert.False(WasapiDictationMonitor.MatchesEngineText(DictationEngine.WeChatInput, "chrome.exe"));
        Assert.False(WasapiDictationMonitor.MatchesEngineText(DictationEngine.Custom, "wetype_update.exe"));

        Assert.True(WasapiDictationMonitor.IsVbCableCaptureDevice("CABLE Output (VB-Audio Virtual Cable)"));
        Assert.False(WasapiDictationMonitor.IsVbCableCaptureDevice("麦克风阵列 (Realtek(R) Audio)"));
    }

    [Fact]
    public void WasapiDictationMonitor_LiveProbeSucceedsWithoutThrowing()
    {
        var monitor = new WasapiDictationMonitor();
        var wechat = monitor.Probe(DictationEngine.WeChatInput);
        var custom = monitor.Probe(DictationEngine.Custom);
        output.WriteLine($"Live WeChatInput probe: {wechat}");
        Assert.False(custom.Supported);
    }

    [Fact]
    public async Task KodaController_RaisesUipiNoticeWhenKodaForegroundDuringWeChatDictation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-uipi-" + Guid.NewGuid().ToString("N"));
        var previousLanguage = KodaStrings.CurrentLanguage;
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var monitor = new FakeDictationMonitor(new DictationCaptureSnapshot(true, false, false, false, true));
            bool kodaFg = true;
            var notices = new List<string>();

            using var controller = new KodaController(
                store, sink, link, etw, injector, Dispatcher.CurrentDispatcher, monitor,
                dictationSyncPollMs: 40, dictationInactiveStopMs: 120, dictationStopGraceMs: 60,
                isOwnProcessForeground: () => kodaFg);
            controller.NoticeRaised += msg => notices.Add(msg);

            KodaStrings.Apply(AppLanguage.ZhCn);
            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.Contains(notices, n => n.Contains("微信输入法") && n.Contains("安全隔离"));

            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();

            notices.Clear();
            KodaStrings.Apply(AppLanguage.EnUs);
            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.Contains(notices, n => n.Contains("WeChat Input") && n.Contains("UIPI"));

            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();

            notices.Clear();
            kodaFg = false;
            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.DoesNotContain(notices, n => n.Contains("UIPI") || n.Contains("安全隔离"));

            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();
        }
        finally
        {
            KodaStrings.Apply(previousLanguage);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BleConnectionWatcher_ParsesAepPropertiesAndMacAddresses()
    {
        Assert.True(Koda.Windows.Bluetooth.BleConnectionWatcher.TryParseMacAddress("39:91:F5:55:60:26", out ulong mac1));
        Assert.Equal(0x3991F5556026UL, mac1);
        Assert.True(Koda.Windows.Bluetooth.BleConnectionWatcher.TryParseMacAddress("39-91-f5-55-60-26", out ulong mac2));
        Assert.Equal(0x3991F5556026UL, mac2);
        Assert.False(Koda.Windows.Bluetooth.BleConnectionWatcher.TryParseMacAddress("00:00:00:00:00:00", out _));
        Assert.False(Koda.Windows.Bluetooth.BleConnectionWatcher.TryParseMacAddress("not-a-mac", out _));

        var propsConnected = new Dictionary<string, object>
        {
            [Koda.Windows.Bluetooth.BleConnectionWatcher.AepIsConnectedKey] = true,
            [Koda.Windows.Bluetooth.BleConnectionWatcher.AepDeviceAddressKey] = "39:91:f5:55:60:26"
        };
        Assert.True(Koda.Windows.Bluetooth.BleConnectionWatcher.TryParseIsConnected(propsConnected, out bool isConn) && isConn);
        Assert.True(Koda.Windows.Bluetooth.BleConnectionWatcher.TryParseBluetoothAddress("BluetoothLE#BluetoothLE00:11:22:33:44:55-aa:bb:cc:dd:ee:ff", propsConnected, out ulong fromProp));
        Assert.Equal(0x3991F5556026UL, fromProp);

        Assert.True(Koda.Windows.Bluetooth.BleConnectionWatcher.TryParseBluetoothAddress(
            "BluetoothLE#BluetoothLE00:11:22:33:44:55-39:91:f5:55:60:26", null, out ulong fromId));
        Assert.Equal(0x3991F5556026UL, fromId);
    }

    [Fact]
    public async Task G9N9NBluetoothLink_StopVoiceExitsDrainingEvenWhenAudioSinkHangs()
    {
        using var unblock = new ManualResetEventSlim(false);
        var sink = new HangingAudioSink(unblock);
        using var link = new G9N9NBluetoothLink(sink);

        bool ended = false;
        link.VoiceEnded += _ => ended = true;
        link.SetStreamingStateForTest("Remote");

        try
        {
            var sw = Stopwatch.StartNew();
            bool stopped = await link.StopVoiceAsync(skipRemoteCloseWait: true);
            sw.Stop();

            Assert.True(stopped);
            Assert.Equal(VoicePhase.Idle, link.Phase);
            Assert.True(ended);
            Assert.True(sw.ElapsedMilliseconds < 3000, $"StopVoiceAsync took too long: {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            unblock.Set();
        }
    }

    [Fact]
    public async Task G9N9NBluetoothLink_StopVoiceExitsDrainingWhenAudioSinkThrows()
    {
        var sink = new ThrowingAudioSink();
        using var link = new G9N9NBluetoothLink(sink);

        bool ended = false;
        link.VoiceEnded += _ => ended = true;
        link.SetStreamingStateForTest("Remote");

        bool stopped = await link.StopVoiceAsync(skipRemoteCloseWait: true);

        Assert.True(stopped);
        Assert.Equal(VoicePhase.Idle, link.Phase);
        Assert.True(ended);
    }

    [Fact]
    public async Task G9N9NBluetoothLink_DisconnectExitsEvenWhenAudioSinkStopHangs()
    {
        using var unblock = new ManualResetEventSlim(false);
        var sink = new HangingAudioSink(unblock);
        using var link = new G9N9NBluetoothLink(sink);
        link.SetStreamingStateForTest("Remote");

        try
        {
            var sw = Stopwatch.StartNew();
            await link.DisconnectAsync();
            sw.Stop();

            Assert.Equal(VoicePhase.Idle, link.Phase);
            Assert.False(link.IsReady);
            Assert.True(sw.ElapsedMilliseconds < 2500, $"DisconnectAsync took too long: {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            unblock.Set();
        }
    }

    [Fact]
    public async Task KodaController_ReconnectNowHopsOffCallerThreadImmediately()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-reconn-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            store.Update(cfg => cfg.Remote = new RemoteRecord { BluetoothAddress = 0x112233445566UL, Name = "Chromecast Remote" });
            var sink = new FakeAudioSink();
            var link = new BlockingConnectLink(syncDelayMs: 250);
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher);

            var sw = Stopwatch.StartNew();
            Task reconnectTask = controller.ReconnectNowAsync();
            Task duplicateTask = controller.ReconnectNowAsync();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 100, $"ReconnectNowAsync blocked caller thread for {sw.ElapsedMilliseconds}ms");
            await Task.WhenAll(reconnectTask, duplicateTask);
            Assert.Equal(1, link.ConnectCalls);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void VoiceKeyGuard_EnforcesTokensModifiersHoldReleaseAndTimeouts()
    {
        bool voiceActive = true;
        using var guard = new VoiceKeyGuard(() => voiceActive);
        long now = Environment.TickCount64;

        // Without an F5 shortcut hold, non-injected F5 is blocked during voice while injected passes
        Assert.True(guard.ShouldBlockF5(isUp: false, isInjected: false, now));
        Assert.False(guard.ShouldBlockF5(isUp: false, isInjected: true, now));

        // ClickToToggle Ctrl+F5 requires Ctrl down, grants exactly 1 down + 1 up token
        guard.BeginShortcutHold("Ctrl+F5", isHoldToTalk: false);
        Assert.True(guard.ShouldBlockF5(isUp: false, isInjected: false, now, _ => false)); // missing Ctrl
        Assert.False(guard.ShouldBlockF5(isUp: false, isInjected: false, now, vk => vk == Win32InputSender.VK_LCONTROL)); // consumes down token
        Assert.True(guard.ShouldBlockF5(isUp: false, isInjected: false, now, vk => vk == Win32InputSender.VK_LCONTROL)); // 2nd down (bleed) blocked
        Assert.False(guard.ShouldBlockF5(isUp: true, isInjected: false, now)); // consumes up token
        Assert.True(guard.ShouldBlockF5(isUp: true, isInjected: false, now)); // 2nd up blocked

        // HoldToTalk F5 allows 1 down, blocks premature up until PrepareHoldRelease() is called
        guard.BeginShortcutHold("F5", isHoldToTalk: true);
        Assert.False(guard.ShouldBlockF5(isUp: false, isInjected: false, now));
        Assert.True(guard.ShouldBlockF5(isUp: true, isInjected: false, now));
        guard.PrepareHoldRelease();
        Assert.False(guard.ShouldBlockF5(isUp: true, isInjected: false, now));
        Assert.True(guard.ShouldBlockF5(isUp: true, isInjected: false, now));

        // Stale hold expires after 5s when voice is inactive; hard cap expires after 310s even when voice active
        voiceActive = false;
        guard.BeginShortcutHold("F5", isHoldToTalk: true);
        Assert.False(guard.ShouldBlockF5(isUp: false, isInjected: false, Environment.TickCount64 + 6_000));

        voiceActive = true;
        guard.BeginShortcutHold("F5", isHoldToTalk: true);
        Assert.True(guard.ShouldBlockF5(isUp: false, isInjected: false, Environment.TickCount64 + 320_000));
    }

    [Fact]
    public void KodaController_FastSmartVoiceIgnoresDrainingAndResetsOnCapturePause()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-drain-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher);

            // Pressing pure SmartVoice during Draining must not start or stop
            link.SetPhaseForTest(VoicePhase.Draining);
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, true));
            Assert.Equal(0, link.StartCalls);
            Assert.Equal(0, link.StopCalls);
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, false));
            Assert.Equal(0, link.StartCalls);
            Assert.Equal(0, link.StopCalls);

            // Pausing mapping for shortcut capture blocks fast path and clears tracked press state
            link.SetPhaseForTest(VoicePhase.Idle);
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, true));
            Assert.Equal(1, link.StartCalls);

            controller.IsMappingPausedForCapture = true;
            Assert.False(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, true));
            Assert.Equal(0, link.StopCalls);

            controller.IsMappingPausedForCapture = false;
            // Releasing the earlier press after pause reset must not stop voice
            Assert.True(controller.TryHandleFastSmartVoice(G9N9NButton.Netflix, false));
            Assert.Equal(0, link.StopCalls);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KodaController_DictationSync_RapidStartStopBeforeQueueRunsDoesNotLeakClick()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-race-" + Guid.NewGuid().ToString("N"));
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var monitor = new BlockingDictationMonitor(entered, release);
            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher, monitor,
                dictationSyncPollMs: 30, dictationInactiveStopMs: 120, dictationStopGraceMs: 100);

            await link.StartVoiceAsync("Button:Netflix");
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)), "Expected start dictation task to enter probe");

            // Stop voice while start task is still probing before StartDispatched is set
            await link.StopVoiceAsync();
            release.Set();

            await controller.WaitForDictationQueueAsync();
            Assert.Equal(0, injector.ClickCount);
            Assert.Equal(0, injector.DownCount);
            Assert.Equal(0, injector.ReleaseCount);
        }
        finally
        {
            release.Set();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KodaController_HoldToTalkDictation_SendsDownAndReleaseCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-hold-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            store.Update(cfg =>
            {
                cfg.Voice.TriggerStyle = DictationTriggerStyle.HoldToTalk;
                cfg.Voice.Shortcut = "F5";
            });
            var sink = new FakeAudioSink();
            var link = new FakeLink();
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            using var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher);

            await link.StartVoiceAsync("Button:Netflix");
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(1, injector.DownCount);
            Assert.Equal(0, injector.ReleaseCount);

            await link.StopVoiceAsync();
            await controller.WaitForDictationQueueAsync();
            Assert.Equal(1, injector.DownCount);
            Assert.Equal(1, injector.ReleaseCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KodaController_DisposeUnsubscribesAndRecoverEtwAbortsWhenNotReady()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-disp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(Path.Combine(tempDir, "config.json"));
            var sink = new FakeAudioSink();
            var link = new FakeLink { IsReadyOverride = false };
            using var etw = new G9N9NEtwReceiver();
            var injector = new FakeKeyInjector();
            var controller = new KodaController(store, sink, link, etw, injector, Dispatcher.CurrentDispatcher);

            // RecoverEtwAsync aborts immediately when link is not ready
            Assert.False(await controller.RecoverEtwAsync("test", overrideDelayMs: 0));

            int eventsAfterDispose = 0;
            controller.StateChanged += () => eventsAfterDispose++;
            controller.VoicePhaseChanged += _ => eventsAfterDispose++;
            controller.ConnectionChanged += (_, _) => eventsAfterDispose++;

            controller.Dispose();
            controller.Dispose(); // idempotent

            // Late link/config callbacks after Dispose must not throw or dispatch events
            link.EmitLateEventsForTest();
            store.Update(cfg => cfg.CustomMappingEnabled = false);
            Assert.Equal(0, eventsAfterDispose);
            Assert.Equal(0, injector.ClickCount);
            Assert.False(await controller.RecoverEtwAsync("after-dispose", overrideDelayMs: 0));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class HangingAudioSink(ManualResetEventSlim unblock) : IAudioSink
    {
        public bool IsPlaying => true;
        public bool Prepare() => true;
        public bool Start(bool preservePreparedBuffer = false) => true;
        public void WriteSamples(ReadOnlySpan<short> samples) { }
        public Task DrainAsync(int maxTimeoutMs = 200, CancellationToken ct = default) =>
            Task.Run(() => unblock.Wait(TimeSpan.FromSeconds(10)));
        public void Stop() => unblock.Wait(TimeSpan.FromSeconds(10));
        public AudioHealthState ProbeHealth(out string detail) { detail = "ok"; return AudioHealthState.Ready; }
        public void Dispose() { }
    }

    private sealed class ThrowingAudioSink : IAudioSink
    {
        public bool IsPlaying => true;
        public bool Prepare() => true;
        public bool Start(bool preservePreparedBuffer = false) => true;
        public void WriteSamples(ReadOnlySpan<short> samples) { }
        public Task DrainAsync(int maxTimeoutMs = 200, CancellationToken ct = default) =>
            Task.FromException(new InvalidOperationException("simulated drain error"));
        public void Stop() => throw new InvalidOperationException("simulated stop error");
        public AudioHealthState ProbeHealth(out string detail) { detail = "ok"; return AudioHealthState.Ready; }
        public void Dispose() { }
    }

    private sealed class BlockingConnectLink(int syncDelayMs) : IG9N9NLink
    {
        public int ConnectCalls { get; private set; }
        public bool IsConnected => false;
        public bool IsReady => false;
        public ConnectionState ConnectionState => ConnectionState.Disconnected;
        public string ConnectionDetail => string.Empty;
        public VoicePhase Phase => VoicePhase.Idle;
        public ulong ConnectedAddress => 0;
        public string ConnectedName => string.Empty;
        public ushort? ProductVersion => null;
        public string? FirmwareRevision => null;
        public string? Manufacturer => null;
        public int BatteryPercent => -1;
        public EtwFilterHints EtwHints => default;
        public NativeVoiceMode NativeVoiceMode { get; set; }
        public int NativeHoldThresholdMs { get; set; } = 550;
        public float LinearGain { get; set; } = 1f;
        public int AutoStopMinutes { get; set; } = 5;
        public bool AutoRecoverSilentStream { get; set; } = true;
        public event Action<bool, string>? ConnectionChanged { add { } remove { } }
        public event Action<VoicePhase>? PhaseChanged { add { } remove { } }
        public event Action<float>? AudioLevelChanged { add { } remove { } }
        public event Action? VoiceStarted { add { } remove { } }
        public event Action<VoiceSessionTelemetry?>? VoiceEnded { add { } remove { } }
        public event Action<string>? DiagnosticNotice { add { } remove { } }
        public event Action? DeviceInfoUpdated { add { } remove { } }
        public Task<IReadOnlyList<DiscoveredRemote>> FindPairedRemotesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredRemote>>([]);
        public Task<bool> ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default)
        {
            Thread.Sleep(syncDelayMs);
            ConnectCalls++;
            return Task.FromResult(true);
        }
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task ProbeGattMarkerAsync(Guid marker, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> StartVoiceAsync(string triggerSource = "Host") => Task.FromResult(false);
        public Task<bool> StopVoiceAsync(bool skipRemoteCloseWait = false) => Task.FromResult(false);
        public void Dispose() { }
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
        public int ClickCount { get; private set; }
        public int DownCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public bool WarmUp() => true;
        public bool SendClick(string shortcut) { ClickCount++; return true; }
        public bool SendDown(string shortcut) { DownCount++; return true; }
        public bool Release() { ReleaseCount++; return true; }
        public void Dispose() { }
    }

    private sealed class FakeDictationMonitor(DictationCaptureSnapshot initial) : IDictationStateMonitor
    {
        public DictationCaptureSnapshot Current { get; set; } = initial;
        public DictationCaptureSnapshot Probe(DictationEngine engine) =>
            engine == DictationEngine.Custom ? default : Current;
    }

    private sealed class BlockingDictationMonitor(ManualResetEventSlim entered, ManualResetEventSlim release) : IDictationStateMonitor
    {
        public DictationCaptureSnapshot Probe(DictationEngine engine)
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return new DictationCaptureSnapshot(true, false, false, false, true);
        }
    }

    private sealed class FakeLink : IG9N9NLink
    {
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool IsReadyOverride { get; set; } = true;
        public bool IsConnected => IsReadyOverride;
        public bool IsReady => IsReadyOverride;
        public ConnectionState ConnectionState => IsReadyOverride ? ConnectionState.Connected : ConnectionState.Disconnected;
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

        public void SetPhaseForTest(VoicePhase phase) => Phase = phase;

        public void EmitLateEventsForTest()
        {
            ConnectionChanged?.Invoke(false, "disconnected");
            PhaseChanged?.Invoke(VoicePhase.Streaming);
            AudioLevelChanged?.Invoke(0.5f);
            VoiceStarted?.Invoke();
            VoiceEnded?.Invoke(null);
            DiagnosticNotice?.Invoke("late");
            DeviceInfoUpdated?.Invoke();
        }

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
