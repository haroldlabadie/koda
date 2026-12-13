using System.IO;
using System.Windows.Input;
using Koda.App.Services;
using Koda.Core.Config;
using Koda.Core.Localization;
using Koda.Core.Mapping;
using Koda.Core.Protocol;
using Koda.Windows.Input;
using Koda.Windows.Integration;
using Xunit;

namespace Koda.Tests;

[CollectionDefinition("Localization", DisableParallelization = true)]
public sealed class LocalizationCollectionDefinition;

[Collection("Localization")]
public sealed class MappingAndConfigTests
{
    private sealed class FakeScheduler
    {
        private sealed class TimerItem
        {
            public int FireAt;
            public required Action Callback;
            public bool Cancelled;
        }

        private readonly List<TimerItem> _items = [];
        public int NowMs { get; private set; }

        public Action Schedule(int delayMs, Action callback)
        {
            var item = new TimerItem { FireAt = NowMs + delayMs, Callback = callback };
            _items.Add(item);
            return () => item.Cancelled = true;
        }

        public void Advance(int ms)
        {
            int target = NowMs + ms;
            while (true)
            {
                var next = _items
                    .Where(i => !i.Cancelled && i.FireAt <= target)
                    .OrderBy(i => i.FireAt)
                    .FirstOrDefault();
                if (next is null) break;
                _items.Remove(next);
                NowMs = next.FireAt;
                next.Callback();
            }
            NowMs = target;
        }
    }

    [Fact]
    public void GestureEngine_FiresSingleImmediatelyWhenNoDoubleOrLong()
    {
        var sched = new FakeScheduler();
        var fired = new List<ActionKind>();
        var engine = new GestureEngine(sched.Schedule, (_, spec) => fired.Add(spec.Kind));

        var binding = new ButtonBinding
        {
            Button = G9N9NButton.Back,
            SingleClick = new ActionSpec { Kind = ActionKind.Escape }
        };

        engine.HandleDown(binding);
        Assert.Equal([ActionKind.Escape], fired);

        engine.HandleUp(G9N9NButton.Back);
        Assert.Single(fired);
    }

    [Fact]
    public void GestureEngine_DistinguishesSingleDoubleAndLongPress()
    {
        var sched = new FakeScheduler();
        var fired = new List<ActionKind>();
        var engine = new GestureEngine(sched.Schedule, (_, spec) => fired.Add(spec.Kind));

        var binding = new ButtonBinding
        {
            Button = G9N9NButton.YouTube,
            SingleClick = new ActionSpec { Kind = ActionKind.PreviousTrack },
            DoubleClick = new ActionSpec { Kind = ActionKind.NextTrack },
            LongPress = new ActionSpec { Kind = ActionKind.PlayPause }
        };

        // Single click resolves after double-click window
        engine.HandleDown(binding);
        sched.Advance(100);
        engine.HandleUp(G9N9NButton.YouTube);
        Assert.Empty(fired);
        sched.Advance(GestureEngine.DoubleClickWindowMs);
        Assert.Equal([ActionKind.PreviousTrack], fired);

        // Double click cancels single and fires immediately on 2nd down
        fired.Clear();
        engine.HandleDown(binding);
        sched.Advance(60);
        engine.HandleUp(G9N9NButton.YouTube);
        sched.Advance(100);
        engine.HandleDown(binding);
        Assert.Equal([ActionKind.NextTrack], fired);
        engine.HandleUp(G9N9NButton.YouTube);
        sched.Advance(500);
        Assert.Single(fired);

        // Long press fires at threshold and suppresses release
        fired.Clear();
        engine.HandleDown(binding);
        sched.Advance(GestureEngine.LongPressThresholdMs);
        Assert.Equal([ActionKind.PlayPause], fired);
        engine.HandleUp(G9N9NButton.YouTube);
        sched.Advance(500);
        Assert.Single(fired);
    }

