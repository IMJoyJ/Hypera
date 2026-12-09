using Hypera.Persistence;
using Hypera.Runtime;

namespace Hypera.Mcp.Sessions;

/// <summary>
/// Controls how a session accesses and persists writable user files (saves, dat, text logs).
/// </summary>
public enum McpStorageMode : byte
{
    /// <summary>
    /// Copy-on-Write isolation: optional seed save directory is strictly read-only, while all runtime
    /// writes/deletes live in a private per-session in-memory upper layer.
    /// </summary>
    Cow = 0,

    /// <summary>
    /// Direct disk writes into <c>save_dir</c>, guarded by an exclusive process-wide directory lease.
    /// </summary>
    Direct = 1,
}

public static class McpStorageModeParser
{
    public static McpStorageMode Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return McpStorageMode.Cow;
        }

        string trimmed = raw.Trim();
        if (trimmed.Equals("cow", StringComparison.OrdinalIgnoreCase))
        {
            return McpStorageMode.Cow;
        }

        if (trimmed.Equals("direct", StringComparison.OrdinalIgnoreCase))
        {
            return McpStorageMode.Direct;
        }

        throw new McpSessionException(
            McpErrorCodes.InvalidArgument,
            $"Unsupported storage_mode '{raw}'. Expected 'cow' or 'direct'.");
    }
}

public static class McpErrorCodes
{
    public const string SessionNotFound = "session_not_found";
    public const string SessionBusy = "session_busy";
    public const string MaxSessionsReached = "max_sessions_reached";
    public const string DirectStorageConflict = "direct_storage_conflict";
    public const string SnapshotNotFound = "snapshot_not_found";
    public const string FileNotFound = "file_not_found";
    public const string InvalidArgument = "invalid_argument";
    public const string SessionDisposed = "session_disposed";
    public const string RestoreFailed = "restore_failed";
    public const string PackageLoadFailed = "package_load_failed";
    public const string ResourceLimitExceeded = "resource_limit_exceeded";
    public const string LegacyBytecodeVersion = "legacy_bytecode_version";
}

/// <summary>
/// Typed domain exception thrown by <see cref="McpSessionManager"/> and <see cref="McpGameSession"/>
/// with a stable machine-readable <see cref="ErrorCode"/>.
/// </summary>
public sealed class McpSessionException : Exception
{
    public McpSessionException(string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? McpErrorCodes.InvalidArgument : errorCode;
    }

    public string ErrorCode { get; }
}

public static class McpSessionDefaults
{
    public const int DefaultMaxSessions = 8;
    public const int DefaultDecodeParallelism = 1;
    public const int DefaultIdleTimeoutSec = 900;
    public const int MaxIdleTimeoutSec = 3600;
    public const int DefaultMaxWaits = 200;
    public const int DefaultMaxAnimationFrames = 200;
    public const int DefaultMaxStepIterations = 200_000_000;
    public const long DefaultMaxCowBytes = 64L * 1024 * 1024;
    public const int DefaultFooterButtonCap = 40;
    public const long ShortAnimationMouseTimeoutThresholdMs = 2000L;
}

public sealed record McpLoadGameOptions
{
    public required string Path { get; init; }
    public string? SaveDir { get; init; }
    public McpStorageMode StorageMode { get; init; } = McpStorageMode.Cow;
    public bool AutoAdvanceWait { get; init; } = true;
    public bool AutoSkipAnimations { get; init; } = true;
    public bool IncludeLoc { get; init; } = true;
    public int IdleTimeoutSec { get; init; } = McpSessionDefaults.DefaultIdleTimeoutSec;
    public long? Seed { get; init; }
    public int? LoadSaveSlot { get; init; }
    public int MaxWaits { get; init; } = McpSessionDefaults.DefaultMaxWaits;
    public int MaxAnimationFrames { get; init; } = McpSessionDefaults.DefaultMaxAnimationFrames;
    public int MaxStepIterations { get; init; } = McpSessionDefaults.DefaultMaxStepIterations;
    public long MaxCowBytes { get; init; } = McpSessionDefaults.DefaultMaxCowBytes;
    public bool AllowLargePackage { get; init; }
}

public sealed record McpInputOptions
{
    public string? Value { get; init; }
    public IReadOnlyList<string>? Inputs { get; init; }
    public bool Timeout { get; init; }
    public int? MouseX { get; init; }
    public int? MouseY { get; init; }
    public int? MouseButton { get; init; }
    public bool? AutoAdvanceWait { get; init; }
    public bool? AutoSkipAnimations { get; init; }
    public int? MaxWaits { get; init; }
    public bool? IncludeLoc { get; init; }
}

