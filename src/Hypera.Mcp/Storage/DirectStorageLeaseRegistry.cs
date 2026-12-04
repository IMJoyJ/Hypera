using System.Collections.Concurrent;
using Hypera.Mcp.Sessions;

namespace Hypera.Mcp.Storage;

/// <summary>
/// Exclusive lease token held while a session is writing directly to a host save directory
/// (<see cref="McpStorageMode.Direct"/>). Dispose to release the directory for future sessions.
/// </summary>
public sealed class DirectStorageLease : IDisposable
{
    private readonly DirectStorageLeaseRegistry _registry;
    private readonly string _canonicalDirectory;
    private readonly string _leaseOwnerToken;
    private int _disposed;

    internal DirectStorageLease(
        DirectStorageLeaseRegistry registry,
        string canonicalDirectory,
        string sessionId,
        string leaseOwnerToken)
    {
        _registry = registry;
        _canonicalDirectory = canonicalDirectory;
        SessionId = sessionId;
        _leaseOwnerToken = leaseOwnerToken;
    }

    public string CanonicalDirectory => _canonicalDirectory;
    public string SessionId { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _registry.Release(_canonicalDirectory, _leaseOwnerToken);
        }
    }
}

/// <summary>
/// Process-wide exclusive lease registry preventing two concurrent <see cref="McpStorageMode.Direct"/>
/// sessions from writing to the same canonical directory simultaneously.
/// </summary>
public sealed class DirectStorageLeaseRegistry
{
    private readonly record struct LeaseEntry(string SessionId, string OwnerToken);

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly ConcurrentDictionary<string, LeaseEntry> _leases = new(PathComparer);

    /// <summary>
    /// Shared process-wide default registry used by <see cref="McpSessionManager"/> unless overridden in tests.
    /// </summary>
    public static DirectStorageLeaseRegistry Default { get; } = new();

    public static string CanonicalizeDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        string full = Path.GetFullPath(directoryPath.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, PathComparison))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public DirectStorageLease Acquire(string directoryPath, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        string canonical = CanonicalizeDirectory(directoryPath);
        string token = Guid.NewGuid().ToString("N");
        var candidate = new LeaseEntry(sessionId, token);

        if (_leases.TryAdd(canonical, candidate))
        {
            return new DirectStorageLease(this, canonical, sessionId, token);
        }

        string holder = _leases.TryGetValue(canonical, out LeaseEntry existing)
            ? existing.SessionId
            : "unknown";

        throw new McpSessionException(
            McpErrorCodes.DirectStorageConflict,
            $"Direct storage directory '{canonical}' is already exclusively leased by active session '{holder}'. " +
            "Close that session first or load with storage_mode='cow' for concurrent isolated access.");
    }

    public bool IsLeased(string directoryPath, out string? ownerSessionId)
    {
        string canonical = CanonicalizeDirectory(directoryPath);
        if (_leases.TryGetValue(canonical, out LeaseEntry entry))
        {
            ownerSessionId = entry.SessionId;
            return true;
        }

        ownerSessionId = null;
        return false;
    }

    public int ActiveLeaseCount => _leases.Count;

    internal void Release(string canonicalDirectory, string ownerToken)
    {
        if (_leases.TryGetValue(canonicalDirectory, out LeaseEntry current) &&
            string.Equals(current.OwnerToken, ownerToken, StringComparison.Ordinal))
        {
            _leases.TryRemove(new KeyValuePair<string, LeaseEntry>(canonicalDirectory, current));
        }
    }
}
