using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.VirtualFs;

namespace Hypera.Standalone;

/// <summary>
/// Persisted per-game plugin policy preferences stored alongside <c>plugins.json</c> in
/// <c>plugin-policy.json</c> without polluting Core's canonical <see cref="PluginSettings"/> format.
/// </summary>
public sealed record StandalonePluginPreferences
{
    public bool AllowPlugins { get; init; } = true;
    public bool AllowShipped { get; init; } = true;
    public bool AutoEnableNewPlugins { get; init; } = true;
    public bool StrictConflicts { get; init; }
    public bool DeclarePluginInstructions { get; init; }
    public bool RequireVerified { get; init; }
    public bool AllowPluginNetwork { get; init; } = true;
    public bool AllowPluginStorage { get; init; } = true;
    public string? TrustBundlePath { get; init; }
    public string? TrustServiceUrl { get; init; } = OfficialPluginTrustDefaults.DefaultServiceBaseUrl;
    public bool UseOfficialTrustDefaults { get; init; } = true;
    public List<string> TrustRootKeyPaths { get; init; } = [];
    public List<string> AuthorKeyPaths { get; init; } = [];

    public static StandalonePluginPreferences Default { get; } = new();
}

/// <summary>
/// Optional command-line overrides forwarded from <see cref="StandaloneLaunchOptions"/> into
/// <see cref="StandalonePluginManager.Resolve"/>.
/// </summary>
public sealed record StandalonePluginLaunchOverrides
{
    public IReadOnlyList<string> ExtraPluginDirectories { get; init; } = [];
    public bool DisableAllPlugins { get; init; }
    public bool DisableShippedPlugins { get; init; }
    public bool DisableGlobalPlugins { get; init; }
    public bool DeclarePluginInstructions { get; init; }
    public bool StrictConflicts { get; init; }

    public static StandalonePluginLaunchOverrides None { get; } = new();
}

/// <summary>
/// Complete resolved snapshot of native <c>.hpx</c> plugins for a running <see cref="StandaloneGameSession"/>.
/// </summary>
public sealed record StandalonePluginSnapshot(
    string SettingsFilePath,
    string PolicyFilePath,
    string LocalPluginsDirectory,
    string? GlobalPluginsDirectory,
    StandalonePluginPreferences Preferences,
    PluginPolicy Policy,
    PluginCatalog Catalog,
    PluginResolution Resolution,
    string? SettingsLoadWarning,
    string? TrustBundleError,
    string? ConfigFilePath = null,
    PluginConfigValues? ConfigValues = null,
    PluginSecretStore? SecretStore = null);

/// <summary>
/// Discovers, resolves, validates, and persists native <c>.hpx</c> plugin configuration for
/// <c>Hypera.Standalone</c> across local, global, and game-shipped plugin sources.
/// </summary>
public static class StandalonePluginManager
{
    public const string SettingsFileName = "plugins.json";
    public const string PolicyFileName = "plugin-policy.json";
    public const string ConfigFileName = "plugin-settings.json";
    public const string SecretsFileName = "plugin-secrets.json";
    public const string ConsentFileName = "plugin-consent.json";

