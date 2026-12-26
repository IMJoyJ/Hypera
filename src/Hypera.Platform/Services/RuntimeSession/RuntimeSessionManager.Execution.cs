using System.Diagnostics;
using System.Globalization;
using Hypera.Diagnostics;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    public async Task<RuntimeSessionSnapshot> SubmitInputAsync(
        Guid sessionId,
        Guid userId,
        InputResponse input,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(input);

        ManagedSession session = RequireActiveSession(sessionId, userId);
        int maxInstructions = await GetMaxStepInstructionsAsync(cancellationToken).ConfigureAwait(false);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            SubmitInputCoreLocked(session, input, maxInstructions);
            return session.BuildSnapshot();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeSessionRenderState?> SubmitInputForRenderAsync(
        Guid sessionId,
        Guid userId,
        InputResponse input,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(input);

        ManagedSession session = RequireActiveSession(sessionId, userId);
        int maxInstructions = await GetMaxStepInstructionsAsync(cancellationToken).ConfigureAwait(false);

        RuntimeSessionRenderState state;
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            SubmitInputCoreLocked(session, input, maxInstructions);
            state = CaptureRenderStateLocked(session, afterAudioEventSequence: afterAudioEventSequence);
        }
        finally
        {
            session.Gate.Release();
        }

        if (acknowledgeFrame && state.FrameSequence > 0)
        {
            session.AcknowledgeFrame(state.FrameSequence);
        }

        return state;
    }

    private void SubmitInputCoreLocked(ManagedSession session, InputResponse input, int maxInstructions)
    {
        session.Touch();
        session.MaxStepInstructionsPerTurn = maxInstructions;

        if (session.EffectiveStatus == EngineStepStatus.Faulted)
        {
            return;
        }

        if (session.Host.Engine.Status == EngineStepStatus.WaitingInput && session.Host.Engine.PendingInputRequest is not null)
        {
            session.ClearFaultNotice();
            session.Host.Engine.SubmitInput(input);
            if (session.Host.Engine.Status == EngineStepStatus.Running)
            {
                ExecuteTurnWithBudgetLocked(session, maxInstructions, _hostOptions.StepWallClockTimeout, session.AutoRollbackOnError);
                session.BumpPumpEpochAndEnsurePump();
            }
        }
        else if (session.Host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded)
        {
            session.ClearFaultNotice();
            ExecuteTurnWithBudgetLocked(session, maxInstructions, _hostOptions.StepWallClockTimeout, session.AutoRollbackOnError);
            session.BumpPumpEpochAndEnsurePump();
        }
    }

    public async Task<RuntimeSessionSnapshot> UndoSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            UndoSessionCoreLocked(session);
            return session.BuildSnapshot();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeSessionRenderState?> UndoSessionForRenderAsync(
        Guid sessionId,
        Guid userId,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        RuntimeSessionRenderState state;
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            UndoSessionCoreLocked(session);
            state = CaptureRenderStateLocked(session, afterAudioEventSequence: afterAudioEventSequence);
        }
        finally
        {
            session.Gate.Release();
        }

        if (acknowledgeFrame && state.FrameSequence > 0)
        {
            session.AcknowledgeFrame(state.FrameSequence);
        }

        return state;
    }

    private static void UndoSessionCoreLocked(ManagedSession session)
    {
        session.Touch();
        session.SetMessageSkipLocked(false);

        if (session.Host.Engine.TryUndo())
        {
            session.InvalidateFocusableTargetsCache();
            session.ClearFaultNotice();
            session.BumpPumpEpochAndEnsurePump();
        }
        else
        {
            session.RefreshYieldPump();
        }
    }

    public async Task<RuntimeSessionSnapshot> StepYieldedSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);
        int maxInstructions = await GetMaxStepInstructionsAsync(cancellationToken).ConfigureAwait(false);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            session.MaxStepInstructionsPerTurn = maxInstructions;

            if (session.EffectiveStatus != EngineStepStatus.Faulted &&
                (session.Host.Engine.Status is EngineStepStatus.Yielded or EngineStepStatus.Running
                 || (session.Host.Engine.Status == EngineStepStatus.WaitingAsync && session.Host.Engine.WhenAsyncReady().IsCompleted)))
            {
                session.ClearFaultNotice();
                ExecuteTurnWithBudgetLocked(session, maxInstructions, _hostOptions.StepWallClockTimeout, session.AutoRollbackOnError);
                session.BumpPumpEpochAndEnsurePump();
            }

            return session.BuildSnapshot();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeSessionSnapshot> ScrollSessionAsync(
        Guid sessionId,
        Guid userId,
        int deltaLines,
        bool scrollToBottom = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            ScrollSessionCoreLocked(session, deltaLines, scrollToBottom);
            return session.BuildSnapshot();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeSessionRenderState?> ScrollSessionForRenderAsync(
        Guid sessionId,
        Guid userId,
        int deltaLines,
        bool scrollToBottom = false,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        RuntimeSessionRenderState state;
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            ScrollSessionCoreLocked(session, deltaLines, scrollToBottom);
            state = CaptureRenderStateLocked(session, afterAudioEventSequence: afterAudioEventSequence);
        }
        finally
        {
            session.Gate.Release();
        }

        if (acknowledgeFrame && state.FrameSequence > 0)
        {
            session.AcknowledgeFrame(state.FrameSequence);
        }

        return state;
    }

    private static void ScrollSessionCoreLocked(ManagedSession session, int deltaLines, bool scrollToBottom)
    {
        session.Touch();

        VirtualConsoleBuffer buffer = session.Host.Engine.ConsoleBuffer;
        int prevOffset = buffer.ScrollOffsetLines;
        int nextOffset = scrollToBottom
            ? 0
            : (int)Math.Clamp((long)prevOffset + deltaLines, 0L, buffer.MaxScrollOffsetLines);
        buffer.ScrollOffsetLines = nextOffset;
        if (buffer.ScrollOffsetLines != prevOffset)
        {
            session.InvalidateFocusableTargetsCache();
            session.PublishSyntheticFrameLocked(DisplayFrameReason.Manual);
        }
    }

    public async Task<bool> SetSessionScrollOffsetAsync(
        Guid sessionId,
        Guid userId,
        int scrollOffsetLines,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session) || session.IsDisposed)
        {
            return false;
        }

        EnsureSessionOwner(session, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.IsDisposed)
            {
                return false;
            }

            session.Touch();

            VirtualConsoleBuffer buffer = session.Host.Engine.ConsoleBuffer;
            int prevOffset = buffer.ScrollOffsetLines;
            int clamped = Math.Clamp(scrollOffsetLines, 0, buffer.MaxScrollOffsetLines);
            buffer.ScrollOffsetLines = clamped;
            if (buffer.ScrollOffsetLines != prevOffset)
            {
                session.InvalidateFocusableTargetsCache();
                session.PublishSyntheticFrameLocked(DisplayFrameReason.Manual);
                return true;
            }

            return false;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<bool> SetSessionMessageSkipAsync(
        Guid sessionId,
        Guid userId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session) || session.IsDisposed)
        {
            return false;
        }

        EnsureSessionOwner(session, userId);

        int? maxInstructions = enabled
            ? await GetMaxStepInstructionsAsync(cancellationToken).ConfigureAwait(false)
            : null;

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.IsDisposed)
            {
                return false;
            }

            session.Touch();
            session.SetMessageSkipLocked(enabled);

            if (enabled &&
                session.EffectiveStatus == EngineStepStatus.WaitingInput &&
                session.Host.Engine.PendingInputRequest is { CanSkipWithMessageSkip: true } pending)
            {
                session.MaxStepInstructionsPerTurn = maxInstructions!.Value;
                session.ClearFaultNotice();
                session.Host.Engine.SubmitInput(new InputResponse(
                    GenerationId: pending.GenerationId,
                    IsTimeout: pending.Kind == InputRequestKind.TimedWait));

                if (session.Host.Engine.Status == EngineStepStatus.Running)
                {
                    ExecuteTurnWithBudgetLocked(
                        session,
                        session.MaxStepInstructionsPerTurn,
                        _hostOptions.StepWallClockTimeout,
                        session.AutoRollbackOnError);
                }

                session.BumpPumpEpochAndEnsurePump();
            }
            else
            {
                session.RefreshYieldPump();
            }

            return true;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<SessionHitTestActionResult> HitTestAndClickAsync(
        Guid sessionId,
        Guid userId,
        float logicalX,
        float logicalY,
        int mouseButton = 0,
        bool submitIfInteractive = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);
        int maxInstructions = await GetMaxStepInstructionsAsync(cancellationToken).ConfigureAwait(false);

            await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            session.MaxStepInstructionsPerTurn = maxInstructions;

            EmueraEngine engine = session.Host.Engine;
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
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
                session.EffectiveStatus != EngineStepStatus.Faulted &&
                engine.Status == EngineStepStatus.WaitingInput &&
                engine.PendingInputRequest is { } pending)
            {
                InputResponse? candidateResponse = BuildClickInputResponse(pending, hit, hitSlots);
                if (candidateResponse is not null)
                {
                    session.ClearFaultNotice();
                    engine.SubmitInput(candidateResponse);
                    submitted = engine.Status == EngineStepStatus.Running;
                    if (submitted)
                    {
                        ExecuteTurnWithBudgetLocked(session, maxInstructions, _hostOptions.StepWallClockTimeout, session.AutoRollbackOnError);
                        session.BumpPumpEpochAndEnsurePump();
                    }
                }
            }

            return new SessionHitTestActionResult(
                HitTest: hit,
                HitTestSlots: hitSlots,
                InputSubmitted: submitted,
                Snapshot: session.BuildSnapshot());
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<SessionHitTestRenderResult> HitTestAndClickForRenderAsync(
        Guid sessionId,
        Guid userId,
        float logicalX,
        float logicalY,
        int mouseButton = 0,
        bool submitIfInteractive = true,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);
        int maxInstructions = await GetMaxStepInstructionsAsync(cancellationToken).ConfigureAwait(false);

        ConsoleHitTestResult hit;
        InputHitTestSlots hitSlots;
        bool submitted = false;
        RuntimeSessionRenderState renderState;
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            session.MaxStepInstructionsPerTurn = maxInstructions;

            EmueraEngine engine = session.Host.Engine;
            long effectiveElapsedMs = session.ElapsedAnimationMs;
            engine.ElapsedAnimationMs = effectiveElapsedMs;
            ConsoleScene preClickScene = engine.ConsoleBuffer.CaptureScene(
                elapsedAnimationMs: effectiveElapsedMs,
                includeDynamicAssetVersions: true);
            hit = ConsoleHitTester.HitTestLogicalPoint(
                preClickScene,
                logicalX,
                logicalY,
                engine.Graphics,
                engine.Sprites);
            int normalizedButton = InputHitTestSlots.NormalizeMouseButton(mouseButton, defaultToLeft: false);
            hitSlots = hit.ToInputHitTestSlots(normalizedButton);

            bool sceneMayHaveChanged = false;
            if (submitIfInteractive &&
                session.EffectiveStatus != EngineStepStatus.Faulted &&
                engine.Status == EngineStepStatus.WaitingInput &&
                engine.PendingInputRequest is { } pending)
            {
                InputResponse? candidateResponse = BuildClickInputResponse(pending, hit, hitSlots);
                if (candidateResponse is not null)
                {
                    long preFrameSeq = session.CurrentPublishedFrameSequence;
                    long? prePendingGen = engine.PendingInputRequest?.GenerationId;
                    session.ClearFaultNotice();
                    engine.SubmitInput(candidateResponse);
                    submitted = engine.Status == EngineStepStatus.Running;
                    if (submitted)
                    {
                        ExecuteTurnWithBudgetLocked(session, maxInstructions, _hostOptions.StepWallClockTimeout, session.AutoRollbackOnError);
                        session.BumpPumpEpochAndEnsurePump();
                    }

                    sceneMayHaveChanged = submitted
                        || session.CurrentPublishedFrameSequence != preFrameSeq
                        || engine.PendingInputRequest?.GenerationId != prePendingGen;
                }
            }

            renderState = CaptureRenderStateLocked(
                session,
                afterAudioEventSequence: afterAudioEventSequence,
                preCapturedScene: sceneMayHaveChanged ? null : preClickScene);
        }
        finally
        {
            session.Gate.Release();
        }

        if (acknowledgeFrame && renderState.FrameSequence > 0)
        {
            session.AcknowledgeFrame(renderState.FrameSequence);
        }

        return new SessionHitTestRenderResult(
            HitTest: hit,
            HitTestSlots: hitSlots,
            InputSubmitted: submitted,
            RenderState: renderState);
    }

    public async Task<bool> UpdatePointerHoverAsync(
        Guid sessionId,
        Guid userId,
        float logicalX,
        float logicalY,
        bool isInsideViewport = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session) || session.UserId != userId || session.IsDisposed)
        {
            return false;
        }

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.IsDisposed)
            {
                return false;
            }

            return ApplyPointerHoverToEngine(session.Host.Engine, logicalX, logicalY, isInsideViewport);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    internal static bool ApplyPointerHoverToEngine(
        EmueraEngine engine,
        float logicalX,
        float logicalY,
        bool isInsideViewport)
    {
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

    private static void ExecuteTurnWithBudgetLocked(
        ManagedSession session,
        int maxInstructions,
        TimeSpan wallClockTimeout,
        bool autoRollbackOnError)
    {
        EmueraEngine engine = session.Host.Engine;
        int remaining = Math.Max(1, maxInstructions);
        TimeSpan effectiveTimeout = wallClockTimeout > TimeSpan.Zero ? wallClockTimeout : TimeSpan.FromSeconds(5);
        var sw = Stopwatch.StartNew();
        long seqBefore = session.CurrentPublishedFrameSequence;

        session.SetSuppressSignalPush(true);
        try
        {
            while (remaining > 0)
            {
                int slice = Math.Min(StepSliceInstructions, remaining);
                session.YieldDetector.ResetTurnFlags();
                engine.ElapsedAnimationMs = session.ElapsedAnimationMs;

                EngineStepStatus status = engine.Step(slice);
                int executed = Math.Max(1, engine.LastStepInstructionCount);
                if (status is EngineStepStatus.WaitingInput or EngineStepStatus.WaitingAsync or EngineStepStatus.Completed)
                {
                    break;
                }

                if (status == EngineStepStatus.Faulted)
                {
                    string faultMessage = FormatEngineFaultMessage(engine);
                    HandleFaultOrTimeoutLocked(session, faultMessage, autoRollbackOnError, engineAlreadyEmittedFault: true);
                    break;
                }

                if (status == EngineStepStatus.Yielded && session.YieldDetector.ExplicitYieldEmitted)
                {
                    // Explicit script AWAIT / YieldFrame suspension.
                    break;
                }

                remaining -= executed;
                if (remaining <= 0 || sw.Elapsed >= effectiveTimeout)
                {
                    string timeoutMessage = $"Execution aborted: turn exceeded step instruction limit ({maxInstructions}) or timeout ({effectiveTimeout.TotalMilliseconds:F0} ms) — possible infinite loop.";
                    HandleFaultOrTimeoutLocked(session, timeoutMessage, autoRollbackOnError, engineAlreadyEmittedFault: false);
                    break;
                }
            }
        }
        finally
        {
            session.SetSuppressSignalPush(false);
        }

        if (session.CurrentPublishedFrameSequence > seqBefore)
        {
            session.BroadcastLatestSignal();
        }
    }

    private static void ExecuteLowRedrawAwaitBatchLocked(
        ManagedSession session,
        int maxInstructions,
        TimeSpan wallClockTimeout,
        bool autoRollbackOnError)
    {
        EmueraEngine engine = session.Host.Engine;
        int remaining = Math.Max(1, maxInstructions);
        TimeSpan effectiveTimeout = wallClockTimeout > TimeSpan.Zero ? wallClockTimeout : TimeSpan.FromSeconds(5);
        var sw = Stopwatch.StartNew();
        long seqBefore = session.CurrentPublishedFrameSequence;

        session.SetSuppressSignalPush(true);
        try
        {
            while (remaining > 0)
            {
                int slice = Math.Min(StepSliceInstructions, remaining);
                session.YieldDetector.ResetTurnFlags();
                engine.ElapsedAnimationMs = session.ElapsedAnimationMs;

                EngineStepStatus status = engine.Step(slice);
                int executed = Math.Max(1, engine.LastStepInstructionCount);
                if (status is EngineStepStatus.WaitingInput or EngineStepStatus.WaitingAsync or EngineStepStatus.Completed)
                {
                    break;
                }

                if (status == EngineStepStatus.Faulted)
                {
                    string faultMessage = FormatEngineFaultMessage(engine);
                    HandleFaultOrTimeoutLocked(session, faultMessage, autoRollbackOnError, engineAlreadyEmittedFault: true);
                    break;
                }

                if (status == EngineStepStatus.Yielded && session.YieldDetector.ExplicitYieldEmitted)
                {
                    remaining -= executed;
                    if (remaining <= 0 || sw.Elapsed >= effectiveTimeout)
                    {
                        string timeoutMessage = $"Execution aborted: turn exceeded step instruction limit ({maxInstructions}) or timeout ({effectiveTimeout.TotalMilliseconds:F0} ms) — possible infinite loop.";
                        HandleFaultOrTimeoutLocked(session, timeoutMessage, autoRollbackOnError, engineAlreadyEmittedFault: false);
                        break;
                    }

                    if (engine.CurrentRedrawMode != 0 ||
                        engine.LastAwaitMilliseconds > 1 ||
                        sw.ElapsedMilliseconds >= 16)
                    {
                        break;
                    }

                    continue;
                }

                remaining -= executed;
                if (remaining <= 0 || sw.Elapsed >= effectiveTimeout)
                {
                    string timeoutMessage = $"Execution aborted: turn exceeded step instruction limit ({maxInstructions}) or timeout ({effectiveTimeout.TotalMilliseconds:F0} ms) — possible infinite loop.";
                    HandleFaultOrTimeoutLocked(session, timeoutMessage, autoRollbackOnError, engineAlreadyEmittedFault: false);
                    break;
                }
            }
        }
        finally
        {
            session.SetSuppressSignalPush(false);
        }

        if (session.CurrentPublishedFrameSequence > seqBefore)
        {
            session.BroadcastLatestSignal();
        }
    }

    private static void HandleFaultOrTimeoutLocked(
        ManagedSession session,
        string faultMessage,
        bool autoRollbackOnError,
        bool engineAlreadyEmittedFault)
    {
        EmueraEngine engine = session.Host.Engine;
        session.CaptureLastFaultSummary(Hypera.Runtime.Replay.MinimalReproExporter.CaptureFaultSummary(engine));
        if (autoRollbackOnError && engine.CanUndo && engine.TryUndo())
        {
            session.MarkAutoRolledBackFault(faultMessage);
            return;
        }

        session.MarkFaulted(faultMessage);
        if (!engineAlreadyEmittedFault)
        {
            session.PublishSyntheticFrameLocked(DisplayFrameReason.Faulted);
        }
    }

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