public sealed record McpStepCounters(
    int WaitsSkipped,
    int TimedWaitsSkipped,
    int AnimationFramesSkipped,
    bool AnimationInterruptedByFallback,
    int BatchInputsConsumed,
    int BatchInputsTotal,
    bool StoppedEarly,
    string? EarlyStopReason,
    long VmStepsExecuted);

public sealed record McpButtonInfo(
    string Value,
    string Label,
    bool IsInteger,
    long? IntValue,
    string? Tooltip = null);

public sealed record McpCbgLayerInfo(
    int Depth,
    int X,
    int Y,
    string Source,
    bool IsButton,
    int ButtonValue,
    string? Tooltip);

public sealed record McpPendingInputInfo(
    InputRequestKind Kind,
    bool IsButtonOnly,
    long? TimeoutMilliseconds,
    bool DisplayTime,
    bool MouseExtended,
    int TotalActiveButtons,
    IReadOnlyList<McpButtonInfo> ActiveButtons);

public sealed record McpTurnResult
{
    public required string SessionId { get; init; }
    public required EngineStepStatus Status { get; init; }
    public required string FormattedOutput { get; init; }
    public bool ScreenRedrawn { get; init; }
    public McpPendingInputInfo? PendingInput { get; init; }
    public required McpStepCounters Counters { get; init; }
    public string? Location { get; init; }
    public string? FaultMessage { get; init; }
    public bool StepGuardTriggered { get; init; }
}

public sealed record McpScreenResult
{
    public required string SessionId { get; init; }
    public required EngineStepStatus Status { get; init; }
    public required string FormattedScreen { get; init; }
    public int TotalVisibleLines { get; init; }
    public McpPendingInputInfo? PendingInput { get; init; }
    public IReadOnlyList<McpCbgLayerInfo> CbgLayers { get; init; } = [];
    public IReadOnlyList<string> BackgroundImages { get; init; } = [];
    public string? Location { get; init; }
}

public sealed record McpScreenshotResult(
    string SessionId,
    string OutputPath,
    int Width,
    int Height,
    long Bytes);

public sealed record McpVarInspectionEntry(
    string Expression,
    bool Succeeded,
    string? ValueKind,
    string? Value,
    string? Error);

public sealed record McpInspectVarsResult
{
    public required string SessionId { get; init; }
    public required EngineStepStatus Status { get; init; }
    public string? Location { get; init; }
    public required IReadOnlyList<McpVarInspectionEntry> Variables { get; init; }
    public IReadOnlyList<string>? CallStack { get; init; }
}

public sealed record McpMemorySnapshotInfo(
    string Name,
    string Summary,
    string FunctionName,
    int LineNumber,
    long DayValue,
    DateTimeOffset SavedAtUtc);

public sealed record McpSnapshotResult(
    string SessionId,
    string Name,
    bool ReplacedExisting,
    int SnapshotCount,
    McpMemorySnapshotInfo Info);

public sealed record McpRestoreResult
{
    public required string SessionId { get; init; }
    public required bool Succeeded { get; init; }
    public string? SourceNameOrPath { get; init; }
    public string? ErrorMessage { get; init; }
    public SaveStateMetadata? Metadata { get; init; }
    public EngineStepStatus Status { get; init; }
    public string? FormattedScreen { get; init; }
}

public sealed record McpExportSnapshotResult(
    string SessionId,
    string OutputPath,
    long Bytes,
    string Source,
    SaveStateMetadata Metadata);

public sealed record McpExportTranscriptResult(
    string SessionId,
    string OutputPath,
    int EntryCount,
    long Bytes);

public sealed record McpSessionFileEntry(
    string VirtualPath,
    long Bytes);

public sealed record McpSessionFilesResult(
    string SessionId,
    McpStorageMode StorageMode,
    IReadOnlyList<McpSessionFileEntry> Files,
    long TotalBytes);

public sealed record McpExportFileResult(
    string SessionId,
    string VirtualPath,
    string OutputPath,
    long Bytes);

public sealed record McpSessionSummary
{
    public required string SessionId { get; init; }
    public required string GamePath { get; init; }
    public required string GameTitle { get; init; }
    public required EngineStepStatus Status { get; init; }
    public required McpStorageMode StorageMode { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset LastActivityUtc { get; init; }
    public required double IdleSeconds { get; init; }
    public required int IdleTimeoutSec { get; init; }
    public string? Location { get; init; }
    public IReadOnlyList<string> MemorySnapshots { get; init; } = [];
    public int TranscriptEntryCount { get; init; }
}
