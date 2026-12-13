using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Koda.Core.Diagnostics;
using Koda.Core.Mapping;
using Koda.Core.Protocol;

namespace Koda.Core.Config;

public enum AppThemeMode
{
    Dark,
    Light
}

public enum AppLanguage
{
    ZhCn,
    EnUs
}

public enum DictationEngine
{
    WeChatInput,
    DoubaoInput,
    WindowsDictation,
    Custom
}

public enum DictationTriggerStyle
{
    ClickToToggle,
    HoldToTalk
}

public sealed class VoiceProfile
{
    public DictationEngine Engine { get; set; } = DictationEngine.WeChatInput;
    public DictationTriggerStyle TriggerStyle { get; set; } = DictationTriggerStyle.ClickToToggle;
    public string Shortcut { get; set; } = "Shift+Ctrl+Win";
    public NativeVoiceMode NativeVoiceMode { get; set; } = NativeVoiceMode.SmartToggle;
    public int HoldThresholdMs { get; set; } = 550;
    public double GainDb { get; set; } = 10.0;
    public int AutoStopMinutes { get; set; } = 5;
    public bool AutoRecoverSilentStream { get; set; } = true;
}

public sealed class RemoteRecord
{
    public ulong BluetoothAddress { get; set; }
    public string Name { get; set; } = "Chromecast Remote";
    public ushort? ProductVersion { get; set; }
    public string? FirmwareRevision { get; set; }
    public string? Manufacturer { get; set; }

    [JsonIgnore]
    public string FormattedAddress
    {
        get
        {
            if (BluetoothAddress == 0) return "未绑定";
            byte[] b = BitConverter.GetBytes(BluetoothAddress);
            return $"{b[5]:X2}:{b[4]:X2}:{b[3]:X2}:{b[2]:X2}:{b[1]:X2}:{b[0]:X2}";
        }
    }
}

public sealed class KodaConfig
{
    public static AppLanguage DefaultLanguage() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.ZhCn
            : AppLanguage.EnUs;

    public int SchemaVersion { get; set; } = 1;
    public AppThemeMode Theme { get; set; } = AppThemeMode.Dark;
    public AppLanguage Language { get; set; } = DefaultLanguage();
    public bool CustomMappingEnabled { get; set; } = true;
    public bool LaunchAtStartup { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public RemoteRecord? Remote { get; set; }
    public VoiceProfile Voice { get; set; } = new();
    public List<ButtonBinding> Bindings { get; set; } = CreateDefaultBindings();

    public ButtonBinding FindBindingOrDefault(G9N9NButton button) =>
        Bindings.FirstOrDefault(b => b != null && b.Button == button) ?? new ButtonBinding { Button = button };

    public ButtonBinding GetOrCreateBinding(G9N9NButton button)
    {
        var existing = Bindings.FirstOrDefault(b => b != null && b.Button == button);
        if (existing != null) return existing;
        var created = new ButtonBinding { Button = button };
        Bindings.Add(created);
        return created;
    }

    public static List<ButtonBinding> CreateDefaultBindings()
    {
        static ButtonBinding B(G9N9NButton btn, ActionKind single, ActionKind longPress = ActionKind.None, ActionKind dbl = ActionKind.None) => new()
        {
            Button = btn,
            SingleClick = new ActionSpec { Kind = single },
            DoubleClick = new ActionSpec { Kind = dbl },
            LongPress = new ActionSpec { Kind = longPress }
        };

        return
        [
            B(G9N9NButton.Netflix, ActionKind.SmartVoice),
            B(G9N9NButton.YouTube, ActionKind.PreviousTrack, ActionKind.None, ActionKind.NextTrack),
            B(G9N9NButton.Up, ActionKind.ArrowUp, ActionKind.RepeatSingleClick),
            B(G9N9NButton.Down, ActionKind.ArrowDown, ActionKind.RepeatSingleClick),
            B(G9N9NButton.Left, ActionKind.ArrowLeft, ActionKind.RepeatSingleClick),
            B(G9N9NButton.Right, ActionKind.ArrowRight, ActionKind.RepeatSingleClick),
            B(G9N9NButton.Ok, ActionKind.Enter, ActionKind.CtrlEnter),
            B(G9N9NButton.Back, ActionKind.Escape),
            B(G9N9NButton.Home, ActionKind.TaskView),
            B(G9N9NButton.Mute, ActionKind.VolumeMute),
            B(G9N9NButton.Power, ActionKind.Backspace, ActionKind.RepeatSingleClick),
            B(G9N9NButton.Input, ActionKind.PlayPause),
            B(G9N9NButton.VolumeUp, ActionKind.VolumeUp, ActionKind.RepeatSingleClick),
            B(G9N9NButton.VolumeDown, ActionKind.VolumeDown, ActionKind.RepeatSingleClick)
        ];
    }
}

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _lock = new();
    public string FilePath { get; }
    public KodaConfig Current { get; private set; }
    public event Action? Saved;
    public event Action<string>? SaveFailed;