    private static readonly JsonSerializerOptions PolicyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string? ResolveGlobalPluginsDirectory()
    {
        string? envDisabled = Environment.GetEnvironmentVariable("HYPERA_DISABLE_GLOBAL_PLUGINS");
        if (string.Equals(envDisabled, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(envDisabled, "true", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? envOverride = Environment.GetEnvironmentVariable("HYPERA_PLUGINS_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride.Trim());
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? null
            : Path.Combine(localAppData, "Hypera", "plugins");
    }

    public static StandalonePluginSnapshot Resolve(
        StandaloneLaunchTarget target,
        IVirtualFileSystem basePackageVfs,
        StandalonePluginLaunchOverrides? overrides = null,
        bool persistDiscoveredSettings = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(basePackageVfs);

        overrides ??= StandalonePluginLaunchOverrides.None;
        string saveDir = Path.GetFullPath(target.SaveDirectory);
        string settingsPath = Path.Combine(saveDir, SettingsFileName);
        string policyPath = Path.Combine(saveDir, PolicyFileName);
        string configPath = Path.Combine(saveDir, ConfigFileName);
        string secretsPath = Path.Combine(saveDir, SecretsFileName);
        string consentPath = Path.Combine(saveDir, ConsentFileName);
        string localPluginsDir = Path.Combine(saveDir, "plugins");
        string? globalPluginsDir = overrides.DisableGlobalPlugins ? null : ResolveGlobalPluginsDirectory();
        var secretStore = new PluginSecretStore(secretsPath, consentPath);
        PluginConfigValues configValues = LoadConfigValues(configPath);

        StandalonePluginPreferences storedPrefs = LoadPreferences(policyPath);
        StandalonePluginPreferences effectivePrefs = storedPrefs with
        {
            AllowPlugins = !overrides.DisableAllPlugins && storedPrefs.AllowPlugins,
            AllowShipped = !overrides.DisableShippedPlugins && storedPrefs.AllowShipped,
            DeclarePluginInstructions = overrides.DeclarePluginInstructions || storedPrefs.DeclarePluginInstructions,
            StrictConflicts = overrides.StrictConflicts || storedPrefs.StrictConflicts,
        };

        IPluginTrustProvider? trustProvider = TryLoadTrustProvider(effectivePrefs, out string? trustError);
        var policy = new PluginPolicy
        {
            AllowPlugins = effectivePrefs.AllowPlugins,
            AllowShipped = effectivePrefs.AllowShipped,
            AutoEnableNewPlugins = effectivePrefs.AutoEnableNewPlugins,
            Conflicts = effectivePrefs.StrictConflicts ? PluginConflictPolicy.Refuse : PluginConflictPolicy.Override,
            Trust = trustProvider,
            RequireVerified = effectivePrefs.RequireVerified,
        };

        PluginSettings loadedSettings = LoadSettings(settingsPath, out string? settingsWarning, out bool parsedExistingSettings);

        if (!policy.AllowPlugins)
        {
            return new StandalonePluginSnapshot(
                settingsPath,
                policyPath,
                localPluginsDir,
                globalPluginsDir,
                effectivePrefs,
                policy,
                new PluginCatalog([], []),
                new PluginResolution([], [], loadedSettings),
                settingsWarning,
                trustError,
                configPath,
                configValues,
                secretStore);
        }

        List<PluginSource> sources = BuildPluginSources(target, basePackageVfs, localPluginsDir, globalPluginsDir, overrides, policy);
        PluginCatalog catalog = PluginCatalog.Scan(sources);
        PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, loadedSettings, policy);

        if (persistDiscoveredSettings &&
            settingsWarning is null &&
            !resolution.Settings.Equals(loadedSettings) &&
            (parsedExistingSettings || !catalog.Plugins.IsEmpty))
        {
            TrySaveSettings(settingsPath, resolution.Settings);
        }

        return new StandalonePluginSnapshot(
            settingsPath,
            policyPath,
            localPluginsDir,
            globalPluginsDir,
            effectivePrefs,
            policy,
            catalog,
            resolution,
            settingsWarning,
            trustError,
            configPath,
            configValues,
            secretStore);
    }

    public static PluginConfigValues LoadConfigValues(string configFilePath)
    {
        if (string.IsNullOrWhiteSpace(configFilePath) || !File.Exists(configFilePath))
        {
            return PluginConfigValues.Empty;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(configFilePath);
            return PluginConfigValues.TryParse(raw, configFilePath, out PluginConfigValues parsed, out _)
                ? parsed
                : PluginConfigValues.Empty;
        }
        catch
        {
            return PluginConfigValues.Empty;
        }
    }

    public static bool TrySaveConfigValues(string configFilePath, PluginConfigValues values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (string.IsNullOrWhiteSpace(configFilePath))
        {
            return false;
        }

        return TryWriteAtomic(configFilePath, values.ToUtf8Json());
    }

    public static StandalonePluginPreferences LoadPreferences(string policyFilePath)
    {
        if (string.IsNullOrWhiteSpace(policyFilePath) || !File.Exists(policyFilePath))
        {
            return StandalonePluginPreferences.Default;
        }

        try
        {
            string json = File.ReadAllText(policyFilePath, Encoding.UTF8);
            StandalonePluginPreferences? parsed = JsonSerializer.Deserialize<StandalonePluginPreferences>(json, PolicyJsonOptions);
            return parsed ?? StandalonePluginPreferences.Default;
        }
        catch
        {
            return StandalonePluginPreferences.Default;
        }
    }

    public static bool TrySavePreferences(string policyFilePath, StandalonePluginPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (string.IsNullOrWhiteSpace(policyFilePath))
        {
            return false;
        }

        string json = JsonSerializer.Serialize(preferences, PolicyJsonOptions);
        return TryWriteAtomic(policyFilePath, Encoding.UTF8.GetBytes(json));
    }

    public static PluginSettings LoadSettings(
        string settingsFilePath,
        out string? warning,
        out bool loadedFromExistingFile)
    {
        warning = null;
        loadedFromExistingFile = false;
        if (string.IsNullOrWhiteSpace(settingsFilePath) || !File.Exists(settingsFilePath))
        {
            return PluginSettings.Empty;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(settingsFilePath);
            if (PluginSettings.TryParse(raw, settingsFilePath, out PluginSettings parsed, out Diagnostic? problem))
            {
                loadedFromExistingFile = true;
                return parsed;
            }

            warning = problem is { } diag
                ? $"{diag.Code}: {diag.FormatMessage(HyperaLocalizer.Default)}"
                : "Failed to parse plugins.json.";
            return PluginSettings.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warning = ex.Message;
            return PluginSettings.Empty;
        }
    }

    public static bool TrySaveSettings(string settingsFilePath, PluginSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settingsFilePath))
        {
            return false;
        }

        return TryWriteAtomic(settingsFilePath, settings.ToUtf8Json());
    }

    private static List<PluginSource> BuildPluginSources(
        StandaloneLaunchTarget target,
        IVirtualFileSystem basePackageVfs,
        string localPluginsDir,
        string? globalPluginsDir,
        StandalonePluginLaunchOverrides overrides,
        PluginPolicy policy)
    {
        var sources = new List<PluginSource>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            string full = Path.GetFullPath(path);
            if (seenDirs.Add(full))
            {
                sources.Add(PluginSource.FromDirectory(full));
            }
        }

        // 1. Explicit CLI --plugins-dir directories (highest priority)
        foreach (string extra in overrides.ExtraPluginDirectories)
        {
            AddDir(extra);
        }

        // 2. Local <SaveDirectory>/plugins (external to .hep/.zip/bundle, or separate save dir).
        // When running directly from a raw game folder with SaveDirectory == target.Path,
        // <target.Path>/plugins is already scanned as the shipped package source below.
        bool localIsTargetRootPlugins = target.Kind == StandaloneTargetKind.Directory &&
            string.Equals(
                Path.GetFullPath(target.SaveDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(target.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        if (!localIsTargetRootPlugins)
        {
            AddDir(localPluginsDir);
        }

        // 3. Global user plugins directory (%LOCALAPPDATA%/Hypera/plugins)
        AddDir(globalPluginsDir);

        // 4. Shipped plugins inside the base game package (always lowest priority)
        if (policy.AllowShipped)
        {
            sources.Add(PluginSource.FromPackage(basePackageVfs, "plugins"));
        }

        return sources;
    }

    private static IPluginTrustProvider? TryLoadTrustProvider(
        StandalonePluginPreferences prefs,
        out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(prefs.TrustBundlePath))
        {
            if (!prefs.UseOfficialTrustDefaults)
            {
                return null;
            }

            var extraAuthorKeys = new List<ReadOnlyMemory<byte>>();
            if (prefs.AuthorKeyPaths is { Count: > 0 })
            {
                foreach (string authorPath in prefs.AuthorKeyPaths)
                {
                    if (File.Exists(authorPath))
                    {
                        try
                        {
                            extraAuthorKeys.Add(ReadKeyFileBytes(authorPath));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
                        {
                        }
                    }
                }
            }

            string? resolvedUrl = OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl(prefs.TrustServiceUrl);
            var clientOptions = new PluginTrustClientOptions
            {
                ServiceBaseUrl = resolvedUrl,
                CacheDirectory = OfficialPluginTrustDefaults.ResolveDefaultCacheDirectory(),
                AdditionalAuthorPublicKeys = extraAuthorKeys,
            };

            using var client = new PluginTrustClient(clientOptions);
            PluginTrustLocalSnapshot local = client.LoadLocal();
            error = local.Warning;

            if (local.NeedsRefresh && !string.IsNullOrWhiteSpace(resolvedUrl))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var bgClient = new PluginTrustClient(clientOptions);
                        await bgClient.RefreshAsync(force: false);
                    }
                    catch
                    {
                        // Background trust refresh is strictly best-effort and never interrupts offline play.
                    }
                });
            }

            return local.Bundle;
        }

