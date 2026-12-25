using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.VirtualFs;

namespace Hypera.Wasm.Session;

/// <summary>
/// Launch and resource-governance options for a browser/WASM <see cref="WasmRuntimeSession"/>.
/// Defaults are tuned for single-threaded wasm32 workers with bounded sprite/storage memory.
/// </summary>
public sealed class WasmSessionOptions
{
    public const long DefaultMaxSpriteCacheBytes = 48L * 1024 * 1024; // 48 MiB browser-safe pixel cache
    public const long DefaultMaxStorageQuotaBytes = 64L * 1024 * 1024; // 64 MiB per-game writable quota
    public const int DefaultStepInstructionBudget = 1_000_000;
    public const int DefaultStepSliceInstructions = 25_000;

    /// <summary>
    /// When <see langword="true"/>, approves configurable soft resource limits (never bypasses hard CLR/structural ceilings).
    /// </summary>
    public bool AllowLargePackage { get; init; }

    /// <summary>
    /// Optional explicit soft-limit approval callback (takes precedence over <see cref="AllowLargePackage"/>).
    /// </summary>
    public Func<ResourceLimitPromptContext, bool>? SoftLimitApprovalCallback { get; init; }

    /// <summary>
    /// Decoded sprite pixel cache budget in bytes (default: 48 MiB).
    /// </summary>
    public long MaxSpriteCacheBytes { get; init; } = DefaultMaxSpriteCacheBytes;

    /// <summary>
    /// Maximum writable save-storage quota per session in bytes (default: 64 MiB).
    /// </summary>
    public long MaxStorageQuotaBytes { get; init; } = DefaultMaxStorageQuotaBytes;

    /// <summary>
    /// Maximum instructions executed per interactive turn before guarding against infinite loops.
    /// </summary>
    public int StepInstructionBudget { get; init; } = DefaultStepInstructionBudget;

    /// <summary>
    /// Maximum number of turn-level CoW undo checkpoints retained (default: 2; 0 disables undo).
    /// </summary>
    public int MaxUndoSteps { get; init; } = 2;

    /// <summary>
    /// When <see langword="true"/> (default), runtime faults or turn timeouts roll back to the latest undo checkpoint.
    /// </summary>
    public bool AutoRollbackOnError { get; init; } = true;

    /// <summary>
    /// Optional deterministic RNG seed for reproducible execution.
    /// </summary>
    public long? RandomSeed { get; init; }

    /// <summary>
    /// Enables <c>[IF_DEBUG]</c> and <c>;!;</c> directives during compilation/execution.
    /// </summary>
    public bool IsDebugMode { get; init; }

    /// <summary>
    /// Automatically starts <c>BEGIN TITLE</c> system flow upon mount (default: <see langword="true"/>).
    /// </summary>
    public bool AutoStartSystemFlow { get; init; } = true;

    /// <summary>
    /// Optional pre-existing save files hydrated into <see cref="InMemoryWritableStorage"/> before the first step
    /// (for example, loaded from browser OPFS or IndexedDB).
    /// </summary>
    public IReadOnlyDictionary<string, byte[]>? InitialSaveFiles { get; init; }

    /// <summary>Master switch for native <c>.hpx</c> plugins (default: <see langword="true"/>).</summary>
    public bool AllowPlugins { get; init; } = true;

    /// <summary>Whether to load native plugins shipped inside the mounted game archive (default: <see langword="true"/>).</summary>
    public bool AllowShippedPlugins { get; init; } = true;

    /// <summary>Whether newly discovered plugins are automatically enabled (default: <see langword="true"/>).</summary>
    public bool AutoEnableNewPlugins { get; init; } = true;

    /// <summary>When <see langword="true"/>, refuses undeclared conflicts between plugins.</summary>
    public bool StrictPluginConflicts { get; init; }

    /// <summary>When <see langword="true"/>, declares plugin instructions automatically when compiling from source.</summary>
    public bool DeclarePluginInstructions { get; init; }

    /// <summary>When <see langword="true"/>, refuses unsigned or unverified plugins.</summary>
    public bool RequireVerifiedPlugins { get; init; }

    /// <summary>Optional persisted <see cref="Hypera.Plugins.PluginSettings"/> controlling enablement and load order.</summary>
    public PluginSettings? PluginSettings { get; init; }

    /// <summary>Optional externally mounted <c>.hpx</c> archives (for example from OPFS or IndexedDB).</summary>
    public IReadOnlyList<(string Location, byte[] HpxBytes)>? ExternalPluginArchives { get; init; }

    /// <summary>Optional DSSE-signed <see cref="PluginTrustBundle"/> document bytes.</summary>
    public byte[]? PluginTrustBundleBytes { get; init; }

    /// <summary>Trusted ML-DSA-87 root public keys for verifying <see cref="PluginTrustBundleBytes"/>.</summary>
    public IReadOnlyList<byte[]>? PluginTrustRootKeys { get; init; }

    /// <summary>Optional additional ML-DSA-87 author public keys attached to the trust bundle.</summary>
    public IReadOnlyList<byte[]>? PluginAuthorKeys { get; init; }

    /// <summary>
    /// When <see langword="true"/> (default) and <see cref="PluginTrustBundleBytes"/> is not provided,
    /// verifies plugins against the bundled official Hypera floor trust document pinned to the official ML-DSA-87 root public key.
    /// </summary>
    public bool UseOfficialTrustDefaults { get; init; } = true;

    /// <summary>Whether plugins declaring <c>capabilities.storage</c> may read/write private storage backed by <c>InMemoryWritableStorage</c>.</summary>
    public bool AllowPluginStorage { get; init; } = true;

    /// <summary>Optional plugin capability provider (for browser <c>fetch</c>/WebSocket network and storage).</summary>
    public PluginCapabilities? PluginCapabilities { get; init; }

    /// <summary>Optional non-secret plugin settings (<c>HPR_CFG_*</c>).</summary>
    public PluginConfigValues? PluginConfig { get; init; }

    /// <summary>
    /// Optional host glyph rasterizer (such as browser Worker <c>OffscreenCanvas</c>) for characters
    /// missing from embedded and game fonts.
    /// </summary>
    public IGlyphRasterizer? GlyphRasterizer { get; init; }
}
