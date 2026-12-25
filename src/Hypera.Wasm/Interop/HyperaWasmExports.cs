using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Hypera.Platform.Services;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;
using Hypera.Wasm.IO;
using Hypera.Wasm.Protocol;

namespace Hypera.Wasm.Interop;

/// <summary>
/// <c>[JSExport]</c> entry points consumed by <c>hypera-worker.js</c> inside a browser Dedicated Web Worker.
/// All heavy logic delegates to <see cref="WasmSessionRegistry"/> in <c>Hypera.Wasm.Core</c> so the entire
/// protocol and runtime behavior can be verified directly under xUnit without browser mocking.
/// </summary>
[SupportedOSPlatform("browser")]
public static partial class HyperaWasmExports
{
    private static readonly WasmSessionRegistry s_registry = new(defaultGlyphRasterizer: BrowserCanvasGlyphRasterizer.Instance);

    // -------------------------------------------------------------------------
    // Runtime & Session Lifecycle
    // -------------------------------------------------------------------------

    [JSExport]
    public static string GetRuntimeInfoJson() =>
        WasmSessionRegistry.Serialize(s_registry.GetRuntimeInfo());

    [JSExport]
    public static string MountHepBytes(byte[] hepBytes, string? optionsJson)
    {
        WasmMountOptionsDto? options = WasmSessionRegistry.Deserialize<WasmMountOptionsDto>(optionsJson);
        WasmMountResultDto result = s_registry.MountHepBytes(hepBytes, options);
        return WasmSessionRegistry.Serialize(result);
    }

