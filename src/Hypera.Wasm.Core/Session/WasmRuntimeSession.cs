using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Platform.Plugins;
using Hypera.Platform.Services;
using Hypera.Plugins;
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
        WasmSessionOptions options,
        PluginPolicy effectivePluginPolicy,
        PluginCatalog pluginCatalog,
        PluginResolution pluginResolution,
        string? pluginWarning)
    {
        Host = host;
        _audioTracker = audioTracker;
        _writableStorage = writableStorage;
        _options = options;
        EffectivePluginPolicy = effectivePluginPolicy;
        PluginCatalog = pluginCatalog;
        PluginResolution = pluginResolution;
        PluginWarning = pluginWarning;
        _customFonts = DiscoverCustomFonts(host.FileSystem);
        Host.Engine.MaxUndoSteps = Math.Max(0, options.MaxUndoSteps);
    }

    public HyperaGameHost Host { get; }
    public EmueraEngine Engine => Host.Engine;
    public InMemoryWritableStorage WritableStorage => _writableStorage;
    public WebAudioTracker AudioTracker => _audioTracker;
    public IReadOnlyList<SessionFontDescriptor> CustomFonts => _customFonts;
    public PluginPolicy EffectivePluginPolicy { get; }
    public PluginCatalog PluginCatalog { get; }
    public PluginResolution PluginResolution { get; }
    public string? PluginWarning { get; }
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
        var vfs = new ZipArchiveVfs(
            zipStream,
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
            (PluginPolicy pluginPolicy, PluginCatalog pluginCatalog, PluginResolution pluginResolution, string? pluginWarning) =
                ResolvePluginsForVfs(vfs, opts);

            PluginCapabilities effectiveCapabilities = opts.PluginCapabilities is { } supplied
                ? supplied with { Storage = supplied.Storage ?? (opts.AllowPluginStorage ? new PluginFileStorage(writableStorage) : null) }
                : new PluginCapabilities
                {
                    Storage = opts.AllowPluginStorage ? new PluginFileStorage(writableStorage) : null,
                };

            var loadOptions = new HyperaGameLoadOptions
            {
                WritableStorage = writableStorage,
                AudioBackend = audioTracker,
                GlyphRasterizer = opts.GlyphRasterizer,
                UsePrebuiltBytecode = true,
                AutoStartSystemFlow = opts.AutoStartSystemFlow,
                RandomSeed = opts.RandomSeed,
                IsDebugMode = opts.IsDebugMode,
                MaxSpriteCacheBytes = Math.Max(4L * 1024 * 1024, opts.MaxSpriteCacheBytes),
                HepReadOptions = BuildHepReadOptions(opts),
                BytecodeReadOptions = BuildBytecodeReadOptions(opts),
                Plugins = pluginResolution.Packages,
                PluginPolicy = pluginPolicy,
                PluginConfig = opts.PluginConfig,
                Capabilities = effectiveCapabilities,
                DeclarePluginInstructions = opts.DeclarePluginInstructions,
                HostEnvironment = new HyperaEnvironment(
                    "browser",
                    PluginsAllowed: pluginPolicy.AllowPlugins,
                    NetworkAllowed: effectiveCapabilities.Network is not null),
            };

            HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs, loadOptions);
            var session = new WasmRuntimeSession(
                host,
                audioTracker,
                writableStorage,
                opts,
                pluginPolicy,
                pluginCatalog,
                pluginResolution,
                pluginWarning);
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

    public Task WhenAsyncReady(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Host.Engine.WhenAsyncReady(cancellationToken);
    }

    public bool SkipAsyncWait()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Host.Engine.SkipAsyncWait();
    }

    public void UpdatePluginConfig(PluginConfigValues values)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(values);
        Host.Engine.PluginConfig = values;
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
        else if (enabled &&
                 EffectiveStatus == EngineStepStatus.WaitingAsync &&
                 Host.Engine.AsyncWait?.CanSkip == true)
        {
            ClearFaultNotice();
            if (Host.Engine.SkipAsyncWait())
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
        (ConsoleHitTestResult hit, InputHitTestSlots hitSlots, bool submitted, _) = HitTestAndClickWithScene(
            logicalX,
            logicalY,
            mouseButton,
            submitIfInteractive,
            includeDynamicAssetVersions: false);
        return (hit, hitSlots, submitted);
    }

    public (ConsoleHitTestResult HitTest, InputHitTestSlots Slots, bool InputSubmitted, ConsoleScene PreClickScene) HitTestAndClickWithScene(
        float logicalX,
        float logicalY,
        int mouseButton = 0,
        bool submitIfInteractive = true,
        bool includeDynamicAssetVersions = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EmueraEngine engine = Host.Engine;
        long effectiveElapsedMs = _animationClock.ElapsedMilliseconds;
        engine.ElapsedAnimationMs = effectiveElapsedMs;
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene(
            elapsedAnimationMs: effectiveElapsedMs,
            includeDynamicAssetVersions: includeDynamicAssetVersions);
        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
            scene,
            logicalX,
            logicalY,
            engine.Graphics,
            engine.Sprites);
        int normalizedButton = InputHitTestSlots.NormalizeMouseButton(mouseButton, defaultToLeft: false);
        InputHitTestSlots hitSlots = hit.ToInputHitTestSlots(normalizedButton);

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

        return (hit, hitSlots, submitted, scene);
    }

    public bool UpdatePointerHover(float logicalX, float logicalY, bool isInsideViewport = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EmueraEngine engine = Host.Engine;
        if (!isInsideViewport)
        {
            if (!string.IsNullOrEmpty(engine.HoveredButtonValue))
            {
                engine.HoveredButtonValue = string.Empty;
                return true;
            }

            return false;
        }

        int nextX = (int)MathF.Floor(logicalX);
        int nextY = (int)MathF.Floor(logicalY);
        string nextHovered = string.Empty;

        if (engine.Options.UseMouse)
        {
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
            ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
                scene,
                logicalX,
                logicalY,
                engine.Graphics,
                engine.Sprites);
            nextHovered = hit.ActiveButton is { IsButton: true } btn
                ? btn.StringValue
                : hit.ActiveCbgButton is { IsButton: true } cbg
                    ? cbg.ButtonValue.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
        }

        bool changed = engine.MouseX != nextX ||
                       engine.MouseY != nextY ||
                       !string.Equals(engine.HoveredButtonValue, nextHovered, StringComparison.Ordinal);

        engine.MouseX = nextX;
        engine.MouseY = nextY;
        engine.HoveredButtonValue = nextHovered;
        return changed;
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

            if (status is EngineStepStatus.WaitingInput or EngineStepStatus.WaitingAsync or EngineStepStatus.Completed)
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

    private static (PluginPolicy Policy, PluginCatalog Catalog, PluginResolution Resolution, string? Warning) ResolvePluginsForVfs(
        IVirtualFileSystem vfs,
        WasmSessionOptions opts)
    {
        IPluginTrustProvider? trustProvider = TryLoadTrustBundle(opts, out string? warning);
        var policy = new PluginPolicy
        {
            AllowPlugins = opts.AllowPlugins,
            AllowShipped = opts.AllowShippedPlugins,
            AutoEnableNewPlugins = opts.AutoEnableNewPlugins,
            Conflicts = opts.StrictPluginConflicts ? PluginConflictPolicy.Refuse : PluginConflictPolicy.Override,
            Trust = trustProvider,
            RequireVerified = opts.RequireVerifiedPlugins,
        };

        PluginSettings settings = opts.PluginSettings ?? PluginSettings.Empty;
        if (!policy.AllowPlugins)
        {
            return (policy, new PluginCatalog([], []), new PluginResolution([], [], settings), warning);
        }

        var foundById = new SortedDictionary<string, List<PluginCandidate>>(StringComparer.Ordinal);
        var broken = ImmutableArray.CreateBuilder<PluginLoadResult>();

        // 1. External in-memory .hpx archives (higher priority than shipped)
        if (opts.ExternalPluginArchives is { Count: > 0 })
        {
            var externalLoaded = new List<PluginPackage>();
            foreach ((string location, byte[] bytes) in opts.ExternalPluginArchives)
            {
                if (bytes is null || bytes.Length == 0)
                {
                    continue;
                }

                string loc = string.IsNullOrWhiteSpace(location) ? "external.hpx" : location;
                using var ms = new MemoryStream(bytes, writable: false);
                PluginLoadResult res = PluginPackage.Open(ms, loc);
                if (res.Package is { } pkg)
                {
                    externalLoaded.Add(pkg);
                }
                else
                {
                    broken.Add(res);
                }
            }

            foreach (PluginPackage pkg in externalLoaded
                .OrderByDescending(static p => p.Version)
                .ThenBy(static p => p.Location, StringComparer.Ordinal))
            {
                if (!foundById.TryGetValue(pkg.Id, out List<PluginCandidate>? copies))
                {
                    foundById.Add(pkg.Id, copies = []);
                }

                copies.Add(new PluginCandidate(pkg, IsShipped: false));
            }
        }

        // 2. Shipped plugins inside the mounted VFS
        if (policy.AllowShipped)
        {
            PluginCatalog shippedCatalog = PluginCatalog.Scan([PluginSource.FromPackage(vfs, "plugins")]);
            broken.AddRange(shippedCatalog.Broken);
            foreach (PluginCandidate c in shippedCatalog.Plugins)
            {
                foreach (PluginCandidate copy in c.Others.Prepend(c))
                {
                    if (!foundById.TryGetValue(copy.Package.Id, out List<PluginCandidate>? copies))
                    {
                        foundById.Add(copy.Package.Id, copies = []);
                    }

                    copies.Add(copy);
                }
            }
        }

        var mergedCandidates = ImmutableArray.CreateBuilder<PluginCandidate>(foundById.Count);
        foreach (List<PluginCandidate> copies in foundById.Values)
        {
            mergedCandidates.Add(copies[0] with { Others = [.. copies.Skip(1)] });
        }

        var catalog = new PluginCatalog(mergedCandidates.ToImmutable(), broken.ToImmutable());
        PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, settings, policy);
        return (policy, catalog, resolution, warning);
    }

    private static IPluginTrustProvider? TryLoadTrustBundle(WasmSessionOptions opts, out string? warning)
    {
        warning = null;
        if (opts.PluginTrustBundleBytes is not { Length: > 0 })
        {
            if (!opts.UseOfficialTrustDefaults)
            {
                return null;
            }

            PluginTrustLoadResult floor = OfficialPluginTrustDefaults.OpenBundledFloorBundle();
            if (floor.Bundle is null)
            {
                warning = floor.Problem is { } diag
                    ? $"{diag.Code}: {diag.FormatMessage(HyperaLocalizer.Default)}"
                    : "Failed to verify bundled official plugin trust document.";
                return null;
            }

            PluginTrustBundle floorBundle = floor.Bundle;
            if (opts.PluginAuthorKeys is { Count: > 0 })
            {
                foreach (byte[] authorKey in opts.PluginAuthorKeys)
                {
                    if (authorKey is { Length: > 0 })
                    {
                        floorBundle = floorBundle.WithPublicKey(authorKey);
                    }
                }
            }

            return floorBundle;
        }

        if (opts.PluginTrustRootKeys is not { Count: > 0 })
        {
            warning = "PluginTrustBundleBytes was supplied without any PluginTrustRootKeys.";
            return null;
        }

        try
        {
            IEnumerable<ReadOnlyMemory<byte>> roots = opts.PluginTrustRootKeys
                .Where(static k => k is { Length: > 0 })
                .Select(static k => new ReadOnlyMemory<byte>(k));
            PluginTrustLoadResult load = PluginTrustBundle.Open(opts.PluginTrustBundleBytes, roots);
            if (load.Bundle is null)
            {
                warning = load.Problem is { } diag
                    ? $"{diag.Code}: {diag.FormatMessage(HyperaLocalizer.Default)}"
                    : "Failed to verify plugin trust bundle.";
                return null;
            }

            PluginTrustBundle bundle = load.Bundle;
            if (opts.PluginAuthorKeys is { Count: > 0 })
            {
                foreach (byte[] authorKey in opts.PluginAuthorKeys)
                {
                    if (authorKey is { Length: > 0 })
                    {
                        bundle = bundle.WithPublicKey(authorKey);
                    }
                }
            }

            return bundle;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException or InvalidDataException)
        {
            warning = $"Failed to load plugin trust bundle: {ex.Message}";
            return null;
        }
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
        int normalizedButton = InputHitTestSlots.NormalizeMouseButton(hitSlots.MouseButton, defaultToLeft: true);
        InputHitTestSlots mouseSlots = hitSlots.MouseButton == normalizedButton
            ? hitSlots
            : hitSlots with { MouseButton = normalizedButton };

        if (pending.Kind == InputRequestKind.MouseClick)
        {
            long? intVal = hit.ActiveButton is { IsButton: true, IsInteger: true } clickBtn
                ? clickBtn.IntValue
                : hit.ActiveCbgButton is { IsButton: true } clickCbg
                    ? clickCbg.ButtonValue
                    : 0L;
            string strVal = hit.ActiveButton is { IsButton: true } clickStrBtn
                ? clickStrBtn.StringValue
                : string.Empty;
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: intVal,
                StringValue: strVal,
                HitTest: mouseSlots);
        }

        if (pending.Kind == InputRequestKind.AnyKey ||
            (pending.Kind == InputRequestKind.TimedWait && pending.CanSkipWithMessageSkip))
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: hit.HasCbgButtonMapHit ? hit.CbgButtonMapColor : 0L,
                StringValue: string.Empty,
                HitTest: mouseSlots);
        }

        if (pending.Kind == InputRequestKind.TimedWait)
        {
            return null;
        }

        bool allowedButton = normalizedButton == InputHitTestSlots.MouseButtonLeft ||
                             (pending.MouseExtended && InputHitTestSlots.ToMouseExtendedButtonCode(normalizedButton, defaultToLeft: false) != 0);
        if (!allowedButton || !pending.AllowMouseHitTest)
        {
            return null;
        }

        if (hit.ActiveButton is { IsButton: true } btn)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: btn.IsInteger ? btn.IntValue : null,
                StringValue: btn.StringValue,
                HitTest: mouseSlots);
        }

        if (hit.ActiveCbgButton is { IsButton: true } cbgBtn)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: cbgBtn.ButtonValue,
                StringValue: cbgBtn.ButtonValue.ToString(CultureInfo.InvariantCulture),
                HitTest: mouseSlots);
        }

        if (hit.HasCbgButtonMapHit)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: hit.CbgButtonMapColor,
                StringValue: hit.CbgButtonMapColor.ToString(CultureInfo.InvariantCulture),
                HitTest: mouseSlots);
        }

        if (hit.HasSrcMapHit)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                IntValue: hit.SrcMapColor,
                StringValue: hit.SrcMapColor.ToString(CultureInfo.InvariantCulture),
                HitTest: mouseSlots);
        }

        if (pending.MouseExtended)
        {
            return new InputResponse(
                GenerationId: pending.GenerationId,
                IsTimeout: false,
                HitTest: mouseSlots);
        }

        return null;
    }
}
