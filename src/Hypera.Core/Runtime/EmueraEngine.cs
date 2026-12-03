using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

/// <summary>
/// Tracks pending script-level input validation metadata across stackless <see cref="OpCode.WaitInput"/> suspensions.
/// </summary>
internal sealed record PendingScriptInputMeta(
    InputRequestKind Kind,
    WaitInputFlags Flags,
    bool HasDefault,
    long DefaultInt,
    string DefaultStr,
    int? TargetRegister,
    string? TimeoutMessage = null,
    bool DisplayTime = false,
    bool NoFocus = false,
    bool MouseExtended = false,
    bool SkipWithDefault = false);

/// <summary>
/// Fully instance-isolated Hypera execution engine (zero static mutable game state).
/// Multiple <see cref="EmueraEngine"/> instances can run concurrently in the same process.
/// </summary>
public sealed partial class EmueraEngine : IDisposable
{
    private readonly List<CallFrame> _callStack = [];
    private readonly List<EventDispatchCursor> _eventStack = [];
    private readonly List<DisplayOperation> _displayOperations = [];
    private readonly List<ButtonDescriptor> _currentCycleButtons = [];
    private readonly IReadOnlyDictionary<string, int> _functionsByName;
    private readonly IReadOnlyDictionary<string, EventFunctionGroup> _eventGroupsByName;
    private readonly FunctionRuntimePlan?[] _functionPlans;

    private long _frameSequence;
    private long _inputGeneration;
    private long _buttonGeneration = 1;
    private PendingScriptInputMeta? _pendingScriptInputMeta;
    private IWritableUserStorage? _writableStorage;
    private EraSaveSnapshot? _memoryGlobalSnapshot;
    private SqliteStore? _sqliteStore;
    private bool _disposed;

    public EmueraEngine(
        BytecodeModule module,
        IVirtualFileSystem fileSystem,
        RuntimeOptions? options = null,
        IVariableStore? variables = null,
        ICharacterStore? characters = null,
        IAudioBackend? audio = null,
        IDisplaySnapshotSink? displaySink = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(fileSystem);

        Module = module;
        FileSystem = fileSystem;
        Options = options ?? RuntimeOptions.Default;

        CharacterStore? concreteChars = characters as CharacterStore;
        VariableStore? concreteVars = variables as VariableStore;

        if (variables is null && characters is null)
        {
            concreteChars = new CharacterStore(module.CompilerOptions, module.ReplaceConfig);
            concreteVars = new VariableStore(module, concreteChars);
            Variables = concreteVars;
            Characters = concreteChars;
        }
        else if (variables is null && concreteChars is not null)
        {
            concreteVars = new VariableStore(module, concreteChars);
            Variables = concreteVars;
            Characters = concreteChars;
        }
        else if (concreteVars is not null && characters is null)
        {
            Variables = concreteVars;
            Characters = concreteVars.Characters;
            concreteChars = concreteVars.Characters;
        }
        else
        {
            Variables = variables;
            Characters = characters;
        }

        FastVariables = concreteVars;
        FastCharacters = concreteChars;

        if (concreteVars is not null)
        {
            concreteVars.CurrentFileProvider = ResolveCurrentSourceFile;
            concreteVars.CurrentLineProvider = ResolveCurrentSourceLine;
            concreteVars.CurrentFunctionProvider = () => _callStack.Count > 0 ? _callStack[^1].FunctionName : string.Empty;
        }

        Audio = audio ?? new NullAudioBackend();
        DisplaySink = displaySink;
        Viewport = new LogicalViewport(
            Options.WindowX,
            Options.WindowY,
            Options.FontSize,
            Options.LineHeight);

        CurrentForeColorRgba = Options.ForeColorRgba;
        CurrentBackColorRgba = Options.BackColorRgba;
        CurrentFontName = Options.FontName;

        Fonts = new FontRegistry();
        int loadedFonts = Fonts.RegisterFromVfs(fileSystem);
        Glyphs = new GlyphMeasurer(Fonts);
        concreteVars?.ConfigureDrawLineOptions(Options, () => BuildLineString(null, Options.FontName));
        Sprites = new SpriteRegistry();
        int loadedSprites = Sprites.LoadResourcesFromVfs(fileSystem);
        Graphics = new GraphicsManager(Fonts, Glyphs, defaultFontName: Options.FontName, defaultFontSize: Options.FontSize);

        RecordDiagnostic(
            "INIT",
            $"Engine initialized: {module.Functions.Length:N0} functions, {module.Instructions.Length:N0} instructions, viewport {Viewport.LogicalWidth}x{Viewport.LogicalHeight}, font '{Options.FontName}' {Options.FontSize}px",
            includeCallerLocation: false);
        RecordDiagnostic(
            "FONT",
            loadedFonts > 0
                ? $"Loaded {loadedFonts} custom VFS font face(s), {Fonts.CustomFontCount} family alias(es): {string.Join(", ", Fonts.CustomFamilyNames.OrderBy(static n => n, StringComparer.OrdinalIgnoreCase))}"
                : "No custom VFS fonts loaded from 'font/'",
            includeCallerLocation: false);
        RecordDiagnostic(
            "INIT",
            $"Loaded {loadedSprites} resource sprite definition(s) from 'resources/*.csv'",
            includeCallerLocation: false);
        ConsoleBuffer = new VirtualConsoleBuffer(
            Viewport,
            Glyphs,
            Sprites,
            Options.FontName,
            Options.ForeColorRgba,
            Options.BackColorRgba,
            Options.FocusColorRgba,
            Options.MaxLog,
            Graphics);
        ConsoleBuffer.ButtonWrap = Options.ButtonWrap;
        ConsoleBuffer.ExpandTabs = Options.TextDrawingMode == TextDrawingMode.GRAPHICS;
        ConsoleBuffer.AutoButtonDetected = (caption, intValue) => RegisterButtonDescriptor(caption, isInt: true, intValue);
        SystemFlow = new SystemFlowController(this);

        _functionsByName = module.GetEngineFunctionNameMap();
        _eventGroupsByName = module.GetEventGroupMap();
        _functionPlans = new FunctionRuntimePlan?[module.Functions.Length];
    }

