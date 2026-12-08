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

    public ButtonBinding GetOrCreateBinding(G9N9NButton button)
    {
        var existing = Bindings.FirstOrDefault(b => b.Button == button);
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
                }
            }
            catch (Exception ex)
            {
                KodaLog.Warn("ConfigStore", $"Failed to load config, falling back to defaults: {ex.Message}");
            }

            Current = new KodaConfig();
            return Current;
        }
    }

    public bool Save()
    {
        lock (_lock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = FilePath + ".tmp";
                string json = JsonSerializer.Serialize(Current, JsonOptions);
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                KodaLog.Error("ConfigStore", "Failed to save config", ex);
                return false;
            }
        }

        Saved?.Invoke();
        return true;
    }

    public void Update(Action<KodaConfig> mutate, bool save = true)
    {
        lock (_lock)
        {
            mutate(Current);
        }
        if (save) Save();
    }

    private static void EnsureBindingsComplete(KodaConfig config)
    {
        config.Voice ??= new VoiceProfile();
        config.Bindings ??= [];
        var defaults = KodaConfig.CreateDefaultBindings();
        foreach (var def in defaults)
        {
            if (config.Bindings.All(b => b.Button != def.Button))
                config.Bindings.Add(def);
        }
    }
}
