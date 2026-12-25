using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Packager;

/// <summary>
/// Controls whether compilation overrides <c>setting.json</c>'s <c>UseNewRandom</c> option.
/// </summary>
public enum RandomModeOverride : byte
{
    /// <summary>Use whatever <c>UseNewRandom</c> value is configured in <c>setting.json</c> / config.</summary>
    FollowSettingJson = 0,

    /// <summary>Force deterministic rollback-safe SFMT RNG (<c>UseNewRandom = false</c>).</summary>
    OldSfmt = 1,

    /// <summary>Force .NET <see cref="Random"/> (<c>UseNewRandom = true</c>, fresh on rollback).</summary>
    NewRandom = 2,
}

/// <summary>
/// Immutable parameters for a single compile + pack operation.
/// </summary>
public sealed record PackRequest(
    string SourceDirectory,
    string OutputHepPath,
    bool CompiledOnly = true,
    bool Compress = true,
    RandomModeOverride RandomMode = RandomModeOverride.FollowSettingJson,
    IReadOnlyList<string>? ExcludePaths = null,
    bool IncludeDotDirectories = false,
    CompilerOptionsOverride? CompilerOptionsOverride = null,
    bool IncludePlugins = true);

/// <summary>
/// Progress notification emitted by <see cref="PackagerService"/> during compile and pack phases.
/// </summary>
public sealed record PackProgress(string StageKey, string? Detail = null);

/// <summary>
/// Captures a non-fatal pack-time soft resource cap exceedance on the embedded bytecode module.
/// Packing still succeeds, while runtimes with default soft limits will prompt the user or require <c>--allow-large-package</c>.
/// </summary>
public sealed record PackSoftLimitWarning(
    string ResourceKey,
    string EntryPath,
    long ActualValue,
    long LimitValue,
    long UncompressedBytes,
    long? CompressedBytes);

/// <summary>
/// Captures the complete outcome of a compile + pack operation, including compile diagnostics or runtime errors.
/// </summary>
public sealed record PackResult(
    bool Success,
    string SourceDirectory,
    string OutputHepPath,
    uint EntryCount,
    long OutputSizeBytes,
    int FunctionCount,
    int InstructionCount,
    bool IncludesPrebuiltBytecode,
    int WarningCount,
    int ErrorCount,
    IReadOnlyList<Diagnostic> Diagnostics,
    string? ValidationErrorKey = null,
    string? ErrorMessage = null,
    Exception? Exception = null,
    IReadOnlyList<(string Key, string Value)>? AppliedCompilerOverrides = null,
    IReadOnlyList<PackSoftLimitWarning>? SoftLimitWarnings = null,
    int PackedPluginCount = 0)
{
    public bool HasCompileFailure => !Success && Exception is EmueraCompileException;

    public int InfoCount => Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Info);
}
