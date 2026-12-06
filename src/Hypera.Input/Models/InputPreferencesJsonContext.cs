using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hypera.Input.Models;

/// <summary>
/// Source-generated System.Text.Json context (compact) for NativeAOT-safe serialization of <see cref="InputPreferences"/>.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = false)]
[JsonSerializable(typeof(InputPreferences))]
[JsonSerializable(typeof(Dictionary<GameAction, List<KeyChord>>))]
[JsonSerializable(typeof(Dictionary<GameAction, List<GamepadBinding>>))]
[JsonSerializable(typeof(List<KeyChord>))]
[JsonSerializable(typeof(List<GamepadBinding>))]
[JsonSerializable(typeof(KeyChord))]
[JsonSerializable(typeof(GamepadBinding))]
public sealed partial class InputPreferencesJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Source-generated System.Text.Json context (indented) for human-readable configuration files.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true)]
[JsonSerializable(typeof(InputPreferences))]
public sealed partial class InputPreferencesIndentedJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Zero-reflection helpers for serializing and safely deserializing <see cref="InputPreferences"/>.
/// </summary>
public static class InputPreferencesSerializer
{
    public static string Serialize(InputPreferences preferences, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return indented
            ? JsonSerializer.Serialize(preferences, InputPreferencesIndentedJsonContext.Default.InputPreferences)
            : JsonSerializer.Serialize(preferences, InputPreferencesJsonContext.Default.InputPreferences);
    }

    public static InputPreferences DeserializeOrDefault(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new InputPreferences();
        }

        try
        {
            InputPreferences? parsed = JsonSerializer.Deserialize(json, InputPreferencesJsonContext.Default.InputPreferences);
            return parsed is not null ? parsed.Normalize() : new InputPreferences();
        }
        catch (JsonException)
        {
            return new InputPreferences();
        }
        catch (ArgumentException)
        {
            return new InputPreferences();
        }
        catch (NotSupportedException)
        {
            return new InputPreferences();
        }
    }

    public static bool TryDeserialize(string? json, out InputPreferences preferences)
    {
        preferences = new InputPreferences();
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            InputPreferences? parsed = JsonSerializer.Deserialize(json, InputPreferencesJsonContext.Default.InputPreferences);
            if (parsed is null)
            {
                return false;
            }

            preferences = parsed.Normalize();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}
