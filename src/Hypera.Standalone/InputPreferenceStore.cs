using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hypera.Configuration;
using Hypera.Input.Models;
using Hypera.Localization;

namespace Hypera.Standalone;

/// <summary>
/// Localization helper resolving <c>settings.input.*</c> keys from <see cref="HyperaLocalizer.Default"/>
/// according to the current OS UI culture (<c>zh-CN</c>, <c>ja</c>, or <c>en</c>).
/// </summary>
internal static class StandaloneInputLocalization
{
    public static string ResolveCultureCode()
    {
        string uiName = CultureInfo.CurrentUICulture.Name;
        if (uiName.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }

        if (uiName.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            return "ja";
        }

        return "en";
    }

    public static string Get(string key) =>
        HyperaLocalizer.Default.Get(key, ResolveCultureCode());

    public static string Format(string key, params ReadOnlySpan<string> args) =>
        HyperaLocalizer.Default.Format(key, ResolveCultureCode(), fallbackTemplate: null, args);
}

/// <summary>
/// Reads and writes the <c>"input"</c> (and optional <c>"undo"</c>) top-level sections inside the shared
/// <c>config.json</c> file managed by <see cref="WindowStatePreferenceStore"/>, preserving <c>"window"</c>,
/// <c>"undo"</c>, and all unknown sibling JSON sections losslessly via atomic temp-file replacement.
/// </summary>
public static class InputPreferenceStore
{
    public const string InputSectionKey = "input";
    public const string UndoSectionKey = "undo";
    public const string WindowSectionKey = "window";

    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonDocumentOptions s_readDocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonNodeOptions s_nodeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions s_writeIndentedOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Resolves external OSK <c>.hime</c> override directories in precedence order:
    /// <c>&lt;saveDir&gt;/ime</c> followed by <c>&lt;appBaseDir&gt;/ime</c>.
    /// </summary>
    public static IReadOnlyList<string> ResolveOskOverrideDirectories(string? saveDirectory, string? appBaseDirectory = null)
    {
        var dirs = new List<string>(2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddIfValid(saveDirectory);
        AddIfValid(string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory);

        return dirs;

        void AddIfValid(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            try
            {
                string imeDir = Path.Combine(Path.GetFullPath(root), "ime");
                if (seen.Add(imeDir))
                {
                    dirs.Add(imeDir);
                }
            }
            catch (ArgumentException)
            {
            }
            catch (NotSupportedException)
            {
            }
            catch (PathTooLongException)
            {
            }
        }
    }

    /// <summary>
    /// Loads <see cref="InputPreferences"/> from the <c>"input"</c> section of <paramref name="configFilePath"/>,
    /// gracefully falling back to default (<see cref="KeyboardInputMode.Legacy"/>) on missing or corrupt data.
    /// </summary>
    public static InputPreferences Load(string? configFilePath)
    {
        if (string.IsNullOrWhiteSpace(configFilePath) || !File.Exists(configFilePath))
        {
            return new InputPreferences();
        }

        try
        {
            string json = File.ReadAllText(configFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new InputPreferences();
            }

            using JsonDocument doc = JsonDocument.Parse(json, s_readDocOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new InputPreferences();
            }

            if (!TryGetPropertyIgnoreCase(doc.RootElement, InputSectionKey, out JsonElement inputElem) ||
                inputElem.ValueKind != JsonValueKind.Object)
            {
                return new InputPreferences();
            }

            return InputPreferencesSerializer.TryDeserialize(inputElem.GetRawText(), out InputPreferences parsed)
                ? parsed
                : new InputPreferences();
        }
        catch
        {
            return new InputPreferences();
        }
    }

    /// <summary>
    /// Atomically persists <paramref name="preferences"/> under <c>"input"</c> (and optionally updates
    /// <c>"undo"</c> when <paramref name="undoPreference"/> is non-null) in <paramref name="configFilePath"/>,
    /// preserving <c>"window"</c>, <c>"undo"</c>, and all unknown sibling sections losslessly.
    /// </summary>
    public static bool TrySave(
        string? configFilePath,
        InputPreferences preferences,
        UndoPreference? undoPreference,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(configFilePath))
        {
            errorMessage = "Configuration file path is empty.";
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(configFilePath);
            string? parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            JsonObject root = ReadOrCreateRootObject(fullPath);

            InputPreferences normalized = preferences.Clone().Normalize();
            string inputJson = InputPreferencesSerializer.Serialize(normalized, indented: false);
            JsonNode? inputNode = JsonNode.Parse(inputJson, s_nodeOptions);

            RemoveKeyIgnoreCase(root, InputSectionKey);
            root[InputSectionKey] = inputNode ?? new JsonObject();

            if (undoPreference is not null)
            {
                RemoveKeyIgnoreCase(root, UndoSectionKey);
                root[UndoSectionKey] = new JsonObject
                {
                    ["maxSteps"] = undoPreference.NormalizedMaxSteps,
                    ["autoRollbackOnError"] = undoPreference.AutoRollbackOnError,
                };
            }

            string outputJson = root.ToJsonString(s_writeIndentedOptions);
            WriteAtomicUtf8(fullPath, outputJson);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public static bool TrySave(string? configFilePath, InputPreferences preferences, UndoPreference? undoPreference = null) =>
        TrySave(configFilePath, preferences, undoPreference, out _);

    private static JsonObject ReadOrCreateRootObject(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return new JsonObject();
        }

        try
        {
            string existing = File.ReadAllText(fullPath, Encoding.UTF8);
            if (JsonNode.Parse(existing, s_nodeOptions, s_readDocOptions) is JsonObject obj)
            {
                // Preserve flat legacy hypera.window.json fields by migrating them cleanly into "window".
                if (!ContainsKeyIgnoreCase(obj, WindowSectionKey) && LooksLikeFlatWindowObject(obj))
                {
                    WindowStatePreference migrated = WindowStatePreferenceStore.Load(fullPath);
                    var next = new JsonObject
                    {
                        [WindowSectionKey] = CreateWindowNode(migrated),
                    };
                    foreach (KeyValuePair<string, JsonNode?> kv in obj)
                    {
                        if (!IsFlatWindowKey(kv.Key))
                        {
                            next[kv.Key] = kv.Value?.DeepClone();
                        }
                    }

                    return next;
                }

                return obj;
            }
        }
        catch
        {
            // Ignore malformed JSON on write and overwrite cleanly.
        }

        return new JsonObject();
    }

    private static JsonObject CreateWindowNode(WindowStatePreference window)
    {
        var node = new JsonObject
        {
            ["isMaximized"] = window.IsMaximized,
        };
        if (window.NormalX.HasValue) node["normalX"] = window.NormalX.Value;
        if (window.NormalY.HasValue) node["normalY"] = window.NormalY.Value;
        if (window.NormalWidth.HasValue) node["normalWidth"] = window.NormalWidth.Value;
        if (window.NormalHeight.HasValue) node["normalHeight"] = window.NormalHeight.Value;
        return node;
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

    private static bool ContainsKeyIgnoreCase(JsonObject obj, string key)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void RemoveKeyIgnoreCase(JsonObject obj, string key)
    {
        List<string>? matches = null;
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                matches ??= [];
                matches.Add(kv.Key);
            }
        }

        if (matches is not null)
        {
            for (int i = 0; i < matches.Count; i++)
            {
                obj.Remove(matches[i]);
            }
        }
    }

    private static bool IsFlatWindowKey(string key) =>
        key.Equals("isMaximized", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("normalWidth", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("normalHeight", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("normalX", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("normalY", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeFlatWindowObject(JsonObject obj)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            if (IsFlatWindowKey(kv.Key))
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteAtomicUtf8(string fullPath, string json)
    {
        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, s_utf8NoBom);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }
}
