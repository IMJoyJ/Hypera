using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hypera.Standalone;

/// <summary>
/// Controls how <see cref="MainForm"/> renders its OS window title bar and taskbar caption.
/// </summary>
public enum WindowTitleMode
{
    /// <summary>
    /// Display the active game's title (including runtime <c>WINDOW_TITLE</c> mutations).
    /// </summary>
    FollowGame = 0,

    /// <summary>
    /// Always display a user-defined caption (privacy mode) so game titles are never exposed.
    /// </summary>
    Custom = 1,
}

/// <summary>
/// Persisted window-title privacy preference stored under top-level <c>"windowTitle"</c> in <c>config.json</c>.
/// </summary>
public sealed record WindowTitlePreference(
    WindowTitleMode Mode = WindowTitleMode.FollowGame,
    string CustomTitle = "")
{
    public const string JsonSectionKey = "windowTitle";
    public const int MaxCustomTitleLength = 256;

    private static readonly JsonDocumentOptions s_readDocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static WindowTitlePreference Default { get; } = new();

    public WindowTitlePreference Normalize()
    {
        WindowTitleMode normalizedMode = Mode is WindowTitleMode.FollowGame or WindowTitleMode.Custom
            ? Mode
            : WindowTitleMode.FollowGame;
        string sanitizedTitle = SanitizeTitle(CustomTitle);
        return new WindowTitlePreference(normalizedMode, sanitizedTitle);
    }

    /// <summary>
    /// Resolves the effective window caption for idle or running states.
    /// In <see cref="WindowTitleMode.Custom"/> mode, an empty custom title falls back to
    /// <paramref name="fallbackAppTitle"/> so the underlying game title is never leaked.
    /// </summary>
    public string ResolveTitle(string? gameOrDefaultTitle, string fallbackAppTitle)
    {
        string safeFallback = string.IsNullOrWhiteSpace(fallbackAppTitle)
            ? "Hypera Standalone"
            : fallbackAppTitle;

        if (Mode == WindowTitleMode.Custom)
        {
            string custom = SanitizeTitle(CustomTitle);
            return custom.Length > 0 ? custom : safeFallback;
        }

        return !string.IsNullOrWhiteSpace(gameOrDefaultTitle)
            ? gameOrDefaultTitle
            : safeFallback;
    }

    /// <summary>
    /// Resolves the window caption while a game package/folder is loading.
    /// In <see cref="WindowTitleMode.Custom"/> mode, loading targets are never exposed in the caption.
    /// </summary>
    public string ResolveLoadingTitle(string? loadingWindowTitle, string fallbackAppTitle)
    {
        if (Mode == WindowTitleMode.Custom)
        {
            return ResolveTitle(null, fallbackAppTitle);
        }

        string safeFallback = string.IsNullOrWhiteSpace(fallbackAppTitle)
            ? "Hypera Standalone"
            : fallbackAppTitle;
        return !string.IsNullOrWhiteSpace(loadingWindowTitle)
            ? loadingWindowTitle
            : safeFallback;
    }

    public static string SanitizeTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, MaxCustomTitleLength));
        bool collapseFollowingSpace = false;
        for (int i = 0; i < raw.Length && sb.Length < MaxCustomTitleLength; i++)
        {
            char c = raw[i];
            if (c is '\r' or '\n' or '\t')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }

                collapseFollowingSpace = true;
                continue;
            }

            if (char.IsControl(c))
            {
                continue;
            }

            if (c == ' ' && collapseFollowingSpace)
            {
                continue;
            }

            collapseFollowingSpace = false;
            sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    public static JsonObject ToJsonObject(WindowTitlePreference preference)
    {
        ArgumentNullException.ThrowIfNull(preference);
        WindowTitlePreference normalized = preference.Normalize();
        return new JsonObject
        {
            ["mode"] = normalized.Mode == WindowTitleMode.Custom ? "custom" : "followGame",
            ["customTitle"] = normalized.CustomTitle,
        };
    }

    public static bool TryReadFromJsonObject(JsonElement root, out WindowTitlePreference preference)
    {
        preference = Default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!TryGetPropertyIgnoreCase(root, JsonSectionKey, out JsonElement section) ||
            section.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        WindowTitleMode mode = WindowTitleMode.FollowGame;
        if (TryGetPropertyIgnoreCase(section, "mode", out JsonElement modeElem))
        {
            if (modeElem.ValueKind == JsonValueKind.String)
            {
                string? rawMode = modeElem.GetString()?.Trim();
                if (string.Equals(rawMode, "custom", StringComparison.OrdinalIgnoreCase))
                {
                    mode = WindowTitleMode.Custom;
                }
                else if (string.Equals(rawMode, "followGame", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(rawMode, "follow", StringComparison.OrdinalIgnoreCase))
                {
                    mode = WindowTitleMode.FollowGame;
                }
            }
            else if (modeElem.ValueKind == JsonValueKind.Number && modeElem.TryGetInt32(out int modeInt))
            {
                mode = modeInt == (int)WindowTitleMode.Custom
                    ? WindowTitleMode.Custom
                    : WindowTitleMode.FollowGame;
            }
        }

        string customTitle = string.Empty;
        if (TryGetPropertyIgnoreCase(section, "customTitle", out JsonElement titleElem) &&
            titleElem.ValueKind == JsonValueKind.String)
        {
            customTitle = titleElem.GetString() ?? string.Empty;
        }

        preference = new WindowTitlePreference(mode, customTitle).Normalize();
        return true;
    }

    public static bool TryLoadFromFile(string? configFilePath, out WindowTitlePreference? preference)
    {
        preference = null;
        if (string.IsNullOrWhiteSpace(configFilePath) || !File.Exists(configFilePath))
        {
            return false;
        }

        try
        {
            string json = File.ReadAllText(configFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            using JsonDocument doc = JsonDocument.Parse(json, s_readDocOptions);
            if (TryReadFromJsonObject(doc.RootElement, out WindowTitlePreference parsed))
            {
                preference = parsed;
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static WindowTitlePreference LoadFromFile(string? configFilePath) =>
        TryLoadFromFile(configFilePath, out WindowTitlePreference? preference) && preference is not null
            ? preference
            : Default;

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
