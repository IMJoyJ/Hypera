using System.Collections.Concurrent;
using Hypera.Mcp.Storage;

namespace Hypera.Mcp.Sessions;

/// <summary>
/// Process-wide coordinator for concurrent isolated <see cref="McpGameSession"/> instances.
/// Enforces <see cref="MaxSessions"/> capacity, runs background <see cref="PeriodicTimer"/> idle eviction,
/// shares immutable packages via <see cref="SharedPackageCache"/>, and executes distinct sessions concurrently
/// while protecting each individual session with a fail-fast <c>SemaphoreSlim(1,1)</c>.
/// </summary>
public sealed class McpSessionManager : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, McpGameSession> _sessions = new(StringComparer.Ordinal);
    private readonly SharedPackageCache _packageCache;
    private readonly bool _ownsPackageCache;
    private readonly DirectStorageLeaseRegistry _leaseRegistry;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _evictionCts = new();
    private readonly Task _evictionLoopTask;
    private readonly Lock _capacityLock = new();
    private int _disposed;

    public McpSessionManager(
        int maxSessions = McpSessionDefaults.DefaultMaxSessions,
        TimeSpan? evictionSweepInterval = null,
        TimeProvider? timeProvider = null,
        DirectStorageLeaseRegistry? leaseRegistry = null,
        SharedPackageCache? packageCache = null,
        bool allowLargePackage = false,
        int decodeParallelism = McpSessionDefaults.DefaultDecodeParallelism)
    {
        if (maxSessions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSessions), maxSessions, "maxSessions must be positive.");
        }

        if (decodeParallelism < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(decodeParallelism), decodeParallelism, "decodeParallelism must be non-negative (0 = auto, 1 = single-threaded).");
        }

        MaxSessions = maxSessions;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _leaseRegistry = leaseRegistry ?? DirectStorageLeaseRegistry.Default;
        _ownsPackageCache = packageCache is null;
        _packageCache = packageCache ?? new SharedPackageCache(
            defaultAllowLargePackage: allowLargePackage,
            decodeParallelism: decodeParallelism);

        TimeSpan interval = evictionSweepInterval ?? DefaultSweepInterval;
        if (interval <= TimeSpan.Zero)
        {
            interval = DefaultSweepInterval;
        }

        _evictionLoopTask = RunEvictionLoopAsync(interval, _evictionCts.Token);
    }

    public int MaxSessions { get; }
    public bool AllowLargePackage => _packageCache.DefaultAllowLargePackage;
    public int DecodeParallelism => _packageCache.DecodeParallelism;
    public int ActiveSessionCount => _sessions.Count;
    public SharedPackageCache PackageCache => _packageCache;

    public Task<McpTurnResult> LoadGameAsync(McpLoadGameOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            EvictIdleSessionsNow();

            string sessionId;
            lock (_capacityLock)
            {
                ThrowIfDisposed();
                if (_sessions.Count >= MaxSessions)
                {
                    throw new McpSessionException(
                        McpErrorCodes.MaxSessionsReached,
                        $"Maximum concurrent session limit ({MaxSessions}) reached. End an existing session via end_session before loading another.");
                }

                sessionId = GenerateSessionId();
            }

            (McpGameSession session, McpTurnResult initialTurn) = McpGameSession.CreateAndBoot(
                sessionId,
                options,
                _packageCache,
                _leaseRegistry,
                _timeProvider);

            bool registered = false;
            lock (_capacityLock)
            {
                if (Volatile.Read(ref _disposed) == 0 && _sessions.Count < MaxSessions)
                {
                    registered = _sessions.TryAdd(sessionId, session);
                }
            }

            if (!registered)
            {
                session.Dispose();
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(McpSessionManager));
                }

                throw new McpSessionException(
                    McpErrorCodes.MaxSessionsReached,
                    $"Maximum concurrent session limit ({MaxSessions}) reached while loading session.");
            }

            return initialTurn;
        }, ct);
    }

    public Task<McpTurnResult> SendInputAsync(string sessionId, McpInputOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.SendInput(options), ct);
    }

    public Task<McpScreenResult> GetScreenAsync(
        string sessionId,
        int? maxLines = null,
        bool includeAllButtons = true,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.GetScreen(maxLines, includeAllButtons), ct);
    }

    public Task<McpScreenshotResult> TakeScreenshotAsync(
        string sessionId,
        string? outputPath = null,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.TakeScreenshot(outputPath), ct);
    }

    public Task<McpInspectVarsResult> InspectVarsAsync(
        string sessionId,
        IReadOnlyList<string> expressions,
        bool includeCallstack = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expressions);
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.InspectVars(expressions, includeCallstack), ct);
    }

    public Task<McpSnapshotResult> SaveMemorySnapshotAsync(
        string sessionId,
        string name,
        string? summary = null,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.SaveMemorySnapshot(name, summary), ct);
    }

    public Task<McpRestoreResult> RestoreMemorySnapshotAsync(
        string sessionId,
        string name,
        bool pushUndo = true,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.RestoreMemorySnapshot(name, pushUndo), ct);
    }

    public Task<IReadOnlyList<McpMemorySnapshotInfo>> ListMemorySnapshotsAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.ListMemorySnapshots(), ct);
    }

    public Task<McpExportSnapshotResult> ExportSnapshotFileAsync(
        string sessionId,
        string outputPath,
        string? name = null,
        string? summary = null,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.ExportSnapshotFile(outputPath, name, summary), ct);
    }

    public Task<McpRestoreResult> ImportSnapshotFileAsync(
        string sessionId,
        string inputPath,
        bool pushUndo = true,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.ImportSnapshotFile(inputPath, pushUndo), ct);
    }

    public Task<McpExportTranscriptResult> ExportTranscriptJsonlAsync(
        string sessionId,
        string outputPath,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.ExportTranscriptJsonl(outputPath), ct);
    }

    public Task<McpSessionFilesResult> ListSessionFilesAsync(string sessionId, CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.ListSessionFiles(), ct);
    }

    public Task<McpExportFileResult> ExportSessionFileAsync(
        string sessionId,
        string virtualPath,
        string outputPath,
        CancellationToken ct = default)
    {
        McpGameSession session = RequireSession(sessionId);
        return Task.Run(() => session.ExportSessionFile(virtualPath, outputPath), ct);
    }

    public IReadOnlyList<McpSessionSummary> ListSessions()
    {
        ThrowIfDisposed();
        EvictIdleSessionsNow();

        var list = new List<McpSessionSummary>(_sessions.Count);
        foreach (McpGameSession session in _sessions.Values)
        {
            if (!session.IsDisposed)
            {
                list.Add(session.GetSummary());
            }
        }

        list.Sort(static (a, b) => a.CreatedAtUtc.CompareTo(b.CreatedAtUtc));
        return list;
    }

    public bool EndSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        if (_sessions.TryRemove(sessionId.Trim(), out McpGameSession? removed))
        {
            removed.Dispose();
            return true;
        }

        return false;
    }

    public int EndAllSessions()
    {
        int count = 0;
        foreach (string id in _sessions.Keys.ToList())
        {
            if (_sessions.TryRemove(id, out McpGameSession? session))
            {
                session.Dispose();
                count++;
            }
        }

        return count;
    }

    public int EvictIdleSessionsNow()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        int evicted = 0;
        foreach (KeyValuePair<string, McpGameSession> kv in _sessions)
        {
            if (kv.Value.IsIdleExpired(now) && _sessions.TryRemove(kv.Key, out McpGameSession? victim))
            {
                victim.Dispose();
                evicted++;
            }
        }

        return evicted;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _evictionCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _evictionLoopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _evictionCts.Dispose();
        EndAllSessions();
        if (_ownsPackageCache)
        {
            _packageCache.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _evictionCts.Cancel();
        try
        {
            _evictionLoopTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        _evictionCts.Dispose();
        EndAllSessions();
        if (_ownsPackageCache)
        {
            _packageCache.Dispose();
        }
    }

    internal McpGameSession RequireSession(string sessionId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "session_id is required.");
        }

        string trimmed = sessionId.Trim();
        if (_sessions.TryGetValue(trimmed, out McpGameSession? session) && !session.IsDisposed)
        {
            return session;
        }

        throw new McpSessionException(
            McpErrorCodes.SessionNotFound,
            $"Session '{trimmed}' does not exist or has expired. Call list_sessions or load_hep.");
    }

    private async Task RunEvictionLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                EvictIdleSessionsNow();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static string GenerateSessionId() =>
        $"s_{Guid.NewGuid().ToString("N")[..12]}";
}
