using System.Text.Json;
using System.Text.Json.Serialization;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Platform.Services;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;

namespace Hypera.Wasm.Protocol;

/// <summary>
/// AOT/WASM-friendly source-generated <see cref="JsonSerializerContext"/> covering all JS/Worker boundary DTOs.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [
        typeof(JsonStringEnumConverter<VariableInspectorScope>),
        typeof(JsonStringEnumConverter<VariableValueKind>),
        typeof(JsonStringEnumConverter<VariableScanMode>),
        typeof(JsonStringEnumConverter<SessionVariableScanAction>),
        typeof(JsonStringEnumConverter<ReplayMode>),
        typeof(JsonStringEnumConverter<WebAudioEventKind>),
        typeof(JsonStringEnumConverter<AudioContainerFormat>)])]
[JsonSerializable(typeof(WasmRuntimeInfoDto))]
[JsonSerializable(typeof(WasmMountOptionsDto))]
[JsonSerializable(typeof(WasmMountResultDto))]
[JsonSerializable(typeof(WasmStepResultDto))]
[JsonSerializable(typeof(WasmPendingInputDto))]
[JsonSerializable(typeof(WasmSubmitInputRequestDto))]
[JsonSerializable(typeof(WasmHitTestResultDto))]
[JsonSerializable(typeof(WasmRenderStateDto))]
[JsonSerializable(typeof(WasmBackgroundImageDto))]
[JsonSerializable(typeof(WasmColorTransitionDto))]
[JsonSerializable(typeof(WasmAssetMetaDto))]
[JsonSerializable(typeof(IReadOnlyList<WasmSaveFileInfoDto>))]
[JsonSerializable(typeof(IReadOnlyList<WasmDirtySaveChangeDto>))]
[JsonSerializable(typeof(WasmSaveStateExportMetaDto))]
[JsonSerializable(typeof(WasmSaveStateImportResultDto))]
[JsonSerializable(typeof(WasmReplayExportMetaDto))]
[JsonSerializable(typeof(WasmReplayActionResultDto))]
[JsonSerializable(typeof(ReplayLiveSnapshot))]
[JsonSerializable(typeof(IReadOnlyList<CharacterRosterEntry>))]
[JsonSerializable(typeof(WasmListVariablesRequestDto))]
[JsonSerializable(typeof(IReadOnlyList<VariableSummaryEntry>))]
[JsonSerializable(typeof(WasmInspectVariableRequestDto))]
[JsonSerializable(typeof(VariableElementsPage))]
[JsonSerializable(typeof(WasmSetVariableRequestDto))]
[JsonSerializable(typeof(VariableMutationResult))]
[JsonSerializable(typeof(WasmScanVariablesRequestDto))]
[JsonSerializable(typeof(VariableScanQuery))]
[JsonSerializable(typeof(VariableScanResult))]
[JsonSerializable(typeof(WasmSideConsoleRequestDto))]
[JsonSerializable(typeof(WasmSideConsoleResultDto))]
[JsonSerializable(typeof(WasmOskCandidatePageDto))]
[JsonSerializable(typeof(WasmFrameRgbaMetaDto))]
[JsonSerializable(typeof(WasmMountedPluginArchiveDto))]
[JsonSerializable(typeof(WasmPluginReportDto))]
public sealed partial class WasmJsonContext : JsonSerializerContext;
