using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hypera.Configuration;
using Hypera.Input.Localization;
using Hypera.Input.Models;
using Hypera.Localization;

namespace Hypera.Standalone;

/// <summary>
/// Layered localization engine for <c>Hypera.Standalone</c>.
/// Lookup order:
/// <list type="number">
///   <item>External community overlay packs in <c>&lt;appBase&gt;/locales/*.json</c> (requested locale only)</item>
///   <item>Embedded Standalone packs (<c>Hypera.Standalone.Locales.*.json</c>, requested locale only)</item>
///   <item>Shared <see cref="HyperaLocalizer"/> seeded with Core <c>diag.*</c> and <see cref="InputLocales"/> <c>settings.input.*</c> via exact requested-locale lookup</item>
///   <item>English (<c>en</c>) fallback in embedded Standalone packs, then the shared localizer, then key</item>
/// </list>
/// </summary>
internal static class StandaloneInputLocalization
{
    public const string AutoLanguageCode = "auto";
    private const string FallbackLocaleCode = "en";
    private const string EmbeddedPrefix = "Hypera.Standalone.Locales.";

    private static readonly string[] s_preferredOrder = ["en", "ja", "zh-CN"];
    private static readonly JsonDocumentOptions s_localeJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Lock s_sync = new();
    private static readonly HyperaLocalizer s_sharedLocalizer = CreateSharedLocalizer();
    private static readonly Dictionary<string, StandaloneLocalePack> s_builtIn = LoadEmbeddedPacks();
    private static volatile LocaleLayerSnapshot s_snapshot = BuildSnapshot(s_builtIn, LoadExternalPacks());
    private static string s_selectedLanguage = AutoLanguageCode;
    private static string s_effectiveCultureCode = ResolveSystemCultureCode();

    private static HyperaLocalizer CreateSharedLocalizer()
    {
        var localizer = new HyperaLocalizer(loadBuiltIn: true);
        InputLocales.RegisterInto(localizer);
        return localizer;
    }

    public static event Action? LanguageChanged;

    public static string SelectedLanguage => Volatile.Read(ref s_selectedLanguage);

    public static string EffectiveCultureCode => Volatile.Read(ref s_effectiveCultureCode);

    public static string ResolveCultureCode() => EffectiveCultureCode;

    public static string ResolveSystemCultureCode()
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

