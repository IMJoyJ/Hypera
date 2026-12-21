using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Platform.Services;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;

namespace Hypera.Wasm.Session;

public sealed partial class WasmRuntimeSession
{
    private static readonly ReplayReadOptions s_wasmReplayReadOptions = new()
    {
        MaxHeaderJsonBytes = 512 * 1024,
        MaxUncompressedEventsBytes = 16L * 1024 * 1024,
        MaxCompressedEventsBytes = IRuntimeSessionManager.MaxUploadedReplayBytes,
        MaxEventCount = 1_000_000,
        MaxKeyframeCount = 256,
        MaxSingleSnapshotBytes = 16 * 1024 * 1024,
        MaxTotalSnapshotBytes = 64L * 1024 * 1024,
    };

    // -------------------------------------------------------------------------
    // Live Variable Inspector, Scanner & Side Console
    // -------------------------------------------------------------------------

    public IReadOnlyList<CharacterRosterEntry> GetCharacters()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return EngineVariableInspector.GetCharacters(Host.Engine);
    }

    public IReadOnlyList<VariableSummaryEntry> ListVariables(
        VariableInspectorScope? scopeFilter = null,
        string? search = null,
        int? characterIndex = null,
        bool includeReadOnly = false,
        bool nonDefaultOnly = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return EngineVariableInspector.ListVariables(
            Host.Engine,
            scopeFilter,
            search,
            characterIndex,
            includeReadOnly,
            nonDefaultOnly);
    }

    public VariableElementsPage? InspectVariable(
        string variableName,
        VariableInspectorScope scope = VariableInspectorScope.Global,
        int? characterIndex = null,
        string? functionName = null,
        bool nonDefaultOnly = false,
        string? filter = null,
        int offset = 0,
        int limit = 200)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return EngineVariableInspector.InspectVariable(
            Host.Engine,
            variableName,
            scope,
            characterIndex,
            functionName,
            nonDefaultOnly,
            filter,
            offset,
            limit);
    }

    public VariableMutationResult SetVariable(
        VariableInspectorScope scope,
        string variableName,
        int[] indices,
        string rawValue,
        int? characterIndex = null,
        string? functionName = null,
        bool captureUndoCheckpoint = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        VariableMutationResult result = EngineVariableInspector.TrySetValue(
            Host.Engine,
            scope,
            variableName,
            indices ?? [],
            rawValue,
            characterIndex,
            functionName,
            captureUndoCheckpoint);
        if (result.Success)
        {
            BumpFrame();
        }

        return result;
    }

    public VariableScanResult ScanVariables(
        SessionVariableScanAction action,
        VariableScanQuery? query = null,
        int maxResults = 500)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int limit = Math.Clamp(maxResults, 1, 2000);
        return action switch
        {
            SessionVariableScanAction.FirstScan => _scanner.FirstScan(Host.Engine, query ?? new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 0), limit),
            SessionVariableScanAction.NextScan => _scanner.NextScan(Host.Engine, query ?? new VariableScanQuery(VariableScanMode.Changed), limit),
            SessionVariableScanAction.CaptureBaseline => _scanner.CaptureBaseline(
                Host.Engine,
                includeGlobals: query?.IncludeGlobals ?? true,
                includeCharacters: query?.IncludeCharacters ?? true,
                includeLocals: query?.IncludeLocals ?? true,
                onlyCharacterIndex: query?.OnlyCharacterIndex,
                maxResults: Math.Clamp(maxResults, 1, 20_000)),
            SessionVariableScanAction.Refresh => _scanner.Refresh(Host.Engine),
            SessionVariableScanAction.Reset => ResetScanner(),
            _ => _scanner.Refresh(Host.Engine),
        };
    }

    public SideConsoleExecutionResult ExecuteSideConsole(
        string code,
        int maxInstructions = 200_000,
        bool captureUndoCheckpoint = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SideConsoleExecutionResult result = Host.Engine.ExecuteSideConsole(
            code,
            maxInstructions: Math.Clamp(maxInstructions, 1_000, 1_000_000),
            captureUndoCheckpoint: captureUndoCheckpoint);
        BumpFrame();
        return result;
    }

    // -------------------------------------------------------------------------
    // Deterministic Replay (.hrp)
    // -------------------------------------------------------------------------

    public ReplayLiveSnapshot GetReplayStatus()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replayRecorder is { IsRecording: true } rec)
        {
            return rec.GetLiveSnapshot();
        }

        if (_replayPlayer is { } player)
        {
            return player.GetLiveSnapshot();
        }

        return new ReplayLiveSnapshot(
            Mode: ReplayMode.Idle,
            CurrentInputIndex: 0,
            TotalInputCount: 0,
            EventCount: 0,
            KeyframeCount: 0,
            StartsFromSnapshot: false,
            UseNewRandom: Host.Engine.Module.CompilerOptions.UseNewRandom,
            GameTitle: Host.GameData.GameBase.Title);
    }

    public ReplayLiveSnapshot StartReplayRecording(int keyframeInterval = 10)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replayPlayer is not null)
        {
            StopReplayPlayback();
        }

        _replayRecorder?.Dispose();
        _replayRecorder = new ReplayRecorder(
            Host.Engine,
            new ReplayRecordingOptions
            {
                CaptureFromCurrentState = !Host.Engine.IsAtCleanInitialState,
                KeyframeIntervalInputs = Math.Clamp(keyframeInterval, 0, 100),
                MaxEvents = 500_000,
                MaxKeyframes = 64,
            });

        return GetReplayStatus();
    }

    public RuntimeReplayExport? StopReplayRecording(bool saveTape = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReplayRecorder? recorder = _replayRecorder;
        _replayRecorder = null;
        if (recorder is null)
        {
            return null;
        }

        try
        {
            recorder.Stop();
            if (!saveTape)
            {
                return null;
            }

            ReplayTape tape = recorder.BuildTape(_lastFaultSummary);
            byte[] bytes = ReplayCodec.Serialize(tape);
            return new RuntimeReplayExport(bytes, tape.Header, GameKey);
        }
        finally
        {
            recorder.Dispose();
        }
    }

    public RuntimeReplayExport ExportMinimalRepro(int maxTrailingInputs = 50)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int clamped = Math.Clamp(maxTrailingInputs, 1, 200);
        ReplayTape tape;
        if (_replayRecorder is { } recorder)
        {
            tape = MinimalReproExporter.ExportFromRecorder(recorder, clamped, _lastFaultSummary);
        }
        else
        {
            EmueraEngine engine = Host.Engine;
            bool includeLast = _lastFaultAutoRolledBack &&
                               engine.Status == EngineStepStatus.WaitingInput &&
                               engine.LastAcceptedInput is not null;
            tape = MinimalReproExporter.ExportFromEngineState(
                engine,
                faultSummary: _lastFaultSummary,
                includeLastAcceptedInput: includeLast);
        }

        byte[] bytes = ReplayCodec.Serialize(tape);
        return new RuntimeReplayExport(bytes, tape.Header, GameKey);
    }

    public (bool Succeeded, string? ErrorMessage, ReplayLiveSnapshot Status, ReplayHeader? Header) StartReplayPlayback(
        ReadOnlySpan<byte> hrpBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hrpBytes.IsEmpty)
        {
            return (false, "Replay payload is empty.", GetReplayStatus(), null);
        }

        if (hrpBytes.Length > IRuntimeSessionManager.MaxUploadedReplayBytes)
        {
            return (false, $"Replay file exceeds maximum size ({IRuntimeSessionManager.MaxUploadedReplayBytes / (1024 * 1024)} MiB).", GetReplayStatus(), null);
        }

        if (!ReplayCodec.TryDeserialize(hrpBytes, out ReplayTape? tape, out _, out string? parseErr, s_wasmReplayReadOptions) ||
            tape is null)
        {
            return (false, parseErr ?? "Invalid .hrp replay file.", GetReplayStatus(), null);
        }

        Host.Engine.IsMouseSkip = false;
        DisposeReplayResources();

        EmueraEngine targetEngine = Host.Engine;
        Func<long, INondeterministicBoundary, EmueraEngine>? cleanFactory = null;
        if (!tape.Header.StartsFromSnapshot)
        {
            SharedGamePackage shared = Host.CreateSharedPackage();
            cleanFactory = (seed, boundary) => CreateCleanReplayEngine(shared, seed, boundary);
            targetEngine = cleanFactory(tape.Header.InitialRandomSeed, SystemNondeterministicBoundary.Default);
        }

        var player = new ReplayPlayer(targetEngine, tape);
        ReplayStepResult init = player.Initialize(cleanFactory);
        if (!init.Succeeded)
        {
            player.Dispose();
            _replayCleanHost?.Dispose();
            _replayCleanHost = null;
            return (false, init.Divergence?.Message ?? "Failed to initialize replay playback.", GetReplayStatus(), tape.Header);
        }

        _replayPlayer = player;
        SyncReplayEngineToPrimary();
        ClearFaultNotice();
        BumpFrame();
        return (true, null, GetReplayStatus(), tape.Header);
    }

    public (bool Succeeded, bool IsCompleted, bool FaultReproduced, string? ErrorMessage, ReplayLiveSnapshot Status) StepReplay(int steps = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replayPlayer is null)
        {
            return (false, false, false, "No active replay playback.", GetReplayStatus());
        }

        int count = Math.Clamp(steps, 1, 200);
        ReplayStepResult last = default!;
        for (int i = 0; i < count && !_replayPlayer.IsAtEnd; i++)
        {
            last = _replayPlayer.StepNextInput();
            if (!last.Succeeded || last.EngineStatus == EngineStepStatus.Faulted)
            {
                break;
            }
        }

        SyncReplayEngineToPrimary();
        BumpFrame();
        bool faultRepro = last is not null && last.EngineStatus == EngineStepStatus.Faulted && _replayPlayer.Tape.Header.FaultSummary is not null;
        return (last?.Succeeded ?? true, _replayPlayer.IsAtEnd, faultRepro, last?.Divergence?.Message, GetReplayStatus());
    }

    public (bool Succeeded, bool IsCompleted, bool FaultReproduced, string? ErrorMessage, ReplayLiveSnapshot Status) SeekReplay(int targetInputIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replayPlayer is null)
        {
            return (false, false, false, "No active replay playback.", GetReplayStatus());
        }

        ReplaySeekResult seek = _replayPlayer.SeekToInputIndex(targetInputIndex);
        SyncReplayEngineToPrimary();
        BumpFrame();
        bool faultRepro = seek.EngineStatus == EngineStepStatus.Faulted && _replayPlayer.Tape.Header.FaultSummary is not null;
        return (seek.Succeeded, _replayPlayer.IsAtEnd, faultRepro, seek.Divergence?.Message, GetReplayStatus());
    }

    public void StopReplayPlayback()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replayPlayer is null)
        {
            return;
        }

        SyncReplayEngineToPrimary();
        _replayPlayer.DetachAndResumeLive();
        _replayPlayer.Dispose();
        _replayPlayer = null;
        _replayCleanHost?.Dispose();
        _replayCleanHost = null;
        ClearFaultNotice();
        BumpFrame();
    }

    private EmueraEngine CreateCleanReplayEngine(SharedGamePackage shared, long seed, INondeterministicBoundary boundary)
    {
        _replayCleanHost?.Dispose();
        _replayCleanHost = HyperaGameHost.LoadFromVfs(
            Host.FileSystem,
            ownsVfs: false,
            new HyperaGameLoadOptions
            {
                SharedPackage = shared,
                WritableStorage = _writableStorage,
                AudioBackend = _audioTracker,
                RandomSeed = seed,
                Boundary = boundary,
                AutoStartSystemFlow = false,
                BytecodeReadOptions = BuildBytecodeReadOptions(_options),
            });
        return _replayCleanHost.Engine;
    }

    private void SyncReplayEngineToPrimary()
    {
        if (_replayPlayer is null || ReferenceEquals(_replayPlayer.Engine, Host.Engine))
        {
            return;
        }

        byte[] stateBytes = _replayPlayer.Engine.ExportSaveState(new SaveStateCaptureOptions { Summary = "WASM replay frame sync" });
        Host.Engine.ImportSaveState(stateBytes, new SaveStateRestoreOptions { PushUndoCheckpoint = false, RestoreAudio = false });
    }

    private void DisposeReplayResources()
    {
        _replayRecorder?.Dispose();
        _replayRecorder = null;
        _replayPlayer?.Dispose();
        _replayPlayer = null;
        _replayCleanHost?.Dispose();
        _replayCleanHost = null;
    }

    private VariableScanResult ResetScanner()
    {
        _scanner.Reset();
        return new VariableScanResult(0, false, []);
    }
}
