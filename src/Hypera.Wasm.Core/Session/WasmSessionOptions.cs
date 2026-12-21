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
}
