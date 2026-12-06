using System.Globalization;
using System.Windows.Forms;
using Hypera.Input.Models;

namespace Hypera.Views.WinForms;

/// <summary>
/// Bidirectional static mapper between WinForms <see cref="Keys"/> + modifiers
/// and canonical W3C <c>KeyboardEvent.code</c> <see cref="KeyChord"/> values.
/// </summary>
public static class WinFormsKeyMapper
{
    public static bool IsModifierKey(Keys keyCode) => (keyCode & Keys.KeyCode) is
        Keys.ControlKey or Keys.LControlKey or Keys.RControlKey or
        Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey or
        Keys.Menu or Keys.LMenu or Keys.RMenu or
        Keys.LWin or Keys.RWin;

    public static bool IsImeProcessKey(Keys keyCode) => (keyCode & Keys.KeyCode) is
        Keys.ProcessKey or Keys.Packet;

    public static KeyModifiers MapModifiers(Keys modifiers)
    {
        KeyModifiers result = KeyModifiers.None;
        if ((modifiers & Keys.Control) != 0) result |= KeyModifiers.Ctrl;
        if ((modifiers & Keys.Alt) != 0) result |= KeyModifiers.Alt;
        if ((modifiers & Keys.Shift) != 0) result |= KeyModifiers.Shift;
        return result;
    }

    public static bool TryMapToKeyChord(KeyEventArgs e, out KeyChord chord, bool isExtendedKey = false)
    {
        ArgumentNullException.ThrowIfNull(e);
        return TryMapToKeyChord(e.KeyCode, e.Modifiers, out chord, isExtendedKey);
    }

    public static bool TryMapToKeyChord(Keys keyData, out KeyChord chord, bool isExtendedKey = false) =>
        TryMapToKeyChord(keyData & Keys.KeyCode, keyData & Keys.Modifiers, out chord, isExtendedKey);

    public static bool TryMapToKeyChord(Keys keyCode, Keys modifiers, out KeyChord chord, bool isExtendedKey = false)
    {
        chord = default;
        Keys bare = keyCode & Keys.KeyCode;
        if (bare == Keys.None || IsModifierKey(bare) || IsImeProcessKey(bare))
        {
            return false;
        }

        if (!TryMapKeyCodeToW3c(bare, out string code, isExtendedKey))
        {
            return false;
        }

        chord = new KeyChord(code, MapModifiers(modifiers));
        return true;
    }

    public static bool TryMapKeyCodeToW3c(Keys keyCode, out string code, bool isExtendedKey = false)
    {
        Keys bare = keyCode & Keys.KeyCode;

        if (bare is >= Keys.A and <= Keys.Z)
        {
            code = $"Key{(char)('A' + (bare - Keys.A))}";
            return true;
        }

        if (bare is >= Keys.D0 and <= Keys.D9)
        {
            code = $"Digit{(char)('0' + (bare - Keys.D0))}";
            return true;
        }

        if (bare is >= Keys.NumPad0 and <= Keys.NumPad9)
        {
            code = $"Numpad{(char)('0' + (bare - Keys.NumPad0))}";
            return true;
        }

        if (bare is >= Keys.F1 and <= Keys.F24)
        {
            code = $"F{(bare - Keys.F1) + 1}";
            return true;
        }

        code = bare switch
        {
            Keys.Enter => isExtendedKey ? "NumpadEnter" : "Enter",
            Keys.Space => "Space",
            Keys.Tab => "Tab",
            Keys.Back => "Backspace",
            Keys.Escape => "Escape",

            Keys.Up => "ArrowUp",
            Keys.Down => "ArrowDown",
            Keys.Left => "ArrowLeft",
            Keys.Right => "ArrowRight",

            Keys.Home => "Home",
            Keys.End => "End",
            Keys.PageUp => "PageUp",
            Keys.PageDown => "PageDown",
            Keys.Insert => "Insert",
            Keys.Delete => "Delete",

            Keys.Add => "NumpadAdd",
            Keys.Subtract => "NumpadSubtract",
            Keys.Multiply => "NumpadMultiply",
            Keys.Divide => "NumpadDivide",
            Keys.Decimal => "NumpadDecimal",

            Keys.OemMinus => "Minus",
            Keys.Oemplus => "Equal",
            Keys.OemOpenBrackets => "BracketLeft",
            Keys.OemCloseBrackets => "BracketRight",
            Keys.OemPipe => "Backslash",
            Keys.OemSemicolon => "Semicolon",
            Keys.OemQuotes => "Quote",
            Keys.Oemtilde => "Backquote",
            Keys.Oemcomma => "Comma",
            Keys.OemPeriod => "Period",
            Keys.OemQuestion => "Slash",
            Keys.OemBackslash => "IntlBackslash",

            Keys.Pause => "Pause",
            Keys.PrintScreen => "PrintScreen",
            _ => string.Empty,
        };

        return code.Length > 0;
    }

