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
    private static readonly object FileLock = new();
    private static readonly ConcurrentQueue<LogEntry> Ring = new();
    private static string? _logPath;
    private static bool _enabled = true;

    public static string LogFilePath => _logPath ?? ResolveDefaultPath();

    public static event Action<LogEntry>? EntryAdded;

    public static void Initialize(string? customDirectory = null, bool enabled = true)
    {
        _enabled = enabled;
        string dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Koda",
            "logs");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "koda.log");
        TrimIfOversized(_logPath);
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

        EntryAdded?.Invoke(entry);

        if (!_enabled) return;

        string line = $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [T{Environment.CurrentManagedThreadId:D2}] [{source}] {message}{Environment.NewLine}";
        lock (FileLock)
        {
            try
            {
                string path = _logPath ?? ResolveDefaultPath();
                string? parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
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

    private static void TrimIfOversized(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 4 * 1024 * 1024) return;
            string backup = path + ".prev";
            File.Move(path, backup, overwrite: true);
        }
        catch { }
    }
}
