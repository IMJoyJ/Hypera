using System.Collections.Concurrent;
using Hypera.Bytecode;
using Hypera.Network;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Microsoft.EntityFrameworkCore;

namespace Hypera.Platform.Services;

/// <summary>
/// Hosts isolated per-user <see cref="HyperaGameHost"/> sessions with shared <see cref="BytecodeModule"/> caching,
/// single-active-session enforcement per <c>(UserId, AppId)</c>, <c>CALLSHARP</c> server sandboxing,
/// infinite-loop instruction/wall-clock step guards, WebAudio tracking, and pixel hit-testing.
/// </summary>
public sealed partial class RuntimeSessionManager : IRuntimeSessionManager, IDisposable
{
    private const int StepSliceInstructions = 25_000;

    private readonly IDbContextFactory<HyperaDbContext> _dbFactory;
    private readonly PlatformHostOptions _hostOptions;
    private readonly IVersionResolutionService _versionResolution;
    private readonly IBinaryReputationService _binaryReputation;
    private readonly IUserSaveService _saveService;
    private readonly ISoftLimitApprovalStore _softLimitApprovals;
    private readonly PlatformPluginService _pluginService;
    private readonly PluginNetwork _pluginNetwork;

    private readonly ConcurrentDictionary<Guid, ManagedSession> _sessionsById = new();
    private readonly ConcurrentDictionary<(Guid UserId, Guid AppId), Guid> _activeSessionByUserApp = new();
    private readonly ConcurrentDictionary<(Guid UserId, Guid AppId), SemaphoreSlim> _userAppGates = new();
    private readonly ConcurrentDictionary<Guid, Lazy<SharedGamePackage>> _packageCache = new();
    private bool _disposed;

    public RuntimeSessionManager(
        IDbContextFactory<HyperaDbContext> dbFactory,
        PlatformHostOptions hostOptions,
        IVersionResolutionService versionResolution,
        IBinaryReputationService binaryReputation,
        IUserSaveService saveService,
        ISoftLimitApprovalStore? softLimitApprovals = null,
        PlatformPluginService? pluginService = null)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(hostOptions);
        ArgumentNullException.ThrowIfNull(versionResolution);
        ArgumentNullException.ThrowIfNull(binaryReputation);
        ArgumentNullException.ThrowIfNull(saveService);