    public static bool TryMapW3cToKeyCode(string? code, out Keys keyCode)
    {
        keyCode = Keys.None;
        if (string.IsNullOrEmpty(code))
        {
            return false;
        }

        if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && char.IsAsciiLetterUpper(code[3]))
        {
            keyCode = Keys.A + (code[3] - 'A');
            return true;
        }

        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && char.IsAsciiDigit(code[5]))
        {
            keyCode = Keys.D0 + (code[5] - '0');
            return true;
        }

        if (code.Length == 7 && code.StartsWith("Numpad", StringComparison.Ordinal) && char.IsAsciiDigit(code[6]))
        {
            keyCode = Keys.NumPad0 + (code[6] - '0');
            return true;
        }

        if (code.Length is 2 or 3 && code[0] == 'F' &&
            int.TryParse(code.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fn) &&
            fn is >= 1 and <= 24 &&
            (code.Length == 2 || code[1] != '0'))
        {
            keyCode = Keys.F1 + (fn - 1);
            return true;
        }

        keyCode = code switch
        {
            "Enter" or "NumpadEnter" => Keys.Enter,
            "Space" => Keys.Space,
            "Tab" => Keys.Tab,
            "Backspace" => Keys.Back,
            "Escape" => Keys.Escape,

            "ArrowUp" => Keys.Up,
            "ArrowDown" => Keys.Down,
            "ArrowLeft" => Keys.Left,
            "ArrowRight" => Keys.Right,

            "Home" => Keys.Home,
            "End" => Keys.End,
            "PageUp" => Keys.PageUp,
            "PageDown" => Keys.PageDown,
            "Insert" => Keys.Insert,
            "Delete" => Keys.Delete,

            "NumpadAdd" => Keys.Add,
            "NumpadSubtract" => Keys.Subtract,
            "NumpadMultiply" => Keys.Multiply,
            "NumpadDivide" => Keys.Divide,
            "NumpadDecimal" => Keys.Decimal,

            "Minus" => Keys.OemMinus,
            "Equal" => Keys.Oemplus,
            "BracketLeft" => Keys.OemOpenBrackets,
            "BracketRight" => Keys.OemCloseBrackets,
            "Backslash" => Keys.OemPipe,
            "Semicolon" => Keys.OemSemicolon,
            "Quote" => Keys.OemQuotes,
            "Backquote" => Keys.Oemtilde,
            "Comma" => Keys.Oemcomma,
            "Period" => Keys.OemPeriod,
            "Slash" => Keys.OemQuestion,
            "IntlBackslash" => Keys.OemBackslash,

            "Pause" => Keys.Pause,
            "PrintScreen" => Keys.PrintScreen,
            _ => Keys.None,
        };

        return keyCode != Keys.None;
    }

    public static bool TryMapToWinFormsKeys(KeyChord chord, out Keys keyData)
    {
        keyData = Keys.None;
        if (chord.IsEmpty || (chord.Modifiers & KeyModifiers.Meta) != 0)
        {
            return false;
        }

        if (!TryMapW3cToKeyCode(chord.Code, out Keys keyCode))
        {
            return false;
        }

        Keys mods = Keys.None;
        if ((chord.Modifiers & KeyModifiers.Ctrl) != 0) mods |= Keys.Control;
        if ((chord.Modifiers & KeyModifiers.Alt) != 0) mods |= Keys.Alt;
        if ((chord.Modifiers & KeyModifiers.Shift) != 0) mods |= Keys.Shift;

        keyData = keyCode | mods;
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