        if (!File.Exists(prefs.TrustBundlePath))
        {
            error = $"Trust bundle not found: '{prefs.TrustBundlePath}'.";
            return null;
        }

        if (prefs.TrustRootKeyPaths is not { Count: > 0 })
        {
            error = "Trust bundle configured without any root public keys.";
            return null;
        }

        try
        {
            byte[] bundleBytes = File.ReadAllBytes(prefs.TrustBundlePath);
            var rootKeys = new List<ReadOnlyMemory<byte>>(prefs.TrustRootKeyPaths.Count);
            foreach (string rootPath in prefs.TrustRootKeyPaths)
            {
                if (!File.Exists(rootPath))
                {
                    error = $"Trust root public key not found: '{rootPath}'.";
                    return null;
                }

                rootKeys.Add(ReadKeyFileBytes(rootPath));
            }

            PluginTrustLoadResult loaded = PluginTrustBundle.Open(bundleBytes, rootKeys);
            if (loaded.Bundle is null)
            {
                error = loaded.Problem is { } diag
                    ? $"{diag.Code}: {diag.FormatMessage(HyperaLocalizer.Default)}"
                    : "Failed to verify trust bundle.";
                return null;
            }

            PluginTrustBundle bundle = loaded.Bundle;
            if (prefs.AuthorKeyPaths is { Count: > 0 })
            {
                foreach (string authorPath in prefs.AuthorKeyPaths)
                {
                    if (File.Exists(authorPath))
                    {
                        bundle = bundle.WithPublicKey(ReadKeyFileBytes(authorPath));
                    }
                }
            }

            return bundle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException or ArgumentException or InvalidDataException)
        {
            error = $"Failed to load trust bundle: {ex.Message}";
            return null;
        }
    }

    private static byte[] ReadKeyFileBytes(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        ReadOnlySpan<byte> pemStart = "-----BEGIN "u8;
        if (raw.Length >= 32 && raw.Length <= 64 * 1024 && raw.AsSpan().IndexOf(pemStart) >= 0)
        {
            string text = Encoding.ASCII.GetString(raw);
            var sb = new StringBuilder();
            bool inBody = false;
            foreach (string line in text.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("-----BEGIN ", StringComparison.Ordinal))
                {
                    inBody = true;
                    continue;
                }

                if (trimmed.StartsWith("-----END ", StringComparison.Ordinal))
                {
                    break;
                }

                if (inBody && trimmed.Length > 0)
                {
                    sb.Append(trimmed);
                }
            }

            if (sb.Length > 0)
            {
                return Convert.FromBase64String(sb.ToString());
            }
        }

        return raw;
    }

    private static bool TryWriteAtomic(string path, byte[] bytes)
    {
        string tmp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
            }

            return false;
        }
    }
}
