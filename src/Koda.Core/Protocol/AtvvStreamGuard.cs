namespace Koda.Core.Protocol;

/// <summary>
/// Pure ATVV 1.0 stream-coordination guard covering genuine Google G9N9N (<c>0x0110</c> / FW 26.x)
/// and standard ATVV control quirks without OS dependencies:
/// - Suppresses the trailing <c>START_SEARCH (0x08)</c> that genuine Google remotes emit right after
///   their own <c>AUDIO_START (04 03 02 &lt;id&gt;)</c> for the same physical press.
/// - Tracks a deferred <c>stream_id</c> to close on <c>AUDIO_STOP</c> when a second physical press
///   terminates an active hands-free session (genuine Google remotes require exact <c>MIC_CLOSE(id)</c>).
/// - Closes late/orphan <c>AUDIO_START</c> responses arriving shortly after the host abandoned an open
///   or hands-free reopen attempt.
/// </summary>
public sealed class AtvvStreamGuard
{
    public const long SearchFollowSuppressWindowMs = 1_000;
    public const long CancelledOpenGuardWindowMs = 1_500;
    public const int GenuineReopenInitialDelayMs = 250;
    public const int GenuineReopenRetryIntervalMs = 400;

    private static readonly byte[] ReopenModes011B = [AtvvProtocol.MicOpenModeOnRequest];
    private static readonly byte[] ReopenModesGenuine =
    [
        AtvvProtocol.MicOpenModeOnRequest,
        AtvvProtocol.MicOpenModeCapture,
        AtvvProtocol.MicOpenModeOnRequest
    ];

    private readonly object _gate = new();
    private long _searchFollowSuppressUntilMs;
    private long _cancelledOpenUntilMs;
    private byte? _pendingCloseOnStop;

    /// <summary>
    /// Returns the ordered ATVV 1.0 <c>MIC_OPEN</c> mode bytes to try when reopening a hands-free
    /// stream after releasing the physical Assistant key.
    /// </summary>
    public static ReadOnlySpan<byte> GetReopenModes(bool is011BFirmware) =>
        is011BFirmware ? ReopenModes011B : ReopenModesGenuine;

    /// <summary>
    /// Records that a remote-initiated <c>AUDIO_START</c> just arrived for a physical press so any
    /// trailing <c>START_SEARCH</c> within <see cref="SearchFollowSuppressWindowMs"/> is recognized
    /// as part of that same press rather than a second tap.
    /// </summary>
    public void MarkRemoteAudioStart(long nowMs)
    {
        lock (_gate)
        {
            _searchFollowSuppressUntilMs = nowMs + SearchFollowSuppressWindowMs;
        }
    }

    /// <summary>
    /// Consumes and returns <see langword="true"/> when an incoming <c>START_SEARCH</c> belongs
    /// to a preceding remote-initiated <c>AUDIO_START</c>.
    /// </summary>
    public bool ShouldIgnoreStartSearch(long nowMs)
    {
        lock (_gate)
        {
            if (_searchFollowSuppressUntilMs <= 0)
                return false;

            bool ignore = nowMs <= _searchFollowSuppressUntilMs;
            _searchFollowSuppressUntilMs = 0;
            return ignore;
        }
    }

    public void ClearSearchFollow()
    {
        lock (_gate)
        {
            _searchFollowSuppressUntilMs = 0;
        }
    }

    /// <summary>
    /// Records a stream ID opened by a second physical press that ended a hands-free session,
    /// so it is closed by exact ID once that press's <c>AUDIO_STOP</c> arrives.
    /// </summary>
    public void DeferCloseOnStop(byte sessionId)
    {
        lock (_gate)
        {
            _pendingCloseOnStop = sessionId;
        }
    }

    public bool TryTakePendingCloseOnStop(out byte sessionId)
    {
        lock (_gate)
        {
            if (_pendingCloseOnStop.HasValue)
            {
                sessionId = _pendingCloseOnStop.Value;
                _pendingCloseOnStop = null;
                return true;
            }
            sessionId = 0;
            return false;
        }
    }

    /// <summary>
    /// Marks that the host abandoned an in-flight <c>MIC_OPEN</c> or reopen attempt; any late
    /// <c>AUDIO_START</c> arriving while idle within <see cref="CancelledOpenGuardWindowMs"/>
    /// should be closed with <c>MIC_CLOSE(id)</c> rather than starting an unintended take.
    /// </summary>
    public void MarkCancelledOpen(long nowMs)
    {
        lock (_gate)
        {
            _cancelledOpenUntilMs = nowMs + CancelledOpenGuardWindowMs;
        }
    }

    public void ClearCancelledOpen()
    {
        lock (_gate)
        {
            _cancelledOpenUntilMs = 0;
        }
    }

    public bool ShouldCloseLateAudioStart(long nowMs)
    {
        lock (_gate)
        {
            if (_cancelledOpenUntilMs <= 0)
                return false;

            bool shouldClose = nowMs <= _cancelledOpenUntilMs;
            _cancelledOpenUntilMs = 0;
            return shouldClose;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _searchFollowSuppressUntilMs = 0;
            _cancelledOpenUntilMs = 0;
            _pendingCloseOnStop = null;
        }
    }
}
