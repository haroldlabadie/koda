using System.Windows.Input;

namespace Koda.App.Services;

/// <summary>
/// Captures keyboard shortcuts including multi-modifier chords like Ctrl+Shift+Win and
/// single Left/Right modifiers (e.g. RAlt) without committing prematurely when the user
/// presses modifier keys sequentially one after another.
/// </summary>
public sealed class ShortcutRecorder
{
    private readonly List<Key> _heldModifiers = [];
    private bool _completedWithMainKey;

    public void Reset()
    {
        _heldModifiers.Clear();
        _completedWithMainKey = false;
    }

    public bool OnKeyDown(Key rawKey, Key systemKey, ModifierKeys activeModifiers, out string? livePreview, out string? committed)
    {
        livePreview = null;
        committed = null;

        Key key = rawKey == Key.System ? systemKey : rawKey;
        if (key is Key.Tab or Key.None) return false;

        if (IsModifierKey(key))
        {
            // Sync any modifiers already physically held before this keydown
            SyncActiveModifiers(activeModifiers);
            if (!_heldModifiers.Contains(key))
                _heldModifiers.Add(key);

            _completedWithMainKey = false;
            livePreview = FormatModifiers(_heldModifiers, singleAsSided: false);
            return true;
        }

        // Non-modifier main key pressed -> commit full chord immediately
        SyncActiveModifiers(activeModifiers);
        var parts = _heldModifiers.Select(FormatComboModifier).Distinct().ToList();
        parts.Add(FormatKey(key));
        committed = string.Join("+", parts);
        _heldModifiers.Clear();
        _completedWithMainKey = true;
        return true;
    }

    public bool OnKeyUp(Key rawKey, Key systemKey, out string? committed)
    {
        committed = null;
        Key key = rawKey == Key.System ? systemKey : rawKey;
        if (_completedWithMainKey || !IsModifierKey(key) || _heldModifiers.Count == 0)
            return false;

        // First modifier release commits the entire modifier chord accumulated so far
        committed = FormatModifiers(_heldModifiers, singleAsSided: _heldModifiers.Count == 1);
        Reset();
        return !string.IsNullOrEmpty(committed);
    }

    private void SyncActiveModifiers(ModifierKeys mods)
    {
        if (mods.HasFlag(ModifierKeys.Control) && !HasAny(Key.LeftCtrl, Key.RightCtrl)) _heldModifiers.Add(Key.LeftCtrl);
        if (mods.HasFlag(ModifierKeys.Shift) && !HasAny(Key.LeftShift, Key.RightShift)) _heldModifiers.Add(Key.LeftShift);
        if (mods.HasFlag(ModifierKeys.Alt) && !HasAny(Key.LeftAlt, Key.RightAlt)) _heldModifiers.Add(Key.LeftAlt);
        if (mods.HasFlag(ModifierKeys.Windows) && !HasAny(Key.LWin, Key.RWin)) _heldModifiers.Add(Key.LWin);
    }

    private bool HasAny(Key left, Key right) => _heldModifiers.Contains(left) || _heldModifiers.Contains(right);

    public static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin;

    private static string FormatModifiers(List<Key> held, bool singleAsSided)
    {
        if (held.Count == 0) return string.Empty;
        if (singleAsSided && held.Count == 1) return FormatSingleModifier(held[0]);
        return string.Join("+", held.Select(FormatComboModifier).Distinct());
    }

    private static string FormatSingleModifier(Key key) => key switch
    {
        Key.LeftCtrl => "LCtrl",
        Key.RightCtrl => "RCtrl",
        Key.LeftShift => "LShift",
        Key.RightShift => "RShift",
        Key.LeftAlt => "LAlt",
        Key.RightAlt => "RAlt",
        Key.LWin => "LWin",
        Key.RWin => "RWin",
        _ => key.ToString()
    };

    private static string FormatComboModifier(Key key) => key switch
    {
        Key.LeftCtrl => "Ctrl",
        Key.RightCtrl => "RCtrl",
        Key.LeftShift => "Shift",
        Key.RightShift => "RShift",
        Key.LeftAlt => "Alt",
        Key.RightAlt => "RAlt",
        Key.LWin => "Win",
        Key.RWin => "RWin",
        _ => key.ToString()
    };

    private static string FormatKey(Key key) => key switch
    {
        Key.Return => "Enter",
        Key.Escape => "Esc",
        Key.Prior => "PageUp",
        Key.Next => "PageDown",
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemPipe => "\\",
        Key.OemTilde => "`",
        _ => key.ToString()
    };
}
