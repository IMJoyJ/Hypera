using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hypera.Input.Models;

/// <summary>
/// Bitmask of physical keyboard modifier keys for a <see cref="KeyChord"/>.
/// </summary>
[Flags]
public enum KeyModifiers : byte
{
    None = 0,
    Ctrl = 1 << 0,
    Alt = 1 << 1,
    Shift = 1 << 2,
    Meta = 1 << 3,
}

/// <summary>
/// Immutable physical keyboard chord using canonical W3C <c>KeyboardEvent.code</c> values
/// (e.g. <c>"ArrowUp"</c>, <c>"KeyZ"</c>, <c>"BracketLeft"</c>, <c>"F2"</c>) combined with <see cref="KeyModifiers"/>.
/// Immune to active CJK IME state and logical keyboard layout changes.
/// </summary>
[JsonConverter(typeof(KeyChordJsonConverter))]
public readonly struct KeyChord : IEquatable<KeyChord>
{
    private readonly string? _code;

    public KeyChord(string code, KeyModifiers modifiers = KeyModifiers.None)
    {
        _code = NormalizeCode(code);
        Modifiers = modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta);
    }

    public string Code => _code ?? string.Empty;

    public KeyModifiers Modifiers { get; }

    public bool IsEmpty => string.IsNullOrEmpty(_code);

    public bool HasNonShiftModifier => (Modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;

    /// <summary>
    /// Returns <see langword="true"/> when pressing this chord produces a printable character during text input
    /// (unmodified or <c>Shift</c>-modified letter, digit, punctuation, space, or numpad character key).
    /// </summary>
    public bool IsBarePrintableKey
    {
        get
        {
            if (IsEmpty || HasNonShiftModifier)
            {
                return false;
            }

            return IsPrintableCode(Code);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> for key chords commonly intercepted or reserved by desktop web browsers.
    /// </summary>
    public bool IsBrowserReserved
    {
        get
        {
            if (IsEmpty)
            {
                return false;
            }

            string code = Code;
            KeyModifiers mods = Modifiers;

            if (mods == KeyModifiers.None)
            {
                return code is "F1" or "F3" or "F5" or "F6" or "F7" or "F11" or "F12";
            }

            if (mods == KeyModifiers.Ctrl)
            {
                return code is "KeyW" or "KeyT" or "KeyN" or "KeyR" or "KeyP" or "KeyL" or "KeyF"
                    or "KeyH" or "KeyJ" or "KeyD" or "KeyG" or "KeyU" or "KeyO" or "Tab" or "F4" or "F5";
            }

            if (mods == (KeyModifiers.Ctrl | KeyModifiers.Shift))
            {
                return code is "KeyT" or "KeyN" or "KeyW" or "KeyI" or "KeyJ" or "KeyC" or "KeyR" or "Tab" or "Delete";
            }

            if (mods == KeyModifiers.Alt)
            {
                return code is "KeyD" or "Home" or "F4";
            }

            if (mods == KeyModifiers.Meta)
            {
                return code is "KeyW" or "KeyT" or "KeyN" or "KeyR" or "KeyQ" or "KeyL";
            }

            return false;
        }
    }

    public static bool IsModifierOnlyCode(string? code) => code switch
    {
        "ControlLeft" or "ControlRight" or
        "AltLeft" or "AltRight" or
        "ShiftLeft" or "ShiftRight" or
        "MetaLeft" or "MetaRight" or
        "OSLeft" or "OSRight" or
        "CapsLock" or "NumLock" or "ScrollLock" => true,
        _ => false,
    };

    public static KeyChord Parse(string text)
    {
        if (!TryParse(text, out KeyChord chord))
        {
            throw new FormatException($"Invalid KeyChord string '{text}'.");
        }

        return chord;
    }

    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        KeyModifiers modifiers = KeyModifiers.None;
        string? keyCode = null;

        while (!span.IsEmpty)
        {
            int plusIndex = span.IndexOf('+');
            ReadOnlySpan<char> token;
            if (plusIndex < 0)
            {
                token = span.Trim();
                span = default;
            }
            else if (plusIndex == 0 && span.Length == 1)
            {
                // Trailing literal '+' token (not standard W3C code, reject cleanly).
                return false;
            }
            else
            {
                token = span[..plusIndex].Trim();
                span = span[(plusIndex + 1)..];
                if (span.IsEmpty)
                {
                    return false;
                }
            }

            if (token.IsEmpty)
            {
                return false;
            }

            if (TryParseModifierToken(token, out KeyModifiers mod))
            {
                if (keyCode is not null)
                {
                    // Modifier must precede the primary key code.
                    return false;
                }

                modifiers |= mod;
                continue;
            }

            if (keyCode is not null)
            {
                // Multiple primary keys in a single chord are invalid.
                return false;
            }

            string normalized = NormalizeAliasToken(token.ToString());
            if (!IsValidCodeToken(normalized))
            {
                return false;
            }

            keyCode = normalized;
        }

        if (string.IsNullOrEmpty(keyCode))
        {
            return false;
        }

        chord = new KeyChord(keyCode, modifiers);
        return true;
    }

    /// <summary>
    /// Formats this chord into canonical machine-readable representation (e.g. <c>"Ctrl+KeyZ"</c>, <c>"Alt+Shift+BracketLeft"</c>).
    /// </summary>
    public string Format()
    {
        if (IsEmpty)
        {
            return string.Empty;
        }

        if (Modifiers == KeyModifiers.None)
        {
            return Code;
        }

        var sb = new StringBuilder(Code.Length + 20);
        AppendCanonicalModifiers(sb, Modifiers);
        sb.Append(Code);
        return sb.ToString();
    }

    /// <summary>
    /// Formats this chord into a concise user-facing label (e.g. <c>"Ctrl+Z"</c>, <c>"Alt+Shift+["</c>, <c>"Alt+←"</c>).
    /// </summary>
    public string ToDisplayLabel()
    {
        if (IsEmpty)
        {
            return string.Empty;
        }

        string keyLabel = FormatCodeDisplayLabel(Code);
        if (Modifiers == KeyModifiers.None)
        {
            return keyLabel;
        }

        var sb = new StringBuilder(keyLabel.Length + 20);
        AppendCanonicalModifiers(sb, Modifiers);
        sb.Append(keyLabel);
        return sb.ToString();
    }

    public override string ToString() => Format();

    public bool Equals(KeyChord other) =>
        Modifiers == other.Modifiers && string.Equals(Code, other.Code, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is KeyChord other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Code), (int)Modifiers);

    public static bool operator ==(KeyChord left, KeyChord right) => left.Equals(right);

    public static bool operator !=(KeyChord left, KeyChord right) => !left.Equals(right);

    private static void AppendCanonicalModifiers(StringBuilder sb, KeyModifiers mods)
    {
        if ((mods & KeyModifiers.Ctrl) != 0) sb.Append("Ctrl+");
        if ((mods & KeyModifiers.Alt) != 0) sb.Append("Alt+");
        if ((mods & KeyModifiers.Shift) != 0) sb.Append("Shift+");
        if ((mods & KeyModifiers.Meta) != 0) sb.Append("Meta+");
    }

    private static bool TryParseModifierToken(ReadOnlySpan<char> token, out KeyModifiers modifier)
    {
        if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Control", StringComparison.OrdinalIgnoreCase))
        {
            modifier = KeyModifiers.Ctrl;
            return true;
        }

        if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Option", StringComparison.OrdinalIgnoreCase))
        {
            modifier = KeyModifiers.Alt;
            return true;
        }

        if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
        {
            modifier = KeyModifiers.Shift;
            return true;
        }

        if (token.Equals("Meta", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Cmd", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Command", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Super", StringComparison.OrdinalIgnoreCase))
        {
            modifier = KeyModifiers.Meta;
            return true;
        }

        modifier = KeyModifiers.None;
        return false;
    }

    private static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return NormalizeAliasToken(raw.Trim());
    }

    private static string NormalizeAliasToken(string token)
    {
        if (token.Length == 1)
        {
            char c = token[0];
            if (c is >= 'a' and <= 'z')
            {
                return $"Key{char.ToUpperInvariant(c)}";
            }

            if (c is >= 'A' and <= 'Z')
            {
                return $"Key{c}";
            }

            if (c is >= '0' and <= '9')
            {
                return $"Digit{c}";
            }

            return c switch
            {
                '[' => "BracketLeft",
                ']' => "BracketRight",
                '-' => "Minus",
                '=' => "Equal",
                '\\' => "Backslash",
                ';' => "Semicolon",
                '\'' => "Quote",
                '`' => "Backquote",
                ',' => "Comma",
                '.' => "Period",
                '/' => "Slash",
                _ => token,
            };
        }

        return token switch
        {
            _ when token.Equals("Esc", StringComparison.OrdinalIgnoreCase) => "Escape",
            _ when token.Equals("Escape", StringComparison.OrdinalIgnoreCase) => "Escape",
            _ when token.Equals("Return", StringComparison.OrdinalIgnoreCase) => "Enter",
            _ when token.Equals("Enter", StringComparison.OrdinalIgnoreCase) => "Enter",
            _ when token.Equals("Space", StringComparison.OrdinalIgnoreCase) => "Space",
            _ when token.Equals("Spacebar", StringComparison.OrdinalIgnoreCase) => "Space",
            _ when token.Equals("Tab", StringComparison.OrdinalIgnoreCase) => "Tab",
            _ when token.Equals("Backspace", StringComparison.OrdinalIgnoreCase) => "Backspace",
            _ when token.Equals("Del", StringComparison.OrdinalIgnoreCase) => "Delete",
            _ when token.Equals("Delete", StringComparison.OrdinalIgnoreCase) => "Delete",
            _ when token.Equals("Ins", StringComparison.OrdinalIgnoreCase) => "Insert",
            _ when token.Equals("Insert", StringComparison.OrdinalIgnoreCase) => "Insert",
            _ when token.Equals("Home", StringComparison.OrdinalIgnoreCase) => "Home",
            _ when token.Equals("End", StringComparison.OrdinalIgnoreCase) => "End",
            _ when token.Equals("PgUp", StringComparison.OrdinalIgnoreCase) => "PageUp",
            _ when token.Equals("PageUp", StringComparison.OrdinalIgnoreCase) => "PageUp",
            _ when token.Equals("PgDn", StringComparison.OrdinalIgnoreCase) => "PageDown",
            _ when token.Equals("PageDown", StringComparison.OrdinalIgnoreCase) => "PageDown",
            _ when token.Equals("Up", StringComparison.OrdinalIgnoreCase) => "ArrowUp",
            _ when token.Equals("ArrowUp", StringComparison.OrdinalIgnoreCase) => "ArrowUp",
            _ when token.Equals("Down", StringComparison.OrdinalIgnoreCase) => "ArrowDown",
            _ when token.Equals("ArrowDown", StringComparison.OrdinalIgnoreCase) => "ArrowDown",
            _ when token.Equals("Left", StringComparison.OrdinalIgnoreCase) => "ArrowLeft",
            _ when token.Equals("ArrowLeft", StringComparison.OrdinalIgnoreCase) => "ArrowLeft",
            _ when token.Equals("Right", StringComparison.OrdinalIgnoreCase) => "ArrowRight",
            _ when token.Equals("ArrowRight", StringComparison.OrdinalIgnoreCase) => "ArrowRight",
            _ when token.Length == 4 && token.StartsWith("Key", StringComparison.OrdinalIgnoreCase) && char.IsAsciiLetter(token[3]) =>
                $"Key{char.ToUpperInvariant(token[3])}",
            _ when token.Length == 6 && token.StartsWith("Digit", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(token[5]) =>
                $"Digit{token[5]}",
            _ when token.Length is 2 or 3 && (token[0] is 'f' or 'F') && int.TryParse(token.AsSpan(1), out int fn) && fn is >= 1 and <= 24 =>
                $"F{fn}",
            _ => token,
        };
    }

    private static bool IsValidCodeToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 32)
        {
            return false;
        }

        for (int i = 0; i < token.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(token[i]))
            {
                return false;
            }
        }

        return char.IsAsciiLetter(token[0]);
    }

    private static bool IsPrintableCode(string code)
    {
        if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && char.IsAsciiLetterUpper(code[3]))
        {
            return true;
        }

        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && char.IsAsciiDigit(code[5]))
        {
            return true;
        }

        if (code.Length == 7 && code.StartsWith("Numpad", StringComparison.Ordinal) && char.IsAsciiDigit(code[6]))
        {
            return true;
        }

        return code is "Space"
            or "Minus"
            or "Equal"
            or "BracketLeft"
            or "BracketRight"
            or "Backslash"
            or "IntlBackslash"
            or "IntlRo"
            or "IntlYen"
            or "Semicolon"
            or "Quote"
            or "Backquote"
            or "Comma"
            or "Period"
            or "Slash"
            or "NumpadAdd"
            or "NumpadSubtract"
            or "NumpadMultiply"
            or "NumpadDivide"
            or "NumpadDecimal"
            or "NumpadEqual"
            or "NumpadComma";
    }

    private static string FormatCodeDisplayLabel(string code)
    {
        if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && char.IsAsciiLetterUpper(code[3]))
        {
            return code[3..];
        }

        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && char.IsAsciiDigit(code[5]))
        {
            return code[5..];
        }

        if (code.Length == 7 && code.StartsWith("Numpad", StringComparison.Ordinal) && char.IsAsciiDigit(code[6]))
        {
            return $"Num {code[6]}";
        }

        return code switch
        {
            "ArrowUp" => "↑",
            "ArrowDown" => "↓",
            "ArrowLeft" => "←",
            "ArrowRight" => "→",
            "Escape" => "Esc",
            "PageUp" => "PgUp",
            "PageDown" => "PgDn",
            "BracketLeft" => "[",
            "BracketRight" => "]",
            "Minus" => "-",
            "Equal" => "=",
            "Backslash" => "\\",
            "Semicolon" => ";",
            "Quote" => "'",
            "Backquote" => "`",
            "Comma" => ",",
            "Period" => ".",
            "Slash" => "/",
            "NumpadEnter" => "Num Enter",
            "NumpadAdd" => "Num +",
            "NumpadSubtract" => "Num -",
            "NumpadMultiply" => "Num *",
            "NumpadDivide" => "Num /",
            "NumpadDecimal" => "Num .",
            _ => code,
        };
    }
}

