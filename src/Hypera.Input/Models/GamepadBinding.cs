using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hypera.Input.Models;

/// <summary>
/// W3C Standard Gamepad digital button indices (0–15), mapped 1:1 with XInput.
/// </summary>
public enum GamepadButton : byte
{
    South = 0,
    East = 1,
    West = 2,
    North = 3,
    L1 = 4,
    R1 = 5,
    L2 = 6,
    R2 = 7,
    Select = 8,
    Start = 9,
    L3 = 10,
    R3 = 11,
    DpadUp = 12,
    DpadDown = 13,
    DpadLeft = 14,
    DpadRight = 15,
}

/// <summary>
/// Single-button or two-button chord binding on a standard gamepad (e.g. <c>South</c> or <c>Select+R1</c>).
/// </summary>
[JsonConverter(typeof(GamepadBindingJsonConverter))]
public readonly struct GamepadBinding : IEquatable<GamepadBinding>
{
    public GamepadBinding(GamepadButton button, GamepadButton? modifier = null)
    {
        Button = button;
        Modifier = modifier.HasValue && modifier.Value != button ? modifier : null;
    }

    public GamepadButton Button { get; }

    public GamepadButton? Modifier { get; }

    public bool HasModifier => Modifier.HasValue;

    public static GamepadBinding Parse(string text)
    {
        if (!TryParse(text, out GamepadBinding binding))
        {
            throw new FormatException($"Invalid GamepadBinding string '{text}'.");
        }

        return binding;
    }

    public static bool TryParse(string? text, out GamepadBinding binding)
    {
        binding = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        int plus = span.IndexOf('+');
        if (plus < 0)
        {
            if (!TryParseButton(span, out GamepadButton btn))
            {
                return false;
            }

            binding = new GamepadBinding(btn);
            return true;
        }

        ReadOnlySpan<char> modPart = span[..plus].Trim();
        ReadOnlySpan<char> rest = span[(plus + 1)..].Trim();
        if (modPart.IsEmpty || rest.IsEmpty || rest.IndexOf('+') >= 0)
        {
            return false;
        }

        if (!TryParseButton(modPart, out GamepadButton mod) || !TryParseButton(rest, out GamepadButton primary))
        {
            return false;
        }

        if (mod == primary)
        {
            return false;
        }

        binding = new GamepadBinding(primary, mod);
        return true;
    }

    public static bool TryParseButton(ReadOnlySpan<char> token, out GamepadButton button)
    {
        if (token.Equals("South", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.South; return true; }
        if (token.Equals("East", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.East; return true; }
        if (token.Equals("West", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.West; return true; }
        if (token.Equals("North", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.North; return true; }
        if (token.Equals("L1", StringComparison.OrdinalIgnoreCase) || token.Equals("LB", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.L1; return true; }
        if (token.Equals("R1", StringComparison.OrdinalIgnoreCase) || token.Equals("RB", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.R1; return true; }
        if (token.Equals("L2", StringComparison.OrdinalIgnoreCase) || token.Equals("LT", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.L2; return true; }
        if (token.Equals("R2", StringComparison.OrdinalIgnoreCase) || token.Equals("RT", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.R2; return true; }
        if (token.Equals("Select", StringComparison.OrdinalIgnoreCase) || token.Equals("Back", StringComparison.OrdinalIgnoreCase) || token.Equals("View", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.Select; return true; }
        if (token.Equals("Start", StringComparison.OrdinalIgnoreCase) || token.Equals("Menu", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.Start; return true; }
        if (token.Equals("L3", StringComparison.OrdinalIgnoreCase) || token.Equals("LS", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.L3; return true; }
        if (token.Equals("R3", StringComparison.OrdinalIgnoreCase) || token.Equals("RS", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.R3; return true; }
        if (token.Equals("DpadUp", StringComparison.OrdinalIgnoreCase) || token.Equals("Up", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DpadUp; return true; }
        if (token.Equals("DpadDown", StringComparison.OrdinalIgnoreCase) || token.Equals("Down", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DpadDown; return true; }
        if (token.Equals("DpadLeft", StringComparison.OrdinalIgnoreCase) || token.Equals("Left", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DpadLeft; return true; }
        if (token.Equals("DpadRight", StringComparison.OrdinalIgnoreCase) || token.Equals("Right", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DpadRight; return true; }

        button = default;
        return false;
    }

    public static string FormatButtonName(GamepadButton button) => button switch
    {
        GamepadButton.South => "South",
        GamepadButton.East => "East",
        GamepadButton.West => "West",
        GamepadButton.North => "North",
        GamepadButton.L1 => "L1",
        GamepadButton.R1 => "R1",
        GamepadButton.L2 => "L2",
        GamepadButton.R2 => "R2",
        GamepadButton.Select => "Select",
        GamepadButton.Start => "Start",
        GamepadButton.L3 => "L3",
        GamepadButton.R3 => "R3",
        GamepadButton.DpadUp => "DpadUp",
        GamepadButton.DpadDown => "DpadDown",
        GamepadButton.DpadLeft => "DpadLeft",
        GamepadButton.DpadRight => "DpadRight",
        _ => throw new ArgumentOutOfRangeException(nameof(button), button, "Unknown GamepadButton value."),
    };

    public static string FormatButtonDisplayLabel(GamepadButton button, GamepadLayoutPreset layout = GamepadLayoutPreset.Xbox)
    {
        if (layout == GamepadLayoutPreset.Nintendo)
        {
            return button switch
            {
                GamepadButton.South => "B",
                GamepadButton.East => "A",
                GamepadButton.West => "Y",
                GamepadButton.North => "X",
                GamepadButton.L1 => "L",
                GamepadButton.R1 => "R",
                GamepadButton.L2 => "ZL",
                GamepadButton.R2 => "ZR",
                GamepadButton.Select => "-",
                GamepadButton.Start => "+",
                GamepadButton.L3 => "LS",
                GamepadButton.R3 => "RS",
                GamepadButton.DpadUp => "D-Up",
                GamepadButton.DpadDown => "D-Down",
                GamepadButton.DpadLeft => "D-Left",
                GamepadButton.DpadRight => "D-Right",
                _ => FormatButtonName(button),
            };
        }

        return button switch
        {
            GamepadButton.South => "A",
            GamepadButton.East => "B",
            GamepadButton.West => "X",
            GamepadButton.North => "Y",
            GamepadButton.L1 => "LB",
            GamepadButton.R1 => "RB",
            GamepadButton.L2 => "LT",
            GamepadButton.R2 => "RT",
            GamepadButton.Select => "View",
            GamepadButton.Start => "Menu",
            GamepadButton.L3 => "LS",
            GamepadButton.R3 => "RS",
            GamepadButton.DpadUp => "D-Up",
            GamepadButton.DpadDown => "D-Down",
            GamepadButton.DpadLeft => "D-Left",
            GamepadButton.DpadRight => "D-Right",
            _ => FormatButtonName(button),
        };
    }

    public string Format() => Modifier.HasValue
        ? $"{FormatButtonName(Modifier.Value)}+{FormatButtonName(Button)}"
        : FormatButtonName(Button);

    public string ToDisplayLabel(GamepadLayoutPreset layout = GamepadLayoutPreset.Xbox) => Modifier.HasValue
        ? $"{FormatButtonDisplayLabel(Modifier.Value, layout)}+{FormatButtonDisplayLabel(Button, layout)}"
        : FormatButtonDisplayLabel(Button, layout);

    public bool IsHeld(uint buttonsMask)
    {
        uint btnBit = 1u << (int)Button;
        if ((buttonsMask & btnBit) == 0)
        {
            return false;
        }

        if (Modifier.HasValue)
        {
            uint modBit = 1u << (int)Modifier.Value;
            return (buttonsMask & modBit) != 0;
        }

        return true;
    }

    public bool IsJustPressed(uint buttonsMask, uint pressedMask)
    {
        uint btnBit = 1u << (int)Button;
        if ((pressedMask & btnBit) == 0)
        {
            return false;
        }

        if (Modifier.HasValue)
        {
            uint modBit = 1u << (int)Modifier.Value;
            return (buttonsMask & modBit) != 0;
        }

        return true;
    }

    public override string ToString() => Format();

    public bool Equals(GamepadBinding other) => Button == other.Button && Modifier == other.Modifier;

    public override bool Equals(object? obj) => obj is GamepadBinding other && Equals(other);

    public override int GetHashCode() => HashCode.Combine((int)Button, Modifier.HasValue ? (int)Modifier.Value : -1);

    public static bool operator ==(GamepadBinding left, GamepadBinding right) => left.Equals(right);

    public static bool operator !=(GamepadBinding left, GamepadBinding right) => !left.Equals(right);
}

/// <summary>
/// NativeAOT-safe JSON converter for <see cref="GamepadBinding"/>.
/// Serializes as canonical string (e.g. <c>"South"</c> or <c>"Select+R1"</c>); deserializes string or object form.
/// </summary>
public sealed class GamepadBindingJsonConverter : JsonConverter<GamepadBinding>
{
    public override GamepadBinding Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? raw = reader.GetString();
            if (GamepadBinding.TryParse(raw, out GamepadBinding parsed))
            {
                return parsed;
            }

            throw new JsonException($"Invalid GamepadBinding value '{raw}'.");
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            GamepadButton? button = null;
            GamepadButton? modifier = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (!button.HasValue)
                    {
                        throw new JsonException("GamepadBinding object missing valid 'button' property.");
                    }

                    return new GamepadBinding(button.Value, modifier);
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw new JsonException("Unexpected token inside GamepadBinding object.");
                }

                string? propName = reader.GetString();
                if (!reader.Read())
                {
                    throw new JsonException("Unexpected end of JSON inside GamepadBinding object.");
                }

                if (string.Equals(propName, "button", StringComparison.OrdinalIgnoreCase))
                {
                    button = ReadOptionalButton(ref reader);
                }
                else if (string.Equals(propName, "modifier", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(propName, "modifierButton", StringComparison.OrdinalIgnoreCase))
                {
                    modifier = ReadOptionalButton(ref reader);
                }
                else
                {
                    reader.Skip();
                }
            }
        }

        throw new JsonException($"Unexpected token {reader.TokenType} when reading GamepadBinding.");
    }

    public override void Write(Utf8JsonWriter writer, GamepadBinding value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.Format());
    }

    private static GamepadButton? ReadOptionalButton(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? s = reader.GetString();
            if (string.IsNullOrWhiteSpace(s))
            {
                return null;
            }

            if (GamepadBinding.TryParseButton(s.AsSpan().Trim(), out GamepadButton parsed))
            {
                return parsed;
            }

            throw new JsonException($"Invalid GamepadButton value '{s}'.");
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetByte(out byte b) && b <= (byte)GamepadButton.DpadRight)
        {
            return (GamepadButton)b;
        }

        throw new JsonException($"Unexpected token {reader.TokenType} when reading GamepadButton.");
    }
}
