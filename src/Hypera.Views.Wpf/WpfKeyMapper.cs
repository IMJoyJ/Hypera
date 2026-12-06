using System.Globalization;
using System.Windows.Input;
using Hypera.Input.Models;

namespace Hypera.Views.Wpf;

/// <summary>
/// Bidirectional static mapper between WPF <see cref="Key"/> + <see cref="ModifierKeys"/>
/// and canonical W3C <c>KeyboardEvent.code</c> <see cref="KeyChord"/> values.
/// </summary>
public static class WpfKeyMapper
{
    public static Key ResolveEffectiveKey(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.Key == Key.System ? e.SystemKey : e.Key;
    }

    public static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    public static bool IsImeProcessedKey(Key key) => key is
        Key.ImeProcessed or Key.DeadCharProcessed;

    public static KeyModifiers MapModifiers(ModifierKeys modifiers)
    {
        KeyModifiers result = KeyModifiers.None;
        if ((modifiers & ModifierKeys.Control) != 0) result |= KeyModifiers.Ctrl;
        if ((modifiers & ModifierKeys.Alt) != 0) result |= KeyModifiers.Alt;
        if ((modifiers & ModifierKeys.Shift) != 0) result |= KeyModifiers.Shift;
        if ((modifiers & ModifierKeys.Windows) != 0) result |= KeyModifiers.Meta;
        return result;
    }

    public static ModifierKeys MapToWpfModifiers(KeyModifiers modifiers)
    {
        ModifierKeys result = ModifierKeys.None;
        if ((modifiers & KeyModifiers.Ctrl) != 0) result |= ModifierKeys.Control;
        if ((modifiers & KeyModifiers.Alt) != 0) result |= ModifierKeys.Alt;
        if ((modifiers & KeyModifiers.Shift) != 0) result |= ModifierKeys.Shift;
        if ((modifiers & KeyModifiers.Meta) != 0) result |= ModifierKeys.Windows;
        return result;
    }

    public static bool TryMapToKeyChord(KeyEventArgs e, out KeyChord chord, bool isExtendedKey = false)
    {
        ArgumentNullException.ThrowIfNull(e);
        Key key = ResolveEffectiveKey(e);
        return TryMapToKeyChord(key, e.KeyboardDevice.Modifiers, out chord, isExtendedKey);
    }

    public static bool TryMapToKeyChord(Key key, ModifierKeys modifiers, out KeyChord chord, bool isExtendedKey = false)
    {
        chord = default;
        if (key == Key.None || IsModifierKey(key) || IsImeProcessedKey(key))
        {
            return false;
        }

        if (!TryMapKeyToW3c(key, out string code, isExtendedKey))
        {
            return false;
        }

        chord = new KeyChord(code, MapModifiers(modifiers));
        return true;
    }

