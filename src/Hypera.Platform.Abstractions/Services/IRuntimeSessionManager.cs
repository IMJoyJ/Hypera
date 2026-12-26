using System.Threading.Channels;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;

namespace Hypera.Platform.Services;

public sealed record RuntimeSessionSummary(
    Guid SessionId,
    Guid UserId,
    Guid AppId,
    Guid VersionId,
    string VersionLabel,
    string LanguageCode,
    EngineStepStatus EngineStatus,
    DateTime CreatedAtUtc,
    DateTime LastActiveAtUtc,
    bool CanUndo = false,
    int UndoCount = 0,
    int MaxUndoSteps = 1);

public sealed record RuntimeSessionSnapshot(
    RuntimeSessionSummary Summary,
    DisplaySnapshot Display,
    string? FaultMessage = null,
    bool AutoRolledBackOnFault = false);

public sealed record SessionFontDescriptor(
    string FamilyName,
    string AliasName,
    string VirtualPath,
    string AssetKey,
    bool IsCrispTileFont);

public sealed record SessionAssetPayload(
    byte[] Data,
    string MimeType,
    string FileName,
    int Width = 0,
    int Height = 0,
    bool IsAnimated = false,
    bool IsDynamic = false,
    long ContentVersion = 0);

public sealed record SessionFrameSignal(
    Guid SessionId,
    long FrameSequence,
    long FlushSequence,
    DisplayFrameReason Reason,
    EngineStepStatus EngineStatus,
    int RedrawMode,
    long AwaitMilliseconds);

public interface ISessionFrameSubscription : IAsyncDisposable, IDisposable
{
    Guid SessionId { get; }
    ChannelReader<SessionFrameSignal> Frames { get; }
}

public sealed record FocusableTargetDto(
    string Key,
    string DisplayValue,
    float Left,
    float Top,
    float Width,
    float Height,
    float CenterX,
    float CenterY,
    float ActivationX,
    float ActivationY,
    bool IsCbg,
    int? CbgValue = null,
    string? TooltipText = null,
    bool IsVisible = true,
    int? PreferredScrollOffsetLines = null,
    float? DrawLeft = null,
    float? DrawTop = null,
    float? DrawWidth = null,
    float? DrawHeight = null);

public sealed record RuntimeSessionRenderState(
    RuntimeSessionSummary Summary,
    ConsoleScene Scene,
    IReadOnlyList<float> VisibleLineTops,
    InputRequest? PendingInput,
    WebAudioStateSnapshot Audio,
    IReadOnlyList<SessionFontDescriptor> CustomFonts,
    string? FaultMessage = null,
    bool AutoRolledBackOnFault = false,
    IReadOnlyDictionary<string, long>? DynamicAssetVersions = null,
    int ScrollOffsetLines = 0,
    int MaxScrollOffsetLines = 0,
    long FrameSequence = 0,
    IReadOnlyList<FocusableTargetDto>? FocusableTargets = null,
    bool IsButtonOnlyInput = false)
{
    public IReadOnlyList<FocusableTargetDto> FocusableTargets { get; init; } = FocusableTargets ?? [];
}

public sealed record SessionHitTestActionResult(
    ConsoleHitTestResult HitTest,
    InputHitTestSlots HitTestSlots,
    bool InputSubmitted,
    RuntimeSessionSnapshot Snapshot);

public sealed record SessionHitTestRenderResult(
    ConsoleHitTestResult HitTest,
    InputHitTestSlots HitTestSlots,
    bool InputSubmitted,
    RuntimeSessionRenderState RenderState);

public sealed record RuntimeSaveStateExport(
    byte[] HssBytes,
    SaveStateMetadata Metadata,
    string GameKey);

public enum SessionVariableScanAction : byte
{
    FirstScan = 0,
    NextScan = 1,
    CaptureBaseline = 2,
    Refresh = 3,
    Reset = 4,
}

public sealed record RuntimeSaveStateImportResult(
    bool Succeeded,
    string? ErrorMessage,
    SaveStateRestoreFailureReason FailureReason,
    RuntimeSessionSnapshot? Snapshot,
    SaveStateMetadata? Metadata = null);

public sealed record RuntimeReplayExport(
    byte[] HrepBytes,
    ReplayHeader Header,
    string GameKey);

