using System.Collections.Concurrent;
using System.Text;

namespace Koda.Core.Diagnostics;

public readonly record struct LogEntry(DateTime Timestamp, string Level, string Source, string Message);

public sealed record VoiceSessionTelemetry(
    DateTime StartedAt,
    int OpenLatencyMs,
    int CloseLatencyMs,
    int DurationMs,
    long AudioPackets,
    float PeakLevel,
    int Renewals,
    string TriggerSource,
    bool HadSilenceWarning,
    float RawSpeechPeak = 0f);

public static class KodaLog
{
    private const int MaxRingEntries = 200;
    private const long MaxLogFileBytes = 4 * 1024 * 1024;
    private const int TrimCheckInterval = 256;
    private static readonly object FileLock = new();
    private static readonly ConcurrentQueue<LogEntry> Ring = new();
    private static volatile string? _logPath;
    private static volatile bool _enabled = true;
    private static int _writesSinceTrim;

    public static string LogFilePath => _logPath ?? ResolveDefaultPath();

    public static event Action<LogEntry>? EntryAdded;

    public static void Initialize(string? customDirectory = null, bool enabled = true)
    {
        string dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Koda",
            "logs");
        string path = Path.Combine(dir, "koda.log");
        lock (FileLock)
        {
            _enabled = enabled;
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch { }
            _logPath = path;
            _writesSinceTrim = 0;
            TrimIfOversizedLocked(path);
        }
    }

    public static void Info(string source, string message) => Write("INFO", source, message);
    public static void Warn(string source, string message) => Write("WARN", source, message);
    public static void Error(string source, string message, Exception? ex = null) =>
        Write("ERR ", source, ex is null ? message : $"{message} — {ex.GetType().Name}: {ex.Message}");

    public static IReadOnlyList<LogEntry> Snapshot() => Ring.ToArray();

    private static void Write(string level, string source, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, source, message);
        Ring.Enqueue(entry);
        while (Ring.Count > MaxRingEntries)
            Ring.TryDequeue(out _);

        var handlers = EntryAdded;
        if (handlers is not null)
        {
            foreach (Action<LogEntry> handler in handlers.GetInvocationList())
            {
                try { handler(entry); }
                catch { /* Logging callbacks must never crash audio or input hot paths. */ }
            }
        }

        if (!_enabled) return;

        string line = $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [T{Environment.CurrentManagedThreadId:D2}] [{source}] {message}{Environment.NewLine}";
        lock (FileLock)
        {
            if (!_enabled) return;
            try
            {
                string path = _logPath ?? ResolveDefaultPath();
                string? parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                if (++_writesSinceTrim >= TrimCheckInterval)
                {
                    _writesSinceTrim = 0;
                    TrimIfOversizedLocked(path);
                }
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash audio or input hot paths.
            }
        }
    }

    private static string ResolveDefaultPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "Koda", "logs", "koda.log");
    }

    private static void TrimIfOversizedLocked(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxLogFileBytes) return;
            string backup = path + ".prev";
            File.Move(path, backup, overwrite: true);
        }
        catch { }
    }
}
