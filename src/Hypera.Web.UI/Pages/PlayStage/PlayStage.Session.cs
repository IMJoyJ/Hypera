using System.Threading.Channels;
using Hypera.Platform.Services;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Hypera.Web.UI.Components;
using MudBlazor;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    private const int MaxSoftLimitPromptsPerLaunch = 8;

    private async Task StartOrAttachSessionAsync()
    {
        if (!Ui.IsAuthenticated)
        {
            return;
        }

        _loading = true;
        _error = null;
        _lastScaledW = 0;
        _lastScaledH = 0;
        try
        {
            Guid userId = Ui.CurrentUser!.Id;
            RuntimeSessionSnapshot? snapshot = null;

            if (!QueryVersionId.HasValue && string.IsNullOrWhiteSpace(QueryLanguageCode))
            {
                IReadOnlyList<RuntimeSessionSummary> sessions = await SessionManager.ListUserSessionsAsync(userId);
                RuntimeSessionSummary? match = sessions
                    .Where(s => s.AppId == AppId && s.EngineStatus != EngineStepStatus.Completed && s.EngineStatus != EngineStepStatus.Faulted)
                    .OrderByDescending(static s => s.LastActiveAtUtc)
                    .FirstOrDefault();

                if (match is not null)
                {
                    snapshot = await SessionManager.GetSessionAsync(match.SessionId, userId);
                }
            }

            snapshot ??= await LaunchWithSoftLimitHandlingAsync(() =>
                SessionManager.StartSessionAsync(
                    userId,
                    AppId,
                    QueryVersionId,
                    QueryLanguageCode));

            if (snapshot is null)
            {
                _renderState = null;
                _renderItems = [];
                return;
            }

            await RefreshRenderStateAsync(snapshot.Summary.SessionId, resetIfSessionChanged: true);
            EnsureFrameSubscription(snapshot.Summary.SessionId);
        }
        catch (Exception ex)
        {
            _error = FormatLaunchException(ex);
            _renderState = null;
            _renderItems = [];
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task UndoSessionAsync()
    {
        if (!Ui.IsAuthenticated || _activeSessionId == Guid.Empty || _busy)
        {
            return;
        }

        if (_renderState is not { Summary.CanUndo: true })
        {
            return;
        }

        _busy = true;
        _error = null;
        _faultBannerDismissed = false;
        CancelTimeout();
        try
        {
            using InlineTurnScope inlineTurn = BeginInlineTurn();
            Guid sid = _activeSessionId;
            Guid userId = Ui.CurrentUser!.Id;
            InvalidateDynamicSpriteAndGraphicsCache();
            RuntimeSessionRenderState? state = await SessionManager.UndoSessionForRenderAsync(
                sid,
                userId,
                afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                acknowledgeFrame: false);
            if (state is not null && state.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq))
            {
                await ApplyRenderStateAsync(state, sid);
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }

    private void InvalidateDynamicSpriteAndGraphicsCache()
    {
        List<string> staleKeys = [];
        foreach (KeyValuePair<string, AssetCacheEntry> kv in _assetCache)
        {
            if (kv.Value.IsDynamic ||
                kv.Key.StartsWith("g:", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.StartsWith("graphics:", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase))
            {
                staleKeys.Add(kv.Key);
            }
        }

        for (int i = 0; i < staleKeys.Count; i++)
        {
            _assetCache.Remove(staleKeys[i]);
        }
    }

    private async Task RestartSessionAsync()
    {
        if (!Ui.IsAuthenticated)
        {
            return;
        }

        _busy = true;
        _error = null;
        CancelTimeout();
        StopAnimationLoop();
        await StopFrameSubscriptionAsync();
        try
        {
            Guid userId = Ui.CurrentUser!.Id;
            RuntimeSessionSnapshot? snapshot = await LaunchWithSoftLimitHandlingAsync(() =>
                SessionManager.RestartSessionAsync(
                    userId,
                    AppId,
                    _activeVersionId == Guid.Empty ? null : _activeVersionId,
                    string.IsNullOrWhiteSpace(_activeLanguageCode) ? null : _activeLanguageCode));

            if (snapshot is null)
            {
                return;
            }

            await ResetClientSessionResourcesAsync();
            await RefreshRenderStateAsync(snapshot.Summary.SessionId, resetIfSessionChanged: true);
            EnsureFrameSubscription(snapshot.Summary.SessionId);
        }
        catch (Exception ex)
        {
            _error = FormatLaunchException(ex);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task<RuntimeSessionSnapshot?> LaunchWithSoftLimitHandlingAsync(
        Func<Task<RuntimeSessionSnapshot>> launchAction)
    {
        HashSet<string>? oneTimeKeys = null;
        try
        {
            for (int attempt = 0; attempt <= MaxSoftLimitPromptsPerLaunch; attempt++)
            {
                try
                {
                    return await launchAction();
                }
                catch (ResourceLimitExceededException limitEx)
                {
                    ResourceLimitPromptContext ctx = limitEx.Context;
                    if (!Ui.IsLocalSingleUser || attempt == MaxSoftLimitPromptsPerLaunch)
                    {
                        _error = FormatResourceLimitError(ctx, includeServerHint: Ui.IsMultiUserServer);
                        return null;
                    }

                    ResourceLimitConfirmDialog.PromptDecision decision = await ShowResourceLimitDialogAsync(ctx);
                    if (decision == ResourceLimitConfirmDialog.PromptDecision.AllowOnce)
                    {
                        SoftLimitApprovals.ApproveOnce(ctx);
                        string? pkgKey = ApprovedResourceLimitStore.ResolvePackageKey(ctx, allowEntryFallback: true);
                        if (pkgKey is not null)
                        {
                            oneTimeKeys ??= new HashSet<string>(StringComparer.Ordinal);
                            oneTimeKeys.Add(pkgKey);
                        }

                        continue;
                    }

                    if (decision == ResourceLimitConfirmDialog.PromptDecision.RememberForPackage)
                    {
                        SoftLimitApprovals.RememberApproval(ctx);
                        continue;
                    }

                    _error = FormatResourceLimitError(ctx, includeServerHint: false);
                    return null;
                }
                catch (InvalidDataException dataEx)
                {
                    _error = FormatLaunchException(dataEx);
                    return null;
                }
            }

            return null;
        }
        finally
        {
            if (oneTimeKeys is not null)
            {
                foreach (string key in oneTimeKeys)
                {
                    SoftLimitApprovals.ClearOneTimeApprovals(key);
                }
            }
        }
    }

    private async Task<ResourceLimitConfirmDialog.PromptDecision> ShowResourceLimitDialogAsync(ResourceLimitPromptContext context)
    {
        var parameters = new DialogParameters<ResourceLimitConfirmDialog>
        {
            { x => x.Context, context },
        };

        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Small,
            FullWidth = true,
            CloseOnEscapeKey = true,
        };

        IDialogReference dialog = await DialogService.ShowAsync<ResourceLimitConfirmDialog>(
            Ui.T("resourceLimit.dialogTitle"),
            parameters,
            options);
        DialogResult? result = await dialog.Result;
        if (result is { Canceled: false, Data: ResourceLimitConfirmDialog.PromptDecision decision })
        {
            return decision;
        }

        return ResourceLimitConfirmDialog.PromptDecision.Cancel;
    }

    private string FormatResourceLimitError(ResourceLimitPromptContext context, bool includeServerHint)
    {
        string entry = string.IsNullOrWhiteSpace(context.EntryPath) ? "(archive)" : context.EntryPath;
        string summary = Ui.T(
            "resourceLimit.errorSummary",
            context.Kind.ToString(),
            entry,
            ResourceLimitMessageFormatter.FormatQuantity(context.ActualBytesOrCount, context.UnitLabel),
            ResourceLimitMessageFormatter.FormatQuantity(context.LimitBytesOrCount, context.UnitLabel),
            ResourceLimitMessageFormatter.FormatBytes(context.CompressedBytes),
            ResourceLimitMessageFormatter.FormatBytes(context.UncompressedBytes),
            ResourceLimitMessageFormatter.FormatRatio(context.CompressionRatio));

        return includeServerHint
            ? $"{summary} {Ui.T("resourceLimit.serverDeniedHint")}"
            : summary;
    }

    private string FormatLaunchException(Exception ex) => ex switch
    {
        ResourceLimitExceededException limitEx => FormatResourceLimitError(limitEx.Context, includeServerHint: Ui.IsMultiUserServer),
        InvalidDataException dataEx when ResourceLimitMessageFormatter.IsLegacyBytecodeVersionMessage(dataEx.Message) =>
            Ui.T("resourceLimit.legacyBytecodeHint", ResourceLimitMessageFormatter.FormatInvalidDataMessage(dataEx)),
        _ => ex.Message,
    };

    private async Task SwitchBuildAsync(Guid versionId, string lang)
    {
        if (_activeVersionId == versionId && string.Equals(_activeLanguageCode, lang, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _activeVersionId = versionId;
        _activeLanguageCode = lang;
        await RestartSessionAsync();
    }

    private async Task ResetClientSessionResourcesAsync()
    {
        _assetCache.Clear();
        _cachedAudioKeys.Clear();
        _registeredFontPaths.Clear();
        _customCrispFonts.Clear();
        _audioSyncedSessionId = Guid.Empty;
        _lastAudioEventSeq = 0;
        _lastScaledW = 0;
        _lastScaledH = 0;
        _animationClock.Restart();
        _sceneSnapshotLocalMs = 0;
        _lastAnimatedAssetFetchMs = 0;
        _wasOverlayTransitionActive = false;

        await TryJsVoidAsync("hyperaPlayer.stopAllAudio");
        await TryJsVoidAsync("hyperaPlayer.revokeAllAssets");
    }

    private long GetAfterAudioEventSequence(Guid sessionId) =>
        _audioSyncedSessionId == sessionId ? _lastAudioEventSeq : 0;

    private readonly struct InlineTurnScope(PlayStage owner) : IDisposable
    {
        public void Dispose() => owner.EndInlineTurn();
    }

    private InlineTurnScope BeginInlineTurn()
    {
        lock (_inlineTurnSync)
        {
            if (_inFlightInlineTurns == 0)
            {
                _inlineTurnIdleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _inFlightInlineTurns++;
        }

        return new InlineTurnScope(this);
    }

    private void EndInlineTurn()
    {
        TaskCompletionSource? toComplete = null;
        lock (_inlineTurnSync)
        {
            if (_inFlightInlineTurns > 0)
            {
                _inFlightInlineTurns--;
                if (_inFlightInlineTurns == 0)
                {
                    toComplete = _inlineTurnIdleTcs;
                    _inlineTurnIdleTcs = null;
                }
            }
        }

        toComplete?.TrySetResult();
    }

    private Task WaitForInlineTurnsIdleAsync(CancellationToken ct)
    {
        TaskCompletionSource? tcs;
        lock (_inlineTurnSync)
        {
            tcs = _inlineTurnIdleTcs;
        }

        return tcs is null ? Task.CompletedTask : tcs.Task.WaitAsync(ct);
    }

    private async Task RefreshRenderStateAsync(
        Guid sessionId,
        bool resetIfSessionChanged = false,
        long minFrameSequence = 0)
    {
        if (!Ui.IsAuthenticated || _disposed)
        {
            return;
        }

        await _stateRefreshGate.WaitAsync();
        try
        {
            if (!Ui.IsAuthenticated || _disposed)
            {
                return;
            }

            if (minFrameSequence > 0 && minFrameSequence <= Volatile.Read(ref _lastRenderedFrameSeq))
            {
                return;
            }

            Guid userId = Ui.CurrentUser!.Id;
            if (resetIfSessionChanged && _activeSessionId != Guid.Empty && _activeSessionId != sessionId)
            {
                await ResetClientSessionResourcesAsync();
            }

            RuntimeSessionRenderState? state = await SessionManager.GetSessionRenderStateAsync(
                sessionId,
                userId,
                elapsedAnimationMs: 0,
                afterAudioEventSequence: GetAfterAudioEventSequence(sessionId),
                acknowledgeFrame: false);

            if (state is null)
            {
                _renderState = null;
                _renderItems = [];
                _lastScaledW = 0;
                _lastScaledH = 0;
                return;
            }

            await ApplyRenderStateLockedAsync(state, sessionId, userId);
        }
        finally
        {
            _stateRefreshGate.Release();
        }
    }

    private async Task ApplyRenderStateAsync(
        RuntimeSessionRenderState state,
        Guid sessionId,
        bool resetIfSessionChanged = false)
    {
        if (!Ui.IsAuthenticated || _disposed)
        {
            return;
        }

        await _stateRefreshGate.WaitAsync();
        try
        {
            if (!Ui.IsAuthenticated || _disposed)
            {
                return;
            }

            if (!resetIfSessionChanged && _activeSessionId != Guid.Empty && _activeSessionId != sessionId)
            {
                return;
            }

            bool sessionChanged = resetIfSessionChanged && _activeSessionId != Guid.Empty && _activeSessionId != sessionId;
            if (sessionChanged)
            {
                await ResetClientSessionResourcesAsync();
            }
            else if (state.FrameSequence > 0 && state.FrameSequence <= Volatile.Read(ref _lastRenderedFrameSeq))
            {
                return;
            }

            await ApplyRenderStateLockedAsync(state, sessionId, Ui.CurrentUser!.Id);
        }
        finally
        {
            _stateRefreshGate.Release();
        }
    }

    private async Task ApplyRenderStateLockedAsync(
        RuntimeSessionRenderState state,
        Guid sessionId,
        Guid userId)
    {
        if (state.AutoRolledBackOnFault)
        {
            InvalidateDynamicSpriteAndGraphicsCache();
        }

        if (!string.Equals(_lastObservedFaultMessage, state.FaultMessage, StringComparison.Ordinal))
        {
            _lastObservedFaultMessage = state.FaultMessage;
            _faultBannerDismissed = false;
        }

        _renderState = state;
        _sceneSnapshotLocalMs = _animationClock.ElapsedMilliseconds;
        _wasOverlayTransitionActive = state.Scene.HasActiveTransition(state.Scene.ElapsedAnimationMs);
        _activeSessionId = state.Summary.SessionId;
        _activeVersionId = state.Summary.VersionId;
        _activeLanguageCode = state.Summary.LanguageCode;
        _inputText = string.Empty;
        _oneCharText = string.Empty;
        if (state.IsButtonOnlyInput ||
            state.Summary.EngineStatus != EngineStepStatus.WaitingInput ||
            state.PendingInput?.Kind is not (InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString))
        {
            CloseOskCore();
        }

        await RegisterCustomFontsAsync(sessionId, userId, state.CustomFonts);

        List<StageRenderItem> items = BuildRenderItems(state.Scene, state.VisibleLineTops);
        IReadOnlyDictionary<string, long>? dynamicVersions = state.Scene.DynamicAssetVersions ?? state.DynamicAssetVersions;
        await EnsureSceneAssetsLoadedAsync(sessionId, userId, items, dynamicVersions);
        ResolveImageStyles(items, state.Scene.Viewport, _assetCache);
        _renderItems = items;
        _sceneRenderVersion++;

        await SyncWebAudioAsync(sessionId, userId, state.Audio);
        ConfigurePendingTimeout(state.PendingInput);
        UpdateAnimationLoop();

        if (state.FrameSequence > 0)
        {
            long updated = Math.Max(Volatile.Read(ref _lastRenderedFrameSeq), state.FrameSequence);
            Volatile.Write(ref _lastRenderedFrameSeq, updated);
            _pendingAckSessionId = sessionId;
            _pendingAckFrameSeq = Math.Max(_pendingAckFrameSeq, state.FrameSequence);
        }
    }

    private void EnsureFrameSubscription(Guid sessionId)
    {
        if (_disposed || !Ui.IsAuthenticated || sessionId == Guid.Empty)
        {
            return;
        }

        if (_subscribedSessionId == sessionId && _frameSub is not null && !_listenerStopped)
        {
            return;
        }

        StopFrameSubscriptionImmediate();

        _subscribedSessionId = sessionId;
        _listenerStopped = false;
        _frameSub = SessionManager.SubscribeSessionFrames(sessionId, Ui.CurrentUser!.Id, requireExplicitAck: true);
        _frameListenerCts = new CancellationTokenSource();
        CancellationToken ct = _frameListenerCts.Token;
        ISessionFrameSubscription sub = _frameSub;

        _ = Task.Run(() => ListenForSessionFramesAsync(sessionId, sub, ct), ct);
    }

    private async Task ListenForSessionFramesAsync(
        Guid sessionId,
        ISessionFrameSubscription subscription,
        CancellationToken ct)
    {
        try
        {
            ChannelReader<SessionFrameSignal> reader = subscription.Frames;
            while (await reader.WaitToReadAsync(ct))
            {
                SessionFrameSignal? latest = null;
                while (reader.TryRead(out SessionFrameSignal? sig))
                {
                    latest = sig;
                }

                if (latest is null || _disposed || ct.IsCancellationRequested)
                {
                    continue;
                }

                await WaitForInlineTurnsIdleAsync(ct);

                while (reader.TryRead(out SessionFrameSignal? newer))
                {
                    latest = newer;
                }

                if (_disposed || ct.IsCancellationRequested)
                {
                    continue;
                }

                if (latest.FrameSequence <= Volatile.Read(ref _lastRenderedFrameSeq))
                {
                    continue;
                }

                await InvokeAsync(async () =>
                {
                    if (_disposed || ct.IsCancellationRequested || _activeSessionId != sessionId || !Ui.IsAuthenticated)
                    {
                        return;
                    }

                    await WaitForInlineTurnsIdleAsync(ct);

                    if (_disposed || ct.IsCancellationRequested || _activeSessionId != sessionId || !Ui.IsAuthenticated)
                    {
                        return;
                    }

                    if (latest.FrameSequence <= Volatile.Read(ref _lastRenderedFrameSeq))
                    {
                        return;
                    }

                    await RefreshRenderStateAsync(sessionId, minFrameSequence: latest.FrameSequence);
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on session switch or component dispose
        }
        catch (Exception ex)
        {
            if (!_disposed && !ct.IsCancellationRequested)
            {
                try
                {
                    await InvokeAsync(() =>
                    {
                        if (!_disposed && !ct.IsCancellationRequested)
                        {
                            _error = ex.Message;
                            StateHasChanged();
                        }
                    });
                }
                catch
                {
                    // Component circuit may already be disconnected during async listener teardown.
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_frameSub, subscription))
            {
                _listenerStopped = true;
            }
        }
    }

    private void StopFrameSubscriptionImmediate()
    {
        if (_frameListenerCts is not null)
        {
            _frameListenerCts.Cancel();
            _frameListenerCts.Dispose();
            _frameListenerCts = null;
        }

        if (_frameSub is not null)
        {
            _frameSub.Dispose();
            _frameSub = null;
        }

        if (_subscribedSessionId != Guid.Empty)
        {
            if (_pendingAckSessionId == _subscribedSessionId)
            {
                _pendingAckSessionId = Guid.Empty;
                _pendingAckFrameSeq = 0;
            }

            Volatile.Write(ref _lastRenderedFrameSeq, 0);
        }

        _subscribedSessionId = Guid.Empty;
        _listenerStopped = false;
    }

    private async Task StopFrameSubscriptionAsync()
    {
        if (_frameListenerCts is not null)
        {
            await _frameListenerCts.CancelAsync();
            _frameListenerCts.Dispose();
            _frameListenerCts = null;
        }

        if (_frameSub is not null)
        {
            await _frameSub.DisposeAsync();
            _frameSub = null;
        }

        if (_subscribedSessionId != Guid.Empty)
        {
            if (_pendingAckSessionId == _subscribedSessionId)
            {
                _pendingAckSessionId = Guid.Empty;
                _pendingAckFrameSeq = 0;
            }

            Volatile.Write(ref _lastRenderedFrameSeq, 0);
        }

        _subscribedSessionId = Guid.Empty;
        _listenerStopped = false;
    }
}