    [Fact]
    public void GestureEngine_RepeatsWhileHeldWhenConfigured()
    {
        var sched = new FakeScheduler();
        var fired = new List<ActionKind>();
        var engine = new GestureEngine(sched.Schedule, (_, spec) => fired.Add(spec.Kind));

        var binding = new ButtonBinding
        {
            Button = G9N9NButton.VolumeUp,
            SingleClick = new ActionSpec { Kind = ActionKind.VolumeUp },
            LongPress = new ActionSpec { Kind = ActionKind.RepeatSingleClick }
        };

        engine.HandleDown(binding);
        Assert.Single(fired); // fires immediately on press
        sched.Advance(GestureEngine.LongPressThresholdMs + GestureEngine.RepeatIntervalMs * 2);
        Assert.Equal(4, fired.Count);

        engine.HandleUp(G9N9NButton.VolumeUp);
        sched.Advance(500);
        Assert.Equal(4, fired.Count);
    }

    [Fact]
    public void ConfigStore_RoundTripsBindingsAndVoiceProfileAtomically()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "koda-tests-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(tempDir, "config.json");
        try
        {
            var store = new ConfigStore(path);
            Assert.Equal(AppThemeMode.Dark, store.Current.Theme);
            store.Update(cfg =>
            {
                cfg.Theme = AppThemeMode.Light;
                cfg.Voice.Engine = DictationEngine.DoubaoInput;
                cfg.Voice.Shortcut = "Alt+Space";
                cfg.Voice.GainDb = 12.5;
                cfg.Remote = new RemoteRecord
                {
                    BluetoothAddress = 0x112233445566UL,
                    Name = "Chromecast Remote",
                    ProductVersion = 0x011B
                };
            });

            var reloaded = new ConfigStore(path);
            Assert.Equal(AppThemeMode.Light, reloaded.Current.Theme);
            Assert.Equal(DictationEngine.DoubaoInput, reloaded.Current.Voice.Engine);
            Assert.Equal("Alt+Space", reloaded.Current.Voice.Shortcut);
            Assert.Equal(12.5, reloaded.Current.Voice.GainDb);
            Assert.Equal("11:22:33:44:55:66", reloaded.Current.Remote!.FormattedAddress);
            Assert.True(reloaded.Current.GetOrCreateBinding(G9N9NButton.Netflix).IsPureSmartVoice);
            Assert.Equal("Alt+Space", ActionCatalog.Summarize(new ActionSpec { Kind = ActionKind.CustomShortcut, Shortcut = "Alt+Space" }));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStore_IgnoresRemovedLegacyShowVoiceHudField()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"koda-legacy-{Guid.NewGuid():N}");
        string path = Path.Combine(tempDir, "config.json");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(path, """{"SchemaVersion":1,"ShowVoiceHud":true,"Theme":"Light"}""");
            var store = new ConfigStore(path);
            Assert.Equal(AppThemeMode.Light, store.Current.Theme);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Ctrl+Shift+[", (ushort)0xDB)]
    [InlineData("Ctrl+Shift+]", (ushort)0xDD)]
    public void ShortcutParser_ParsesBracketShortcuts(string shortcut, ushort expectedMainVk)
    {
        Assert.True(Win32InputSender.TryParseShortcut(shortcut, out var mods, out ushort mainKey));
        Assert.Contains(Win32InputSender.VK_LCONTROL, mods);
        Assert.Contains(Win32InputSender.VK_LSHIFT, mods);
        Assert.Equal(expectedMainVk, mainKey);
    }

    [Fact]
    public void ConfigStore_PersistsLanguageAndKodaStringsSwitchesBilingually()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"koda-lang-{Guid.NewGuid():N}");
        string path = Path.Combine(tempDir, "config.json");
        var previous = KodaStrings.CurrentLanguage;
        try
        {
            var store = new ConfigStore(path);
            store.Update(cfg => cfg.Language = AppLanguage.EnUs);
            var reloaded = new ConfigStore(path);
            Assert.Equal(AppLanguage.EnUs, reloaded.Current.Language);

            KodaStrings.Apply(AppLanguage.EnUs);
            Assert.True(KodaStrings.IsEnglish);
            Assert.Equal("Smart Voice (Tap / Hold to Talk)", ActionCatalog.Get(ActionKind.SmartVoice).LocalizedLabel);
            Assert.Equal("Assistant", G9N9NProtocol.DisplayName(G9N9NButton.Assistant));

            KodaStrings.Apply(AppLanguage.ZhCn);
            Assert.False(KodaStrings.IsEnglish);
            Assert.Equal("智能语音（按一下说话 / 按住说话）", ActionCatalog.Get(ActionKind.SmartVoice).LocalizedLabel);
            Assert.Equal("语音键", G9N9NProtocol.DisplayName(G9N9NButton.Assistant));
        }
        finally
        {
            KodaStrings.Apply(previous);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStore_CorruptJsonBacksUpAndRecoversDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"koda-corrupt-{Guid.NewGuid():N}");
        string path = Path.Combine(tempDir, "config.json");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(path, "{ invalid json");

