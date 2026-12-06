using Hypera.Input.Models;

namespace Hypera.Cli;

/// <summary>
/// Zero-reflection mapper from <see cref="ConsoleKeyInfo"/> terminal key events to canonical
/// W3C <c>KeyboardEvent.code</c>-based <see cref="KeyChord"/> values used by <c>Hypera.Input</c>.
/// Bare modifier keydown/keyup events (such as bare <c>Ctrl</c>) are intentionally not emitted by
/// standard terminals and are never mapped to fast-forward skip in CLI mode.
/// </summary>
internal static class CliKeyMapper
{
    private static readonly string[] LetterCodes =
    [
        "KeyA", "KeyB", "KeyC", "KeyD", "KeyE", "KeyF", "KeyG", "KeyH", "KeyI", "KeyJ",
        "KeyK", "KeyL", "KeyM", "KeyN", "KeyO", "KeyP", "KeyQ", "KeyR", "KeyS", "KeyT",
        "KeyU", "KeyV", "KeyW", "KeyX", "KeyY", "KeyZ",
    ];

    private static readonly string[] DigitCodes =
    [
        "Digit0", "Digit1", "Digit2", "Digit3", "Digit4",
        "Digit5", "Digit6", "Digit7", "Digit8", "Digit9",
    ];

    private static readonly string[] NumpadDigitCodes =
    [
        "Numpad0", "Numpad1", "Numpad2", "Numpad3", "Numpad4",
        "Numpad5", "Numpad6", "Numpad7", "Numpad8", "Numpad9",
    ];

    private static readonly string[] FunctionKeyCodes =
    [
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        "F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24",
    ];

    public static KeyModifiers ToModifiers(ConsoleModifiers modifiers)
    {
        KeyModifiers result = KeyModifiers.None;
        if ((modifiers & ConsoleModifiers.Control) != 0)
        {
            result |= KeyModifiers.Ctrl;
        }

        if ((modifiers & ConsoleModifiers.Alt) != 0)
        {
            result |= KeyModifiers.Alt;
        }

        if ((modifiers & ConsoleModifiers.Shift) != 0)
        {
            result |= KeyModifiers.Shift;
        }

        return result;
    }

    /// <summary>
    /// Converts a terminal <see cref="ConsoleKeyInfo"/> into a canonical <see cref="KeyChord"/>,
    /// or <see langword="default"/> (empty chord) for unmapped / non-ASCII IME character events.
    /// </summary>
    public static KeyChord ToKeyChord(ConsoleKeyInfo keyInfo)
    {
        string? code = MapConsoleKeyToCode(keyInfo.Key);
        if (code is null && keyInfo.Key == ConsoleKey.None)
        {
            code = MapAsciiKeyCharFallback(keyInfo.KeyChar);
        }

        if (string.IsNullOrEmpty(code))
        {
            return default;
        }

        return new KeyChord(code, ToModifiers(keyInfo.Modifiers));
    }

    /// <summary>
    /// Extracts a numeric quick-jump character (<c>0</c>-<c>9</c> or <c>-</c>) for switching from
    /// button navigation straight into <c>InputBox</c> during numeric prompts, matching
    /// <c>InteractiveInputController</c> semantics.
    /// </summary>
    public static bool TryGetNumericJumpChar(ConsoleKeyInfo keyInfo, KeyChord chord, out char ch)
    {
        ch = '\0';
        if ((keyInfo.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) != 0 ||
            chord.HasNonShiftModifier)
        {
            return false;
        }

        char raw = keyInfo.KeyChar;
        if (char.IsAsciiDigit(raw) || raw == '-')
        {
            ch = raw;
            return true;
        }

        if (chord.Modifiers != KeyModifiers.None)
        {
            return false;
        }

        string code = chord.Code;
        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && char.IsAsciiDigit(code[5]))
        {
            ch = code[5];
            return true;
        }

        if (code.Length == 7 && code.StartsWith("Numpad", StringComparison.Ordinal) && char.IsAsciiDigit(code[6]))
        {
            ch = code[6];
            return true;
        }

