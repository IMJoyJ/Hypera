using System.Reflection;
using System.Text.Json;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Persistence;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;
using Hypera.Wasm.IO;
using Hypera.Wasm.Session;

namespace Hypera.Wasm.Protocol;

/// <summary>
/// Multi-session registry and JSON/binary command dispatcher shared between the headless
/// <c>Hypera.Wasm</c> Worker exports and unit tests. Owns a single lazy <see cref="EmbeddedOskCandidateEngine"/>
/// shared across sessions so the embedded <c>.hime</c> IME dictionaries decompress at most once.
/// </summary>
public sealed class WasmSessionRegistry : IDisposable
{
    public const string ProtocolVersion = "1.0";

    private readonly Dictionary<int, WasmRuntimeSession> _sessions = [];
    private readonly EmbeddedOskCandidateEngine _oskEngine;
    private int _nextSessionId = 1;
    private bool _disposed;

    public WasmSessionRegistry(EmbeddedOskCandidateEngine? oskEngine = null)
    {
        _oskEngine = oskEngine ?? new EmbeddedOskCandidateEngine();
    }

    public int ActiveSessionCount => _sessions.Count;

    public WasmRuntimeInfoDto GetRuntimeInfo()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string version = typeof(WasmSessionRegistry).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+')[0]
            ?? typeof(WasmSessionRegistry).Assembly.GetName().Version?.ToString(3)
            ?? "6.0.0";