/// <summary>
/// NativeAOT-safe JSON converter for <see cref="KeyChord"/>.
/// Serializes as canonical string (e.g. <c>"Ctrl+KeyZ"</c>); deserializes either canonical string
/// or object form (<c>{"code":"KeyZ","modifiers":"Ctrl"}</c>).
/// </summary>
public sealed class KeyChordJsonConverter : JsonConverter<KeyChord>
{
    public override KeyChord Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? raw = reader.GetString();
            if (KeyChord.TryParse(raw, out KeyChord parsed))
            {
                return parsed;
            }

            throw new JsonException($"Invalid KeyChord value '{raw}'.");
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            string? code = null;
            KeyModifiers modifiers = KeyModifiers.None;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (string.IsNullOrWhiteSpace(code) || !KeyChord.TryParse(code, out KeyChord baseChord))
                    {
                        throw new JsonException("KeyChord object missing valid 'code' property.");
                    }

                    return new KeyChord(baseChord.Code, baseChord.Modifiers | modifiers);
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw new JsonException("Unexpected token inside KeyChord object.");
                }

                string? propName = reader.GetString();
                if (!reader.Read())
                {
                    throw new JsonException("Unexpected end of JSON inside KeyChord object.");
                }

                if (string.Equals(propName, "code", StringComparison.OrdinalIgnoreCase))
                {
                    code = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }
                else if (string.Equals(propName, "modifiers", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int mask))
                    {
                        modifiers = (KeyModifiers)mask;
                    }
                    else if (reader.TokenType == JsonTokenType.String)
                    {
                        modifiers = ParseModifiersCsv(reader.GetString());
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
        }

        throw new JsonException($"Unexpected token {reader.TokenType} when reading KeyChord.");
    }

    public override void Write(Utf8JsonWriter writer, KeyChord value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.Format());
    }

    private static KeyModifiers ParseModifiersCsv(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return KeyModifiers.None;
        }

        KeyModifiers result = KeyModifiers.None;
        foreach (string part in text.Split([',', '+', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase))
                result |= KeyModifiers.Ctrl;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                result |= KeyModifiers.Alt;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                result |= KeyModifiers.Shift;
            else if (part.Equals("Meta", StringComparison.OrdinalIgnoreCase))
                result |= KeyModifiers.Meta;
        }

        return result;
    }
}
