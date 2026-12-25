using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows.Forms;
using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp.Views.Desktop;

namespace Hypera.Views.WinForms;

public readonly record struct LogicalPointerEventArgs(
    LogicalPoint Position,
    bool IsInsideViewport,
    MouseButtons Button,
    int WheelDelta = 0);

public readonly record struct LogicalKeyInputEventArgs(
    Keys KeyCode,
    string? SubmittedText);

/// <summary>
/// DPI-aware WinForms <see cref="SKControl"/> host rendering full <see cref="ConsoleScene"/> frames
/// (custom VFS fonts, sprites, animated WebP/GIF, HTML_PRINT divs, CBG layers, SETBGIMAGE, and tooltips)
/// via <see cref="SkiaFrameCompositor"/>, performing pixel-accurate <see cref="ConsoleHitTester"/> hover/click
/// dispatch, driving a time-sliced non-blocking execution loop, and synchronizing scrollback &amp; keyboard input.
/// </summary>
public partial class HyperaSkiaControl : SKControl
{
    private readonly SkiaFrameCompositor _fallbackCompositor = new();
    private readonly System.Windows.Forms.Timer _frameTimer;
    private readonly Stopwatch _animationStopwatch = Stopwatch.StartNew();
    private readonly StringBuilder _inputBuffer = new();

    private EmueraEngine? _engine;
    private SkiaFrameCompositor? _engineCompositor;
    private ScreenFilterOptions _screenFilter = ScreenFilterOptions.Default;
    private DisplaySnapshot? _currentSnapshot;
    private ConsoleScene? _lastRenderedScene;
    private int _lastRenderedSceneScrollOffset = -1;
    private long _lastRenderedSceneConsoleVersion = -1;
    private ConsoleScene? _frozenRedrawScene;
    private HtmlButtonContext? _hoveredButton;
    private int? _hoveredCbgButtonValue;
    private int _lastSurfaceWidth;
    private int _lastSurfaceHeight;
    private int _scrollbackOffset;
    private int _mouseWheelDeltaRemainder;
    private long _trackedGenerationId = -1;
    private long _lastObservedFlushSeq = -1;
    private long _timeoutDeadlineTimestamp;
    private bool _hasTimeoutDeadline;
    private long _awaitResumeTimestamp;
    private long _lastAnimationRedrawMs;
    private bool _wasOverlayTransitionActive;
    private long _lastTimeoutCountdownMs;
    private long _lastPaintElapsedMs;
    private bool _autoSubmitEngineInput = true;
    private bool _focusOnMouseDown = true;
    private bool _isTicking;
    private bool _faultRaised;
    private bool _completionRaised;
    private bool _pendingHoverRefresh;
    private bool _continuationQueued;
    private bool _asyncWaitSubscribed;
    private long _lastPaintedConsoleVersion = -1;
    private long _lastPaintedGraphicsVersion = -1;
    private long _lastPaintedSpriteVersion = -1;
    private int _frameIntervalMs = 16;
    private int _maxStepSliceMs = 32;
    private bool _loopRequested;

