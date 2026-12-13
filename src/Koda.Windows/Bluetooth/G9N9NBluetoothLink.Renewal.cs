using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Koda.Core.Audio;
using Koda.Core.Diagnostics;
using Koda.Core.Protocol;
using Koda.Windows.Audio;
using Koda.Windows.Timing;

namespace Koda.Windows.Bluetooth;

public sealed partial class G9N9NBluetoothLink
{
    private void StartWatchdogLocked(int connGen, int sessGen)
    {
        _watchdogTimer?.Dispose();
        _watchdogTimer = new Timer(_ => WatchdogTick(connGen, sessGen), null, WatchdogIntervalMs, WatchdogIntervalMs);
    }

    private void StartKeepAliveLocked(int connGen, int sessGen)
    {
        _keepAliveTimer?.Dispose();
        _keepAliveTimer = null;
        _consecutiveExtendFailures = 0;
        if (AtvvVersion < 0x0100) return;

        _keepAliveTimer = new Timer(
            _ => _ = SendMicExtendAsync(connGen, sessGen),
            null,
            KeepAliveIntervalMs,
            KeepAliveIntervalMs);
    }

    private async Task SendMicExtendAsync(int expectedConnGen, int expectedSessGen)
    {
        if (Interlocked.Exchange(ref _keepAliveInFlight, 1) != 0) return;
        try
        {
            GattCharacteristic? tx;
            byte sid;
            CancellationToken connToken;
            lock (_lock)
            {
                if (expectedConnGen != _connGen || expectedSessGen != _sessionGen ||
                    _phase != VoicePhase.Streaming || _awaitingRenewal || _awaitingSilentHeal)
                {
                    return;
                }
                tx = _txChar;
                sid = _sessionId ?? 0;
                connToken = _connCts?.Token ?? CancellationToken.None;
            }
            if (tx == null) return;

            var status = await WriteTxAsync(tx, AtvvProtocol.BuildMicExtend(sid), WriteTimeout, connToken).ConfigureAwait(false);
            bool shouldStop = false;
            int failures = 0;
            lock (_lock)
            {
                if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming)
                    return;

                if (status == GattCommunicationStatus.Success)
                {
                    _consecutiveExtendFailures = 0;
                }
                else
                {
                    failures = ++_consecutiveExtendFailures;
                    shouldStop = failures >= MaxConsecutiveExtendFailures;
                }
            }

            if (status != GattCommunicationStatus.Success)
            {
                KodaLog.Warn("BLE", $"MIC_EXTEND failed ({status}, consecutive={failures}/{MaxConsecutiveExtendFailures})");
            }
            if (shouldStop)
            {
                DiagnosticNotice?.Invoke("蓝牙音频保活连续失败，录音已自动停止");
                _ = StopVoiceAsync(skipRemoteCloseWait: true);
            }
        }
        catch (Exception ex)
        {
            KodaLog.Warn("BLE", $"MIC_EXTEND error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _keepAliveInFlight, 0);
        }
    }

