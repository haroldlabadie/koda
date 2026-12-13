namespace Koda.Core.Protocol;

public sealed record AtvvCapabilities(
    ushort Version,
    byte Codecs,
    byte Interaction,
    int FrameSize,
    byte SelectedCodec,
    int SampleRate);

public static class AtvvProtocol
{
    public static readonly Guid ServiceUuid = new("AB5E0001-5A21-4F05-BC7D-AF01F617B664");
    public static readonly Guid TxUuid = new("AB5E0002-5A21-4F05-BC7D-AF01F617B664");
    public static readonly Guid AudioUuid = new("AB5E0003-5A21-4F05-BC7D-AF01F617B664");
    public static readonly Guid ControlUuid = new("AB5E0004-5A21-4F05-BC7D-AF01F617B664");

    public const byte OpcodeAudioStop = 0x00;
    public const byte OpcodeAudioStart = 0x04;
    public const byte OpcodeStartSearch = 0x08;
    public const byte OpcodeGetCapabilities = 0x0A;
    public const byte OpcodeAudioSync = 0x0A;
    public const byte OpcodeCapabilitiesResp = 0x0B;
    public const byte OpcodeMicOpen = 0x0C;
    public const byte OpcodeMicClose = 0x0D;
    public const byte OpcodeMicExtend = 0x0E;
    public const byte OpcodeMicOpenError = 0x0F;

    public const byte MicOpenModeOnRequest = 0x00;
    public const byte MicOpenModeCapture = 0x01;

    public const byte CodecAdpcm16k = 0x02;
    public const byte CodecAdpcm8k = 0x01;

    public static byte[] BuildGetCapabilities() => [OpcodeGetCapabilities, 0x01, 0x00, 0x00, 0x03, 0x03];

    public static byte[] BuildMicOpen(ushort version = 0x0100, byte codec = CodecAdpcm16k, byte mode = MicOpenModeOnRequest) =>
        version >= 0x0100
            ? [OpcodeMicOpen, mode]
            : [OpcodeMicOpen, 0x00, codec];

    public static byte[] BuildMicClose(byte sessionId, ushort version = 0x0100) =>
        version >= 0x0100
            ? [OpcodeMicClose, sessionId]
            : [OpcodeMicClose];

    public static byte[] BuildMicExtend(byte sessionId) => [OpcodeMicExtend, sessionId];

    public static AtvvCapabilities? ParseCapabilities(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7 || data[0] != OpcodeCapabilitiesResp)
            return null;

        ushort version = (ushort)((data[1] << 8) | data[2]);
        byte codecs;
        byte interaction;

        if (version >= 0x0100)
        {
            codecs = data[3];
            interaction = data[4];
            if (codecs == 0 && data.Length >= 9 && (data[4] & 0x03) != 0)
            {
                codecs = data[4];
                interaction = 0x03;
            }
        }
        else
        {
            if (data.Length < 9) return null;
            codecs = data[4];
            interaction = 0;
        }

        int rawFrameSize = (data[5] << 8) | data[6];
        int frameSize = rawFrameSize is > 0 and <= 512 ? rawFrameSize : 120;
        byte codec = (codecs & CodecAdpcm16k) != 0 ? CodecAdpcm16k : CodecAdpcm8k;
        int sampleRate = codec == CodecAdpcm16k ? 16000 : 8000;

        return new AtvvCapabilities(version, codecs, interaction, frameSize, codec, sampleRate);
    }

    public static bool ParseAudioStart(
        ReadOnlySpan<byte> data,
        out byte interaction,
        out byte codec,
        out byte sessionId,
        byte defaultCodec = CodecAdpcm16k)
    {
        interaction = 0;
        codec = defaultCodec;
        sessionId = 0;

        if (data.IsEmpty || data[0] != OpcodeAudioStart)
            return false;

        if (data.Length == 1)
            return true;

        if (data.Length < 3)
            return false;

        interaction = data[1];
        codec = data[2];
        if (data.Length >= 4)
            sessionId = data[3];
        return true;
    }

    public static bool ParseAudioSync(
        ReadOnlySpan<byte> data,
        out short predictor,
        out byte stepIndex,
        out ushort frameNumber)
    {
        predictor = 0;
        stepIndex = 0;
        frameNumber = 0;

        if (data.Length < 7 || data[0] != OpcodeAudioSync)
            return false;

        frameNumber = (ushort)((data[2] << 8) | data[3]);
        predictor = unchecked((short)((data[4] << 8) | data[5]));
        stepIndex = data[6];
        return true;
    }
}

