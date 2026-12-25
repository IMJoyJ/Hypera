using System.Diagnostics;
using System.Windows.Input;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Views.Wpf;

public partial class HyperaSkiaElement
{
    private void OnFrameTimerTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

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
        if (_disposed || _isTicking || _engine is not { } engine)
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
            if (!fromUserInput && Mouse.RightButton != MouseButtonState.Pressed)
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

            bool stepped = false;
            bool autoAdvanced = false;

            if (_awaitResumeTimestamp == 0)
            {
                long sliceDeadline = nowTs + (long)(12 * (Stopwatch.Frequency / 1000.0));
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
                            _awaitResumeTimestamp = Stopwatch.GetTimestamp() +
                                (long)(awaitMs * (Stopwatch.Frequency / 1000.0));
                            break;
                        }

                        if (engine.CurrentRedrawMode == 0 &&
                            engine.RedrawFlushSequence != flushBefore &&
                            !skipNow &&
                            elapsedMs - _lastPaintElapsedMs >= Math.Max(4, _activeFrameInterval.TotalMilliseconds))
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
                bool redrawAllowed = engine.CurrentRedrawMode != 0 ||
                                     flushRequested ||
                                     engine.Status is EngineStepStatus.WaitingInput or EngineStepStatus.WaitingAsync or EngineStepStatus.Faulted or EngineStepStatus.Completed;
                if (redrawAllowed)
                {
                    _isFocusDrivenHover = false;
                    InvalidateTargetCache();
                    ClearHoverState();
                    _lastObservedFlushSeq = engine.RedrawFlushSequence;
                    _frozenRedrawScene = null;
                    InvalidateRenderedScene();
                    needsRepaint = true;
                    if (engine.Status == EngineStepStatus.WaitingInput)
                    {
                        _pendingHoverRefresh = true;
                    }
                }
                else
                {
                    _frozenRedrawScene ??= _lastRenderedScene;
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
                    _ = SyncInputControllerPrompt(engine, allowPaintInvalidation: false, consumeTimeoutFlag: true);
                    needsRepaint = true;
                }
            }
            else if (stepped && SyncInputControllerPrompt(engine, allowPaintInvalidation: false))
            {
                needsRepaint = true;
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

            if (needsRepaint)
            {
                _lastAnimationRedrawMs = elapsedMs;
                InvalidateVisual();
            }

            if (engine.Status == EngineStepStatus.WaitingAsync)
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
        if (_asyncWaitSubscribed || _disposed)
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

        if (_disposed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            _asyncWaitSubscribed = false;
            if (!_disposed && _loopRequested && ReferenceEquals(_engine, engine))
            {
                PumpEngineSlice(fromUserInput: false);
            }
        });
    }

    private void OnEngineFrameReady(DisplayFrameNotification notification)
    {
        if (_disposed || _isTicking)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => HandleExternalFrameReady(notification));
            return;
        }

        HandleExternalFrameReady(notification);
    }

    private void HandleExternalFrameReady(DisplayFrameNotification notification)
    {
        if (_disposed || _engine is not { } engine)
        {
            return;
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
        }

        if (newlyTracked ||
            notification.RedrawMode != 0 ||
            notification.Reason is DisplayFrameReason.RedrawFlush
                or DisplayFrameReason.Await
                or DisplayFrameReason.WaitingInput
                or DisplayFrameReason.Completed
                or DisplayFrameReason.Faulted
                or DisplayFrameReason.Undo)
        {
            _frozenRedrawScene = null;
            InvalidateRenderedScene();
            InvalidateTargetCache();
            _lastObservedFlushSeq = notification.FlushSequence;
            _ = SyncInputControllerPrompt(engine, allowPaintInvalidation: false, consumeTimeoutFlag: newlyTracked);
            InvalidateVisual();
        }

        UpdateFrameTimerState();
    }

    private void OnEngineExecutionResumed()
    {
        if (_disposed || _isTicking)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(HandleExternalExecutionResumed);
            return;
        }

        HandleExternalExecutionResumed();
    }

    private void HandleExternalExecutionResumed()
    {
        if (_disposed)
        {
            return;
        }

        _awaitResumeTimestamp = 0;
        UpdateFrameTimerState();
    }

    private void UpdateFrameTimerState()
    {
        if (_disposed)
        {
            if (_frameTimer.IsEnabled)
            {
                _frameTimer.Stop();
            }

            return;
        }

        TimeSpan desiredInterval = (!_loopRequested || _engine is not { } engine)
            ? (IsCapturingBinding ? TimeSpan.FromMilliseconds(ComputeDesiredGamepadTimerIntervalMs()) : TimeSpan.Zero)
            : ComputeDesiredTimerInterval(engine);
        if (desiredInterval <= TimeSpan.Zero)
        {
            if (_frameTimer.IsEnabled)
            {
                _frameTimer.Stop();
            }

            return;
        }

        if (!_frameTimer.IsEnabled)
        {
            _frameTimer.Interval = desiredInterval;
            _frameTimer.Start();
        }
        else if (_frameTimer.Interval != desiredInterval)
        {
            _frameTimer.Stop();
            _frameTimer.Interval = desiredInterval;
            _frameTimer.Start();
        }
    }

    private TimeSpan ComputeDesiredTimerInterval(EmueraEngine engine)
    {
        bool skipNow = engine.IsMouseSkip || engine.IsMessageSkip;
        if (skipNow || (engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded && _awaitResumeTimestamp == 0))
        {
            return _activeFrameInterval;
        }

        long desiredMs = long.MaxValue;
        long nowTs = Stopwatch.GetTimestamp();

        if (engine.Status == EngineStepStatus.Yielded && _awaitResumeTimestamp > 0)
        {
            long remTicks = _awaitResumeTimestamp - nowTs;
            long remMs = remTicks <= 0
                ? 1L
                : Math.Clamp((long)Math.Ceiling(remTicks * 1000.0 / Stopwatch.Frequency), 1L, 60_000L);
            desiredMs = Math.Min(desiredMs, remMs);
        }

        if (_hasTimeoutDeadline)
        {
            long remTicks = _timeoutDeadlineTimestamp - nowTs;
            long remMs = remTicks <= 0
                ? 1L
                : Math.Clamp((long)Math.Ceiling(remTicks * 1000.0 / Stopwatch.Frequency), 1L, 60_000L);
            desiredMs = Math.Min(desiredMs, remMs);
        }

        if (engine.CurrentRedrawMode != 0 && HasVisibleAnimatedSprites(engine))
        {
            long animeInterval = Math.Max(33L, engine.AnimeTimerIntervalMs);
            desiredMs = Math.Min(desiredMs, animeInterval);
        }

        if (engine.CurrentRedrawMode != 0 &&
            (HasActiveOverlayTransition(engine, _animationStopwatch.ElapsedMilliseconds) || _wasOverlayTransitionActive))
        {
            long frameMs = Math.Max(1L, (long)Math.Round(_activeFrameInterval.TotalMilliseconds));
            desiredMs = Math.Min(desiredMs, frameMs);
        }

        long gamepadInterval = ComputeDesiredGamepadTimerIntervalMs();
        if (gamepadInterval > 0L)
        {
            desiredMs = Math.Min(desiredMs, gamepadInterval);
        }

        return desiredMs == long.MaxValue
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Max(1L, desiredMs));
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
