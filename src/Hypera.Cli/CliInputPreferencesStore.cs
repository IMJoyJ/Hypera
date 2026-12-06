using System.Text;
using System.Text.Json;
using Hypera.Configuration;
using Hypera.Input.Models;

namespace Hypera.Cli;

/// <summary>
/// Read-only loader for the shared <c>"input"</c> section of <c>config.json</c>
/// (matching <see cref="WindowStatePreferenceStore"/> path conventions while ignoring and never
/// modifying sibling top-level sections such as <c>"window"</c> or <c>"undo"</c>).
/// Falls back cleanly to default <see cref="KeyboardInputMode.Legacy"/> preferences if the file
/// or section is missing, unreadable, or malformed.
/// </summary>
internal static class CliInputPreferencesStore
{
    public const string InputSectionName = "input";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Resolves the existing <c>config.json</c> path, preferring <paramref name="preferredDirectory"/>
    /// and falling back to <paramref name="fallbackDirectory"/> (or <see cref="AppContext.BaseDirectory"/>)
    /// when no <c>config.json</c> exists in the preferred directory.
    /// Returns <see langword="null"/> if neither location exists.
    /// </summary>
    public static string? ResolveExistingConfigPath(string? preferredDirectory, string? fallbackDirectory = null)
    {
        string? primaryPath = !string.IsNullOrWhiteSpace(preferredDirectory)
            ? TryResolveFullPath(preferredDirectory)
            : null;
        if (primaryPath is not null && File.Exists(primaryPath))
        {
            return primaryPath;
        }

        string effectiveFallback = !string.IsNullOrWhiteSpace(fallbackDirectory)
            ? fallbackDirectory
            : AppContext.BaseDirectory;
        string? fallbackPath = TryResolveFullPath(effectiveFallback);
        if (fallbackPath is not null &&
            !string.Equals(fallbackPath, primaryPath, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(fallbackPath))
        {
            return fallbackPath;
        }

        return null;
    }

    /// <summary>
    /// Loads <see cref="InputPreferences"/> read-only for the given host directories, applying an optional
    /// ephemeral CLI <paramref name="modeOverride"/> without writing back to disk.
    /// </summary>
    public static InputPreferences LoadForDirectory(
        string? preferredDirectory,
        string? fallbackDirectory = null,
        KeyboardInputMode? modeOverride = null)
    {
        string? configPath = ResolveExistingConfigPath(preferredDirectory, fallbackDirectory);
        InputPreferences prefs = LoadFromFile(configPath);
        if (modeOverride.HasValue && Enum.IsDefined(modeOverride.Value))
        {
            prefs.KeyboardMode = modeOverride.Value;
        }

        return prefs.Normalize();
    }

    /// <summary>
    /// Loads the shared <see cref="UndoPreference"/> from <c>config.json</c> if a config file exists;
    /// otherwise returns <see langword="null"/> so the engine keeps its configured default.
    /// </summary>
    public static UndoPreference? LoadUndoPreferenceForDirectory(
        string? preferredDirectory,
        string? fallbackDirectory = null)
    {
        string? configPath = ResolveExistingConfigPath(preferredDirectory, fallbackDirectory);
        if (configPath is null)
        {
            return null;
        }

        return WindowStatePreferenceStore.LoadConfig(configPath).Undo;
    }

    /// <summary>
    /// Reads and parses the <c>"input"</c> section from <paramref name="filePath"/> using zero-reflection
    /// STJ source generation (<see cref="InputPreferencesSerializer"/>). Never throws on missing/corrupt input.
    /// </summary>
    public static InputPreferences LoadFromFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new InputPreferences();
        }

        try
        {
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            return LoadFromJson(json);
        }
        catch (IOException)
        {
            return new InputPreferences();
        }
        catch (UnauthorizedAccessException)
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

    /// <summary>
    /// Extracts and deserializes the case-insensitive <c>"input"</c> object property from a root
    /// <c>config.json</c> payload while ignoring all unrelated sibling properties.
    /// </summary>
    public static InputPreferences LoadFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new InputPreferences();
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new InputPreferences();
            }

            if (!TryGetPropertyIgnoreCase(doc.RootElement, InputSectionName, out JsonElement inputElement) ||
                inputElement.ValueKind != JsonValueKind.Object)
            {
                return new InputPreferences();
            }

            return InputPreferencesSerializer.TryDeserialize(inputElement.GetRawText(), out InputPreferences parsed)
                ? parsed
                : new InputPreferences();
        }
        catch (JsonException)
        {
            return new InputPreferences();
        }
        catch (ArgumentException)
        {
            return new InputPreferences();
        }
    }

    private static string? TryResolveFullPath(string directory)
    {
        try
        {
            return WindowStatePreferenceStore.ResolveFilePath(directory);
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (PathTooLongException)
        {
            return null;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