public sealed class AtvvFrameAccumulator
{
    public const int MaxBufferBytes = 64 * 1024;
    public delegate void FrameCallback(ReadOnlySpan<byte> frame);

    private byte[] _buffer = new byte[1024];
    private int _offset;
    private int _count;
    private (short Predictor, byte StepIndex)? _pendingSync;
    private int _framesBeforeSync;
    private ushort _decodedFrameIndex;
    private bool _sawNonZeroSyncFrame;
    private bool _awaitingResync;

    public int PendingCount => _count;
    public bool IsAwaitingResync => _awaitingResync;

    public void Reset()
    {
        _offset = 0;
        _count = 0;
        _pendingSync = null;
        _framesBeforeSync = 0;
        _decodedFrameIndex = 0;
        _sawNonZeroSyncFrame = false;
        _awaitingResync = false;
    }

    public void NotifyPacketLoss()
    {
        _offset = 0;
        _count = 0;
        _pendingSync = null;
        _framesBeforeSync = 0;
        _awaitingResync = true;
    }

    public void Synchronize(short predictor, byte stepIndex, ushort frameNumber)
    {
        if (_awaitingResync)
        {
            _offset = 0;
            _count = 0;
            _pendingSync = (predictor, stepIndex);
            _framesBeforeSync = 0;
            _decodedFrameIndex = frameNumber;
            if (frameNumber != 0) _sawNonZeroSyncFrame = true;
            _awaitingResync = false;
            return;
        }

        if (frameNumber != 0 || _sawNonZeroSyncFrame)
        {
            _sawNonZeroSyncFrame = true;
            short delta = unchecked((short)(frameNumber - _decodedFrameIndex));
            if (delta is < 0 and >= -16) return;
            if (delta is >= 0 and <= 16)
            {
                _pendingSync = (predictor, stepIndex);
                _framesBeforeSync = delta;
                return;
            }
        }

        _pendingSync = (predictor, stepIndex);
        _framesBeforeSync = _count == 0 ? 0 : 1;
        if (frameNumber != 0 || _sawNonZeroSyncFrame)
            _decodedFrameIndex = unchecked((ushort)(frameNumber - _framesBeforeSync));
    }

    public void Append(ReadOnlySpan<byte> data, int frameSize, FrameCallback onFrame)
    {
        if (frameSize <= 0 || data.IsEmpty || _awaitingResync) return;
        if (data.Length > MaxBufferBytes || _count + data.Length > MaxBufferBytes)
        {
            NotifyPacketLoss();
            return;
        }

        EnsureCapacity(data.Length);
        data.CopyTo(_buffer.AsSpan(_offset + _count));
        _count += data.Length;

        while (_count >= frameSize)
        {
            var frame = _buffer.AsSpan(_offset, frameSize);
            _offset += frameSize;
            _count -= frameSize;
            _decodedFrameIndex++;
            onFrame(frame);
        }

        if (_count == 0) _offset = 0;
    }

    public void Flush(int frameSize, FrameCallback onPartialFrame)
    {
        if (_awaitingResync || _count <= 0 || frameSize <= 0)
        {
            _offset = 0;
            _count = 0;
            return;
        }

        var partial = _buffer.AsSpan(_offset, _count);
        _offset = 0;
        _count = 0;
        _decodedFrameIndex++;
        onPartialFrame(partial);
    }

    public bool TryConsumeSyncForNextFrame(out short predictor, out byte stepIndex)
    {
        if (_pendingSync.HasValue && _framesBeforeSync == 0)
        {
            var sync = _pendingSync.Value;
            _pendingSync = null;
            predictor = sync.Predictor;
            stepIndex = sync.StepIndex;
            return true;
        }

        if (_framesBeforeSync > 0) _framesBeforeSync--;
        predictor = 0;
        stepIndex = 0;
        return false;
    }

    private void EnsureCapacity(int additional)
    {
        if (_offset + _count + additional <= _buffer.Length) return;
        if (_count + additional <= _buffer.Length)
        {
            Buffer.BlockCopy(_buffer, _offset, _buffer, 0, _count);
            _offset = 0;
            return;
        }
        if (_count + additional > MaxBufferBytes)
        {
            NotifyPacketLoss();
            return;
        }

        int newSize = Math.Min(MaxBufferBytes, Math.Max(_buffer.Length * 2, _count + additional));
        var next = new byte[newSize];
        if (_count > 0) Buffer.BlockCopy(_buffer, _offset, next, 0, _count);
        _buffer = next;
        _offset = 0;
    }
}