        _dbFactory = dbFactory;
        _hostOptions = hostOptions;
        _versionResolution = versionResolution;
        _binaryReputation = binaryReputation;
        _saveService = saveService;
        _softLimitApprovals = softLimitApprovals ?? new ApprovedResourceLimitStore(hostOptions);
        _pluginService = pluginService ?? new PlatformPluginService(hostOptions);
        _pluginNetwork = new PluginNetwork(new PluginNetworkOptions
        {
            Guard = hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin
                ? NetworkGuard.Desktop
                : NetworkGuard.PublicOnly,
        });
    }

    public int CachedModuleCount => _packageCache.Count;

    public bool TryGetCachedModule(Guid submissionId, out BytecodeModule? module)
    {
        if (_packageCache.TryGetValue(submissionId, out Lazy<SharedGamePackage>? lazy) && lazy.IsValueCreated)
        {
            module = lazy.Value.Module;
            return true;
        }

        module = null;
        return false;
    }

    public BytecodeModule? GetSessionBytecodeModule(Guid sessionId) =>
        _sessionsById.TryGetValue(sessionId, out ManagedSession? session) && !session.IsDisposed
            ? session.Host.Module
            : null;

    internal int GetFocusableTargetsComputeCount(Guid sessionId) =>
        _sessionsById.TryGetValue(sessionId, out ManagedSession? session)
            ? session.FocusableTargetsComputeCount
            : 0;

    internal EmueraEngine? TryGetSessionEngineForTesting(Guid sessionId) =>
        _sessionsById.TryGetValue(sessionId, out ManagedSession? session) && !session.IsDisposed
            ? session.Host.Engine
            : null;

    internal bool TryGetSessionPluginState(
        Guid sessionId,
        Guid userId,
        out HyperaGameHost? host,
        out PlatformPluginResolutionSnapshot? pluginState)
    {
        if (_sessionsById.TryGetValue(sessionId, out ManagedSession? session) &&
            !session.IsDisposed &&
            session.UserId == userId)
        {
            host = session.Host;
            pluginState = session.PluginState;
            return true;
        }

        host = null;
        pluginState = null;
        return false;
    }

    public Task<RuntimeSessionSnapshot> StartSessionAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId = null,
        string? explicitLanguageCode = null,
        CancellationToken cancellationToken = default) =>
        StartOrRestartCoreAsync(userId, appId, explicitVersionId, explicitLanguageCode, forceRestart: false, cancellationToken);

    public Task<RuntimeSessionSnapshot> RestartSessionAsync(
        Guid userId,
        Guid appId,
        Guid? explicitVersionId = null,
        string? explicitLanguageCode = null,
        CancellationToken cancellationToken = default) =>
        StartOrRestartCoreAsync(userId, appId, explicitVersionId, explicitLanguageCode, forceRestart: true, cancellationToken);

    public async Task<RuntimeSessionSnapshot?> GetSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session) || session.IsDisposed)
        {
            return null;
        }

        EnsureSessionOwner(session, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.IsDisposed)
            {
                return null;
            }

            session.Touch();
            return session.BuildSnapshot();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public Task<IReadOnlyList<RuntimeSessionSummary>> ListUserSessionsAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        List<RuntimeSessionSummary> list = _sessionsById.Values
            .Where(s => !s.IsDisposed && s.UserId == userId)
            .OrderByDescending(s => s.LastActiveAtUtc)
            .Select(static s => s.BuildSummary())
            .ToList();

        return Task.FromResult<IReadOnlyList<RuntimeSessionSummary>>(list);
    }

    public async Task<bool> StopSessionAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session))
        {
            return false;
        }

        EnsureSessionOwner(session, userId);

        SemaphoreSlim userAppGate = GetUserAppGate(session.UserId, session.AppId);
        await userAppGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RemoveAndDisposeSessionAsync(session).ConfigureAwait(false);
        }
        finally
        {
            userAppGate.Release();
        }
    }

    public async Task<int> StopSessionsForAppAsync(
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        List<ManagedSession> matches = _sessionsById.Values
            .Where(s => !s.IsDisposed && s.AppId == appId)
            .ToList();

        int stopped = 0;
        foreach (ManagedSession match in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SemaphoreSlim userAppGate = GetUserAppGate(match.UserId, match.AppId);
            await userAppGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!match.IsDisposed && await RemoveAndDisposeSessionAsync(match).ConfigureAwait(false))
                {
                    stopped++;
                }
            }
            finally
            {
                userAppGate.Release();
            }
        }

        return stopped;
    }

    public async Task<int> EvictIdleSessionsAsync(
        TimeSpan idleTimeout,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DateTime cutoffUtc = DateTime.UtcNow - (idleTimeout < TimeSpan.Zero ? TimeSpan.Zero : idleTimeout);

        List<ManagedSession> candidates = _sessionsById.Values
            .Where(s => !s.IsDisposed && s.LastActiveAtUtc <= cutoffUtc)
            .ToList();

        int evicted = 0;
        foreach (ManagedSession candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SemaphoreSlim userAppGate = GetUserAppGate(candidate.UserId, candidate.AppId);
            await userAppGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!candidate.IsDisposed && candidate.LastActiveAtUtc <= cutoffUtc)
                {
                    if (await RemoveAndDisposeSessionAsync(candidate).ConfigureAwait(false))
                    {
                        evicted++;
                    }
                }
            }
            finally
            {
                userAppGate.Release();
            }
        }

        return evicted;
    }

    private async Task<int> GetMaxStepInstructionsAsync(CancellationToken cancellationToken)
    {
        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        PlatformSettings? settings = await db.PlatformSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == PlatformSettings.SingletonId, cancellationToken)
            .ConfigureAwait(false);

        return settings?.MaxStepInstructionsPerTurn ?? PlatformSettings.DefaultMaxStepInstructionsPerTurn;
    }

    private ManagedSession RequireActiveSession(Guid sessionId, Guid userId)
    {
        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session) || session.IsDisposed)
        {
            throw new KeyNotFoundException($"Runtime session '{sessionId}' was not found or has ended.");
        }

        EnsureSessionOwner(session, userId);
        return session;
    }

    private static void EnsureSessionOwner(ManagedSession session, Guid userId)
    {
        if (session.UserId != userId)
        {
            throw new UnauthorizedAccessException("Cannot access another user's runtime session.");
        }
    }

    private async Task<bool> RemoveAndDisposeSessionAsync(ManagedSession session)
    {
        bool removed = _sessionsById.TryRemove(session.SessionId, out _);
        if (_activeSessionByUserApp.TryGetValue((session.UserId, session.AppId), out Guid activeId) && activeId == session.SessionId)
        {
            _activeSessionByUserApp.TryRemove(new KeyValuePair<(Guid, Guid), Guid>((session.UserId, session.AppId), session.SessionId));
        }

        await session.DisposeAsync().ConfigureAwait(false);
        return removed;
    }

    private SemaphoreSlim GetUserAppGate(Guid userId, Guid appId) =>
        _userAppGates.GetOrAdd((userId, appId), static _ => new SemaphoreSlim(1, 1));

    private string ResolveStorageFullPath(string storagePath)
    {
        if (Path.IsPathRooted(storagePath))
        {
            return Path.GetFullPath(storagePath);
        }

        string normalized = VfsPathNormalizer.Normalize(storagePath);
        string root = _hostOptions.GetResolvedDataRoot();
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));

        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootWithSep, cmp))
        {
            throw new UnauthorizedAccessException($"Package path '{storagePath}' escapes platform data root.");
        }

        return full;
    }

    private static void TryDeleteDirectoryQuietly(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
        {
            return;
        }

        try
        {
            if (Directory.Exists(dirPath))
            {
                Directory.Delete(dirPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore best-effort cleanup failure.
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore best-effort cleanup failure.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (ManagedSession session in _sessionsById.Values)
        {
            session.DisposeImmediate();
        }

        _sessionsById.Clear();
        _activeSessionByUserApp.Clear();
        _pluginNetwork.Dispose();
    }
}
