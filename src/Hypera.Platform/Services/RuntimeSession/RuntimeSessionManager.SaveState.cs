using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    public async Task<RuntimeSaveStateExport> ExportSaveStateAsync(
        Guid sessionId,
        Guid userId,
        string? summary = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            EmueraEngine engine = session.Host.Engine;
            byte[] hssBytes = engine.ExportSaveState(new SaveStateCaptureOptions
            {
                Summary = summary,
            });
            SaveStateMetadata metadata = SaveStateCodec.PeekMetadata(hssBytes);
            string gameKey = engine.ComputeGameKey();

            return new RuntimeSaveStateExport(hssBytes, metadata, gameKey);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<RuntimeSaveStateImportResult> ImportSaveStateAsync(
        Guid sessionId,
        Guid userId,
        ReadOnlyMemory<byte> hssBytes,
        bool pushUndo = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        if (hssBytes.IsEmpty)
        {
            return new RuntimeSaveStateImportResult(
                Succeeded: false,
                ErrorMessage: "Save state payload is empty.",
                FailureReason: SaveStateRestoreFailureReason.InvalidFormat,
                Snapshot: null);
        }

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            EmueraEngine engine = session.Host.Engine;
            long seqBefore = session.CurrentPublishedFrameSequence;
            bool wasFaulted = session.EffectiveStatus == EngineStepStatus.Faulted;

            SaveStateRestoreResult restoreResult;
            session.SetSuppressSignalPush(true);
            try
            {
                restoreResult = engine.ImportSaveState(
                    hssBytes.Span,
                    new SaveStateRestoreOptions
                    {
                        PushUndoCheckpoint = pushUndo,
                    });

                if (restoreResult.Succeeded)
                {
                    session.SetMessageSkipLocked(false);
                    session.InvalidateFocusableTargetsCache();
                    session.ClearFaultNotice();
                    if (session.CurrentPublishedFrameSequence <= seqBefore || wasFaulted)
                    {
                        session.PublishSyntheticFrameLocked(DisplayFrameReason.RedrawFlush);
                    }

                    session.BumpPumpEpochAndEnsurePump();
                }
            }
            finally
            {
                session.SetSuppressSignalPush(false);
            }

            if (!restoreResult.Succeeded)
            {
                SaveStateRestoreFailureReason reason = restoreResult.FailureReason == SaveStateRestoreFailureReason.None
                    ? SaveStateRestoreFailureReason.CorruptPayload
                    : restoreResult.FailureReason;

                return new RuntimeSaveStateImportResult(
                    Succeeded: false,
                    ErrorMessage: restoreResult.ErrorMessage ?? "Failed to restore save state.",
                    FailureReason: reason,
                    Snapshot: null,
                    Metadata: restoreResult.Metadata);
            }

            session.BroadcastLatestSignal();
            return new RuntimeSaveStateImportResult(
                Succeeded: true,
                ErrorMessage: null,
                FailureReason: SaveStateRestoreFailureReason.None,
                Snapshot: session.BuildSnapshot(),
                Metadata: restoreResult.Metadata);
        }
        finally
        {
            session.Gate.Release();
        }
    }
}