    public static bool TryMapKeyToW3c(Key key, out string code, bool isExtendedKey = false)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            code = $"Key{(char)('A' + (key - Key.A))}";
            return true;
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            code = $"Digit{(char)('0' + (key - Key.D0))}";
            return true;
        }

        if (key is >= Key.NumPad0 and <= Key.NumPad9)
        {
            code = $"Numpad{(char)('0' + (key - Key.NumPad0))}";
            return true;
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            code = $"F{(key - Key.F1) + 1}";
            return true;
        }

        code = key switch
        {
            Key.Enter => isExtendedKey ? "NumpadEnter" : "Enter",
            Key.Space => "Space",
            Key.Tab => "Tab",
            Key.Back => "Backspace",
            Key.Escape => "Escape",

            Key.Up => "ArrowUp",
            Key.Down => "ArrowDown",
            Key.Left => "ArrowLeft",
            Key.Right => "ArrowRight",

            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Insert => "Insert",
            Key.Delete => "Delete",

            Key.Add => "NumpadAdd",
            Key.Subtract => "NumpadSubtract",
            Key.Multiply => "NumpadMultiply",
            Key.Divide => "NumpadDivide",
            Key.Decimal => "NumpadDecimal",

            Key.OemMinus => "Minus",
            Key.OemPlus => "Equal",
            Key.OemOpenBrackets => "BracketLeft",
            Key.OemCloseBrackets => "BracketRight",
            Key.OemPipe => "Backslash",
            Key.OemSemicolon => "Semicolon",
            Key.OemQuotes => "Quote",
            Key.OemTilde => "Backquote",
            Key.OemComma => "Comma",
            Key.OemPeriod => "Period",
            Key.OemQuestion => "Slash",
            Key.OemBackslash => "IntlBackslash",

            Key.Pause => "Pause",
            Key.PrintScreen => "PrintScreen",
            _ => string.Empty,
        };

        return code.Length > 0;
    }

    public static bool TryMapW3cToKey(string? code, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrEmpty(code))
        {
            return false;
        }

        if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && char.IsAsciiLetterUpper(code[3]))
        {
            key = Key.A + (code[3] - 'A');
            return true;
        }

        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && char.IsAsciiDigit(code[5]))
        {
            key = Key.D0 + (code[5] - '0');
            return true;
        }

        if (code.Length == 7 && code.StartsWith("Numpad", StringComparison.Ordinal) && char.IsAsciiDigit(code[6]))
        {
            key = Key.NumPad0 + (code[6] - '0');
            return true;
        }

        if (code.Length is 2 or 3 && code[0] == 'F' &&
            int.TryParse(code.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fn) &&
            fn is >= 1 and <= 24 &&
            (code.Length == 2 || code[1] != '0'))
        {
            key = Key.F1 + (fn - 1);
            return true;
        }

        key = code switch
        {
            "Enter" or "NumpadEnter" => Key.Enter,
            "Space" => Key.Space,
            "Tab" => Key.Tab,
            "Backspace" => Key.Back,
            "Escape" => Key.Escape,

            "ArrowUp" => Key.Up,
            "ArrowDown" => Key.Down,
            "ArrowLeft" => Key.Left,
            "ArrowRight" => Key.Right,

            "Home" => Key.Home,
            "End" => Key.End,
            "PageUp" => Key.PageUp,
            "PageDown" => Key.PageDown,
            "Insert" => Key.Insert,
            "Delete" => Key.Delete,

            "NumpadAdd" => Key.Add,
            "NumpadSubtract" => Key.Subtract,
            "NumpadMultiply" => Key.Multiply,
            "NumpadDivide" => Key.Divide,
            "NumpadDecimal" => Key.Decimal,

            "Minus" => Key.OemMinus,
            "Equal" => Key.OemPlus,
            "BracketLeft" => Key.OemOpenBrackets,
            "BracketRight" => Key.OemCloseBrackets,
            "Backslash" => Key.OemPipe,
            "Semicolon" => Key.OemSemicolon,
            "Quote" => Key.OemQuotes,
            "Backquote" => Key.OemTilde,
            "Comma" => Key.OemComma,
            "Period" => Key.OemPeriod,
            "Slash" => Key.OemQuestion,
            "IntlBackslash" => Key.OemBackslash,

            "Pause" => Key.Pause,
            "PrintScreen" => Key.PrintScreen,
            _ => Key.None,
        };

        return key != Key.None;
    }

    public static bool TryMapToWpfKey(KeyChord chord, out Key key, out ModifierKeys modifiers)
    {
        key = Key.None;
        modifiers = ModifierKeys.None;
        if (chord.IsEmpty)
        {
            return false;
        }

        if (!TryMapW3cToKey(chord.Code, out key))
        {
            return false;
        }

        modifiers = MapToWpfModifiers(chord.Modifiers);
        return true;
    }

    public static string FormatShortcutDisplay(KeyChord chord) =>
        chord.IsEmpty ? string.Empty : chord.ToDisplayLabel();

    public static string FormatShortcutDisplay(EffectiveInputBindings bindings, GameAction action)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        return bindings.GetPrimaryKeyboardDisplayLabel(action) ?? string.Empty;
    }

    public static string FormatShortcutDisplay(IReadOnlyList<KeyChord>? chords) =>
        chords is { Count: > 0 } ? FormatShortcutDisplay(chords[0]) : string.Empty;
}
