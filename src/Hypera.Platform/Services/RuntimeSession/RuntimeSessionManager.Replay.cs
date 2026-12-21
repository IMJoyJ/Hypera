using Hypera.Database.Sqlite;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;
using Hypera.Runtime.Replay;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    public const int MaxUploadedReplayBytes = IRuntimeSessionManager.MaxUploadedReplayBytes;

    private static readonly ReplayReadOptions s_platformReplayReadOptions = new()
    {
        MaxHeaderJsonBytes = 512 * 1024,
        MaxUncompressedEventsBytes = 16L * 1024 * 1024,
        MaxCompressedEventsBytes = MaxUploadedReplayBytes,
        MaxEventCount = 1_000_000,
        MaxKeyframeCount = 256,
        MaxSingleSnapshotBytes = 16 * 1024 * 1024,
        MaxTotalSnapshotBytes = 64L * 1024 * 1024,
    };

    public async Task<ReplayLiveSnapshot> GetSessionReplayStatusAsync(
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
            session.Touch();
            return BuildReplayLiveSnapshotLocked(session);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<ReplayLiveSnapshot> StartSessionReplayRecordingAsync(
        Guid sessionId,
        Guid userId,
        int keyframeInterval = 10,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            if (session.ReplayPlayer is not null)
            {
                StopReplayPlaybackLocked(session);
            }

            session.ReplayRecorder?.Dispose();
            session.ReplayRecorder = new ReplayRecorder(
                session.Host.Engine,
                new ReplayRecordingOptions
                {
                    CaptureFromCurrentState = !session.Host.Engine.IsAtCleanInitialState,
                    KeyframeIntervalInputs = Math.Clamp(keyframeInterval, 0, 100),
                    MaxEvents = 500_000,
                    MaxKeyframes = 64,
                });

            return BuildReplayLiveSnapshotLocked(session);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeReplayExport?> StopSessionReplayRecordingAsync(
        Guid sessionId,
        Guid userId,
        bool saveTape = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            ReplayRecorder? recorder = session.ReplayRecorder;
            session.ReplayRecorder = null;
            if (recorder is null)
            {
                return null;
            }

            try
            {
                recorder.Stop();
                if (!saveTape)
                {
                    return null;
                }

                ReplayTape tape = recorder.BuildTape(session.LastFaultSummary);
                byte[] bytes = ReplayCodec.Serialize(tape);
                return new RuntimeReplayExport(bytes, tape.Header, session.Host.Engine.ComputeGameKey());
            }
            finally
            {
                recorder.Dispose();
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeReplayExport> ExportSessionMinimalReproAsync(
        Guid sessionId,
        Guid userId,
        int maxTrailingInputs = 50,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            int clampedTail = Math.Clamp(maxTrailingInputs, 1, 200);
            ReplayTape tape;
            if (session.ReplayRecorder is { } recorder)
            {
                tape = MinimalReproExporter.ExportFromRecorder(recorder, clampedTail, session.LastFaultSummary);
            }
            else
            {
                EmueraEngine engine = session.Host.Engine;
                bool includeLastInput = session.LastFaultAutoRolledBack &&
                                        engine.Status == EngineStepStatus.WaitingInput &&
                                        engine.LastAcceptedInput is not null;
                tape = MinimalReproExporter.ExportFromEngineState(
                    engine,
                    faultSummary: session.LastFaultSummary,
                    includeLastAcceptedInput: includeLastInput);
            }

            byte[] bytes = ReplayCodec.Serialize(tape);
            return new RuntimeReplayExport(bytes, tape.Header, session.Host.Engine.ComputeGameKey());
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<SessionReplayPlaybackResult> StartSessionReplayPlaybackAsync(
        Guid sessionId,
        Guid userId,
        ReadOnlyMemory<byte> hrepBytes,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        if (hrepBytes.IsEmpty)
        {
            return new SessionReplayPlaybackResult(
                false,
                "Replay payload is empty.",
                new ReplayLiveSnapshot(ReplayMode.Idle, 0, 0, 0, 0, false, false));
        }

        if (hrepBytes.Length > MaxUploadedReplayBytes)
        {
            return new SessionReplayPlaybackResult(
                false,
                $"Replay file exceeds the maximum allowed size ({MaxUploadedReplayBytes / (1024 * 1024)} MiB).",
                new ReplayLiveSnapshot(ReplayMode.Idle, 0, 0, 0, 0, false, false));
        }

        if (!ReplayCodec.TryDeserialize(hrepBytes.Span, out ReplayTape? tape, out _, out string? parseErr, s_platformReplayReadOptions) ||
            tape is null)
        {
            return new SessionReplayPlaybackResult(
                false,
                parseErr ?? "Invalid .hrp replay file.",
                new ReplayLiveSnapshot(ReplayMode.Idle, 0, 0, 0, 0, false, false));
        }

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            session.SetMessageSkipLocked(false);
            session.DisposeReplayResourcesLocked();

            EmueraEngine targetEngine = session.Host.Engine;
            Func<long, INondeterministicBoundary, EmueraEngine>? cleanFactory = null;
            if (!tape.Header.StartsFromSnapshot)
            {
                SharedGamePackage shared = session.Host.CreateSharedPackage();
                cleanFactory = (seed, boundary) => CreateCleanPlatformReplayEngineLocked(session, shared, seed, boundary);
                targetEngine = cleanFactory(tape.Header.InitialRandomSeed, SystemNondeterministicBoundary.Default);
            }

            var player = new ReplayPlayer(targetEngine, tape);
            ReplayStepResult init = player.Initialize(cleanFactory);
            if (!init.Succeeded)
            {
                player.Dispose();
                session.ReplayCleanHost?.Dispose();
                session.ReplayCleanHost = null;
                return new SessionReplayPlaybackResult(
                    false,
                    init.Divergence?.Message ?? "Failed to initialize replay playback.",
                    BuildReplayLiveSnapshotLocked(session),
                    Header: tape.Header);
            }

            session.ReplayPlayer = player;
            SyncReplayEngineBackToPrimaryLocked(session);
            session.ClearFaultNotice();
            session.InvalidateFocusableTargetsCache();
            session.PublishSyntheticFrameLocked(DisplayFrameReason.RedrawFlush);
            session.BroadcastLatestSignal();

            return new SessionReplayPlaybackResult(
                true,
                null,
                BuildReplayLiveSnapshotLocked(session),
                session.BuildSnapshot(),
                tape.Header);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<SessionReplayStepResult> StepSessionReplayAsync(
        Guid sessionId,
        Guid userId,
        int steps = 1,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            if (session.ReplayPlayer is null)
            {
                return new SessionReplayStepResult(
                    false,
                    true,
                    false,
                    "No active replay playback on this session.",
                    BuildReplayLiveSnapshotLocked(session),
                    session.BuildSnapshot());
            }

            int clampedSteps = Math.Clamp(steps, 1, 64);
            ReplayStepResult? last = null;
            for (int i = 0; i < clampedSteps; i++)
            {
                last = session.ReplayPlayer.StepNextInput();
                if (!last.Succeeded || last.IsCompleted)
                {
                    break;
                }
            }

            SyncReplayEngineBackToPrimaryLocked(session);
            session.InvalidateFocusableTargetsCache();
            session.PublishSyntheticFrameLocked(DisplayFrameReason.RedrawFlush);
            session.BroadcastLatestSignal();

            return new SessionReplayStepResult(
                Succeeded: last?.Succeeded ?? true,
                IsCompleted: last?.IsCompleted ?? true,
                FaultReproduced: last?.FaultReproduced ?? false,
                ErrorMessage: last?.Divergence?.Message,
                Status: BuildReplayLiveSnapshotLocked(session),
                Snapshot: session.BuildSnapshot());
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<SessionReplayStepResult> SeekSessionReplayAsync(
        Guid sessionId,
        Guid userId,
        int targetInputIndex,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            if (session.ReplayPlayer is null)
            {
                return new SessionReplayStepResult(
                    false,
                    true,
                    false,
                    "No active replay playback on this session.",
                    BuildReplayLiveSnapshotLocked(session),
                    session.BuildSnapshot());
            }

            Func<long, INondeterministicBoundary, EmueraEngine>? cleanFactory = null;
            if (!session.ReplayPlayer.Tape.Header.StartsFromSnapshot)
            {
                SharedGamePackage shared = session.Host.CreateSharedPackage();
                cleanFactory = (seed, boundary) => CreateCleanPlatformReplayEngineLocked(session, shared, seed, boundary);
            }

            ReplaySeekResult seek = session.ReplayPlayer.SeekToInputIndex(targetInputIndex, cleanFactory, cancellationToken);
            SyncReplayEngineBackToPrimaryLocked(session);
            session.InvalidateFocusableTargetsCache();
            session.PublishSyntheticFrameLocked(DisplayFrameReason.RedrawFlush);
            session.BroadcastLatestSignal();

            return new SessionReplayStepResult(
                Succeeded: seek.Succeeded,
                IsCompleted: session.ReplayPlayer.IsAtEnd,
                FaultReproduced: seek.EngineStatus == EngineStepStatus.Faulted && session.ReplayPlayer.Tape.Header.FaultSummary is not null,
                ErrorMessage: seek.Divergence?.Message,
                Status: BuildReplayLiveSnapshotLocked(session),
                Snapshot: session.BuildSnapshot());
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeSessionSnapshot> StopSessionReplayPlaybackAsync(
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
            session.Touch();
            StopReplayPlaybackLocked(session);
            session.InvalidateFocusableTargetsCache();
            session.ClearFaultNotice();
            session.PublishSyntheticFrameLocked(DisplayFrameReason.RedrawFlush);
            session.BumpPumpEpochAndEnsurePump();
            session.BroadcastLatestSignal();
            return session.BuildSnapshot();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private static EmueraEngine CreateCleanPlatformReplayEngineLocked(
        ManagedSession session,
        SharedGamePackage shared,
        long seed,
        INondeterministicBoundary boundary)
    {
        session.ReplayCleanHost?.Dispose();
        session.ReplayCleanHost = HyperaGameHost.LoadFromVfs(
            session.Host.FileSystem,
            ownsVfs: false,
            new HyperaGameLoadOptions
            {
                SharedPackage = shared,
                WritableStorage = session.Host.WritableStorage,
                AudioBackend = session.AudioTracker,
                DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                RandomSeed = seed,
                Boundary = boundary,
                AutoStartSystemFlow = false,
            });
        return session.ReplayCleanHost.Engine;
    }

    private static void SyncReplayEngineBackToPrimaryLocked(ManagedSession session)
    {
        if (session.ReplayPlayer is null)
        {
            return;
        }

        EmueraEngine replayEngine = session.ReplayPlayer.Engine;
        if (ReferenceEquals(replayEngine, session.Host.Engine))
        {
            return;
        }

        // Mirror the current clean-host replay state into session.Host.Engine so Web UI rendering,
        // asset reading, and FocusableTarget projection work seamlessly without branching.
        byte[] stateBytes = replayEngine.ExportSaveState(new SaveStateCaptureOptions { Summary = "Replay frame sync" });
        session.Host.Engine.ImportSaveState(stateBytes, new SaveStateRestoreOptions { PushUndoCheckpoint = false, RestoreAudio = false });
    }

    private static void StopReplayPlaybackLocked(ManagedSession session)
    {
        if (session.ReplayPlayer is null)
        {
            return;
        }

        SyncReplayEngineBackToPrimaryLocked(session);
        session.ReplayPlayer.DetachAndResumeLive();
        session.ReplayPlayer.Dispose();
        session.ReplayPlayer = null;
        session.ReplayCleanHost?.Dispose();
        session.ReplayCleanHost = null;
    }

    private static ReplayLiveSnapshot BuildReplayLiveSnapshotLocked(ManagedSession session)
    {
        if (session.ReplayRecorder is { IsRecording: true } rec)
        {
            return rec.GetLiveSnapshot();
        }

        if (session.ReplayPlayer is { } player)
        {
            return player.GetLiveSnapshot();
        }

        return new ReplayLiveSnapshot(
            Mode: ReplayMode.Idle,
            CurrentInputIndex: 0,
            TotalInputCount: 0,
            EventCount: 0,
            KeyframeCount: 0,
            StartsFromSnapshot: false,
            UseNewRandom: session.Host.Engine.Module.CompilerOptions.UseNewRandom,
            GameTitle: session.Host.Engine.FastVariables?.GameBase.Title);
    }
}
