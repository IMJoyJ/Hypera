using System.Diagnostics;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;

namespace Hypera.Wasm.Session;

/// <summary>
/// Self-contained, single-instance headless Hypera runtime session designed for browser WebAssembly workers
/// and Blazor WebAssembly hosts. Has zero EF Core, SQLite, or native desktop UI dependencies while providing
/// full feature parity with desktop/server sessions (stackless stepping, structured scene &amp; focus targets,
/// Skia PNG/RGBA rendering, WebAudio state diffs, <c>.hss</c> save states, <c>.hrp</c> deterministic replay,
/// Live Variable Inspector/Scanner, Side Console, and incremental <see cref="InMemoryWritableStorage"/> sync).
/// </summary>
public sealed partial class WasmRuntimeSession : IDisposable
{
    private readonly WasmSessionOptions _options;
    private readonly WebAudioTracker _audioTracker;
    private readonly InMemoryWritableStorage _writableStorage;
    private readonly IReadOnlyList<SessionFontDescriptor> _customFonts;
    private readonly VariableScanSession _scanner = new();
    private readonly Stopwatch _animationClock = Stopwatch.StartNew();
    private readonly DateTime _createdAtUtc = DateTime.UtcNow;

    private long _frameSequence;
    private long _cachedFocusableFrameSeq = -1;
    private long _cachedFocusableButtonGen = -1;
    private int _cachedFocusableScrollOffset = -1;
    private IReadOnlyList<FocusableTargetDto> _cachedFocusableTargets = [];

    private bool _forceFaulted;
    private string? _faultOverrideMessage;
    private bool _lastFaultAutoRolledBack;
    private ReplayFaultSummary? _lastFaultSummary;
    private ReplayRecorder? _replayRecorder;
    private ReplayPlayer? _replayPlayer;
    private HyperaGameHost? _replayCleanHost;
    private bool _disposed;

    static WasmRuntimeSession()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private WasmRuntimeSession(
        HyperaGameHost host,
        WebAudioTracker audioTracker,
        InMemoryWritableStorage writableStorage,
        WasmSessionOptions options)
    {
        Host = host;
        _audioTracker = audioTracker;
        _writableStorage = writableStorage;
        _options = options;
        _customFonts = DiscoverCustomFonts(host.FileSystem);
        Host.Engine.MaxUndoSteps = Math.Max(0, options.MaxUndoSteps);
    }

    public HyperaGameHost Host { get; }
    public EmueraEngine Engine => Host.Engine;
    public InMemoryWritableStorage WritableStorage => _writableStorage;
    public WebAudioTracker AudioTracker => _audioTracker;
    public IReadOnlyList<SessionFontDescriptor> CustomFonts => _customFonts;
    public DateTime CreatedAtUtc => _createdAtUtc;
    public long FrameSequence => _frameSequence;
    public EngineStepStatus EffectiveStatus => _forceFaulted ? EngineStepStatus.Faulted : Host.Engine.Status;
    public string? EffectiveFaultMessage => _faultOverrideMessage ?? Host.Engine.FaultException?.Message;
    public bool LastFaultAutoRolledBack => _lastFaultAutoRolledBack;
    public string GameKey => Host.Engine.ComputeGameKey();
    public string GameTitle => Host.GameData.GameBase.Title;

    public static WasmRuntimeSession OpenHepStream(
        Stream hepStream,
        string rootDescription = "game.hep",
        bool leaveOpen = false,
        WasmSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(hepStream);
        WasmSessionOptions opts = options ?? new WasmSessionOptions();
        var vfs = new HepArchiveVfs(
            hepStream,
            rootDescription,
            leaveOpen,
            options: BuildHepReadOptions(opts));
        try
        {
            return OpenVfs(vfs, ownsVfs: true, opts);
        }
        catch
        {
            vfs.Dispose();
            throw;
        }
    }

    public static WasmRuntimeSession OpenZipStream(
        Stream zipStream,
        string rootDescription = "game.zip",
        bool leaveOpen = false,
        WasmSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        WasmSessionOptions opts = options ?? new WasmSessionOptions();
        var vfs = new ZipArchiveVfs(zipStream, rootDescription, leaveOpen);
        try
        {
            return OpenVfs(vfs, ownsVfs: true, opts);
        }
        catch
        {
            vfs.Dispose();
            throw;
        }
    }

