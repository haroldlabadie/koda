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

    public bool OnKeyDown(
        Key rawKey,
        Key systemKey,
        ModifierKeys activeModifiers,
        out string? livePreview,
        out string? committed,
        bool isRepeat = false,
        Key imeProcessedKey = Key.None)
    {
        livePreview = null;
        committed = null;

        Key key = ResolveKey(rawKey, systemKey, imeProcessedKey);
        if (key == Key.Tab)
        {
            Reset();
            return false;
        }

        if (key == Key.None) return false;
        if (isRepeat) return true;

        if (IsModifierKey(key))
        {
            // Prune any stale modifiers whose KeyUp was lost (e.g. Alt+Tab or Win menu),
            // add the actual pressed modifier first so right-side keys are not shadowed by left-side defaults,
            // then sync any other physically held modifiers.
            PruneReleasedModifiers(activeModifiers, key);
            if (!_heldModifiers.Contains(key))
                _heldModifiers.Add(key);
            SyncActiveModifiers(activeModifiers);

            _completedWithMainKey = false;
            livePreview = FormatModifiers(_heldModifiers, singleAsSided: false);
            return true;
        }

        // Non-modifier main key pressed -> prune stale modifiers and commit full chord immediately
        PruneReleasedModifiers(activeModifiers, Key.None);
        SyncActiveModifiers(activeModifiers);
        var parts = _heldModifiers.Select(FormatComboModifier).Distinct().ToList();
        parts.Add(FormatKey(key));
        committed = string.Join("+", parts);
        _heldModifiers.Clear();
        _completedWithMainKey = true;
        return true;
    }

    public bool OnKeyUp(Key rawKey, Key systemKey, out string? committed, Key imeProcessedKey = Key.None)
    {
        committed = null;
        Key key = ResolveKey(rawKey, systemKey, imeProcessedKey);
        if (_completedWithMainKey || !IsModifierKey(key) || _heldModifiers.Count == 0)
            return false;

        // First modifier release commits the entire modifier chord accumulated so far
        committed = FormatModifiers(_heldModifiers, singleAsSided: _heldModifiers.Count == 1);
        Reset();
        return !string.IsNullOrEmpty(committed);
    }

    private static Key ResolveKey(Key rawKey, Key systemKey, Key imeProcessedKey) => rawKey switch
    {
        Key.System => systemKey,
        Key.ImeProcessed => imeProcessedKey,
        _ => rawKey
    };

    private void PruneReleasedModifiers(ModifierKeys mods, Key incomingKey)
    {
        _heldModifiers.RemoveAll(m => m != incomingKey && !IsModifierActive(m, mods));
    }

    private static bool IsModifierActive(Key modifier, ModifierKeys mods) => modifier switch
    {
        Key.LeftCtrl or Key.RightCtrl => mods.HasFlag(ModifierKeys.Control),
        Key.LeftShift or Key.RightShift => mods.HasFlag(ModifierKeys.Shift),
        Key.LeftAlt or Key.RightAlt => mods.HasFlag(ModifierKeys.Alt),
        Key.LWin or Key.RWin => mods.HasFlag(ModifierKeys.Windows),
        _ => false
    };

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
        Key.Capital => "CapsLock",
        Key.Snapshot => "PrintScreen",
        Key.Scroll => "ScrollLock",
        Key.Pause => "Pause",
        Key.NumLock => "NumLock",
        >= Key.NumPad0 and <= Key.NumPad9 => $"NumPad{key - Key.NumPad0}",
        Key.Multiply => "NumPadMultiply",
        Key.Add => "NumPadAdd",
        Key.Subtract => "NumPadSubtract",
        Key.Decimal => "NumPadDecimal",
        Key.Divide => "NumPadDivide",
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
