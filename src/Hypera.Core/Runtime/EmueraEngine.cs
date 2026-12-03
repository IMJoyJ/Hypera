using System.Globalization;
using System.Reflection;
using System.Text;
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

    // -------------------------------------------------------------------------
    // Internal Call, Event & Stack Unwinding Machinery
    // -------------------------------------------------------------------------

    internal VariableStore RequireVariableStore() =>
        FastVariables ?? throw new InvalidOperationException("Operation requires a concrete Hypera VariableStore.");

    internal IVariableStore RequireVariablesInterface() =>
        Variables ?? throw new InvalidOperationException("No IVariableStore is attached to this EmueraEngine.");

    internal ICharacterStore RequireCharactersInterface() =>
        Characters ?? throw new InvalidOperationException("No ICharacterStore is attached to this EmueraEngine.");

    internal bool FunctionExists(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (_functionsByName.ContainsKey(name.Trim()) || _eventGroupsByName.ContainsKey(name.Trim()));

    internal bool IsInsideMethodFunction()
    {
        for (int i = _callStack.Count - 1; i >= 0; i--)
        {
            if (_callStack[i].IsMethodFunction)
            {
                return true;
            }
        }

        return false;
    }

    internal void UnwindAllFramesForBegin()
    {
        _callStack.Clear();
        _eventStack.Clear();
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
        if (Status == EngineStepStatus.WaitingInput)
        {
            Status = EngineStepStatus.Running;
        }
    }

    internal void ClearEventStack() => _eventStack.Clear();

    internal void HaltFromSystemQuit(bool restartRequested)
    {
        RestartRequested = restartRequested;
        UnwindAllFramesForBegin();
        Status = EngineStepStatus.Completed;
    }

    internal SuspendedSystemSnapshot CaptureSuspendedSystemSnapshot(SystemFlowState flowState, SystemPhaseKind currentPhase)
    {
        var savedFrames = new List<CallFrame>(_callStack.Count);
        for (int i = 0; i < _callStack.Count; i++)
        {
            savedFrames.Add(_callStack[i].CloneSnapshot());
        }

        return new SuspendedSystemSnapshot(flowState, currentPhase, savedFrames, [.. _eventStack]);
    }

    internal void RestoreSuspendedSystemSnapshot(SuspendedSystemSnapshot snapshot)
    {
        _callStack.Clear();
        _callStack.AddRange(snapshot.SavedCallStack);
        _eventStack.Clear();
        _eventStack.AddRange(snapshot.SavedEventStack);
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
    }

    internal bool TryPushNamedFunction(string functionName)
    {
        if (!_functionsByName.TryGetValue(functionName, out int fnId))
        {
            return false;
        }

        FunctionDescriptor desc = Module.Functions[fnId];
        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(desc);
        ResetFunctionArgStatics(plan);
        _callStack.Add(AcquireActivationFrame(plan, 0, expectsStrReturn: false, discardReturnReg: true));
        return true;
    }

    internal bool TryPushEventGroup(string eventName)
    {
        if (!_eventGroupsByName.TryGetValue(eventName, out EventFunctionGroup? grp) || grp.OrderedHandlers.IsEmpty)
        {
            return false;
        }

        var cursor = new EventDispatchCursor(eventName, grp.OrderedHandlers, _callStack.Count);
        if (!cursor.TryAdvance(0L, isFirstAdvance: true, out EventHandlerEntry first))
        {
            return false;
        }

        _eventStack.Add(cursor);
        PushEventHandlerFrame(first);
        return true;
    }

    internal void InvokeScriptCallEvent(string eventName, bool isJump = false)
    {
        if (_eventGroupsByName.ContainsKey(eventName))
        {
            if (_callStack.Count > 0)
            {
                _callStack[^1].ActiveCatchTargetPc = null;
                if (isJump)
                {
                    CallFrame popped = _callStack[^1];
                    _callStack.RemoveAt(_callStack.Count - 1);
                    ReturnFrameToPool(popped);
                }
            }

            TryPushEventGroup(eventName);
            return;
        }

        if (_functionsByName.ContainsKey(eventName))
        {
            throw new InvalidOperationException($"CALLEVENT cannot target non-event function '@{eventName}'.");
        }
    }

    internal void InvokeStaticCall(CallFrame caller, Instruction insn, bool isTry, bool isJump)
    {
        int fnId = insn.Immediate;
        if ((uint)fnId >= (uint)Module.Functions.Length)
        {
            HandleMissingCallTarget(caller, $"#<invalid:{fnId}>", isTry);
            return;
        }

        FunctionDescriptor target = Module.Functions[fnId];
        InvokeResolvedTarget(caller, insn, target, isJump);
    }

    internal void InvokeDynamicCall(CallFrame caller, Instruction insn, bool isJump)
    {
        ushort nameStrReg = (ushort)(insn.Immediate & 0xFFFF);
        bool isTry = (insn.Immediate & (1 << 16)) != 0;
        bool isMethodCall = (insn.Aux & BytecodeAbi.CallIsMethodBit) != 0;

        string rawName = nameStrReg < caller.StrRegisters.Length ? caller.StrRegisters[nameStrReg] : string.Empty;
        string targetName = rawName.Length > 0 && (char.IsWhiteSpace(rawName[0]) || char.IsWhiteSpace(rawName[^1]))
            ? rawName.Trim()
            : rawName;
        if (targetName.Length > 0 && targetName[0] == '@')
        {
            targetName = targetName[1..];
        }

        // Fast path: check normal functions FIRST (99.9%+ of CALLFORM/TRYCALLFORM calls),
        // only touching _eventGroupsByName if not found in _functionsByName.
        if (_functionsByName.TryGetValue(targetName, out int fnId))
        {
            FunctionDescriptor target = Module.Functions[fnId];
            if (target.IsMethodFunction != isMethodCall)
            {
                if (isTry)
                {
                    HandleMissingCallTarget(caller, targetName, isTry: true);
                    return;
                }

                throw new InvalidOperationException($"Function kind mismatch calling '@{targetName}'.");
            }

            caller.ActiveCatchTargetPc = null;
            InvokeResolvedTarget(caller, insn, target, isJump);
            return;
        }

        if (_eventGroupsByName.ContainsKey(targetName))
        {
            if (!Module.CompilerOptions.CompatiCallEvent)
            {
                if (isTry)
                {
                    HandleMissingCallTarget(caller, targetName, isTry: true);
                    return;
                }

                throw new InvalidOperationException($"Cannot CALL event function '@{targetName}' unless CompatiCallEvent is enabled.");
            }

            if (!isMethodCall)
            {
                caller.ActiveCatchTargetPc = null;
                if (isJump)
                {
                    CallFrame popped = _callStack[^1];
                    _callStack.RemoveAt(_callStack.Count - 1);
                    ReturnFrameToPool(popped);
                }

                TryPushEventGroup(targetName);
                return;
            }
        }

        HandleMissingCallTarget(caller, targetName, isTry);
    }

    private void HandleMissingCallTarget(CallFrame caller, string targetName, bool isTry)
    {
        if (!isTry)
        {
            throw new KeyNotFoundException($"Target function '@{targetName}' was not found.");
        }

        if (caller.ActiveCatchTargetPc is int catchPc)
        {
            caller.ProgramCounter = catchPc;
            caller.ActiveCatchTargetPc = null;
        }
    }

    private void InvokeResolvedTarget(CallFrame caller, Instruction insn, FunctionDescriptor target, bool isJump)
    {
        caller.ActiveCatchTargetPc = null;
        bool expectsStr = (insn.Aux & BytecodeAbi.CallExpectsStringReturnBit) != 0;
        ushort returnReg = isJump ? caller.CallerReturnRegister : insn.A;
        bool discardRegWrite = isJump ? caller.DiscardCallerRegisterWrite : false;

        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(target);
        CallFrame callee = AcquireActivationFrame(plan, returnReg, expectsStr, discardRegWrite);
        BindCallArguments(caller, callee, plan, insn);

        if (isJump)
        {
            _callStack[^1] = callee;
            ReturnFrameToPool(caller);
        }
        else
        {
            _callStack.Add(callee);
        }
    }

    private enum ParamBindKind : byte
    {
        ByRef = 0,
        FrameLocalInt = 1,
        FrameLocalIntSub = 2,
        FrameLocalStr = 3,
        FrameLocalStrSub = 4,
        GlobalInt0D = 5,
        GlobalInt1D = 6,
        GlobalInt2D = 7,
        GlobalInt3D = 8,
        GlobalStr0D = 9,
        GlobalStr1D = 10,
        GlobalStr2D = 11,
        GlobalStr3D = 12,
    }

    private readonly record struct CompiledParamBinding(
        ParamBindKind Kind,
        int TargetIndex,
        long Sub0,
        long Sub1,
        long Sub2,
        byte SubRank,
        bool HasDefaultValue,
        long DefaultIntValue,
        string DefaultStrValue);

    private sealed class FunctionRuntimePlan
    {
        private const int MaxOverflowPool = 3;

        public required FunctionDescriptor Descriptor { get; init; }
        public required int IntRegCount { get; init; }
        public required int StrRegCount { get; init; }
        public required int FrameLocalCount { get; init; }
        public required VariableSlotDescriptor[] DynamicLocals { get; init; }
        public required VariableSlotDescriptor[] RefLocals { get; init; }
        public required CompiledParamBinding[] ParamBindings { get; init; }
        public int ArgSlotId;
        public int ArgsSlotId;
        public int ArgfSlotId;
        public long ResolvedDynamicSlotVersion;

        // Fast 1-slot inline pool + small overflow array for recursion (up to 4 pooled frames per function).
        private CallFrame? _pooled0;
        private CallFrame?[]? _overflow;
        private int _overflowCount;

        public CallFrame? TryPopPooled()
        {
            CallFrame? f = _pooled0;
            if (f is not null)
            {
                _pooled0 = null;
                return f;
            }

            if (_overflowCount > 0)
            {
                int idx = --_overflowCount;
                f = _overflow![idx];
                _overflow[idx] = null;
                return f;
            }

            return null;
        }

        public void ReturnPooled(CallFrame frame)
        {
            if (_pooled0 is null)
            {
                _pooled0 = frame;
                return;
            }

            _overflow ??= new CallFrame?[MaxOverflowPool];
            if (_overflowCount < MaxOverflowPool)
            {
                _overflow[_overflowCount++] = frame;
            }
        }
    }

    private FunctionRuntimePlan GetOrCreateFunctionPlan(FunctionDescriptor desc)
    {
        int fnId = desc.FunctionId;
        if ((uint)fnId < (uint)_functionPlans.Length)
        {
            FunctionRuntimePlan? existing = _functionPlans[fnId];
            if (existing is not null)
            {
                if (FastVariables is not null && existing.ResolvedDynamicSlotVersion != FastVariables.DynamicSlotVersion)
                {
                    RefreshPlanArgSlots(existing);
                }

                return existing;
            }
        }

        int frameLocalCount = 0;
        int dynCount = 0;
        int refCount = 0;
        for (int i = 0; i < desc.LocalVariables.Length; i++)
        {
            VariableScopeKind scope = desc.LocalVariables[i].Scope;
            if (scope == VariableScopeKind.FunctionDynamic)
            {
                frameLocalCount = Math.Max(frameLocalCount, desc.LocalVariables[i].SlotId + 1);
                dynCount++;
            }
            else if (scope == VariableScopeKind.Reference)
            {
                frameLocalCount = Math.Max(frameLocalCount, desc.LocalVariables[i].SlotId + 1);
                refCount++;
            }
        }

        VariableSlotDescriptor[] dynLocals = dynCount > 0 ? new VariableSlotDescriptor[dynCount] : [];
        VariableSlotDescriptor[] refLocals = refCount > 0 ? new VariableSlotDescriptor[refCount] : [];
        int dIdx = 0;
        int rIdx = 0;
        for (int i = 0; i < desc.LocalVariables.Length; i++)
        {
            VariableSlotDescriptor lv = desc.LocalVariables[i];
            if (lv.Scope == VariableScopeKind.FunctionDynamic)
            {
                dynLocals[dIdx++] = lv;
            }
            else if (lv.Scope == VariableScopeKind.Reference)
            {
                refLocals[rIdx++] = lv;
            }
        }

        StringComparison varCmp = Module.CompilerOptions.IgnoreCase
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        CompiledParamBinding[] paramBindings = desc.Parameters.Length > 0
            ? new CompiledParamBinding[desc.Parameters.Length]
            : [];
        for (int i = 0; i < desc.Parameters.Length; i++)
        {
            FunctionParameterDescriptor p = desc.Parameters[i];
            if (p.IsByRef)
            {
                paramBindings[i] = new CompiledParamBinding(ParamBindKind.ByRef, p.RegisterOrSlotIndex, 0L, 0L, 0L, 0, false, 0L, string.Empty);
                continue;
            }

            int colon = p.Name.IndexOf(':');
            string baseName = colon > 0 ? p.Name[..colon] : p.Name;
            byte subRank = 0;
            long sub0 = 0L;
            long sub1 = 0L;
            long sub2 = 0L;
            if (colon > 0)
            {
                ParseParamSubscripts(p.Name.AsSpan(colon + 1), out subRank, out sub0, out sub1, out sub2);
            }

            bool isFrameLocal = false;
            bool isFrameLocalRank1 = false;
            for (int k = 0; k < dynLocals.Length; k++)
            {
                if (dynLocals[k].SlotId == p.RegisterOrSlotIndex &&
                    dynLocals[k].ValueKind == p.ValueKind &&
                    string.Equals(dynLocals[k].Name, baseName, varCmp))
                {
                    isFrameLocal = true;
                    isFrameLocalRank1 = dynLocals[k].Dimensions.Length <= 1;
                    break;
                }
            }

            bool isNumeric = p.ValueKind != VariableValueKind.Str;
            bool useZeroFlatFastPath = subRank == 0 || (subRank == 1 && sub0 == 0L && isFrameLocalRank1);
            ParamBindKind kind = (isNumeric, isFrameLocal, subRank) switch
            {
                (true, true, _) when useZeroFlatFastPath => ParamBindKind.FrameLocalInt,
                (true, true, _) => ParamBindKind.FrameLocalIntSub,
                (false, true, _) when useZeroFlatFastPath => ParamBindKind.FrameLocalStr,
                (false, true, _) => ParamBindKind.FrameLocalStrSub,
                (true, false, 0) => ParamBindKind.GlobalInt0D,
                (true, false, 1) => ParamBindKind.GlobalInt1D,
                (true, false, 2) => ParamBindKind.GlobalInt2D,
                (true, false, _) => ParamBindKind.GlobalInt3D,
                (false, false, 0) => ParamBindKind.GlobalStr0D,
                (false, false, 1) => ParamBindKind.GlobalStr1D,
                (false, false, 2) => ParamBindKind.GlobalStr2D,
                (false, false, _) => ParamBindKind.GlobalStr3D,
            };

            paramBindings[i] = new CompiledParamBinding(
                kind,
                p.RegisterOrSlotIndex,
                sub0,
                sub1,
                sub2,
                subRank,
                p.HasDefaultValue,
                p.DefaultIntValue,
                p.DefaultStrValue ?? string.Empty);
        }

        var plan = new FunctionRuntimePlan
        {
            Descriptor = desc,
            IntRegCount = Math.Max((int)desc.IntRegisterCount, 1),
            StrRegCount = Math.Max((int)desc.StrRegisterCount, 1),
            FrameLocalCount = frameLocalCount,
            DynamicLocals = dynLocals,
            RefLocals = refLocals,
            ParamBindings = paramBindings,
            ArgSlotId = -1,
            ArgsSlotId = -1,
            ArgfSlotId = -1,
            ResolvedDynamicSlotVersion = -1,
        };

        RefreshPlanArgSlots(plan);

        if ((uint)fnId < (uint)_functionPlans.Length)
        {
            _functionPlans[fnId] = plan;
        }

        return plan;
    }

    private void RefreshPlanArgSlots(FunctionRuntimePlan plan)
    {
        if (FastVariables is null)
        {
            plan.ArgSlotId = -1;
            plan.ArgsSlotId = -1;
            plan.ArgfSlotId = -1;
            plan.ResolvedDynamicSlotVersion = 0;
            return;
        }

        string name = plan.Descriptor.Name;
        plan.ArgSlotId = FastVariables.TryResolveExistingSlot($"ARG@{name}", out int argId) ? argId : -1;
        plan.ArgsSlotId = FastVariables.TryResolveExistingSlot($"ARGS@{name}", out int argsId) ? argsId : -1;
        plan.ArgfSlotId = Module.CompilerOptions.SkiaRealNumericProfile
            && FastVariables.TryResolveExistingSlot($"ARGF@{name}", out int argfId)
            ? argfId
            : -1;
        plan.ResolvedDynamicSlotVersion = FastVariables.DynamicSlotVersion;
    }

    private static CallFrame AcquireActivationFrame(
        FunctionRuntimePlan plan,
        ushort callerReturnReg,
        bool expectsStrReturn,
        bool discardReturnReg)
    {
        FunctionDescriptor desc = plan.Descriptor;
        CallFrame? pooled = plan.TryPopPooled();
        if (pooled is not null)
        {
            pooled.ResetForReuse(desc.EntryPc, callerReturnReg, expectsStrReturn, discardReturnReg);
            return pooled;
        }

        FrameLocalStorage[] localSlots = plan.FrameLocalCount > 0 ? new FrameLocalStorage[plan.FrameLocalCount] : [];
        for (int i = 0; i < plan.DynamicLocals.Length; i++)
        {
            VariableSlotDescriptor lv = plan.DynamicLocals[i];
            localSlots[lv.SlotId] = FrameLocalStorage.CreateDynamic(lv.SlotId, lv);
        }

        for (int i = 0; i < plan.RefLocals.Length; i++)
        {
            VariableSlotDescriptor lv = plan.RefLocals[i];
            localSlots[lv.SlotId] = FrameLocalStorage.CreateUnboundRef(lv.SlotId, lv.Name, lv.ValueKind, Math.Max(1, lv.Dimensions.Length));
        }

        return new CallFrame(
            desc.FunctionId,
            desc.Name,
            desc.EntryPc,
            plan.IntRegCount,
            plan.StrRegCount,
            callerReturnReg,
            expectsStrReturn)
        {
            IsMethodFunction = desc.IsMethodFunction,
            DiscardCallerRegisterWrite = discardReturnReg,
            LocalSlots = localSlots,
        };
    }

    private void ReturnFrameToPool(CallFrame frame)
    {
        int fnId = frame.FunctionId;
        if ((uint)fnId < (uint)_functionPlans.Length && _functionPlans[fnId] is { } plan)
        {
            plan.ReturnPooled(frame);
        }
    }

    private void BindCallArguments(CallFrame caller, CallFrame callee, FunctionRuntimePlan plan, Instruction insn)
    {
        FunctionDescriptor target = plan.Descriptor;
        // Clear ARG@FUNC / ARGS@FUNC before binding arguments (O(1) pre-resolved slot IDs, zero string allocations!)
        ResetFunctionArgStatics(plan);

        int passedCount = insn.D;
        ushort intBase = insn.B;
        ushort strBase = insn.C;
        ushort aux = insn.Aux;

        CallArgTag GetArgTag(int idx)
        {
            if ((uint)idx >= (uint)passedCount)
            {
                return CallArgTag.Omitted;
            }

            if (passedCount <= BytecodeAbi.MaxInlineUserCallArgs)
            {
                return BytecodeAbi.UnpackUserCallArgTag(aux, idx);
            }

            int tagReg = intBase + passedCount + idx;
            return tagReg < caller.IntRegisters.Length ? (CallArgTag)caller.IntRegisters[tagReg] : CallArgTag.Omitted;
        }

        // Bind declared formal parameters via pre-compiled binding descriptors
        CompiledParamBinding[] bindings = plan.ParamBindings;
        for (int i = 0; i < bindings.Length; i++)
        {
            CompiledParamBinding b = bindings[i];
            CallArgTag tag = GetArgTag(i);

            switch (b.Kind)
            {
                case ParamBindKind.ByRef:
                {
                    if (tag != CallArgTag.ByRef)
                    {
                        throw new InvalidOperationException($"Missing by-reference argument #{i + 1} for '@{target.Name}'.");
                    }

                    var (slotId, origin, fixedIdx0) = BytecodeAbi.UnpackByRefTarget(caller.IntRegisters[intBase + i]);
                    FrameLocalStorage dstRef = callee.LocalSlots[b.TargetIndex];
                    if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
                    {
                        dstRef.CopyBindingFrom(caller.LocalSlots[slotId]);
                    }
                    else
                    {
                        VmDispatcher.BindRefToGlobalOrCharaSlot(this, dstRef, slotId, fixedIdx0);
                    }

                    break;
                }

                case ParamBindKind.FrameLocalInt:
                {
                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    callee.LocalSlots[b.TargetIndex].IntArray![0] = val;
                    break;
                }

                case ParamBindKind.FrameLocalIntSub:
                {
                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FrameLocalStorage loc = callee.LocalSlots[b.TargetIndex];
                    loc.IntArray![ComputeFrameLocalParamFlatIndex(loc, b)] = val;
                    break;
                }

                case ParamBindKind.GlobalInt0D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt0D(b.TargetIndex, val);
                    break;
                }

                case ParamBindKind.GlobalInt1D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt1D(b.TargetIndex, b.Sub0, val);
                    break;
                }

                case ParamBindKind.GlobalInt2D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt2D(b.TargetIndex, b.Sub0, b.Sub1, val);
                    break;
                }

                case ParamBindKind.GlobalInt3D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt3D(b.TargetIndex, b.Sub0, b.Sub1, b.Sub2, val);
                    break;
                }

                case ParamBindKind.FrameLocalStr:
                {
                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    callee.LocalSlots[b.TargetIndex].StrArray![0] = val;
                    break;
                }

                case ParamBindKind.FrameLocalStrSub:
                {
                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FrameLocalStorage loc = callee.LocalSlots[b.TargetIndex];
                    loc.StrArray![ComputeFrameLocalParamFlatIndex(loc, b)] = val;
                    break;
                }

                case ParamBindKind.GlobalStr0D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr0D(b.TargetIndex, val);
                    break;
                }

                case ParamBindKind.GlobalStr1D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr1D(b.TargetIndex, b.Sub0, val);
                    break;
                }

                case ParamBindKind.GlobalStr2D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr2D(b.TargetIndex, b.Sub0, b.Sub1, val);
                    break;
                }

                case ParamBindKind.GlobalStr3D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr3D(b.TargetIndex, b.Sub0, b.Sub1, b.Sub2, val);
                    break;
                }
            }
        }

        // Also mirror positional non-declared arguments into ARG@FUNC / ARGS@FUNC without forcing dense allocation
        if (bindings.Length == 0 && passedCount > 0 && FastVariables is not null)
        {
            for (int i = 0; i < passedCount; i++)
            {
                CallArgTag tag = GetArgTag(i);
                if (tag == CallArgTag.Int)
                {
                    int argSlot = plan.ArgSlotId;
                    if (argSlot < 0 && FastVariables.TryResolveSlot($"ARG@{target.Name}", out int resolvedArg))
                    {
                        argSlot = resolvedArg;
                        plan.ArgSlotId = resolvedArg;
                        plan.ResolvedDynamicSlotVersion = FastVariables.DynamicSlotVersion;
                    }

                    if (argSlot >= 0 && (uint)i < (uint)FastVariables.GetSlotDimension0(argSlot))
                    {
                        FastVariables.SetInt1D(argSlot, i, caller.IntRegisters[intBase + i]);
                    }
                }
                else if (tag == CallArgTag.Str)
                {
                    int argsSlot = plan.ArgsSlotId;
                    if (argsSlot < 0 && FastVariables.TryResolveSlot($"ARGS@{target.Name}", out int resolvedArgs))
                    {
                        argsSlot = resolvedArgs;
                        plan.ArgsSlotId = resolvedArgs;
                        plan.ResolvedDynamicSlotVersion = FastVariables.DynamicSlotVersion;
                    }

                    if (argsSlot >= 0 && (uint)i < (uint)FastVariables.GetSlotDimension0(argsSlot))
                    {
                        FastVariables.SetStr1D(argsSlot, i, caller.StrRegisters[strBase + i] ?? string.Empty);
                    }
                }
            }
        }
    }

    private static void ParseParamSubscripts(ReadOnlySpan<char> subTail, out byte subRank, out long sub0, out long sub1, out long sub2)
    {
        sub0 = 0L;
        sub1 = 0L;
        sub2 = 0L;

        int c1 = subTail.IndexOf(':');
        if (c1 < 0)
        {
            subRank = 1;
            sub0 = long.Parse(subTail, CultureInfo.InvariantCulture);
            return;
        }

        sub0 = long.Parse(subTail[..c1], CultureInfo.InvariantCulture);
        ReadOnlySpan<char> rest1 = subTail[(c1 + 1)..];
        int c2 = rest1.IndexOf(':');
        if (c2 < 0)
        {
            subRank = 2;
            sub1 = long.Parse(rest1, CultureInfo.InvariantCulture);
            return;
        }

        subRank = 3;
        sub1 = long.Parse(rest1[..c2], CultureInfo.InvariantCulture);
        sub2 = long.Parse(rest1[(c2 + 1)..], CultureInfo.InvariantCulture);
    }

    private static int ComputeFrameLocalParamFlatIndex(FrameLocalStorage loc, CompiledParamBinding b) =>
        b.SubRank switch
        {
            1 => loc.ComputeFlatIndex1D(b.Sub0),
            2 => loc.ComputeFlatIndex2D(b.Sub0, b.Sub1),
            3 => loc.ComputeFlatIndex3D(b.Sub0, b.Sub1, b.Sub2),
            _ => loc.ComputeFlatIndex0D(),
        };

    private void ResetFunctionArgStatics(FunctionRuntimePlan plan)
    {
        if (FastVariables is null)
        {
            return;
        }

        if (plan.ArgSlotId >= 0)
        {
            FastVariables.ClearSlot(plan.ArgSlotId);
        }

        if (plan.ArgsSlotId >= 0)
        {
            FastVariables.ClearSlot(plan.ArgsSlotId);
        }

        if (plan.ArgfSlotId >= 0)
        {
            FastVariables.ClearSlot(plan.ArgfSlotId);
        }
    }

    private bool HasRegisteredName(string varName) =>
        FastVariables is not null && FastVariables.TryResolveExistingSlot(varName, out _);

    internal void CompleteCurrentFrameVoid()
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool isMethod = finished.IsMethodFunction;
        ReturnFrameToPool(finished);

        if (!isMethod && FastVariables is not null)
        {
            FastVariables.Result = 0L;
        }

        AdvanceEventStackIfMatchingDepth(0L);
    }

    internal void CompleteCurrentFrameInt(long returnValue, bool syncResultArray)
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool discardRegWrite = finished.DiscardCallerRegisterWrite;
        bool expectsStr = finished.ExpectsStringReturn;
        ushort callerRetReg = finished.CallerReturnRegister;
        ReturnFrameToPool(finished);

        if (syncResultArray && FastVariables is not null)
        {
            FastVariables.Result = returnValue;
        }

        if (_callStack.Count > 0 && !discardRegWrite && !expectsStr)
        {
            CallFrame caller = _callStack[^1];
            if (callerRetReg < caller.IntRegisters.Length)
            {
                caller.IntRegisters[callerRetReg] = returnValue;
            }
        }

        AdvanceEventStackIfMatchingDepth(returnValue);
    }

    internal void CompleteCurrentFrameStr(string returnValue, bool syncResultsArray)
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool discardRegWrite = finished.DiscardCallerRegisterWrite;
        bool expectsStr = finished.ExpectsStringReturn;
        ushort callerRetReg = finished.CallerReturnRegister;
        ReturnFrameToPool(finished);

        if (syncResultsArray && FastVariables is not null)
        {
            FastVariables.Results = returnValue;
        }

        if (_callStack.Count > 0 && !discardRegWrite && expectsStr)
        {
            CallFrame caller = _callStack[^1];
            if (callerRetReg < caller.StrRegisters.Length)
            {
                caller.StrRegisters[callerRetReg] = returnValue;
            }
        }

        AdvanceEventStackIfMatchingDepth(0L);
    }

    private void AdvanceEventStackIfMatchingDepth(long lastResult)
    {
        while (_eventStack.Count > 0 && _eventStack[^1].CallerStackDepth == _callStack.Count)
        {
            EventDispatchCursor cursor = _eventStack[^1];
            if (cursor.TryAdvance(lastResult, isFirstAdvance: false, out EventHandlerEntry nextHandler))
            {
                PushEventHandlerFrame(nextHandler);
                return;
            }

            _eventStack.RemoveAt(_eventStack.Count - 1);
        }
    }

    private void PushEventHandlerFrame(EventHandlerEntry entry)
    {
        FunctionDescriptor desc = Module.Functions[entry.FunctionId];
        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(desc);
        ResetFunctionArgStatics(plan);
        _callStack.Add(AcquireActivationFrame(plan, 0, expectsStrReturn: false, discardReturnReg: true));
    }

    internal bool TryAdvanceEventsOrSystemFlow()
    {
        if (_eventStack.Count > 0)
        {
            AdvanceEventStackIfMatchingDepth(FastVariables?.Result ?? 0L);
            if (_callStack.Count > 0)
            {
                return true;
            }
        }

        if (SystemFlow.IsActive)
        {
            return SystemFlow.AdvanceWhenCallStackEmpty();
        }

        return false;
    }

    internal void InvokeSharpPlugin(CallFrame caller, Instruction insn)
    {
        string methodName = (uint)insn.Immediate < (uint)Module.StringConstants.Length
            ? Module.StringConstants[insn.Immediate]
            : caller.StrRegisters[insn.A];

        if (SharpPluginHost is null)
        {
            throw new NotSupportedException($"No external CALLSHARP plugin host registered for method '{methodName}'.");
        }

        var w = new VmBuiltinExecutor.CallWindow(this, caller, insn);
        var args = new SharpPluginArgument[w.Count];
        for (int i = 0; i < w.Count; i++)
        {
            CallArgTag tag = w.GetTag(i);
            args[i] = tag == CallArgTag.Str
                ? new SharpPluginArgument(IsString: true, IntValue: 0L, StrValue: w.GetStr(i))
                : new SharpPluginArgument(IsString: false, IntValue: w.GetInt(i), StrValue: string.Empty);
        }

        SharpPluginHost.Invoke(methodName, args);
    }

    // -------------------------------------------------------------------------
    // Input Suspension & Validation (INPUT / ONEINPUT / TINPUT / BINPUT / INPUTMOUSEKEY)
    // -------------------------------------------------------------------------

    internal bool BeginScriptWaitInputFromInsn(CallFrame frame, Instruction insn)
    {
        var kind = (InputRequestKind)(insn.Aux & 0xFF);
        var flags = (WaitInputFlags)(insn.Aux & 0xFF00);
        if (IsSkipDisplay && kind == InputRequestKind.AnyKey && (flags & WaitInputFlags.CanSkipWithMessageSkip) != 0)
        {
            return false;
        }

        bool hasDef = (flags & WaitInputFlags.HasDefault) != 0;
        bool hasTimeout = (flags & WaitInputFlags.HasTimeout) != 0;
        bool hasTimeoutMsg = (flags & WaitInputFlags.HasTimeoutMessage) != 0;

        long defInt = hasDef && kind is InputRequestKind.IntValue or InputRequestKind.OneInt && insn.B < frame.IntRegisters.Length
            ? frame.IntRegisters[insn.B]
            : 0L;
        string defStr = hasDef && kind is InputRequestKind.StringValue or InputRequestKind.OneString && insn.B < frame.StrRegisters.Length
            ? frame.StrRegisters[insn.B]
            : string.Empty;
        long? timeoutMs = hasTimeout
            ? (insn.C < frame.IntRegisters.Length && frame.IntRegisters[insn.C] > 0 ? frame.IntRegisters[insn.C] : insn.Immediate > 0 ? insn.Immediate : null)
            : null;
        string? timeoutMsg = hasTimeoutMsg && insn.D < frame.StrRegisters.Length ? frame.StrRegisters[insn.D] : null;
        int? targetReg = insn.A < frame.IntRegisters.Length || insn.A < frame.StrRegisters.Length ? insn.A : null;

        return IssueScriptInput(kind, flags, hasDef, defInt, defStr, timeoutMs, timeoutMsg, targetReg);
    }

    internal bool IssueAnyKeyWait(bool canSkipWithMessageSkip = true, bool flushPendingLine = true) =>
        IssueScriptInput(
            InputRequestKind.AnyKey,
            canSkipWithMessageSkip ? WaitInputFlags.CanSkipWithMessageSkip : WaitInputFlags.None,
            flushPendingLine: flushPendingLine);

    internal bool IssueTimedWait(long durationMs, bool forceNoSkip)
    {
        if (IsSkipDisplay && !forceNoSkip)
        {
            return false;
        }

        WaitInputFlags flags = WaitInputFlags.HasTimeout |
                               (forceNoSkip ? WaitInputFlags.None : WaitInputFlags.CanSkipWithMessageSkip);
        return IssueScriptInput(InputRequestKind.TimedWait, flags, timeoutMs: Math.Max(0L, durationMs));
    }

    internal void IssueSystemInputRequest(InputRequestKind kind)
    {
        // Match EmueraConsole.callEmueraProgram: PrintFlush(false) commits any non-empty pending line before pausing.
        FlushPendingLine();
        _inputGeneration++;
        _pendingScriptInputMeta = null;
        PendingInputRequest = new InputRequest(
            _inputGeneration,
            kind,
            AllowMouseHitTest: Options.UseMouse,
            ActiveButtons: SnapshotActiveButtonsForGeneration());
        Status = EngineStepStatus.WaitingInput;
        NotifyRedrawFlush();
        EmitSnapshotInternal(DisplayFrameReason.WaitingInput);
    }

    internal bool IssueScriptInput(
        InputRequestKind kind,
        WaitInputFlags flags,
        bool hasDef = false,
        long defInt = 0L,
        string defStr = "",
        long? timeoutMs = null,
        string? timeoutMsg = null,
        int? targetReg = null,
        bool displayTime = false,
        bool flushPendingLine = true,
        bool noFocus = false,
        bool mouseExtended = false,
        bool skipWithDefault = false)
    {
        SystemFlow.NotifyWaitOccurredInScript();

        // Match EmueraConsole.callEmueraProgram: PrintFlush(false) commits any non-empty pending line
        // whenever execution pauses for WAIT / TWAIT / INPUT* / BINPUT* / ONEINPUT* / TINPUT* / INPUTMOUSEKEY
        // (except PRINT*N / NoNewLineWait, which explicitly holds the pending line open across the wait).
        if (flushPendingLine)
        {
            FlushPendingLine();
        }

        // EM+EE skip-with-default fast path (TINPUT* arg 6 / INPUT*, ONEINPUT*, BINPUT* arg 3).
        // Must run BEFORE SnapshotActiveButtonsForGeneration, BINPUT scanning, countdown rendering,
        // generation increment, or PendingInputRequest allocation.
        if (skipWithDefault &&
            (IsSkipDisplay || IsMessageSkip || IsMouseSkip) &&
            kind is InputRequestKind.IntValue or InputRequestKind.OneInt or InputRequestKind.StringValue or InputRequestKind.OneString)
        {
            ApplySkipDefaultScriptInput(kind, defInt, defStr, mouseExtended, targetReg);
            return false;
        }

        IReadOnlyList<ButtonDescriptor> activeButtons = SnapshotActiveButtonsForGeneration();

        // BINPUT / BINPUTS / ONEBINPUT / ONEBINPUTS active button inventory check!
        if ((flags & WaitInputFlags.ButtonInventoryOnly) != 0)
        {
            bool requireIntButtons = kind is InputRequestKind.IntValue or InputRequestKind.OneInt;
            var matchingButtons = new List<ButtonDescriptor>(activeButtons.Count);
            foreach (ButtonDescriptor btn in activeButtons)
            {
                if (!requireIntButtons || btn.IsIntegerButton)
                {
                    matchingButtons.Add(btn);
                }
            }

            if (matchingButtons.Count == 0)
            {
                if (!hasDef)
                {
                    throw new InvalidOperationException("BINPUT/ONEBINPUT executed when zero matching active buttons exist in the current generation.");
                }

                if (FastVariables is not null)
                {
                    if (requireIntButtons) FastVariables.Result = defInt;
                    else FastVariables.Results = defStr;
                }

                return false;
            }

            activeButtons = matchingButtons;
        }

        // FLOWINPUT / FLOWINPUTS auto-feed handling
        if (kind is InputRequestKind.IntValue or InputRequestKind.OneInt && FlowInputEnabled)
        {
            if (FastVariables is not null)
            {
                FastVariables.Result = FlowInputDefaultInt;
            }

            if (targetReg.HasValue && _callStack.Count > 0 && targetReg.Value < _callStack[^1].IntRegisters.Length)
            {
                _callStack[^1].IntRegisters[targetReg.Value] = FlowInputDefaultInt;
            }

            return false;
        }

        if (kind is InputRequestKind.StringValue or InputRequestKind.OneString && FlowInputStringEnabled)
        {
            if (FastVariables is not null)
            {
                FastVariables.Results = FlowInputDefaultStr;
            }

            if (targetReg.HasValue && _callStack.Count > 0 && targetReg.Value < _callStack[^1].StrRegisters.Length)
            {
                _callStack[^1].StrRegisters[targetReg.Value] = FlowInputDefaultStr;
            }

            return false;
        }

        if (displayTime && timeoutMs is long tMs && !IsSkipDisplay)
        {
            long tenths = Math.Max(0L, tMs) / 100L;
            PrintSingleLine(string.Create(CultureInfo.InvariantCulture, $"残り {tenths / 10.0:0.0}"));
        }

        _inputGeneration++;
        _pendingScriptInputMeta = new PendingScriptInputMeta(
            kind,
            flags,
            hasDef,
            defInt,
            defStr ?? string.Empty,
            targetReg,
            timeoutMsg,
            displayTime,
            noFocus,
            mouseExtended,
            skipWithDefault);
        PendingInputRequest = new InputRequest(
            _inputGeneration,
            kind,
            TimeoutMilliseconds: timeoutMs,
            TimeoutMessage: timeoutMsg,
            AllowMouseHitTest: Options.UseMouse && (flags & WaitInputFlags.DisableMouseHitTest) == 0,
            ActiveButtons: activeButtons,
            CanSkipWithMessageSkip: (flags & WaitInputFlags.CanSkipWithMessageSkip) != 0,
            DisplayTime: displayTime,
            NoFocus: noFocus,
            MouseExtended: mouseExtended,
            SkipWithDefault: skipWithDefault);
        Status = EngineStepStatus.WaitingInput;
        NotifyRedrawFlush();
        EmitSnapshotInternal(DisplayFrameReason.WaitingInput);
        return true;
    }

    private bool TryProcessScriptInput(InputResponse response, PendingScriptInputMeta meta)
    {
        if (response.HitTest.LogicalX != 0 || response.HitTest.LogicalY != 0 || response.HitTest.MouseButton != 0 || response.HitTest.HasHitColor)
        {
            MouseX = response.HitTest.LogicalX;
            MouseY = response.HitTest.LogicalY;
        }

        if (FastVariables is null && Variables is null)
        {
            return true;
        }

        VariableStore? vars = FastVariables;

        // 1. Primitive INPUTMOUSEKEY: populates RESULT:0..6 + RESULTS
        if ((meta.Flags & WaitInputFlags.PrimitiveMouseKey) != 0 || meta.Kind == InputRequestKind.MouseClick)
        {
            if (vars is not null)
            {
                Span<long> res = vars.ResultSpan;
                res[..Math.Min(7, res.Length)].Clear();
                if (response.IsTimeout)
                {
                    res[0] = 4L;
                    vars.Results = string.Empty;
                }
                else if (response.HitTest.MouseButton != 0 || response.HitTest.HasHitColor)
                {
                    res[0] = 1L;
                    res[1] = response.HitTest.MouseButton != 0 ? response.HitTest.MouseButton : 1L;
                    res[2] = response.HitTest.LogicalX;
                    res[3] = response.HitTest.LogicalY;
                    res[4] = response.HitTest.HasHitColor ? response.HitTest.Result3PrimaryColor : 0L;
                    res[5] = response.IntValue ?? 0L;
                    res[6] = response.HitTest.Result6HoverOrAuxColor;
                    vars.Results = response.StringValue ?? string.Empty;
                }
                else
                {
                    res[0] = 3L;
                    res[1] = response.IntValue ?? (response.StringValue is { Length: > 0 } s ? s[0] : 0L);
                    vars.Results = response.StringValue ?? string.Empty;
                }
            }

            return true;
        }

        if (meta.Kind is InputRequestKind.AnyKey or InputRequestKind.TimedWait)
        {
            return true;
        }

        bool isMouseInput = response.HitTest.MouseButton != 0 || response.HitTest.HasHitColor;
        bool isMouseExtendedClick = meta.MouseExtended && !response.IsTimeout && isMouseInput;
        bool isOneInput = meta.Kind is InputRequestKind.OneInt or InputRequestKind.OneString;
        bool isIntInput = meta.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt;
        bool isButtonOnly = (meta.Flags & WaitInputFlags.ButtonInventoryOnly) != 0;

        if (isIntInput)
        {
            long resolvedInt;
            if (response.IsTimeout)
            {
                resolvedInt = meta.DefaultInt;
            }
            else if (TryExtractIntInput(response, isOneInput, isMouseInput, Options.AllowLongInputByMouse, Options.LanguageCodePage, out long parsed))
            {
                resolvedInt = parsed;
            }
            else if (meta.HasDefault && ((string.IsNullOrEmpty(response.StringValue) && response.IntValue is null) || (isMouseExtendedClick && !isButtonOnly)))
            {
                resolvedInt = meta.DefaultInt;
            }
            else
            {
                return false; // Reject invalid non-integer input; stay suspended in WaitingInput!
            }

            if (isButtonOnly && !response.IsTimeout && !MatchesActiveIntButton(resolvedInt))
            {
                return false; // BINPUT / ONEBINPUT rejects values not in active button inventory!
            }

            WriteResultSlot(0, resolvedInt);
            if (isMouseExtendedClick)
            {
                ApplyMouseExtendedSlots(response.HitTest, ExtractClickedButtonValue(response));
            }

            if (meta.TargetRegister is int dstIntReg && _callStack.Count > 0 && dstIntReg < _callStack[^1].IntRegisters.Length)
            {
                _callStack[^1].IntRegisters[dstIntReg] = resolvedInt;
            }

            ApplyTimedInputDisplayUpdate(meta, response.IsTimeout, resolvedInt.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        else
        {
            if (isMouseExtendedClick)
            {
                string clickedButtonStr = ExtractClickedButtonValue(response);
                if (isButtonOnly && !MatchesActiveStrButton(clickedButtonStr))
                {
                    return false; // BINPUTS / ONEBINPUTS rejects clicks not in active button inventory!
                }

                WriteResultsSlot(0, string.Empty);
                ApplyMouseExtendedSlots(response.HitTest, clickedButtonStr);

                if (meta.TargetRegister is int dstExtStrReg && _callStack.Count > 0 && dstExtStrReg < _callStack[^1].StrRegisters.Length)
                {
                    _callStack[^1].StrRegisters[dstExtStrReg] = string.Empty;
                }

                ApplyTimedInputDisplayUpdate(meta, isTimeout: false, string.Empty);
                return true;
            }

            string resolvedStr;
            if (response.IsTimeout)
            {
                resolvedStr = meta.DefaultStr;
            }
            else
            {
                string raw = response.StringValue ?? (response.IntValue.HasValue ? response.IntValue.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);
                if (raw.Length == 0 && meta.HasDefault)
                {
                    resolvedStr = meta.DefaultStr;
                }
                else if (isOneInput && raw.Length > 1 && !(isMouseInput && Options.AllowLongInputByMouse))
                {
                    resolvedStr = raw[..1];
                }
                else
                {
                    resolvedStr = raw;
                }
            }

            if (isButtonOnly && !response.IsTimeout && !MatchesActiveStrButton(resolvedStr))
            {
                return false; // BINPUTS / ONEBINPUTS rejects strings not in active button inventory!
            }

            if ((meta.Flags & WaitInputFlags.AnyValue) != 0 && vars is not null && EastAsianStringOps.IsNumeric(resolvedStr))
            {
                vars.Result = EastAsianStringOps.ParseEmueraInt(resolvedStr, Options.LanguageCodePage);
            }

            WriteResultsSlot(0, resolvedStr);

            if (meta.TargetRegister is int dstStrReg && _callStack.Count > 0 && dstStrReg < _callStack[^1].StrRegisters.Length)
            {
                _callStack[^1].StrRegisters[dstStrReg] = resolvedStr;
            }

            ApplyTimedInputDisplayUpdate(meta, response.IsTimeout, resolvedStr);
            return true;
        }
    }

    private void ApplySkipDefaultScriptInput(
        InputRequestKind kind,
        long defInt,
        string defStr,
        bool mouseExtended,
        int? targetReg)
    {
        bool isIntInput = kind is InputRequestKind.IntValue or InputRequestKind.OneInt;
        int targetSlotIndex = mouseExtended ? 1 : 0;

        if (FastVariables is not null)
        {
            FastVariables.LastInputWasTimeout = false;
        }

        if (isIntInput)
        {
            WriteResultSlot(targetSlotIndex, defInt);
            if (targetReg is int dstIntReg && _callStack.Count > 0 && dstIntReg < _callStack[^1].IntRegisters.Length)
            {
                _callStack[^1].IntRegisters[dstIntReg] = defInt;
            }
        }
        else
        {
            string normalizedDef = defStr ?? string.Empty;
            WriteResultsSlot(targetSlotIndex, normalizedDef);
            if (targetReg is int dstStrReg && _callStack.Count > 0 && dstStrReg < _callStack[^1].StrRegisters.Length)
            {
                _callStack[^1].StrRegisters[dstStrReg] = normalizedDef;
            }
        }
    }

    private void ApplyMouseExtendedSlots(InputHitTestSlots hitTest, string clickedButtonValue)
    {
        long mouseBtn = hitTest.MouseButton != 0 ? hitTest.MouseButton : 1L;
        long modifierBits = hitTest.ModifierKeyBits & InputHitTestSlots.ModifierKeyMask;
        WriteResultSlot(1, mouseBtn);
        WriteResultSlot(2, modifierBits);
        WriteResultsSlot(1, clickedButtonValue);
    }

    private static string ExtractClickedButtonValue(InputResponse response) =>
        response.StringValue ?? (response.IntValue.HasValue ? response.IntValue.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);

    private void WriteResultSlot(int index, long value)
    {
        if (FastVariables is not null)
        {
            Span<long> res = FastVariables.ResultSpan;
            if ((uint)index < (uint)res.Length)
            {
                res[index] = value;
            }
        }
        else if (Variables is not null && Variables.TryResolveSlot("RESULT", out int rSlot))
        {
            Variables.SetInt(rSlot, value, [index]);
        }
    }

    private void WriteResultsSlot(int index, string value)
    {
        string normalized = value ?? string.Empty;
        if (FastVariables is not null)
        {
            Span<string> ress = FastVariables.ResultsSpan;
            if ((uint)index < (uint)ress.Length)
            {
                ress[index] = normalized;
            }
        }
        else if (Variables is not null && Variables.TryResolveSlot("RESULTS", out int rsSlot))
        {
            Variables.SetStr(rsSlot, normalized, [index]);
        }
    }

    /// <summary>
    /// Updates the live countdown line for <c>TINPUT</c> / <c>TINPUTS</c> when <c>DisplayTime</c> is enabled.
    /// </summary>
    public bool UpdateTimedInputCountdown(long remainingMs)
    {
        if (Status != EngineStepStatus.WaitingInput || _pendingScriptInputMeta is not { DisplayTime: true } || IsSkipDisplay)
        {
            return false;
        }

        long tenths = Math.Max(0L, remainingMs) / 100L;
        string text = string.Create(CultureInfo.InvariantCulture, $"残り {tenths / 10.0:0.0}");
        if (string.Equals(ConsoleBuffer.LastCommittedPlainText, text, StringComparison.Ordinal))
        {
            return false;
        }

        ConsoleBuffer.ClearLine(1);
        SyncLineCount();
        PrintSingleLine(text);
        return true;
    }

    private void ApplyTimedInputDisplayUpdate(PendingScriptInputMeta meta, bool isTimeout, string submittedText)
    {
        if (IsSkipDisplay)
        {
            return;
        }

        if (isTimeout)
        {
            if (meta.DisplayTime)
            {
                ConsoleBuffer.ClearLine(1);
                SyncLineCount();
                PrintSingleLine(meta.TimeoutMessage ?? string.Empty);
            }
            else if (meta.TimeoutMessage is not null)
            {
                // Match EmueraConsole.endTimer(): non-null TimeUpMes (including "") prints a single logical line
                // so idioms like "TINPUT 1,0,0,\"\"" + "CLEARLINE 1" (@BREAK_BUTTON) clear only the timeout line.
                PrintSingleLine(meta.TimeoutMessage);
            }
        }
        else if (meta.DisplayTime)
        {
            ConsoleBuffer.ClearLine(1);
            SyncLineCount();
            PrintSingleLine(submittedText);
        }
    }

    private static bool TryExtractIntInput(
        InputResponse response,
        bool isOneInput,
        bool isMouseInput,
        bool allowLongByMouse,
        int codePage,
        out long value)
    {
        bool allowMultiDigit = !isOneInput || (isMouseInput && allowLongByMouse);
        if (response.IntValue is long directInt)
        {
            if (allowMultiDigit || directInt is >= 0 and <= 9)
            {
                value = directInt;
                return true;
            }

            string digits = directInt.ToString(CultureInfo.InvariantCulture);
            if (digits.Length > 0 && char.IsAsciiDigit(digits[0]))
            {
                value = digits[0] - '0';
                return true;
            }

            value = 0L;
            return false;
        }

        if (!string.IsNullOrEmpty(response.StringValue))
        {
            string s = response.StringValue.Trim();
            if (!allowMultiDigit)
            {
                if (s.Length > 0 && char.IsAsciiDigit(s[0]))
                {
                    value = s[0] - '0';
                    return true;
                }

                value = 0L;
                return false;
            }

            if (EastAsianStringOps.IsNumeric(s))
            {
                value = EastAsianStringOps.ParseEmueraInt(s, codePage);
                return true;
            }
        }

        value = 0L;
        return false;
    }

    private bool MatchesActiveIntButton(long candidate)
    {
        IReadOnlyList<ButtonDescriptor>? buttons = PendingInputRequest?.ActiveButtons;
        if (buttons is null)
        {
            return false;
        }

        for (int i = 0; i < buttons.Count; i++)
        {
            if (buttons[i].IsIntegerButton && buttons[i].IntValue == candidate)
            {
                return true;
            }
        }

        return false;
    }

    private bool MatchesActiveStrButton(string candidate)
    {
        IReadOnlyList<ButtonDescriptor>? buttons = PendingInputRequest?.ActiveButtons;
        if (buttons is null)
        {
            return false;
        }

        for (int i = 0; i < buttons.Count; i++)
        {
            ButtonDescriptor b = buttons[i];
            string bStr = b.StringValue ?? (b.IsIntegerButton ? b.IntValue.ToString(CultureInfo.InvariantCulture) : string.Empty);
            if (string.Equals(bStr, candidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyHitTestColorSlots(VariableStore vars, InputHitTestSlots hit)
    {
        if (!hit.HasHitColor)
        {
            return;
        }

        Span<long> res = vars.ResultSpan;
        if (res.Length > 6)
        {
            res[3] = hit.Result3PrimaryColor;
            res[4] = hit.Result4SecondaryColor;
            res[6] = hit.Result6HoverOrAuxColor;
        }
    }

    internal void AdvanceButtonGeneration()
    {
        _buttonGeneration++;
        _currentCycleButtons.Clear();
        ConsoleBuffer.AdvanceButtonGeneration();
    }

    private IReadOnlyList<ButtonDescriptor> SnapshotActiveButtonsForGeneration()
    {
        ConsoleBuffer.FlushPendingAutoButtons();
        return _currentCycleButtons.Count == 0 ? [] : [.. _currentCycleButtons];
    }

    // -------------------------------------------------------------------------
    // Console Output & Save/Load Helpers
    // -------------------------------------------------------------------------

    public void RegisterButtonDescriptor(string text, bool isInt, long intValue, string? strValue = null, LogicalRect bounds = default)
    {
        _currentCycleButtons.Add(new ButtonDescriptor(
            _buttonGeneration,
            text,
            isInt,
            intValue,
            strValue,
            bounds,
            Options.FocusColorRgba));
    }

    internal void PrintStyled(string text, PrintModifierFlags flags)
    {
        uint color = (flags & PrintModifierFlags.DefaultColor) != 0 ? Options.ForeColorRgba : CurrentForeColorRgba;
        string projected = (flags & PrintModifierFlags.ForceKana) != 0
            ? ForceKanaMode switch
            {
                1 => EastAsianStringOps.ToKatakana(text),
                2 => EastAsianStringOps.ToHiragana(text, widenHalfwidth: false),
                3 => EastAsianStringOps.ToHalf(EastAsianStringOps.ToKatakana(text)),
                _ => text,
            }
            : text;

        bool isSingleLine = (flags & PrintModifierFlags.SingleLine) != 0;
        if (isSingleLine)
        {
            // Match EmueraConsole.PrintSingleLine: empty string is a no-op; non-empty flushes pending line first.
            if (string.IsNullOrEmpty(projected))
            {
                return;
            }

            FlushPendingLine();
        }

        bool useDefaultColor = (flags & PrintModifierFlags.DefaultColor) != 0;
        bool isPlainText = (flags & PrintModifierFlags.PlainText) != 0;

        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            projected,
            color,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);

        if (isPlainText)
        {
            ConsoleBuffer.PrintPlain(projected, useDefaultColor: useDefaultColor);
        }
        else
        {
            ConsoleBuffer.Print(projected, useDefaultColor: useDefaultColor);
        }

        if (isSingleLine)
        {
            PrintNewLine(noWrap: true);
        }
        else if ((flags & PrintModifierFlags.NewLine) != 0)
        {
            PrintNewLine();
        }
    }

    internal void PrintColumnCell(string text, bool rightAlign, PrintModifierFlags flags)
    {
        // Match EmueraConsole.CreateTypeCString: PRINTC right-pads to PrintCLength, PRINTLC left-pads to PrintCLength + 1.
        int widthCols = rightAlign
            ? Math.Max(1, Options.PrintCLength)
            : Math.Max(1, Options.PrintCLength) + 1;
        int textBytes = EastAsianStringOps.GetStrlenS(text, Options.LanguageCodePage);
        int pad = Math.Max(0, widthCols - textBytes);
        bool useDefaultColor = (flags & PrintModifierFlags.DefaultColor) != 0;
        bool isPlainText = (flags & PrintModifierFlags.PlainText) != 0;
        string projected = (flags & PrintModifierFlags.ForceKana) != 0
            ? ForceKanaMode switch
            {
                1 => EastAsianStringOps.ToKatakana(text),
                2 => EastAsianStringOps.ToHiragana(text, widenHalfwidth: false),
                3 => EastAsianStringOps.ToHalf(EastAsianStringOps.ToKatakana(text)),
                _ => text,
            }
            : text;

        if (isPlainText)
        {
            string padded = rightAlign ? new string(' ', pad) + projected : projected + new string(' ', pad);
            PrintStyled(padded, flags);
            return;
        }

        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        if (rightAlign && pad > 0)
        {
            ConsoleBuffer.PrintPlain(new string(' ', pad), useDefaultColor: useDefaultColor);
        }

        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            projected,
            useDefaultColor ? Options.ForeColorRgba : CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.PrintAutoButtonCell(projected, useDefaultColor: useDefaultColor);

        if (!rightAlign && pad > 0)
        {
            ConsoleBuffer.PrintPlain(new string(' ', pad), useDefaultColor: useDefaultColor);
        }

        if ((flags & PrintModifierFlags.NewLine) != 0)
        {
            PrintNewLine();
        }
    }

    internal void PrintButtonSpan(string label, bool isInt, long intVal, string? strVal)
    {
        RegisterButtonDescriptor(label, isInt, intVal, strVal);
        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintButtonSpan,
            default,
            label,
            CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize,
            ButtonGeneration: _buttonGeneration,
            ButtonIntValue: isInt ? intVal : null,
            ButtonStrValue: isInt ? null : (strVal ?? string.Empty)));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        ConsoleBuffer.PrintButton(label, isInt ? intVal.ToString(CultureInfo.InvariantCulture) : (strVal ?? string.Empty));
    }

    internal void PrintButtonLine(string label, long intVal)
    {
        PrintButtonSpan(label, isInt: true, intVal, null);
        PrintNewLine();
    }

    internal void PrintButtonColumn(string label, long intVal, bool rightAlign)
    {
        int widthCols = Math.Max(1, Options.PrintCLength);
        int textBytes = EastAsianStringOps.GetStrlenS(label, Options.LanguageCodePage);
        int pad = Math.Max(0, widthCols - textBytes);
        if (rightAlign && pad > 0)
        {
            PrintStyled(new string(' ', pad), PrintModifierFlags.PlainText);
        }

        PrintButtonSpan(label, isInt: true, intVal, null);
        if (!rightAlign && pad > 0)
        {
            PrintStyled(new string(' ', pad), PrintModifierFlags.PlainText);
        }
    }

    internal void PrintTextLine(string text) => PrintStyled(text, PrintModifierFlags.NewLine);

    internal void PrintSingleLine(string text, bool isTemporary = false)
    {
        FlushPendingLine();

        if (!string.IsNullOrEmpty(text))
        {
            RecordDisplayOperation(new DisplayOperation(
                DisplayOperationKind.PrintTextSpan,
                default,
                text,
                Options.ForeColorRgba,
                CurrentFontName,
                Options.FontSize));
            ConsoleBuffer.CurrentFontFamily = CurrentFontName;
            ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
            ConsoleBuffer.PrintPlain(text, useDefaultColor: true);
        }

        PrintNewLine(noWrap: true, isTemporary: isTemporary);
    }

    internal void PrintNewLine(bool noWrap = false, bool isTemporary = false)
    {
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.NewLine, default));
        ConsoleBuffer.NewLine(noWrap, isTemporary);
        SyncLineCount();
    }

    /// <summary>
    /// Mirrors Emuera's <c>EmueraConsole.PrintFlush(false)</c>: commits the current pending line if non-empty,
    /// and does nothing when the pending buffer is already empty.
    /// </summary>
    internal void FlushPendingLine()
    {
        if (ConsoleBuffer.HasPendingLine)
        {
            PrintNewLine();
        }
    }

    internal string BuildLineString(string? customPattern = null, string? fontName = null)
    {
        string unit = string.IsNullOrEmpty(customPattern) ? (FastVariables?.ReplaceConfig.DrawLineString ?? "-") : customPattern;
        if (string.IsNullOrEmpty(unit))
        {
            unit = "-";
        }

        float unitPx = Glyphs.MeasureTextWidth(
            unit,
            Options.FontSize,
            fontName ?? CurrentFontName,
            FontStyleFlags.Regular);

        int repeatCount;
        if (unitPx > 0.5f)
        {
            repeatCount = Math.Max(1, (int)MathF.Floor(Viewport.LogicalWidth / unitPx));
        }
        else
        {
            int cols = Math.Max(1, Viewport.LogicalWidth / Math.Max(1, Options.FontSize / 2));
            int unitWidth = Math.Max(1, EastAsianStringOps.GetStrlenS(unit, Options.LanguageCodePage));
            repeatCount = Math.Max(1, cols / unitWidth);
        }

        var sb = new StringBuilder(repeatCount * unit.Length);
        for (int i = 0; i < repeatCount; i++)
        {
            sb.Append(unit);
        }

        return sb.ToString();
    }

    internal void PrintDrawLine(string? customPattern = null)
    {
        FlushPendingLine();
        string line = BuildLineString(customPattern);
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.DrawLineRule, default, line, CurrentForeColorRgba, CurrentFontName, Options.FontSize));
        FontStyleFlags prevStyle = ConsoleBuffer.FontStyle;
        string prevFont = ConsoleBuffer.CurrentFontFamily;
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = FontStyleFlags.Regular;
        ConsoleBuffer.PrintPlain(line);
        ConsoleBuffer.NewLine(noWrap: true);
        ConsoleBuffer.FontStyle = prevStyle;
        ConsoleBuffer.CurrentFontFamily = prevFont;
        SyncLineCount();
    }

    internal void ClearLines(int logicalCount)
    {
        if (logicalCount <= 0)
        {
            return;
        }

        ConsoleBuffer.ClearLine(logicalCount);
        SyncLineCount();
    }

    internal void ReuseLastLine(string replacement)
    {
        // Match Emuera REUSELASTLINE -> PrintTemporaryLine -> PrintSingleLine(str, temporary: true).
        if (string.IsNullOrEmpty(replacement))
        {
            return;
        }

        FlushPendingLine();
        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            replacement,
            CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        ConsoleBuffer.Print(replacement, useDefaultColor: false);
        PrintNewLine(noWrap: true, isTemporary: true);
    }

    internal void PrintHtml(string html, bool isIsland, bool noNewLine)
    {
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        string plainText;
        if (isIsland)
        {
            ConsoleBuffer.HtmlPrintIsland(html);
            plainText = HtmlPrintEngine.ToPlainText(html);
        }
        else if (noNewLine)
        {
            ConsoleBuffer.HtmlPrint(html, noWrap: false, noNewLine: true);
            plainText = HtmlPrintEngine.ToPlainText(html);
        }
        else
        {
            FlushPendingLine();
            ConsoleBuffer.HtmlPrint(html, noWrap: false, noNewLine: false);
            SyncLineCount();
            plainText = ConsoleBuffer.LastCommittedPlainText;
        }

        // Also register any <button value='...'> elements parsed from HTML into current button generation!
        ExtractHtmlButtons(html);
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.PrintTextSpan, default, plainText, CurrentForeColorRgba, CurrentFontName, Options.FontSize));
        if (!noNewLine && !isIsland)
        {
            RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.NewLine, default));
        }
    }

    internal void SetForeColorRgb24(long rgb)
    {
        CurrentForeColorRgba = (((uint)(rgb & 0xFF_FFFF)) << 8) | 0xFFu;
        ConsoleBuffer.CurrentForeColorRgba = CurrentForeColorRgba;
    }

    internal void ResetForeColor()
    {
        CurrentForeColorRgba = Options.ForeColorRgba;
        ConsoleBuffer.CurrentForeColorRgba = CurrentForeColorRgba;
    }

    internal void SetBackColorRgb24(long rgb)
    {
        CurrentBackColorRgba = (((uint)(rgb & 0xFF_FFFF)) << 8) | 0xFFu;
        ConsoleBuffer.CurrentBackColorRgba = CurrentBackColorRgba;
    }

    internal void ResetBackColor()
    {
        CurrentBackColorRgba = Options.BackColorRgba;
        ConsoleBuffer.CurrentBackColorRgba = CurrentBackColorRgba;
    }

    internal void SetTextAlignment(string align)
    {
        switch (align.Trim().ToUpperInvariant())
        {
            case "CENTER":
                CurrentAlignmentName = "CENTER";
                ConsoleBuffer.Alignment = TextAlignment.Center;
                break;
            case "RIGHT":
                CurrentAlignmentName = "RIGHT";
                ConsoleBuffer.Alignment = TextAlignment.Right;
                break;
            default:
                CurrentAlignmentName = "LEFT";
                ConsoleBuffer.Alignment = TextAlignment.Left;
                break;
        }
    }

    internal bool CheckSoundExists(string relativeSoundPath)
    {
        if (string.IsNullOrWhiteSpace(relativeSoundPath)) return false;
        string normalized = VfsPathNormalizer.Normalize(relativeSoundPath);
        return FileSystem.FileExists(normalized) || FileSystem.FileExists("sound/" + normalized);
    }

    internal void SaveToSlot(int slotNo, string? description = null)
    {
        VariableStore vars = RequireVariableStore();
        EngineSaveSlotSnapshot memSnap = vars.SaveToMemorySlot(slotNo, description);

        if (_writableStorage is not null)
        {
            EraSaveFormat fmt = Options.ZipSaveData
                ? EraSaveFormat.GZipBinary
                : Options.SystemSaveInBinary ? EraSaveFormat.Binary : EraSaveFormat.Text;
            var eraSnap = BuildEraSaveSnapshot(vars, memSnap.SaveText, EraSaveFileType.Normal, fmt);
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            _writableStorage.WriteAllBytes(relPath, EraSaveSerializer.Save(eraSnap, fmt));
            RecordDiagnostic("IO", $"SAVEDATA slot {slotNo} -> '{relPath}'");
        }

        ClearUndoHistory();
    }

    internal bool LoadFromSlot(int slotNo)
    {
        VariableStore vars = RequireVariableStore();
        if (_writableStorage is not null)
        {
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            if (_writableStorage.FileExists(relPath))
            {
                EraSaveSnapshot loaded = EraSaveSerializer.Load(_writableStorage.ReadAllBytes(relPath));
                ApplyEraSaveSnapshot(vars, loaded, slotNo);
                ClearUndoHistory();
                return true;
            }
        }

        if (vars.TryLoadFromMemorySlot(slotNo))
        {
            ClearUndoHistory();
            return true;
        }

        return false;
    }

    internal long CheckSaveSlot(int slotNo, out string summary)
    {
        VariableStore vars = RequireVariableStore();
        if (_writableStorage is not null)
        {
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            if (_writableStorage.FileExists(relPath))
            {
                return ValidateSaveHeaderBytes(_writableStorage.ReadAllBytes(relPath), vars.GameBase, EraSaveFileType.Normal, out summary);
            }
        }

        if (vars.HasMemorySaveSlot(slotNo, out EngineSaveSlotSnapshot? mem) && mem is not null)
        {
            summary = mem.SaveText;
            return 0L;
        }

        summary = "No save data";
        return 1L;
    }

    internal bool CheckSaveSlotExists(int slotNo, out string summary)
    {
        long code = CheckSaveSlot(slotNo, out summary);
        if (code != 0L)
        {
            summary = string.Empty;
            return false;
        }

        return true;
    }

    internal void DeleteSaveSlot(int slotNo)
    {
        FastVariables?.DeleteMemorySaveSlot(slotNo);
        if (_writableStorage is not null)
        {
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            if (_writableStorage.FileExists(relPath))
            {
                _writableStorage.DeleteFile(relPath);
                RecordDiagnostic("IO", $"DELDATA slot {slotNo} -> '{relPath}'");
            }
        }

        ClearUndoHistory();
    }

    internal void SaveGlobal()
    {
        VariableStore vars = RequireVariableStore();
        EraSaveFormat fmt = Options.ZipSaveData
            ? EraSaveFormat.GZipBinary
            : Options.SystemSaveInBinary ? EraSaveFormat.Binary : EraSaveFormat.Text;
        _memoryGlobalSnapshot = BuildEraSaveSnapshot(vars, string.Empty, EraSaveFileType.Global, fmt);

        if (_writableStorage is not null)
        {
            string rel = _writableStorage.GetGlobalSaveVirtualPath(Options.UseSaveFolder);
            _writableStorage.WriteAllBytes(rel, EraSaveSerializer.Save(_memoryGlobalSnapshot, fmt));
            RecordDiagnostic("IO", $"SAVEGLOBAL -> '{rel}'");
        }
    }

    internal bool LoadGlobal()
    {
        VariableStore vars = RequireVariableStore();
        if (_writableStorage is not null)
        {
            string rel = _writableStorage.GetGlobalSaveVirtualPath(Options.UseSaveFolder);
            if (_writableStorage.FileExists(rel))
            {
                EraSaveSnapshot loaded = EraSaveSerializer.Load(_writableStorage.ReadAllBytes(rel));
                ApplyGlobalSnapshot(vars, loaded);
                return true;
            }
        }

        if (_memoryGlobalSnapshot is not null)
        {
            ApplyGlobalSnapshot(vars, _memoryGlobalSnapshot);
            return true;
        }

        return false;
    }

    private static EraSaveSnapshot BuildEraSaveSnapshot(VariableStore vars, string saveText, EraSaveFileType fileType, EraSaveFormat fmt)
    {
        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(vars.GameBase.Code, vars.GameBase.Version, saveText, fileType, EraSaveSerializer.CurrentBinaryVersion, fmt),
        };

        // 1. Characters (for normal game saves)
        if (fileType == EraSaveFileType.Normal)
        {
            CharacterStore chars = vars.Characters;
            for (int c = 0; c < chars.Count; c++)
            {
                snap.Characters.Add(BuildCharacterSaveData(chars, c));
            }
        }

        // 2. Non-character SAVEDATA / GLOBAL variables (1D, 2D, 3D) — iterate only non-default materialized slots
        bool includeGlobal = fileType == EraSaveFileType.Global;
        foreach (VariableSlotStorage slot in vars.EnumerateSaveableSlots(includeGlobal))
        {
            snap.Variables[slot.Name] = PackSlotToSaveValue(slot);
        }

        // 3. VarExt containers: Map, Xml, DataTable (save strictly GLOBAL_* to global.sav and SAVE_* to save*.sav)
        bool wantGlobal = fileType == EraSaveFileType.Global;
        foreach (string mapName in vars.Maps.MapNames)
        {
            bool shouldSave = wantGlobal ? vars.Maps.IsGlobal(mapName) : vars.Maps.IsSavedata(mapName);
            if (!shouldSave) continue;
            if (vars.Maps.TryGetMap(mapName) is { } map)
            {
                snap.VarExtVariables[mapName] = EraSaveValue.FromMap(new Dictionary<string, string>(map, StringComparer.Ordinal));
            }
        }

        foreach (string xmlKey in vars.Xmls.DocumentKeys)
        {
            bool shouldSave = wantGlobal ? vars.Xmls.IsGlobal(xmlKey) : vars.Xmls.IsSavedata(xmlKey);
            if (!shouldSave) continue;
            string outerXml = vars.Xmls.ToStr(xmlKey);
            if (!string.IsNullOrEmpty(outerXml))
            {
                snap.VarExtVariables[xmlKey] = EraSaveValue.FromXml(outerXml);
            }
        }

        foreach (string dtName in vars.DataTables.TableNames)
        {
            bool shouldSave = wantGlobal ? vars.DataTables.IsGlobal(dtName) : vars.DataTables.IsSavedata(dtName);
            if (!shouldSave) continue;
            if (vars.DataTables.ExportSnapshot(dtName) is { } dtSnap)
            {
                snap.VarExtVariables[dtName] = EraSaveValue.FromDataTable(dtSnap);
            }
        }

        return snap;
    }

    private static void ApplyEraSaveSnapshot(VariableStore vars, EraSaveSnapshot snap, int slotNo)
    {
        vars.ResetNonGlobalVariables();

        // 1. Restore character roster
        CharacterStore chars = vars.Characters;
        foreach (EraCharacterSaveData cData in snap.Characters)
        {
            int idx = chars.AddVoidCharacter();
            if (chars.NoSlotId >= 0) chars.SetInt0D(idx, chars.NoSlotId, cData.No);
            if (chars.IsAssiSlotId >= 0) chars.SetInt0D(idx, chars.IsAssiSlotId, cData.IsAssi);
            if (chars.NameSlotId >= 0) chars.SetStr0D(idx, chars.NameSlotId, cData.Name);
            if (chars.CallNameSlotId >= 0) chars.SetStr0D(idx, chars.CallNameSlotId, cData.CallName);
            if (chars.NickNameSlotId >= 0) chars.SetStr0D(idx, chars.NickNameSlotId, cData.NickName);
            if (chars.MasterNameSlotId >= 0) chars.SetStr0D(idx, chars.MasterNameSlotId, cData.MasterName);

            ApplyCharacterVarDict(chars, idx, cData.BuiltinVariables);
            ApplyCharacterVarDict(chars, idx, cData.UserVariables);
        }

        // 2. Restore non-character SAVEDATA variables
        foreach ((string name, EraSaveValue val) in snap.Variables)
        {
            if (!vars.TryResolveSlot(name, out int slotId)) continue;
            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (slot.IsGlobal || slot.IsConst || slot.IsCharaData) continue;
            UnpackSaveValueIntoSlot(slot, val);
        }

        // 3. Restore VarExt containers (Map / Xml / DataTable)
        ApplyVarExtSnapshot(vars, snap.VarExtVariables, isGlobal: false);

        vars.LastLoadNo = slotNo;
        vars.LastLoadVersion = snap.Header.ScriptVersion;
        vars.LastLoadText = snap.Header.SaveDataText;
    }

    private static void ApplyGlobalSnapshot(VariableStore vars, EraSaveSnapshot snap)
    {
        foreach ((string name, EraSaveValue val) in snap.Variables)
        {
            if (!vars.TryResolveSlot(name, out int slotId)) continue;
            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (!slot.IsGlobal) continue;
            UnpackSaveValueIntoSlot(slot, val);
        }

        ApplyVarExtSnapshot(vars, snap.VarExtVariables, isGlobal: true);
    }

    private static void ApplyCharacterVarDict(CharacterStore chars, int charaIdx, Dictionary<string, EraSaveValue> dict)
    {
        foreach ((string key, EraSaveValue val) in dict)
        {
            if (!chars.TryGetSchemaByName(key, out CharacterSlotSchema? schema) || schema is null)
            {
                continue;
            }

            if (schema.ValueKind == VariableValueKind.Int)
            {
                UnpackIntSaveValueIntoCharacter(val, chars, charaIdx, schema);
            }
            else if (schema.ValueKind == VariableValueKind.Real)
            {
                UnpackRealSaveValueIntoCharacter(val, chars, charaIdx, schema);
            }
            else
            {
                UnpackStrSaveValueIntoCharacter(val, chars, charaIdx, schema);
            }
        }
    }

    private static void UnpackRealSaveValueIntoCharacter(EraSaveValue val, CharacterStore chars, int charaIdx, CharacterSlotSchema schema)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Float:
                if (schema.TotalLength > 0) chars.WriteFlatInt(charaIdx, schema, 0, BitConverter.DoubleToInt64Bits(val.AsFloat()));
                break;
            case EraSaveDataType.FloatArray:
            {
                double[] src = val.AsFloatArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatInt(charaIdx, schema, i, BitConverter.DoubleToInt64Bits(src[i]));
                }

                break;
            }
            case EraSaveDataType.FloatArray2D:
            {
                double[,] src = val.AsFloatArray2D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * schema.Dim1) + j;
                        if ((uint)idx < (uint)schema.TotalLength)
                        {
                            chars.WriteFlatInt(charaIdx, schema, idx, BitConverter.DoubleToInt64Bits(src[i, j]));
                        }
                    }
                }

                break;
            }
            case EraSaveDataType.FloatArray3D:
            {
                double[,,] src = val.AsFloatArray3D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                int r2 = Math.Min(schema.Dim2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * schema.Dim1) + j) * schema.Dim2) + k;
                            if ((uint)idx < (uint)schema.TotalLength)
                            {
                                chars.WriteFlatInt(charaIdx, schema, idx, BitConverter.DoubleToInt64Bits(src[i, j, k]));
                            }
                        }
                    }
                }

                break;
            }
            case EraSaveDataType.Int:
                if (schema.TotalLength > 0) chars.WriteFlatInt(charaIdx, schema, 0, BitConverter.DoubleToInt64Bits((double)val.AsInt()));
                break;
            case EraSaveDataType.IntArray:
            {
                long[] src = val.AsIntArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatInt(charaIdx, schema, i, BitConverter.DoubleToInt64Bits((double)src[i]));
                }

                break;
            }
        }
    }

    private static void UnpackIntSaveValueIntoCharacter(EraSaveValue val, CharacterStore chars, int charaIdx, CharacterSlotSchema schema)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Int:
                if (schema.TotalLength > 0) chars.WriteFlatInt(charaIdx, schema, 0, val.AsInt());
                break;
            case EraSaveDataType.IntArray:
            {
                long[] src = val.AsIntArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatInt(charaIdx, schema, i, src[i]);
                }

                break;
            }
            case EraSaveDataType.IntArray2D:
            {
                long[,] src = val.AsIntArray2D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * schema.Dim1) + j;
                        if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatInt(charaIdx, schema, idx, src[i, j]);
                    }
                }

                break;
            }
            case EraSaveDataType.IntArray3D:
            {
                long[,,] src = val.AsIntArray3D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                int r2 = Math.Min(schema.Dim2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * schema.Dim1) + j) * schema.Dim2) + k;
                            if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatInt(charaIdx, schema, idx, src[i, j, k]);
                        }
                    }
                }

                break;
            }
        }
    }

    private static void UnpackStrSaveValueIntoCharacter(EraSaveValue val, CharacterStore chars, int charaIdx, CharacterSlotSchema schema)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Str:
                if (schema.TotalLength > 0) chars.WriteFlatStr(charaIdx, schema, 0, val.AsStr());
                break;
            case EraSaveDataType.StrArray:
            {
                string[] src = val.AsStrArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatStr(charaIdx, schema, i, src[i]);
                }

                break;
            }
            case EraSaveDataType.StrArray2D:
            {
                string[,] src = val.AsStrArray2D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * schema.Dim1) + j;
                        if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatStr(charaIdx, schema, idx, src[i, j]);
                    }
                }

                break;
            }
            case EraSaveDataType.StrArray3D:
            {
                string[,,] src = val.AsStrArray3D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                int r2 = Math.Min(schema.Dim2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * schema.Dim1) + j) * schema.Dim2) + k;
                            if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatStr(charaIdx, schema, idx, src[i, j, k]);
                        }
                    }
                }

                break;
            }
        }
    }

    private static void ApplyVarExtSnapshot(VariableStore vars, Dictionary<string, EraSaveValue> varExt, bool isGlobal)
    {
        foreach ((string key, EraSaveValue val) in varExt)
        {
            switch (val.DataType)
            {
                case EraSaveDataType.Map:
                    if (isGlobal ? vars.Maps.IsGlobal(key) : vars.Maps.IsSavedata(key))
                    {
                        vars.Maps.SetMapFromSnapshot(key, val.AsMap());
                    }

                    break;
                case EraSaveDataType.Xml:
                    if (isGlobal ? vars.Xmls.IsGlobal(key) : vars.Xmls.IsSavedata(key))
                    {
                        vars.Xmls.SetDocumentFromSnapshot(key, val.AsXml());
                    }

                    break;
                case EraSaveDataType.DataTable:
                    if (isGlobal ? vars.DataTables.IsGlobal(key) : vars.DataTables.IsSavedata(key))
                    {
                        vars.DataTables.ImportSnapshot(key, val.AsDataTable());
                    }

                    break;
            }
        }
    }

    private static EraSaveValue PackIntSaveValue(ReadOnlySpan<long> flat, int rank, int d0, int d1, int d2)
    {
        if (rank <= 0)
        {
            return EraSaveValue.FromInt(flat.Length > 0 ? flat[0] : 0L);
        }

        if (rank == 1)
        {
            return EraSaveValue.FromIntArray(flat.ToArray());
        }

        if (rank == 2)
        {
            var arr2 = new long[d0, d1];
            for (int i = 0; i < d0; i++)
            {
                for (int j = 0; j < d1; j++)
                {
                    int idx = (i * d1) + j;
                    if (idx < flat.Length) arr2[i, j] = flat[idx];
                }
            }

            return EraSaveValue.FromIntArray2D(arr2);
        }

        var arr3 = new long[d0, d1, d2];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    int idx = (((i * d1) + j) * d2) + k;
                    if (idx < flat.Length) arr3[i, j, k] = flat[idx];
                }
            }
        }

        return EraSaveValue.FromIntArray3D(arr3);
    }

    private static EraSaveValue PackRealSaveValue(ReadOnlySpan<long> flatBits, int rank, int d0, int d1, int d2)
    {
        if (rank <= 0)
        {
            return EraSaveValue.FromFloat(flatBits.Length > 0 ? BitConverter.Int64BitsToDouble(flatBits[0]) : 0.0);
        }

        if (rank == 1)
        {
            var arr = new double[flatBits.Length];
            for (int i = 0; i < flatBits.Length; i++)
            {
                arr[i] = BitConverter.Int64BitsToDouble(flatBits[i]);
            }

            return EraSaveValue.FromFloatArray(arr);
        }

        if (rank == 2)
        {
            var arr2 = new double[d0, d1];
            for (int i = 0; i < d0; i++)
            {
                for (int j = 0; j < d1; j++)
                {
                    int idx = (i * d1) + j;
                    if (idx < flatBits.Length) arr2[i, j] = BitConverter.Int64BitsToDouble(flatBits[idx]);
                }
            }

            return EraSaveValue.FromFloatArray2D(arr2);
        }

        var arr3 = new double[d0, d1, d2];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    int idx = (((i * d1) + j) * d2) + k;
                    if (idx < flatBits.Length) arr3[i, j, k] = BitConverter.Int64BitsToDouble(flatBits[idx]);
                }
            }
        }

        return EraSaveValue.FromFloatArray3D(arr3);
    }

    private static EraSaveValue PackStrSaveValue(ReadOnlySpan<string> flat, int rank, int d0, int d1, int d2)
    {
        if (rank <= 0)
        {
            return EraSaveValue.FromStr(flat.Length > 0 ? flat[0] : string.Empty);
        }

        if (rank == 1)
        {
            return EraSaveValue.FromStrArray(flat.ToArray());
        }

        if (rank == 2)
        {
            var arr2 = new string[d0, d1];
            for (int i = 0; i < d0; i++)
            {
                for (int j = 0; j < d1; j++)
                {
                    int idx = (i * d1) + j;
                    arr2[i, j] = idx < flat.Length ? (flat[idx] ?? string.Empty) : string.Empty;
                }
            }

            return EraSaveValue.FromStrArray2D(arr2);
        }

        var arr3 = new string[d0, d1, d2];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    int idx = (((i * d1) + j) * d2) + k;
                    arr3[i, j, k] = idx < flat.Length ? (flat[idx] ?? string.Empty) : string.Empty;
                }
            }
        }

        return EraSaveValue.FromStrArray3D(arr3);
    }

    private static EraSaveValue PackSlotToSaveValue(VariableSlotStorage slot)
    {
        if (slot.ValueKind == VariableValueKind.Real)
        {
            if (slot.Rank <= 0)
            {
                return EraSaveValue.FromFloat(BitConverter.Int64BitsToDouble(slot.ReadIntFlat(0)));
            }

            if (slot.Rank == 1)
            {
                long[] trimmedBits = slot.ExportTrimmedIntArray();
                var doubles = new double[trimmedBits.Length];
                for (int i = 0; i < trimmedBits.Length; i++)
                {
                    doubles[i] = BitConverter.Int64BitsToDouble(trimmedBits[i]);
                }

                return EraSaveValue.FromFloatArray(doubles);
            }

            if (slot.Rank == 2)
            {
                var arr2 = new double[slot.Dim0, slot.Dim1];
                if (slot.FindLastNonDefaultIndex() >= 0)
                {
                    for (int i = 0; i < slot.Dim0; i++)
                    {
                        for (int j = 0; j < slot.Dim1; j++)
                        {
                            arr2[i, j] = BitConverter.Int64BitsToDouble(slot.ReadIntFlat((i * slot.Dim1) + j));
                        }
                    }
                }

                return EraSaveValue.FromFloatArray2D(arr2);
            }

            var arr3 = new double[slot.Dim0, slot.Dim1, slot.Dim2];
            if (slot.FindLastNonDefaultIndex() >= 0)
            {
                for (int i = 0; i < slot.Dim0; i++)
                {
                    for (int j = 0; j < slot.Dim1; j++)
                    {
                        for (int k = 0; k < slot.Dim2; k++)
                        {
                            arr3[i, j, k] = BitConverter.Int64BitsToDouble(slot.ReadIntFlat((((i * slot.Dim1) + j) * slot.Dim2) + k));
                        }
                    }
                }
            }

            return EraSaveValue.FromFloatArray3D(arr3);
        }

        int rank = Math.Max(1, slot.Rank);
        if (slot.ValueKind == VariableValueKind.Int)
        {
            if (rank == 1)
            {
                return EraSaveValue.FromIntArray(slot.ExportTrimmedIntArray());
            }

            if (rank == 2)
            {
                var arr2 = new long[slot.Dim0, slot.Dim1];
                if (slot.FindLastNonDefaultIndex() >= 0)
                {
                    for (int i = 0; i < slot.Dim0; i++)
                    {
                        for (int j = 0; j < slot.Dim1; j++)
                        {
                            arr2[i, j] = slot.ReadIntFlat((i * slot.Dim1) + j);
                        }
                    }
                }

                return EraSaveValue.FromIntArray2D(arr2);
            }

            var arr3 = new long[slot.Dim0, slot.Dim1, slot.Dim2];
            if (slot.FindLastNonDefaultIndex() >= 0)
            {
                for (int i = 0; i < slot.Dim0; i++)
                {
                    for (int j = 0; j < slot.Dim1; j++)
                    {
                        for (int k = 0; k < slot.Dim2; k++)
                        {
                            arr3[i, j, k] = slot.ReadIntFlat((((i * slot.Dim1) + j) * slot.Dim2) + k);
                        }
                    }
                }
            }

            return EraSaveValue.FromIntArray3D(arr3);
        }

        if (rank == 1)
        {
            return EraSaveValue.FromStrArray(slot.ExportTrimmedStrArray());
        }

        if (rank == 2)
        {
            var arr2 = new string[slot.Dim0, slot.Dim1];
            for (int i = 0; i < slot.Dim0; i++)
            {
                for (int j = 0; j < slot.Dim1; j++)
                {
                    arr2[i, j] = slot.ReadStrFlat((i * slot.Dim1) + j);
                }
            }

            return EraSaveValue.FromStrArray2D(arr2);
        }

        var strArr3 = new string[slot.Dim0, slot.Dim1, slot.Dim2];
        for (int i = 0; i < slot.Dim0; i++)
        {
            for (int j = 0; j < slot.Dim1; j++)
            {
                for (int k = 0; k < slot.Dim2; k++)
                {
                    strArr3[i, j, k] = slot.ReadStrFlat((((i * slot.Dim1) + j) * slot.Dim2) + k);
                }
            }
        }

        return EraSaveValue.FromStrArray3D(strArr3);
    }

    private static void UnpackSaveValueIntoSlot(VariableSlotStorage slot, EraSaveValue val)
    {
        if (slot.ValueKind == VariableValueKind.Real)
        {
            slot.ClearToZeroOrEmpty();
            switch (val.DataType)
            {
                case EraSaveDataType.Float:
                    if (slot.TotalLength > 0) slot.WriteIntFlat(0, BitConverter.DoubleToInt64Bits(val.AsFloat()));
                    break;
                case EraSaveDataType.FloatArray:
                {
                    double[] src = val.AsFloatArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        long bits = BitConverter.DoubleToInt64Bits(src[i]);
                        if (bits != 0L) slot.WriteIntFlat(i, bits);
                    }

                    break;
                }
                case EraSaveDataType.FloatArray2D:
                {
                    double[,] src = val.AsFloatArray2D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            long bits = BitConverter.DoubleToInt64Bits(src[i, j]);
                            if (bits != 0L)
                            {
                                int idx = (i * slot.Dim1) + j;
                                if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, bits);
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.FloatArray3D:
                {
                    double[,,] src = val.AsFloatArray3D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    int r2 = Math.Min(slot.Dim2, src.GetLength(2));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            for (int k = 0; k < r2; k++)
                            {
                                long bits = BitConverter.DoubleToInt64Bits(src[i, j, k]);
                                if (bits != 0L)
                                {
                                    int idx = (((i * slot.Dim1) + j) * slot.Dim2) + k;
                                    if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, bits);
                                }
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.Int:
                    if (slot.TotalLength > 0) slot.WriteIntFlat(0, BitConverter.DoubleToInt64Bits((double)val.AsInt()));
                    break;
                case EraSaveDataType.IntArray:
                {
                    long[] src = val.AsIntArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        if (src[i] != 0L) slot.WriteIntFlat(i, BitConverter.DoubleToInt64Bits((double)src[i]));
                    }

                    break;
                }
            }

            return;
        }

        if (slot.ValueKind == VariableValueKind.Int)
        {
            slot.ClearToZeroOrEmpty();
            switch (val.DataType)
            {
                case EraSaveDataType.Int:
                    if (slot.TotalLength > 0) slot.WriteIntFlat(0, val.AsInt());
                    break;
                case EraSaveDataType.IntArray:
                {
                    long[] src = val.AsIntArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        if (src[i] != 0L) slot.WriteIntFlat(i, src[i]);
                    }

                    break;
                }
                case EraSaveDataType.IntArray2D:
                {
                    long[,] src = val.AsIntArray2D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            long v = src[i, j];
                            if (v != 0L)
                            {
                                int idx = (i * slot.Dim1) + j;
                                if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, v);
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.IntArray3D:
                {
                    long[,,] src = val.AsIntArray3D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    int r2 = Math.Min(slot.Dim2, src.GetLength(2));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            for (int k = 0; k < r2; k++)
                            {
                                long v = src[i, j, k];
                                if (v != 0L)
                                {
                                    int idx = (((i * slot.Dim1) + j) * slot.Dim2) + k;
                                    if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, v);
                                }
                            }
                        }
                    }

                    break;
                }
            }
        }
        else
        {
            slot.ClearToZeroOrEmpty();
            switch (val.DataType)
            {
                case EraSaveDataType.Str:
                    if (slot.TotalLength > 0) slot.WriteStrFlat(0, val.AsStr());
                    break;
                case EraSaveDataType.StrArray:
                {
                    string[] src = val.AsStrArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        if (!string.IsNullOrEmpty(src[i])) slot.WriteStrFlat(i, src[i]);
                    }

                    break;
                }
                case EraSaveDataType.StrArray2D:
                {
                    string[,] src = val.AsStrArray2D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            string s = src[i, j];
                            if (!string.IsNullOrEmpty(s))
                            {
                                int idx = (i * slot.Dim1) + j;
                                if ((uint)idx < (uint)slot.TotalLength) slot.WriteStrFlat(idx, s);
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.StrArray3D:
                {
                    string[,,] src = val.AsStrArray3D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    int r2 = Math.Min(slot.Dim2, src.GetLength(2));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            for (int k = 0; k < r2; k++)
                            {
                                string s = src[i, j, k];
                                if (!string.IsNullOrEmpty(s))
                                {
                                    int idx = (((i * slot.Dim1) + j) * slot.Dim2) + k;
                                    if ((uint)idx < (uint)slot.TotalLength) slot.WriteStrFlat(idx, s);
                                }
                            }
                        }
                    }

                    break;
                }
            }
        }
    }

    private static void UnpackIntSaveValueIntoFlat(EraSaveValue val, Span<long> dst, int d0, int d1, int d2)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Int:
                if (dst.Length > 0) dst[0] = val.AsInt();
                break;
            case EraSaveDataType.IntArray:
            {
                long[] src = val.AsIntArray();
                src.AsSpan(0, Math.Min(src.Length, dst.Length)).CopyTo(dst);
                break;
            }
            case EraSaveDataType.IntArray2D:
            {
                long[,] src = val.AsIntArray2D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * d1) + j;
                        if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j];
                    }
                }
                break;
            }
            case EraSaveDataType.IntArray3D:
            {
                long[,,] src = val.AsIntArray3D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                int r2 = Math.Min(d2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * d1) + j) * d2) + k;
                            if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j, k];
                        }
                    }
                }
                break;
            }
        }
    }

    private static void UnpackStrSaveValueIntoFlat(EraSaveValue val, Span<string> dst, int d0, int d1, int d2)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Str:
                if (dst.Length > 0) dst[0] = val.AsStr();
                break;
            case EraSaveDataType.StrArray:
            {
                string[] src = val.AsStrArray();
                src.AsSpan(0, Math.Min(src.Length, dst.Length)).CopyTo(dst);
                break;
            }
            case EraSaveDataType.StrArray2D:
            {
                string[,] src = val.AsStrArray2D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * d1) + j;
                        if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j] ?? string.Empty;
                    }
                }
                break;
            }
            case EraSaveDataType.StrArray3D:
            {
                string[,,] src = val.AsStrArray3D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                int r2 = Math.Min(d2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * d1) + j) * d2) + k;
                            if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j, k] ?? string.Empty;
                        }
                    }
                }
                break;
            }
        }
    }

    private void ExtractHtmlButtons(string html)
    {
        ReadOnlySpan<char> span = html.AsSpan();
        int idx = span.IndexOf("<button", StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            int tagEnd = span[idx..].IndexOf('>');
            if (tagEnd < 0) break;
            ReadOnlySpan<char> tag = span.Slice(idx, tagEnd + 1);
            int valPos = tag.IndexOf("value", StringComparison.OrdinalIgnoreCase);
            if (valPos >= 0)
            {
                int eq = tag[valPos..].IndexOf('=');
                if (eq >= 0)
                {
                    ReadOnlySpan<char> afterEq = tag[(valPos + eq + 1)..].TrimStart();
                    if (!afterEq.IsEmpty && (afterEq[0] is '\'' or '"'))
                    {
                        char q = afterEq[0];
                        int closeQ = afterEq[1..].IndexOf(q);
                        if (closeQ >= 0)
                        {
                            string valStr = afterEq.Slice(1, closeQ).ToString();
                            if (long.TryParse(valStr, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long intBtn))
                            {
                                RegisterButtonDescriptor(valStr, isInt: true, intBtn, valStr);
                            }
                            else
                            {
                                RegisterButtonDescriptor(valStr, isInt: false, 0L, valStr);
                            }
                        }
                    }
                }
            }

            span = span[(idx + tagEnd + 1)..];
            idx = span.IndexOf("<button", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SyncLineCount()
    {
        if (FastVariables is not null)
        {
            FastVariables.ContextLineCount = ConsoleBuffer.LineCount;
        }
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