        if (code is "Minus" or "NumpadSubtract")
        {
            ch = '-';
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="keyInfo"/> represents a printable character
    /// suitable for insertion into the <c>InputBox</c> buffer (rejects plain <c>Ctrl</c> or plain <c>Alt</c>
    /// shortcuts while permitting <c>Ctrl+Alt</c> / AltGr printable characters on international keyboards).
    /// </summary>
    public static bool IsPrintableInputChar(ConsoleKeyInfo keyInfo)
    {
        char ch = keyInfo.KeyChar;
        if (ch == '\0' || char.IsControl(ch))
        {
            return false;
        }

        bool hasCtrl = (keyInfo.Modifiers & ConsoleModifiers.Control) != 0;
        bool hasAlt = (keyInfo.Modifiers & ConsoleModifiers.Alt) != 0;
        return hasCtrl == hasAlt;
    }

    private static string? MapConsoleKeyToCode(ConsoleKey key)
    {
        if (key is >= ConsoleKey.A and <= ConsoleKey.Z)
        {
            return LetterCodes[key - ConsoleKey.A];
        }

        if (key is >= ConsoleKey.D0 and <= ConsoleKey.D9)
        {
            return DigitCodes[key - ConsoleKey.D0];
        }

        if (key is >= ConsoleKey.NumPad0 and <= ConsoleKey.NumPad9)
        {
            return NumpadDigitCodes[key - ConsoleKey.NumPad0];
        }

        if (key is >= ConsoleKey.F1 and <= ConsoleKey.F24)
        {
            return FunctionKeyCodes[key - ConsoleKey.F1];
        }

        return key switch
        {
            ConsoleKey.UpArrow => "ArrowUp",
            ConsoleKey.DownArrow => "ArrowDown",
            ConsoleKey.LeftArrow => "ArrowLeft",
            ConsoleKey.RightArrow => "ArrowRight",

            ConsoleKey.Enter => "Enter",
            ConsoleKey.Spacebar => "Space",
            ConsoleKey.Escape => "Escape",
            ConsoleKey.Tab => "Tab",
            ConsoleKey.Backspace => "Backspace",

            ConsoleKey.Insert => "Insert",
            ConsoleKey.Delete => "Delete",
            ConsoleKey.Home => "Home",
            ConsoleKey.End => "End",
            ConsoleKey.PageUp => "PageUp",
            ConsoleKey.PageDown => "PageDown",

            ConsoleKey.Add => "NumpadAdd",
            ConsoleKey.Subtract => "NumpadSubtract",
            ConsoleKey.Multiply => "NumpadMultiply",
            ConsoleKey.Divide => "NumpadDivide",
            ConsoleKey.Decimal => "NumpadDecimal",

            ConsoleKey.OemMinus => "Minus",
            ConsoleKey.OemPlus => "Equal",
            ConsoleKey.Oem4 => "BracketLeft",
            ConsoleKey.Oem6 => "BracketRight",
            ConsoleKey.Oem5 => "Backslash",
            ConsoleKey.Oem102 => "IntlBackslash",
            ConsoleKey.Oem1 => "Semicolon",
            ConsoleKey.Oem7 => "Quote",
            ConsoleKey.Oem3 => "Backquote",
            ConsoleKey.OemComma => "Comma",
            ConsoleKey.OemPeriod => "Period",
            ConsoleKey.Oem2 => "Slash",

            ConsoleKey.Pause => "Pause",
            ConsoleKey.PrintScreen => "PrintScreen",
            ConsoleKey.Applications => "ContextMenu",
            ConsoleKey.LeftWindows => "MetaLeft",
            ConsoleKey.RightWindows => "MetaRight",

            _ => null,
        };
    }

    private static string? MapAsciiKeyCharFallback(char keyChar)
    {
        if (keyChar is >= 'a' and <= 'z')
        {
            return LetterCodes[keyChar - 'a'];
        }

        if (keyChar is >= 'A' and <= 'Z')
        {
            return LetterCodes[keyChar - 'A'];
        }

        if (keyChar is >= '0' and <= '9')
        {
            return DigitCodes[keyChar - '0'];
        }

        return keyChar switch
        {
            ' ' => "Space",
            '\r' or '\n' => "Enter",
            '\x1b' => "Escape",
            '\t' => "Tab",
            '\b' or '\x7f' => "Backspace",
            '-' => "Minus",
            '=' => "Equal",
            '[' => "BracketLeft",
            ']' => "BracketRight",
            '\\' => "Backslash",
            ';' => "Semicolon",
            '\'' => "Quote",
            '`' => "Backquote",
            ',' => "Comma",
            '.' => "Period",
            '/' => "Slash",
            _ => null,
        };
    }
}
