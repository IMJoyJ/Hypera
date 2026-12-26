using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Database.Sqlite;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Input.State;
using Hypera.Libretro.Audio;
using Hypera.Libretro.Input;
using Hypera.Libretro.Native;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using SkiaSharp;

namespace Hypera.Libretro.Core;

/// <summary>
/// Platform-agnostic libretro core engine hosting a single isolated <see cref="EmueraEngine"/> instance,
/// deterministic 60 Hz frame pacing, 48 kHz stereo PCM audio mixing (WAV/MP3/OGG), dual-mode gamepad
/// navigation (D-Pad spatial focus + left-stick virtual mouse), absolute pointer/touch gestures,
/// Skia on-screen keyboard with optional Windows native IME popup, and <c>.hss</c> save states.
/// </summary>
public sealed partial class HyperaLibretroCore : IDisposable
{
    public const double TargetFps = 60.0;
    public const int AudioSampleRate = 48_000;
    public const int AudioFramesPerTick = AudioSampleRate / 60; // Exact 800 frames @ 60 Hz

    private const int DefaultBaseWidth = 800;
    private const int DefaultBaseHeight = 600;
    private const int DefaultMaxWidth = 1920;
    private const int DefaultMaxHeight = 1080;
    private const double FrameDurationMs = 1000.0 / TargetFps;

    private readonly ILibretroHostCallbacks _host;
    private readonly CoreOptions _options = new();
    private readonly DirectionalRepeater _dpadRepeater = new(channelCount: 4);
    private readonly DirectionalRepeater _scrollRepeater = new(channelCount: 2);
    private readonly PointerGestureTracker _pointerTracker = new();
    private readonly ConcurrentQueue<KeyEventItem> _pendingKeyEvents = new();
    private readonly StringBuilder _inputBuffer = new();
    private readonly float[] _audioMixFloat = new float[AudioFramesPerTick * 2];
    private readonly short[] _audioMixPcm16 = new short[AudioFramesPerTick * 2];
    private readonly List<IDisposable> _sessionResources = [];

    private OskSession _osk = new(EmbeddedOskCandidateEngine.Shared);
    private string? _configuredImeOverrideDir;

    private string? _loadedGamePath;
    private string? _activeSaveDirectory;
    private HyperaGameHost? _gameHost;
    private CrossPlatformAudioMixer? _audioMixer;
    private SkiaFrameCompositor? _compositor;
    private SKSurface? _frameSurface;
    private SKTypeface? _uiTypeface;
    private int _surfaceWidth;
    private int _surfaceHeight;
    private uint _reportedMaxWidth = DefaultMaxWidth;
    private uint _reportedMaxHeight = DefaultMaxHeight;
    private int _lastReportedBaseWidth;
    private int _lastReportedBaseHeight;

    private ConsoleScene? _lastRenderedScene;
    private ConsoleScene? _frozenRedrawScene;
    private HtmlButtonContext? _hoveredButton;
    private int? _hoveredCbgButtonValue;
    private ConsoleFocusableTarget? _focusedTarget;
    private int _focusedTargetScrollOffset = -1;
    private PointerControlMode _controlMode = PointerControlMode.None;
    private float _virtualCursorX = DefaultBaseWidth * 0.5f;
    private float _virtualCursorY = DefaultBaseHeight * 0.5f;
    private bool _cursorInteractive;
    private bool _hostPointerInside;
    private float _rightStickScrollAccum;
    private int _rightStickLastSign;

    private uint _prevJoypadBits;
    private bool _prevMouseLeft;
    private bool _prevMouseRight;
    private bool _prevMouseMiddle;
    private bool _rightButtonSkipHeld;
    private bool _touchSkipHeld;
    private bool _gamepadSkipHeld;
    private bool _bButtonSkipHeld;
    private bool _bConsumedByCancel;

    private long _frameIndex;
    private double _elapsedMs;
    private double _awaitResumeAtMs;
    private double _timeoutDeadlineAtMs;
    private bool _hasTimeoutDeadline;
    private long _trackedGenerationId = -1;
    private long _autoPopupHandledGeneration = -1;
    private long _pendingAutoImeGeneration = -1;
    private int _pendingAutoImeDelayFrames;
    private long _lastObservedFlushSeq = -1;
    private long _lastPaintedConsoleVersion = -1;
    private long _lastPaintedGraphicsVersion = -1;
    private long _lastPaintedSpriteVersion = -1;
    private double _lastAnimationRedrawMs;
    private double _lastTimeoutCountdownMs;
    private double _lastPaintElapsedMs;
    private bool _visualDirty = true;
    private bool _hasSubmittedAnyFrame;
    private bool _pendingAutoFocus;
    private bool _terminalNotified;
    private bool _disposed;

    // Epoch-keyed .hss save-state cache: avoids re-running expensive ExportSaveState() when
    // frontends poll retro_serialize_size() -> retro_serialize() (or rewind) while VM state is unchanged.
    private long _vmStateEpoch;
    private byte[]? _cachedSaveStateBytes;
    private long _cachedSaveStateEpoch = -1;
    private long _cachedSaveStateLastAccessFrame = -1;
    private long _lastSerializeFrame = -1;
    private int _rapidSerializeBurstCount;
    private bool _rewindWarningShown;

