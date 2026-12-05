using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Koda.Core.Diagnostics;
using Koda.Core.Interfaces;
using Koda.Core.Protocol;
using Koda.Windows.Timing;

namespace Koda.Windows.Input;

/// <summary>
/// Real-time Windows BthPort ETW (Event 402) receiver dedicated to Chromecast G9N9N button reports.
/// Uses a 4 ms high-resolution waitable timer flush loop so button press events arrive well inside
/// the G9N9N 0x011B post-HID ~15 ms BLE radio wake window.
/// </summary>
public sealed class G9N9NEtwReceiver : IDisposable
{
    private static readonly Guid BthPortProviderGuid = new("8a1f9517-3a8c-4a9e-a018-4f17a200f277");
    private const string SessionNamePrefix = "Koda_BthEtw_S";
    internal static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(4);

    private const byte HciEvent = 2;
    private const byte AclReceived = 3;
    private const byte AclSent = 4;
    private const ushort DefaultInputHandle = 0x0029;
    private const ushort ShortReportHandle = 0x0046;
    private const long ProbeGraceMs = 300;

    public event Action<ulong, G9N9NButton, bool>? ButtonEvent;
    public event Action<ulong>? DeviceDisconnected;
    public event Action<ulong>? SourceBound;
    public event Action<ulong>? RedactedPacketDetected;
    public event Action<string>? UnexpectedStop;

    private readonly object _lifecycleLock = new();
    private readonly object _stateLock = new();

    private string? _sessionName;
    private Guid _sessionGuid;
    private ulong _sessionHandle;
    private ulong _traceHandle = 0xFFFFFFFFFFFFFFFF;
    private Thread? _traceThread;
    private CancellationTokenSource? _flushCts;
    private EventRecordCallback? _callbackHolder;
    private IntPtr _logfileBuffer;
    private IntPtr _propertiesBuffer;
    private volatile bool _isRunning;
    private volatile bool _sawEvent402;

    // Single tracked G9N9N source state
    private ulong _address;
    private byte[] _probeRequest = [];
    private ushort _hidStart;
    private ushort _hidEnd;
    private HashSet<ushort> _excluded = [];
    private ushort? _pendingHandle;
    private ushort? _boundHandle;
    private ushort? _lockedAttrHandle;
    private ushort? _candidateProbeHandle;
    private bool _candidateConflict;
    private ushort? _fallbackHandle;
    private ulong _probeRound;
    private bool _probeActive;
    private bool _sawOutgoingProbeInRound;
    private bool _sawOutgoingProbeEver;
    private bool _completedProbeWithoutOutgoing;
    private long _probeEndedTick;
    private G9N9NButton _held = G9N9NButton.None;
    private bool _sawRedaction;
    private (ushort Conn, ushort Attr, G9N9NButton Button)? _pendingSingleTap;

    public bool IsRunning { get { lock (_lifecycleLock) return _isRunning; } }
    public bool IsBound { get { lock (_stateLock) return _boundHandle.HasValue; } }
    public bool SawPacketEvents => _sawEvent402;