    [JSExport]
    public static string MountHepChunkHandle(
        int handleId,
        double fileLength,
        string? optionsJson,
        int pageSize,
        int maxCachedPages)
    {
        if (double.IsNaN(fileLength) || double.IsInfinity(fileLength) || fileLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileLength), fileLength, "File length must be a non-negative finite number.");
        }

        long length = checked((long)fileLength);
        int effectivePageSize = pageSize > 0 ? pageSize : PagedReadOnlyStream.DefaultPageSize;
        int effectiveMaxPages = maxCachedPages > 0 ? maxCachedPages : PagedReadOnlyStream.DefaultMaxCachedPages;
        WasmMountOptionsDto? options = WasmSessionRegistry.Deserialize<WasmMountOptionsDto>(optionsJson);

        WasmMountResultDto result = s_registry.MountHepPaged(
            fileLength: length,
            chunkReader: (offset, destination, destinationOffset, count) =>
                HostChunkBridge.ReadChunk(handleId, (double)offset, destination.AsSpan(destinationOffset, count)),
            optionsDto: options,
            pageSize: effectivePageSize,
            maxCachedPages: effectiveMaxPages,
            onDispose: () => HostChunkBridge.CloseChunkHandle(handleId));

        return WasmSessionRegistry.Serialize(result);
    }

    [JSExport]
    public static string MountZipBytes(byte[] zipBytes, string? optionsJson)
    {
        WasmMountOptionsDto? options = WasmSessionRegistry.Deserialize<WasmMountOptionsDto>(optionsJson);
        WasmMountResultDto result = s_registry.MountZipBytes(zipBytes, options);
        return WasmSessionRegistry.Serialize(result);
    }

    [JSExport]
    public static bool CloseSession(int sessionId) =>
        s_registry.CloseSession(sessionId);

    [JSExport]
    public static string GetPluginReportJson(int sessionId, string? languageCode) =>
        WasmSessionRegistry.Serialize(s_registry.GetPluginReport(sessionId, languageCode));

    // -------------------------------------------------------------------------
    // Execution & Interaction
    // -------------------------------------------------------------------------

    [JSExport]
    public static string Step(int sessionId, int maxInstructions)
    {
        int? budget = maxInstructions > 0 ? maxInstructions : null;
        WasmStepResultDto result = s_registry.Step(sessionId, budget);
        return WasmSessionRegistry.Serialize(result);
    }

    [JSExport]
    public static string SubmitInputJson(int sessionId, string requestJson)
    {
        WasmSubmitInputRequestDto request = WasmSessionRegistry.Deserialize<WasmSubmitInputRequestDto>(requestJson)
            ?? new WasmSubmitInputRequestDto();
        WasmStepResultDto result = s_registry.SubmitInput(sessionId, request);
        return WasmSessionRegistry.Serialize(result);
    }

    [JSExport]
    public static string HitTestAndClick(
        int sessionId,
        double logicalX,
        double logicalY,
        int mouseButton,
        bool submitIfInteractive)
    {
        WasmHitTestResultDto result = s_registry.HitTestAndClick(
            sessionId,
            (float)logicalX,
            (float)logicalY,
            mouseButton,
            submitIfInteractive);
        return WasmSessionRegistry.Serialize(result);
    }

    [JSExport]
    public static string Undo(int sessionId) =>
        WasmSessionRegistry.Serialize(s_registry.Undo(sessionId));

    [JSExport]
    public static string Scroll(int sessionId, int deltaLines, bool scrollToBottom) =>
        WasmSessionRegistry.Serialize(s_registry.Scroll(sessionId, deltaLines, scrollToBottom));

    [JSExport]
    public static string SetScrollOffset(int sessionId, int offset) =>
        WasmSessionRegistry.Serialize(s_registry.SetScrollOffset(sessionId, offset));

    [JSExport]
    public static string SetMessageSkip(int sessionId, bool enabled) =>
        WasmSessionRegistry.Serialize(s_registry.SetMessageSkip(sessionId, enabled));

    // -------------------------------------------------------------------------
    // Rendering & Assets
    // -------------------------------------------------------------------------

    [JSExport]
    public static string CaptureRenderStateJson(
        int sessionId,
        double elapsedAnimationMs,
        double afterAudioEventSequence)
    {
        long animMs = double.IsFinite(elapsedAnimationMs) ? (long)Math.Max(0, elapsedAnimationMs) : 0L;
        long audioSeq = double.IsFinite(afterAudioEventSequence) ? (long)Math.Max(0, afterAudioEventSequence) : 0L;
        WasmRenderStateDto state = s_registry.CaptureRenderState(sessionId, animMs, audioSeq);
        return WasmSessionRegistry.Serialize(state);
    }

    [JSExport]
    public static byte[] ReadAssetEnvelope(int sessionId, string assetKey, double elapsedAnimationMs)
    {
        long animMs = double.IsFinite(elapsedAnimationMs) ? (long)Math.Max(0, elapsedAnimationMs) : 0L;
        (WasmAssetMetaDto meta, byte[] bytes) = s_registry.ReadAsset(sessionId, assetKey, animMs);
        return WasmBinaryEnvelope.Pack(meta, bytes);
    }

    [JSExport]
    public static byte[] RenderFramePng(int sessionId, int physicalWidth, int physicalHeight, double elapsedAnimationMs)
    {
        int? w = physicalWidth > 0 ? physicalWidth : null;
        int? h = physicalHeight > 0 ? physicalHeight : null;
        long animMs = double.IsFinite(elapsedAnimationMs) ? (long)Math.Max(0, elapsedAnimationMs) : 0L;
        return s_registry.RenderFramePng(sessionId, w, h, animMs);
    }

    [JSExport]
    public static byte[] RenderFrameRgbaEnvelope(int sessionId, int physicalWidth, int physicalHeight, double elapsedAnimationMs)
    {
        int? w = physicalWidth > 0 ? physicalWidth : null;
        int? h = physicalHeight > 0 ? physicalHeight : null;
        long animMs = double.IsFinite(elapsedAnimationMs) ? (long)Math.Max(0, elapsedAnimationMs) : 0L;
        (WasmFrameRgbaMetaDto meta, byte[] pixels) = s_registry.RenderFrameRgba(sessionId, w, h, animMs);
        return WasmBinaryEnvelope.Pack(meta, pixels);
    }

    // -------------------------------------------------------------------------
    // Save States (.hss) & Writable Save Storage
    // -------------------------------------------------------------------------

    [JSExport]
    public static byte[] ExportSaveStateEnvelope(int sessionId, string? summary)
    {
        (WasmSaveStateExportMetaDto meta, byte[] bytes) = s_registry.ExportSaveState(sessionId, summary);
        return WasmBinaryEnvelope.Pack(meta, bytes);
    }

    [JSExport]
    public static string ImportSaveState(int sessionId, byte[] hssBytes, bool pushUndo)
    {
        WasmSaveStateImportResultDto result = s_registry.ImportSaveState(sessionId, hssBytes, pushUndo);
        return WasmSessionRegistry.Serialize(result);
    }

    [JSExport]
    public static string ListSaveFilesJson(int sessionId) =>
        WasmSessionRegistry.Serialize(s_registry.ListSaveFiles(sessionId));

    [JSExport]
    public static void SeedSaveFile(int sessionId, string relativePath, byte[] data) =>
        s_registry.SeedSaveFile(sessionId, relativePath, data);

    [JSExport]
    public static void WriteSaveFile(int sessionId, string relativePath, byte[] data) =>
        s_registry.WriteSaveFile(sessionId, relativePath, data);

    [JSExport]
    public static byte[]? ReadSaveFile(int sessionId, string relativePath) =>
        s_registry.ReadSaveFile(sessionId, relativePath);

    [JSExport]
    public static bool DeleteSaveFile(int sessionId, string relativePath) =>
        s_registry.DeleteSaveFile(sessionId, relativePath);

    [JSExport]
    public static string DrainDirtySaveChangesJson(int sessionId) =>
        WasmSessionRegistry.Serialize(s_registry.DrainDirtySaveChangesMetadata(sessionId));

    // -------------------------------------------------------------------------
    // Deterministic Replay (.hrp)
    // -------------------------------------------------------------------------

    [JSExport]
    public static string GetReplayStatusJson(int sessionId) =>
        WasmSessionRegistry.Serialize(s_registry.GetReplayStatus(sessionId));

    [JSExport]
    public static string StartReplayRecordingJson(int sessionId, int keyframeInterval) =>
        WasmSessionRegistry.Serialize(s_registry.StartReplayRecording(sessionId, keyframeInterval));

    [JSExport]
    public static byte[] StopReplayRecordingEnvelope(int sessionId, bool saveTape)
    {
        (WasmReplayExportMetaDto? meta, byte[] bytes) = s_registry.StopReplayRecording(sessionId, saveTape);
        return WasmBinaryEnvelope.Pack(meta, bytes);
    }

    [JSExport]
    public static byte[] ExportMinimalReproEnvelope(int sessionId, int maxTrailingInputs)
    {
        (WasmReplayExportMetaDto meta, byte[] bytes) = s_registry.ExportMinimalRepro(sessionId, maxTrailingInputs);
        return WasmBinaryEnvelope.Pack(meta, bytes);
    }

    [JSExport]
    public static string StartReplayPlaybackJson(int sessionId, byte[] hrpBytes) =>
        WasmSessionRegistry.Serialize(s_registry.StartReplayPlayback(sessionId, hrpBytes));

    [JSExport]
    public static string StepReplayJson(int sessionId, int steps) =>
        WasmSessionRegistry.Serialize(s_registry.StepReplay(sessionId, steps));

    [JSExport]
    public static string SeekReplayJson(int sessionId, int targetInputIndex) =>
        WasmSessionRegistry.Serialize(s_registry.SeekReplay(sessionId, targetInputIndex));

    [JSExport]
    public static string StopReplayPlaybackJson(int sessionId) =>
        WasmSessionRegistry.Serialize(s_registry.StopReplayPlayback(sessionId));

    // -------------------------------------------------------------------------
    // Live Variable Inspector, Scanner & Side Console
    // -------------------------------------------------------------------------

    [JSExport]
    public static string GetCharactersJson(int sessionId) =>
        WasmSessionRegistry.Serialize(s_registry.GetCharacters(sessionId));

    [JSExport]
    public static string ListVariablesJson(int sessionId, string? requestJson)
    {
        WasmListVariablesRequestDto? req = WasmSessionRegistry.Deserialize<WasmListVariablesRequestDto>(requestJson);
        return WasmSessionRegistry.Serialize(s_registry.ListVariables(sessionId, req));
    }

    [JSExport]
    public static string? InspectVariableJson(int sessionId, string requestJson)
    {
        WasmInspectVariableRequestDto req = WasmSessionRegistry.Deserialize<WasmInspectVariableRequestDto>(requestJson)
            ?? throw new ArgumentException("Inspect variable request JSON cannot be empty.", nameof(requestJson));
        VariableElementsPage? page = s_registry.InspectVariable(sessionId, req);
        return page is null ? null : WasmSessionRegistry.Serialize(page);
    }

    [JSExport]
    public static string SetVariableJson(int sessionId, string requestJson)
    {
        WasmSetVariableRequestDto req = WasmSessionRegistry.Deserialize<WasmSetVariableRequestDto>(requestJson)
            ?? throw new ArgumentException("Set variable request JSON cannot be empty.", nameof(requestJson));
        return WasmSessionRegistry.Serialize(s_registry.SetVariable(sessionId, req));
    }

    [JSExport]
    public static string ScanVariablesJson(int sessionId, string requestJson)
    {
        WasmScanVariablesRequestDto req = WasmSessionRegistry.Deserialize<WasmScanVariablesRequestDto>(requestJson)
            ?? throw new ArgumentException("Scan variables request JSON cannot be empty.", nameof(requestJson));
        return WasmSessionRegistry.Serialize(s_registry.ScanVariables(sessionId, req));
    }

    [JSExport]
    public static string ExecuteSideConsoleJson(int sessionId, string requestJson)
    {
        WasmSideConsoleRequestDto req = WasmSessionRegistry.Deserialize<WasmSideConsoleRequestDto>(requestJson)
            ?? throw new ArgumentException("Side console request JSON cannot be empty.", nameof(requestJson));
        WasmSideConsoleResultDto result = s_registry.ExecuteSideConsole(
            sessionId,
            req.Code,
            req.MaxInstructions,
            req.CaptureUndoCheckpoint);
        return WasmSessionRegistry.Serialize(result);
    }

    // -------------------------------------------------------------------------
    // Embedded On-Screen Keyboard (OSK) IME Candidate Engine
    // -------------------------------------------------------------------------

    [JSExport]
    public static bool HasOskDictionary(string language) =>
        s_registry.HasOskDictionary(language);

    [JSExport]
    public static bool LoadOskDictionary(string language, byte[] himeBytes) =>
        s_registry.LoadOskDictionary(language, himeBytes);

    [JSExport]
    public static string QueryOskCandidatesJson(string language, string reading, int page, int pageSize) =>
        WasmSessionRegistry.Serialize(s_registry.QueryOskCandidates(language, reading, page, pageSize));

    [JSExport]
    public static void RecordOskSelection(string language, string reading, string candidate) =>
        s_registry.RecordOskSelection(language, reading, candidate);
}
