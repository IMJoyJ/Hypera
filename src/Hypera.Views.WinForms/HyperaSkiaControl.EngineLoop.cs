using System.Diagnostics;
using System.Windows.Forms;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Views.WinForms;

public partial class HyperaSkiaControl
{
    private void OnFrameTimerTick(object? sender, EventArgs e)
    {
        if (_engine is null || !_loopRequested)
        {
            if (IsCapturingBinding)
            {
                PollGamepadSlice(allowPump: false);
            }

            UpdateFrameTimerState();
            return;
        }

        PumpEngineSlice(fromUserInput: false);
    }

    private void PumpEngineSlice(bool fromUserInput)
    {
        if (_isTicking || _engine is not { } engine)
        {
            return;
        }

        _isTicking = true;
        try
        {
            long nowTs = Stopwatch.GetTimestamp();
            long elapsedMs = _animationStopwatch.ElapsedMilliseconds;
            engine.ElapsedAnimationMs = elapsedMs;

            bool needsRepaint = false;

            // Safety guard: release right-mouse skip if released outside our control (preserving keyboard/gamepad skip).
            if (!fromUserInput && (Control.MouseButtons & MouseButtons.Right) == 0)
            {
                _inputCommandScratch.Clear();
                _inputController.HandlePointerRightButtonUp(_inputCommandScratch);
                if (_inputCommandScratch.Count > 0)
                {
                    ExecuteInputCommands(_inputCommandScratch, allowPump: false, out _);
                }

                if (engine.IsMouseSkip && !_inputController.IsMessageSkipActive)
                {
                    engine.IsMouseSkip = false;
                }
            }

            if (!fromUserInput && PollGamepadSlice(allowPump: false))
            {
                needsRepaint = true;
            }

            bool skipActive = engine.IsMouseSkip || engine.IsMessageSkip;
            if (fromUserInput || skipActive)
            {
                _awaitResumeTimestamp = 0;
            }
            else if (_awaitResumeTimestamp > 0 && nowTs >= _awaitResumeTimestamp)
            {
                _awaitResumeTimestamp = 0;
            }

            bool contentChanged = false;
            bool stepped = false;
            bool autoAdvanced = false;

            if (_awaitResumeTimestamp == 0)
            {
                long sliceDeadline = nowTs + (long)(_maxStepSliceMs * (Stopwatch.Frequency / 1000.0));
                int batches = 0;

                while (batches < 4096)
                {
                    if (engine.Status == EngineStepStatus.WaitingInput && engine.PendingInputRequest is { } pendingReq)
                    {
                        bool canAutoSkip = (engine.IsMouseSkip || engine.IsMessageSkip) && pendingReq.CanSkipWithMessageSkip;
                        if (canAutoSkip)
                        {
                            _timeoutDeadlineTimestamp = 0;
                            _hasTimeoutDeadline = false;
                            _trackedGenerationId = -1;
                            engine.SubmitInput(new InputResponse(
                                pendingReq.GenerationId,
                                IsTimeout: pendingReq.Kind == InputRequestKind.TimedWait));
                            stepped = true;
                            autoAdvanced = true;
                        }
                        else if (IsInstantNonInteractiveTimeout(pendingReq))
                        {
                            // Ultra-short non-displayed TINPUT (e.g. "TINPUT 1,0,0,\"\"" in @BREAK_BUTTON):
                            // complete within the current frame slice instead of stalling 15.6ms on WM_TIMER per call.
                            _timeoutDeadlineTimestamp = 0;
                            _hasTimeoutDeadline = false;
                            _trackedGenerationId = -1;
                            _lastSubmitWasTimeout = true;
                            engine.SubmitInput(new InputResponse(pendingReq.GenerationId, IsTimeout: true));
                            stepped = true;
                        }
                        else if (_trackedGenerationId == pendingReq.GenerationId &&
                                 _hasTimeoutDeadline &&
                                 Stopwatch.GetTimestamp() >= _timeoutDeadlineTimestamp)
                        {
                            _timeoutDeadlineTimestamp = 0;
                            _hasTimeoutDeadline = false;
                            _trackedGenerationId = -1;
                            _lastSubmitWasTimeout = true;
                            engine.SubmitInput(new InputResponse(pendingReq.GenerationId, IsTimeout: true));
                            stepped = true;
                            autoAdvanced = true;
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
                            // Explicit timed AWAIT (e.g. AWAIT 100 / AWAIT 1000): present now and resume after delay.
                            _awaitResumeTimestamp = Stopwatch.GetTimestamp() +
                                (long)(awaitMs * (Stopwatch.Frequency / 1000.0));
                            break;
                        }

                        // Under REDRAW 0, honor explicit flush banners (e.g. "初回検索中 5%") at most once per frame interval
                        // so progress updates appear cleanly without stalling fast AWAIT 1 loops for 16-31ms per iteration.
                        if (engine.CurrentRedrawMode == 0 &&
                            engine.RedrawFlushSequence != flushBefore &&
                            !skipNow &&
                            elapsedMs - _lastPaintElapsedMs >= _frameIntervalMs)
                        {
                            break;
                        }
                    }

                    if (Stopwatch.GetTimestamp() >= sliceDeadline)
                    {
                        break;
                    }
                }
            }

            if (stepped)
            {
                int targetScroll = (autoAdvanced || skipActive)
                    ? 0
                    : Math.Clamp(engine.ConsoleBuffer.ScrollOffsetLines, 0, engine.ConsoleBuffer.MaxScrollOffsetLines);
                if (engine.ConsoleBuffer.ScrollOffsetLines != targetScroll || _scrollbackOffset != targetScroll)
                {
                    _scrollbackOffset = targetScroll;
                    engine.ConsoleBuffer.ScrollOffsetLines = targetScroll;
                    InvalidateRenderedScene();
                    InvalidateTargetCache();
                    ScrollbackChanged?.Invoke(this, targetScroll);
                }

                bool flushRequested = engine.RedrawFlushSequence != _lastObservedFlushSeq;
                bool isTerminalOrWait = engine.Status is EngineStepStatus.WaitingInput or EngineStepStatus.WaitingAsync or EngineStepStatus.Faulted or EngineStepStatus.Completed;
                bool isTimedAwait = engine.Status == EngineStepStatus.Yielded && _awaitResumeTimestamp > 0;
                bool visualsChanged =
                    engine.ConsoleBuffer.VisualMutationVersion != _lastPaintedConsoleVersion ||
                    engine.Graphics.GlobalMutationVersion != _lastPaintedGraphicsVersion ||
                    engine.Sprites.GlobalMutationVersion != _lastPaintedSpriteVersion;

                if (isTerminalOrWait || flushRequested || isTimedAwait)
                {
                    _isFocusDrivenHover = false;
                    InvalidateTargetCache();
                    ClearHoverState();
                    _lastObservedFlushSeq = engine.RedrawFlushSequence;
                    _frozenRedrawScene = null;
                    InvalidateRenderedScene();
                    needsRepaint = true;
                    contentChanged = true;
                    if (engine.Status == EngineStepStatus.WaitingInput)
                    {
                        _pendingHoverRefresh = true;
                    }
                }
                else if (engine.CurrentRedrawMode == 0)
                {
                    // Honor REDRAW 0: keep the last committed visual frame frozen while offscreen work runs.
                    _frozenRedrawScene ??= _lastRenderedScene;
                }
                else if (visualsChanged && elapsedMs - _lastPaintElapsedMs >= 50)
                {
                    // Mid-turn running output: throttle live repaints (~20 fps) and completely skip repaints
                    // during pure computation slices (e.g. @ACTABLE / @CARD_RESTRICTION_CHECK) where visuals are unchanged.
                    _isFocusDrivenHover = false;
                    InvalidateTargetCache();
                    ClearHoverState();
                    _frozenRedrawScene = null;
                    InvalidateRenderedScene();
                    needsRepaint = true;
                    contentChanged = true;
                }
            }

            if (SyncWaitingInputDeadline(engine, out bool newlyTracked))
            {
                if (newlyTracked)
                {
                    _frozenRedrawScene = null;
                    InvalidateRenderedScene();
                    InvalidateTargetCache();
                    _lastObservedFlushSeq = engine.RedrawFlushSequence;
                    _pendingHoverRefresh = true;
                    _lastTimeoutCountdownMs = elapsedMs;
                    _ = SyncInputControllerPrompt(engine, allowPaintInvalidation: false, consumeTimeoutFlag: true);
                    contentChanged = true;
                    needsRepaint = true;
                }
                else if (_hasTimeoutDeadline && elapsedMs - _lastTimeoutCountdownMs >= 100)
                {
                    // Refresh status countdown (and live TINPUT DisplayTime console line if enabled).
                    _lastTimeoutCountdownMs = elapsedMs;
                    if (RemainingTimeoutMs is long remMs && engine.UpdateTimedInputCountdown(remMs))
                    {
                        _frozenRedrawScene = null;
                        InvalidateRenderedScene();
                        InvalidateTargetCache();
                        needsRepaint = true;
                    }

                    contentChanged = true;
                }
            }
            else if (stepped)
            {
                if (SyncInputControllerPrompt(engine, allowPaintInvalidation: false))
                {
                    needsRepaint = true;
                }
            }

            int animeInterval = Math.Max(33, engine.AnimeTimerIntervalMs);
            if (!needsRepaint &&
                engine.CurrentRedrawMode != 0 &&
                elapsedMs - _lastAnimationRedrawMs >= animeInterval &&
                HasVisibleAnimatedSprites(engine))
            {
                needsRepaint = true;
            }

            bool overlayTransitionActive = HasActiveOverlayTransition(engine, elapsedMs);
            if (!needsRepaint &&
                engine.CurrentRedrawMode != 0 &&
                (overlayTransitionActive || _wasOverlayTransitionActive))
            {
                needsRepaint = true;
            }

            _wasOverlayTransitionActive = overlayTransitionActive;

            bool continueRunningImmediately =
                _loopRequested &&
                IsHandleCreated &&
                !IsDisposed &&
                ((engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded && _awaitResumeTimestamp == 0) ||
                 ((engine.IsMouseSkip || engine.IsMessageSkip) && engine.Status == EngineStepStatus.WaitingInput && engine.PendingInputRequest is { CanSkipWithMessageSkip: true }));

            if (needsRepaint)
            {
                _lastAnimationRedrawMs = elapsedMs;
                Invalidate();
                if (continueRunningImmediately)
                {
                    // Flush the throttled progress frame now so BeginInvoke continuation never starves WM_PAINT.
                    Update();
                }
            }

            if (contentChanged)
            {
                ContentUpdated?.Invoke(this, EventArgs.Empty);
            }

            RaiseTerminalEngineEventsIfNeeded(engine);

            if (continueRunningImmediately)
            {
                QueueRunningContinuation();
            }
            else if (engine.Status == EngineStepStatus.WaitingAsync)
            {
                EnsureAsyncReadyWatcher(engine);
            }
        }
        finally
        {
            _isTicking = false;
            UpdateFrameTimerState();
        }
    }