    private void WatchdogTick(int connGen, int sessGen)
    {
        bool triggerRenewal = false;
        RenewalTriggerReason renewalReason = RenewalTriggerReason.None;
        long renewalPauseMs = 0;
        double renewalElapsedSec = 0;
        bool triggerSilentHeal = false;
        bool triggerStop = false;
        string? stopReason = null;

        lock (_lock)
        {
            if (connGen != _connGen || sessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            long now = Environment.TickCount64;

            if ((_awaitingRenewal || _awaitingSilentHeal) && now - _renewalSentTick > RenewalTimeoutMs)
            {
                _streamGuard.MarkCancelledOpen(now);
                triggerStop = true;
                stopReason = "蓝牙音频保活超时";
            }
            else if (AutoStopMinutes > 0 && now - _streamingStartedTick > AutoStopMinutes * 60_000L)
            {
                triggerStop = true;
                stopReason = $"达到最长录音时长 ({AutoStopMinutes} 分钟)";
            }
            else if (AutoRecoverSilentStream && !_silentHealAttempted && !_awaitingRenewal && !_awaitingSilentHeal)
            {
                long elapsed = now - _streamingStartedTick;
                GetSessionAudioMetrics(out float currentPeak, out _);
                bool noPacketsYet = _packetCount == 0 && elapsed >= SilentHealCheckDelayMs;
                bool pureZeroAudio = _packetCount > 0 && currentPeak < PureZeroThreshold && elapsed >= PureZeroHealDelayMs;
                if (noPacketsYet || pureZeroAudio)
                {
                    _silentHealAttempted = true;
                    _awaitingSilentHeal = true;
                    _hadSilenceWarning = true;
                    _renewalSentTick = now;
                    _renewalCycleStartTick = now;
                    _renewalStopAckMs = -1;
                    triggerSilentHeal = true;
                }
            }

            if (!triggerStop && !triggerSilentHeal && !_awaitingRenewal && !_awaitingSilentHeal)
            {
                if (now - _lastPacketTick > NoPacketTimeoutMs)
                {
                    triggerStop = true;
                    stopReason = "遥控器音频流中断";
                }
                else if (_remoteHoldToTalk && _packetCount > 0 && now - _lastPacketTick >= HoldReleaseSilenceMs)
                {
                    triggerStop = true;
                    stopReason = "按住说话释放";
                }
                else if (Is011B && _renewalPolicy.ShouldRenew(now, out renewalReason, out renewalPauseMs))
                {
                    _awaitingRenewal = true;
                    _awaitingNativeReopen = false;
                    _expectedNativeReopenGen = 0;
                    _renewalSentTick = now;
                    _renewalCycleStartTick = now;
                    _renewalStopAckMs = -1;
                    _renewalCount++;
                    renewalElapsedSec = (now - _windowStartedTick) / 1000.0;
                    triggerRenewal = true;
                }
            }
        }

        if (triggerSilentHeal)
        {
            KodaLog.Warn("BLE", "Silent stream detected shortly after AUDIO_START -> running seamless mic & WASAPI self-heal");
            DiagnosticNotice?.Invoke("检测到静音/无音频流，正在自动恢复麦克风");
            _ = PerformSeamlessMicCycleAsync(connGen, sessGen, ensureAudioLevels: true);
        }
        else if (triggerRenewal)
        {
            string pauseNote = renewalReason == RenewalTriggerReason.HardDeadline
                ? "reason=HardDeadline"
                : $"reason={renewalReason}, pause={renewalPauseMs}ms";
            KodaLog.Info("BLE", $"Proactively renewing 0x011B 60s audio window (#{_renewalCount}) at {renewalElapsedSec:F1}s ({pauseNote})");
            _ = PerformSeamlessMicCycleAsync(connGen, sessGen, ensureAudioLevels: false);
        }
        else if (triggerStop)
        {
            KodaLog.Info("BLE", $"Watchdog stopping voice: {stopReason}");
            if (!string.IsNullOrEmpty(stopReason) && stopReason != "按住说话释放")
                DiagnosticNotice?.Invoke($"录音已自动停止：{stopReason}");
            _ = StopVoiceAsync(skipRemoteCloseWait: true);
        }
    }

    private async Task PerformSeamlessMicCycleAsync(int expectedConnGen, int expectedSessGen, bool ensureAudioLevels)
    {
        GattCharacteristic? tx;
        byte sid;
        ushort version;
        byte codec;
        int audioGen, frameSize, sampleRate;
        float gain;
        CancellationToken connToken;
        var stopTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            tx = _txChar;
            sid = _sessionId ?? 0;
            version = AtvvVersion;
            codec = SelectedCodec;
            audioGen = _audioGen;
            frameSize = _frameSize;
            sampleRate = _activeSampleRate;
            gain = LinearGain;
            connToken = _connCts?.Token ?? CancellationToken.None;
            _renewalStopTcs = stopTcs;
        }
        if (tx == null) return;

        bool IsCurrentStreaming()
        {
            lock (_lock)
            {
                return expectedConnGen == _connGen && expectedSessGen == _sessionGen && _phase == VoicePhase.Streaming;
            }
        }

        if (ensureAudioLevels && _audioSink is VbCableAudioSink vb)
        {
            var healthTask = Task.Run(() => { try { vb.EnsureLevelsHealthy(); } catch { } });
            using var healthDelayCts = new CancellationTokenSource();
            await Task.WhenAny(healthTask, Task.Delay(800, healthDelayCts.Token)).ConfigureAwait(false);
            healthDelayCts.Cancel();

            if (!IsCurrentStreaming()) return;
            if (!vb.IsPlaying)
            {
                bool started = await StartAudioSinkBoundedAsync(preservePreparedBuffer: false, timeoutMs: 1500).ConfigureAwait(false);
                if (!IsCurrentStreaming())
                {
                    if (started)
                    {
                        bool anyActive;
                        lock (_lock) anyActive = _phase is VoicePhase.Opening or VoicePhase.Streaming or VoicePhase.Draining;
                        if (!anyActive) await StopAudioSinkBoundedAsync(timeoutMs: 800).ConfigureAwait(false);
                    }
                    return;
                }
            }
        }

        await FlushAudioWorkerAsync(audioGen, frameSize, sampleRate, gain, timeoutMs: 25).ConfigureAwait(false);
        if (!IsCurrentStreaming()) return;

        long closeSentTick = Environment.TickCount64;
        await WriteTxAsync(tx, AtvvProtocol.BuildMicClose(sid, version), TimeSpan.FromMilliseconds(1000), connToken).ConfigureAwait(false);

        using var ackDelayCts = CancellationTokenSource.CreateLinkedTokenSource(connToken);
        var stopWait = await Task.WhenAny(stopTcs.Task, HighResolutionDelay.DelayAsync(RenewalStopAckTimeoutMs, ackDelayCts.Token)).ConfigureAwait(false);
        ackDelayCts.Cancel();
        bool gotStopAck = stopWait == stopTcs.Task && stopTcs.Task.Result;
        int stopAckMs = gotStopAck ? (int)(Environment.TickCount64 - closeSentTick) : -1;

        lock (_lock)
        {
            if (ReferenceEquals(_renewalStopTcs, stopTcs)) _renewalStopTcs = null;
            if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            _renewalStopAckMs = stopAckMs;
        }

        try
        {
            await HighResolutionDelay.DelayAsync(RenewalGapMs, connToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!IsCurrentStreaming()) return;

        var st = await WriteTxAsync(tx, AtvvProtocol.BuildMicOpen(version, codec), WriteTimeout, connToken).ConfigureAwait(false);
        if (st != GattCommunicationStatus.Success)
        {
            if (!IsCurrentStreaming()) return;
            KodaLog.Warn("BLE", $"Seamless MIC_OPEN cycle failed: {st}");
            await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
        }
    }
}
