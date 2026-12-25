using Hypera.Bytecode;
using Hypera.Database.Sqlite;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Microsoft.EntityFrameworkCore;
using MinorShift.Emuera.Runtime.Utils.PluginSystem;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    private async Task<RuntimeSessionSnapshot> StartOrRestartCoreAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId,
        string? explicitLanguageCode,
        bool forceRestart,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("userId cannot be empty.", nameof(userId));
        }

        if (appId == Guid.Empty)
        {
            throw new ArgumentException("appId cannot be empty.", nameof(appId));
        }

        int maxInstructions;
        int effectiveMaxUndoSteps;
        bool effectiveAutoRollback;
        await using (HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            AppUser user = await AppCatalogService.EnsureActiveUserAsync(db, userId, cancellationToken).ConfigureAwait(false);
            bool isAdmin = user.Role == UserRole.Admin || _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin;

            GameApp app = await db.GameApps
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == appId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"App '{appId}' was not found.");

            if (!isAdmin && (app.IsUnlistedOrDeleted || (!app.IsPublicPool && app.CreatedByUserId != userId)))
            {
                throw new UnauthorizedAccessException("You do not have permission to launch this app.");
            }

            PlatformSettings settings = await db.PlatformSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == PlatformSettings.SingletonId, cancellationToken)
                .ConfigureAwait(false)
                ?? new PlatformSettings();
            maxInstructions = settings.MaxStepInstructionsPerTurn;
            effectiveMaxUndoSteps = Math.Max(0, settings.MaxUndoSteps ?? _hostOptions.MaxUndoSteps);
            effectiveAutoRollback = settings.AutoRollbackOnError ?? _hostOptions.AutoRollbackOnError;
        }

        bool isAutoResolveRequest = !explicitVersionId.HasValue && string.IsNullOrWhiteSpace(explicitLanguageCode);
        ResolvedLaunchTarget target = isAutoResolveRequest
            ? await _versionResolution.ResolveLaunchTargetAsync(appId, userId, cancellationToken).ConfigureAwait(false)
              ?? throw new InvalidOperationException($"No published playable build is available for app '{appId}'.")
            : await ResolveExplicitTargetAsync(appId, userId, explicitVersionId, explicitLanguageCode, cancellationToken).ConfigureAwait(false);

        SemaphoreSlim userAppGate = GetUserAppGate(userId, appId);
        await userAppGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSessionByUserApp.TryGetValue((userId, appId), out Guid existingSessionId) &&
                _sessionsById.TryGetValue(existingSessionId, out ManagedSession? existingSession) &&
                !existingSession.IsDisposed)
            {
                bool canReconnect = !forceRestart
                    && isAutoResolveRequest
                    && existingSession.EffectiveStatus is not (EngineStepStatus.Completed or EngineStepStatus.Faulted)
                    && existingSession.SubmissionId == target.SubmissionId
                    && existingSession.VersionId == target.VersionId
                    && string.Equals(existingSession.LanguageCode, target.LanguageCode, StringComparison.OrdinalIgnoreCase);

                if (canReconnect)
                {
                    await _versionResolution.RecordLaunchAsync(userId, appId, target.VersionId, target.LanguageCode, cancellationToken).ConfigureAwait(false);
                    await existingSession.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        existingSession.Touch();
                        existingSession.SetMessageSkipLocked(false);
                        existingSession.RefreshYieldPump();
                        return existingSession.BuildSnapshot();
                    }
                    finally
                    {
                        existingSession.Gate.Release();
                    }
                }

                await RemoveAndDisposeSessionAsync(existingSession).ConfigureAwait(false);
            }

            // Record launch history & update WasFollowingAuto
            await _versionResolution.RecordLaunchAsync(userId, appId, target.VersionId, target.LanguageCode, cancellationToken).ConfigureAwait(false);

            string hepFullPath = ResolveStorageFullPath(target.HepStoragePath);
            if (!File.Exists(hepFullPath))
            {
                throw new FileNotFoundException($"Compiled .hep package not found at '{hepFullPath}'.", hepFullPath);
            }

            SharedGamePackage sharedPackage = GetOrLoadSharedGamePackage(target.SubmissionId, hepFullPath);
            bool allowSharpPlugins = await DetermineAllowSharpPluginsAsync(target.SubmissionId, cancellationToken).ConfigureAwait(false);

            Guid newSessionId = Guid.NewGuid();
            var audioTracker = new WebAudioTracker();
            var yieldDetector = new TurnYieldDetector();
            string saveRootPath = _hostOptions.GetUserAppSaveDirectory(userId, appId);
            Directory.CreateDirectory(saveRootPath);

            HepReadOptions hepReadOptions = _softLimitApprovals.CreateHepReadOptions();
            BytecodeReadOptions bytecodeReadOptions = _softLimitApprovals.CreateBytecodeReadOptions();

            var hepVfs = new HepArchiveVfs(hepFullPath, options: hepReadOptions);
            HyperaGameHost? host = null;
            PluginManager? pluginManager = null;
            string? extractedPluginsTempDir = null;

            try
            {
                PlatformPluginResolutionSnapshot pluginState = _pluginService.ResolveForSession(userId, appId, hepVfs);
                string hostKind = _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin
                    ? (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? "mobile" : "desktop")
                    : "server";

                bool isMultiUser = _hostOptions.HostMode == PlatformHostMode.MultiUserServer;
                bool networkEnabled = !isMultiUser || _hostOptions.AllowPluginNetworkOnServer;
                PluginConfigValues pluginConfigValues = _pluginService.LoadPluginConfigValues(userId, appId);
                PluginSecretStore secretStore = _pluginService.GetSecretStore(userId, appId);
                var writableStorage = new WritableSaveDirectory(saveRootPath);

                List<NetworkPattern>? serverAllowPatterns = null;
                if (isMultiUser && _hostOptions.AllowedServerPluginNetworkHosts is { Count: > 0 })
                {
                    serverAllowPatterns = [];
                    foreach (string rawPat in _hostOptions.AllowedServerPluginNetworkHosts)
                    {
                        if (!string.IsNullOrWhiteSpace(rawPat) && NetworkPattern.TryParse(rawPat.Trim(), out NetworkPattern? parsedPat))
                        {
                            serverAllowPatterns.Add(parsedPat);
                        }
                    }
                }

                var callLimits = new PluginCallLimits
                {
                    RunningTasks = _hostOptions.MaxPluginRunningTasks ?? (isMultiUser ? 4 : PluginCallLimits.Default.RunningTasks),
                    AnswerBytes = _hostOptions.MaxPluginAnswerBytes ?? (isMultiUser ? 2 * 1024 * 1024 : PluginCallLimits.Default.AnswerBytes),
                };

                var capabilities = new PluginCapabilities
                {
                    Network = networkEnabled ? _pluginNetwork.For((pid, key) => secretStore.GetSecret(pid, key)) : null,
                    Storage = _hostOptions.AllowPluginStorage ? new PluginFileStorage(writableStorage) : null,
                    Limits = callLimits,
                    MayUseNetwork = pkg =>
                    {
                        if (!networkEnabled || !secretStore.IsNetworkAllowed(pkg.Id))
                        {
                            return false;
                        }

                        if (serverAllowPatterns is not null)
                        {
                            // On multi-user server with explicit operator allowlist, every declared static host must be within the allowlist
                            if (pkg.Manifest.Needs.Network.FromConfig.Length > 0)
                            {
                                return false;
                            }

                            foreach (NetworkPattern needed in pkg.Manifest.Needs.Network.Listed)
                            {
                                if (!serverAllowPatterns.Any(allowed => IsPatternCoveredBy(needed, allowed)))
                                {
                                    return false;
                                }
                            }
                        }

                        return true;
                    },
                };

                var loadOptions = new HyperaGameLoadOptions
                {
                    SaveDirectory = saveRootPath,
                    WritableStorage = writableStorage,
                    AudioBackend = audioTracker,
                    DisplaySink = yieldDetector,
                    DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                    UsePrebuiltBytecode = true,
                    AutoStartSystemFlow = true,
                    SharpPluginHost = allowSharpPlugins ? null : DisabledSharpPluginHost.Instance,
                    SharedPackage = sharedPackage,
                    MaxSpriteCacheBytes = 16L * 1024 * 1024,
                    HepReadOptions = hepReadOptions,
                    BytecodeReadOptions = bytecodeReadOptions,
                    Plugins = pluginState.Resolution.Packages,
                    PluginPolicy = pluginState.Policy,
                    PluginConfig = pluginConfigValues,
                    Capabilities = capabilities,
                    HostEnvironment = new HyperaEnvironment(
                        hostKind,
                        PluginsAllowed: pluginState.Policy.AllowPlugins,
                        NetworkAllowed: networkEnabled),
                };

                host = HyperaGameHost.LoadFromVfs(
                    hepVfs,
                    ownsVfs: true,
                    options: loadOptions,
                    preloadedModule: sharedPackage.Module);
                host.Engine.MaxUndoSteps = effectiveMaxUndoSteps;

                if (allowSharpPlugins)
                {
                    (pluginManager, extractedPluginsTempDir) = TryAttachSharpPluginsFromVfs(newSessionId, host.Engine, hepVfs);
                }

                IReadOnlyList<SessionFontDescriptor> customFonts = DiscoverCustomFonts(hepVfs);

                var managed = new ManagedSession(
                    sessionId: newSessionId,
                    userId: userId,
                    appId: appId,
                    versionId: target.VersionId,
                    versionLabel: target.VersionLabel,
                    languageCode: target.LanguageCode,
                    submissionId: target.SubmissionId,
                    host: host,
                    audioTracker: audioTracker,
                    yieldDetector: yieldDetector,
                    customFonts: customFonts,
                    autoRollbackOnError: effectiveAutoRollback,
                    maxStepInstructionsPerTurn: maxInstructions,
                    stepWallClockTimeout: _hostOptions.StepWallClockTimeout,
                    pluginManager: pluginManager,
                    extractedPluginsDir: extractedPluginsTempDir,
                    pluginState: pluginState);

                ExecuteTurnWithBudgetLocked(managed, maxInstructions, _hostOptions.StepWallClockTimeout, effectiveAutoRollback);
                managed.EnsureInitialFrameSequence();

                _sessionsById[newSessionId] = managed;
                _activeSessionByUserApp[(userId, appId)] = newSessionId;

                return managed.BuildSnapshot();
            }
            catch
            {
                pluginManager?.Dispose();
                TryDeleteDirectoryQuietly(extractedPluginsTempDir);
                if (host is not null)
                {
                    host.Dispose();
                }
                else
                {
                    hepVfs.Dispose();
                }

                audioTracker.Dispose();
                throw;
            }
        }
        finally
        {
            userAppGate.Release();
        }
    }

    private SharedGamePackage GetOrLoadSharedGamePackage(Guid submissionId, string hepFullPath)
    {
        bool usedOneTimeApproval = false;
        Lazy<SharedGamePackage> lazy = _packageCache.GetOrAdd(
            submissionId,
            _ => new Lazy<SharedGamePackage>(() =>
            {
                Action markOneTime = () => Volatile.Write(ref usedOneTimeApproval, true);
                HepReadOptions hepOptions = _softLimitApprovals.CreateHepReadOptions(markOneTime);
                BytecodeReadOptions bytecodeOptions = _softLimitApprovals.CreateBytecodeReadOptions(onOneTimeApprovalUsed: markOneTime);
                using var vfs = new HepArchiveVfs(hepFullPath, options: hepOptions);
                return HyperaGameHost.LoadSharedPackage(
                    vfs,
                    usePrebuiltBytecode: true,
                    bytecodeReadOptions: bytecodeOptions);
            }, LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            SharedGamePackage loaded = lazy.Value;
            if (Volatile.Read(ref usedOneTimeApproval))
            {
                // Do not permanently cache packages loaded via a one-time soft-limit approval
                // so a subsequent launch re-prompts unless the user chose to remember it.
                _packageCache.TryRemove(new KeyValuePair<Guid, Lazy<SharedGamePackage>>(submissionId, lazy));
            }

            return loaded;
        }
        catch
        {
            // Never retain a faulted Lazy<T> entry (e.g. ResourceLimitExceededException before user confirmation).
            _packageCache.TryRemove(new KeyValuePair<Guid, Lazy<SharedGamePackage>>(submissionId, lazy));
            throw;
        }
    }

    private async Task<bool> DetermineAllowSharpPluginsAsync(Guid submissionId, CancellationToken cancellationToken)
    {
        if (_hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin)
        {
            return true;
        }

        if (!_hostOptions.AllowTrustedSharpPluginsOnServer)
        {
            return false;
        }

        IReadOnlyList<BinaryInspectionItem> items = await _binaryReputation
            .EvaluateSubmissionBinariesAsync(submissionId, cancellationToken)
            .ConfigureAwait(false);

        return items.All(static item => item.EffectiveStatus == BinaryReputationStatus.Trusted);
    }

    private static (PluginManager? Manager, string? TempDir) TryAttachSharpPluginsFromVfs(
        Guid sessionId,
        EmueraEngine engine,
        IVirtualFileSystem vfs)
    {
        List<string> pluginDlls = vfs.EnumerateFiles("Plugins", "*.dll", recursive: false).ToList();
        if (pluginDlls.Count == 0)
        {
            var emptyMgr = new PluginManager(engine);
            engine.SharpPluginHost = emptyMgr;
            return (emptyMgr, null);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_plugins_{sessionId:N}");
        Directory.CreateDirectory(tempDir);

        foreach (string virtualDll in pluginDlls)
        {
            string fileName = Path.GetFileName(virtualDll);
            if (!string.IsNullOrEmpty(fileName))
            {
                File.WriteAllBytes(Path.Combine(tempDir, fileName), vfs.ReadAllBytes(virtualDll));
            }
        }

        var mgr = new PluginManager(engine) { PluginsDirectory = tempDir };
        mgr.LoadPluginsFromDirectory(tempDir);
        engine.SharpPluginHost = mgr;
        return (mgr, tempDir);
    }

    private async Task<ResolvedLaunchTarget> ResolveExplicitTargetAsync(
        Guid appId,
        Guid userId,
        Guid? explicitVersionId,
        string? explicitLanguageCode,
        CancellationToken cancellationToken)
    {
        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        IQueryable<GameLanguageVariant> query = db.GameLanguageVariants
            .AsNoTracking()
            .Include(lv => lv.Version)
            .Include(lv => lv.ActiveSubmission)
            .Where(lv =>
                lv.Version != null &&
                lv.Version.AppId == appId &&
                lv.ActiveSubmissionId != null &&
                lv.ActiveSubmission != null &&
                lv.ActiveSubmission.Status == SubmissionStatus.Published &&
                lv.ActiveSubmission.HepStoragePath != null);

        if (explicitVersionId.HasValue)
        {
            Guid vid = explicitVersionId.Value;
            query = query.Where(lv => lv.VersionId == vid);
        }

        List<GameLanguageVariant> matches = await query
            .OrderByDescending(lv => lv.Version!.OrderIndex)
            .ThenBy(lv => lv.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (matches.Count == 0)
        {
            throw new KeyNotFoundException("Requested game version has no published playable builds.");
        }

        GameLanguageVariant? chosen = null;
        if (!string.IsNullOrWhiteSpace(explicitLanguageCode))
        {
            string reqLang = explicitLanguageCode.Trim();
            chosen = matches.FirstOrDefault(lv => string.Equals(lv.LanguageCode, reqLang, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"No published '{reqLang}' build was found for the selected version.");
        }
        else
        {
            AppUser? user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<string> prefs = user?.GetKnownLanguages() ?? [AppUser.DefaultLanguageCode];
            foreach (string pref in prefs)
            {
                chosen = matches.FirstOrDefault(lv => string.Equals(lv.LanguageCode, pref, StringComparison.OrdinalIgnoreCase));
                if (chosen is not null)
                {
                    break;
                }
            }

            chosen ??= matches.FirstOrDefault(static lv => string.Equals(lv.LanguageCode, AppUser.DefaultLanguageCode, StringComparison.OrdinalIgnoreCase))
                ?? matches[0];
        }

        return new ResolvedLaunchTarget(
            AppId: appId,
            VersionId: chosen.VersionId,
            VersionLabel: chosen.Version!.VersionLabel,
            VersionOrderIndex: chosen.Version.OrderIndex,
            VariantId: chosen.Id,
            SubmissionId: chosen.ActiveSubmissionId!.Value,
            LanguageCode: chosen.LanguageCode,
            IsAutoDefault: false,
            HepStoragePath: chosen.ActiveSubmission!.HepStoragePath!);
    }

    private static bool IsPatternCoveredBy(NetworkPattern needed, NetworkPattern allowed)
    {
        if (needed.IsSecure != allowed.IsSecure || needed.Port != allowed.Port)
        {
            return false;
        }

        if (!allowed.CoversSubdomains)
        {
            return !needed.CoversSubdomains && string.Equals(needed.Host, allowed.Host, StringComparison.Ordinal);
        }

        return (needed.CoversSubdomains && string.Equals(needed.Host, allowed.Host, StringComparison.Ordinal))
            || needed.Host.EndsWith("." + allowed.Host, StringComparison.Ordinal);
    }
}