    public BytecodeModule Module { get; }
    public IVirtualFileSystem FileSystem { get; }
    public RuntimeOptions Options { get; }
    public IVariableStore? Variables { get; }
    public ICharacterStore? Characters { get; }
    public IAudioBackend Audio { get; }
    public IDisplaySnapshotSink? DisplaySink { get; set; }
    public LogicalViewport Viewport { get; private set; }
    public event Action<DisplayFrameNotification>? FrameReady;
    public event Action? ExecutionResumed;
    public long CurrentFrameSequence => Volatile.Read(ref _frameSequence);

    public VariableStore? FastVariables { get; }
    public CharacterStore? FastCharacters { get; }
    public SystemFlowController SystemFlow { get; }
    public IDynamicEvaluator? DynamicEvaluator { get; set; }
    public ISharpPluginHost? SharpPluginHost { get; set; }
    public IWritableUserStorage? WritableStorage => _writableStorage;
    public WritableSaveDirectory? SaveDirectory => _writableStorage as WritableSaveDirectory;
    public SqliteStore? Sqlite => _sqliteStore;
    internal bool OwnsFileSystem { get; set; }

    internal SqliteStore GetOrCreateSqliteStore() => _sqliteStore ??= new SqliteStore(this);

    public FontRegistry Fonts { get; }
    public GlyphMeasurer Glyphs { get; }
    public SpriteRegistry Sprites { get; }
    public GraphicsManager Graphics { get; }
    public VirtualConsoleBuffer ConsoleBuffer { get; }

    public static EmueraEngine LoadFromDirectory(string gameDirectory, HyperaGameLoadOptions? options = null)
    {
        HyperaGameHost host = HyperaGameHost.LoadFromDirectory(gameDirectory, options);
        host.Engine.OwnsFileSystem = true;
        return host.Engine;
    }

    public static EmueraEngine LoadFromHepArchive(string hepFilePath, HyperaGameLoadOptions? options = null)
    {
        HyperaGameHost host = HyperaGameHost.LoadFromHepArchive(hepFilePath, options);
        host.Engine.OwnsFileSystem = true;
        return host.Engine;
    }

    public static EmueraEngine LoadFromZipArchive(string zipFilePath, HyperaGameLoadOptions? options = null)
    {
        HyperaGameHost host = HyperaGameHost.LoadFromZipArchive(zipFilePath, options);
        host.Engine.OwnsFileSystem = true;
        return host.Engine;
    }

