using System.Threading.Channels;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Platform;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;
using Hypera.Wasm.Session;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Browser-local <see cref="IRuntimeSessionManager"/> executing <see cref="WasmRuntimeSession"/>
/// directly inside WebAssembly while syncing <see cref="Hypera.VirtualFs.InMemoryWritableStorage"/>
/// deltas incrementally with browser IndexedDB.
/// </summary>
public sealed class BrowserLocalRuntimeSessionManager(
    BrowserLocalStateStore stateStore,
    BrowserStorageBridge bridge,
    IVersionResolutionService versionResolution,
    ISoftLimitApprovalStore softLimitStore,
    PlatformHostOptions hostOptions,
    BrowserLocalPluginManagementService pluginManagement) : IRuntimeSessionManager, IDisposable
{
    private readonly Dictionary<Guid, ManagedBrowserSession> _sessions = [];
    private bool _disposed;

    internal WasmRuntimeSession? TryGetRuntimeSession(Guid sessionId) =>
        _sessions.TryGetValue(sessionId, out ManagedBrowserSession? managed) ? managed.Runtime : null;

    internal void UpdateSessionSecrets(Guid sessionId, Dictionary<string, Dictionary<string, string>> secrets)
    {
        if (_sessions.TryGetValue(sessionId, out ManagedBrowserSession? managed))
        {
            managed.UpdateSecrets(secrets);
        }
    }

    internal void UpdateSessionConsent(Guid sessionId, Dictionary<string, bool> consent)
    {
        if (_sessions.TryGetValue(sessionId, out ManagedBrowserSession? managed))
        {
            managed.UpdateConsent(consent);
        }
    }

    public async Task<RuntimeSessionSnapshot> StartSessionAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId = null,
        string? explicitLanguageCode = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        (Guid versionId, string versionLabel, string languageCode, string hepStoragePath) =
            await ResolveLaunchPackageAsync(userId, appId, explicitVersionId, explicitLanguageCode, cancellationToken);

        byte[] hepBytes = await bridge.GetPackageBytesAsync(hepStoragePath, cancellationToken)
            ?? throw new FileNotFoundException($"Game package '{hepStoragePath}' was not found in browser storage.");

        // Hydrate existing saves for this app from IndexedDB before executing @SYSTEM_TITLE
        JsSaveFileInfoDto[] saveList = await bridge.ListSaveFilesAsync(appId, cancellationToken);
        var initialSaves = new Dictionary<string, byte[]>(saveList.Length, StringComparer.OrdinalIgnoreCase);
        foreach (JsSaveFileInfoDto item in saveList)
        {
            byte[]? data = await bridge.GetSaveFileBytesAsync(appId, item.RelativePath, cancellationToken);
            if (data is not null)
            {
                initialSaves[item.RelativePath] = data;
            }
        }

        PlatformSettings settings = await stateStore.ReadAsync(
            static doc => BrowserLocalStateStore.CloneSettings(doc.Settings),
            cancellationToken);

        BrowserAppPluginLaunchData pluginLaunch = await pluginManagement.LoadLaunchDataAsync(appId, cancellationToken);
        var liveSecrets = new Dictionary<string, Dictionary<string, string>>(pluginLaunch.Secrets, StringComparer.Ordinal);
        var liveConsent = new Dictionary<string, bool>(pluginLaunch.NetworkConsent, StringComparer.Ordinal);
        var browserNetwork = new BrowserFetchPluginNetwork((pid, key) =>
            liveSecrets.TryGetValue(pid, out Dictionary<string, string>? own)
            && own.TryGetValue(key, out string? v)
            && !string.IsNullOrEmpty(v)
                ? v
                : null);

        var sessionOpts = new WasmSessionOptions
        {
            StepInstructionBudget = settings.MaxStepInstructionsPerTurn,
            MaxStorageQuotaBytes = settings.MaxSaveQuotaBytesPerApp,
            MaxUndoSteps = settings.MaxUndoSteps ?? hostOptions.MaxUndoSteps,
            AutoRollbackOnError = settings.AutoRollbackOnError ?? hostOptions.AutoRollbackOnError,
            SoftLimitApprovalCallback = ctx => softLimitStore.IsApproved(ctx),
            InitialSaveFiles = initialSaves,
            AutoStartSystemFlow = true,
            AllowPlugins = pluginLaunch.Policy.AllowPlugins,
            AllowShippedPlugins = pluginLaunch.Policy.AllowShipped,
            AutoEnableNewPlugins = pluginLaunch.Policy.AutoEnableNewPlugins,
            StrictPluginConflicts = pluginLaunch.Policy.StrictConflicts,
            RequireVerifiedPlugins = pluginLaunch.Policy.RequireVerified,
            PluginSettings = pluginLaunch.Settings,
            PluginConfig = pluginLaunch.ConfigValues,
            PluginCapabilities = new PluginCapabilities
            {
                Network = browserNetwork,
                MayUseNetwork = pkg => liveConsent.TryGetValue(pkg.Id, out bool allowed) && allowed,
            },
            ExternalPluginArchives = pluginLaunch.ExternalArchives,
            GlyphRasterizer = OperatingSystem.IsBrowser() ? BrowserWasmGlyphRasterizer.Instance : null,
        };

        var hepStream = new MemoryStream(hepBytes, writable: false);
        WasmRuntimeSession runtime = WasmRuntimeSession.OpenHepStream(hepStream, hepStoragePath, leaveOpen: false, sessionOpts);

        if (!runtime.PluginResolution.Settings.Equals(pluginLaunch.Settings) &&
            !runtime.PluginCatalog.Plugins.IsEmpty)
        {
            await pluginManagement.SaveDiscoveredSettingsAsync(appId, runtime.PluginResolution.Settings, cancellationToken);
        }

        // Close any previous session for the same app to keep wasm32 memory bounded
        await StopSessionsForAppAsync(appId, cancellationToken);

        Guid sessionId = Guid.NewGuid();
        var managed = new ManagedBrowserSession(sessionId, userId, appId, versionId, versionLabel, languageCode, runtime, browserNetwork, liveSecrets, liveConsent);
        _sessions[sessionId] = managed;

        await FlushDirtySavesAsync(managed, cancellationToken);
        await versionResolution.RecordLaunchAsync(userId, appId, versionId, languageCode, cancellationToken);
        managed.PublishCurrentFrame();
        EnsureBrowserAsyncPump(managed);
        return managed.BuildSnapshot();
    }

    public async Task<RuntimeSessionSnapshot> RestartSessionAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId = null,
        string? explicitLanguageCode = null,
        CancellationToken cancellationToken = default)
    {
        await StopSessionsForAppAsync(appId, cancellationToken);
        return await StartSessionAsync(userId, appId, explicitVersionId, explicitLanguageCode, cancellationToken);
    }

    public Task<RuntimeSessionSnapshot?> GetSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult(_sessions.TryGetValue(sessionId, out ManagedBrowserSession? m) ? m.BuildSnapshot() : null);
    }

    public Task<RuntimeSessionRenderState?> GetSessionRenderStateAsync(
        Guid sessionId,
        Guid userId,
        long elapsedAnimationMs = 0,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out ManagedBrowserSession? m))
        {
            return Task.FromResult<RuntimeSessionRenderState?>(null);
        }

        m.Touch();
        RuntimeSessionRenderState state = m.Runtime.CaptureRenderState(
            m.SessionId,
            m.UserId,
            m.AppId,
            m.VersionId,
            m.VersionLabel,
            m.LanguageCode,
            elapsedAnimationMs,
            afterAudioEventSequence);
        return Task.FromResult<RuntimeSessionRenderState?>(state);
    }

    public ISessionFrameSubscription SubscribeSessionFrames(Guid sessionId, Guid userId, bool requireExplicitAck = false)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        return m.Subscribe();
    }

    public Task AcknowledgeSessionFrameAsync(Guid sessionId, Guid userId, long frameSequence, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<SessionAssetPayload?> ReadSessionAssetAsync(
        Guid sessionId,
        Guid userId,
        string assetKey,
        long elapsedAnimationMs = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out ManagedBrowserSession? m))
        {
            return Task.FromResult<SessionAssetPayload?>(null);
        }

        return Task.FromResult(m.Runtime.ReadAsset(assetKey, elapsedAnimationMs));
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
        ManagedBrowserSession m = RequireSession(sessionId);
        (ConsoleHitTestResult hit, InputHitTestSlots slots, bool submitted) =
            m.Runtime.HitTestAndClick(logicalX, logicalY, mouseButton, submitIfInteractive);
        m.Touch();
        if (submitted)
        {
            await FlushDirtySavesAsync(m, cancellationToken);
            m.PublishCurrentFrame();
            EnsureBrowserAsyncPump(m);
        }

        return new SessionHitTestActionResult(hit, slots, submitted, m.BuildSnapshot());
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
        ManagedBrowserSession m = RequireSession(sessionId);
        (ConsoleHitTestResult hit, InputHitTestSlots slots, bool submitted, ConsoleScene preClickScene) =
            m.Runtime.HitTestAndClickWithScene(logicalX, logicalY, mouseButton, submitIfInteractive, includeDynamicAssetVersions: true);
        m.Touch();
        if (submitted)
        {
            await FlushDirtySavesAsync(m, cancellationToken);
            m.PublishCurrentFrame();
            EnsureBrowserAsyncPump(m);
        }

        RuntimeSessionRenderState renderState = submitted
            ? CaptureRenderState(m, afterAudioEventSequence)
            : m.Runtime.CaptureRenderState(
                m.SessionId,
                m.UserId,
                m.AppId,
                m.VersionId,
                preClickScene,
                m.VersionLabel,
                m.LanguageCode,
                afterAudioEventSequence);
        return new SessionHitTestRenderResult(hit, slots, submitted, renderState);
    }

    public Task<bool> UpdatePointerHoverAsync(
        Guid sessionId,
        Guid userId,
        float logicalX,
        float logicalY,
        bool isInsideViewport = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out ManagedBrowserSession? m))
        {
            return Task.FromResult(false);
        }

        bool changed = m.Runtime.UpdatePointerHover(logicalX, logicalY, isInsideViewport);
        return Task.FromResult(changed);
    }

    public Task<IReadOnlyList<RuntimeSessionSummary>> ListUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IReadOnlyList<RuntimeSessionSummary> list = _sessions.Values.Select(static m => m.BuildSummary()).ToList();
        return Task.FromResult(list);
    }

    public async Task<RuntimeSessionSnapshot> SubmitInputAsync(
        Guid sessionId,
        Guid userId,
        InputResponse input,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        m.Runtime.SubmitInput(input);
        m.Touch();
        await FlushDirtySavesAsync(m, cancellationToken);
        m.PublishCurrentFrame();
        EnsureBrowserAsyncPump(m);
        return m.BuildSnapshot();
    }

    public async Task<RuntimeSessionRenderState?> SubmitInputForRenderAsync(
        Guid sessionId,
        Guid userId,
        InputResponse input,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        m.Runtime.SubmitInput(input);
        m.Touch();
        await FlushDirtySavesAsync(m, cancellationToken);
        m.PublishCurrentFrame();
        EnsureBrowserAsyncPump(m);
        return CaptureRenderState(m, afterAudioEventSequence);
    }

    public async Task<RuntimeSessionSnapshot> UndoSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        m.Runtime.Undo();
        m.Touch();
        await FlushDirtySavesAsync(m, cancellationToken);
        m.PublishCurrentFrame();
        EnsureBrowserAsyncPump(m);
        return m.BuildSnapshot();
    }

    public async Task<RuntimeSessionRenderState?> UndoSessionForRenderAsync(
        Guid sessionId,
        Guid userId,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        m.Runtime.Undo();
        m.Touch();
        await FlushDirtySavesAsync(m, cancellationToken);
        m.PublishCurrentFrame();
        EnsureBrowserAsyncPump(m);
        return CaptureRenderState(m, afterAudioEventSequence);
    }

    public Task<RuntimeSaveStateExport> ExportSaveStateAsync(
        Guid sessionId,
        Guid userId,
        string? summary = null,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        m.Touch();
        return Task.FromResult(m.Runtime.ExportSaveState(summary));
    }

    public async Task<RuntimeSaveStateImportResult> ImportSaveStateAsync(
        Guid sessionId,
        Guid userId,
        ReadOnlyMemory<byte> hssBytes,
        bool pushUndo = true,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        SaveStateRestoreResult res = m.Runtime.ImportSaveState(hssBytes.Span, pushUndo);
        m.Touch();
        if (res.Succeeded)
        {
            await FlushDirtySavesAsync(m, cancellationToken);
            m.PublishCurrentFrame();
            EnsureBrowserAsyncPump(m);
        }

        SaveStateMetadata? meta = null;
        if (res.Succeeded)
        {
            try { meta = SaveStateCodec.PeekMetadata(hssBytes.Span); } catch { /* ignore */ }
        }

        return new RuntimeSaveStateImportResult(
            Succeeded: res.Succeeded,
            ErrorMessage: res.ErrorMessage,
            FailureReason: res.FailureReason,
            Snapshot: res.Succeeded ? m.BuildSnapshot() : null,
            Metadata: meta);
    }

    public async Task<RuntimeSessionSnapshot> StepYieldedSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        m.Runtime.StepTurn();
        m.Touch();
        await FlushDirtySavesAsync(m, cancellationToken);
        m.PublishCurrentFrame();
        EnsureBrowserAsyncPump(m);
        return m.BuildSnapshot();
    }

    public Task<RuntimeSessionSnapshot> ScrollSessionAsync(
        Guid sessionId,
        Guid userId,
        int deltaLines,
        bool scrollToBottom = false,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        if (m.Runtime.Scroll(deltaLines, scrollToBottom))
        {
            m.PublishFrame(DisplayFrameReason.RedrawFlush);
        }

        m.Touch();
        return Task.FromResult(m.BuildSnapshot());
    }

    public Task<RuntimeSessionRenderState?> ScrollSessionForRenderAsync(
        Guid sessionId,
        Guid userId,
        int deltaLines,
        bool scrollToBottom = false,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        if (m.Runtime.Scroll(deltaLines, scrollToBottom))
        {
            m.PublishFrame(DisplayFrameReason.RedrawFlush);
        }

        m.Touch();
        return Task.FromResult<RuntimeSessionRenderState?>(CaptureRenderState(m, afterAudioEventSequence));
    }

    private static RuntimeSessionRenderState CaptureRenderState(ManagedBrowserSession m, long afterAudioEventSequence) =>
        m.Runtime.CaptureRenderState(
            m.SessionId,
            m.UserId,
            m.AppId,
            m.VersionId,
            m.VersionLabel,
            m.LanguageCode,
            elapsedAnimationMs: 0,
            afterAudioEventSequence: afterAudioEventSequence);

    public Task<bool> SetSessionScrollOffsetAsync(
        Guid sessionId,
        Guid userId,
        int scrollOffsetLines,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out ManagedBrowserSession? m))
        {
            return Task.FromResult(false);
        }

        bool changed = m.Runtime.SetScrollOffset(scrollOffsetLines);
        if (changed)
        {
            m.PublishFrame(DisplayFrameReason.RedrawFlush);
        }

        m.Touch();
        return Task.FromResult(changed);
    }

    public async Task<bool> SetSessionMessageSkipAsync(
        Guid sessionId,
        Guid userId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out ManagedBrowserSession? m))
        {
            return false;
        }

        m.Runtime.SetMessageSkip(enabled);
        m.Touch();
        await FlushDirtySavesAsync(m, cancellationToken);
        m.PublishCurrentFrame();
        EnsureBrowserAsyncPump(m);
        return true;
    }

    public Task<byte[]> RenderFramePngAsync(
        Guid sessionId,
        Guid userId,
        int? physicalWidth = null,
        int? physicalHeight = null,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        return Task.FromResult(m.Runtime.RenderFramePng(physicalWidth, physicalHeight));
    }

    public Task<IReadOnlyList<CharacterRosterEntry>> GetSessionCharactersAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.GetCharacters());

    public Task<IReadOnlyList<VariableSummaryEntry>> ListSessionVariablesAsync(
        Guid sessionId,
        Guid userId,
        VariableInspectorScope? scopeFilter = null,
        string? search = null,
        int? characterIndex = null,
        bool includeReadOnly = false,
        bool nonDefaultOnly = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.ListVariables(scopeFilter, search, characterIndex, includeReadOnly, nonDefaultOnly));

    public Task<VariableElementsPage?> InspectSessionVariableAsync(
        Guid sessionId,
        Guid userId,
        string variableName,
        VariableInspectorScope scope = VariableInspectorScope.Global,
        int? characterIndex = null,
        string? functionName = null,
        bool nonDefaultOnly = false,
        string? filter = null,
        int offset = 0,
        int limit = 200,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.InspectVariable(variableName, scope, characterIndex, functionName, nonDefaultOnly, filter, offset, limit));

    public Task<VariableMutationResult> SetSessionVariableAsync(
        Guid sessionId,
        Guid userId,
        VariableInspectorScope scope,
        string variableName,
        int[] indices,
        string rawValue,
        int? characterIndex = null,
        string? functionName = null,
        bool captureUndoCheckpoint = true,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        VariableMutationResult res = m.Runtime.SetVariable(scope, variableName, indices, rawValue, characterIndex, functionName, captureUndoCheckpoint);
        if (res.Success)
        {
            m.PublishFrame(DisplayFrameReason.RedrawFlush);
        }

        return Task.FromResult(res);
    }

    public Task<VariableScanResult> ScanSessionVariablesAsync(
        Guid sessionId,
        Guid userId,
        SessionVariableScanAction action,
        VariableScanQuery? query = null,
        int maxResults = 500,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.ScanVariables(action, query, maxResults));

    public async Task<SideConsoleExecutionResult> ExecuteSessionSideConsoleAsync(
        Guid sessionId,
        Guid userId,
        string code,
        int maxInstructions = 200_000,
        bool captureUndoCheckpoint = true,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        SideConsoleExecutionResult res = m.Runtime.ExecuteSideConsole(code, maxInstructions, captureUndoCheckpoint);
        await FlushDirtySavesAsync(m, cancellationToken);
        m.PublishCurrentFrame();
        return res;
    }

    public Task<ReplayLiveSnapshot> GetSessionReplayStatusAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.GetReplayStatus());

    public Task<ReplayLiveSnapshot> StartSessionReplayRecordingAsync(Guid sessionId, Guid userId, int keyframeInterval = 10, CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.StartReplayRecording(keyframeInterval));

    public Task<RuntimeReplayExport?> StopSessionReplayRecordingAsync(Guid sessionId, Guid userId, bool saveTape = true, CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.StopReplayRecording(saveTape));

    public Task<RuntimeReplayExport> ExportSessionMinimalReproAsync(Guid sessionId, Guid userId, int maxTrailingInputs = 50, CancellationToken cancellationToken = default) =>
        Task.FromResult(RequireSession(sessionId).Runtime.ExportMinimalRepro(maxTrailingInputs));

    public Task<SessionReplayPlaybackResult> StartSessionReplayPlaybackAsync(
        Guid sessionId,
        Guid userId,
        ReadOnlyMemory<byte> hrepBytes,
        CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        (bool ok, string? err, ReplayLiveSnapshot status, ReplayHeader? header) = m.Runtime.StartReplayPlayback(hrepBytes.Span);
        if (ok)
        {
            m.PublishCurrentFrame();
        }

        return Task.FromResult(new SessionReplayPlaybackResult(ok, err, status, ok ? m.BuildSnapshot() : null, header));
    }

    public Task<SessionReplayStepResult> StepSessionReplayAsync(Guid sessionId, Guid userId, int steps = 1, CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        (bool ok, bool completed, bool faultRepro, string? err, ReplayLiveSnapshot status) = m.Runtime.StepReplay(steps);
        m.PublishCurrentFrame();
        return Task.FromResult(new SessionReplayStepResult(ok, completed, faultRepro, err, status, m.BuildSnapshot()));
    }

    public Task<SessionReplayStepResult> SeekSessionReplayAsync(Guid sessionId, Guid userId, int targetInputIndex, CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        (bool ok, bool completed, bool faultRepro, string? err, ReplayLiveSnapshot status) = m.Runtime.SeekReplay(targetInputIndex);
        m.PublishCurrentFrame();
        return Task.FromResult(new SessionReplayStepResult(ok, completed, faultRepro, err, status, m.BuildSnapshot()));
    }

    public Task<RuntimeSessionSnapshot> StopSessionReplayPlaybackAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        ManagedBrowserSession m = RequireSession(sessionId);
        m.Runtime.StopReplayPlayback();
        m.PublishCurrentFrame();
        return Task.FromResult(m.BuildSnapshot());
    }

    public async Task<bool> StopSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        if (!_sessions.Remove(sessionId, out ManagedBrowserSession? m))
        {
            return false;
        }

        await FlushDirtySavesAsync(m, cancellationToken);
        m.Dispose();
        return true;
    }

    public async Task<int> StopSessionsForAppAsync(Guid appId, CancellationToken cancellationToken = default)
    {
        List<ManagedBrowserSession> matches = _sessions.Values.Where(s => s.AppId == appId).ToList();
        foreach (ManagedBrowserSession m in matches)
        {
            _sessions.Remove(m.SessionId);
            await FlushDirtySavesAsync(m, cancellationToken);
            m.Dispose();
        }

        return matches.Count;
    }

    public Task<int> EvictIdleSessionsAsync(TimeSpan idleTimeout, CancellationToken cancellationToken = default)
    {
        DateTime cutoff = DateTime.UtcNow - idleTimeout;
        List<ManagedBrowserSession> stale = _sessions.Values.Where(s => s.LastActiveAtUtc < cutoff).ToList();
        foreach (ManagedBrowserSession m in stale)
        {
            _sessions.Remove(m.SessionId);
            m.Dispose();
        }

        return Task.FromResult(stale.Count);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (ManagedBrowserSession m in _sessions.Values)
        {
            m.Dispose();
        }

        _sessions.Clear();
    }

    private ManagedBrowserSession RequireSession(Guid sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out ManagedBrowserSession? m))
        {
            throw new KeyNotFoundException($"Runtime session '{sessionId}' was not found or has ended.");
        }

        return m;
    }

    private async Task FlushDirtySavesAsync(ManagedBrowserSession session, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string RelativePath, byte[]? DataOrNullIfDeleted)> dirty = session.Runtime.DrainDirtySaveChanges();
        foreach ((string relPath, byte[]? bytes) in dirty)
        {
            if (bytes is null)
            {
                await bridge.DeleteSaveFileAsync(session.AppId, relPath, cancellationToken);
            }
            else
            {
                await bridge.PutSaveFileBytesAsync(session.AppId, relPath, bytes, cancellationToken);
            }
        }
    }

    private async Task<(Guid VersionId, string VersionLabel, string LanguageCode, string HepStoragePath)> ResolveLaunchPackageAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId,
        string? explicitLanguageCode,
        CancellationToken cancellationToken)
    {
        if (explicitVersionId.HasValue || !string.IsNullOrWhiteSpace(explicitLanguageCode))
        {
            (Guid, string, string, string)? explicitMatch = await stateStore.ReadAsync<(Guid, string, string, string)?>(doc =>
            {
                IEnumerable<VersionRecord> versions = doc.Versions.Where(v => v.AppId == appId);
                if (explicitVersionId.HasValue)
                {
                    versions = versions.Where(v => v.Id == explicitVersionId.Value);
                }

                foreach (VersionRecord ver in versions.OrderByDescending(v => v.OrderIndex))
                {
                    IEnumerable<VariantRecord> variants = doc.Variants.Where(x => x.VersionId == ver.Id);
                    if (!string.IsNullOrWhiteSpace(explicitLanguageCode))
                    {
                        variants = variants.Where(x => string.Equals(x.LanguageCode, explicitLanguageCode.Trim(), StringComparison.OrdinalIgnoreCase));
                    }

                    foreach (VariantRecord variant in variants)
                    {
                        SubmissionRecord? sub = variant.ActiveSubmissionId is Guid subId
                            ? doc.Submissions.FirstOrDefault(s => s.Id == subId && !string.IsNullOrWhiteSpace(s.HepStoragePath))
                            : null;
                        if (sub is not null)
                        {
                            return (ver.Id, ver.VersionLabel, variant.LanguageCode, sub.HepStoragePath!);
                        }
                    }
                }

                return null;
            }, cancellationToken);

            if (explicitMatch.HasValue)
            {
                return explicitMatch.Value;
            }
        }

        ResolvedLaunchTarget resolved = await versionResolution.ResolveLaunchTargetAsync(appId, userId, cancellationToken)
            ?? throw new InvalidOperationException("No published build is available to launch for this game.");
        return (resolved.VersionId, resolved.VersionLabel, resolved.LanguageCode, resolved.HepStoragePath);
    }

    private void EnsureBrowserAsyncPump(ManagedBrowserSession managed)
    {
        if (managed.Runtime.EffectiveStatus != EngineStepStatus.WaitingAsync || !managed.TryStartAsyncPump())
        {
            return;
        }

        _ = RunBrowserAsyncPumpAsync(managed);
    }

    private async Task RunBrowserAsyncPumpAsync(ManagedBrowserSession managed)
    {
        try
        {
            while (!_disposed && !managed.IsDisposed && managed.Runtime.EffectiveStatus == EngineStepStatus.WaitingAsync)
            {
                await managed.Runtime.WhenAsyncReady(managed.PumpToken);
                if (_disposed || managed.IsDisposed)
                {
                    break;
                }

                managed.Runtime.StepTurn();
                managed.Touch();
                await FlushDirtySavesAsync(managed, CancellationToken.None);
                managed.PublishCurrentFrame();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            managed.EndAsyncPump();
        }
    }

    private sealed class ManagedBrowserSession : IDisposable
    {
        private readonly List<FrameSubscription> _subscribers = [];
        private readonly BrowserFetchPluginNetwork _network;
        private readonly Dictionary<string, Dictionary<string, string>> _secrets;
        private readonly Dictionary<string, bool> _consent;
        private readonly CancellationTokenSource _pumpCts = new();
        private long _flushSequence;
        private bool _asyncPumpRunning;
        private bool _disposed;

        public ManagedBrowserSession(
            Guid sessionId,
            Guid userId,
            Guid appId,
            Guid versionId,
            string versionLabel,
            string languageCode,
            WasmRuntimeSession runtime,
            BrowserFetchPluginNetwork network,
            Dictionary<string, Dictionary<string, string>> secrets,
            Dictionary<string, bool> consent)
        {
            SessionId = sessionId;
            UserId = userId;
            AppId = appId;
            VersionId = versionId;
            VersionLabel = versionLabel;
            LanguageCode = languageCode;
            Runtime = runtime;
            _network = network;
            _secrets = secrets;
            _consent = consent;
            LastActiveAtUtc = DateTime.UtcNow;
        }

        public Guid SessionId { get; }
        public Guid UserId { get; }
        public Guid AppId { get; }
        public Guid VersionId { get; }
        public string VersionLabel { get; }
        public string LanguageCode { get; }
        public WasmRuntimeSession Runtime { get; }
        public DateTime LastActiveAtUtc { get; private set; }
        public bool IsDisposed => _disposed;
        public CancellationToken PumpToken => _pumpCts.Token;

        public void Touch() => LastActiveAtUtc = DateTime.UtcNow;

        public bool TryStartAsyncPump()
        {
            if (_disposed || _asyncPumpRunning)
            {
                return false;
            }

            _asyncPumpRunning = true;
            return true;
        }

        public void EndAsyncPump() => _asyncPumpRunning = false;

        public void UpdateSecrets(Dictionary<string, Dictionary<string, string>> updated)
        {
            _secrets.Clear();
            foreach ((string k, Dictionary<string, string> v) in updated)
            {
                _secrets[k] = new Dictionary<string, string>(v, StringComparer.Ordinal);
            }
        }

        public void UpdateConsent(Dictionary<string, bool> updated)
        {
            _consent.Clear();
            foreach ((string k, bool v) in updated)
            {
                _consent[k] = v;
            }
        }

        public RuntimeSessionSummary BuildSummary() =>
            new(
                SessionId: SessionId,
                UserId: UserId,
                AppId: AppId,
                VersionId: VersionId,
                VersionLabel: VersionLabel,
                LanguageCode: LanguageCode,
                EngineStatus: Runtime.EffectiveStatus,
                CreatedAtUtc: Runtime.CreatedAtUtc,
                LastActiveAtUtc: LastActiveAtUtc,
                CanUndo: Runtime.Engine.CanUndo,
                UndoCount: Runtime.Engine.UndoCount,
                MaxUndoSteps: Runtime.Engine.MaxUndoSteps);

        public RuntimeSessionSnapshot BuildSnapshot() =>
            new(
                Summary: BuildSummary(),
                Display: new DisplaySnapshot(
                    FrameSequence: Math.Max(1L, Runtime.FrameSequence),
                    Viewport: Runtime.Engine.Viewport,
                    BackgroundColorRgba: Runtime.Engine.ConsoleBuffer.CaptureScene().BackgroundColorRgba,
                    Operations: [],
                    PendingInput: Runtime.Engine.PendingInputRequest),
                FaultMessage: Runtime.EffectiveFaultMessage,
                AutoRolledBackOnFault: Runtime.LastFaultAutoRolledBack);

        public ISessionFrameSubscription Subscribe()
        {
            var sub = new FrameSubscription(this);
            _subscribers.Add(sub);
            return sub;
        }

        public void Unsubscribe(FrameSubscription sub) => _subscribers.Remove(sub);

        public void PublishCurrentFrame() => PublishFrame(ResolveFrameReason(Runtime.EffectiveStatus));

        private static DisplayFrameReason ResolveFrameReason(EngineStepStatus status) =>
            status switch
            {
                EngineStepStatus.WaitingInput => DisplayFrameReason.WaitingInput,
                EngineStepStatus.WaitingAsync => DisplayFrameReason.WaitingAsync,
                EngineStepStatus.Yielded => DisplayFrameReason.Yield,
                EngineStepStatus.Completed => DisplayFrameReason.Completed,
                EngineStepStatus.Faulted => DisplayFrameReason.Faulted,
                _ => DisplayFrameReason.RedrawFlush,
            };

        public void PublishFrame(DisplayFrameReason reason)
        {
            if (_subscribers.Count == 0)
            {
                return;
            }

            long flush = ++_flushSequence;
            var signal = new SessionFrameSignal(
                SessionId: SessionId,
                FrameSequence: Math.Max(1L, Runtime.FrameSequence),
                FlushSequence: flush,
                Reason: reason,
                EngineStatus: Runtime.EffectiveStatus,
                RedrawMode: 1,
                AwaitMilliseconds: 0);

            foreach (FrameSubscription sub in _subscribers.ToArray())
            {
                sub.TryWrite(signal);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try { _pumpCts.Cancel(); } catch { }
            _pumpCts.Dispose();
            foreach (FrameSubscription sub in _subscribers.ToArray())
            {
                sub.Complete();
            }

            _subscribers.Clear();
            Runtime.Dispose();
            _network.Dispose();
        }
    }

    private sealed class FrameSubscription : ISessionFrameSubscription
    {
        private readonly ManagedBrowserSession _owner;
        private readonly Channel<SessionFrameSignal> _channel = Channel.CreateBounded<SessionFrameSignal>(
            new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
        private bool _disposed;

        public FrameSubscription(ManagedBrowserSession owner)
        {
            _owner = owner;
        }

        public Guid SessionId => _owner.SessionId;
        public ChannelReader<SessionFrameSignal> Frames => _channel.Reader;

        public void TryWrite(SessionFrameSignal signal) => _channel.Writer.TryWrite(signal);

        public void Complete() => _channel.Writer.TryComplete();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner.Unsubscribe(this);
            _channel.Writer.TryComplete();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