            var store = new ConfigStore(path);
            Assert.Equal(AppThemeMode.Dark, store.Current.Theme);
            Assert.True(File.Exists(path + ".corrupt"));
            Assert.Equal("{ invalid json", File.ReadAllText(path + ".corrupt"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStore_ReadBindingClonesWithoutMutatingAndNormalizesDuplicates()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"koda-norm-{Guid.NewGuid():N}");
        string path = Path.Combine(tempDir, "config.json");
        try
        {
            var store = new ConfigStore(path);
            store.Update(cfg =>
            {
                cfg.Bindings.RemoveAll(b => b.Button == G9N9NButton.Power);
                cfg.Bindings.Add(new ButtonBinding { Button = G9N9NButton.None });
                cfg.Bindings.Add(new ButtonBinding { Button = G9N9NButton.Back, SingleClick = new ActionSpec { Kind = ActionKind.Enter } });
            });

            int countBefore = store.Current.Bindings.Count;
            var missing = store.ReadBinding(G9N9NButton.Power);
            Assert.Equal(G9N9NButton.Power, missing.Button);
            Assert.Equal(ActionKind.None, missing.SingleClick.Kind);
            Assert.Equal(countBefore, store.Current.Bindings.Count);

            // Mutating returned clone must not alter store state
            missing.SingleClick.Kind = ActionKind.Escape;
            Assert.Equal(ActionKind.None, store.ReadBinding(G9N9NButton.Power).SingleClick.Kind);

            // Duplicate Back entry and None button were stripped during normalization
            var snap = store.ReadBindingsSnapshot();
            Assert.DoesNotContain(snap, b => b.Button == G9N9NButton.None);
            Assert.Single(snap, b => b.Button == G9N9NButton.Back);
            Assert.Equal(ActionKind.Escape, store.ReadBinding(G9N9NButton.Back).SingleClick.Kind);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStore_IsolatesThrowingSavedSubscribers()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"koda-sub-{Guid.NewGuid():N}");
        string path = Path.Combine(tempDir, "config.json");
        try
        {
            var store = new ConfigStore(path);
            int secondCalled = 0;
            store.Saved += () => throw new InvalidOperationException("boom");
            store.Saved += () => secondCalled++;

            store.Update(cfg => cfg.CustomMappingEnabled = false);
            Assert.Equal(1, secondCalled);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GestureEngine_ResetCancelsPendingTimersAndSupportsReentrantReset()
    {
        var sched = new FakeScheduler();
        var fired = new List<ActionKind>();
        GestureEngine? engine = null;
        engine = new GestureEngine(sched.Schedule, (_, spec) =>
        {
            fired.Add(spec.Kind);
            // Re-entrant Reset inside execute callback must not deadlock
            engine!.Reset();
        });

        var binding = new ButtonBinding
        {
            Button = G9N9NButton.YouTube,
            SingleClick = new ActionSpec { Kind = ActionKind.PreviousTrack },
            DoubleClick = new ActionSpec { Kind = ActionKind.NextTrack },
            LongPress = new ActionSpec { Kind = ActionKind.PlayPause }
        };

        // Reset while waiting for long press cancels pending long-press action
        engine.HandleDown(binding);
        engine.Reset();
        sched.Advance(GestureEngine.LongPressThresholdMs * 2);
        Assert.Empty(fired);

        // Reset inside double-click execute callback completes without deadlock
        engine.HandleDown(binding);
        engine.HandleUp(G9N9NButton.YouTube);
        sched.Advance(50);
        engine.HandleDown(binding);
        Assert.Equal([ActionKind.NextTrack], fired);
        sched.Advance(500);
        Assert.Single(fired);
    }

    [Fact]
    public void GestureEngine_RepeatsAfterLongThresholdWhenDoubleClickAlsoConfigured()
    {
        var sched = new FakeScheduler();
        var fired = new List<ActionKind>();
        var engine = new GestureEngine(sched.Schedule, (_, spec) => fired.Add(spec.Kind));

        var binding = new ButtonBinding
        {
            Button = G9N9NButton.Up,
            SingleClick = new ActionSpec { Kind = ActionKind.ArrowUp },
            DoubleClick = new ActionSpec { Kind = ActionKind.TaskView },
            LongPress = new ActionSpec { Kind = ActionKind.RepeatSingleClick }
        };

        // Hold past long-press threshold begins repeating without double-click misfire
        engine.HandleDown(binding);
        Assert.Empty(fired);
        sched.Advance(GestureEngine.LongPressThresholdMs + GestureEngine.RepeatIntervalMs * 2);
        Assert.Equal(3, fired.Count);
        Assert.All(fired, k => Assert.Equal(ActionKind.ArrowUp, k));

        engine.HandleUp(G9N9NButton.Up);
        sched.Advance(500);
        Assert.Equal(3, fired.Count);
    }

    [Theory]
    [InlineData("Ctrl++A")]
    [InlineData("Ctrl+")]
    [InlineData("+A")]
    [InlineData("A+B")]
    public void ShortcutParser_RejectsMalformedShortcuts(string shortcut)
    {
        Assert.False(Win32InputSender.TryParseShortcut(shortcut, out _, out _));
    }

    [Fact]
    public void ShortcutRecorder_IgnoresRepeatsPrunesStaleModifiersAndResolvesTabAndIme()
    {
        var rec = new ShortcutRecorder();

        // Right-side modifier with matching ModifierKeys flag must not be shadowed as Alt+RAlt
        Assert.True(rec.OnKeyDown(Key.System, Key.RightAlt, ModifierKeys.Alt, out var rAltPrev, out var rAltCommit));
        Assert.Equal("RAlt", rAltPrev);
        Assert.Null(rAltCommit);
        Assert.True(rec.OnKeyUp(Key.System, Key.RightAlt, out var rAltReleased));
        Assert.Equal("RAlt", rAltReleased);

        // Stale modifier (e.g. lost KeyUp after Alt+Tab) is pruned when activeModifiers is None
        Assert.True(rec.OnKeyDown(Key.System, Key.LeftAlt, ModifierKeys.None, out _, out _));
        Assert.True(rec.OnKeyDown(Key.F5, Key.None, ModifierKeys.None, out _, out var f5Commit));
        Assert.Equal("F5", f5Commit);

        // Auto-repeat after commit is ignored and does not re-commit
        Assert.True(rec.OnKeyDown(Key.F5, Key.None, ModifierKeys.None, out var repPrev, out var repCommit, isRepeat: true));
        Assert.Null(repPrev);
        Assert.Null(repCommit);

        // Key.Tab resets pending modifiers and lets Tab focus navigation proceed
        Assert.True(rec.OnKeyDown(Key.LeftCtrl, Key.None, ModifierKeys.None, out _, out _));
        Assert.False(rec.OnKeyDown(Key.Tab, Key.None, ModifierKeys.Control, out _, out _));
        Assert.False(rec.OnKeyUp(Key.LeftCtrl, Key.None, out _));

        // Key.ImeProcessed resolves via imeProcessedKey
        Assert.True(rec.OnKeyDown(Key.ImeProcessed, Key.None, ModifierKeys.Windows, out _, out var imeCommit, imeProcessedKey: Key.H));
        Assert.Equal("Win+H", imeCommit);
    }

    [Fact]
    public void StartupRegistry_BuildTaskXmlEscapesSpecialCharacters()
    {
        string xml = StartupRegistry.BuildTaskXml(@"C:\Tools\Koda & <Test>\Koda.exe");
        Assert.Contains(@"<Command>C:\Tools\Koda &amp; &lt;Test&gt;\Koda.exe</Command>", xml);
        Assert.Contains("<Arguments>--minimized</Arguments>", xml);
        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
    }

    [Fact]
    public void ConfigStore_UpdateStillNotifiesSavedAndRaisesSaveFailedWhenDiskWriteFails()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"koda-savefail-{Guid.NewGuid():N}");
        string blockingDirPath = Path.Combine(tempDir, "config.json");
        try
        {
            // Creating a directory at the exact target file path deterministically causes File.Move(..., overwrite: true) to fail.
            Directory.CreateDirectory(blockingDirPath);
            var store = new ConfigStore(blockingDirPath);

            int savedCount = 0;
            var saveErrors = new List<string>();
            store.Saved += () => savedCount++;
            store.SaveFailed += err => saveErrors.Add(err);

            bool persisted = store.Update(cfg => cfg.Voice.GainDb = 14);
            Assert.False(persisted);
            Assert.Equal(14, store.Current.Voice.GainDb);
            Assert.Equal(1, savedCount);
            Assert.Single(saveErrors);
            Assert.False(string.IsNullOrWhiteSpace(saveErrors[0]));

            // In-memory-only update (save: false) notifies Saved without raising SaveFailed
            bool inMemResult = store.Update(cfg => cfg.Voice.GainDb = 16, save: false);
            Assert.True(inMemResult);
            Assert.Equal(2, savedCount);
            Assert.Single(saveErrors);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(Key.NumPad0, ModifierKeys.None, "NumPad0", Win32InputSender.VK_NUMPAD0)]
    [InlineData(Key.NumPad5, ModifierKeys.Control, "Ctrl+NumPad5", (ushort)(Win32InputSender.VK_NUMPAD0 + 5))]
    [InlineData(Key.NumPad9, ModifierKeys.None, "NumPad9", (ushort)(Win32InputSender.VK_NUMPAD0 + 9))]
    [InlineData(Key.Multiply, ModifierKeys.None, "NumPadMultiply", Win32InputSender.VK_MULTIPLY)]
    [InlineData(Key.Add, ModifierKeys.None, "NumPadAdd", Win32InputSender.VK_ADD)]
    [InlineData(Key.Subtract, ModifierKeys.None, "NumPadSubtract", Win32InputSender.VK_SUBTRACT)]
    [InlineData(Key.Decimal, ModifierKeys.None, "NumPadDecimal", Win32InputSender.VK_DECIMAL)]
    [InlineData(Key.Divide, ModifierKeys.None, "NumPadDivide", Win32InputSender.VK_DIVIDE)]
    [InlineData(Key.Capital, ModifierKeys.None, "CapsLock", Win32InputSender.VK_CAPITAL)]
    [InlineData(Key.Snapshot, ModifierKeys.None, "PrintScreen", Win32InputSender.VK_SNAPSHOT)]
    [InlineData(Key.Scroll, ModifierKeys.None, "ScrollLock", Win32InputSender.VK_SCROLL)]
    [InlineData(Key.Pause, ModifierKeys.None, "Pause", Win32InputSender.VK_PAUSE)]
    [InlineData(Key.NumLock, ModifierKeys.None, "NumLock", Win32InputSender.VK_NUMLOCK)]
    public void ShortcutRecorder_NumPadAndSystemKeysRoundTripWin32AndUsbEncoders(
        Key key, ModifierKeys mods, string expectedText, ushort expectedVk)
    {
        var rec = new ShortcutRecorder();
        Assert.True(rec.OnKeyDown(key, Key.None, mods, out _, out string? committed));
        Assert.Equal(expectedText, committed);

        Assert.True(Win32InputSender.TryParseShortcut(committed!, out var parsedMods, out ushort mainKey));
        Assert.Equal(expectedVk, mainKey);
        if (mods.HasFlag(ModifierKeys.Control))
            Assert.Contains(Win32InputSender.VK_LCONTROL, parsedMods);

        Assert.True(UsbKeyboardInjector.TryEncodeUsbShortcut(committed!, out byte usbMods, out byte usbKey));
        Assert.NotEqual((byte)0, usbKey);
        if (mods.HasFlag(ModifierKeys.Control))
            Assert.Equal((byte)0x01, usbMods);
    }

    [Fact]
    public void ShortcutParser_RejectsUnmappedBrowserAndMediaKeys()
    {
        Assert.False(Win32InputSender.TryParseShortcut("BrowserHome", out _, out _));
        Assert.False(Win32InputSender.TryParseShortcut("Ctrl+LaunchMail", out _, out _));
        Assert.False(UsbKeyboardInjector.TryEncodeUsbShortcut("BrowserHome", out _, out _));
    }
}