    public static EmueraEngine LoadFromVfs(
        IVirtualFileSystem vfs,
        HyperaGameLoadOptions? options = null,
        BytecodeModule? preloadedModule = null) =>
        HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options, preloadedModule).Engine;

    public EngineStepStatus Status { get; private set; } = EngineStepStatus.Running;
    public InputRequest? PendingInputRequest { get; private set; }
    public Exception? FaultException { get; private set; }
    public IReadOnlyList<CallFrame> CallStack => _callStack;

    public long LastAwaitMilliseconds { get; internal set; }
    public int LastStepInstructionCount { get; private set; }
    public long RedrawFlushSequence { get; private set; }
    public bool RestartRequested { get; private set; }
    public bool IsSkipDisplay { get; internal set; }
    public int CurrentRedrawMode { get; internal set; } = 1;

    internal void SetRedrawMode(int rawMode)
    {
        // Emuera REDRAW flags: bit 0 controls automatic redraw (0=off, 1=on), bit 1 forces an immediate refresh.
        CurrentRedrawMode = (rawMode & 1) != 0 ? 1 : 0;
        if ((rawMode & 2) != 0 || CurrentRedrawMode != 0)
        {
            NotifyRedrawFlush();
            EmitSnapshotInternal(DisplayFrameReason.RedrawFlush);
        }
    }

    internal void NotifyRedrawFlush() => RedrawFlushSequence++;

    internal void AccumulateStepInstructions(int count)
    {
        if (count > 0)
        {
            LastStepInstructionCount += count;
        }
    }

    internal void EmitYieldFrame(long awaitMilliseconds, bool notifyRedrawFlush, DisplayFrameReason reason)
    {
        LastAwaitMilliseconds = awaitMilliseconds;
        Status = EngineStepStatus.Yielded;
        if (notifyRedrawFlush)
        {
            NotifyRedrawFlush();
        }

        EmitSnapshotInternal(reason);
    }
    public uint CurrentForeColorRgba { get; private set; }
    public uint CurrentBackColorRgba { get; private set; }
    public int CurrentFontStyle { get; internal set; }
    public string CurrentFontName { get; internal set; }
    public string CurrentAlignmentName { get; private set; } = "LEFT";

    public bool IsMouseSkip { get; set; }
    public bool IsMessageSkip { get; set; }
    public int MouseX { get; set; }
    public int MouseY { get; set; }
    public string HoveredButtonValue { get; set; } = string.Empty;
    public bool IsWindowActive { get; set; } = true;
    public string TextBoxText { get; set; } = string.Empty;
    public (int X, int Y, int Width)? TextBoxBounds { get; set; }
    public int AnimeTimerIntervalMs { get; set; } = 100;
    public long ElapsedAnimationMs { get; set; }
    public bool BitmapCacheEnabledForNextLine { get; set; }
    public int ForceKanaMode { get; set; }
    public bool SkipLogEnabled { get; set; }
    public bool FlowInputEnabled { get; set; }
    public long FlowInputDefaultInt { get; set; }
    public bool FlowInputCanSkip { get; set; }
    public bool FlowInputForceSkip { get; set; }
    public bool FlowInputStringEnabled { get; set; }
    public string FlowInputDefaultStr { get; set; } = string.Empty;
    public string LastOutputLog { get; private set; } = string.Empty;
    public IReadOnlyDictionary<ConfigCode, object>? ConfigRawValues { get; private set; }

    internal List<CallFrame> InternalCallStack => _callStack;
    internal bool HasActiveFrames => _callStack.Count > 0;
    internal IDynamicEvaluator ActiveDynamicEvaluator => DynamicEvaluator ?? DefaultRuntimeDynamicEvaluator.Instance;

    public void ConfigureSaveDirectory(WritableSaveDirectory saveDirectory) =>
        ConfigureWritableStorage(saveDirectory);

    public void ConfigureWritableStorage(IWritableUserStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _writableStorage = storage;
        Graphics.AttachWritableStorage(storage);
    }

    public void ApplyGameData(GameData gameData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireVariableStore().ApplyGameData(gameData);
    }

    /// <summary>
    /// Starts the standard Era game system flow (<c>BEGIN TITLE</c> or custom initial phase).
    /// </summary>
    public void StartSystemFlow(SystemPhaseKind initialPhase = SystemPhaseKind.Title)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SystemFlow.BeginPhase(initialPhase, isForceBegin: true);
        Status = EngineStepStatus.Running;
    }

    public void PushEntryFrame(FunctionDescriptor entryFunction)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entryFunction);

        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(entryFunction);
        _callStack.Add(AcquireActivationFrame(plan, callerReturnReg: 0, expectsStrReturn: false, discardReturnReg: true));
        Status = EngineStepStatus.Running;
    }

    public EngineStepStatus Step(int maxInstructions = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Status is EngineStepStatus.WaitingInput or EngineStepStatus.Completed or EngineStepStatus.Faulted)
        {
            return Status;
        }

        int budget = maxInstructions > 0 ? maxInstructions : Options.DefaultStepInstructionBudget;
        LastAwaitMilliseconds = 0L;
        LastStepInstructionCount = 0;
        Status = EngineStepStatus.Running;

        int passiveDebugRecoveries = 0;
        while (true)
        {
            try
            {
                EngineStepStatus nextStatus = VmDispatcher.ExecuteStep(this, budget);
                Status = nextStatus;
                if (nextStatus == EngineStepStatus.Completed)
                {
                    FlushPendingLine();
                    NotifyRedrawFlush();
                    EmitSnapshotInternal(DisplayFrameReason.Completed);
                }

                return Status;
            }
            catch (Exception ex) when (passiveDebugRecoveries < 64 && TryRecoverFromPassiveDebugPrintFault(ex))
            {
                passiveDebugRecoveries++;
            }
            catch (Exception ex)
            {
                FaultException = ex;
                Status = EngineStepStatus.Faulted;
                FlushPendingLine();
                RecordDiagnostic("FAULT", $"{ex.GetType().Name}: {ex.Message}", includeCallerLocation: true);
                NotifyRedrawFlush();
                EmitSnapshotInternal(DisplayFrameReason.Faulted);
                return Status;
            }
        }
    }

    private bool TryRecoverFromPassiveDebugPrintFault(Exception ex)
    {
        if (Options.UseDebugCommand || !AlwaysCaptureDebugPrint)
        {
            return false;
        }

        for (int i = _callStack.Count - 1; i >= 0; i--)
        {
            CallFrame guarded = _callStack[i];
            if (guarded.PassiveDebugGuardEndPc >= 0 && guarded.ProgramCounter <= guarded.PassiveDebugGuardEndPc)
            {
                int skipToPc = guarded.PassiveDebugGuardEndPc;
                guarded.PassiveDebugGuardEndPc = -1;
                guarded.ResetActiveStrForm();
                if (i < _callStack.Count - 1)
                {
                    _callStack.RemoveRange(i + 1, _callStack.Count - (i + 1));
                }

                guarded.ProgramCounter = skipToPc;
                RecordDiagnostic(
                    "DEBUGPRINT",
                    $"Skipped faulty DEBUGPRINT* expression in non-debug mode: {ex.GetType().Name}: {ex.Message}",
                    dedupeKey: null,
                    includeCallerLocation: true);
                return true;
            }
        }

        return false;
    }

    public void SubmitInput(InputResponse response)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(response);

        if (Status != EngineStepStatus.WaitingInput || PendingInputRequest is null)
        {
            throw new InvalidOperationException("Engine is not currently awaiting input.");
        }

        if (response.GenerationId != PendingInputRequest.GenerationId)
        {
            return; // Ignore stale out-of-generation input events safely.
        }

        // Capture undo checkpoint ONLY on manual (non-timeout) numeric/string INPUT* prompts
        // (never WAIT / TWAIT / AWAIT, and never timed-out TINPUT auto-advances like BREAK_BUTTON).
        EngineUndoCheckpoint? uncommittedCheckpoint = !response.IsTimeout && ShouldCaptureUndoCheckpoint(PendingInputRequest)
            ? PushUndoCheckpointBeforeInput()
            : null;
        bool prevTimeout = FastVariables?.LastInputWasTimeout ?? false;

        if (FastVariables is not null)
        {
            FastVariables.LastInputWasTimeout = response.IsTimeout;
            ApplyHitTestColorSlots(FastVariables, response.HitTest);
        }

        if (SystemFlow.IsAwaitingSystemInput)
        {
            CommitUndoCheckpoint(uncommittedCheckpoint);
            PendingInputRequest = null;
            _pendingScriptInputMeta = null;
            AdvanceButtonGeneration();
            Status = EngineStepStatus.Running;
            SystemFlow.DeliverSystemInput(response);
            if (Status == EngineStepStatus.Running)
            {
                ExecutionResumed?.Invoke();
            }

            return;
        }

        if (_pendingScriptInputMeta is not null && !TryProcessScriptInput(response, _pendingScriptInputMeta))
        {
            // Invalid input (e.g. non-matching button in BINPUT/ONEBINPUT or empty non-numeric INPUT without default): stay in WaitingInput!
            if (FastVariables is not null)
            {
                FastVariables.LastInputWasTimeout = prevTimeout;
            }

            DiscardUncommittedCheckpoint(uncommittedCheckpoint);
            return;
        }

        CommitUndoCheckpoint(uncommittedCheckpoint);

        bool shouldAdvanceGeneration = _pendingScriptInputMeta?.Kind != InputRequestKind.TimedWait;
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
        if (shouldAdvanceGeneration)
        {
            AdvanceButtonGeneration();
        }

        Status = EngineStepStatus.Running;
        ExecutionResumed?.Invoke();
    }

    public void AppendDisplayOperation(DisplayOperation operation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RecordDisplayOperation(operation);
    }

    private void RecordDisplayOperation(DisplayOperation operation)
    {
        _displayOperations.Add(operation);
        int cap = Math.Max(8192, Options.MaxLog * 4);
        if (_displayOperations.Count >= cap * 2)
        {
            _displayOperations.RemoveRange(0, cap);
        }
    }

    public DisplaySnapshot CaptureSnapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return BuildDisplaySnapshotWithSequence(Interlocked.Increment(ref _frameSequence));
    }

    private DisplaySnapshot BuildDisplaySnapshotWithSequence(long frameSequence) =>
        new(
            frameSequence,
            Viewport,
            CurrentBackColorRgba,
            [.. _displayOperations],
            PendingInputRequest);

    public IReadOnlyList<SourceLocation> GetSourceStackTrace()
    {
        var locations = new List<SourceLocation>(_callStack.Count);
        for (int i = _callStack.Count - 1; i >= 0; i--)
        {
            int pc = Math.Max(0, _callStack[i].ProgramCounter - 1);
            if (Module.SourceMap.TryLookup(pc, out SourceLocation loc))
            {
                locations.Add(loc);
            }
        }

        return locations;
    }

    private string ResolveCurrentSourceFile()
    {
        if (_callStack.Count == 0) return string.Empty;
        int pc = Math.Max(0, _callStack[^1].ProgramCounter - 1);
        return Module.SourceMap.TryLookup(pc, out SourceLocation loc) ? loc.DisplayName : string.Empty;
    }

    private long ResolveCurrentSourceLine()
    {
        if (_callStack.Count == 0) return 0L;
        int pc = Math.Max(0, _callStack[^1].ProgramCounter - 1);
        return Module.SourceMap.TryLookup(pc, out SourceLocation loc) ? loc.LineNo : 0L;
    }

    internal void EmitSnapshotInternal(DisplayFrameReason reason = DisplayFrameReason.Manual)
    {
        long frameSeq = Interlocked.Increment(ref _frameSequence);
        IDisplaySnapshotSink? sink = DisplaySink;
        Action<DisplayFrameNotification>? frameReady = FrameReady;
        if (sink is null && frameReady is null)
        {
            return;
        }

        var notification = new DisplayFrameNotification(
            FrameSequence: frameSeq,
            FlushSequence: RedrawFlushSequence,
            Reason: reason,
            EngineStatus: Status,
            RedrawMode: CurrentRedrawMode,
            AwaitMilliseconds: LastAwaitMilliseconds,
            PendingInput: PendingInputRequest);

        if (sink is not null)
        {
            if (sink.RequiresSnapshotMaterialization)
            {
                DisplaySnapshot snapshot = BuildDisplaySnapshotWithSequence(frameSeq);
                sink.OnDisplaySnapshot(snapshot);
            }

            sink.OnFrameReady(notification);
        }

        frameReady?.Invoke(notification);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearUndoHistory();
        _sqliteStore?.Dispose();
        _sqliteStore = null;
        Graphics.Dispose();
        Sprites.Dispose();
        Fonts.Dispose();
        Audio.Dispose();
        if (OwnsFileSystem)
        {
            FileSystem.Dispose();
        }
    }
}
