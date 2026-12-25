using Hypera.Platform.Domain;

namespace Hypera.Platform;

/// <summary>
/// Runtime storage and host-mode configuration for <c>Hypera.Platform</c> and browser/WASM hosts.
/// </summary>
public sealed class PlatformHostOptions
{
    public const string LocalAdminDefaultUsername = "local-admin";

    public PlatformHostMode HostMode { get; set; } = PlatformHostMode.MultiUserServer;

    public string DataRootDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "data");

    /// <summary>
    /// Optional explicit SQLite connection string override (e.g. in-memory SQLite in automated tests).
    /// When null or whitespace, defaults to <c>{DataRootDirectory}/hypera.db</c> with foreign keys enabled.
    /// </summary>
    public string? SqliteConnectionStringOverride { get; set; }

    /// <summary>
    /// When false (default in <see cref="PlatformHostMode.MultiUserServer"/>), blocks <c>CALLSHARP</c> plugin execution.
    /// When true on server, allows <c>CALLSHARP</c> only if every binary in the submission is <see cref="BinaryReputationStatus.Trusted"/>.
    /// In <see cref="PlatformHostMode.SingleUserLocalAdmin"/>, plugins are always permitted.
    /// </summary>
    public bool AllowTrustedSharpPluginsOnServer { get; set; }

    /// <summary>
    /// Per-turn wall-clock timeout guard protecting the runtime host against pathological slow/infinite loops.
    /// </summary>
    public TimeSpan StepWallClockTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum number of <c>INPUT*</c> undo checkpoints retained per active session (default: 1; 0 disables undo).
    /// </summary>
    public int MaxUndoSteps { get; set; } = 1;

    /// <summary>
    /// When true (default), runtime faults or turn timeouts automatically roll back to the latest <c>INPUT*</c>
    /// checkpoint while preserving the diagnostic message for user display.
    /// </summary>
    public bool AutoRollbackOnError { get; set; } = true;

    /// <summary>
    /// Maximum pure-CPU bytecode decode parallelism (<c>0</c> = auto bounded by CPU,
    /// <c>1</c> = strictly single-threaded for high-concurrency multi-user Web servers and WASM;
    /// negative values are clamped to <c>1</c>).
    /// </summary>
    public int MaxDecodeParallelism { get; set; } = 0;

    /// <summary>
    /// Optional soft cap override for a single <c>.hep</c> entry's uncompressed byte size
    /// (<see langword="null"/> uses the core default of 256 MiB).
    /// </summary>
    public long? MaxHepSingleEntryUncompressedBytes { get; set; }

    /// <summary>
    /// Optional soft cap override for deserialized <c>.heb</c> instruction count
    /// (<see langword="null"/> uses the core default of 20,000,000).
    /// </summary>
    public int? MaxBytecodeInstructionCount { get; set; }

    /// <summary>
    /// Optional soft cap override for deserialized <c>.heb</c> static variable slot count
    /// (<see langword="null"/> uses the core default of 500,000).
    /// </summary>
    public int? MaxBytecodeStaticVariableCount { get; set; }

    /// <summary>
    /// When <see langword="false"/> (default, fail-safe deny), exceeding a configurable soft resource cap
    /// fails closed on multi-user servers and requires interactive confirmation in
    /// <see cref="PlatformHostMode.SingleUserLocalAdmin"/> mode. Never bypasses hard structural/CLR ceilings.
    /// </summary>
    public bool AllowSoftLimitOverride { get; set; } = false;

    /// <summary>
    /// Master switch for native <c>.hpx</c> plugins across runtime sessions (default: <see langword="true"/>).
    /// </summary>
    public bool AllowNativePlugins { get; set; } = true;

    /// <summary>
    /// Whether multi-user server sessions may run native <c>.hpx</c> plugins shipped inside uploaded game packages.
    /// Defaults to <see langword="false"/> on <see cref="PlatformHostMode.MultiUserServer"/> for tenant safety.
    /// </summary>
    public bool AllowShippedPluginsOnServer { get; set; } = false;

    /// <summary>
    /// Whether newly discovered plugins are automatically enabled by default.
    /// </summary>
    public bool AutoEnableNewPlugins { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/>, refuses conflicting plugins unless their manifest explicitly declares the relation.
    /// </summary>
    public bool StrictPluginConflicts { get; set; } = false;

    /// <summary>
    /// When <see langword="true"/>, refuses unsigned or unverified native plugins.
    /// </summary>
    public bool RequireVerifiedPlugins { get; set; } = false;

    /// <summary>
    /// Optional path to a DSSE-signed <c>PluginTrustBundle</c> JSON document.
    /// </summary>
    public string? PluginTrustBundlePath { get; set; }

    /// <summary>
    /// ML-DSA-87 root public key file paths trusted to verify <see cref="PluginTrustBundlePath"/>.
    /// </summary>
    public List<string> PluginTrustRootKeyPaths { get; set; } = [];

    /// <summary>
    /// Optional additional ML-DSA-87 author public key file paths attached to the trust bundle.
    /// </summary>
    public List<string> PluginAuthorKeyPaths { get; set; } = [];

    /// <summary>
    /// Base URL of the plugin trust service (defaults to <c>https://era.duels.link/plugin-trust</c>,
    /// overridable via <c>HYPERA_TRUST_URL</c> or set to <c>"off"</c> / <see langword="null"/> for offline mode).
    /// </summary>
    public string? PluginTrustServiceUrl { get; set; } = Plugins.OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl();

    /// <summary>
    /// When <see langword="true"/> (default) and no explicit <see cref="PluginTrustBundlePath"/> is configured,
    /// uses the cached/bundled official Hypera trust bundle verified against the pinned public ML-DSA-87 root key.
    /// </summary>
    public bool UseOfficialTrustDefaults { get; set; } = true;

    /// <summary>
    /// Whether multi-user server sessions allow outbound plugin network requests via <c>Hypera.Network</c>
    /// (guarded by <c>NetworkGuard.PublicOnly</c>). Defaults to <see langword="false"/> for tenant safety.
    /// Local single-user hosts allow per-plugin user consent using <c>NetworkGuard.Desktop</c>.
    /// </summary>
    public bool AllowPluginNetworkOnServer { get; set; } = false;

    /// <summary>
    /// Optional server-wide operator host allowlist (patterns accepted by <c>NetworkPattern.TryParse</c>)
    /// further constraining which hosts plugins may contact when <see cref="AllowPluginNetworkOnServer"/> is enabled.
    /// </summary>
    public List<string> AllowedServerPluginNetworkHosts { get; set; } = [];

    /// <summary>Whether plugins declaring <c>capabilities.storage</c> may read/write private key-value storage.</summary>
    public bool AllowPluginStorage { get; set; } = true;

    /// <summary>Optional cap on simultaneous running async plugin tasks per plugin.</summary>
    public int? MaxPluginRunningTasks { get; set; }

    /// <summary>Optional cap on plugin network response bytes.</summary>
    public int? MaxPluginAnswerBytes { get; set; }

    public string GetResolvedDataRoot() => Path.GetFullPath(DataRootDirectory);

    public string GetTrustCacheDirectory() => Path.Combine(GetResolvedDataRoot(), "trust");

    public string GetDatabaseFilePath() => Path.Combine(GetResolvedDataRoot(), "hypera.db");

    public string GetApprovedResourceLimitsFilePath() => Path.Combine(GetResolvedDataRoot(), "approved-resource-limits.json");

    public string GetPackagesDirectory() => Path.Combine(GetResolvedDataRoot(), "packages");

    public string GetSourcesDirectory() => Path.Combine(GetResolvedDataRoot(), "sources");

    public string GetLocalesDirectory() => Path.Combine(GetResolvedDataRoot(), "locales");

    public string GetImeDirectory() => Path.Combine(GetResolvedDataRoot(), "ime");

    public string GetPluginsDirectory() => Path.Combine(GetResolvedDataRoot(), "plugins");

    public string GetUserAppSaveDirectory(Guid userId, Guid appId) =>
        Path.Combine(GetResolvedDataRoot(), "saves", userId.ToString("N"), appId.ToString("N"));

    public string GetUserAppPluginsDirectory(Guid userId, Guid appId) =>
        Path.Combine(GetUserAppSaveDirectory(userId, appId), "plugins");

    public string GetUserAppPluginSettingsPath(Guid userId, Guid appId) =>
        Path.Combine(GetUserAppSaveDirectory(userId, appId), "plugins.json");

    public string GetUserAppPluginPolicyPath(Guid userId, Guid appId) =>
        Path.Combine(GetUserAppSaveDirectory(userId, appId), "plugin-policy.json");

    public string GetUserAppPluginConfigPath(Guid userId, Guid appId) =>
        Path.Combine(GetUserAppSaveDirectory(userId, appId), "plugin-settings.json");

    public string GetUserAppPluginSecretsPath(Guid userId, Guid appId) =>
        Path.Combine(GetUserAppSaveDirectory(userId, appId), "plugin-secrets.json");

    public string GetUserAppPluginConsentPath(Guid userId, Guid appId) =>
        Path.Combine(GetUserAppSaveDirectory(userId, appId), "plugin-consent.json");
}