    public HyperaLibretroCore(ILibretroHostCallbacks host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    public EmueraEngine? Engine => _gameHost?.Engine;
    public CoreOptions Options => _options;
    public OskSession OnScreenKeyboard => _osk;
    public PointerControlMode ControlMode => _controlMode;
    public ConsoleFocusableTarget? FocusedTarget => _focusedTarget;
    public LogicalPoint VirtualCursorPosition => new(_virtualCursorX, _virtualCursorY);
    public string PendingInputText => _inputBuffer.ToString();
    public bool IsGameLoaded => _gameHost is not null;
    public int CurrentSurfaceWidth => _surfaceWidth;
    public int CurrentSurfaceHeight => _surfaceHeight;
    public long FrameIndex => _frameIndex;

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _options.RefreshFrom(_host.GetVariable);
        ConfigureOskForSystemDirectory();
    }

    public void SetControllerPortDevice(uint port, uint device)
    {
        if (port == 0)
        {
            _host.Log(LibretroAbi.LogDebug, $"[Hypera] Port 0 device set to {device}.");
        }
    }

    public bool LoadGame(string path) =>
        LoadGameCore(path, baseHepReadOptions: null, baseBytecodeReadOptions: null);

    internal bool LoadGameWithBaseReadOptions(
        string path,
        HepReadOptions? baseHepReadOptions = null,
        BytecodeReadOptions? baseBytecodeReadOptions = null) =>
        LoadGameCore(path, baseHepReadOptions, baseBytecodeReadOptions);

    private bool LoadGameCore(
        string path,
        HepReadOptions? baseHepReadOptions,
        BytecodeReadOptions? baseBytecodeReadOptions)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        UnloadGame();

        if (!_host.SetPixelFormat(LibretroAbi.PixelFormatXrgb8888))
        {
            _host.Log(LibretroAbi.LogError, "[Hypera] Frontend rejected required RETRO_PIXEL_FORMAT_XRGB8888.");
            return false;
        }

        _host.SetSerializationQuirks(
            LibretroAbi.SerializationQuirkIncomplete |
            LibretroAbi.SerializationQuirkCoreVariableSize |
            LibretroAbi.SerializationQuirkMustInitialize);

