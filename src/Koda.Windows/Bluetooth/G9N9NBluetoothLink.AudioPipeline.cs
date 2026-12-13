using System.Buffers;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Koda.Core.Diagnostics;
using Koda.Core.Protocol;
using Koda.Windows.Audio;
using Koda.Windows.Timing;

namespace Koda.Windows.Bluetooth;

public sealed partial class G9N9NBluetoothLink
{
    private void OnAudioNotification(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        int audioGen, frameSize, sampleRate;
        float gain;
        bool logRenewalResume = false;
        int resumedRenewalNo = 0;
        long totalGapMs = 0;
        long postStartMs = 0;
        lock (_lock)
        {
            if (!ReferenceEquals(_audioChar, sender) || _phase != VoicePhase.Streaming) return;
            long now = Environment.TickCount64;
            _lastPacketTick = now;
            _packetCount++;
            _nativeToggle.RecordAudioPacket();
            if (_awaitingFirstRenewalPacket)
            {
                _awaitingFirstRenewalPacket = false;
                logRenewalResume = true;
                resumedRenewalNo = _renewalCount;
                totalGapMs = now - _renewalCycleStartTick;
                postStartMs = now - _renewalAudioStartTick;
            }
            audioGen = _audioGen;
            frameSize = _frameSize;
            sampleRate = _activeSampleRate;
            gain = LinearGain;
        }

        if (logRenewalResume)
        {
            KodaLog.Info("BLE", $"Audio packets resumed after renewal (#{resumedRenewalNo}): totalGap={totalGapMs}ms, postStart={postStartMs}ms");
        }

        int len = (int)args.CharacteristicValue.Length;
        if (len <= 0) return;

        if (Interlocked.Increment(ref _queuedAudioPackets) > MaxQueuedAudioPackets)
        {
            Interlocked.Decrement(ref _queuedAudioPackets);
            if (Interlocked.Exchange(ref _packetLossPending, 1) == 0)
            {
                EnqueueAudio(new AudioWork(WorkKind.PacketLoss, audioGen, null, 0, 0, 0, 0, 0, 0, 0, null));
            }
            return;
        }

        byte[] pooled = ArrayPool<byte>.Shared.Rent(len);
        args.CharacteristicValue.CopyTo(0, pooled, 0, len);

        var work = new AudioWork(WorkKind.Audio, audioGen, pooled, len, frameSize, sampleRate, gain, 0, 0, 0, null);
        if (!_audioChannel.Writer.TryWrite(work))
        {
            Interlocked.Decrement(ref _queuedAudioPackets);
            ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    private void EnqueueAudio(AudioWork item) => _audioChannel.Writer.TryWrite(item);

    private async Task FlushAudioWorkerAsync(int audioGen, int frameSize, int sampleRate, float gain, int timeoutMs = 120)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new AudioWork(WorkKind.Flush, audioGen, null, 0, frameSize, sampleRate, gain, 0, 0, 0, tcs);
        if (_audioChannel.Writer.TryWrite(work))
        {
            using var delayCts = new CancellationTokenSource();
            await Task.WhenAny(tcs.Task, HighResolutionDelay.DelayAsync(timeoutMs, delayCts.Token)).ConfigureAwait(false);
            delayCts.Cancel();
        }
    }

    private async Task RunAudioWorkerAsync()
    {
        await foreach (var item in _audioChannel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                switch (item.Kind)
                {
                    case WorkKind.Reset:
                        _decoder.Reset();
                        _processor.Reset();
                        _accumulator.Reset();
                        _lastUpsampleSample = 0;
                        Interlocked.Exchange(ref _packetLossPending, 0);
                        break;

                    case WorkKind.Sync:
                        if (item.AudioGen == _audioGen)
                            _accumulator.Synchronize(item.Predictor, item.StepIndex, item.FrameNumber);
                        break;

                    case WorkKind.PacketLoss:
                        Interlocked.Exchange(ref _packetLossPending, 0);
                        if (item.AudioGen == _audioGen)
                            _accumulator.NotifyPacketLoss();
                        break;

                    case WorkKind.Audio when item.Pooled != null:
                        Interlocked.Decrement(ref _queuedAudioPackets);
                        if (item.AudioGen == _audioGen)
                        {
                            float gain = item.Gain;
                            int rate = item.SampleRate;
                            _accumulator.Append(item.Pooled.AsSpan(0, item.Length), item.FrameSize, frame =>
                            {
                                if (_accumulator.TryConsumeSyncForNextFrame(out short pred, out byte step))
                                    _decoder.Synchronize(pred, step);
                                DecodeAndWriteFrame(frame, gain, rate);
                            });
                        }
                        break;

                    case WorkKind.Flush:
                        if (item.AudioGen == _audioGen)
                        {
                            float gain = item.Gain;
                            int rate = item.SampleRate;
                            _accumulator.Flush(item.FrameSize, partial =>
                            {
                                if (_accumulator.TryConsumeSyncForNextFrame(out short pred, out byte step))
                                    _decoder.Synchronize(pred, step);
                                DecodeAndWriteFrame(partial, gain, rate);
                            });
                        }
                        item.Completion?.TrySetResult(true);
                        break;
                }
            }
            catch (Exception ex)
            {
                KodaLog.Warn("AudioWorker", $"Frame error: {ex.Message}");
                item.Completion?.TrySetResult(false);
            }
            finally
            {
                if (item.Pooled != null) ArrayPool<byte>.Shared.Return(item.Pooled);
            }
        }
    }

