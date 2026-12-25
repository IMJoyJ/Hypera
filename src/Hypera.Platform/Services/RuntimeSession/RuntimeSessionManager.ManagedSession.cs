using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Hypera.Persistence.Replay;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;
using MinorShift.Emuera.Runtime.Utils.PluginSystem;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    private sealed partial class ManagedSession
    {
        private readonly PluginManager? _pluginManager;
        private readonly string? _extractedPluginsDir;
        private readonly TimeSpan _stepWallClockTimeout;
        private readonly Stopwatch _animationClock = Stopwatch.StartNew();
        private readonly object _signalSync = new();
        private readonly List<SessionFrameSubscription> _subscriptions = [];

        private long _lastActiveTicks;
        private long _publishedFrameSeq;
        private long _ackedFrameSeq;
        private long _pumpEpoch;
        private long _lastYieldedAtTicks;
        private long _pendingAwaitMs;
        private EngineStepStatus _observedStatus;
        private bool _observedCanSkipWait;
        private bool _messageSkipEnabled;
        private SessionFrameSignal? _latestSignal;
        private bool _suppressSignalPush;
        private bool _pumpRunning;
        private CancellationTokenSource? _pumpCts;
        private TaskCompletionSource<bool>? _ackWaiterTcs;
        private string? _faultOverrideMessage;
        private bool _forceFaulted;
        private bool _lastFaultAutoRolledBack;
        private bool _disposed;
        private long _cachedFocusableTargetsFrameSeq = -1;
        private long _cachedFocusableTargetsButtonGen = -1;
        private int _cachedFocusableTargetsScrollOffset = -1;
        private IReadOnlyList<FocusableTargetDto> _cachedFocusableTargets = [];
        private int _focusableTargetsComputeCount;

        public ManagedSession(
            Guid sessionId,
            Guid userId,
            Guid appId,
            Guid versionId,
            string versionLabel,
            string languageCode,
            Guid submissionId,
            HyperaGameHost host,
            WebAudioTracker audioTracker,
            TurnYieldDetector yieldDetector,
            IReadOnlyList<SessionFontDescriptor> customFonts,
            bool autoRollbackOnError,
            int maxStepInstructionsPerTurn,
            TimeSpan stepWallClockTimeout,
            PluginManager? pluginManager,
            string? extractedPluginsDir,
            PlatformPluginResolutionSnapshot pluginState)
        {
            SessionId = sessionId;
            UserId = userId;
            AppId = appId;
            VersionId = versionId;
            VersionLabel = versionLabel;
            LanguageCode = languageCode;
            SubmissionId = submissionId;
            Host = host;
            AudioTracker = audioTracker;
            YieldDetector = yieldDetector;
            CustomFonts = customFonts;
            AutoRollbackOnError = autoRollbackOnError;
            MaxStepInstructionsPerTurn = Math.Max(1, maxStepInstructionsPerTurn);
            _stepWallClockTimeout = stepWallClockTimeout;
            _pluginManager = pluginManager;
            _extractedPluginsDir = extractedPluginsDir;
            PluginState = pluginState;

            DateTime now = DateTime.UtcNow;
            CreatedAtUtc = now;
            _lastActiveTicks = now.Ticks;
            _observedStatus = host.Engine.Status;
            _observedCanSkipWait = ComputeCanSkipWait();
            yieldDetector.FrameCallback = OnEngineFrameReady;
        }

        public Guid SessionId { get; }
        public Guid UserId { get; }
        public Guid AppId { get; }
        public Guid VersionId { get; }
        public string VersionLabel { get; }
        public string LanguageCode { get; }
        public Guid SubmissionId { get; }
        public HyperaGameHost Host { get; }
        public PlatformPluginResolutionSnapshot PluginState { get; }
        public WebAudioTracker AudioTracker { get; }
        public TurnYieldDetector YieldDetector { get; }
        public IReadOnlyList<SessionFontDescriptor> CustomFonts { get; }
        public DateTime CreatedAtUtc { get; }
        public long ElapsedAnimationMs => _animationClock.ElapsedMilliseconds;
        public bool AutoRollbackOnError { get; }
        public int MaxStepInstructionsPerTurn { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public VariableScanSession Scanner { get; } = new();
        public ReplayRecorder? ReplayRecorder { get; set; }
        public ReplayPlayer? ReplayPlayer { get; set; }
        public HyperaGameHost? ReplayCleanHost { get; set; }
        public ReplayFaultSummary? LastFaultSummary { get; private set; }

        public void CaptureLastFaultSummary(ReplayFaultSummary summary) => LastFaultSummary = summary;

        public void DisposeReplayResourcesLocked()
        {
            ReplayRecorder?.Dispose();
            ReplayRecorder = null;
            ReplayPlayer?.Dispose();
            ReplayPlayer = null;
            ReplayCleanHost?.Dispose();
            ReplayCleanHost = null;
        }

        public bool IsDisposed => Volatile.Read(ref _disposed);

        public DateTime LastActiveAtUtc => new(Interlocked.Read(ref _lastActiveTicks), DateTimeKind.Utc);

        public long CurrentPublishedFrameSequence
        {
            get
            {
                lock (_signalSync)
                {
                    return _publishedFrameSeq;
                }
            }
        }

        public EngineStepStatus EffectiveStatus =>
            _forceFaulted ? EngineStepStatus.Faulted : Host.Engine.Status;

        public string? EffectiveFaultMessage =>
            _faultOverrideMessage ?? Host.Engine.FaultException?.Message;

        public bool LastFaultAutoRolledBack => _lastFaultAutoRolledBack;

        public int FocusableTargetsComputeCount => Volatile.Read(ref _focusableTargetsComputeCount);

        public bool IsMessageSkipEnabled
        {
            get
            {
                lock (_signalSync)
                {
                    return _messageSkipEnabled;
                }
            }
        }

        public void Touch() => Interlocked.Exchange(ref _lastActiveTicks, DateTime.UtcNow.Ticks);

        public void SetMessageSkipLocked(bool enabled)
        {
            lock (_signalSync)
            {
                if (_disposed)
                {
                    _messageSkipEnabled = false;
                    Host.Engine.IsMouseSkip = false;
                    _observedCanSkipWait = false;
                    return;
                }

                _messageSkipEnabled = enabled;
                Host.Engine.IsMouseSkip = enabled;
                if (enabled && EffectiveStatus == EngineStepStatus.WaitingAsync && Host.Engine.AsyncWait?.CanSkip == true)
                {
                    Host.Engine.SkipAsyncWait();
                }

                _observedStatus = EffectiveStatus;
                _observedCanSkipWait = ComputeCanSkipWait();
            }
        }

        public void InvalidateFocusableTargetsCache()
        {
            _cachedFocusableTargetsFrameSeq = -1;
            _cachedFocusableTargetsButtonGen = -1;
            _cachedFocusableTargetsScrollOffset = -1;
            _cachedFocusableTargets = [];
        }

        public IReadOnlyList<FocusableTargetDto> GetOrComputeFocusableTargetsLocked(ConsoleScene scene, long frameSeq)
        {
            int scrollOffset = Host.Engine.ConsoleBuffer.ScrollOffsetLines;
            long buttonGen = scene.ActiveButtonGeneration;
            if (frameSeq > 0 &&
                _cachedFocusableTargetsFrameSeq == frameSeq &&
                _cachedFocusableTargetsButtonGen == buttonGen &&
                _cachedFocusableTargetsScrollOffset == scrollOffset)
            {
                return _cachedFocusableTargets;
            }

            EmueraEngine engine = Host.Engine;
            IReadOnlyList<ConsoleFocusableTarget> rawTargets = ConsoleButtonNavigator.CollectActiveTargets(
                engine.ConsoleBuffer,
                scene,
                engine.Graphics,
                engine.Sprites,
                filterOccluded: true);

            IReadOnlyList<FocusableTargetDto> dtos = rawTargets.Count == 0
                ? []
                : MapFocusableTargets(rawTargets);

            Interlocked.Increment(ref _focusableTargetsComputeCount);
            _cachedFocusableTargetsFrameSeq = frameSeq;
            _cachedFocusableTargetsButtonGen = buttonGen;
            _cachedFocusableTargetsScrollOffset = scrollOffset;
            _cachedFocusableTargets = dtos;
            return dtos;
        }

        private static FocusableTargetDto[] MapFocusableTargets(IReadOnlyList<ConsoleFocusableTarget> rawTargets)
        {
            var result = new FocusableTargetDto[rawTargets.Count];
            Dictionary<string, int>? htmlOccurrenceByValue = null;

            for (int i = 0; i < rawTargets.Count; i++)
            {
                ConsoleFocusableTarget target = rawTargets[i];
                bool isCbg = target.Kind == FocusableTargetKind.CbgButton;
                int? cbgValue = target.CbgButtonValue;
                string displayValue = target.DisplayValue;

                string key;
                if (isCbg)
                {
                    key = string.Create(CultureInfo.InvariantCulture, $"cbg:{cbgValue ?? i}");
                }
                else
                {
                    htmlOccurrenceByValue ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    htmlOccurrenceByValue.TryGetValue(displayValue, out int occ);
                    htmlOccurrenceByValue[displayValue] = occ + 1;
                    key = string.Create(CultureInfo.InvariantCulture, $"html:{occ}:{displayValue}");
                }

                LogicalRect bounds = target.Bounds;
                LogicalRect drawBounds = target.EffectiveDrawBounds;
                LogicalPoint activation = target.ActivationPoint;
                result[i] = new FocusableTargetDto(
                    Key: key,
                    DisplayValue: displayValue,
                    Left: bounds.X,
                    Top: bounds.Y,
                    Width: bounds.Width,
                    Height: bounds.Height,
                    CenterX: bounds.X + (bounds.Width * 0.5f),
                    CenterY: bounds.Y + (bounds.Height * 0.5f),
                    ActivationX: activation.X,
                    ActivationY: activation.Y,
                    IsCbg: isCbg,
                    CbgValue: cbgValue,
                    TooltipText: target.TooltipText,
                    IsVisible: target.IsVisible,
                    PreferredScrollOffsetLines: target.PreferredScrollOffsetLines,
                    DrawLeft: drawBounds.X,
                    DrawTop: drawBounds.Y,
                    DrawWidth: drawBounds.Width,
                    DrawHeight: drawBounds.Height);
            }

            return result;
        }

        private bool ComputeCanSkipWait() =>
            (EffectiveStatus == EngineStepStatus.WaitingInput &&
             Host.Engine.PendingInputRequest is { CanSkipWithMessageSkip: true }) ||
            (EffectiveStatus == EngineStepStatus.WaitingAsync &&
             Host.Engine.AsyncWait?.CanSkip == true);

        public void ClearFaultNotice()
        {
            _forceFaulted = false;
            _faultOverrideMessage = null;
            _lastFaultAutoRolledBack = false;
        }

        public void MarkAutoRolledBackFault(string message)
        {
            _forceFaulted = false;
            _faultOverrideMessage = message;
            _lastFaultAutoRolledBack = true;
            InvalidateFocusableTargetsCache();
            lock (_signalSync)
            {
                _messageSkipEnabled = false;
                if (!_disposed)
                {
                    Host.Engine.IsMouseSkip = false;
                }

                _observedStatus = EffectiveStatus;
                _observedCanSkipWait = ComputeCanSkipWait();
            }
        }

        public void MarkFaulted(string message)
        {
            _forceFaulted = true;
            _faultOverrideMessage = message;
            _lastFaultAutoRolledBack = false;
            InvalidateFocusableTargetsCache();
            lock (_signalSync)
            {
                _messageSkipEnabled = false;
                if (!_disposed)
                {
                    Host.Engine.IsMouseSkip = false;
                }

                _observedStatus = EngineStepStatus.Faulted;
                _observedCanSkipWait = false;
            }
        }

        public void EnsureInitialFrameSequence()
        {
            lock (_signalSync)
            {
                if (_publishedFrameSeq == 0)
                {
                    _publishedFrameSeq = 1;
                    _lastYieldedAtTicks = Stopwatch.GetTimestamp();
                    _pendingAwaitMs = EffectiveStatus == EngineStepStatus.Yielded
                        ? Host.Engine.LastAwaitMilliseconds
                        : 0L;
                }

                _observedStatus = EffectiveStatus;
                _observedCanSkipWait = ComputeCanSkipWait();
            }
        }

        public void SetSuppressSignalPush(bool suppress)
        {
            lock (_signalSync)
            {
                _suppressSignalPush = suppress;
            }
        }

        public void BroadcastLatestSignal()
        {
            SessionFrameSignal? signal;
            lock (_signalSync)
            {
                signal = _latestSignal;
            }

            if (signal is not null)
            {
                BroadcastSignal(signal);
            }
        }

        public void PublishSyntheticFrameLocked(DisplayFrameReason reason)
        {
            SessionFrameSignal signal;
            bool pushNow;
            EngineStepStatus status = EffectiveStatus;
            lock (_signalSync)
            {
                if (_disposed)
                {
                    return;
                }

                long seq = ++_publishedFrameSeq;
                long awaitMs = 0L;
                if (reason == DisplayFrameReason.Manual && status == EngineStepStatus.Yielded)
                {
                    awaitMs = _pendingAwaitMs;
                }
                else
                {
                    _lastYieldedAtTicks = Stopwatch.GetTimestamp();
                    _pendingAwaitMs = 0L;
                }

                _observedStatus = status;
                _observedCanSkipWait = status == EngineStepStatus.WaitingInput &&
                                       Host.Engine.PendingInputRequest is { CanSkipWithMessageSkip: true };
                signal = new SessionFrameSignal(
                    SessionId: SessionId,
                    FrameSequence: seq,
                    FlushSequence: Host.Engine.RedrawFlushSequence,
                    Reason: reason,
                    EngineStatus: status,
                    RedrawMode: Host.Engine.CurrentRedrawMode,
                    AwaitMilliseconds: awaitMs);
                _latestSignal = signal;
                pushNow = !_suppressSignalPush;
            }

            if (pushNow)
            {
                BroadcastSignal(signal);
            }
        }

        public ISessionFrameSubscription AddFrameSubscription(bool requireExplicitAck)
        {
            var channel = Channel.CreateBounded<SessionFrameSignal>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
            var sub = new SessionFrameSubscription(this, SessionId, channel, requireExplicitAck);

            CancellationTokenSource? ctsToCancel;
            TaskCompletionSource<bool>? waiterToCancel;
            lock (_signalSync)
            {
                if (_disposed)
                {
                    sub.Complete();
                    throw new ObjectDisposedException(nameof(ManagedSession));
                }

                _subscriptions.Add(sub);
                (ctsToCancel, waiterToCancel) = EnsureYieldPumpLocked();
            }

            CancelDetachedHandles(ctsToCancel, waiterToCancel);
            return sub;
        }

        public void RemoveFrameSubscription(SessionFrameSubscription subscription)
        {
            CancellationTokenSource? ctsToCancel = null;
            TaskCompletionSource<bool>? waiterToRelease = null;
            TaskCompletionSource<bool>? waiterToCancel = null;

            lock (_signalSync)
            {
                _subscriptions.Remove(subscription);
                if (!HasExplicitAckSubscriberLocked())
                {
                    waiterToRelease = _ackWaiterTcs;
                    _ackWaiterTcs = null;
                }

                if (_subscriptions.Count == 0)
                {
                    _messageSkipEnabled = false;
                    if (!_disposed)
                    {
                        Host.Engine.IsMouseSkip = false;
                    }

                    (ctsToCancel, waiterToCancel) = DetachPumpHandlesLocked();
                }
                else
                {
                    (ctsToCancel, waiterToCancel) = EnsureYieldPumpLocked();
                }
            }

            waiterToRelease?.TrySetResult(true);
            CancelDetachedHandles(ctsToCancel, waiterToCancel);
        }

        public void AcknowledgeFrame(long frameSequence)
        {
            TaskCompletionSource<bool>? waiterToRelease = null;
            CancellationTokenSource? ctsToCancel = null;
            TaskCompletionSource<bool>? waiterToCancel = null;

            lock (_signalSync)
            {
                if (_disposed)
                {
                    return;
                }

                if (frameSequence > _ackedFrameSeq)
                {
                    _ackedFrameSeq = frameSequence;
                }

                if (_ackedFrameSeq >= _publishedFrameSeq)
                {
                    waiterToRelease = _ackWaiterTcs;
                    _ackWaiterTcs = null;
                }

                (ctsToCancel, waiterToCancel) = EnsureYieldPumpLocked();
            }

            waiterToRelease?.TrySetResult(true);
            CancelDetachedHandles(ctsToCancel, waiterToCancel);
        }

        public void BumpPumpEpochAndEnsurePump()
        {
            CancellationTokenSource? oldCts;
            TaskCompletionSource<bool>? oldWaiter;
            CancellationTokenSource? extraCts;
            TaskCompletionSource<bool>? extraWaiter;

            lock (_signalSync)
            {
                if (_disposed)
                {
                    return;
                }

                _pumpEpoch++;
                _observedStatus = EffectiveStatus;
                _observedCanSkipWait = ComputeCanSkipWait();
                (oldCts, oldWaiter) = DetachPumpHandlesLocked();
                (extraCts, extraWaiter) = EnsureYieldPumpLocked();
            }

            CancelDetachedHandles(oldCts, oldWaiter);
            CancelDetachedHandles(extraCts, extraWaiter);
        }

        public void RefreshYieldPump()
        {
            CancellationTokenSource? ctsToCancel;
            TaskCompletionSource<bool>? waiterToCancel;
            lock (_signalSync)
            {
                if (_disposed)
                {
                    return;
                }

                _observedStatus = EffectiveStatus;
                _observedCanSkipWait = ComputeCanSkipWait();
                (ctsToCancel, waiterToCancel) = EnsureYieldPumpLocked();
            }

            CancelDetachedHandles(ctsToCancel, waiterToCancel);
        }

        private void OnEngineFrameReady(DisplayFrameNotification notification)
        {
            SessionFrameSignal signal;
            bool pushNow;
            EngineStepStatus status = _forceFaulted ? EngineStepStatus.Faulted : notification.EngineStatus;
            lock (_signalSync)
            {
                if (_disposed)
                {
                    return;
                }

                long seq = ++_publishedFrameSeq;
                _lastYieldedAtTicks = Stopwatch.GetTimestamp();
                _pendingAwaitMs = status == EngineStepStatus.Yielded
                    ? notification.AwaitMilliseconds
                    : 0L;
                _observedStatus = status;
                _observedCanSkipWait = status == EngineStepStatus.WaitingInput &&
                                       Host.Engine.PendingInputRequest is { CanSkipWithMessageSkip: true };

                signal = new SessionFrameSignal(
                    SessionId: SessionId,
                    FrameSequence: seq,
                    FlushSequence: notification.FlushSequence,
                    Reason: notification.Reason,
                    EngineStatus: status,
                    RedrawMode: notification.RedrawMode,
                    AwaitMilliseconds: _pendingAwaitMs);
                _latestSignal = signal;
                pushNow = !_suppressSignalPush;
            }

            if (pushNow)
            {
                BroadcastSignal(signal);
            }
        }

        private void BroadcastSignal(SessionFrameSignal signal)
        {
            SessionFrameSubscription[] snapshot;
            lock (_signalSync)
            {
                if (_disposed || _subscriptions.Count == 0)
                {
                    return;
                }

                snapshot = _subscriptions.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].TryPublish(signal);
            }
        }

        private bool HasExplicitAckSubscriberLocked()
        {
            for (int i = 0; i < _subscriptions.Count; i++)
            {
                if (_subscriptions[i].RequireExplicitAck)
                {
                    return true;
                }
            }

            return false;
        }

        private (CancellationTokenSource? Cts, TaskCompletionSource<bool>? Waiter) DetachPumpHandlesLocked()
        {
            CancellationTokenSource? cts = _pumpCts;
            _pumpCts = null;
            TaskCompletionSource<bool>? waiter = _ackWaiterTcs;
            _ackWaiterTcs = null;
            return (cts, waiter);
        }

        private static void CancelDetachedHandles(CancellationTokenSource? cts, TaskCompletionSource<bool>? waiter)
        {
            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed by RunYieldPumpAsync completion
                }
            }

            waiter?.TrySetCanceled();
        }

        private bool ShouldPumpLocked() =>
            !_disposed &&
            _subscriptions.Count > 0 &&
            (_observedStatus is EngineStepStatus.Yielded or EngineStepStatus.Running or EngineStepStatus.WaitingAsync ||
             (_messageSkipEnabled && _observedCanSkipWait));

        private (CancellationTokenSource? Cts, TaskCompletionSource<bool>? Waiter) EnsureYieldPumpLocked()
        {
            bool shouldPump = ShouldPumpLocked();

            if (!shouldPump)
            {
                return DetachPumpHandlesLocked();
            }

            if (_pumpRunning || _pumpCts is not null)
            {
                return (null, null);
            }

            _pumpCts = new CancellationTokenSource();
            _pumpRunning = true;
            CancellationTokenSource ownCts = _pumpCts;
            _ = Task.Run(() => RunYieldPumpAsync(ownCts), CancellationToken.None);
            return (null, null);
        }

        private async Task RunYieldPumpAsync(CancellationTokenSource ownCts)
        {
            CancellationToken ct = ownCts.Token;
            try
            {
                while (!ct.IsCancellationRequested && !IsDisposed)
                {
                    long targetSeq;
                    long yieldedAtTicks;
                    long awaitMs;
                    long epoch;
                    bool waitForAck;
                    bool isSkipWait;
                    bool isWaitingAsync;
                    Task? ackTask = null;

                    lock (_signalSync)
                    {
                        if (!ShouldPumpLocked())
                        {
                            return;
                        }

                        isWaitingAsync = _observedStatus == EngineStepStatus.WaitingAsync;
                        isSkipWait = _observedStatus == EngineStepStatus.WaitingInput &&
                                     _messageSkipEnabled &&
                                     _observedCanSkipWait;
                        targetSeq = _publishedFrameSeq;
                        yieldedAtTicks = _lastYieldedAtTicks;
                        awaitMs = isSkipWait ? 0L : _pendingAwaitMs;
                        epoch = _pumpEpoch;
                        waitForAck = HasExplicitAckSubscriberLocked() && _ackedFrameSeq < targetSeq;
                        if (waitForAck)
                        {
                            _ackWaiterTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            ackTask = _ackWaiterTcs.Task;
                        }
                    }

                    if (waitForAck && ackTask is not null)
                    {
                        using var ackTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        ackTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                        try
                        {
                            await ackTask.WaitAsync(ackTimeoutCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // Backpressure safety timeout elapsed; continue so session never stalls permanently.
                        }

                        continue;
                    }

                    if (isWaitingAsync)
                    {
                        await Host.Engine.WhenAsyncReady(ct).ConfigureAwait(false);
                    }
                    else if (isSkipWait)
                    {
                        await Task.Delay(1, ct).ConfigureAwait(false);
                    }
                    else if (awaitMs > 1)
                    {
                        long elapsedTicks = Stopwatch.GetTimestamp() - yieldedAtTicks;
                        long elapsedMs = (long)(elapsedTicks * 1000.0 / Stopwatch.Frequency);
                        long remainingDelayMs = awaitMs - Math.Max(0L, elapsedMs);
                        if (remainingDelayMs > 0)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(remainingDelayMs), ct).ConfigureAwait(false);
                        }
                    }
                    else if (awaitMs == 1 && Host.Engine.CurrentRedrawMode != 0)
                    {
                        long elapsedTicks = Stopwatch.GetTimestamp() - yieldedAtTicks;
                        if (elapsedTicks * 1000.0 / Stopwatch.Frequency < 1.0)
                        {
                            await Task.Delay(1, ct).ConfigureAwait(false);
                        }
                    }

                    await Gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_disposed || ct.IsCancellationRequested)
                        {
                            return;
                        }

                        lock (_signalSync)
                        {
                            if (_disposed || _subscriptions.Count == 0 || _pumpEpoch != epoch)
                            {
                                continue;
                            }
                        }

                        EngineStepStatus currentStatus = EffectiveStatus;
                        InputRequest? skipReq = null;
                        bool canSkipNow = false;
                        if (currentStatus == EngineStepStatus.WaitingInput)
                        {
                            lock (_signalSync)
                            {
                                if (!_disposed &&
                                    _subscriptions.Count > 0 &&
                                    _messageSkipEnabled &&
                                    Host.Engine.PendingInputRequest is { CanSkipWithMessageSkip: true } req)
                                {
                                    skipReq = req;
                                    canSkipNow = true;
                                    Host.Engine.IsMouseSkip = true;
                                }
                            }
                        }

                        if (canSkipNow && skipReq is not null)
                        {
                            Touch();
                            ClearFaultNotice();
                            Host.Engine.SubmitInput(new InputResponse(
                                GenerationId: skipReq.GenerationId,
                                IsTimeout: skipReq.Kind == InputRequestKind.TimedWait));
                            if (Host.Engine.Status == EngineStepStatus.Running)
                            {
                                ExecuteTurnWithBudgetLocked(this, MaxStepInstructionsPerTurn, _stepWallClockTimeout, AutoRollbackOnError);
                            }
                        }
                        else if (currentStatus is EngineStepStatus.Yielded or EngineStepStatus.Running or EngineStepStatus.WaitingAsync)
                        {
                            Touch();
                            ClearFaultNotice();

                            if (currentStatus == EngineStepStatus.WaitingAsync && !Host.Engine.WhenAsyncReady().IsCompleted)
                            {
                                continue;
                            }

                            if (currentStatus != EngineStepStatus.WaitingAsync && Host.Engine.CurrentRedrawMode == 0 && awaitMs <= 1)
                            {
                                ExecuteLowRedrawAwaitBatchLocked(this, MaxStepInstructionsPerTurn, _stepWallClockTimeout, AutoRollbackOnError);
                            }
                            else
                            {
                                ExecuteTurnWithBudgetLocked(this, MaxStepInstructionsPerTurn, _stepWallClockTimeout, AutoRollbackOnError);
                            }
                        }
                        else
                        {
                            lock (_signalSync)
                            {
                                _observedStatus = currentStatus;
                                _observedCanSkipWait = ComputeCanSkipWait();
                            }

                            return;
                        }

                        lock (_signalSync)
                        {
                            _observedStatus = EffectiveStatus;
                            _observedCanSkipWait = ComputeCanSkipWait();
                            if (!ShouldPumpLocked())
                            {
                                return;
                            }
                        }
                    }
                    finally
                    {
                        Gate.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on cancel / dispose / external turn jump
            }
            finally
            {
                lock (_signalSync)
                {
                    _pumpRunning = false;
                    if (ReferenceEquals(_pumpCts, ownCts))
                    {
                        _pumpCts = null;
                    }

                    ownCts.Dispose();

                    if (ShouldPumpLocked() && _pumpCts is null)
                    {
                        _pumpCts = new CancellationTokenSource();
                        _pumpRunning = true;
                        CancellationTokenSource restartCts = _pumpCts;
                        _ = Task.Run(() => RunYieldPumpAsync(restartCts), CancellationToken.None);
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            StopSubscriptionsAndPumpOnDispose();
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DisposeCoreLocked();
            }
            finally
            {
                Gate.Release();
            }
        }

        public void DisposeImmediate()
        {
            StopSubscriptionsAndPumpOnDispose();
            DisposeCoreLocked();
        }

        private void StopSubscriptionsAndPumpOnDispose()
        {
            SessionFrameSubscription[] subs;
            CancellationTokenSource? ctsToCancel;
            TaskCompletionSource<bool>? waiterToCancel;
            lock (_signalSync)
            {
                if (_disposed)
                {
                    return;
                }

                _messageSkipEnabled = false;
                _observedCanSkipWait = false;
                Host.Engine.IsMouseSkip = false;
                _disposed = true;
                (ctsToCancel, waiterToCancel) = DetachPumpHandlesLocked();
                subs = _subscriptions.ToArray();
                _subscriptions.Clear();
            }

            CancelDetachedHandles(ctsToCancel, waiterToCancel);
            for (int i = 0; i < subs.Length; i++)
            {
                subs[i].Complete();
            }
        }

        private void DisposeCoreLocked()
        {
            StopSubscriptionsAndPumpOnDispose();
            DisposeReplayResourcesLocked();
            Host.Engine.IsMouseSkip = false;
            InvalidateFocusableTargetsCache();
            YieldDetector.FrameCallback = null;
            _pluginManager?.Dispose();
            Host.Dispose();
            AudioTracker.Dispose();
            TryDeleteDirectoryQuietly(_extractedPluginsDir);
        }
    }
}