    public bool Start(ulong address, Guid marker, EtwFilterHints hints)
    {
        lock (_lifecycleLock)
        {
            ConfigureTarget(address, marker, hints);
            if (_isRunning) return true;

            BthPortRegistry.EnsureConfigured();

            using var proc = Process.GetCurrentProcess();
            _sessionName = SessionNamePrefix + proc.SessionId;
            int propSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 1024;
            _propertiesBuffer = Marshal.AllocHGlobal(propSize);
            Marshal.Copy(new byte[propSize], 0, _propertiesBuffer, propSize);

            var prop = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER
                {
                    BufferSize = (uint)propSize,
                    Flags = 0x00020000,
                    Guid = Guid.NewGuid(),
                    ClientContext = 2
                },
                BufferSize = 64,
                MinimumBuffers = 4,
                MaximumBuffers = 16,
                LogFileMode = 0x00000100, // REAL_TIME_MODE
                FlushTimer = 1,
                LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
            };

            Marshal.StructureToPtr(prop, _propertiesBuffer, false);
            IntPtr nameDest = IntPtr.Add(_propertiesBuffer, (int)prop.LoggerNameOffset);
            char[] nameChars = (_sessionName + "\0").ToCharArray();
            Marshal.Copy(nameChars, 0, nameDest, nameChars.Length);

            uint err = StartTraceW(out _sessionHandle, _sessionName, _propertiesBuffer);
            if (err == 183) // ERROR_ALREADY_EXISTS
            {
                ControlTraceW(0, _sessionName, _propertiesBuffer, 1);
                Marshal.StructureToPtr(prop, _propertiesBuffer, false);
                Marshal.Copy(nameChars, 0, nameDest, nameChars.Length);
                err = StartTraceW(out _sessionHandle, _sessionName, _propertiesBuffer);
            }

            if (err != 0)
            {
                KodaLog.Warn("ETW", $"StartTraceW failed: Win32Error={err}");
                _sessionHandle = 0;
                FreeBuffers();
                return false;
            }

            Guid provider = BthPortProviderGuid;
            err = EnableTraceEx2(_sessionHandle, ref provider, 1, 4, 0x8000000000000000UL, 0, 0, IntPtr.Zero);
            if (err != 0)
            {
                KodaLog.Warn("ETW", $"EnableTraceEx2 failed: Win32Error={err}");
                Stop();
                return false;
            }

            _callbackHolder = OnEventRecord;
            var logfile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = Marshal.StringToHGlobalUni(_sessionName),
                LogFileMode = 0x10000000 | 0x00000100,
                CurrentEvent = new byte[368],
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callbackHolder)
            };
            _logfileBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<EVENT_TRACE_LOGFILEW>());
            Marshal.StructureToPtr(logfile, _logfileBuffer, false);

            _traceHandle = OpenTraceW(_logfileBuffer);
            if (_traceHandle == 0xFFFFFFFFFFFFFFFF)
            {
                KodaLog.Warn("ETW", $"OpenTraceW failed: Win32Error={Marshal.GetLastWin32Error()}");
                Stop();
                return false;
            }

            _sessionGuid = prop.Wnode.Guid;
            _isRunning = true;
            _traceThread = new Thread(RunTraceLoop) { Name = "Koda-ETW-Trace", IsBackground = true };
            _traceThread.Start();

            _flushCts = new CancellationTokenSource();
            StartFlushLoop(_sessionHandle, _sessionName, _sessionGuid, _flushCts.Token);

            KodaLog.Info("ETW", $"BthPort ETW receiver started ({_sessionName}, flush=4ms)");
            return true;
        }
    }

    public void ConfigureTarget(ulong address, Guid marker, EtwFilterHints hints)
    {
        byte[] req = [0x06, 0x01, 0x00, 0xFF, 0xFF, 0x00, 0x28, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var uuidSpan = req.AsSpan(7);
        marker.TryWriteBytes(uuidSpan, bigEndian: true, out _);
        uuidSpan.Reverse();

        lock (_stateLock)
        {
            _address = address;
            _probeRequest = req;
            _hidStart = hints.HidHandleStart;
            _hidEnd = hints.HidHandleEnd;
            _excluded = hints.ExcludedAttributes is { Length: > 0 } arr ? [.. arr] : [];
            ResetConnectionStateLocked();
        }
    }

    public void BeginProbe(ulong round)
    {
        lock (_stateLock)
        {
            _probeRound = round;
            _probeActive = true;
            _sawOutgoingProbeInRound = false;
            _candidateProbeHandle = null;
            _candidateConflict = false;
            _fallbackHandle = null;
            _probeEndedTick = 0;
        }
    }

    public void EndProbe(ulong round)
    {
        FlushNow();
        lock (_stateLock)
        {
            if (_probeRound != round) return;
            _probeActive = false;
            _probeEndedTick = Environment.TickCount64;
            if (!_sawOutgoingProbeInRound && !_pendingHandle.HasValue && !_sawOutgoingProbeEver)
                _completedProbeWithoutOutgoing = true;

            if (!_boundHandle.HasValue && !_pendingHandle.HasValue && _candidateProbeHandle is ushort cand && !_candidateConflict)
            {
                _fallbackHandle = cand;
                KodaLog.Info("ETW", $"Armed fallback ACL handle 0x{cand:X4} for 0x{_address:X12}");
            }
        }
    }

    private void ResetConnectionStateLocked()
    {
        _pendingHandle = null;
        _boundHandle = null;
        _lockedAttrHandle = null;
        _candidateProbeHandle = null;
        _candidateConflict = false;
        _fallbackHandle = null;
        _held = G9N9NButton.None;
        _sawRedaction = false;
        _pendingSingleTap = null;
    }

    private static void StartFlushLoop(ulong sessionHandle, string sessionName, Guid sessionGuid, CancellationToken ct)
    {
        int structSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int bufSize = structSize + (sessionName.Length + 1) * sizeof(char);
        var props = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER { BufferSize = (uint)bufSize, Guid = sessionGuid },
            LoggerNameOffset = (uint)structSize
        };
        IntPtr buffer = Marshal.AllocHGlobal(bufSize);

        bool started = HighResolutionDelay.TryRunPeriodicLoop(
            FlushInterval,
            () =>
            {
                Marshal.StructureToPtr(props, buffer, false);
                uint res = ControlTraceW(sessionHandle, null, buffer, 3);
                if (res == 0) return true;
                if (!ct.IsCancellationRequested) KodaLog.Warn("ETW", $"ETW flush failed: Win32Error={res}");
                return false;
            },
            ct,
            threadName: "Koda-ETW-Flush",
            onExit: () => Marshal.FreeHGlobal(buffer));

        if (!started)
        {
            Marshal.FreeHGlobal(buffer);
            _ = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(FlushInterval);
                IntPtr fb = Marshal.AllocHGlobal(bufSize);
                try
                {
                    while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    {
                        Marshal.StructureToPtr(props, fb, false);
                        if (ControlTraceW(sessionHandle, null, fb, 3) != 0) break;
                    }
                }
                catch (OperationCanceledException) { }
                finally { Marshal.FreeHGlobal(fb); }
            }, ct);
        }
    }

    private void FlushNow()
    {
        ulong handle;
        string? name;
        Guid guid;
        lock (_lifecycleLock)
        {
            if (!_isRunning || _sessionHandle == 0 || string.IsNullOrEmpty(_sessionName)) return;
            handle = _sessionHandle;
            name = _sessionName;
            guid = _sessionGuid;
        }
        int structSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int bufSize = structSize + (name.Length + 1) * sizeof(char);
        var props = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER { BufferSize = (uint)bufSize, Guid = guid },
            LoggerNameOffset = (uint)structSize
        };
        IntPtr buf = Marshal.AllocHGlobal(bufSize);
        try
        {
            Marshal.StructureToPtr(props, buf, false);
            ControlTraceW(handle, null, buf, 3);
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private void RunTraceLoop()
    {
        ulong handle = _traceHandle;
        if (handle is 0 or 0xFFFFFFFFFFFFFFFF) return;
        ulong[] handles = [handle];
        var cb = _callbackHolder;
        uint res = ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
        GC.KeepAlive(cb);
        if (res != 0 && res != 1223 && _isRunning)
        {
            _isRunning = false;
            KodaLog.Warn("ETW", $"ProcessTrace exited unexpectedly: Win32Error={res}");
            UnexpectedStop?.Invoke($"Win32Error={res}");
        }
    }

    private void OnEventRecord(IntPtr pRecord)
    {
        if (pRecord == IntPtr.Zero || !_isRunning) return;
        try
        {
            var header = Marshal.PtrToStructure<EVENT_HEADER>(pRecord);
            if (header.ProviderId != BthPortProviderGuid || header.EventDescriptor.Id != 402) return;
            if (!_sawEvent402)
            {
                _sawEvent402 = true;
                KodaLog.Info("ETW", $"Receiving BthPort Event 402 packets (v{header.EventDescriptor.Version})");
            }

            var kind = ReadEventProperty(pRecord, "BIP_Type");
            if (kind is { Length: 1 })
            {
                if (kind[0] is not (HciEvent or AclReceived or AclSent)) return;
                var data = ReadEventProperty(pRecord, "BIP_Data");
                var lenBytes = ReadEventProperty(pRecord, "BIP_DataLen");
                if (data != null && lenBytes is { Length: 4 } && BinaryPrimitives.ReadUInt32LittleEndian(lenBytes) == data.Length)
                {
                    ProcessPacket(kind[0], data);
                    return;
                }
            }

            if (header.EventDescriptor.Version != 0) return;
            var rec = Marshal.PtrToStructure<EVENT_RECORD>(pRecord);
            if (rec.UserDataLength <= 8 || rec.UserData == IntPtr.Zero) return;
            byte[] raw = new byte[rec.UserDataLength];
            Marshal.Copy(rec.UserData, raw, 0, raw.Length);
            uint declared = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4));
            if (declared == raw.Length - 8)
                ProcessPacket(raw[3], raw.AsSpan(8));
        }
        catch (Exception ex)
        {
            KodaLog.Warn("ETW", $"Event parse error: {ex.Message}");
        }
    }

    internal void ProcessPacket(byte kind, ReadOnlySpan<byte> packet)
    {
        if (kind == HciEvent)
        {
            if (packet is [0x05, 0x04, 0x00, _, _, _, ..])
            {
                ushort discHandle = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(packet[3..]) & 0x0FFF);
                ulong? discAddr = null;
                lock (_stateLock)
                {
                    if (_pendingHandle == discHandle) _pendingHandle = null;
                    if (_fallbackHandle == discHandle) _fallbackHandle = null;
                    if (_candidateProbeHandle == discHandle) { _candidateProbeHandle = null; _candidateConflict = false; }
                    if (_pendingSingleTap?.Conn == discHandle) _pendingSingleTap = null;
                    if (_boundHandle == discHandle)
                    {
                        discAddr = _address;
                        ResetConnectionStateLocked();
                    }
                }
                if (discAddr.HasValue) DeviceDisconnected?.Invoke(discAddr.Value);
            }
            return;
        }

        if (kind is not (AclSent or AclReceived)) return;
        if (!TryExtractAtt(packet, out ushort conn, out var att, out bool incomplete, out int expectedLen)) return;

        if (kind == AclSent)
        {
            if (incomplete) return;
            lock (_stateLock)
            {
                if (_address != 0 && _probeRequest.Length > 0 && att.SequenceEqual(_probeRequest))
                {
                    _pendingHandle = conn;
                    _sawOutgoingProbeInRound = true;
                    _sawOutgoingProbeEver = true;
                    _candidateProbeHandle = null;
                    _candidateConflict = false;
                    _fallbackHandle = null;
                    _pendingSingleTap = null;
                }
            }
            return;
        }

        ulong? boundAddr = null;
        ulong? redactedAddr = null;
        ulong btnAddr = 0;
        G9N9NButton e1 = G9N9NButton.None, e2 = G9N9NButton.None;
        bool e1Down = false, e2Down = false;

        lock (_stateLock)
        {
            if (_address == 0) return;

            bool isPending = _pendingHandle == conn;
            bool isBound = _boundHandle == conn;
            bool isFallback = !isPending && !isBound && _fallbackHandle == conn && !_boundHandle.HasValue;

            // Track incoming ATT FindByTypeValue response when OS omits outgoing ACL
            if (!isPending && !isBound && !incomplete && !_boundHandle.HasValue && !_sawOutgoingProbeInRound)
            {
                bool inProbeWindow = _probeActive || (_probeEndedTick > 0 && Environment.TickCount64 - _probeEndedTick <= ProbeGraceMs);
                if (inProbeWindow && (att is [0x01, 0x06, _, _, _] or [0x07, ..]))
                {
                    if (!_candidateProbeHandle.HasValue) _candidateProbeHandle = conn;
                    else if (_candidateProbeHandle != conn) { _candidateConflict = true; _fallbackHandle = null; isFallback = false; }

                    if (!_probeActive && !_candidateConflict && _candidateProbeHandle == conn)
                    {
                        _fallbackHandle = conn;
                        isFallback = true;
                    }
                }
            }

            // Direct probe response binding
            if (isPending && !incomplete && (att is [0x01, 0x06, _, _, _] or [0x07, ..]))
            {
                BindLocked(conn, $"ATT 0x{att[0]:X2}");
                boundAddr = _address;
                goto Dispatch;
            }

            if (att.Length < 3 || att[0] is not (0x1B or 0x1D)) goto Dispatch;
            ushort attr = BinaryPrimitives.ReadUInt16LittleEndian(att[1..]);
            var report = att[3..];

            if (!IsAllowedAttributeLocked(attr)) goto Dispatch;

            if (incomplete)
            {
                if (report.IsEmpty && (isBound || isFallback) && expectedLen is 1 or 2 or 3 or 8)
                {
                    if (!_sawRedaction)
                    {
                        _sawRedaction = true;
                        KodaLog.Warn("ETW", $"Windows redacted button report payload (attr=0x{attr:X4}, expected={expectedLen})");
                    }
                    RecordEdgesLocked(G9N9NButton.None, false, ref btnAddr, ref e1, ref e1Down, ref e2, ref e2Down);
                    redactedAddr = _address;
                }
                goto Dispatch;
            }

            bool parsed = G9N9NProtocol.TryParseReport(report, out var button, out bool isDown);
            if (!parsed) goto Dispatch;

            if (isPending && isDown)
            {
                BindLocked(conn, "button notification");
                boundAddr = _address;
                isBound = true;
            }
            else if (isFallback && isDown)
            {
                BindLocked(conn, "probe fallback + button");
                boundAddr = _address;
                isBound = true;
            }
            else if (!isBound && !_sawOutgoingProbeEver && _completedProbeWithoutOutgoing && !_probeActive)
            {
                // Single-remote press+release auto-bind fallback
                if (isDown && button != G9N9NButton.None)
                {
                    _pendingSingleTap = (conn, attr, button);
                    goto Dispatch;
                }
                if (!isDown && _pendingSingleTap is { } tap && tap.Conn == conn && tap.Attr == attr)
                {
                    BindLocked(conn, "single-remote press+release");
                    boundAddr = _address;
                    _pendingSingleTap = null;
                    if (attr == DefaultInputHandle && !_lockedAttrHandle.HasValue) _lockedAttrHandle = DefaultInputHandle;
                    btnAddr = _address;
                    e1 = tap.Button; e1Down = true;
                    e2 = tap.Button; e2Down = false;
                    goto Dispatch;
                }
            }

            if (!isBound) goto Dispatch;

            if (isDown && attr == DefaultInputHandle && !_lockedAttrHandle.HasValue)
                _lockedAttrHandle = DefaultInputHandle;

            RecordEdgesLocked(button, isDown, ref btnAddr, ref e1, ref e1Down, ref e2, ref e2Down);
        }

    Dispatch:
        if (boundAddr.HasValue) SourceBound?.Invoke(boundAddr.Value);
        if (e1 != G9N9NButton.None) ButtonEvent?.Invoke(btnAddr, e1, e1Down);
        if (e2 != G9N9NButton.None) ButtonEvent?.Invoke(btnAddr, e2, e2Down);
        if (redactedAddr.HasValue) RedactedPacketDetected?.Invoke(redactedAddr.Value);
    }

    private void BindLocked(ushort conn, string via)
    {
        if (_boundHandle != conn)
        {
            _lockedAttrHandle = null;
            _held = G9N9NButton.None;
        }
        _boundHandle = conn;
        _pendingHandle = null;
        _fallbackHandle = null;
        KodaLog.Info("ETW", $"Bound G9N9N 0x{_address:X12} -> ACL 0x{conn:X4} ({via})");
    }

    private bool IsAllowedAttributeLocked(ushort attr)
    {
        if (_excluded.Contains(attr)) return false;
        if (_lockedAttrHandle is ushort locked) return attr == locked;
        if (_hidStart > 0 && _hidEnd >= _hidStart) return attr >= _hidStart && attr <= _hidEnd;
        return attr is DefaultInputHandle or ShortReportHandle;
    }

    private void RecordEdgesLocked(
        G9N9NButton btn, bool isDown,
        ref ulong addr, ref G9N9NButton e1, ref bool e1Down, ref G9N9NButton e2, ref bool e2Down)
    {
        var next = isDown ? btn : G9N9NButton.None;
        var prev = _held;
        if (next == prev) return;
        _held = next;
        addr = _address;
        if (prev != G9N9NButton.None) { e1 = prev; e1Down = false; }
        if (next != G9N9NButton.None)
        {
            if (e1 == G9N9NButton.None) { e1 = next; e1Down = true; }
            else { e2 = next; e2Down = true; }
        }
    }

    internal static bool TryExtractAtt(ReadOnlySpan<byte> packet, out ushort conn, out ReadOnlySpan<byte> att, out bool incomplete, out int expectedLen)
    {
        conn = 0; att = default; incomplete = false; expectedLen = 0;
        if (packet.Length < 8) return false;
        ushort hdr = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        conn = (ushort)(hdr & 0x0FFF);
        if (conn > 0x0EFF || (hdr & 0xD000) != 0) return false;

        int aclLen = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
        int l2Len = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
        if (aclLen != l2Len + 4) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]) != 4) return false;

        int avail = packet.Length - 8;
        incomplete = avail < l2Len;
        att = incomplete ? packet[8..] : packet.Slice(8, l2Len);
        expectedLen = l2Len >= 3 ? l2Len - 3 : 0;
        if (incomplete && !(l2Len is 4 or 5 or 6 or 11 && att.Length == 3)) return false;
        return !att.IsEmpty;
    }

    private static byte[]? ReadEventProperty(IntPtr pRecord, string name)
    {
        IntPtr pName = Marshal.StringToHGlobalUni(name);
        try
        {
            var desc = new PROPERTY_DATA_DESCRIPTOR
            {
                PropertyName = (ulong)pName.ToInt64(),
                ArrayIndex = 0xFFFFFFFF
            };
            if (TdhGetPropertySize(pRecord, 0, IntPtr.Zero, 1, ref desc, out uint size) == 0 && size is > 0 and <= 65536)
            {
                IntPtr pBuf = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (TdhGetProperty(pRecord, 0, IntPtr.Zero, 1, ref desc, size, pBuf) == 0)
                    {
                        byte[] data = new byte[size];
                        Marshal.Copy(pBuf, data, 0, (int)size);
                        return data;
                    }
                }
                finally { Marshal.FreeHGlobal(pBuf); }
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(pName); }
        return null;
    }

    public void Stop()
    {
        Thread? thread;
        IntPtr logfile;
        IntPtr props;
        EventRecordCallback? cb;

        lock (_lifecycleLock)
        {
            _isRunning = false;
            try { _flushCts?.Cancel(); } catch { }
            _flushCts = null;

            if (_traceHandle is not (0 or 0xFFFFFFFFFFFFFFFF))
            {
                CloseTrace(_traceHandle);
                _traceHandle = 0xFFFFFFFFFFFFFFFF;
            }
            if (_sessionHandle != 0)
            {
                if (_propertiesBuffer != IntPtr.Zero && !string.IsNullOrEmpty(_sessionName))
                    ControlTraceW(_sessionHandle, _sessionName, _propertiesBuffer, 1);
                _sessionHandle = 0;
            }

            thread = _traceThread; _traceThread = null;
            logfile = _logfileBuffer; _logfileBuffer = IntPtr.Zero;
            props = _propertiesBuffer; _propertiesBuffer = IntPtr.Zero;
            cb = _callbackHolder; _callbackHolder = null;
        }

        bool exited = thread == null || !thread.IsAlive || thread.Join(2000);
        if (exited) FreeUnmanaged(logfile, props);
        GC.KeepAlive(cb);
    }

    private void FreeBuffers()
    {
        FreeUnmanaged(_logfileBuffer, _propertiesBuffer);
        _logfileBuffer = IntPtr.Zero;
        _propertiesBuffer = IntPtr.Zero;
        _callbackHolder = null;
    }

    private static void FreeUnmanaged(IntPtr logfile, IntPtr props)
    {
        if (logfile != IntPtr.Zero)
        {
            var lf = Marshal.PtrToStructure<EVENT_TRACE_LOGFILEW>(logfile);
            if (lf.LoggerName != IntPtr.Zero) Marshal.FreeHGlobal(lf.LoggerName);
            Marshal.FreeHGlobal(logfile);
        }
        if (props != IntPtr.Zero) Marshal.FreeHGlobal(props);
    }

    public void Dispose() => Stop();

    #region ETW P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public uint KernelTime;
        public uint UserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        public IntPtr LogFileName;
        public IntPtr LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint LogFileMode;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 368)]
        public byte[] CurrentEvent;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public uint BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTY_DATA_DESCRIPTOR
    {
        public ulong PropertyName;
        public uint ArrayIndex;
        public uint Reserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(IntPtr pEventRecord);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint StartTraceW(out ulong pSessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ControlTraceW(ulong sessionHandle, string? sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(IntPtr pLogFile);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("tdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint TdhGetPropertySize(IntPtr pEvent, uint ctxCount, IntPtr pCtx, uint propCount, ref PROPERTY_DATA_DESCRIPTOR pDesc, out uint pSize);

    [DllImport("tdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint TdhGetProperty(IntPtr pEvent, uint ctxCount, IntPtr pCtx, uint propCount, ref PROPERTY_DATA_DESCRIPTOR pDesc, uint size, IntPtr pBuffer);

    #endregion
}
