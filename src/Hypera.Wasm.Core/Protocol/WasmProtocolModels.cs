using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;

namespace Hypera.Wasm.Protocol;

public sealed record WasmRuntimeInfoDto(
    string EngineVersion,
    string ProtocolVersion,
    bool IsSingleThreadedDecode,
    int ActiveSessionCount);

public sealed record WasmMountedPluginArchiveDto(
    string Location,
    string Base64Bytes);

public sealed record WasmMountOptionsDto(
    string? FileName = null,
    bool AllowLargePackage = false,
    long? MaxSpriteCacheBytes = null,
    long? MaxStorageQuotaBytes = null,
    int? StepInstructionBudget = null,
    int? MaxUndoSteps = null,
    bool AutoRollbackOnError = true,
    long? RandomSeed = null,
    bool IsDebugMode = false,
    bool AutoStartSystemFlow = true,
    bool AllowPlugins = true,
    bool AllowShippedPlugins = true,
    bool AutoEnableNewPlugins = true,
    bool StrictPluginConflicts = false,
    bool DeclarePluginInstructions = false,
    bool RequireVerifiedPlugins = false,
    string? PluginSettingsJson = null,
    IReadOnlyList<WasmMountedPluginArchiveDto>? ExternalPlugins = null,
    string? TrustBundleBase64 = null,
    IReadOnlyList<string>? TrustRootKeysBase64 = null,
    IReadOnlyList<string>? AuthorKeysBase64 = null);

public sealed record WasmMountResultDto(
    int SessionId,
    string GameKey,
    string GameTitle,
    string EngineStatus,
    long FrameSequence,
    int LogicalWidth,
    int LogicalHeight,
    bool CanUndo,
    int UndoCount,
    int MaxUndoSteps,
    string? FaultMessage = null,
    int ActivePluginCount = 0);

public sealed record WasmStepResultDto(
    string EngineStatus,
    long FrameSequence,
    bool CanUndo,
    int UndoCount,
    int MaxUndoSteps,
    string? FaultMessage,
    bool AutoRolledBackOnFault,
    WasmPendingInputDto? PendingInput);

public sealed record WasmPendingInputDto(
    long GenerationId,
    string Kind,
    bool IsButtonOnly,
    bool CanSkipWithMessageSkip,
    long? TimeoutMilliseconds,
    string? TimeoutMessage,
    bool AllowMouseHitTest,
    bool DisplayTime,
    bool NoFocus,
    bool MouseExtended,
    bool SkipWithDefault);

public sealed record WasmSubmitInputRequestDto(
    long? GenerationId = null,
    bool IsTimeout = false,
    long? IntValue = null,
    string? StringValue = null,
    int MouseButton = 0,
    float? LogicalX = null,
    float? LogicalY = null);

public sealed record WasmHitTestResultDto(
    bool InputSubmitted,
    bool HasButton,
    bool HasCbgButton,
    bool HasCbgButtonMapHit,
    bool HasSrcMapHit,
    string? ButtonValue,
    long? ButtonIntValue,
    int? CbgButtonValue,
    int CbgButtonMapColor,
    int SrcMapColor,
    string? TooltipText,
    WasmStepResultDto Step);

public sealed record WasmViewportDto(
    int LogicalWidth,
    int LogicalHeight,
    int FontSize,
    int LineHeight);

public sealed record WasmTextPartDto(
    string Kind,
    float X,
    float YOffset,
    float Width,
    float Height,
    int Depth,
    string? Text,
    uint ColorRgba,
    uint FocusColorRgba,
    string? FontFamily,
    int FontSize,
    int FontStyleFlags,
    string? ImageSrc,
    string? HoverImageSrc,
    bool IsButton,
    bool ButtonIsInteger,
    long ButtonIntValue,
    string? ButtonStrValue,
    string? Tooltip,
    bool IsActiveButton,
    uint OutlineColorRgba = 0u,
    int OutlineWidth = 0,
    uint BackgroundRgba = 0u);

public sealed record WasmBackgroundImageDto(
    string SpriteName,
    int Depth,
    float Opacity,
    int OffsetX,
    int OffsetY,
    int ScalePercent,
    int RotationDegrees,
    byte TransformOpacity);

public sealed record WasmColorTransitionDto(
    uint FromRgba,
    uint ToRgba,
    long StartMs,
    int DurationMs,
    uint CurrentRgba,
    bool IsActive);

public sealed record WasmConsoleLineDto(
    float TopY,
    int LineHeight,
    string PlainText,
    IReadOnlyList<WasmTextPartDto> Parts);

