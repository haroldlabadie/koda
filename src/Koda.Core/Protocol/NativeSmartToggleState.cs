namespace Koda.Core.Protocol;

public enum VoicePhase
{
    Idle,
    Opening,
    Streaming,
    Draining
}

public enum NativeVoiceMode
{
    SmartToggle,
    HoldToTalk
}

public enum NativeButtonPhase
{
    Idle,
    PhysicalPressed,
    AwaitingReopen,
    HandsFree,
    Closing
}

/// <summary>
/// Tracks G9N9N physical Assistant-button smart toggle (short tap -> reopen hands-free,
/// hold >= 700ms -> hold-to-talk, plus 0x011B delayed-tap compensation).
/// </summary>
public sealed class NativeSmartToggleState
{
    public const long HoldThresholdMs = 700;
    public const long DelayedTapMinMs = 1000;
    public const long DelayedTapMaxMs = 1500;

    private readonly object _lock = new();
    private NativeButtonPhase _phase = NativeButtonPhase.Idle;
    private long _pressStartedMs;
    private bool _receivedAudio;
    private ulong _generation;

    public NativeButtonPhase Phase { get { lock (_lock) return _phase; } }
    public bool IsHandsFree { get { lock (_lock) return _phase == NativeButtonPhase.HandsFree; } }
    public bool IsAwaitingReopen { get { lock (_lock) return _phase == NativeButtonPhase.AwaitingReopen; } }
    public bool IsClosing { get { lock (_lock) return _phase == NativeButtonPhase.Closing; } }

    public ulong BeginPhysicalPress(long nowMs)
    {
        lock (_lock)
        {
            _phase = NativeButtonPhase.PhysicalPressed;
            _pressStartedMs = nowMs;
            _receivedAudio = false;
            return ++_generation;
        }
    }

    public void RecordAudioPacket()
    {
        lock (_lock) _receivedAudio = true;
    }

    public bool TryBeginReopenOnStop(bool isRemoteStop, bool localCloseRequested, long nowMs, bool is011BFirmware, out ulong generation, long holdThresholdMs = HoldThresholdMs)
    {
        lock (_lock)
        {
            generation = _generation;
            if (_phase != NativeButtonPhase.PhysicalPressed || !isRemoteStop || localCloseRequested)
                return false;

            long heldMs = Math.Max(0, nowMs - _pressStartedMs);
            long threshold = Math.Clamp(holdThresholdMs, 250, 1500);
            bool isNormalShortTap = heldMs < threshold;
            bool isDelayed011BTap = is011BFirmware && !_receivedAudio && heldMs is >= DelayedTapMinMs and <= DelayedTapMaxMs;

            if (!isNormalShortTap && !isDelayed011BTap)
                return false;

            _phase = NativeButtonPhase.AwaitingReopen;
            generation = ++_generation;
            return true;
        }
    }

    public bool TryEnterHandsFree()
    {
        lock (_lock)
        {
            if (_phase != NativeButtonPhase.AwaitingReopen) return false;
            _phase = NativeButtonPhase.HandsFree;
            _generation++;
            return true;
        }
    }

    public bool TryEnterHandsFree(ulong expectedGeneration)
    {
        lock (_lock)
        {
            if (_phase != NativeButtonPhase.AwaitingReopen || _generation != expectedGeneration) return false;
            _phase = NativeButtonPhase.HandsFree;
            _generation++;
            return true;
        }
    }

    public bool ShouldStopOnIncomingAudioStart(byte interaction, byte? activeSessionId, byte incomingSessionId)
    {
        lock (_lock)
        {
            if (_phase != NativeButtonPhase.HandsFree) return false;
            if (interaction == 0x03) return true;
            return activeSessionId.HasValue && incomingSessionId != activeSessionId.Value;
        }
    }

    public bool TryEnterClosing()
    {
        lock (_lock)
        {
            if (_phase != NativeButtonPhase.HandsFree) return false;
            _phase = NativeButtonPhase.Closing;
            _generation++;
            return true;
        }
    }

    public bool IsCurrentGeneration(ulong expected)
    {
        lock (_lock) return _generation == expected;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _phase = NativeButtonPhase.Idle;
            _pressStartedMs = 0;
            _receivedAudio = false;
            _generation++;
        }
    }
}
