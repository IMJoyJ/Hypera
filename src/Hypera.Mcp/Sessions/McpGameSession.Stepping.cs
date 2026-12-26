using System.Globalization;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp;

namespace Hypera.Mcp.Sessions;

public sealed partial class McpGameSession
{
    private McpTurnResult BootStepInitial()
    {
        var stepState = new StepExecutionState();
        AdvanceUntilDecision(
            _defaultAutoAdvanceWait,
            _defaultAutoSkipAnimations,
            _defaultMaxWaits,
            _defaultMaxAnimationFrames,
            stepState);

        return BuildAndRecordTurnResult(stepState, _defaultIncludeLoc);
    }

    private McpTurnResult SendInputCore(McpInputOptions options)
    {
        bool autoAdvanceWait = options.AutoAdvanceWait ?? _defaultAutoAdvanceWait;
        bool autoSkipAnimations = options.AutoSkipAnimations ?? _defaultAutoSkipAnimations;
        int maxWaits = options.MaxWaits.HasValue ? Math.Max(0, options.MaxWaits.Value) : _defaultMaxWaits;
        bool includeLoc = options.IncludeLoc ?? _defaultIncludeLoc;

        _transcript.RecordAssistantInput(options, _timeProvider.GetUtcNow());

        var stepState = new StepExecutionState();
        if (options.Inputs is { Count: > 0 } batch)
        {
            stepState.BatchInputsTotal = batch.Count;
            for (int i = 0; i < batch.Count; i++)
            {
                if (_host.Engine.Status is EngineStepStatus.Faulted or EngineStepStatus.Completed)
                {
                    stepState.StoppedEarly = true;
                    stepState.EarlyStopReason = $"Engine reached {_host.Engine.Status} before queued input #{i + 1}.";
                    break;
                }

                if (_host.Engine.Status != EngineStepStatus.WaitingInput)
                {
                    AdvanceUntilDecision(autoAdvanceWait, autoSkipAnimations, maxWaits, _defaultMaxAnimationFrames, stepState);
                    if (_host.Engine.Status != EngineStepStatus.WaitingInput)
                    {
                        stepState.StoppedEarly = true;
                        stepState.EarlyStopReason = $"Engine is {_host.Engine.Status} and not accepting input #{i + 1}.";
                        break;
                    }
                }

                if (!TrySubmitSingleInput(options, batch[i], out string? rejectReason))
                {
                    stepState.StoppedEarly = true;
                    stepState.EarlyStopReason = rejectReason;
                    break;
                }

                stepState.BatchInputsConsumed++;
                AdvanceUntilDecision(autoAdvanceWait, autoSkipAnimations, maxWaits, _defaultMaxAnimationFrames, stepState);

                if (stepState.StepGuardTriggered || _host.Engine.Status is EngineStepStatus.Faulted or EngineStepStatus.Completed)
                {
                    if (i + 1 < batch.Count)
                    {
                        stepState.StoppedEarly = true;
                        stepState.EarlyStopReason = stepState.StepGuardTriggered
                            ? "VM step guard limit reached."
                            : $"Engine reached {_host.Engine.Status}.";
                    }

                    break;
                }
            }
        }
        else
        {
            if (_host.Engine.Status == EngineStepStatus.WaitingInput)
            {
                if (!TrySubmitSingleInput(options, valueOverride: null, out string? rejectReason))
                {
                    stepState.StoppedEarly = true;
                    stepState.EarlyStopReason = rejectReason;
                }
                else
                {
                    AdvanceUntilDecision(autoAdvanceWait, autoSkipAnimations, maxWaits, _defaultMaxAnimationFrames, stepState);
                }
            }
            else if (_host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded)
            {
                AdvanceUntilDecision(autoAdvanceWait, autoSkipAnimations, maxWaits, _defaultMaxAnimationFrames, stepState);
            }
            else
            {
                stepState.StoppedEarly = true;
                stepState.EarlyStopReason = $"Engine is in terminal state '{_host.Engine.Status}'.";
            }
        }

        _host.Engine.FlushDatabaseStorage();
        return BuildAndRecordTurnResult(stepState, includeLoc);
    }

