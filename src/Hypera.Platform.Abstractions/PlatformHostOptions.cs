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

    public string GetResolvedDataRoot() => Path.GetFullPath(DataRootDirectory);

    public string GetDatabaseFilePath() => Path.Combine(GetResolvedDataRoot(), "hypera.db");

    public string GetApprovedResourceLimitsFilePath() => Path.Combine(GetResolvedDataRoot(), "approved-resource-limits.json");

    public string GetPackagesDirectory() => Path.Combine(GetResolvedDataRoot(), "packages");

    public string GetSourcesDirectory() => Path.Combine(GetResolvedDataRoot(), "sources");

    public string GetLocalesDirectory() => Path.Combine(GetResolvedDataRoot(), "locales");

    public string GetImeDirectory() => Path.Combine(GetResolvedDataRoot(), "ime");

    public string GetUserAppSaveDirectory(Guid userId, Guid appId) =>
        Path.Combine(GetResolvedDataRoot(), "saves", userId.ToString("N"), appId.ToString("N"));
}
