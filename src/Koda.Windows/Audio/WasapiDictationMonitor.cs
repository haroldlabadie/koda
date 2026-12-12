using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Koda.Core.Config;
using Koda.Core.Interfaces;

namespace Koda.Windows.Audio;

/// <summary>
/// Inspects Windows WASAPI capture sessions to determine whether the configured
/// dictation engine (e.g. WeChat Input Method / Doubao / Windows Dictation) is
/// actively capturing audio, preventing toggle-shortcut state inversion.
/// </summary>
public sealed class WasapiDictationMonitor : IDictationStateMonitor
{
    private const string CableCaptureHint = "CABLE Output";

    public DictationCaptureSnapshot Probe(DictationEngine engine)
    {
        if (engine == DictationEngine.Custom)
            return default;

        try
        {
            uint selfPid = (uint)Environment.ProcessId;
            bool engineActiveAny = false;
            bool engineActiveOnCable = false;
            bool anyActiveOnCable = false;
            bool enginePresent = false;
            Dictionary<uint, string?>? pidNameCache = null;

            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);

            foreach (var device in devices)
            {
                using (device)
                {
                    try
                    {
                        bool isCable = IsVbCableCaptureDevice(device.FriendlyName);
                        var sessions = device.AudioSessionManager.Sessions;
                        for (int i = 0; i < sessions.Count; i++)
                        {
                            using var session = sessions[i];
                            uint pid = session.GetProcessID;
                            if (pid == 0 || pid == selfPid) continue;

                            bool isActive = session.State == AudioSessionState.AudioSessionStateActive;
                            if (isCable && isActive)
                                anyActiveOnCable = true;

                            string identifier = SafeGetSessionIdentifier(session);
                            string displayName = SafeGetDisplayName(session);
                            bool matched = MatchesEngineText(engine, identifier) || MatchesEngineText(engine, displayName);

                            if (!matched)
                            {
                                pidNameCache ??= new Dictionary<uint, string?>();
                                if (!pidNameCache.TryGetValue(pid, out string? procName))
                                {
                                    procName = TryGetProcessName(pid);
                                    pidNameCache[pid] = procName;
                                }
                                matched = MatchesEngineText(engine, procName);
                            }

                            if (!matched) continue;

                            enginePresent = true;
                            if (isActive)
                            {
                                engineActiveAny = true;
                                if (isCable) engineActiveOnCable = true;
                            }
                        }
                    }
                    catch
                    {
                        // Individual endpoint may become unavailable during hotplug; continue scanning others.
                    }
                }
            }

            if (!enginePresent)
            {
                enginePresent = IsEngineProcessRunning(engine);
            }

            return new DictationCaptureSnapshot(
                Supported: true,
                EngineActiveAny: engineActiveAny,
                EngineActiveOnCable: engineActiveOnCable,
                AnyActiveOnCable: anyActiveOnCable,
                EnginePresent: enginePresent);
        }
        catch
        {
            return default;
        }
    }

    internal static bool IsVbCableCaptureDevice(string? friendlyName) =>
        !string.IsNullOrEmpty(friendlyName) &&
        friendlyName.Contains(CableCaptureHint, StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesEngineText(DictationEngine engine, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        return engine switch
        {
            DictationEngine.WeChatInput =>
                text.Contains("wetype", StringComparison.OrdinalIgnoreCase),
            DictationEngine.DoubaoInput =>
                text.Contains("doubao", StringComparison.OrdinalIgnoreCase),
            DictationEngine.WindowsDictation =>
                text.Contains("textinputhost", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("voiceaccess", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("speechruntime", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool IsEngineProcessRunning(DictationEngine engine)
    {
        ReadOnlySpan<string> names = engine switch
        {
            DictationEngine.WeChatInput => ["wetype_update", "wetype_server", "wetype_renderer", "wetype_service"],
            DictationEngine.DoubaoInput => ["DoubaoIME", "Doubao"],
            DictationEngine.WindowsDictation => ["TextInputHost", "VoiceAccess", "SpeechRuntime"],
            _ => []
        };

        foreach (string name in names)
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                bool found = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (found) return true;
            }
            catch { }
        }
        return false;
    }

    private static string SafeGetSessionIdentifier(AudioSessionControl session)
    {
        try { return session.GetSessionIdentifier ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeGetDisplayName(AudioSessionControl session)
    {
        try { return session.DisplayName ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string? TryGetProcessName(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}