        return FallbackLocaleCode;
    }

    public static IReadOnlyList<LocaleInfo> GetAvailableLocales() => s_snapshot.AvailableLocales;

    public static LocaleInfo? GetLocaleInfo(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string trimmed = code.Trim();
        IReadOnlyList<LocaleInfo> list = s_snapshot.AvailableLocales;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Code.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return list[i];
            }
        }

        return null;
    }

    public static string NormalizeLanguageCode(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return AutoLanguageCode;
        }

        string trimmed = languageCode.Trim();
        if (trimmed.Equals(AutoLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            return AutoLanguageCode;
        }

        if (trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }

        LocaleLayerSnapshot snap = s_snapshot;
        if (snap.BuiltIn.TryGetValue(trimmed, out StandaloneLocalePack? builtInPack))
        {
            return builtInPack.Info.Code;
        }

        if (snap.External.TryGetValue(trimmed, out StandaloneLocalePack? extPack))
        {
            return extPack.Info.Code;
        }

        return trimmed;
    }

    public static void SetLanguage(string? languageCode)
    {
        string normalized = NormalizeLanguageCode(languageCode);
        string effective = string.Equals(normalized, AutoLanguageCode, StringComparison.Ordinal)
            ? ResolveSystemCultureCode()
            : normalized;

        bool changed;
        lock (s_sync)
        {
            changed = !string.Equals(s_selectedLanguage, normalized, StringComparison.Ordinal)
                || !string.Equals(s_effectiveCultureCode, effective, StringComparison.Ordinal);
            if (changed)
            {
                Volatile.Write(ref s_selectedLanguage, normalized);
                Volatile.Write(ref s_effectiveCultureCode, effective);
            }
        }

        if (changed)
        {
            LanguageChanged?.Invoke();
        }
    }

    public static void ReloadExternalLocales()
    {
        Dictionary<string, StandaloneLocalePack> external = LoadExternalPacks();
        lock (s_sync)
        {
            s_snapshot = BuildSnapshot(s_builtIn, external);
        }
    }

    public static string Get(string key) =>
        TryGetTemplate(key, EffectiveCultureCode, out string template) ? template : key;

    public static string Format(string key, params ReadOnlySpan<string> args)
    {
        string template = TryGetTemplate(key, EffectiveCultureCode, out string resolved)
            ? resolved
            : key;
        return HyperaLocalizer.FormatTemplateSafe(template, args);
    }

    private static bool TryGetTemplate(string key, string requested, out string template)
    {
        if (string.IsNullOrEmpty(key))
        {
            template = string.Empty;
            return false;
        }

        LocaleLayerSnapshot snap = s_snapshot;

        // 1. External community overlay for requested locale (no implicit fallback to "ja").
        if (TryResolvePack(snap.External, requested, out StandaloneLocalePack? extPack)
            && extPack is not null
            && extPack.Entries.TryGetValue(key, out string? extValue))
        {
            template = extValue;
            return true;
        }

        // 2. Embedded Standalone pack for requested locale.
        if (TryResolvePack(snap.BuiltIn, requested, out StandaloneLocalePack? builtInPack)
            && builtInPack is not null
            && builtInPack.Entries.TryGetValue(key, out string? builtInValue))
        {
            template = builtInValue;
            return true;
        }

        // 3. Shared Hypera.Core (diag.*) + Hypera.Input (settings.input.*) packs without implicit "ja" fallback.
        if (s_sharedLocalizer.TryGetExactTemplate(key, requested, out string sharedValue))
        {
            template = sharedValue;
            return true;
        }

        // 4. English fallback in embedded Standalone packs, then shared Core + Input packs.
        if (!requested.Equals(FallbackLocaleCode, StringComparison.OrdinalIgnoreCase))
        {
            if (snap.BuiltIn.TryGetValue(FallbackLocaleCode, out StandaloneLocalePack? enBuiltIn)
                && enBuiltIn.Entries.TryGetValue(key, out string? enBuiltInValue))
            {
                template = enBuiltInValue;
                return true;
            }

            if (s_sharedLocalizer.TryGetExactTemplate(key, FallbackLocaleCode, out string enSharedValue))
            {
                template = enSharedValue;
                return true;
            }
        }

        template = string.Empty;
        return false;
    }

    private static bool TryResolvePack(
        Dictionary<string, StandaloneLocalePack> packs,
        string requested,
        out StandaloneLocalePack? pack)
    {
        if (packs.Count == 0)
        {
            pack = null;
            return false;
        }

        if (packs.TryGetValue(requested, out pack))
        {
            return true;
        }

        int dash = requested.IndexOf('-');
        string prefix = dash > 0 ? requested[..dash] : requested;
        if (dash > 0 && packs.TryGetValue(prefix, out pack))
        {
            return true;
        }

        foreach (StandaloneLocalePack candidate in packs.Values)
        {
            if (candidate.Info.Code.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
            {
                pack = candidate;
                return true;
            }
        }

        pack = null;
        return false;
    }

    private static Dictionary<string, StandaloneLocalePack> LoadEmbeddedPacks()
    {
        var packs = new Dictionary<string, StandaloneLocalePack>(StringComparer.OrdinalIgnoreCase);
        Assembly asm = typeof(StandaloneInputLocalization).Assembly;
        foreach (string resName in asm.GetManifestResourceNames())
        {
            if (!resName.StartsWith(EmbeddedPrefix, StringComparison.Ordinal)
                || !resName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using Stream? stream = asm.GetManifestResourceStream(resName);
            if (stream is null)
            {
                continue;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            string json = reader.ReadToEnd();
            string fallbackCode = resName[EmbeddedPrefix.Length..^5];
            StandaloneLocalePack? pack = ParseLocaleJson(json, fallbackCode, isBuiltIn: true);
            if (pack is not null)
            {
                packs[pack.Info.Code] = pack;
            }
        }

        return packs;
    }

    private static Dictionary<string, StandaloneLocalePack> LoadExternalPacks()
    {
        var packs = new Dictionary<string, StandaloneLocalePack>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string localesDir = Path.Combine(AppContext.BaseDirectory, "locales");
            if (!Directory.Exists(localesDir))
            {
                return packs;
            }

            foreach (string file in Directory.EnumerateFiles(localesDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    string json = File.ReadAllText(file, Encoding.UTF8);
                    string fallbackCode = Path.GetFileNameWithoutExtension(file);
                    StandaloneLocalePack? pack = ParseLocaleJson(json, fallbackCode, isBuiltIn: false);
                    if (pack is not null)
                    {
                        packs[pack.Info.Code] = pack;
                    }
                }
                catch
                {
                    // Skip unreadable or malformed community pack files without crashing host startup.
                }
            }
        }
        catch
        {
            // Ignore filesystem probe failures for optional overlay directory.
        }

        return packs;
    }

    private static LocaleLayerSnapshot BuildSnapshot(
        Dictionary<string, StandaloneLocalePack> builtIn,
        Dictionary<string, StandaloneLocalePack> external)
    {
        var infos = new Dictionary<string, LocaleInfo>(StringComparer.OrdinalIgnoreCase);
        foreach ((string code, StandaloneLocalePack pack) in builtIn)
        {
            infos[code] = pack.Info;
        }

        foreach ((string code, StandaloneLocalePack extPack) in external)
        {
            if (infos.TryGetValue(code, out LocaleInfo? baseInfo))
            {
                string nativeName = !string.IsNullOrWhiteSpace(extPack.Info.NativeName)
                    && !extPack.Info.NativeName.Equals(extPack.Info.Code, StringComparison.OrdinalIgnoreCase)
                    ? extPack.Info.NativeName
                    : baseInfo.NativeName;
                string englishName = !string.IsNullOrWhiteSpace(extPack.Info.EnglishName)
                    && !extPack.Info.EnglishName.Equals(extPack.Info.Code, StringComparison.OrdinalIgnoreCase)
                    ? extPack.Info.EnglishName
                    : baseInfo.EnglishName;
                infos[code] = new LocaleInfo(baseInfo.Code, nativeName, englishName, IsBuiltIn: true);
            }
            else
            {
                infos[code] = extPack.Info;
            }
        }

        var ordered = new List<LocaleInfo>(infos.Count);
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pref in s_preferredOrder)
        {
            if (infos.TryGetValue(pref, out LocaleInfo? info))
            {
                ordered.Add(info);
                emitted.Add(info.Code);
            }
        }

        foreach (LocaleInfo info in infos.Values
            .Where(i => !emitted.Contains(i.Code))
            .OrderBy(static i => i.Code, StringComparer.OrdinalIgnoreCase))
        {
            ordered.Add(info);
        }

        return new LocaleLayerSnapshot(builtIn, external, ordered.ToArray());
    }

    private static StandaloneLocalePack? ParseLocaleJson(string json, string fallbackCode, bool isBuiltIn)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, s_localeJsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? code = null;
            string? nativeName = null;
            string? englishName = null;
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("_meta", StringComparison.Ordinal)
                    && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (prop.Value.TryGetProperty("code", out JsonElement codeEl) && codeEl.ValueKind == JsonValueKind.String)
                    {
                        code = codeEl.GetString();
                    }

                    if (prop.Value.TryGetProperty("nativeName", out JsonElement nativeEl) && nativeEl.ValueKind == JsonValueKind.String)
                    {
                        nativeName = nativeEl.GetString();
                    }

                    if (prop.Value.TryGetProperty("englishName", out JsonElement enEl) && enEl.ValueKind == JsonValueKind.String)
                    {
                        englishName = enEl.GetString();
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    entries[prop.Name] = prop.Value.GetString() ?? string.Empty;
                }
            }

            string finalCode = !string.IsNullOrWhiteSpace(code) ? code.Trim() : fallbackCode.Trim();
            if (string.IsNullOrEmpty(finalCode))
            {
                return null;
            }

            string finalNative = !string.IsNullOrWhiteSpace(nativeName) ? nativeName.Trim() : finalCode;
            string finalEnglish = !string.IsNullOrWhiteSpace(englishName) ? englishName.Trim() : finalNative;
            return new StandaloneLocalePack(new LocaleInfo(finalCode, finalNative, finalEnglish, isBuiltIn), entries);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record StandaloneLocalePack(LocaleInfo Info, Dictionary<string, string> Entries);

    private sealed record LocaleLayerSnapshot(
        Dictionary<string, StandaloneLocalePack> BuiltIn,
        Dictionary<string, StandaloneLocalePack> External,
        IReadOnlyList<LocaleInfo> AvailableLocales);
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
    public const string UiLanguageKey = "uiLanguage";
    public const string WindowTitleSectionKey = WindowTitlePreference.JsonSectionKey;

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
    /// Attempts to read an explicit top-level <c>"uiLanguage"</c> preference from <paramref name="configFilePath"/>.
    /// Returns <see langword="false"/> when the file or property is absent, non-string, or unreadable.
    /// </summary>
    public static bool TryLoadUiLanguage(string? configFilePath, out string? uiLanguage)
    {
        uiLanguage = null;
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
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, UiLanguageKey, out JsonElement langElem) &&
                langElem.ValueKind == JsonValueKind.String)
            {
                uiLanguage = StandaloneInputLocalization.NormalizeLanguageCode(langElem.GetString());
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Loads the persisted top-level <c>"uiLanguage"</c> preference from <paramref name="configFilePath"/>,
    /// defaulting to <c>"auto"</c> when missing, empty, or unreadable.
    /// </summary>
    public static string LoadUiLanguage(string? configFilePath) =>
        TryLoadUiLanguage(configFilePath, out string? uiLanguage) && uiLanguage is not null
            ? uiLanguage
            : StandaloneInputLocalization.AutoLanguageCode;

    /// <summary>
    /// Attempts to read an explicit top-level <c>"windowTitle"</c> preference from <paramref name="configFilePath"/>.
    /// </summary>
    public static bool TryLoadWindowTitle(string? configFilePath, out WindowTitlePreference? windowTitle) =>
        WindowTitlePreference.TryLoadFromFile(configFilePath, out windowTitle);

    /// <summary>
    /// Loads the persisted top-level <c>"windowTitle"</c> preference from <paramref name="configFilePath"/>,
    /// defaulting to <see cref="WindowTitlePreference.Default"/> when missing or unreadable.
    /// </summary>
    public static WindowTitlePreference LoadWindowTitle(string? configFilePath) =>
        WindowTitlePreference.LoadFromFile(configFilePath);

    /// <summary>
    /// Atomically persists <paramref name="preferences"/> under <c>"input"</c> (and optionally updates
    /// <c>"undo"</c> when <paramref name="undoPreference"/> is non-null) in <paramref name="configFilePath"/>,
    /// preserving <c>"window"</c>, <c>"undo"</c>, <c>"uiLanguage"</c>, <c>"windowTitle"</c>, and all unknown sibling sections losslessly.
    /// </summary>
    public static bool TrySave(
        string? configFilePath,
        InputPreferences preferences,
        UndoPreference? undoPreference,
        out string? errorMessage) =>
        TrySave(configFilePath, preferences, undoPreference, uiLanguage: null, windowTitlePreference: null, out errorMessage);

    /// <summary>
    /// Atomically persists <paramref name="preferences"/> under <c>"input"</c> (and optionally updates
    /// <c>"undo"</c> and top-level <c>"uiLanguage"</c> when non-null) in <paramref name="configFilePath"/>,
    /// preserving <c>"window"</c>, <c>"undo"</c>, <c>"uiLanguage"</c>, <c>"windowTitle"</c>, and all unknown sibling sections losslessly.
    /// </summary>
    public static bool TrySave(
        string? configFilePath,
        InputPreferences preferences,
        UndoPreference? undoPreference,
        string? uiLanguage,
        out string? errorMessage) =>
        TrySave(configFilePath, preferences, undoPreference, uiLanguage, windowTitlePreference: null, out errorMessage);

    /// <summary>
    /// Atomically persists <paramref name="preferences"/> under <c>"input"</c> (and optionally updates
    /// <c>"undo"</c>, <c>"uiLanguage"</c>, and <c>"windowTitle"</c> when non-null) in <paramref name="configFilePath"/>,
    /// preserving <c>"window"</c>, <c>"undo"</c>, <c>"uiLanguage"</c>, <c>"windowTitle"</c>, and all unknown sibling sections losslessly.
    /// </summary>
    public static bool TrySave(
        string? configFilePath,
        InputPreferences preferences,
        UndoPreference? undoPreference,
        string? uiLanguage,
        WindowTitlePreference? windowTitlePreference,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(configFilePath))
        {
            errorMessage = StandaloneInputLocalization.Get("standalone.config.emptyPath");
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

            if (uiLanguage is not null)
            {
                RemoveKeyIgnoreCase(root, UiLanguageKey);
                root[UiLanguageKey] = StandaloneInputLocalization.NormalizeLanguageCode(uiLanguage);
            }

            if (windowTitlePreference is not null)
            {
                RemoveKeyIgnoreCase(root, WindowTitleSectionKey);
                root[WindowTitleSectionKey] = WindowTitlePreference.ToJsonObject(windowTitlePreference);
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

    public static bool TrySave(
        string? configFilePath,
        InputPreferences preferences,
        UndoPreference? undoPreference = null,
        string? uiLanguage = null,
        WindowTitlePreference? windowTitlePreference = null) =>
        TrySave(configFilePath, preferences, undoPreference, uiLanguage, windowTitlePreference, out _);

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