    private void DecodeAndWriteFrame(ReadOnlySpan<byte> frame, float gain, int sampleRate)
    {
        int needed = frame.Length * 2;
        if (_pcmScratch.Length < needed) _pcmScratch = new short[needed];
        int decoded = _decoder.Decode(frame, _pcmScratch);
        if (decoded <= 0) return;

        short[] outBuf = _pcmScratch;
        int outCount = decoded;
        if (sampleRate == 8000)
        {
            outCount = decoded * 2;
            if (_upsampleScratch.Length < outCount) _upsampleScratch = new short[outCount];
            short prev = _lastUpsampleSample;
            for (int i = 0; i < decoded; i++)
            {
                short cur = _pcmScratch[i];
                _upsampleScratch[i * 2] = (short)((prev + cur) >> 1);
                _upsampleScratch[i * 2 + 1] = cur;
                prev = cur;
            }
            _lastUpsampleSample = prev;
            outBuf = _upsampleScratch;
        }

        _processor.Process(outBuf.AsSpan(0, outCount), gain, out float rms, out float peak, out float rawRms, out float rawPeak);
        _renewalPolicy.ObserveFrame(rawRms, Environment.TickCount64);
        RecordSessionAudioMetrics(peak, rawPeak);

        if (_audioSink is VbCableAudioSink vb)
            vb.WriteSamples(outBuf, outCount);
        else
            _audioSink.WriteSamples(outBuf.AsSpan(0, outCount));

        AudioLevelChanged?.Invoke(rms);
    }

    private void ResetSessionAudioMetrics()
    {
        lock (_metricsLock)
        {
            _peakSessionLevel = 0f;
            _topRawPeak1 = 0f;
            _topRawPeak2 = 0f;
            _topRawPeak3 = 0f;
        }
    }

    private void RecordSessionAudioMetrics(float postGainPeak, float rawPeak)
    {
        lock (_metricsLock)
        {
            if (postGainPeak > _peakSessionLevel) _peakSessionLevel = postGainPeak;

            if (rawPeak >= _topRawPeak1)
            {
                _topRawPeak3 = _topRawPeak2;
                _topRawPeak2 = _topRawPeak1;
                _topRawPeak1 = rawPeak;
            }
            else if (rawPeak >= _topRawPeak2)
            {
                _topRawPeak3 = _topRawPeak2;
                _topRawPeak2 = rawPeak;
            }
            else if (rawPeak > _topRawPeak3)
            {
                _topRawPeak3 = rawPeak;
            }
        }
    }

    private void GetSessionAudioMetrics(out float peakLevel, out float rawSpeechPeak)
    {
        lock (_metricsLock)
        {
            peakLevel = _peakSessionLevel;
            rawSpeechPeak = _topRawPeak3 > 0f ? _topRawPeak3 : _topRawPeak1;
        }
    }

    private async Task<bool> StartAudioSinkBoundedAsync(bool preservePreparedBuffer, int timeoutMs)
    {
        var startTask = Task.Run(() =>
        {
            try { return _audioSink.Start(preservePreparedBuffer); }
            catch (Exception ex)
            {
                KodaLog.Warn("BLE", $"Audio sink Start() threw: {ex.Message}");
                return false;
            }
        });

        using var delayCts = new CancellationTokenSource();
        var completed = await Task.WhenAny(startTask, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
        delayCts.Cancel();
        if (completed != startTask)
        {
            KodaLog.Warn("BLE", $"Audio sink Start() exceeded {timeoutMs}ms; aborting audio start to avoid hang");
            return false;
        }

        return await startTask.ConfigureAwait(false);
    }

    private async Task StopAudioSinkBoundedAsync(int timeoutMs, int? expectedSinkGen = null)
    {
        var stopTask = Task.Run(() =>
        {
            try
            {
                if (expectedSinkGen.HasValue)
                    _audioSink.Stop(expectedSinkGen.Value);
                else
                    _audioSink.Stop();
            }
            catch (Exception ex) { KodaLog.Warn("BLE", $"Audio sink stop threw: {ex.Message}"); }
        });

        using var delayCts = new CancellationTokenSource();
        var completed = await Task.WhenAny(stopTask, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
        delayCts.Cancel();
        if (completed != stopTask)
        {
            KodaLog.Warn("BLE", $"Audio sink Stop() exceeded {timeoutMs}ms; releasing Draining state to avoid hang");
        }
    }
}
