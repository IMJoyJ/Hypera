using System.Collections.Concurrent;
using System.Threading.Channels;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Microsoft.EntityFrameworkCore;

namespace Hypera.Platform.Services;

/// <summary>
/// Implements <see cref="IPackagePipelineService"/> with zip-bomb/path-traversal guards, read-only native/managed
/// binary SHA-256 scanning (server mode), bounded parallel background <see cref="ErbProjectCompiler"/> compilation
/// with tri-state <see cref="CompilerOptionsOverride"/> support, immutable <c>.hep</c> packaging, local direct import,
/// and atomic zero-downtime publication/supersede workflow.
/// </summary>
public sealed partial class PackagePipelineService : IPackagePipelineService, IAsyncDisposable, IDisposable
{
    public const int MaxZipEntryCount = 50_000;
    public const long MaxSingleEntryUncompressedBytes = 256L * 1024 * 1024; // 256 MiB
    public const long MaxUncompressedTotalBytes = 8L * 1024 * 1024 * 1024; // 8 GiB

    private static readonly HashSet<string> ScannedBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll",
        ".exe",
        ".so",
        ".dylib",
    };

    private readonly IDbContextFactory<HyperaDbContext> _dbFactory;
    private readonly PlatformHostOptions _hostOptions;
    private readonly ISoftLimitApprovalStore _softLimitApprovals;
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private readonly Channel<Guid> _compileChannel;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<GameLanguageSubmission>> _completionWaiters = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task[] _workerTasks;
    private bool _disposed;

    public PackagePipelineService(
        IDbContextFactory<HyperaDbContext> dbFactory,
        PlatformHostOptions hostOptions,
        ISoftLimitApprovalStore? softLimitApprovals = null)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(hostOptions);
        _dbFactory = dbFactory;
        _hostOptions = hostOptions;
        _softLimitApprovals = softLimitApprovals ?? new ApprovedResourceLimitStore(hostOptions);

        _compileChannel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(1024)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        int workerCount = Math.Max(1, Environment.ProcessorCount);
        _workerTasks = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            _workerTasks[i] = Task.Run(() => RunCompileWorkerLoopAsync(_shutdownCts.Token));
        }
    }

    /// <summary>
    /// Re-enqueues any submissions left in <see cref="SubmissionStatus.Compiling"/> after a process restart.
    /// Calling this during host initialization also ensures the parallel compile workers are active in both
    /// <c>Hypera.Server</c> and <c>Hypera.Maui</c>.
    /// </summary>
    internal async Task ResumePendingCompilationsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        List<Guid> pendingIds = await db.GameLanguageSubmissions
            .AsNoTracking()
            .Where(s => s.Status == SubmissionStatus.Compiling)
            .OrderBy(s => s.CreatedAtUtc)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (Guid id in pendingIds)
        {
            var waiter = new TaskCompletionSource<GameLanguageSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_completionWaiters.TryAdd(id, waiter))
            {
                await _compileChannel.Writer.WriteAsync(id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _compileChannel.Writer.TryComplete();
        await _shutdownCts.CancelAsync().ConfigureAwait(false);

        try
        {
            await Task.WhenAll(_workerTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }

        _shutdownCts.Dispose();
        _publishGate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _compileChannel.Writer.TryComplete();
        _shutdownCts.Cancel();
        _shutdownCts.Dispose();
        _publishGate.Dispose();
    }
}