public sealed record WasmRenderStateDto(
    int SessionId,
    string GameKey,
    string GameTitle,
    string EngineStatus,
    long FrameSequence,
    WasmViewportDto Viewport,
    uint BackgroundColorRgba,
    uint DefaultForeColorRgba,
    string? DefaultFontFamily,
    int ScrollOffsetLines,
    int MaxScrollOffsetLines,
    bool CanUndo,
    int UndoCount,
    int MaxUndoSteps,
    bool IsButtonOnlyInput,
    string? FaultMessage,
    bool AutoRolledBackOnFault,
    WasmPendingInputDto? PendingInput,
    IReadOnlyList<WasmConsoleLineDto> VisibleLines,
    IReadOnlyList<FocusableTargetDto> FocusableTargets,
    IReadOnlyList<SessionFontDescriptor> CustomFonts,
    WebAudioStateSnapshot Audio,
    IReadOnlyDictionary<string, long>? DynamicAssetVersions,
    long ElapsedAnimationMs = 0L,
    IReadOnlyList<WasmBackgroundImageDto>? BackgroundImages = null,
    WasmColorTransitionDto? Overlay = null,
    bool HasActiveTransition = false);

public sealed record WasmAssetMetaDto(
    bool Found,
    string AssetKey,
    string? MimeType = null,
    string? FileName = null,
    int Width = 0,
    int Height = 0,
    bool IsAnimated = false,
    bool IsDynamic = false,
    long ContentVersion = 0,
    int ByteLength = 0);

public sealed record WasmSaveFileInfoDto(
    string RelativePath,
    long ByteSize);

public sealed record WasmDirtySaveChangeDto(
    string RelativePath,
    bool Deleted,
    int ByteLength);

public sealed record WasmSaveStateImportResultDto(
    bool Succeeded,
    string? ErrorMessage,
    string FailureReason,
    WasmStepResultDto? Step);

public sealed record WasmReplayActionResultDto(
    bool Succeeded,
    bool IsCompleted,
    bool FaultReproduced,
    string? ErrorMessage,
    ReplayLiveSnapshot Status,
    WasmStepResultDto? Step = null);

public sealed record WasmSetVariableRequestDto(
    VariableInspectorScope Scope,
    string VariableName,
    int[] Indices,
    string RawValue,
    int? CharacterIndex = null,
    string? FunctionName = null,
    bool CaptureUndoCheckpoint = true);

public sealed record WasmListVariablesRequestDto(
    VariableInspectorScope? ScopeFilter = null,
    string? Search = null,
    int? CharacterIndex = null,
    bool IncludeReadOnly = false,
    bool NonDefaultOnly = false);

public sealed record WasmInspectVariableRequestDto(
    string VariableName,
    VariableInspectorScope Scope = VariableInspectorScope.Global,
    int? CharacterIndex = null,
    string? FunctionName = null,
    bool NonDefaultOnly = false,
    string? Filter = null,
    int Offset = 0,
    int Limit = 200);

public sealed record WasmScanVariablesRequestDto(
    SessionVariableScanAction Action,
    VariableScanQuery? Query = null,
    int MaxResults = 500);

public sealed record WasmSideConsoleRequestDto(
    string Code,
    int MaxInstructions = 200_000,
    bool CaptureUndoCheckpoint = true);

public sealed record WasmSaveStateExportMetaDto(
    string GameKey,
    string GameTitle,
    string Summary,
    string FunctionName,
    int LineNumber,
    long DayValue,
    DateTimeOffset SavedAtUtc,
    int ByteLength);

public sealed record WasmReplayExportMetaDto(
    string GameKey,
    string GameTitle,
    int InputEventCount,
    int EventCount,
    int KeyframeCount,
    bool StartsFromSnapshot,
    bool IsMinimalRepro,
    int ByteLength);

public sealed record WasmSideConsoleResultDto(
    bool Succeeded,
    bool ExecutedAsBlock,
    long? ResultInt,
    string? ResultStr,
    string OutputText,
    string? ErrorMessage,
    bool UndoCheckpointCaptured,
    bool InterruptedByInteractiveOrFlow,
    IReadOnlyList<string> Diagnostics);

public sealed record WasmOskCandidatePageDto(
    string Reading,
    string Language,
    int Page,
    int PageSize,
    int TotalCount,
    int PageCount,
    bool HasPreviousPage,
    bool HasNextPage,
    IReadOnlyList<string> Candidates);

public sealed record WasmFrameRgbaMetaDto(
    int Width,
    int Height,
    int ByteLength);

public sealed record WasmPluginReportDto(
    bool AllowPlugins,
    bool AllowShipped,
    int ActiveCount,
    int BrokenCount,
    int LeftOutCount,
    IReadOnlyList<PluginEntryDto> Plugins,
    IReadOnlyList<PluginBrokenEntryDto> Broken,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> CrossStateAccesses,
    string BindingReportText,
    string SettingsJson,
    string? Warning = null);