    private void EnsureAsyncReadyWatcher(EmueraEngine engine)
    {
        if (_asyncWaitSubscribed || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        _asyncWaitSubscribed = true;
        _ = WaitForAsyncReadyAsync(engine);
    }

    private async Task WaitForAsyncReadyAsync(EmueraEngine engine)
    {
        try
        {
            await engine.WhenAsyncReady().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(() =>
            {
                _asyncWaitSubscribed = false;
                if (!IsDisposed && _loopRequested && ReferenceEquals(_engine, engine))
                {
                    PumpEngineSlice(fromUserInput: false);
                }
            });
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void QueueRunningContinuation()
    {
        if (_continuationQueued || !IsHandleCreated || IsDisposed)
        {
            return;
        }

        _continuationQueued = true;
        try
        {
            BeginInvoke(RunQueuedContinuation);
        }
        catch (ObjectDisposedException)
        {
            _continuationQueued = false;
        }
        catch (InvalidOperationException)
        {
            _continuationQueued = false;
        }
    }

    private void RunQueuedContinuation()
    {
        _continuationQueued = false;
        if (IsDisposed || !_loopRequested || _engine is null)
        {
            UpdateFrameTimerState();
            return;
        }

        PumpEngineSlice(fromUserInput: false);
    }

    private void OnEngineFrameReady(DisplayFrameNotification notification)
    {
        if (IsDisposed || _isTicking)
        {
            return;
        }

        if (IsHandleCreated && InvokeRequired)
        {
            try
            {
                BeginInvoke(() => HandleExternalFrameReady(notification));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        HandleExternalFrameReady(notification);
    }

    private void HandleExternalFrameReady(DisplayFrameNotification notification)
    {
        if (IsDisposed || _engine is not { } engine)
        {
            return;
        }

        if (engine.Status is not (EngineStepStatus.Faulted or EngineStepStatus.Completed))
        {
            _faultRaised = false;
            _completionRaised = false;
        }

        if (notification.Reason == DisplayFrameReason.Await &&
            notification.EngineStatus == EngineStepStatus.Yielded &&
            notification.AwaitMilliseconds > 1 &&
            !(engine.IsMouseSkip || engine.IsMessageSkip))
        {
            _awaitResumeTimestamp = Stopwatch.GetTimestamp() +
                (long)(notification.AwaitMilliseconds * (Stopwatch.Frequency / 1000.0));
        }
        else if (engine.Status != EngineStepStatus.Yielded)
        {
            _awaitResumeTimestamp = 0;
        }

        bool isWaiting = SyncWaitingInputDeadline(engine, out bool newlyTracked);
        if (isWaiting && newlyTracked)
        {
            _pendingHoverRefresh = true;
            _lastTimeoutCountdownMs = _animationStopwatch.ElapsedMilliseconds;
        }

        bool shouldRedraw = newlyTracked ||
                            notification.RedrawMode != 0 ||
                            notification.Reason is DisplayFrameReason.RedrawFlush
                                or DisplayFrameReason.Await
                                or DisplayFrameReason.WaitingInput
                                or DisplayFrameReason.Completed
                                or DisplayFrameReason.Faulted
                                or DisplayFrameReason.Undo;
        if (shouldRedraw)
        {
            _frozenRedrawScene = null;
            InvalidateRenderedScene();
            InvalidateTargetCache();
            _lastObservedFlushSeq = notification.FlushSequence;
            _ = SyncInputControllerPrompt(engine, allowPaintInvalidation: false, consumeTimeoutFlag: newlyTracked);
            Invalidate();
            ContentUpdated?.Invoke(this, EventArgs.Empty);
        }

        RaiseTerminalEngineEventsIfNeeded(engine);
        UpdateFrameTimerState();
    }

    private void OnEngineExecutionResumed()
    {
        if (IsDisposed || _isTicking)
        {
            return;
        }

        if (IsHandleCreated && InvokeRequired)
        {
            try
            {
                BeginInvoke(HandleExternalExecutionResumed);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        HandleExternalExecutionResumed();
    }

    private void HandleExternalExecutionResumed()
    {
        if (IsDisposed)
        {
            return;
        }

        _awaitResumeTimestamp = 0;
        UpdateFrameTimerState();
    }

    private void UpdateFrameTimerState()
    {
        if (IsDisposed)
        {
            if (_frameTimer.Enabled)
            {
                _frameTimer.Stop();
            }

            return;
        }

        int desiredIntervalMs = (!_loopRequested || _engine is not { } engine)
            ? (IsCapturingBinding ? ComputeDesiredGamepadTimerIntervalMs() : 0)
            : ComputeDesiredTimerIntervalMs(engine);
        if (desiredIntervalMs <= 0)
        {
            if (_frameTimer.Enabled)
            {
                _frameTimer.Stop();
            }

            return;
        }

        if (!_frameTimer.Enabled)
        {
            _frameTimer.Interval = desiredIntervalMs;
            _frameTimer.Start();
        }
        else if (_frameTimer.Interval != desiredIntervalMs)
        {
            _frameTimer.Stop();
            _frameTimer.Interval = desiredIntervalMs;
            _frameTimer.Start();
        }
    }

    private int ComputeDesiredTimerIntervalMs(EmueraEngine engine)
    {
        if (_continuationQueued)
        {
            // Active BeginInvoke continuation is driving the VM slice with zero WM_TIMER sleep gap.
            return 0;
        }

        bool skipNow = engine.IsMouseSkip || engine.IsMessageSkip;
        if (skipNow || (engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded && _awaitResumeTimestamp == 0))
        {
            return _frameIntervalMs;
        }

        int desired = int.MaxValue;
        long nowTs = Stopwatch.GetTimestamp();

        if (engine.Status == EngineStepStatus.Yielded && _awaitResumeTimestamp > 0)
        {
            long remTicks = _awaitResumeTimestamp - nowTs;
            int remMs = remTicks <= 0
                ? 1
                : (int)Math.Clamp((long)Math.Ceiling(remTicks * 1000.0 / Stopwatch.Frequency), 1L, 60_000L);
            desired = Math.Min(desired, remMs);
        }

        if (_hasTimeoutDeadline)
        {
            long remTicks = _timeoutDeadlineTimestamp - nowTs;
            int remMs = remTicks <= 0
                ? 1
                : (int)Math.Clamp((long)Math.Ceiling(remTicks * 1000.0 / Stopwatch.Frequency), 1L, 60_000L);
            // Status label shows 0.1s countdown; refresh at 100ms cadence instead of 16ms polling.
            desired = Math.Min(desired, Math.Min(remMs, 100));
        }

        if (engine.CurrentRedrawMode != 0 && HasVisibleAnimatedSprites(engine))
        {
            int animeInterval = Math.Max(33, engine.AnimeTimerIntervalMs);
            desired = Math.Min(desired, animeInterval);
        }

        if (engine.CurrentRedrawMode != 0 &&
            (HasActiveOverlayTransition(engine, _animationStopwatch.ElapsedMilliseconds) || _wasOverlayTransitionActive))
        {
            desired = Math.Min(desired, _frameIntervalMs);
        }

        int gamepadInterval = ComputeDesiredGamepadTimerIntervalMs();
        if (gamepadInterval > 0)
        {
            desired = Math.Min(desired, gamepadInterval);
        }

        return desired == int.MaxValue ? 0 : Math.Max(1, desired);
    }

    private static bool IsInstantNonInteractiveTimeout(InputRequest req) =>
        req.TimeoutMilliseconds is <= 1L &&
        !req.DisplayTime &&
        req.Kind is InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString;

    private bool SyncWaitingInputDeadline(EmueraEngine engine, out bool newlyTracked)
    {
        if (engine.Status == EngineStepStatus.WaitingInput && engine.PendingInputRequest is { } req)
        {
            if (_trackedGenerationId != req.GenerationId)
            {
                _trackedGenerationId = req.GenerationId;
                if (req.TimeoutMilliseconds.HasValue)
                {
                    _hasTimeoutDeadline = true;
                    long delayMs = Math.Max(0L, req.TimeoutMilliseconds.Value);
                    _timeoutDeadlineTimestamp = Stopwatch.GetTimestamp() +
                        (long)(delayMs * (Stopwatch.Frequency / 1000.0));
                }
                else
                {
                    _hasTimeoutDeadline = false;
                    _timeoutDeadlineTimestamp = 0;
                }

                newlyTracked = true;
                return true;
            }

            newlyTracked = false;
            return true;
        }

        _trackedGenerationId = -1;
        _hasTimeoutDeadline = false;
        _timeoutDeadlineTimestamp = 0;
        newlyTracked = false;
        return false;
    }

    private void RaiseTerminalEngineEventsIfNeeded(EmueraEngine engine)
    {
        if (engine.Status == EngineStepStatus.Faulted && !_faultRaised)
        {
            _faultRaised = true;
            EngineFaulted?.Invoke(this, engine.FaultException ?? new InvalidOperationException("Engine faulted."));
        }
        else if (engine.Status == EngineStepStatus.Completed && !_completionRaised)
        {
            _completionRaised = true;
            if (engine.RestartRequested)
            {
                EngineRestartRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                EngineCompleted?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private bool HasVisibleAnimatedSprites(EmueraEngine engine)
    {
        if (!engine.Sprites.HasAnimatedSprites)
        {
            return false;
        }

        ConsoleScene scene = _lastRenderedScene ?? _frozenRedrawScene ?? engine.ConsoleBuffer.CaptureScene();
        return scene.ContainsAnimatedSprites(engine.Sprites);
    }

    private bool HasActiveOverlayTransition(EmueraEngine engine, long elapsedMs)
    {
        ConsoleScene? scene = _lastRenderedScene ?? _frozenRedrawScene;
        return scene?.HasActiveTransition(elapsedMs) == true ||
               engine.ConsoleBuffer.Overlay?.IsActive(elapsedMs) == true;
    }
}