    public HyperaSkiaControl()
    {
        SetStyle(ControlStyles.Selectable | ControlStyles.UserMouse, true);
        TabStop = true;

        _frameTimer = new System.Windows.Forms.Timer { Interval = _frameIntervalMs };
        _frameTimer.Tick += OnFrameTimerTick;
        _lastNotifiedUiState = CaptureInputUiState();
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public EmueraEngine? Engine
    {
        get => _engine;
        set
        {
            if (ReferenceEquals(_engine, value))
            {
                return;
            }

            if (_engine is not null)
            {
                _engine.FrameReady -= OnEngineFrameReady;
                _engine.ExecutionResumed -= OnEngineExecutionResumed;
            }

            _engineCompositor?.Dispose();
            _engineCompositor = null;

            _engine = value;
            InvalidateRenderedScene();
            _frozenRedrawScene = null;
            _hoveredButton = null;
            _hoveredCbgButtonValue = null;
            _trackedGenerationId = -1;
            _lastObservedFlushSeq = _engine?.RedrawFlushSequence ?? -1;
            _timeoutDeadlineTimestamp = 0;
            _hasTimeoutDeadline = false;
            _awaitResumeTimestamp = 0;
            _lastPaintElapsedMs = 0;
            _wasOverlayTransitionActive = false;
            _faultRaised = false;
            _completionRaised = false;
            _pendingHoverRefresh = false;
            _asyncWaitSubscribed = false;
            _continuationQueued = false;
            _lastPaintedConsoleVersion = -1;
            _lastPaintedGraphicsVersion = -1;
            _lastPaintedSpriteVersion = -1;
            _scrollbackOffset = 0;
            _mouseWheelDeltaRemainder = 0;
            _inputBuffer.Clear();

            if (_engine is not null)
            {
                _engineCompositor = new SkiaFrameCompositor(_engine.Fonts, _engine.Glyphs)
                {
                    ScreenFilter = _screenFilter,
                };
                _engine.ConsoleBuffer.ScrollOffsetLines = 0;
                _engine.FrameReady += OnEngineFrameReady;
                _engine.ExecutionResumed += OnEngineExecutionResumed;
                _animationStopwatch.Restart();
                _lastAnimationRedrawMs = 0;
                _wasOverlayTransitionActive = false;
                _lastTimeoutCountdownMs = 0;
                SyncWaitingInputDeadline(_engine, out _);
                if (_engine.Status == EngineStepStatus.Yielded &&
                    _engine.LastAwaitMilliseconds > 1 &&
                    !(_engine.IsMouseSkip || _engine.IsMessageSkip))
                {
                    _awaitResumeTimestamp = Stopwatch.GetTimestamp() +
                        (long)(_engine.LastAwaitMilliseconds * (Stopwatch.Frequency / 1000.0));
                }
            }

            Cursor = Cursors.Default;
            ResetInputControllerForEngineChange();
            UpdateFrameTimerState();
            Invalidate();
            ContentUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public SkiaFrameCompositor Compositor => _engineCompositor ?? _fallbackCompositor;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ScreenFilterOptions ScreenFilter
    {
        get => _screenFilter;
        set
        {
            ScreenFilterOptions next = value ?? ScreenFilterOptions.Default;
            if (Equals(_screenFilter, next))
            {
                return;
            }

            _screenFilter = next;
            _fallbackCompositor.ScreenFilter = next;
            if (_engineCompositor is not null)
            {
                _engineCompositor.ScreenFilter = next;
            }

            Invalidate();
        }
    }

    [Browsable(false)]
    public string? ScreenFilterCompileError => Compositor.ScreenFilterCompileError;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool AutoSubmitEngineInput
    {
        get => _autoSubmitEngineInput;
        set => _autoSubmitEngineInput = value;
    }

    /// <summary>
    /// When false, mouse clicks on the viewport do not steal keyboard focus from an external input TextBox
    /// (matching classic Emuera's always-focused input box behavior).
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool FocusOnMouseDown
    {
        get => _focusOnMouseDown;
        set
        {
            if (_focusOnMouseDown == value)
            {
                return;
            }

            _focusOnMouseDown = value;
            SetStyle(ControlStyles.Selectable, value);
            TabStop = value;
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int FrameIntervalMs
    {
        get => _frameIntervalMs;
        set
        {
            _frameIntervalMs = Math.Max(4, value);
            UpdateFrameTimerState();
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int MaxStepSliceMs
    {
        get => _maxStepSliceMs;
        set => _maxStepSliceMs = Math.Clamp(value, 2, 100);
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsLoopRunning => _loopRequested;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int MaxScrollbackOffset => _engine?.ConsoleBuffer.MaxScrollOffsetLines ?? 0;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ScrollbackOffset
    {
        get => _engine is not null ? _engine.ConsoleBuffer.ScrollOffsetLines : _scrollbackOffset;
        set
        {
            if (_engine is not null)
            {
                int clamped = Math.Clamp(value, 0, _engine.ConsoleBuffer.MaxScrollOffsetLines);
                if (_engine.ConsoleBuffer.ScrollOffsetLines == clamped && _scrollbackOffset == clamped)
                {
                    return;
                }

                _scrollbackOffset = clamped;
                _engine.ConsoleBuffer.ScrollOffsetLines = clamped;
                InvalidateRenderedScene();
                InvalidateTargetCache();
                RefreshFocusAndHoverAfterScroll(_engine);
                ScrollbackChanged?.Invoke(this, clamped);
                Invalidate();
                return;
            }

            int fallbackClamped = Math.Max(0, value);
            if (_scrollbackOffset == fallbackClamped)
            {
                return;
            }

            _scrollbackOffset = fallbackClamped;
            ScrollbackChanged?.Invoke(this, _scrollbackOffset);
            Invalidate();
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float DpiScale => DeviceDpi / 96f;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string PendingInputText => _inputBuffer.ToString();

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public long? RemainingTimeoutMs
    {
        get
        {
            if (!_hasTimeoutDeadline)
            {
                return null;
            }

            long remainingTicks = _timeoutDeadlineTimestamp - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
            {
                return 0L;
            }

            return (long)(remainingTicks * 1000.0 / Stopwatch.Frequency);
        }
    }

    public event EventHandler<LogicalPointerEventArgs>? LogicalPointerMoved;
    public event EventHandler<LogicalPointerEventArgs>? LogicalPointerDown;
    public event EventHandler<LogicalPointerEventArgs>? LogicalPointerUp;
    public event EventHandler<LogicalPointerEventArgs>? LogicalPointerWheel;
    public event EventHandler<LogicalKeyInputEventArgs>? KeyInputSubmitted;
    public event EventHandler<int>? ScrollbackChanged;
    public event EventHandler? ContentUpdated;
    public event EventHandler<Exception>? EngineFaulted;
    public event EventHandler? EngineRestartRequested;
    public event EventHandler? EngineCompleted;

    public void StartLoop()
    {
        _loopRequested = true;
        EnsureDefaultGamepadProviderIfNeeded();
        UpdateFrameTimerState();
    }

    public void StopLoop()
    {
        _loopRequested = false;
        UpdateFrameTimerState();
    }

    public void ScrollBy(int deltaLines) => ScrollbackOffset += deltaLines;

    public void ScrollToBottom() => ScrollbackOffset = 0;

    public void UpdateSnapshot(DisplaySnapshot snapshot)
    {
        _currentSnapshot = snapshot;
        Invalidate();
    }

    /// <summary>
    /// Rolls back the attached engine to the previous <c>INPUT*</c> checkpoint, clearing any fault/completion
    /// flags and immediately refreshing the Skia viewport.
    /// </summary>
    public bool TryUndoEngine()
    {
        if (_engine is not { CanUndo: true } engine)
        {
            return false;
        }

        if (!engine.TryUndo())
        {
            return false;
        }

        _faultRaised = false;
        _completionRaised = false;
        _trackedGenerationId = -1;
        _hasTimeoutDeadline = false;
        _timeoutDeadlineTimestamp = 0;
        _awaitResumeTimestamp = 0;
        _frozenRedrawScene = null;
        InvalidateRenderedScene();
        _scrollbackOffset = 0;
        _mouseWheelDeltaRemainder = 0;
        engine.ConsoleBuffer.ScrollOffsetLines = 0;
        _lastObservedFlushSeq = engine.RedrawFlushSequence;
        _inputBuffer.Clear();
        _lastObservedEngineTextBoxText = engine.TextBoxText ?? string.Empty;
        _inputBuffer.Append(_lastObservedEngineTextBoxText);
        _lastSubmitWasTimeout = false;
        _isFocusDrivenHover = false;
        InvalidateTargetCache();
        ClearHoverState();
        _pendingHoverRefresh = true;
        SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
        UpdateFrameTimerState();
        Invalidate();
        ContentUpdated?.Invoke(this, EventArgs.Empty);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _loopRequested = false;
            DisposeInteractiveInput();
            if (_engine is not null)
            {
                _engine.FrameReady -= OnEngineFrameReady;
                _engine.ExecutionResumed -= OnEngineExecutionResumed;
            }

            _frameTimer.Stop();
            _frameTimer.Tick -= OnFrameTimerTick;
            _frameTimer.Dispose();
            _engineCompositor?.Dispose();
            _fallbackCompositor.Dispose();
        }

        base.Dispose(disposing);
    }
}