    public static WasmRuntimeSession OpenVfs(
        IVirtualFileSystem vfs,
        bool ownsVfs = false,
        WasmSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        WasmSessionOptions opts = options ?? new WasmSessionOptions();

        var audioTracker = new WebAudioTracker();
        var writableStorage = new InMemoryWritableStorage(
            storageDescription: $"wasm://{vfs.RootDescription}",
            maxTotalBytes: opts.MaxStorageQuotaBytes > 0 ? opts.MaxStorageQuotaBytes : null);

        if (opts.InitialSaveFiles is { Count: > 0 })
        {
            foreach ((string relPath, byte[] bytes) in opts.InitialSaveFiles)
            {
                if (!string.IsNullOrWhiteSpace(relPath) && bytes is not null)
                {
                    writableStorage.SeedFile(relPath, bytes);
                }
            }
        }

        try
        {
            var loadOptions = new HyperaGameLoadOptions
            {
                WritableStorage = writableStorage,
                AudioBackend = audioTracker,
                UsePrebuiltBytecode = true,
                AutoStartSystemFlow = opts.AutoStartSystemFlow,
                RandomSeed = opts.RandomSeed,
                IsDebugMode = opts.IsDebugMode,
                MaxSpriteCacheBytes = Math.Max(4L * 1024 * 1024, opts.MaxSpriteCacheBytes),
                HepReadOptions = BuildHepReadOptions(opts),
                BytecodeReadOptions = BuildBytecodeReadOptions(opts),
                HostEnvironment = new HyperaEnvironment("browser"),
            };

            HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs, loadOptions);
            var session = new WasmRuntimeSession(host, audioTracker, writableStorage, opts);
            if (opts.AutoStartSystemFlow)
            {
                session.StepTurn();
            }

            return session;
        }
        catch
        {
            audioTracker.Dispose();
            throw;
        }
    }

    public EngineStepStatus StepTurn(int? maxInstructionsOverride = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (EffectiveStatus == EngineStepStatus.Faulted)
        {
            return EngineStepStatus.Faulted;
        }

        int budget = Math.Max(1, maxInstructionsOverride ?? _options.StepInstructionBudget);
        ExecuteWithBudget(budget);
        return EffectiveStatus;
    }

    public EngineStepStatus SubmitInput(InputResponse input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(input);

        if (EffectiveStatus == EngineStepStatus.Faulted)
        {
            return EngineStepStatus.Faulted;
        }

        if (Host.Engine.Status == EngineStepStatus.WaitingInput && Host.Engine.PendingInputRequest is not null)
        {
            ClearFaultNotice();
            Host.Engine.SubmitInput(input);
            if (Host.Engine.Status == EngineStepStatus.Running)
            {
                ExecuteWithBudget(_options.StepInstructionBudget);
            }
            else
            {
                BumpFrame();
            }
        }
        else if (Host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded)
        {
            ClearFaultNotice();
            ExecuteWithBudget(_options.StepInstructionBudget);
        }

        return EffectiveStatus;
    }

    public bool Undo()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Host.Engine.IsMouseSkip = false;
        if (!Host.Engine.TryUndo())
        {
            return false;
        }

        ClearFaultNotice();
        BumpFrame();
        return true;
    }

    public bool Scroll(int deltaLines, bool scrollToBottom = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        VirtualConsoleBuffer buffer = Host.Engine.ConsoleBuffer;
        int prev = buffer.ScrollOffsetLines;
        int next = scrollToBottom
            ? 0
            : (int)Math.Clamp((long)prev + deltaLines, 0L, buffer.MaxScrollOffsetLines);
        buffer.ScrollOffsetLines = next;
        if (buffer.ScrollOffsetLines != prev)
        {
            BumpFrame();
            return true;
        }

        return false;
    }

    public bool SetScrollOffset(int scrollOffsetLines)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        VirtualConsoleBuffer buffer = Host.Engine.ConsoleBuffer;
        int prev = buffer.ScrollOffsetLines;
        buffer.ScrollOffsetLines = Math.Clamp(scrollOffsetLines, 0, buffer.MaxScrollOffsetLines);
        if (buffer.ScrollOffsetLines != prev)
        {
            BumpFrame();
            return true;
        }

        return false;
    }

    public EngineStepStatus SetMessageSkip(bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Host.Engine.IsMouseSkip = enabled;

        if (enabled &&
            EffectiveStatus == EngineStepStatus.WaitingInput &&
            Host.Engine.PendingInputRequest is { CanSkipWithMessageSkip: true } pending)
        {
            ClearFaultNotice();
            Host.Engine.SubmitInput(new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: pending.Kind == InputRequestKind.TimedWait));

            if (Host.Engine.Status == EngineStepStatus.Running)
            {
                ExecuteWithBudget(_options.StepInstructionBudget);
            }
            else
            {
                BumpFrame();
            }
        }

        return EffectiveStatus;
    }

    public (ConsoleHitTestResult HitTest, InputHitTestSlots Slots, bool InputSubmitted) HitTestAndClick(
        float logicalX,
        float logicalY,
        int mouseButton = 0,
        bool submitIfInteractive = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EmueraEngine engine = Host.Engine;
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
            scene,
            logicalX,
            logicalY,
            engine.Graphics,
            engine.Sprites);
        InputHitTestSlots hitSlots = hit.ToInputHitTestSlots(mouseButton);

        bool submitted = false;
        if (submitIfInteractive &&
            EffectiveStatus != EngineStepStatus.Faulted &&
            engine.Status == EngineStepStatus.WaitingInput &&
            engine.PendingInputRequest is { } pending)
        {
            InputResponse? response = BuildClickInputResponse(pending, hit, hitSlots);
            if (response is not null)
            {
                ClearFaultNotice();
                engine.SubmitInput(response);
                submitted = true;
                if (engine.Status == EngineStepStatus.Running)
                {
                    ExecuteWithBudget(_options.StepInstructionBudget);
                }
                else
                {
                    BumpFrame();
                }
            }
        }

        return (hit, hitSlots, submitted);
    }

    public RuntimeSaveStateExport ExportSaveState(string? summary = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EmueraEngine engine = Host.Engine;
        byte[] hssBytes = engine.ExportSaveState(new SaveStateCaptureOptions
        {
            Summary = summary,
        });
        SaveStateMetadata metadata = SaveStateCodec.PeekMetadata(hssBytes);
        return new RuntimeSaveStateExport(hssBytes, metadata, engine.ComputeGameKey());
    }

    public SaveStateRestoreResult ImportSaveState(ReadOnlySpan<byte> hssBytes, bool pushUndo = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hssBytes.IsEmpty)
        {
            return new SaveStateRestoreResult(
                Succeeded: false,
                ErrorMessage: "Save state payload is empty.",
                FailureReason: SaveStateRestoreFailureReason.InvalidFormat);
        }

        SaveStateRestoreResult result = Host.Engine.ImportSaveState(
            hssBytes,
            new SaveStateRestoreOptions
            {
                PushUndoCheckpoint = pushUndo,
            });

        if (result.Succeeded)
        {
            Host.Engine.IsMouseSkip = false;
            ClearFaultNotice();
            BumpFrame();
        }

        return result;
    }

    public IReadOnlyList<(string RelativePath, byte[]? DataOrNullIfDeleted)> DrainDirtySaveChanges()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _writableStorage.DrainDirtyChanges();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeReplayResources();
        Host.Dispose();
        _audioTracker.Dispose();
    }

    private void ExecuteWithBudget(int maxInstructions)
    {
        EmueraEngine engine = Host.Engine;
        int remaining = Math.Max(1, maxInstructions);
        var sw = Stopwatch.StartNew();
        TimeSpan wallTimeout = TimeSpan.FromSeconds(5);

        while (remaining > 0)
        {
            int slice = Math.Min(WasmSessionOptions.DefaultStepSliceInstructions, remaining);
            engine.ElapsedAnimationMs = _animationClock.ElapsedMilliseconds;
            EngineStepStatus status = engine.Step(slice);
            int executed = Math.Max(1, engine.LastStepInstructionCount);

            if (status is EngineStepStatus.WaitingInput or EngineStepStatus.Completed)
            {
                break;
            }

            if (status == EngineStepStatus.Faulted)
            {
                string msg = FormatEngineFaultMessage(engine);
                HandleFaultOrTimeout(msg);
                break;
            }

            if (status == EngineStepStatus.Yielded)
            {
                break;
            }

            remaining -= executed;
            if (remaining <= 0 || sw.Elapsed >= wallTimeout)
            {
                string msg = $"Execution aborted: turn exceeded step budget ({maxInstructions}) or timeout ({wallTimeout.TotalMilliseconds:F0} ms).";
                HandleFaultOrTimeout(msg);
                break;
            }
        }

        BumpFrame();
    }

    private void HandleFaultOrTimeout(string faultMessage)
    {
        EmueraEngine engine = Host.Engine;
        _lastFaultSummary = MinimalReproExporter.CaptureFaultSummary(engine);
        engine.IsMouseSkip = false;

        if (_options.AutoRollbackOnError && engine.CanUndo && engine.TryUndo())
        {
            _forceFaulted = false;
            _faultOverrideMessage = faultMessage;
            _lastFaultAutoRolledBack = true;
            return;
        }

        _forceFaulted = true;
        _faultOverrideMessage = faultMessage;
        _lastFaultAutoRolledBack = false;
    }

    private void ClearFaultNotice()
    {
        _forceFaulted = false;
        _faultOverrideMessage = null;
        _lastFaultAutoRolledBack = false;
    }

    private void BumpFrame()
    {
        _frameSequence++;
        _cachedFocusableFrameSeq = -1;
        _cachedFocusableButtonGen = -1;
        _cachedFocusableScrollOffset = -1;
    }

    private static HepReadOptions BuildHepReadOptions(WasmSessionOptions opts) =>
        new()
        {
            SoftLimitApprovalCallback = opts.SoftLimitApprovalCallback ?? (opts.AllowLargePackage ? static _ => true : null),
        };

    private static BytecodeReadOptions BuildBytecodeReadOptions(WasmSessionOptions opts) =>
        new()
        {
            // Browser/WASM workers must decode strictly single-threaded to avoid ThreadPool stalls.
            MaxDecodeParallelism = 1,
            SoftLimitApprovalCallback = opts.SoftLimitApprovalCallback ?? (opts.AllowLargePackage ? static _ => true : null),
        };

    private static string FormatEngineFaultMessage(EmueraEngine engine)
    {
        string baseMsg = engine.FaultException?.Message ?? "Runtime execution faulted.";
        if (engine.CallStack.Count > 0)
        {
            CallFrame top = engine.CallStack[^1];
            int pc = Math.Max(0, top.ProgramCounter - 1);
            if (engine.Module.SourceMap.TryLookup(pc, out SourceLocation loc))
            {
                return $"{baseMsg} (at {loc.DisplayName}:{loc.LineNo})";
            }
        }

        return baseMsg;
    }

    private static InputResponse? BuildClickInputResponse(
        InputRequest pending,
        ConsoleHitTestResult hit,
        InputHitTestSlots hitSlots)
    {
        if (hit.ActiveButton is { IsButton: true } btn)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: btn.IsInteger ? btn.IntValue : null,
                StringValue: btn.StringValue,
                HitTest: hitSlots);
        }

        if (hit.ActiveCbgButton is { IsButton: true } cbgBtn)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: cbgBtn.ButtonValue,
                StringValue: cbgBtn.ButtonValue.ToString(CultureInfo.InvariantCulture),
                HitTest: hitSlots);
        }

        if (pending.Kind is InputRequestKind.MouseClick or InputRequestKind.AnyKey or InputRequestKind.TimedWait)
        {
            InputHitTestSlots mouseSlots = hitSlots.MouseButton == 0
                ? hitSlots with { MouseButton = 1 }
                : hitSlots;
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: hit.HasCbgButtonMapHit ? hit.CbgButtonMapColor : 0L,
                StringValue: string.Empty,
                HitTest: mouseSlots);
        }

        if (hit.HasCbgButtonMapHit)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: hit.CbgButtonMapColor,
                StringValue: hit.CbgButtonMapColor.ToString(CultureInfo.InvariantCulture),
                HitTest: hitSlots);
        }

        if (hit.HasSrcMapHit)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: hit.SrcMapColor,
                StringValue: hit.SrcMapColor.ToString(CultureInfo.InvariantCulture),
                HitTest: hitSlots);
        }

        return null;
    }
}