        _options.RefreshFrom(_host.GetVariable);
        ConfigureOskForSystemDirectory();

        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            _host.Log(LibretroAbi.LogError, $"[Hypera] Content path does not exist: '{fullPath}'.");
            return false;
        }

        string saveDir = ResolveSaveDirectory(fullPath);
        Directory.CreateDirectory(saveDir);

        HepReadOptions hepReadOptions = _options.CreateHepReadOptions(baseHepReadOptions);
        BytecodeReadOptions bytecodeReadOptions = _options.CreateBytecodeReadOptions(baseBytecodeReadOptions);

        var owned = new List<IDisposable>();
        try
        {
            (IVirtualFileSystem vfs, BytecodeModule? preloadedModule) = OpenContentVfs(
                fullPath,
                owned,
                hepReadOptions,
                bytecodeReadOptions);
            var mixer = new CrossPlatformAudioMixer(
                vfs,
                sampleRate: AudioSampleRate,
                extraDecoders: AudioDecoderFactory.CreateExtraDecoders())
            {
                MasterVolume = _options.MasterAudioVolume,
            };
            owned.Add(mixer);

            PluginResolution pluginResolution = ResolveLibretroPlugins(vfs, fullPath, saveDir);
            var libretroStorage = new WritableSaveDirectory(saveDir);

            var loadOptions = new HyperaGameLoadOptions
            {
                SaveDirectory = saveDir,
                WritableStorage = libretroStorage,
                AudioBackend = mixer,
                DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                UsePrebuiltBytecode = true,
                AutoStartSystemFlow = true,
                MaxSpriteCacheBytes = (long)_options.SpriteCacheBudgetMb * 1024L * 1024L,
                HepReadOptions = hepReadOptions,
                BytecodeReadOptions = bytecodeReadOptions,
                Plugins = pluginResolution.Packages,
                PluginPolicy = PluginPolicy.Default,
                Capabilities = new PluginCapabilities
                {
                    Storage = new PluginFileStorage(libretroStorage),
                },
                HostEnvironment = new HyperaEnvironment("libretro", PluginsAllowed: true, NetworkAllowed: false),
            };

            HyperaGameHost gameHost = HyperaGameHost.LoadFromVfs(
                vfs,
                ownsVfs: false,
                options: loadOptions,
                preloadedModule: preloadedModule);
            owned.Add(gameHost);

            if (gameHost.Engine.MaxUndoSteps <= 0)
            {
                gameHost.Engine.MaxUndoSteps = 32;
            }

            RegisterFallbackSystemFonts(gameHost.Engine.Fonts);

            var compositor = new SkiaFrameCompositor(gameHost.Engine.Fonts, gameHost.Engine.Glyphs);
            owned.Add(compositor);

            _sessionResources.AddRange(owned);
            _loadedGamePath = fullPath;
            _activeSaveDirectory = saveDir;
            _gameHost = gameHost;
            _audioMixer = mixer;
            _compositor = compositor;
            _uiTypeface = ResolveUiTypeface(gameHost.Engine.Fonts, owned);

            ResetTransientRuntimeState();

            LogicalViewport vp = gameHost.Engine.Viewport;
            int w = Math.Max(1, vp.LogicalWidth);
            int h = Math.Max(1, vp.LogicalHeight);
            _reportedMaxWidth = (uint)Math.Max(w, DefaultMaxWidth);
            _reportedMaxHeight = (uint)Math.Max(h, DefaultMaxHeight);
            _lastReportedBaseWidth = w;
            _lastReportedBaseHeight = h;
            _virtualCursorX = w * 0.5f;
            _virtualCursorY = h * 0.5f;
            EnsureFrameSurface(w, h);

            _host.RegisterInputDescriptors();
            _host.Log(
                LibretroAbi.LogInfo,
                $"[Hypera] Loaded '{Path.GetFileName(fullPath)}' ({w}x{h}, prebuilt={gameHost.LoadedFromPrebuiltBytecode}, saves='{saveDir}').");

            // Advance one initial slice so the title screen is ready on frame 0.
            AdvanceEngineSlice(fromUserInput: false);
            return true;
        }
        catch (ResourceLimitExceededException limitEx)
        {
            DisposeOwnedResources(owned);
            ReportSoftLimitRejection(limitEx.Context, fullPath);
            return false;
        }
        catch (InvalidDataException dataEx) when (IsLegacyBytecodeVersionException(dataEx, out string? detectedVersion))
        {
            DisposeOwnedResources(owned);
            ReportLegacyBytecodeRejection(dataEx, fullPath, detectedVersion);
            return false;
        }
        catch
        {
            DisposeOwnedResources(owned);
            throw;
        }
    }

    private static void DisposeOwnedResources(List<IDisposable> owned)
    {
        for (int i = owned.Count - 1; i >= 0; i--)
        {
            try { owned[i].Dispose(); } catch { }
        }
    }

    private void ReportSoftLimitRejection(ResourceLimitPromptContext ctx, string contentFullPath)
    {
        string entryDisplay = !string.IsNullOrWhiteSpace(ctx.EntryPath) ? ctx.EntryPath : "(archive total)";
        string packageDisplay = !string.IsNullOrWhiteSpace(ctx.PackagePath) ? ctx.PackagePath : contentFullPath;
        string ratioDisplay = FormatCompressionRatio(ctx.CompressionRatio, ctx.CompressedBytes, ctx.UncompressedBytes);
        string limitDisplay = FormatLimitValue(ctx.LimitBytesOrCount, ctx.UnitLabel);
        string actualDisplay = FormatLimitValue(ctx.ActualBytesOrCount, ctx.UnitLabel);
        string fingerprintSuffix = !string.IsNullOrWhiteSpace(ctx.PackageFingerprint)
            ? $", fingerprint={ctx.PackageFingerprint}"
            : string.Empty;

        string logMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"[Hypera] Package blocked by soft resource limit ({ctx.Kind}): package='{packageDisplay}', entry='{entryDisplay}', " +
            $"compressed={ctx.CompressedBytes:N0} B, uncompressed={ctx.UncompressedBytes:N0} B, ratio={ratioDisplay}, " +
            $"limit={limitDisplay}, actual={actualDisplay}{fingerprintSuffix}. " +
            $"Set core option '{CoreOptions.KeyAllowLargePackage}' to 'enabled' to allow trusted large packages.");

        string osdMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"Hypera soft limit ({ctx.Kind}): {actualDisplay} > {limitDisplay} (ratio {ratioDisplay}). Enable '{CoreOptions.KeyAllowLargePackage}' in Core Options.");

        _host.Log(LibretroAbi.LogError, logMessage);
        _host.ShowOsdMessage(osdMessage, LibretroAbi.LogError, 6000, 3);
    }

    private void ReportLegacyBytecodeRejection(InvalidDataException ex, string contentFullPath, string? detectedVersion)
    {
        string foundVer = string.IsNullOrWhiteSpace(detectedVersion) ? "?" : detectedVersion;
        ushort expectedVer = BytecodeModuleHeader.CurrentVersion;
        string logMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"[Hypera] Incompatible legacy .heb bytecode in '{contentFullPath}' (found v{foundVer}, expected HEB v{expectedVer}). " +
            $"Recompile/repackage the game for HEB v{expectedVer}. Detail: {ex.Message}");
        string osdMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"Hypera: Legacy HEB v{foundVer} bytecode requires recompile/repack for HEB v{expectedVer}.");

        _host.Log(LibretroAbi.LogError, logMessage);
        _host.ShowOsdMessage(osdMessage, LibretroAbi.LogError, 6000, 3);
    }

    private static bool IsLegacyBytecodeVersionException(InvalidDataException ex, out string? detectedVersion)
    {
        const string prefix = "Unsupported .heb bytecode format version ";
        string message = ex.Message ?? string.Empty;
        int idx = message.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            detectedVersion = null;
            return false;
        }

        int start = idx + prefix.Length;
        int end = start;
        while (end < message.Length && char.IsDigit(message[end]))
        {
            end++;
        }

        detectedVersion = end > start ? message[start..end] : null;
        return true;
    }

    private static string FormatCompressionRatio(double ratio, long compressedBytes, long uncompressedBytes)
    {
        if (double.IsPositiveInfinity(ratio) || (uncompressedBytes > 0 && compressedBytes <= 0))
        {
            return "inf";
        }

        if (double.IsNaN(ratio) || (uncompressedBytes <= 0 && compressedBytes <= 0))
        {
            return "N/A";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{ratio:0.00}x");
    }

    private static string FormatLimitValue(long value, string unitLabel)
    {
        if (string.Equals(unitLabel, "bytes", StringComparison.OrdinalIgnoreCase))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value:N0} B");
        }

        return string.IsNullOrWhiteSpace(unitLabel)
            ? string.Create(CultureInfo.InvariantCulture, $"{value:N0}")
            : string.Create(CultureInfo.InvariantCulture, $"{value:N0} {unitLabel}");
    }

    public void UnloadGame()
    {
        InvalidatePendingSaveState();
        _osk.Close();
        _inputBuffer.Clear();
        while (_pendingKeyEvents.TryDequeue(out _)) { }

        _frameSurface?.Dispose();
        _frameSurface = null;
        _surfaceWidth = 0;
        _surfaceHeight = 0;
        _uiTypeface = null;

        for (int i = _sessionResources.Count - 1; i >= 0; i--)
        {
            try { _sessionResources[i].Dispose(); } catch { }
        }

        _sessionResources.Clear();
        _gameHost = null;
        _audioMixer = null;
        _compositor = null;
        _loadedGamePath = null;
        _activeSaveDirectory = null;
        _lastRenderedScene = null;
        _frozenRedrawScene = null;
        _hoveredButton = null;
        _hoveredCbgButtonValue = null;
        _focusedTarget = null;
        _focusedTargetScrollOffset = -1;
        ResetRightStickScroll();
        _hasSubmittedAnyFrame = false;
        _visualDirty = true;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(_loadedGamePath))
        {
            return;
        }

        string path = _loadedGamePath;
        InvalidatePendingSaveState();
        if (LoadGame(path))
        {
            _host.ShowOsdMessage("Hypera: Game reset", LibretroAbi.LogInfo, 1800, 1);
        }
    }

    public void EnqueueKeyboardEvent(bool down, uint keycode, uint character, ushort modifiers)
    {
        if (!_disposed)
        {
            _pendingKeyEvents.Enqueue(new KeyEventItem(down, keycode, character, modifiers));
        }
    }

    internal RetroSystemAvInfo GetSystemAvInfo()
    {
        LogicalViewport vp = _gameHost?.Engine.Viewport ?? LogicalViewport.Default;
        uint w = (uint)Math.Max(1, vp.LogicalWidth);
        uint h = (uint)Math.Max(1, vp.LogicalHeight);
        _reportedMaxWidth = Math.Max(w, _reportedMaxWidth);
        _reportedMaxHeight = Math.Max(h, _reportedMaxHeight);
        return new RetroSystemAvInfo
        {
            Geometry = new RetroGameGeometry
            {
                BaseWidth = w,
                BaseHeight = h,
                MaxWidth = _reportedMaxWidth,
                MaxHeight = _reportedMaxHeight,
                AspectRatio = (float)w / h,
            },
            Timing = new RetroSystemTiming
            {
                Fps = TargetFps,
                SampleRate = AudioSampleRate,
            },
        };
    }

    public void RunFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _frameIndex++;
        _elapsedMs += FrameDurationMs;
        ExpireStaleSaveStateCacheIfIdle();

        if (_host.CheckVariablesUpdated())
        {
            ApplyUpdatedCoreOptions();
        }

        _host.PollInput();

        if (_gameHost is not { Engine: { } engine })
        {
            EmitBlankFrame();
            EmitAudioSlice();
            return;
        }

        engine.ElapsedAnimationMs = (long)_elapsedMs;

        bool hadUserInput = ProcessDeferredAutoIme(engine);
        if (ProcessAllInputs(engine))
        {
            hadUserInput = true;
        }

        AdvanceEngineSlice(fromUserInput: hadUserInput);
        SyncAutoOskAndIme(engine);
        UpdateGeometryIfChanged(engine.Viewport);
        RenderAndSubmitFrame(engine);
        EmitAudioSlice();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnloadGame();
    }

    private void ApplyUpdatedCoreOptions()
    {
        bool prevOutline = _options.ShowFocusOutline;
        PointerCursorMode prevCursor = _options.PointerCursor;
        _options.RefreshFrom(_host.GetVariable);
        _osk.NativeImeAvailable = Win32TextInputDialog.IsSupported && _options.Win32ImeDialog != Win32ImeDialogMode.Disabled;
        if (_audioMixer is not null)
        {
            _audioMixer.MasterVolume = _options.MasterAudioVolume;
        }

        if (prevOutline != _options.ShowFocusOutline || prevCursor != _options.PointerCursor)
        {
            _visualDirty = true;
        }
    }

    private void ResetTransientRuntimeState()
    {
        _lastRenderedScene = null;
        _frozenRedrawScene = null;
        _hoveredButton = null;
        _hoveredCbgButtonValue = null;
        _focusedTarget = null;
        _focusedTargetScrollOffset = -1;
        _controlMode = PointerControlMode.None;
        _cursorInteractive = false;
        _hostPointerInside = false;
        ResetRightStickScroll();
        _prevJoypadBits = 0;
        _prevMouseLeft = false;
        _prevMouseRight = false;
        _prevMouseMiddle = false;
        _rightButtonSkipHeld = false;
        _touchSkipHeld = false;
        _gamepadSkipHeld = false;
        _bButtonSkipHeld = false;
        _bConsumedByCancel = false;
        _dpadRepeater.Reset();
        _scrollRepeater.Reset();
        _pointerTracker.Reset();
        _inputBuffer.Clear();
        _osk.Close();
        while (_pendingKeyEvents.TryDequeue(out _)) { }

        _elapsedMs = 0.0;
        _awaitResumeAtMs = 0.0;
        _timeoutDeadlineAtMs = 0.0;
        _hasTimeoutDeadline = false;
        _trackedGenerationId = -1;
        _autoPopupHandledGeneration = -1;
        _pendingAutoImeGeneration = -1;
        _pendingAutoImeDelayFrames = 0;
        _lastObservedFlushSeq = _gameHost?.Engine.RedrawFlushSequence ?? -1;
        _lastPaintedConsoleVersion = -1;
        _lastPaintedGraphicsVersion = -1;
        _lastPaintedSpriteVersion = -1;
        _lastAnimationRedrawMs = 0.0;
        _lastTimeoutCountdownMs = 0.0;
        _lastPaintElapsedMs = 0.0;
        _visualDirty = true;
        _hasSubmittedAnyFrame = false;
        _pendingAutoFocus = false;
        _terminalNotified = false;
        _vmStateEpoch++;
        InvalidatePendingSaveState();
        _lastSerializeFrame = -1;
        _rapidSerializeBurstCount = 0;
        _rewindWarningShown = false;
    }

    private void AdvanceEngineSlice(bool fromUserInput)
    {
        if (_gameHost is not { Engine: { } engine })
        {
            return;
        }

        engine.IsMouseSkip = _rightButtonSkipHeld || _touchSkipHeld || _gamepadSkipHeld || _bButtonSkipHeld;
        bool skipActive = engine.IsMouseSkip || engine.IsMessageSkip;

        if (fromUserInput || skipActive)
        {
            _awaitResumeAtMs = 0.0;
        }
        else if (_awaitResumeAtMs > 0.0 && _elapsedMs >= _awaitResumeAtMs)
        {
            _awaitResumeAtMs = 0.0;
        }

        bool stepped = false;
        if (_awaitResumeAtMs == 0.0)
        {
            long budgetTicks = (long)(_options.StepBudgetMs * (Stopwatch.Frequency / 1000.0));
            long deadline = Stopwatch.GetTimestamp() + budgetTicks;
            int batches = 0;

            while (batches < 4096)
            {
                if (engine.Status == EngineStepStatus.WaitingInput && engine.PendingInputRequest is { } pendingReq)
                {
                    bool canAutoSkip = (engine.IsMouseSkip || engine.IsMessageSkip) && pendingReq.CanSkipWithMessageSkip;
                    if (canAutoSkip)
                    {
                        ClearTrackedTimeout();
                        engine.SubmitInput(new InputResponse(
                            pendingReq.GenerationId,
                            IsTimeout: pendingReq.Kind == InputRequestKind.TimedWait));
                        stepped = true;
                    }
                    else if (IsInstantNonInteractiveTimeout(pendingReq))
                    {
                        ClearTrackedTimeout();
                        engine.SubmitInput(new InputResponse(pendingReq.GenerationId, IsTimeout: true));
                        stepped = true;
                    }
                    else if (_trackedGenerationId == pendingReq.GenerationId &&
                             _hasTimeoutDeadline &&
                             _elapsedMs >= _timeoutDeadlineAtMs)
                    {
                        ClearTrackedTimeout();
                        engine.SubmitInput(new InputResponse(pendingReq.GenerationId, IsTimeout: true));
                        stepped = true;
                    }
                    else
                    {
                        break;
                    }
                }

                if (engine.Status == EngineStepStatus.WaitingAsync)
                {
                    if ((engine.IsMouseSkip || engine.IsMessageSkip) && engine.AsyncWait?.CanSkip == true)
                    {
                        engine.SkipAsyncWait();
                    }

                    if (!engine.WhenAsyncReady().IsCompleted)
                    {
                        break;
                    }
                }

                if (engine.Status is not (EngineStepStatus.Running or EngineStepStatus.Yielded or EngineStepStatus.WaitingAsync))
                {
                    break;
                }

                long flushBefore = engine.RedrawFlushSequence;
                engine.Step();
                batches++;
                stepped = true;

                if (engine.Status == EngineStepStatus.Yielded)
                {
                    long awaitMs = engine.LastAwaitMilliseconds;
                    bool skipNow = engine.IsMouseSkip || engine.IsMessageSkip;
                    if (awaitMs > 1 && !skipNow)
                    {
                        _awaitResumeAtMs = _elapsedMs + awaitMs;
                        break;
                    }

                    if (engine.CurrentRedrawMode == 0 &&
                        engine.RedrawFlushSequence != flushBefore &&
                        !skipNow &&
                        _elapsedMs - _lastPaintElapsedMs >= FrameDurationMs)
                    {
                        break;
                    }
                }

                if (Stopwatch.GetTimestamp() >= deadline)
                {
                    break;
                }
            }
        }

        if (stepped)
        {
            _vmStateEpoch++;
            InvalidatePendingSaveState();
            engine.ConsoleBuffer.ScrollOffsetLines = 0;

            bool flushRequested = engine.RedrawFlushSequence != _lastObservedFlushSeq;
            bool isTerminalOrWait = engine.Status is EngineStepStatus.WaitingInput or EngineStepStatus.Faulted or EngineStepStatus.Completed;
            bool isTimedAwait = engine.Status == EngineStepStatus.Yielded && _awaitResumeAtMs > 0.0;
            bool visualsChanged =
                engine.ConsoleBuffer.VisualMutationVersion != _lastPaintedConsoleVersion ||
                engine.Graphics.GlobalMutationVersion != _lastPaintedGraphicsVersion ||
                engine.Sprites.GlobalMutationVersion != _lastPaintedSpriteVersion;

            if (isTerminalOrWait || flushRequested || isTimedAwait)
            {
                ClearHoverAndFocusState(engine);
                _lastObservedFlushSeq = engine.RedrawFlushSequence;
                _frozenRedrawScene = null;
                _lastRenderedScene = null;
                _visualDirty = true;
                if (engine.Status == EngineStepStatus.WaitingInput && _controlMode == PointerControlMode.Focus)
                {
                    _pendingAutoFocus = true;
                }
            }
            else if (engine.CurrentRedrawMode == 0)
            {
                _frozenRedrawScene ??= _lastRenderedScene;
            }
            else if (visualsChanged && _elapsedMs - _lastPaintElapsedMs >= 50.0)
            {
                ClearHoverAndFocusState(engine);
                _frozenRedrawScene = null;
                _lastRenderedScene = null;
                _visualDirty = true;
            }
        }

        if (SyncWaitingInputDeadline(engine, out bool newlyTracked))
        {
            if (newlyTracked)
            {
                _frozenRedrawScene = null;
                _lastObservedFlushSeq = engine.RedrawFlushSequence;
                _lastTimeoutCountdownMs = _elapsedMs;
                _visualDirty = true;
                if (_controlMode == PointerControlMode.Focus)
                {
                    _pendingAutoFocus = true;
                }
            }
            else if (_hasTimeoutDeadline && _elapsedMs - _lastTimeoutCountdownMs >= 100.0)
            {
                _lastTimeoutCountdownMs = _elapsedMs;
                long remMs = Math.Max(0L, (long)Math.Ceiling(_timeoutDeadlineAtMs - _elapsedMs));
                if (engine.UpdateTimedInputCountdown(remMs))
                {
                    _frozenRedrawScene = null;
                    _lastRenderedScene = null;
                    _visualDirty = true;
                }
            }
        }

        int animeInterval = Math.Max(33, engine.AnimeTimerIntervalMs);
        if (!_visualDirty &&
            engine.CurrentRedrawMode != 0 &&
            _elapsedMs - _lastAnimationRedrawMs >= animeInterval &&
            _lastRenderedScene is { } currentScene &&
            currentScene.ContainsAnimatedSprites(engine.Sprites))
        {
            _visualDirty = true;
        }

        if (!_terminalNotified && engine.Status == EngineStepStatus.Faulted)
        {
            _terminalNotified = true;
            string err = engine.FaultException?.Message ?? "Engine faulted";
            _host.Log(LibretroAbi.LogError, $"[Hypera] Runtime fault: {err}");
            _host.ShowOsdMessage($"Hypera fault: {err}", LibretroAbi.LogError, 5000, 3);
        }
        else if (!_terminalNotified && engine.Status == EngineStepStatus.Completed)
        {
            _terminalNotified = true;
            _host.Log(LibretroAbi.LogInfo, "[Hypera] Game execution completed (QUIT).");
            _host.ShowOsdMessage("Hypera: Game ended (QUIT)", LibretroAbi.LogInfo, 3000, 1);
        }
    }

    private bool SyncWaitingInputDeadline(EmueraEngine engine, out bool newlyTracked)
    {
        newlyTracked = false;
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            ClearTrackedTimeout();
            return false;
        }

        if (_trackedGenerationId == req.GenerationId)
        {
            return true;
        }

        _trackedGenerationId = req.GenerationId;
        newlyTracked = true;
        if (req.TimeoutMilliseconds is long timeoutMs && timeoutMs > 0)
        {
            _hasTimeoutDeadline = true;
            _timeoutDeadlineAtMs = _elapsedMs + timeoutMs;
        }
        else
        {
            _hasTimeoutDeadline = false;
            _timeoutDeadlineAtMs = 0.0;
        }

        return true;
    }

    private void ClearTrackedTimeout()
    {
        _trackedGenerationId = -1;
        _hasTimeoutDeadline = false;
        _timeoutDeadlineAtMs = 0.0;
    }

    private static bool IsInstantNonInteractiveTimeout(InputRequest req) =>
        req.TimeoutMilliseconds is > 0 and <= 10 &&
        !req.DisplayTime &&
        string.IsNullOrEmpty(req.TimeoutMessage) &&
        (req.ActiveButtons is null || req.ActiveButtons.Count == 0) &&
        req.Kind is InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString or InputRequestKind.TimedWait;

    private unsafe void EmitAudioSlice()
    {
        if (_audioMixer is not null)
        {
            _audioMixer.MixFloat32Interleaved(_audioMixFloat);
            for (int i = 0; i < _audioMixFloat.Length; i++)
            {
                float s = Math.Clamp(_audioMixFloat[i], -1f, 1f);
                _audioMixPcm16[i] = (short)MathF.Round(s * 32767f);
            }
        }
        else
        {
            Array.Clear(_audioMixPcm16);
        }

        fixed (short* ptr = _audioMixPcm16)
        {
            _host.SubmitAudioBatch(ptr, AudioFramesPerTick);
        }
    }

    private string ResolveSaveDirectory(string contentFullPath)
    {
        string stem = Directory.Exists(contentFullPath)
            ? new DirectoryInfo(contentFullPath).Name
            : Path.GetFileNameWithoutExtension(contentFullPath);
        string sanitized = SanitizeFolderName(stem);

        string? frontendSaveDir = _host.GetSaveDirectory();
        if (!string.IsNullOrWhiteSpace(frontendSaveDir))
        {
            string trimmed = frontendSaveDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            return string.Equals(leaf, "hypera", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(trimmed, sanitized)
                : Path.Combine(trimmed, "hypera", sanitized);
        }

        string? parentDir = Path.GetDirectoryName(contentFullPath);
        return Path.Combine(string.IsNullOrWhiteSpace(parentDir) ? Environment.CurrentDirectory : parentDir, "sav");
    }

    private static string SanitizeFolderName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "default";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string cleaned = sb.ToString().Trim('.', ' ');
        return cleaned.Length == 0 ? "default" : cleaned;
    }

    private static (IVirtualFileSystem Vfs, BytecodeModule? PreloadedModule) OpenContentVfs(
        string fullPath,
        List<IDisposable> owned,
        HepReadOptions hepReadOptions,
        BytecodeReadOptions bytecodeReadOptions)
    {
        if (Directory.Exists(fullPath))
        {
            var dirVfs = new PhysicalDirectoryVfs(fullPath);
            owned.Add(dirVfs);
            return (dirVfs, null);
        }

        string ext = Path.GetExtension(fullPath);
        if (ext.Equals(".hep", StringComparison.OrdinalIgnoreCase))
        {
            var hepVfs = new HepArchiveVfs(fullPath, options: hepReadOptions);
            owned.Add(hepVfs);
            return (hepVfs, null);
        }

        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var zipVfs = new ZipArchiveVfs(fullPath, options: hepReadOptions);
            owned.Add(zipVfs);
            return (zipVfs, null);
        }

        if (ext.Equals(".heb", StringComparison.OrdinalIgnoreCase))
        {
            using FileStream fs = File.OpenRead(fullPath);
            BytecodeModule module = BytecodeSerializer.Deserialize(
                fs,
                bytecodeReadOptions,
                verify: bytecodeReadOptions.VerifyBytecode);
            string dir = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
            var dirVfs = new PhysicalDirectoryVfs(dir);
            owned.Add(dirVfs);
            return (dirVfs, module);
        }

        throw new NotSupportedException($"Unsupported content extension '{ext}'. Expected .hep, .heb, or .zip.");
    }

    private void ConfigureOskForSystemDirectory()
    {
        string? sysDir = _host.GetSystemDirectory();
        string? imeDir = string.IsNullOrWhiteSpace(sysDir)
            ? null
            : Path.Combine(sysDir, "hypera", "ime");

        if (!string.Equals(_configuredImeOverrideDir, imeDir, StringComparison.OrdinalIgnoreCase))
        {
            _configuredImeOverrideDir = imeDir;
            IOskCandidateEngine engine = imeDir is not null
                ? new EmbeddedOskCandidateEngine(overrideDirectories: [imeDir])
                : EmbeddedOskCandidateEngine.Shared;
            IReadOnlyList<string> existingPresets = [.. _osk.Presets];
            _osk = new OskSession(engine);
            if (existingPresets.Count > 0)
            {
                _osk.SetPresets(existingPresets);
            }
        }

        _osk.NativeImeAvailable = Win32TextInputDialog.IsSupported && _options.Win32ImeDialog != Win32ImeDialogMode.Disabled;
        LoadPresetsFromSystemDirectory();
    }

    private void LoadPresetsFromSystemDirectory()
    {
        string? sysDir = _host.GetSystemDirectory();
        if (string.IsNullOrWhiteSpace(sysDir))
        {
            return;
        }

        string presetsPath = Path.Combine(sysDir, "hypera", "presets.txt");
        if (File.Exists(presetsPath))
        {
            _osk.LoadPresetsFromFile(presetsPath);
            _host.Log(LibretroAbi.LogDebug, $"[Hypera] Loaded {_osk.Presets.Count} OSK preset(s) from '{presetsPath}'.");
        }
    }

    private PluginResolution ResolveLibretroPlugins(IVirtualFileSystem vfs, string fullContentPath, string saveDir)
    {
        var sources = new List<PluginSource>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool saveIsGameDir = Directory.Exists(fullContentPath) &&
            string.Equals(
                Path.GetFullPath(saveDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(fullContentPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        if (!saveIsGameDir)
        {
            string localPlugins = Path.GetFullPath(Path.Combine(saveDir, "plugins"));
            if (seenDirs.Add(localPlugins))
            {
                sources.Add(PluginSource.FromDirectory(localPlugins));
            }
        }

        string? sysDir = _host.GetSystemDirectory();
        if (!string.IsNullOrWhiteSpace(sysDir))
        {
            string globalPlugins = Path.GetFullPath(Path.Combine(sysDir, "hypera", "plugins"));
            if (seenDirs.Add(globalPlugins))
            {
                sources.Add(PluginSource.FromDirectory(globalPlugins));
            }
        }

        sources.Add(PluginSource.FromPackage(vfs, "plugins"));

        PluginSettings settings = PluginSettings.Empty;
        string settingsPath = Path.Combine(saveDir, "plugins.json");
        bool loadedExisting = false;
        bool parseFailed = false;
        if (File.Exists(settingsPath))
        {
            try
            {
                if (PluginSettings.TryParse(File.ReadAllBytes(settingsPath), settingsPath, out PluginSettings parsed, out _))
                {
                    settings = parsed;
                    loadedExisting = true;
                }
                else
                {
                    parseFailed = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                parseFailed = true;
            }
        }

        PluginCatalog catalog = PluginCatalog.Scan(sources);
        PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, settings, PluginPolicy.Default);

        if (!parseFailed && !resolution.Settings.Equals(settings) && (loadedExisting || !catalog.Plugins.IsEmpty))
        {
            try
            {
                File.WriteAllBytes(settingsPath, resolution.Settings.ToUtf8Json());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (!resolution.Packages.IsEmpty)
        {
            _host.Log(LibretroAbi.LogInfo, $"[Hypera] Linked {resolution.Packages.Length} native .hpx plugin(s).");
        }

        return resolution;
    }

    private void RegisterFallbackSystemFonts(FontRegistry fontRegistry)
    {
        string? sysDir = _host.GetSystemDirectory();
        if (string.IsNullOrWhiteSpace(sysDir))
        {
            return;
        }

        string fontsDir = Path.Combine(sysDir, "hypera", "fonts");
        if (!Directory.Exists(fontsDir))
        {
            return;
        }

        try
        {
            using var fallbackVfs = new PhysicalDirectoryVfs(fontsDir);
            int loaded = fontRegistry.RegisterFromVfs(fallbackVfs, string.Empty);
            if (loaded > 0)
            {
                _host.Log(LibretroAbi.LogInfo, $"[Hypera] Registered {loaded} fallback font face(s) from '{fontsDir}'.");
            }
        }
        catch (Exception ex)
        {
            _host.Log(LibretroAbi.LogWarn, $"[Hypera] Failed to load fallback fonts from '{fontsDir}': {ex.Message}");
        }
    }

    private static SKTypeface? ResolveUiTypeface(FontRegistry fonts, List<IDisposable> owned)
    {
        string[] candidates = ["Meiryo", "Yu Gothic UI", "Microsoft YaHei UI", "Noto Sans CJK JP", "Segoe UI", "DejaVu Sans"];
        foreach (string family in candidates)
        {
            SKTypeface? tf = SKFontManager.Default.MatchFamily(family);
            if (tf is not null)
            {
                owned.Add(tf);
                return tf;
            }
        }

        return fonts.ResolveTypeface(null);
    }
}
