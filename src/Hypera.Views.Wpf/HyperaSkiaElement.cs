using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp.Views.WPF;

namespace Hypera.Views.Wpf;

public readonly record struct WpfLogicalPointerEventArgs(
    LogicalPoint Position,
    bool IsInsideViewport,
    MouseButton? ChangedButton,
    int WheelDelta = 0);

public readonly record struct WpfLogicalKeyInputEventArgs(
    Key Key,
    string? SubmittedText);

/// <summary>
/// DPI-aware WPF <see cref="SKElement"/> host rendering <see cref="ConsoleScene"/> and <see cref="DisplaySnapshot"/>
/// via <see cref="SkiaFrameCompositor"/>, driven by core frame-ready notifications, honoring <c>REDRAW 0</c>,
/// <c>AWAIT</c>, <c>TWAIT</c>/<c>TINPUT</c> timeouts, and <c>SpriteAnime</c> animation cadence.
/// </summary>
public partial class HyperaSkiaElement : SKElement, IDisposable
{
    private readonly SkiaFrameCompositor _compositor = new();
    private readonly DispatcherTimer _frameTimer;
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
    private bool _pendingHoverRefresh;
    private int _scrollbackOffset;
    private int _mouseWheelDeltaRemainder;
    private long _trackedGenerationId = -1;
    private long _lastObservedFlushSeq = -1;
    private long _timeoutDeadlineTimestamp;
    private bool _hasTimeoutDeadline;
    private long _awaitResumeTimestamp;
    private long _lastAnimationRedrawMs;
    private bool _wasOverlayTransitionActive;
    private long _lastPaintElapsedMs;
    private bool _isTicking;
    private bool _asyncWaitSubscribed;
    private bool _loopRequested;
    private bool _disposed;
    private TimeSpan _activeFrameInterval = TimeSpan.FromMilliseconds(16);

    public HyperaSkiaElement()
    {
        Focusable = true;
        IgnorePixelScaling = false;

        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _frameTimer.Tick += OnFrameTimerTick;
        Unloaded += OnUnloaded;
        InitializeInteractiveInput();
    }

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
            _pendingHoverRefresh = false;
            _asyncWaitSubscribed = false;
            _trackedGenerationId = -1;
            _lastObservedFlushSeq = _engine?.RedrawFlushSequence ?? -1;
            _timeoutDeadlineTimestamp = 0;
            _hasTimeoutDeadline = false;
            _awaitResumeTimestamp = 0;
            _lastPaintElapsedMs = 0;
            _wasOverlayTransitionActive = false;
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
                SyncWaitingInputDeadline(_engine, out _);
                if (_engine.Status == EngineStepStatus.Yielded &&
                    _engine.LastAwaitMilliseconds > 1 &&
                    !(_engine.IsMouseSkip || _engine.IsMessageSkip))
                {
                    _awaitResumeTimestamp = Stopwatch.GetTimestamp() +
                        (long)(_engine.LastAwaitMilliseconds * (Stopwatch.Frequency / 1000.0));
                }
            }

            Cursor = null;
            ResetInputControllerForEngineChange();
            UpdateFrameTimerState();
            InvalidateVisual();
        }
    }

    public SkiaFrameCompositor Compositor => _engineCompositor ?? _compositor;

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
            _compositor.ScreenFilter = next;
            if (_engineCompositor is not null)
            {
                _engineCompositor.ScreenFilter = next;
            }

            InvalidateVisual();
        }
    }

    public string? ScreenFilterCompileError => Compositor.ScreenFilterCompileError;
    public bool AutoSubmitEngineInput { get; set; } = true;
    public bool IsLoopRunning => _loopRequested;
    public string PendingInputText => _inputBuffer.ToString();

    public TimeSpan FrameInterval
    {
        get => _activeFrameInterval;
        set
        {
            _activeFrameInterval = value < TimeSpan.FromMilliseconds(4) ? TimeSpan.FromMilliseconds(4) : value;
            UpdateFrameTimerState();
        }
    }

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
                InvalidateVisual();
                return;
            }

            int fallbackClamped = Math.Max(0, value);
            if (_scrollbackOffset == fallbackClamped)
            {
                return;
            }

            _scrollbackOffset = fallbackClamped;
            ScrollbackChanged?.Invoke(this, _scrollbackOffset);
            InvalidateVisual();
        }
    }

    public event EventHandler<WpfLogicalPointerEventArgs>? LogicalPointerMoved;
    public event EventHandler<WpfLogicalPointerEventArgs>? LogicalPointerDown;
    public event EventHandler<WpfLogicalPointerEventArgs>? LogicalPointerUp;
    public event EventHandler<WpfLogicalPointerEventArgs>? LogicalPointerWheel;
    public event EventHandler<WpfLogicalKeyInputEventArgs>? KeyInputSubmitted;
    public event EventHandler<int>? ScrollbackChanged;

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
        InvalidateVisual();
    }

    /// <summary>
    /// Rolls back the attached engine to the previous <c>INPUT*</c> checkpoint, clearing pending
    /// input/timeout state and immediately repainting the WPF Skia canvas.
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

        _inputBuffer.Clear();
        _lastObservedEngineTextBoxText = engine.TextBoxText ?? string.Empty;
        _inputBuffer.Append(_lastObservedEngineTextBoxText);
        _lastSubmitWasTimeout = false;
        _isFocusDrivenHover = false;
        InvalidateTargetCache();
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
        ClearHoverState();
        _pendingHoverRefresh = true;
        SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
        UpdateFrameTimerState();
        InvalidateVisual();
        return true;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _loopRequested = false;
        DisposeInteractiveInput();
        if (_engine is not null)
        {
            _engine.FrameReady -= OnEngineFrameReady;
            _engine.ExecutionResumed -= OnEngineExecutionResumed;
        }

        StopLoop();
        _frameTimer.Tick -= OnFrameTimerTick;
        Unloaded -= OnUnloaded;
        _engineCompositor?.Dispose();
        _compositor.Dispose();
    }
}