public sealed record SessionReplayPlaybackResult(
    bool Succeeded,
    string? ErrorMessage,
    ReplayLiveSnapshot Status,
    RuntimeSessionSnapshot? Snapshot = null,
    ReplayHeader? Header = null);

public sealed record SessionReplayStepResult(
    bool Succeeded,
    bool IsCompleted,
    bool FaultReproduced,
    string? ErrorMessage,
    ReplayLiveSnapshot Status,
    RuntimeSessionSnapshot Snapshot);

/// <summary>
/// Hosts isolated in-memory <see cref="HyperaGameHost"/> / <see cref="EmueraEngine"/> sessions per user,
/// enforcing step instruction budgets and idle session eviction.
/// </summary>
public interface IRuntimeSessionManager
{
    public const int MaxUploadedReplayBytes = 16 * 1024 * 1024;

    Task<RuntimeSessionSnapshot> StartSessionAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId = null,
        string? explicitLanguageCode = null,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionSnapshot> RestartSessionAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId = null,
        string? explicitLanguageCode = null,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionSnapshot?> GetSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionRenderState?> GetSessionRenderStateAsync(
        Guid sessionId,
        Guid userId,
        long elapsedAnimationMs = 0,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default);

    ISessionFrameSubscription SubscribeSessionFrames(
        Guid sessionId,
        Guid userId,
        bool requireExplicitAck = false);

    Task AcknowledgeSessionFrameAsync(
        Guid sessionId,
        Guid userId,
        long frameSequence,
        CancellationToken cancellationToken = default);

    Task<SessionAssetPayload?> ReadSessionAssetAsync(
        Guid sessionId,
        Guid userId,
        string assetKey,
        long elapsedAnimationMs = 0,
        CancellationToken cancellationToken = default);

    Task<SessionHitTestActionResult> HitTestAndClickAsync(
        Guid sessionId,
        Guid userId,
        float logicalX,
        float logicalY,
        int mouseButton = 0,
        bool submitIfInteractive = true,
        CancellationToken cancellationToken = default);

