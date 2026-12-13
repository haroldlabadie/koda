using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Security.Cryptography;
using Koda.Core.Diagnostics;
using Koda.Core.Protocol;
using Koda.Windows.Timing;

namespace Koda.Windows.Bluetooth;

public sealed partial class G9N9NBluetoothLink
{
    public Task<bool> StartVoiceAsync(string triggerSource = "Host") =>
        StartVoiceCoreAsync(triggerSource, remoteHoldToTalk: false, beginNativeSmartToggle: false);

    private async Task<bool> StartVoiceCoreAsync(string triggerSource, bool remoteHoldToTalk, bool beginNativeSmartToggle)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;

        GattCharacteristic? tx;
        ushort version;
        byte codec;
        bool is011B;
        int connGen, sessGen, audioGen, sinkGen;
        TaskCompletionSource<bool> startTcs;
        CancellationToken connToken;
        bool phaseChanged;

        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _phase != VoicePhase.Idle || !IsReady || _txChar == null)
                return false;

            tx = _txChar;
            version = AtvvVersion;
            codec = SelectedCodec;
            is011B = Is011B;
            connGen = _connGen;
            sessGen = ++_sessionGen;
            audioGen = ++_audioGen;
            connToken = _connCts?.Token ?? CancellationToken.None;

            _audioSink.Prepare();
            sinkGen = _audioSink.StreamGeneration;
            _activeSinkGen = sinkGen;
            EnqueueAudio(new AudioWork(WorkKind.Reset, audioGen, null, 0, 0, _activeSampleRate, 0, 0, 0, 0, null));

            phaseChanged = TrySetPhaseLocked(VoicePhase.Opening);
            _remoteHoldToTalk = remoteHoldToTalk;
            _cancelOpenPending = false;
            _openCanceledByUser = false;
            _micOpenErrorReceived = false;
            _voiceStartedEmitted = false;
            _awaitingRenewal = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _renewalStopTcs?.TrySetResult(false);
            _renewalStopTcs = null;
            _renewalCount = 0;
            _silentHealAttempted = false;
            _awaitingSilentHeal = false;
            _hadSilenceWarning = false;
            _packetCount = 0;
            _streamGuard.ClearCancelledOpen();
            ResetSessionAudioMetrics();
            _triggerSource = triggerSource;
            _sessionStartedAt = DateTime.Now;
            long openStartTick = Environment.TickCount64;
            _sessionOpenStartTick = openStartTick;
            if (beginNativeSmartToggle)
                _nativeToggle.BeginPhysicalPress(openStartTick);
            else
                _nativeToggle.Reset();
            _audioStartTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            startTcs = _audioStartTcs;
        }

        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Opening);

        try
        {
            // Fire MIC_OPEN immediately — hits the ~15 ms post-HID BLE radio wake window
            byte[] micOpenPayload = AtvvProtocol.BuildMicOpen(version, codec, AtvvProtocol.MicOpenModeOnRequest);
            var writeTask = WriteTxAsync(tx, micOpenPayload, WriteTimeout, connToken);
            var audioStartTask = StartAudioSinkBoundedAsync(preservePreparedBuffer: true, timeoutMs: 2500);

            var writeStatus = await writeTask.ConfigureAwait(false);
            bool audioReady = await audioStartTask.ConfigureAwait(false);

            bool sessionStale;
            bool shouldStopSink;
            VoicePhase currentPhase;
            lock (_lock)
            {
                sessionStale = connGen != _connGen || sessGen != _sessionGen;
                currentPhase = _phase;
                shouldStopSink = (sessionStale || currentPhase == VoicePhase.Idle) && _phase == VoicePhase.Idle;
            }
            if (sessionStale || currentPhase is VoicePhase.Idle or VoicePhase.Draining)
            {
                if (shouldStopSink && audioReady)
                    await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: sinkGen).ConfigureAwait(false);
                return false;
            }

            if (writeStatus != GattCommunicationStatus.Success || !audioReady)
            {
                KodaLog.Warn("BLE", $"StartVoice aborted: gatt={writeStatus}, audioReady={audioReady}, phase={currentPhase}");
                if (currentPhase == VoicePhase.Streaming)
                    await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
                else
                    await AbortOpeningAsync(connGen, sessGen).ConfigureAwait(false);
                DiagnosticNotice?.Invoke(!audioReady ? "VB-CABLE 音频输出未就绪" : $"开麦指令发送失败 ({writeStatus})");
                return false;
            }

            using var startDelayCts = CancellationTokenSource.CreateLinkedTokenSource(connToken);
            var waited = await Task.WhenAny(startTcs.Task, Task.Delay(AudioStartTimeout, startDelayCts.Token)).ConfigureAwait(false);
            startDelayCts.Cancel();
            bool started = waited == startTcs.Task && startTcs.Task.Result;

            // Genuine ATVV 1.0 remotes (e.g. Google 0x0110) may reject mode 0x00 and expect capture mode 0x01.
            if (!started && !is011B && version >= 0x0100)
            {
                bool shouldRetryCapture = false;
                TaskCompletionSource<bool>? retryTcs = null;
                lock (_lock)
                {
                    if (connGen == _connGen && sessGen == _sessionGen && _phase == VoicePhase.Opening &&
                        !_openCanceledByUser && !_cancelOpenPending && _micOpenErrorReceived)
                    {
                        _micOpenErrorReceived = false;
                        _audioStartTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        retryTcs = _audioStartTcs;
                        shouldRetryCapture = true;
                    }
                }

                if (shouldRetryCapture && retryTcs != null)
                {
                    KodaLog.Info("BLE", "Retrying MIC_OPEN with ATVV 1.0 capture mode (0x01) after MIC_OPEN_ERROR");
                    var retryWrite = await WriteTxAsync(
                        tx,
                        AtvvProtocol.BuildMicOpen(version, codec, AtvvProtocol.MicOpenModeCapture),
                        WriteTimeout,
                        connToken).ConfigureAwait(false);
                    if (retryWrite == GattCommunicationStatus.Success)
                    {
                        using var retryDelayCts = CancellationTokenSource.CreateLinkedTokenSource(connToken);
                        var retryWaited = await Task.WhenAny(retryTcs.Task, Task.Delay(AudioStartTimeout, retryDelayCts.Token)).ConfigureAwait(false);
                        retryDelayCts.Cancel();
                        started = retryWaited == retryTcs.Task && retryTcs.Task.Result;
                    }
                }
            }

            if (!started)
            {
                bool canceledByUser;
                VoicePhase phaseNow;
                lock (_lock)
                {
                    canceledByUser = _openCanceledByUser;
                    phaseNow = _phase;
                    _streamGuard.MarkCancelledOpen(Environment.TickCount64);
                }
                if (phaseNow == VoicePhase.Opening)
                {
                    await AbortOpeningAsync(connGen, sessGen).ConfigureAwait(false);
                }
                else if (phaseNow == VoicePhase.Streaming && !canceledByUser)
                {
                    await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
                }

                if (!canceledByUser && !connToken.IsCancellationRequested)
                {
                    KodaLog.Warn("BLE", "Timed out waiting for ATVV AUDIO_START");
                    DiagnosticNotice?.Invoke("遥控器未响应开麦请求，请重试或点击重连");
                }
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                KodaLog.Warn("BLE", $"StartVoice unexpected failure: {ex.Message}");
            }
            VoicePhase phaseNow;
            lock (_lock) phaseNow = _phase;
            if (phaseNow == VoicePhase.Streaming)
                await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
            else
                await AbortOpeningAsync(connGen, sessGen).ConfigureAwait(false);
            return false;
        }
    }

    public async Task<bool> StopVoiceAsync(bool skipRemoteCloseWait = false)
    {
        GattCharacteristic? tx;
        byte sessionId;
        ushort version;
        int connGen, sessGen, audioGen, sinkGen, frameSize, sampleRate;
        float gain;
        TaskCompletionSource<bool> stopTcs;
        long closeStart = Environment.TickCount64;
        bool phaseChanged;

        lock (_lock)
        {
            if (_phase == VoicePhase.Idle) return false;
            if (_phase == VoicePhase.Opening)
            {
                _cancelOpenPending = true;
                return true;
            }
            if (_phase == VoicePhase.Draining) return true;

            phaseChanged = TrySetPhaseLocked(VoicePhase.Draining);
            _watchdogTimer?.Dispose(); _watchdogTimer = null;
            _keepAliveTimer?.Dispose(); _keepAliveTimer = null;
            _consecutiveExtendFailures = 0;
            _nativeToggle.Reset();
            _awaitingRenewal = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _awaitingSilentHeal = false;
            _renewalStopTcs?.TrySetResult(false);
            _renewalStopTcs = null;

            tx = _txChar;
            sessionId = _sessionId ?? 0;
            version = AtvvVersion;
            connGen = _connGen;
            sessGen = _sessionGen;
            audioGen = _audioGen;
            sinkGen = _activeSinkGen;
            frameSize = _frameSize;
            sampleRate = _activeSampleRate;
            gain = LinearGain;
            _audioStopTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            stopTcs = _audioStopTcs;
        }

        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Draining);

        try
        {
            if (tx != null)
            {
                byte[] closePayload = AtvvProtocol.BuildMicClose(sessionId, version);
                _ = WriteTxAsync(tx, closePayload, TimeSpan.FromMilliseconds(1200), CancellationToken.None);
                if (!skipRemoteCloseWait)
                {
                    using var stopDelayCts = new CancellationTokenSource();
                    await Task.WhenAny(stopTcs.Task, HighResolutionDelay.DelayAsync(150, stopDelayCts.Token)).ConfigureAwait(false);
                    stopDelayCts.Cancel();
                }
            }

            try
            {
                await FlushAudioWorkerAsync(audioGen, frameSize, sampleRate, gain).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                KodaLog.Warn("BLE", $"FlushAudioWorker error during stop: {ex.Message}");
            }

            try
            {
                // When a capture listener is actively recording from CABLE Output and lead-in held
                // opening frames, scale the drain window so buffered speech finishes playing before
                // VoiceEnded releases the dictation hotkey.
                int bufferedMs = _audioSink.BufferedDurationMs;
                bool listenerActive = _audioSink.HasActiveCaptureListener;
                int drainBudgetMs = listenerActive && bufferedMs > 0
                    ? Math.Clamp(bufferedMs + 180, 180, 1800)
                    : 180;
                int outerTimeoutMs = drainBudgetMs + 200;

                var drainTask = _audioSink.DrainAsync(maxTimeoutMs: drainBudgetMs);
                using var drainDelayCts = new CancellationTokenSource();
                var drainDone = await Task.WhenAny(drainTask, Task.Delay(outerTimeoutMs, drainDelayCts.Token)).ConfigureAwait(false);
                drainDelayCts.Cancel();
                if (drainDone != drainTask)
                {
                    KodaLog.Warn("BLE", $"Audio sink drain exceeded {outerTimeoutMs}ms; forcing stop");
                }
            }
            catch (Exception ex)
            {
                KodaLog.Warn("BLE", $"Audio sink drain error during stop: {ex.Message}");
            }

            await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: sinkGen).ConfigureAwait(false);
        }
        finally
        {
            VoiceSessionTelemetry? telemetry = null;
            bool emitEnd = false;
            bool idleChanged = false;
            lock (_lock)
            {
                if (connGen == _connGen && sessGen == _sessionGen)
                {
                    long now = Environment.TickCount64;
                    GetSessionAudioMetrics(out float sessionPeak, out float rawSpeechPeak);
                    telemetry = new VoiceSessionTelemetry(
                        _sessionStartedAt,
                        (int)_sessionOpenLatencyMs,
                        (int)(now - closeStart),
                        _streamingStartedTick > 0 ? (int)(now - _streamingStartedTick) : 0,
                        _packetCount,
                        sessionPeak,
                        _renewalCount,
                        _triggerSource,
                        _hadSilenceWarning,
                        rawSpeechPeak);
                    emitEnd = _voiceStartedEmitted;
                    _voiceStartedEmitted = false;
                    _awaitingRenewal = false;
                    _awaitingNativeReopen = false;
                    _expectedNativeReopenGen = 0;
                    _awaitingFirstRenewalPacket = false;
                    _awaitingSilentHeal = false;
                    _renewalStopTcs?.TrySetResult(false);
                    _renewalStopTcs = null;
                    _sessionGen++;
                    idleChanged = TrySetPhaseLocked(VoicePhase.Idle);
                }
            }

            if (idleChanged) PhaseChanged?.Invoke(VoicePhase.Idle);
            AudioLevelChanged?.Invoke(0f);
            if (emitEnd)
            {
                KodaLog.Info("BLE", $"Voice ended ({telemetry?.TriggerSource}, open={telemetry?.OpenLatencyMs}ms, close={telemetry?.CloseLatencyMs}ms, pkts={telemetry?.AudioPackets}, peak={telemetry?.PeakLevel:F2}, rawPeak={telemetry?.RawSpeechPeak:F2}, renewals={telemetry?.Renewals}, heal={telemetry?.HadSilenceWarning})");
                VoiceEnded?.Invoke(telemetry);
            }
        }
        return true;
    }

    private async Task AbortOpeningAsync(int connGen, int sessGen)
    {
        bool emitEnd = false;
        bool phaseChanged = false;
        int sinkGen;
        lock (_lock)
        {
            if (connGen != _connGen || sessGen != _sessionGen || _phase != VoicePhase.Opening) return;
            _watchdogTimer?.Dispose(); _watchdogTimer = null;
            _keepAliveTimer?.Dispose(); _keepAliveTimer = null;
            _consecutiveExtendFailures = 0;
            _nativeToggle.Reset();
            sinkGen = _activeSinkGen;
            emitEnd = _voiceStartedEmitted;
            _voiceStartedEmitted = false;
            _cancelOpenPending = false;
            _micOpenErrorReceived = false;
            _awaitingNativeReopen = false;
            _expectedNativeReopenGen = 0;
            _awaitingFirstRenewalPacket = false;
            _renewalStopTcs?.TrySetResult(false);
            _renewalStopTcs = null;
            _audioStartTcs?.TrySetResult(false);
            _sessionGen++;
            phaseChanged = TrySetPhaseLocked(VoicePhase.Idle);
        }
        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Idle);
        await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: sinkGen).ConfigureAwait(false);
        AudioLevelChanged?.Invoke(0f);
        if (emitEnd) VoiceEnded?.Invoke(null);
    }

    private void OnControlNotification(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        bool isCurrent;
        lock (_lock) isCurrent = ReferenceEquals(_controlChar, sender);
        if (!isCurrent) return;

        CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out byte[] data);
        if (data == null || data.Length == 0) return;

        switch (data[0])
        {
            case AtvvProtocol.OpcodeCapabilitiesResp:
                _capsTcs?.TrySetResult(AtvvProtocol.ParseCapabilities(data));
                break;

            case AtvvProtocol.OpcodeAudioStart:
                HandleAudioStart(data);
                break;

            case AtvvProtocol.OpcodeAudioStop:
                HandleAudioStop(data);
                break;

            case AtvvProtocol.OpcodeStartSearch:
                HandleNativeAssistantButton();
                break;

            case AtvvProtocol.OpcodeAudioSync:
                if (AtvvProtocol.ParseAudioSync(data, out short pred, out byte step, out ushort frameNo))
                {
                    int aGen = _audioGen;
                    EnqueueAudio(new AudioWork(WorkKind.Sync, aGen, null, 0, 0, 0, 0, pred, step, frameNo, null));
                }
                break;

            case AtvvProtocol.OpcodeMicOpenError:
                KodaLog.Warn("BLE", $"Remote returned MIC_OPEN_ERROR ({Convert.ToHexString(data)})");
                lock (_lock) _micOpenErrorReceived = true;
                _audioStartTcs?.TrySetResult(false);
                break;
        }
    }

    private void HandleNativeAssistantButton()
    {
        long now = Environment.TickCount64;
        if (_streamGuard.ShouldIgnoreStartSearch(now))
        {
            KodaLog.Info("BLE", "Ignoring trailing START_SEARCH after remote-initiated AUDIO_START (same physical press)");
            return;
        }

        VoicePhase phase;
        lock (_lock) phase = _phase;

        if (phase == VoicePhase.Streaming && NativeVoiceMode == NativeVoiceMode.SmartToggle)
        {
            KodaLog.Info("BLE", "Native Assistant second press -> stopping voice");
            _ = StopVoiceAsync();
            return;
        }

        if (phase != VoicePhase.Idle) return;

        if (NativeVoiceMode == NativeVoiceMode.SmartToggle)
        {
            _ = StartVoiceCoreAsync("Assistant-Native", remoteHoldToTalk: false, beginNativeSmartToggle: true);
        }
        else
        {
            _ = StartVoiceCoreAsync("Assistant-Hold", remoteHoldToTalk: true, beginNativeSmartToggle: false);
        }
    }

    private void HandleAudioStart(byte[] data)
    {
        if (!AtvvProtocol.ParseAudioStart(data, out byte interaction, out byte audioCodec, out byte sessionId, SelectedCodec))
            return;

        int negotiatedSampleRate = audioCodec == AtvvProtocol.CodecAdpcm8k ? 8000 : 16000;
        long now = Environment.TickCount64;
        bool emitStart = false;
        bool shouldCancel = false;
        bool shouldStopHandsFree = false;
        bool startRemoteSinkAsync = false;
        bool phaseChanged = false;
        byte? closeLateSessionId = null;
        GattCharacteristic? closeLateTx = null;
        ushort closeLateVersion = 0x0100;
        int connGen = 0;
        int sessGen = 0;
        int sinkGen = 0;
        string? renewalLog = null;

        lock (_lock)
        {
            if (_phase == VoicePhase.Streaming && !_awaitingRenewal && !_awaitingSilentHeal &&
                NativeVoiceMode == NativeVoiceMode.SmartToggle &&
                _nativeToggle.ShouldStopOnIncomingAudioStart(interaction, _sessionId, sessionId))
            {
                _nativeToggle.TryEnterClosing();
                _streamGuard.MarkRemoteAudioStart(now);
                if (_sessionId.HasValue && sessionId != _sessionId.Value)
                {
                    _streamGuard.DeferCloseOnStop(sessionId);
                }
                shouldStopHandsFree = true;
            }
            else if (_phase == VoicePhase.Streaming && (_awaitingRenewal || _awaitingSilentHeal))
            {
                bool wasHeal = _awaitingSilentHeal;
                bool wasNativeReopen = _awaitingNativeReopen;
                ulong expectedNativeGen = _expectedNativeReopenGen;
                _sessionId = sessionId;
                _activeSampleRate = negotiatedSampleRate;
                _awaitingRenewal = false;
                _awaitingNativeReopen = false;
                _expectedNativeReopenGen = 0;
                _awaitingSilentHeal = false;
                _consecutiveExtendFailures = 0;
                _streamGuard.ClearCancelledOpen();
                if (wasNativeReopen)
                    _nativeToggle.TryEnterHandsFree(expectedNativeGen);
                else
                    _nativeToggle.TryEnterHandsFree();
                _windowStartedTick = now;
                _lastPacketTick = now;
                _renewalPolicy.Reset(now);
                int startAckMs = _renewalCycleStartTick > 0 ? (int)(now - _renewalCycleStartTick) : -1;
                int stopAckMs = _renewalStopAckMs;
                if (!wasHeal && _renewalCycleStartTick > 0)
                {
                    _renewalAudioStartTick = now;
                    _awaitingFirstRenewalPacket = true;
                }
                int aGen = ++_audioGen;
                EnqueueAudio(new AudioWork(WorkKind.Reset, aGen, null, 0, 0, negotiatedSampleRate, 0, 0, 0, 0, null));
                string stopAckLabel = stopAckMs >= 0 ? $"{stopAckMs}ms" : "timeout";
                renewalLog = wasHeal
                    ? "Silent-stream recovery succeeded: fresh AUDIO_START received without interrupting dictation"
                    : wasNativeReopen
                        ? $"Native Assistant hands-free stream reopened (sid=0x{sessionId:X2}, rate={negotiatedSampleRate}Hz)"
                        : $"Audio window renewed (#{_renewalCount}) cleanly (stopAck={stopAckLabel}, startAck={startAckMs}ms)";
            }
            else
            {
                if (_phase == VoicePhase.Idle && _streamGuard.ShouldCloseLateAudioStart(now))
                {
                    closeLateSessionId = sessionId;
                    closeLateTx = _txChar;
                    closeLateVersion = AtvvVersion;
                }
                else
                {
                    _sessionId = sessionId;
                    _activeSampleRate = negotiatedSampleRate;
                    if (_phase != VoicePhase.Opening)
                    {
                        if (_phase == VoicePhase.Idle && IsReady)
                        {
                            // Prepare buffer under lock without blocking WinRT GATT callback thread on WASAPI init
                            if (!_audioSink.Prepare()) return;
                            sinkGen = _audioSink.StreamGeneration;
                            _activeSinkGen = sinkGen;
                            startRemoteSinkAsync = true;
                            _sessionGen++;
                            int aGen = ++_audioGen;
                            EnqueueAudio(new AudioWork(WorkKind.Reset, aGen, null, 0, 0, negotiatedSampleRate, 0, 0, 0, 0, null));
                            _remoteHoldToTalk = false;
                            _cancelOpenPending = false;
                            _openCanceledByUser = false;
                            _micOpenErrorReceived = false;
                            _voiceStartedEmitted = false;
                            _awaitingRenewal = false;
                            _awaitingNativeReopen = false;
                            _expectedNativeReopenGen = 0;
                            _awaitingFirstRenewalPacket = false;
                            _renewalStopTcs?.TrySetResult(false);
                            _renewalStopTcs = null;
                            _renewalCount = 0;
                            _silentHealAttempted = false;
                            _awaitingSilentHeal = false;
                            _hadSilenceWarning = false;
                            _packetCount = 0;
                            ResetSessionAudioMetrics();
                            _triggerSource = "Remote";
                            _sessionStartedAt = DateTime.Now;
                            _sessionOpenStartTick = now;
                            _streamGuard.MarkRemoteAudioStart(now);
                            if (NativeVoiceMode == NativeVoiceMode.SmartToggle)
                            {
                                _nativeToggle.BeginPhysicalPress(now);
                            }
                            else
                            {
                                _nativeToggle.Reset();
                            }
                        }
                        else return;
                    }

                    _streamGuard.ClearCancelledOpen();
                    _streamingStartedTick = now;
                    _windowStartedTick = now;
                    _lastPacketTick = now;
                    _renewalPolicy.Reset(now);
                    _sessionOpenLatencyMs = Math.Max(0, now - _sessionOpenStartTick);
                    phaseChanged = TrySetPhaseLocked(VoicePhase.Streaming);
                    shouldCancel = _cancelOpenPending;
                    _cancelOpenPending = false;
                    connGen = _connGen;
                    sessGen = _sessionGen;

                    if (shouldCancel)
                    {
                        _openCanceledByUser = true;
                        _audioStartTcs?.TrySetResult(false);
                    }
                    else
                    {
                        if (!_voiceStartedEmitted)
                        {
                            _voiceStartedEmitted = true;
                            emitStart = true;
                        }
                        _audioStartTcs?.TrySetResult(true);
                        StartWatchdogLocked(connGen, sessGen);
                        StartKeepAliveLocked(connGen, sessGen);
                    }
                }
            }
        }

        if (closeLateSessionId.HasValue)
        {
            KodaLog.Info("BLE", $"Closing late AUDIO_START (sid=0x{closeLateSessionId.Value:X2}) after cancelled open");
            if (closeLateTx != null)
            {
                _ = WriteTxAsync(
                    closeLateTx,
                    AtvvProtocol.BuildMicClose(closeLateSessionId.Value, closeLateVersion),
                    TimeSpan.FromMilliseconds(1000),
                    CancellationToken.None);
            }
            return;
        }

        if (renewalLog != null)
        {
            KodaLog.Info("BLE", renewalLog);
            return;
        }

        if (phaseChanged) PhaseChanged?.Invoke(VoicePhase.Streaming);

        if (startRemoteSinkAsync && !shouldCancel)
        {
            _ = StartRemoteAudioSinkAsync(connGen, sessGen, sinkGen);
        }

        if (shouldStopHandsFree)
        {
            KodaLog.Info("BLE", $"Incoming AUDIO_START (sid=0x{sessionId:X2}) during hands-free -> stopping voice");
            _ = StopVoiceAsync();
            return;
        }

        if (shouldCancel)
        {
            _ = StopVoiceAsync();
            return;
        }

        if (emitStart)
        {
            KodaLog.Info("BLE", $"Voice streaming started ({_triggerSource}, sid=0x{sessionId:X2}, open={_sessionOpenLatencyMs}ms, rate={negotiatedSampleRate}Hz)");
            VoiceStarted?.Invoke();
        }
    }

    private async Task StartRemoteAudioSinkAsync(int expectedConnGen, int expectedSessGen, int expectedSinkGen)
    {
        bool started = await StartAudioSinkBoundedAsync(preservePreparedBuffer: true, timeoutMs: 2500).ConfigureAwait(false);

        bool stillCurrent;
        lock (_lock)
        {
            stillCurrent = expectedConnGen == _connGen && expectedSessGen == _sessionGen && _phase == VoicePhase.Streaming;
        }

        if (!stillCurrent)
        {
            if (started)
            {
                bool anyActive;
                lock (_lock) anyActive = _phase is VoicePhase.Opening or VoicePhase.Streaming or VoicePhase.Draining;
                if (!anyActive) await StopAudioSinkBoundedAsync(timeoutMs: 800, expectedSinkGen: expectedSinkGen).ConfigureAwait(false);
            }
            return;
        }

        if (!started)
        {
            KodaLog.Warn("BLE", "Remote-initiated audio sink start failed -> rolling back voice session");
            DiagnosticNotice?.Invoke("虚拟麦克风启动失败，请检查 CABLE Input 状态");
            _ = StopVoiceAsync(skipRemoteCloseWait: true);
        }
    }

    private void HandleAudioStop(byte[] data)
    {
        byte reason = data.Length >= 2 ? data[1] : (byte)0;
        bool reopenNative = false;
        byte? closedPressSessionId = null;
        byte? deferredCloseSessionId = null;
        GattCharacteristic? deferredCloseTx = null;
        ushort deferredCloseVersion = 0x0100;
        int connGen = 0;
        int sessGen = 0;

        lock (_lock)
        {
            _streamGuard.ClearSearchFollow();

            if (_phase == VoicePhase.Streaming && (_awaitingRenewal || _awaitingSilentHeal))
            {
                _renewalStopTcs?.TrySetResult(true);
                return;
            }

            if (_phase == VoicePhase.Draining)
            {
                _audioStopTcs?.TrySetResult(true);
                if (_streamGuard.TryTakePendingCloseOnStop(out byte pendingSid))
                {
                    deferredCloseSessionId = pendingSid;
                    deferredCloseTx = _txChar;
                    deferredCloseVersion = AtvvVersion;
                }
            }
            else if (_phase != VoicePhase.Streaming)
            {
                if (_streamGuard.TryTakePendingCloseOnStop(out byte pendingSid))
                {
                    deferredCloseSessionId = pendingSid;
                    deferredCloseTx = _txChar;
                    deferredCloseVersion = AtvvVersion;
                }
            }
            else
            {
                long now = Environment.TickCount64;
                if (NativeVoiceMode == NativeVoiceMode.SmartToggle &&
                    _nativeToggle.TryBeginReopenOnStop(isRemoteStop: true, localCloseRequested: false, now, Is011B, out ulong nativeGen, NativeHoldThresholdMs))
                {
                    reopenNative = true;
                    closedPressSessionId = _sessionId;
                    _awaitingRenewal = true;
                    _awaitingNativeReopen = true;
                    _expectedNativeReopenGen = nativeGen;
                    _renewalSentTick = now;
                    _renewalCycleStartTick = 0;
                }
                connGen = _connGen;
                sessGen = _sessionGen;
            }
        }

        if (deferredCloseSessionId.HasValue)
        {
            KodaLog.Info("BLE", $"Closing deferred second-press stream (sid=0x{deferredCloseSessionId.Value:X2}) on AUDIO_STOP");
            if (deferredCloseTx != null)
            {
                _ = WriteTxAsync(
                    deferredCloseTx,
                    AtvvProtocol.BuildMicClose(deferredCloseSessionId.Value, deferredCloseVersion),
                    TimeSpan.FromMilliseconds(1000),
                    CancellationToken.None);
            }
            return;
        }

        if (_phase != VoicePhase.Streaming) return;

        if (reopenNative)
        {
            KodaLog.Info("BLE", $"Native Assistant short tap detected (pkts={_packetCount}, sid=0x{closedPressSessionId ?? 0:X2}) -> reopening hands-free");
            _ = ReopenHandsFreeAsync(connGen, sessGen, closedPressSessionId);
            return;
        }

        KodaLog.Info("BLE", $"Remote sent AUDIO_STOP (reason=0x{reason:X2}) -> stopping voice");
        _ = StopVoiceAsync(skipRemoteCloseWait: true);
    }

    private async Task ReopenHandsFreeAsync(int expectedConnGen, int expectedSessGen, byte? closedPressSessionId)
    {
        GattCharacteristic? tx;
        ushort version;
        byte codec;
        bool is011B;
        CancellationToken connToken;
        lock (_lock)
        {
            if (expectedConnGen != _connGen || expectedSessGen != _sessionGen || _phase != VoicePhase.Streaming) return;
            tx = _txChar;
            version = AtvvVersion;
            codec = SelectedCodec;
            is011B = Is011B;
            connToken = _connCts?.Token ?? CancellationToken.None;
        }
        if (tx == null) return;

        bool IsStillWaitingForReopen()
        {
            lock (_lock)
            {
                return expectedConnGen == _connGen && expectedSessGen == _sessionGen &&
                       _phase == VoicePhase.Streaming && _awaitingRenewal && _awaitingNativeReopen;
            }
        }

        try
        {
            if (!is011B && closedPressSessionId.HasValue && version >= 0x0100)
            {
                // Genuine Google G9N9N ignores MIC_OPEN until the press's own stream is closed by exact ID.
                await WriteTxAsync(
                    tx,
                    AtvvProtocol.BuildMicClose(closedPressSessionId.Value, version),
                    TimeSpan.FromMilliseconds(1000),
                    connToken).ConfigureAwait(false);
                await HighResolutionDelay.DelayAsync(AtvvStreamGuard.GenuineReopenInitialDelayMs, connToken).ConfigureAwait(false);
            }
            else
            {
                await HighResolutionDelay.DelayAsync(20, connToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        byte[] modes = AtvvStreamGuard.GetReopenModes(is011B).ToArray();
        bool anyWriteSucceeded = false;

        for (int i = 0; i < modes.Length; i++)
        {
            if (!IsStillWaitingForReopen()) return;

            byte mode = modes[i];
            var st = await WriteTxAsync(tx, AtvvProtocol.BuildMicOpen(version, codec, mode), WriteTimeout, connToken).ConfigureAwait(false);
            if (st == GattCommunicationStatus.Success)
            {
                anyWriteSucceeded = true;
            }
            else if (is011B)
            {
                break;
            }

            if (is011B || i + 1 >= modes.Length)
                break;

            try
            {
                await HighResolutionDelay.DelayAsync(AtvvStreamGuard.GenuineReopenRetryIntervalMs, connToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (!anyWriteSucceeded)
        {
            bool shouldStop = false;
            lock (_lock)
            {
                if (expectedConnGen == _connGen && expectedSessGen == _sessionGen && _phase == VoicePhase.Streaming)
                {
                    _awaitingRenewal = false;
                    _awaitingNativeReopen = false;
                    _expectedNativeReopenGen = 0;
                    _streamGuard.MarkCancelledOpen(Environment.TickCount64);
                    shouldStop = true;
                }
            }
            if (shouldStop)
                await StopVoiceAsync(skipRemoteCloseWait: true).ConfigureAwait(false);
        }
    }
}