        return new WasmRuntimeInfoDto(
            EngineVersion: version,
            ProtocolVersion: ProtocolVersion,
            IsSingleThreadedDecode: true,
            ActiveSessionCount: _sessions.Count);
    }

    public WasmMountResultDto MountHepBytes(byte[] hepBytes, WasmMountOptionsDto? optionsDto = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(hepBytes);
        var stream = new MemoryStream(hepBytes, writable: false);
        string name = string.IsNullOrWhiteSpace(optionsDto?.FileName) ? "game.hep" : optionsDto.FileName!;
        WasmRuntimeSession session = WasmRuntimeSession.OpenHepStream(stream, name, leaveOpen: false, ToOptions(optionsDto));
        return RegisterSession(session);
    }

    public WasmMountResultDto MountHepPaged(
        long fileLength,
        RandomAccessChunkReader chunkReader,
        WasmMountOptionsDto? optionsDto = null,
        int pageSize = PagedReadOnlyStream.DefaultPageSize,
        int maxCachedPages = PagedReadOnlyStream.DefaultMaxCachedPages,
        Action? onDispose = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var stream = new PagedReadOnlyStream(fileLength, chunkReader, pageSize, maxCachedPages, onDispose);
        string name = string.IsNullOrWhiteSpace(optionsDto?.FileName) ? "opfs.hep" : optionsDto.FileName!;
        WasmRuntimeSession session = WasmRuntimeSession.OpenHepStream(stream, name, leaveOpen: false, ToOptions(optionsDto));
        return RegisterSession(session);
    }

    public WasmMountResultDto MountZipBytes(byte[] zipBytes, WasmMountOptionsDto? optionsDto = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(zipBytes);
        var stream = new MemoryStream(zipBytes, writable: false);
        string name = string.IsNullOrWhiteSpace(optionsDto?.FileName) ? "game.zip" : optionsDto.FileName!;
        WasmRuntimeSession session = WasmRuntimeSession.OpenZipStream(stream, name, leaveOpen: false, ToOptions(optionsDto));
        return RegisterSession(session);
    }

    public bool CloseSession(int sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sessions.Remove(sessionId, out WasmRuntimeSession? session))
        {
            session.Dispose();
            return true;
        }

        return false;
    }

    public WasmRuntimeSession RequireSession(int sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out WasmRuntimeSession? session))
        {
            throw new KeyNotFoundException($"WASM session {sessionId} was not found or has already been closed.");
        }

        return session;
    }

    public WasmStepResultDto Step(int sessionId, int? maxInstructions = null)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.StepTurn(maxInstructions);
        return BuildStepResult(session);
    }

    public WasmStepResultDto SubmitInput(int sessionId, WasmSubmitInputRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        WasmRuntimeSession session = RequireSession(sessionId);
        long gen = request.GenerationId ?? session.Engine.PendingInputRequest?.GenerationId ?? 0L;

        InputHitTestSlots hitSlots = default;
        if (request.LogicalX.HasValue && request.LogicalY.HasValue)
        {
            hitSlots = new InputHitTestSlots(
                HasHitColor: false,
                Result3PrimaryColor: 0L,
                Result4SecondaryColor: 0L,
                Result6HoverOrAuxColor: 0L,
                LogicalX: (int)MathF.Round(request.LogicalX.Value),
                LogicalY: (int)MathF.Round(request.LogicalY.Value),
                MouseButton: request.MouseButton);
        }

        var response = new InputResponse(
            GenerationId: gen,
            IsTimeout: request.IsTimeout,
            IntValue: request.IntValue,
            StringValue: request.StringValue,
            HitTest: hitSlots);

        session.SubmitInput(response);
        return BuildStepResult(session);
    }

    public WasmHitTestResultDto HitTestAndClick(
        int sessionId,
        float logicalX,
        float logicalY,
        int mouseButton = 0,
        bool submitIfInteractive = true)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        (ConsoleHitTestResult hit, _, bool submitted) = session.HitTestAndClick(logicalX, logicalY, mouseButton, submitIfInteractive);

        return new WasmHitTestResultDto(
            InputSubmitted: submitted,
            HasButton: hit.ActiveButton is { IsButton: true },
            HasCbgButton: hit.ActiveCbgButton is { IsButton: true },
            HasCbgButtonMapHit: hit.HasCbgButtonMapHit,
            HasSrcMapHit: hit.HasSrcMapHit,
            ButtonValue: hit.ActiveButton?.StringValue,
            ButtonIntValue: hit.ActiveButton is { IsInteger: true } b ? b.IntValue : null,
            CbgButtonValue: hit.ActiveCbgButton?.ButtonValue,
            CbgButtonMapColor: hit.CbgButtonMapColor,
            SrcMapColor: hit.SrcMapColor,
            TooltipText: hit.ActiveButton?.Title ?? hit.ActiveCbgButton?.Tooltip,
            Step: BuildStepResult(session));
    }

    public WasmStepResultDto Undo(int sessionId)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.Undo();
        return BuildStepResult(session);
    }

    public WasmStepResultDto Scroll(int sessionId, int deltaLines, bool scrollToBottom = false)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.Scroll(deltaLines, scrollToBottom);
        return BuildStepResult(session);
    }

    public WasmStepResultDto SetScrollOffset(int sessionId, int offset)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.SetScrollOffset(offset);
        return BuildStepResult(session);
    }

    public WasmStepResultDto SetMessageSkip(int sessionId, bool enabled)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.SetMessageSkip(enabled);
        return BuildStepResult(session);
    }

    public WasmRenderStateDto CaptureRenderState(
        int sessionId,
        long elapsedAnimationMs = 0,
        long afterAudioEventSequence = 0)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        RuntimeSessionRenderState state = session.CaptureRenderState(
            sessionId: Guid.Empty,
            userId: Guid.Empty,
            appId: Guid.Empty,
            versionId: Guid.Empty,
            elapsedAnimationMs: elapsedAnimationMs,
            afterAudioEventSequence: afterAudioEventSequence);

        ConsoleScene scene = state.Scene;
        var lines = new WasmConsoleLineDto[scene.VisibleLines.Count];
        for (int i = 0; i < scene.VisibleLines.Count; i++)
        {
            ConsoleLine line = scene.VisibleLines[i];
            float topY = i < state.VisibleLineTops.Count ? state.VisibleLineTops[i] : 0f;
            var parts = new List<WasmTextPartDto>(line.Parts.Count);
            foreach (ConsoleRenderPart part in line.Parts)
            {
                bool isBtn = part.Button is { IsButton: true };
                bool isActive = isBtn && part.Button!.GenerationId == scene.ActiveButtonGeneration;
                parts.Add(new WasmTextPartDto(
                    Kind: part.Kind.ToString(),
                    X: part.X,
                    YOffset: part.YOffset,
                    Width: part.Width,
                    Height: part.Height,
                    Depth: part.Depth,
                    Text: part.Text,
                    ColorRgba: part.ColorRgba,
                    FocusColorRgba: part.FocusColorRgba,
                    FontFamily: part.FontFamily,
                    FontSize: part.FontSize,
                    FontStyleFlags: (int)part.FontStyle,
                    ImageSrc: part.ImageSrc,
                    HoverImageSrc: part.ImageSrcHover,
                    IsButton: isBtn,
                    ButtonIsInteger: part.Button?.IsInteger ?? false,
                    ButtonIntValue: part.Button?.IntValue ?? 0L,
                    ButtonStrValue: part.Button?.StringValue,
                    Tooltip: part.Button?.Title,
                    IsActiveButton: isActive,
                    OutlineColorRgba: part.OutlineColorRgba,
                    OutlineWidth: part.OutlineWidth,
                    BackgroundRgba: part.BackgroundRgba));
            }

            lines[i] = new WasmConsoleLineDto(topY, line.LineHeight, line.PlainText, parts);
        }

        WasmBackgroundImageDto[]? bgImages = scene.BackgroundImages.Count > 0
            ? scene.BackgroundImages
                .Select(static bg => new WasmBackgroundImageDto(
                    bg.SpriteName,
                    bg.Depth,
                    bg.Opacity,
                    bg.OffsetX,
                    bg.OffsetY,
                    bg.ScalePercent,
                    bg.RotationDegrees,
                    bg.TransformOpacity))
                .ToArray()
            : null;

        WasmColorTransitionDto? overlayDto = scene.Overlay is { } overlay
            ? new WasmColorTransitionDto(
                FromRgba: overlay.FromRgba,
                ToRgba: overlay.ToRgba,
                StartMs: overlay.StartMs,
                DurationMs: overlay.DurationMs,
                CurrentRgba: overlay.Evaluate(scene.ElapsedAnimationMs),
                IsActive: overlay.IsActive(scene.ElapsedAnimationMs))
            : null;

        return new WasmRenderStateDto(
            SessionId: sessionId,
            GameKey: session.GameKey,
            GameTitle: session.GameTitle,
            EngineStatus: session.EffectiveStatus.ToString(),
            FrameSequence: state.FrameSequence,
            Viewport: new WasmViewportDto(
                scene.Viewport.LogicalWidth,
                scene.Viewport.LogicalHeight,
                scene.Viewport.FontSize,
                scene.Viewport.LineHeight),
            BackgroundColorRgba: scene.BackgroundColorRgba,
            DefaultForeColorRgba: scene.DefaultForeColorRgba,
            DefaultFontFamily: scene.DefaultFontFamily,
            ScrollOffsetLines: state.ScrollOffsetLines,
            MaxScrollOffsetLines: state.MaxScrollOffsetLines,
            CanUndo: state.Summary.CanUndo,
            UndoCount: state.Summary.UndoCount,
            MaxUndoSteps: state.Summary.MaxUndoSteps,
            IsButtonOnlyInput: state.IsButtonOnlyInput,
            FaultMessage: state.FaultMessage,
            AutoRolledBackOnFault: state.AutoRolledBackOnFault,
            PendingInput: MapPendingInput(state.PendingInput),
            VisibleLines: lines,
            FocusableTargets: state.FocusableTargets,
            CustomFonts: state.CustomFonts,
            Audio: state.Audio,
            DynamicAssetVersions: state.DynamicAssetVersions,
            ElapsedAnimationMs: scene.ElapsedAnimationMs,
            BackgroundImages: bgImages,
            Overlay: overlayDto,
            HasActiveTransition: scene.HasActiveTransition(scene.ElapsedAnimationMs));
    }

    public (WasmAssetMetaDto Meta, byte[] Bytes) ReadAsset(int sessionId, string assetKey, long elapsedAnimationMs = 0)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        SessionAssetPayload? payload = session.ReadAsset(assetKey, elapsedAnimationMs);
        if (payload is null)
        {
            return (new WasmAssetMetaDto(Found: false, AssetKey: assetKey), []);
        }

        return (
            new WasmAssetMetaDto(
                Found: true,
                AssetKey: assetKey,
                MimeType: payload.MimeType,
                FileName: payload.FileName,
                Width: payload.Width,
                Height: payload.Height,
                IsAnimated: payload.IsAnimated,
                IsDynamic: payload.IsDynamic,
                ContentVersion: payload.ContentVersion,
                ByteLength: payload.Data.Length),
            payload.Data);
    }

    public (WasmSaveStateExportMetaDto Meta, byte[] Bytes) ExportSaveState(int sessionId, string? summary = null)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        RuntimeSaveStateExport export = session.ExportSaveState(summary);
        SaveStateMetadata md = export.Metadata;
        var meta = new WasmSaveStateExportMetaDto(
            GameKey: export.GameKey,
            GameTitle: md.GameTitle,
            Summary: md.Summary,
            FunctionName: md.FunctionName,
            LineNumber: md.LineNumber,
            DayValue: md.DayValue,
            SavedAtUtc: md.SavedAtUtc,
            ByteLength: export.HssBytes.Length);
        return (meta, export.HssBytes);
    }

    public WasmSaveStateImportResultDto ImportSaveState(int sessionId, ReadOnlySpan<byte> hssBytes, bool pushUndo = true)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        SaveStateRestoreResult res = session.ImportSaveState(hssBytes, pushUndo);
        return new WasmSaveStateImportResultDto(
            Succeeded: res.Succeeded,
            ErrorMessage: res.ErrorMessage,
            FailureReason: res.FailureReason.ToString(),
            Step: res.Succeeded ? BuildStepResult(session) : null);
    }

    public byte[] RenderFramePng(
        int sessionId,
        int? physicalWidth = null,
        int? physicalHeight = null,
        long elapsedAnimationMs = 0)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        return session.RenderFramePng(physicalWidth, physicalHeight, elapsedAnimationMs);
    }

    public (WasmFrameRgbaMetaDto Meta, byte[] PixelsRgba) RenderFrameRgba(
        int sessionId,
        int? physicalWidth = null,
        int? physicalHeight = null,
        long elapsedAnimationMs = 0)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        (byte[] pixels, int w, int h) = session.RenderFrameRgba(physicalWidth, physicalHeight, elapsedAnimationMs);
        return (new WasmFrameRgbaMetaDto(w, h, pixels.Length), pixels);
    }

    public IReadOnlyList<WasmSaveFileInfoDto> ListSaveFiles(int sessionId)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        var result = new List<WasmSaveFileInfoDto>();
        foreach (string path in session.WritableStorage.EnumerateFiles())
        {
            byte[] bytes = session.WritableStorage.ReadAllBytes(path);
            result.Add(new WasmSaveFileInfoDto(path, bytes.LongLength));
        }

        return result;
    }

    public void SeedSaveFile(int sessionId, string relativePath, ReadOnlySpan<byte> data)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.WritableStorage.SeedFile(relativePath, data);
    }

    public void WriteSaveFile(int sessionId, string relativePath, ReadOnlySpan<byte> data)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.WritableStorage.WriteAllBytes(relativePath, data);
    }

    public byte[]? ReadSaveFile(int sessionId, string relativePath)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        if (!session.WritableStorage.FileExists(relativePath))
        {
            return null;
        }

        return session.WritableStorage.ReadAllBytes(relativePath);
    }

    public bool DeleteSaveFile(int sessionId, string relativePath)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        if (!session.WritableStorage.FileExists(relativePath))
        {
            return false;
        }

        session.WritableStorage.DeleteFile(relativePath);
        return true;
    }

    public IReadOnlyList<WasmDirtySaveChangeDto> DrainDirtySaveChangesMetadata(int sessionId)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        IReadOnlyList<(string RelativePath, byte[]? DataOrNullIfDeleted)> changes = session.DrainDirtySaveChanges();
        if (changes.Count == 0)
        {
            return [];
        }

        var result = new WasmDirtySaveChangeDto[changes.Count];
        for (int i = 0; i < changes.Count; i++)
        {
            (string path, byte[]? data) = changes[i];
            result[i] = new WasmDirtySaveChangeDto(
                RelativePath: path,
                Deleted: data is null,
                ByteLength: data?.Length ?? 0);
        }

        return result;
    }

    public ReplayLiveSnapshot GetReplayStatus(int sessionId) =>
        RequireSession(sessionId).GetReplayStatus();

    public ReplayLiveSnapshot StartReplayRecording(int sessionId, int keyframeInterval = 10) =>
        RequireSession(sessionId).StartReplayRecording(keyframeInterval);

    public (WasmReplayExportMetaDto? Meta, byte[] Bytes) StopReplayRecording(int sessionId, bool saveTape = true)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        RuntimeReplayExport? export = session.StopReplayRecording(saveTape);
        if (export is null)
        {
            return (null, []);
        }

        var meta = new WasmReplayExportMetaDto(
            GameKey: export.GameKey,
            GameTitle: export.Header.GameTitle,
            InputEventCount: export.Header.InputEventCount,
            EventCount: export.Header.EventCount,
            KeyframeCount: export.Header.KeyframeCount,
            StartsFromSnapshot: export.Header.StartsFromSnapshot,
            IsMinimalRepro: export.Header.IsMinimalRepro,
            ByteLength: export.HrepBytes.Length);
        return (meta, export.HrepBytes);
    }

    public (WasmReplayExportMetaDto Meta, byte[] Bytes) ExportMinimalRepro(int sessionId, int maxTrailingInputs = 50)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        RuntimeReplayExport export = session.ExportMinimalRepro(maxTrailingInputs);
        var meta = new WasmReplayExportMetaDto(
            GameKey: export.GameKey,
            GameTitle: export.Header.GameTitle,
            InputEventCount: export.Header.InputEventCount,
            EventCount: export.Header.EventCount,
            KeyframeCount: export.Header.KeyframeCount,
            StartsFromSnapshot: export.Header.StartsFromSnapshot,
            IsMinimalRepro: export.Header.IsMinimalRepro,
            ByteLength: export.HrepBytes.Length);
        return (meta, export.HrepBytes);
    }

    public WasmReplayActionResultDto StartReplayPlayback(int sessionId, ReadOnlySpan<byte> hrpBytes)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        (bool ok, string? err, ReplayLiveSnapshot status, _) = session.StartReplayPlayback(hrpBytes);
        return new WasmReplayActionResultDto(
            Succeeded: ok,
            IsCompleted: status.TotalInputCount > 0 && status.CurrentInputIndex >= status.TotalInputCount,
            FaultReproduced: false,
            ErrorMessage: err,
            Status: status,
            Step: ok ? BuildStepResult(session) : null);
    }

    public WasmReplayActionResultDto StepReplay(int sessionId, int steps = 1)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        (bool ok, bool completed, bool faultRepro, string? err, ReplayLiveSnapshot status) = session.StepReplay(steps);
        return new WasmReplayActionResultDto(
            Succeeded: ok,
            IsCompleted: completed,
            FaultReproduced: faultRepro,
            ErrorMessage: err,
            Status: status,
            Step: BuildStepResult(session));
    }

    public WasmReplayActionResultDto SeekReplay(int sessionId, int targetInputIndex)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        (bool ok, bool completed, bool faultRepro, string? err, ReplayLiveSnapshot status) = session.SeekReplay(targetInputIndex);
        return new WasmReplayActionResultDto(
            Succeeded: ok,
            IsCompleted: completed,
            FaultReproduced: faultRepro,
            ErrorMessage: err,
            Status: status,
            Step: BuildStepResult(session));
    }

    public WasmReplayActionResultDto StopReplayPlayback(int sessionId)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        session.StopReplayPlayback();
        return new WasmReplayActionResultDto(
            Succeeded: true,
            IsCompleted: false,
            FaultReproduced: false,
            ErrorMessage: null,
            Status: session.GetReplayStatus(),
            Step: BuildStepResult(session));
    }

    public IReadOnlyList<CharacterRosterEntry> GetCharacters(int sessionId) =>
        RequireSession(sessionId).GetCharacters();

    public IReadOnlyList<VariableSummaryEntry> ListVariables(int sessionId, WasmListVariablesRequestDto? request = null)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        WasmListVariablesRequestDto req = request ?? new WasmListVariablesRequestDto();
        return session.ListVariables(
            scopeFilter: req.ScopeFilter,
            search: req.Search,
            characterIndex: req.CharacterIndex,
            includeReadOnly: req.IncludeReadOnly,
            nonDefaultOnly: req.NonDefaultOnly);
    }

    public VariableElementsPage? InspectVariable(int sessionId, WasmInspectVariableRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        WasmRuntimeSession session = RequireSession(sessionId);
        return session.InspectVariable(
            variableName: request.VariableName,
            scope: request.Scope,
            characterIndex: request.CharacterIndex,
            functionName: request.FunctionName,
            nonDefaultOnly: request.NonDefaultOnly,
            filter: request.Filter,
            offset: request.Offset,
            limit: request.Limit);
    }

    public VariableMutationResult SetVariable(int sessionId, WasmSetVariableRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        WasmRuntimeSession session = RequireSession(sessionId);
        return session.SetVariable(
            scope: request.Scope,
            variableName: request.VariableName,
            indices: request.Indices,
            rawValue: request.RawValue,
            characterIndex: request.CharacterIndex,
            functionName: request.FunctionName,
            captureUndoCheckpoint: request.CaptureUndoCheckpoint);
    }

    public VariableScanResult ScanVariables(int sessionId, WasmScanVariablesRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        WasmRuntimeSession session = RequireSession(sessionId);
        return session.ScanVariables(request.Action, request.Query, request.MaxResults);
    }

    public WasmSideConsoleResultDto ExecuteSideConsole(int sessionId, string code, int maxInstructions = 200_000, bool captureUndo = true)
    {
        WasmRuntimeSession session = RequireSession(sessionId);
        SideConsoleExecutionResult res = session.ExecuteSideConsole(code, maxInstructions, captureUndo);
        return new WasmSideConsoleResultDto(
            Succeeded: res.Success,
            ExecutedAsBlock: res.ExecutedAsBlock,
            ResultInt: res.ResultInt,
            ResultStr: res.ResultStr,
            OutputText: res.OutputText,
            ErrorMessage: res.ErrorMessage,
            UndoCheckpointCaptured: res.UndoCheckpointCaptured,
            InterruptedByInteractiveOrFlow: res.InterruptedByInteractiveOrFlow,
            Diagnostics: res.Diagnostics);
    }

    public bool HasOskDictionary(string language)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _oskEngine.HasDictionary(ParseOskLanguage(language));
    }

    public bool LoadOskDictionary(string language, ReadOnlySpan<byte> himeBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _oskEngine.LoadDictionaryBytes(ParseOskLanguage(language), himeBytes);
    }

    public WasmOskCandidatePageDto QueryOskCandidates(string language, string reading, int page = 0, int pageSize = 8)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        OskLanguage lang = ParseOskLanguage(language);
        OskCandidatePage res = _oskEngine.Query(lang, reading ?? string.Empty, page, pageSize);
        return new WasmOskCandidatePageDto(
            Reading: res.Reading,
            Language: res.Language.ToString(),
            Page: res.Page,
            PageSize: res.PageSize,
            TotalCount: res.TotalCount,
            PageCount: res.PageCount,
            HasPreviousPage: res.HasPreviousPage,
            HasNextPage: res.HasNextPage,
            Candidates: res.Candidates);
    }

    public void RecordOskSelection(string language, string reading, string candidate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _oskEngine.RecordSelection(ParseOskLanguage(language), reading ?? string.Empty, candidate ?? string.Empty);
    }

    public static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, typeof(T), WasmJsonContext.Default);

    public static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        return (T?)JsonSerializer.Deserialize(json, typeof(T), WasmJsonContext.Default);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (WasmRuntimeSession session in _sessions.Values)
        {
            session.Dispose();
        }

        _sessions.Clear();
    }

    private WasmMountResultDto RegisterSession(WasmRuntimeSession session)
    {
        int id = _nextSessionId++;
        _sessions[id] = session;
        LogicalViewport vp = session.Engine.Viewport;
        return new WasmMountResultDto(
            SessionId: id,
            GameKey: session.GameKey,
            GameTitle: session.GameTitle,
            EngineStatus: session.EffectiveStatus.ToString(),
            FrameSequence: session.FrameSequence,
            LogicalWidth: vp.LogicalWidth,
            LogicalHeight: vp.LogicalHeight,
            CanUndo: session.Engine.CanUndo,
            UndoCount: session.Engine.UndoCount,
            MaxUndoSteps: session.Engine.MaxUndoSteps,
            FaultMessage: session.EffectiveFaultMessage);
    }

    private static WasmStepResultDto BuildStepResult(WasmRuntimeSession session) =>
        new(
            EngineStatus: session.EffectiveStatus.ToString(),
            FrameSequence: session.FrameSequence,
            CanUndo: session.Engine.CanUndo,
            UndoCount: session.Engine.UndoCount,
            MaxUndoSteps: session.Engine.MaxUndoSteps,
            FaultMessage: session.EffectiveFaultMessage,
            AutoRolledBackOnFault: session.LastFaultAutoRolledBack,
            PendingInput: MapPendingInput(session.Engine.PendingInputRequest));

    private static WasmPendingInputDto? MapPendingInput(InputRequest? pending) =>
        pending is null
            ? null
            : new WasmPendingInputDto(
                GenerationId: pending.GenerationId,
                Kind: pending.Kind.ToString(),
                IsButtonOnly: pending.IsButtonOnly,
                CanSkipWithMessageSkip: pending.CanSkipWithMessageSkip,
                TimeoutMilliseconds: pending.TimeoutMilliseconds,
                TimeoutMessage: pending.TimeoutMessage,
                AllowMouseHitTest: pending.AllowMouseHitTest,
                DisplayTime: pending.DisplayTime,
                NoFocus: pending.NoFocus,
                MouseExtended: pending.MouseExtended,
                SkipWithDefault: pending.SkipWithDefault);

    private static WasmSessionOptions ToOptions(WasmMountOptionsDto? dto)
    {
        if (dto is null)
        {
            return new WasmSessionOptions();
        }

        return new WasmSessionOptions
        {
            AllowLargePackage = dto.AllowLargePackage,
            MaxSpriteCacheBytes = dto.MaxSpriteCacheBytes ?? WasmSessionOptions.DefaultMaxSpriteCacheBytes,
            MaxStorageQuotaBytes = dto.MaxStorageQuotaBytes ?? WasmSessionOptions.DefaultMaxStorageQuotaBytes,
            StepInstructionBudget = dto.StepInstructionBudget ?? WasmSessionOptions.DefaultStepInstructionBudget,
            MaxUndoSteps = dto.MaxUndoSteps ?? 2,
            AutoRollbackOnError = dto.AutoRollbackOnError,
            RandomSeed = dto.RandomSeed,
            IsDebugMode = dto.IsDebugMode,
            AutoStartSystemFlow = dto.AutoStartSystemFlow,
        };
    }

    private static OskLanguage ParseOskLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return OskLanguage.ChinesePinyin;
        }

        string s = language.Trim();
        if (s.Equals("ja", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("ja-JP", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("JapaneseKana", StringComparison.OrdinalIgnoreCase))
        {
            return OskLanguage.JapaneseKana;
        }

        return OskLanguage.ChinesePinyin;
    }
}