    Task<SessionHitTestRenderResult> HitTestAndClickForRenderAsync(
        Guid sessionId,
        Guid userId,
        float logicalX,
        float logicalY,
        int mouseButton = 0,
        bool submitIfInteractive = true,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the engine's logical pointer hover state (<see cref="EmueraEngine.MouseX"/>,
    /// <see cref="EmueraEngine.MouseY"/>, and <see cref="EmueraEngine.HoveredButtonValue"/> for <c>MOUSEB()</c>)
    /// without submitting input or stepping the VM.
    /// </summary>
    Task<bool> UpdatePointerHoverAsync(
        Guid sessionId,
        Guid userId,
        float logicalX,
        float logicalY,
        bool isInsideViewport = true,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RuntimeSessionSummary>> ListUserSessionsAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionSnapshot> SubmitInputAsync(
        Guid sessionId,
        Guid userId,
        InputResponse input,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionRenderState?> SubmitInputForRenderAsync(
        Guid sessionId,
        Guid userId,
        InputResponse input,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionSnapshot> UndoSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionRenderState?> UndoSessionForRenderAsync(
        Guid sessionId,
        Guid userId,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default);

    Task<RuntimeSaveStateExport> ExportSaveStateAsync(
        Guid sessionId,
        Guid userId,
        string? summary = null,
        CancellationToken cancellationToken = default);

    Task<RuntimeSaveStateImportResult> ImportSaveStateAsync(
        Guid sessionId,
        Guid userId,
        ReadOnlyMemory<byte> hssBytes,
        bool pushUndo = true,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionSnapshot> StepYieldedSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionSnapshot> ScrollSessionAsync(
        Guid sessionId,
        Guid userId,
        int deltaLines,
        bool scrollToBottom = false,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionRenderState?> ScrollSessionForRenderAsync(
        Guid sessionId,
        Guid userId,
        int deltaLines,
        bool scrollToBottom = false,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the absolute scrollback offset in lines for an active session owned by <paramref name="userId"/>,
    /// clamping to <c>[0, MaxScrollOffsetLines]</c> and publishing a synthetic frame signal when the offset changes.
    /// Returns <see langword="true"/> if the offset changed, or <see langword="false"/> if unchanged or if the
    /// session does not exist or has already ended.
    /// </summary>
    Task<bool> SetSessionScrollOffsetAsync(
        Guid sessionId,
        Guid userId,
        int scrollOffsetLines,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Enables or disables fast-forward message skip (<see cref="EmueraEngine.IsMouseSkip"/>) for an active
    /// session owned by <paramref name="userId"/>. Returns <see langword="false"/> if the session does not exist
    /// or has already ended. Automatically force-cleared to <see langword="false"/> when the session stops,
    /// is evicted, is disposed, loses its last frame subscriber, is reconnected, rolls back/faults, undoes, or restores state.
    /// </summary>
    Task<bool> SetSessionMessageSkipAsync(
        Guid sessionId,
        Guid userId,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<byte[]> RenderFramePngAsync(
        Guid sessionId,
        Guid userId,
        int? physicalWidth = null,
        int? physicalHeight = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CharacterRosterEntry>> GetSessionCharactersAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VariableSummaryEntry>> ListSessionVariablesAsync(
        Guid sessionId,
        Guid userId,
        VariableInspectorScope? scopeFilter = null,
        string? search = null,
        int? characterIndex = null,
        bool includeReadOnly = false,
        bool nonDefaultOnly = false,
        CancellationToken cancellationToken = default);

    Task<VariableElementsPage?> InspectSessionVariableAsync(
        Guid sessionId,
        Guid userId,
        string variableName,
        VariableInspectorScope scope = VariableInspectorScope.Global,
        int? characterIndex = null,
        string? functionName = null,
        bool nonDefaultOnly = false,
        string? filter = null,
        int offset = 0,
        int limit = 200,
        CancellationToken cancellationToken = default);

    Task<VariableMutationResult> SetSessionVariableAsync(
        Guid sessionId,
        Guid userId,
        VariableInspectorScope scope,
        string variableName,
        int[] indices,
        string rawValue,
        int? characterIndex = null,
        string? functionName = null,
        bool captureUndoCheckpoint = true,
        CancellationToken cancellationToken = default);

    Task<VariableScanResult> ScanSessionVariablesAsync(
        Guid sessionId,
        Guid userId,
        SessionVariableScanAction action,
        VariableScanQuery? query = null,
        int maxResults = 500,
        CancellationToken cancellationToken = default);

    Task<SideConsoleExecutionResult> ExecuteSessionSideConsoleAsync(
        Guid sessionId,
        Guid userId,
        string code,
        int maxInstructions = 200_000,
        bool captureUndoCheckpoint = true,
        CancellationToken cancellationToken = default);

    Task<ReplayLiveSnapshot> GetSessionReplayStatusAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<ReplayLiveSnapshot> StartSessionReplayRecordingAsync(
        Guid sessionId,
        Guid userId,
        int keyframeInterval = 10,
        CancellationToken cancellationToken = default);

    Task<RuntimeReplayExport?> StopSessionReplayRecordingAsync(
        Guid sessionId,
        Guid userId,
        bool saveTape = true,
        CancellationToken cancellationToken = default);

    Task<RuntimeReplayExport> ExportSessionMinimalReproAsync(
        Guid sessionId,
        Guid userId,
        int maxTrailingInputs = 50,
        CancellationToken cancellationToken = default);

    Task<SessionReplayPlaybackResult> StartSessionReplayPlaybackAsync(
        Guid sessionId,
        Guid userId,
        ReadOnlyMemory<byte> hrepBytes,
        CancellationToken cancellationToken = default);

    Task<SessionReplayStepResult> StepSessionReplayAsync(
        Guid sessionId,
        Guid userId,
        int steps = 1,
        CancellationToken cancellationToken = default);

    Task<SessionReplayStepResult> SeekSessionReplayAsync(
        Guid sessionId,
        Guid userId,
        int targetInputIndex,
        CancellationToken cancellationToken = default);

    Task<RuntimeSessionSnapshot> StopSessionReplayPlaybackAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<bool> StopSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<int> StopSessionsForAppAsync(
        Guid appId,
        CancellationToken cancellationToken = default);

    Task<int> EvictIdleSessionsAsync(
        TimeSpan idleTimeout,
        CancellationToken cancellationToken = default);
}