    private bool TrySubmitSingleInput(McpInputOptions options, string? valueOverride, out string? rejectReason)
    {
        EmueraEngine engine = _host.Engine;
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            rejectReason = $"Engine is not awaiting input (status={engine.Status}).";
            return false;
        }

        long genBefore = req.GenerationId;
        bool isButtonOnly = McpDisplayFormatter.IsPendingInputButtonOnly(engine);
        InputResponse response = BuildInputResponse(engine, req, options, valueOverride);

        engine.SubmitInput(response);

        if (engine.Status == EngineStepStatus.WaitingInput &&
            engine.PendingInputRequest is { } after &&
            after.GenerationId == genBefore)
        {
            string attempted = options.Timeout
                ? "<timeout>"
                : (valueOverride ?? options.Value ?? string.Empty);
            rejectReason = $"Input '{attempted}' was rejected by {req.Kind}{(isButtonOnly ? "(BINPUT)" : string.Empty)}.";
            return false;
        }

        rejectReason = null;
        return true;
    }

    private static InputResponse BuildInputResponse(
        EmueraEngine engine,
        InputRequest req,
        McpInputOptions options,
        string? valueOverride)
    {
        if (valueOverride is null && options.Timeout)
        {
            return new InputResponse(req.GenerationId, IsTimeout: true);
        }

        bool isMouseInput = valueOverride is null &&
            (options.MouseX.HasValue || options.MouseY.HasValue || options.MouseButton.HasValue);

        if (isMouseInput)
        {
            int mx = options.MouseX ?? 0;
            int my = options.MouseY ?? 0;
            int mb = InputHitTestSlots.NormalizeMouseButton(options.MouseButton ?? InputHitTestSlots.MouseButtonLeft, defaultToLeft: true);
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
            ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(scene, mx, my, engine.Graphics, engine.Sprites);
            InputHitTestSlots slots = hit.ToInputHitTestSlots(mb);

            long? intVal = null;
            string? strVal = options.Value;
            if (!string.IsNullOrEmpty(options.Value))
            {
                if (long.TryParse(options.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    intVal = parsed;
                }
            }
            else if (hit.ActiveButton is { IsButton: true } btn)
            {
                intVal = btn.IsInteger ? btn.IntValue : null;
                strVal = btn.StringValue;
            }
            else if (hit.ActiveCbgButton is { IsButton: true } cbg)
            {
                intVal = cbg.ButtonValue;
                strVal = cbg.ButtonValue.ToString(CultureInfo.InvariantCulture);
            }

            return new InputResponse(req.GenerationId, IsTimeout: false, IntValue: intVal, StringValue: strVal, HitTest: slots);
        }

        string raw = valueOverride ?? options.Value ?? string.Empty;
        switch (req.Kind)
        {
            case InputRequestKind.IntValue:
            case InputRequestKind.OneInt:
            {
                string trimmed = raw.Trim();
                if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedInt))
                {
                    return new InputResponse(req.GenerationId, IsTimeout: false, IntValue: parsedInt, StringValue: raw);
                }

                return new InputResponse(req.GenerationId, IsTimeout: false, IntValue: null, StringValue: raw);
            }

            case InputRequestKind.MouseClick:
            {
                string trimmed = raw.Trim();
                if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long keyCode))
                {
                    return new InputResponse(req.GenerationId, IsTimeout: false, IntValue: keyCode, StringValue: raw);
                }

                return new InputResponse(req.GenerationId, IsTimeout: false, StringValue: raw);
            }

            default:
                return new InputResponse(req.GenerationId, IsTimeout: false, StringValue: raw);
        }
    }

    private void AdvanceUntilDecision(
        bool autoAdvanceWait,
        bool autoSkipAnimations,
        int maxWaits,
        int maxAnimationFrames,
        StepExecutionState state)
    {
        EmueraEngine engine = _host.Engine;
        int maxTimedWaitGuard = Math.Max(1000, Math.Max(maxWaits, maxAnimationFrames) * 5);

        while (true)
        {
            if (engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded)
            {
                long remaining = _maxStepIterations - state.VmStepsExecuted;
                if (remaining <= 0)
                {
                    state.StepGuardTriggered = true;
                    break;
                }

                int budget = (int)Math.Min(StepChunkBudget, remaining);
                engine.Step(budget);
                state.VmStepsExecuted += Math.Max(1, engine.LastStepInstructionCount);
            }

            if (engine.Status == EngineStepStatus.WaitingAsync)
            {
                try
                {
                    engine.WhenAsyncReady().Wait(TimeSpan.FromSeconds(10));
                }
                catch
                {
                    break;
                }

                if (engine.WhenAsyncReady().IsCompleted)
                {
                    engine.Step(StepChunkBudget);
                    state.VmStepsExecuted += Math.Max(1, engine.LastStepInstructionCount);
                    continue;
                }

                break;
            }

            if (engine.Status is EngineStepStatus.Completed or EngineStepStatus.Faulted)
            {
                break;
            }

            if (engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded)
            {
                if (state.VmStepsExecuted >= _maxStepIterations)
                {
                    state.StepGuardTriggered = true;
                    break;
                }

                continue;
            }

            if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
            {
                break;
            }

            // 1. TimedWait (TWAIT): auto-advance at 0ms
            if (req.Kind == InputRequestKind.TimedWait)
            {
                if (state.TimedWaitsSkipped >= maxTimedWaitGuard)
                {
                    break;
                }

                state.TimedWaitsSkipped++;
                engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: true));
                continue;
            }

            // 2. Short-timeout refresh TINPUT (e.g. TINPUT 1, 0, 0, "" / @BREAK_BUTTON): auto-timeout at 0ms
            if (req.TimeoutMilliseconds is <= 1L &&
                !req.DisplayTime &&
                req.Kind is InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString)
            {
                if (state.TimedWaitsSkipped >= maxTimedWaitGuard)
                {
                    break;
                }

                state.TimedWaitsSkipped++;
                engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: true));
                continue;
            }

            // 3. Short-timeout MouseClick animation loop (INPUTMOUSEKEY <= 2000ms, e.g. ANIME_RUN 80ms)
            if (req.Kind == InputRequestKind.MouseClick &&
                req.TimeoutMilliseconds is > 0L and <= McpSessionDefaults.ShortAnimationMouseTimeoutThresholdMs &&
                autoSkipAnimations)
            {
                if (state.AnimationFramesSkipped < maxAnimationFrames)
                {
                    state.AnimationFramesSkipped++;
                    engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: true));
                    continue;
                }

                if (!state.AnimationInterruptedByFallback)
                {
                    state.AnimationInterruptedByFallback = true;
                    engine.SubmitInput(new InputResponse(
                        req.GenerationId,
                        IsTimeout: false,
                        IntValue: 1L,
                        HitTest: new InputHitTestSlots(false, 0, 0, 0, 0, 0, MouseButton: InputHitTestSlots.MouseButtonLeft)));
                    continue;
                }

                break;
            }

            // 4. AnyKey (WAIT / PRINTW / WAITANYKEY / FORCEWAIT)
            if (req.Kind == InputRequestKind.AnyKey)
            {
                if (autoAdvanceWait && state.WaitsSkipped < maxWaits)
                {
                    state.WaitsSkipped++;
                    engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: false));
                    continue;
                }

                break;
            }

            // 5. Real decision prompt (INPUT/INPUTS/ONEINPUT/BINPUT/normal timed TINPUT/untimed MouseClick)
            break;
        }
    }

    private McpTurnResult BuildAndRecordTurnResult(StepExecutionState state, bool includeLoc)
    {
        EmueraEngine engine = _host.Engine;
        string? loc = McpDisplayFormatter.ResolveCurrentLocation(engine);
        UpdateCachedState(engine.Status, loc);
        var counters = new McpStepCounters(
            state.WaitsSkipped,
            state.TimedWaitsSkipped,
            state.AnimationFramesSkipped,
            state.AnimationInterruptedByFallback,
            state.BatchInputsConsumed,
            state.BatchInputsTotal,
            state.StoppedEarly,
            state.EarlyStopReason,
            state.VmStepsExecuted);

        (string formatted, bool redrawn, McpPendingInputInfo? pending) = _formatter.FormatTurnOutput(
            SessionId,
            engine,
            counters,
            includeLoc,
            loc,
            state.StepGuardTriggered);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        _transcript.RecordGameOutput(formatted, engine.Status, loc, pending?.Kind, redrawn, now);

        string? faultMsg = engine.Status == EngineStepStatus.Faulted
            ? (engine.FaultException?.Message ?? "Engine faulted with an unknown exception.")
            : null;
        if (faultMsg is not null)
        {
            _transcript.RecordFault(loc, faultMsg, now);
        }

        return new McpTurnResult
        {
            SessionId = SessionId,
            Status = engine.Status,
            FormattedOutput = formatted,
            ScreenRedrawn = redrawn,
            PendingInput = pending,
            Counters = counters,
            Location = loc,
            FaultMessage = faultMsg,
            StepGuardTriggered = state.StepGuardTriggered,
        };
    }

    private McpRestoreResult FinalizeRestoreResult(string source, SaveStateRestoreResult restore)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string? loc = McpDisplayFormatter.ResolveCurrentLocation(_host.Engine);
        UpdateCachedState(_host.Engine.Status, loc);

        if (!restore.Succeeded)
        {
            _transcript.RecordRestore(source, succeeded: false, loc, restore.ErrorMessage, now);
            return new McpRestoreResult
            {
                SessionId = SessionId,
                Succeeded = false,
                SourceNameOrPath = source,
                ErrorMessage = restore.ErrorMessage,
                Metadata = restore.Metadata,
                Status = _host.Engine.Status,
                FormattedScreen = null,
            };
        }

        _formatter.ResetAnchor();
        var zeroCounters = new McpStepCounters(0, 0, 0, false, 0, 0, false, null, 0);
        (string screen, _, _) = _formatter.FormatTurnOutput(
            SessionId,
            _host.Engine,
            zeroCounters,
            _defaultIncludeLoc,
            loc);
        _transcript.RecordRestore(source, succeeded: true, loc, errorMessage: null, now, restoredScreen: screen);

        return new McpRestoreResult
        {
            SessionId = SessionId,
            Succeeded = true,
            SourceNameOrPath = source,
            ErrorMessage = null,
            Metadata = restore.Metadata,
            Status = _host.Engine.Status,
            FormattedScreen = screen,
        };
    }

    private McpScreenshotResult TakeScreenshotCore(string? outputPath)
    {
        EmueraEngine engine = _host.Engine;
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        int width = Math.Max(1, scene.Viewport.LogicalWidth);
        int height = Math.Max(1, scene.Viewport.LogicalHeight);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null)
        {
            throw new InvalidOperationException($"Failed to allocate Skia surface ({width}x{height}).");
        }

        using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
        compositor.RenderScene(surface.Canvas, width, height, scene, engine.Graphics, engine.Sprites);

        using SKImage image = surface.Snapshot();
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);

        string resolvedPath;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            resolvedPath = Path.GetFullPath(outputPath.Trim());
        }
        else
        {
            int seq = Interlocked.Increment(ref _screenshotSeq);
            resolvedPath = Path.Combine(_screenshotTempDir, $"screenshot_{seq:D4}.png");
        }

        string? parentDir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        using (var fs = new FileStream(resolvedPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            png.SaveTo(fs);
        }

        return new McpScreenshotResult(SessionId, resolvedPath, width, height, png.Size);
    }

    private sealed class StepExecutionState
    {
        public int WaitsSkipped;
        public int TimedWaitsSkipped;
        public int AnimationFramesSkipped;
        public bool AnimationInterruptedByFallback;
        public int BatchInputsConsumed;
        public int BatchInputsTotal;
        public bool StoppedEarly;
        public string? EarlyStopReason;
        public long VmStepsExecuted;
        public bool StepGuardTriggered;
    }
}