    public ConfigStore(string? customPath = null)
    {
        FilePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Koda",
            "config.json");
        Current = Load();
    }

    public KodaConfig Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    var loaded = JsonSerializer.Deserialize<KodaConfig>(json, JsonOptions);
                    if (loaded != null)
                    {
                        EnsureBindingsComplete(loaded);
                        Current = loaded;
                        return Current;
                    }
                    BackupCorruptFile();
                }
            }
            catch (JsonException ex)
            {
                KodaLog.Warn("ConfigStore", $"Config JSON is corrupt, backing up and falling back to defaults: {ex.Message}");
                BackupCorruptFile();
            }
            catch (Exception ex)
            {
                KodaLog.Warn("ConfigStore", $"Failed to load config, falling back to defaults: {ex.Message}");
            }

            Current = new KodaConfig();
            return Current;
        }
    }

    public ButtonBinding ReadBinding(G9N9NButton button)
    {
        lock (_lock)
        {
            var found = Current.FindBindingOrDefault(button);
            return CloneBinding(found);
        }
    }

    public List<ButtonBinding> ReadBindingsSnapshot()
    {
        lock (_lock)
        {
            return Current.Bindings
                .Where(b => b != null)
                .Select(CloneBinding)
                .ToList();
        }
    }

    public bool Save()
    {
        bool saved;
        string? error;
        lock (_lock)
        {
            saved = SaveLocked(out error);
        }

        if (saved)
            RaiseSaved();
        else if (error != null)
            RaiseSaveFailed(error);
        return saved;
    }

    public bool Update(Action<KodaConfig> mutate, bool save = true)
    {
        bool saved = true;
        string? error = null;
        lock (_lock)
        {
            mutate(Current);
            EnsureBindingsNormalized(Current);
            if (save)
                saved = SaveLocked(out error);
        }

        // Current is already mutated in memory; always notify subscribers so live
        // services and UI stay synchronized even if disk persistence fails.
        RaiseSaved();
        if (save && !saved)
            RaiseSaveFailed(error ?? "Unknown error");
        return saved;
    }

    private bool SaveLocked(out string? error)
    {
        error = null;
        string? tmp = null;
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmp = Path.Combine(
                string.IsNullOrEmpty(dir) ? "." : dir,
                $"{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
            string json = JsonSerializer.Serialize(Current, JsonOptions);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, FilePath, overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            KodaLog.Error("ConfigStore", "Failed to save config", ex);
            return false;
        }
        finally
        {
            if (tmp != null)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private void BackupCorruptFile()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Copy(FilePath, FilePath + ".corrupt", overwrite: true);
        }
        catch { }
    }

    private void RaiseSaved()
    {
        var handlers = Saved;
        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { KodaLog.Warn("ConfigStore", $"Saved subscriber error: {ex.Message}"); }
        }
    }

    private void RaiseSaveFailed(string error)
    {
        var handlers = SaveFailed;
        if (handlers is null) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(error); }
            catch (Exception ex) { KodaLog.Warn("ConfigStore", $"SaveFailed subscriber error: {ex.Message}"); }
        }
    }

    private static ButtonBinding CloneBinding(ButtonBinding src) => new()
    {
        Button = src.Button,
        SingleClick = CloneSpec(src.SingleClick),
        DoubleClick = CloneSpec(src.DoubleClick),
        LongPress = CloneSpec(src.LongPress)
    };

    private static ActionSpec CloneSpec(ActionSpec? src) => src is null
        ? ActionSpec.Empty
        : new ActionSpec
        {
            Kind = src.Kind,
            Shortcut = src.Shortcut,
            Text = src.Text,
            Url = src.Url
        };

    private static void EnsureBindingsNormalized(KodaConfig config)
    {
        config.Voice ??= new VoiceProfile();
        config.Bindings ??= [];
        var seen = new HashSet<G9N9NButton>();
        var cleaned = new List<ButtonBinding>(config.Bindings.Count);
        foreach (var item in config.Bindings)
        {
            if (item is null || item.Button == G9N9NButton.None) continue;
            if (!seen.Add(item.Button)) continue;
            item.SingleClick ??= ActionSpec.Empty;
            item.DoubleClick ??= ActionSpec.Empty;
            item.LongPress ??= ActionSpec.Empty;
            cleaned.Add(item);
        }
        config.Bindings = cleaned;
    }

    private static void EnsureBindingsComplete(KodaConfig config)
    {
        EnsureBindingsNormalized(config);
        var defaults = KodaConfig.CreateDefaultBindings();
        foreach (var def in defaults)
        {
            if (config.Bindings.All(b => b.Button != def.Button))
                config.Bindings.Add(def);
        }
    }
}
