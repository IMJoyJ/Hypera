using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;

namespace Hypera.Mcp.Sessions;

public enum PackageSourceKind : byte
{
    HepArchive = 0,
    ZipArchive = 1,
    HebModule = 2,
    PhysicalDirectory = 3,
}

public readonly record struct PackageCacheKey(
    string CanonicalPath,
    DateTime LastWriteTimeUtc,
    long FileSize,
    PackageSourceKind SourceKind);

/// <summary>
/// Ref-counted lease onto an immutable cached <see cref="SharedGamePackage"/> and its backing
/// non-locking <see cref="IVirtualFileSystem"/>. Dispose when the owning session closes.
/// </summary>
public sealed class SharedPackageLease : IDisposable
{
    private readonly SharedPackageCache _cache;
    private readonly SharedPackageCache.CacheEntry _entry;
    private int _disposed;

    internal SharedPackageLease(SharedPackageCache cache, SharedPackageCache.CacheEntry entry)
    {
        _cache = cache;
        _entry = entry;
    }

    public PackageCacheKey Key => _entry.Key;
    public SharedGamePackage Package => _entry.Package;
    public IVirtualFileSystem FileSystem => _entry.FileSystem;
    public string CanonicalPath => _entry.Key.CanonicalPath;
    public PackageSourceKind SourceKind => _entry.Key.SourceKind;
    public int ActiveRefCount => _entry.ActiveRefCount;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _cache.Release(_entry);
        }
    }
}

/// <summary>
/// Thread-safe, ref-counted cache of immutable <see cref="SharedGamePackage"/> instances keyed by
/// <c>(canonicalPath, lastWriteTimeUtc, fileSize)</c>. Archive files (<c>.hep</c>/<c>.zip</c>/<c>.heb</c>)
/// are read completely into memory via <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/>
/// so external build tools can overwrite packages on disk at any time with zero OS file-lock conflicts.
/// </summary>
public sealed class SharedPackageCache : IDisposable
{
    internal readonly record struct LoadSlotKey(PackageCacheKey PackageKey, bool AllowLargePackage);

    internal sealed class CacheEntry
    {
        public required LoadSlotKey SlotKey { get; init; }
        public PackageCacheKey Key => SlotKey.PackageKey;
        public required SharedGamePackage Package { get; init; }
        public required IVirtualFileSystem FileSystem { get; init; }
        public int RefCount;
        public long LastReleasedTicks;
        public bool Evicted;
        public int DisposedFlag;

        public int ActiveRefCount => Volatile.Read(ref RefCount);

        public void DisposeResourcesOnce()
        {
            if (Interlocked.Exchange(ref DisposedFlag, 1) == 0)
            {
                FileSystem.Dispose();
            }
        }
    }

    private sealed class KeyEqualityComparer : IEqualityComparer<PackageCacheKey>
    {
        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        public static KeyEqualityComparer Instance { get; } = new();

        public bool Equals(PackageCacheKey x, PackageCacheKey y) =>
            PathComparer.Equals(x.CanonicalPath, y.CanonicalPath) &&
            x.LastWriteTimeUtc == y.LastWriteTimeUtc &&
            x.FileSize == y.FileSize &&
            x.SourceKind == y.SourceKind;

        public int GetHashCode(PackageCacheKey obj) =>
            HashCode.Combine(
                PathComparer.GetHashCode(obj.CanonicalPath),
                obj.LastWriteTimeUtc,
                obj.FileSize,
                obj.SourceKind);
    }

    private sealed class SlotKeyEqualityComparer : IEqualityComparer<LoadSlotKey>
    {
        public static SlotKeyEqualityComparer Instance { get; } = new();

        public bool Equals(LoadSlotKey x, LoadSlotKey y) =>
            x.AllowLargePackage == y.AllowLargePackage &&
            KeyEqualityComparer.Instance.Equals(x.PackageKey, y.PackageKey);

        public int GetHashCode(LoadSlotKey obj) =>
            HashCode.Combine(
                KeyEqualityComparer.Instance.GetHashCode(obj.PackageKey),
                obj.AllowLargePackage);
    }

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly Lock _sync = new();
    private readonly Dictionary<LoadSlotKey, CacheEntry> _entries = new(SlotKeyEqualityComparer.Instance);
    private readonly Dictionary<LoadSlotKey, Lazy<CacheEntry>> _inFlight = new(SlotKeyEqualityComparer.Instance);
    private readonly int _maxIdleEntries;
    private readonly bool _defaultAllowLargePackage;
    private readonly int _decodeParallelism;
    private readonly HepReadOptions _baseHepReadOptions;
    private readonly BytecodeReadOptions _baseBytecodeReadOptions;
    private bool _disposed;

    public SharedPackageCache(
        int maxIdleEntries = 4,
        bool defaultAllowLargePackage = false,
        int decodeParallelism = McpSessionDefaults.DefaultDecodeParallelism,
        HepReadOptions? baseHepReadOptions = null,
        BytecodeReadOptions? baseBytecodeReadOptions = null)
    {
        if (decodeParallelism < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(decodeParallelism), decodeParallelism, "decodeParallelism must be non-negative (0 = auto, 1 = single-threaded).");
        }

        _maxIdleEntries = Math.Max(0, maxIdleEntries);
        _defaultAllowLargePackage = defaultAllowLargePackage;
        _decodeParallelism = decodeParallelism;
        _baseHepReadOptions = baseHepReadOptions ?? HepReadOptions.Default;
        _baseBytecodeReadOptions = baseBytecodeReadOptions ?? BytecodeReadOptions.Default;
    }

    public bool DefaultAllowLargePackage => _defaultAllowLargePackage;
    public int DecodeParallelism => _decodeParallelism;

    internal HepReadOptions CreateHepReadOptions(bool allowLargePackage) =>
        _baseHepReadOptions with
        {
            SoftLimitApprovalCallback = allowLargePackage ? static _ => true : null,
        };

    internal BytecodeReadOptions CreateBytecodeReadOptions(bool allowLargePackage) =>
        _baseBytecodeReadOptions with
        {
            MaxDecodeParallelism = _decodeParallelism,
            SoftLimitApprovalCallback = allowLargePackage ? static _ => true : null,
        };

    public int CachedEntryCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public int GetActiveRefCount(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return 0;
        }

        string canonical = CanonicalizePath(path);
        int total = 0;
        lock (_sync)
        {
            foreach (CacheEntry entry in _entries.Values)
            {
                if (PathComparer.Equals(entry.Key.CanonicalPath, canonical))
                {
                    total += entry.ActiveRefCount;
                }
            }
        }

        return total;
    }

    public SharedPackageLease Acquire(string path, bool? allowLargePackage = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        bool effectiveAllowLarge = _defaultAllowLargePackage || (allowLargePackage ?? false);
        PackageCacheKey key = ComputeKey(path);
        var slotKey = new LoadSlotKey(key, effectiveAllowLarge);
        Lazy<CacheEntry>? loader = null;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(slotKey, out CacheEntry? existing) && !existing.Evicted)
            {
                existing.RefCount++;
                return new SharedPackageLease(this, existing);
            }

            if (!_inFlight.TryGetValue(slotKey, out loader))
            {
                loader = new Lazy<CacheEntry>(() => LoadEntry(slotKey), LazyThreadSafetyMode.ExecutionAndPublication);
                _inFlight[slotKey] = loader;
            }
        }

        CacheEntry loaded;
        try
        {
            loaded = loader.Value;
        }
        catch
        {
            lock (_sync)
            {
                if (_inFlight.TryGetValue(slotKey, out Lazy<CacheEntry>? current) && ReferenceEquals(current, loader))
                {
                    _inFlight.Remove(slotKey);
                }
            }

            throw;
        }

        List<CacheEntry>? toDispose = null;
        lock (_sync)
        {
            if (_inFlight.TryGetValue(slotKey, out Lazy<CacheEntry>? current) && ReferenceEquals(current, loader))
            {
                _inFlight.Remove(slotKey);
            }

            if (_disposed)
            {
                loaded.Evicted = true;
                loaded.DisposeResourcesOnce();
                throw new ObjectDisposedException(nameof(SharedPackageCache));
            }

            if (_entries.TryGetValue(slotKey, out CacheEntry? winner) && !winner.Evicted)
            {
                winner.RefCount++;
                if (!ReferenceEquals(winner, loaded))
                {
                    loaded.Evicted = true;
                    loaded.DisposeResourcesOnce();
                }

                return new SharedPackageLease(this, winner);
            }

            // Supersede any stale versions for the same canonical path (e.g. .hep overwritten on disk),
            // while keeping distinct AllowLargePackage slots isolated on the current file version.
            foreach (KeyValuePair<LoadSlotKey, CacheEntry> kv in _entries.ToList())
            {
                if (PathComparer.Equals(kv.Key.PackageKey.CanonicalPath, key.CanonicalPath) &&
                    !KeyEqualityComparer.Instance.Equals(kv.Key.PackageKey, key))
                {
                    kv.Value.Evicted = true;
                    _entries.Remove(kv.Key);
                    if (kv.Value.RefCount == 0)
                    {
                        toDispose ??= [];
                        toDispose.Add(kv.Value);
                    }
                }
            }

            loaded.RefCount++;
            _entries[slotKey] = loaded;
            CollectExcessIdleEntriesLocked(ref toDispose);
        }

        DisposeEntries(toDispose);
        return new SharedPackageLease(this, loaded);
    }

    public int EvictUnused()
    {
        List<CacheEntry>? toDispose = null;
        lock (_sync)
        {
            foreach (KeyValuePair<LoadSlotKey, CacheEntry> kv in _entries.ToList())
            {
                if (kv.Value.RefCount == 0)
                {
                    kv.Value.Evicted = true;
                    _entries.Remove(kv.Key);
                    toDispose ??= [];
                    toDispose.Add(kv.Value);
                }
            }
        }

        DisposeEntries(toDispose);
        return toDispose?.Count ?? 0;
    }

    internal void Release(CacheEntry entry)
    {
        List<CacheEntry>? toDispose = null;
        lock (_sync)
        {
            if (entry.RefCount > 0)
            {
                entry.RefCount--;
            }

            if (entry.RefCount == 0)
            {
                entry.LastReleasedTicks = Environment.TickCount64;
                if (entry.Evicted || _disposed)
                {
                    _entries.Remove(entry.SlotKey);
                    toDispose ??= [];
                    toDispose.Add(entry);
                }
                else
                {
                    CollectExcessIdleEntriesLocked(ref toDispose);
                }
            }
        }

        DisposeEntries(toDispose);
    }

    public void Dispose()
    {
        List<CacheEntry>? toDispose = null;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (CacheEntry entry in _entries.Values)
            {
                entry.Evicted = true;
                if (entry.RefCount == 0)
                {
                    toDispose ??= [];
                    toDispose.Add(entry);
                }
            }

            _entries.Clear();
            _inFlight.Clear();
        }

        DisposeEntries(toDispose);
    }

    private void CollectExcessIdleEntriesLocked(ref List<CacheEntry>? toDispose)
    {
        var idle = _entries.Values
            .Where(static e => e.RefCount == 0 && !e.Evicted)
            .OrderBy(static e => e.LastReleasedTicks)
            .ToList();

        int excess = idle.Count - _maxIdleEntries;
        for (int i = 0; i < excess; i++)
        {
            CacheEntry victim = idle[i];
            victim.Evicted = true;
            _entries.Remove(victim.SlotKey);
            toDispose ??= [];
            toDispose.Add(victim);
        }
    }

    private static void DisposeEntries(List<CacheEntry>? entries)
    {
        if (entries is null)
        {
            return;
        }

        foreach (CacheEntry e in entries)
        {
            e.DisposeResourcesOnce();
        }
    }

    private static string CanonicalizePath(string path)
    {
        string full = Path.GetFullPath(path.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, PathComparison))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static PackageCacheKey ComputeKey(string path)
    {
        string canonical = CanonicalizePath(path);
        if (Directory.Exists(canonical))
        {
            (DateTime newestUtc, long fingerprint) = ComputeDirectoryStamp(canonical);
            return new PackageCacheKey(canonical, newestUtc, fingerprint, PackageSourceKind.PhysicalDirectory);
        }

        if (!File.Exists(canonical))
        {
            throw new McpSessionException(
                McpErrorCodes.PackageLoadFailed,
                $"Game package or directory not found: '{canonical}'.");
        }

        string ext = Path.GetExtension(canonical);
        PackageSourceKind kind = ext.ToLowerInvariant() switch
        {
            ".hep" => PackageSourceKind.HepArchive,
            ".zip" => PackageSourceKind.ZipArchive,
            ".heb" => PackageSourceKind.HebModule,
            _ => throw new McpSessionException(
                McpErrorCodes.PackageLoadFailed,
                $"Unsupported game package extension '{ext}' for '{canonical}'. Supported: .hep, .zip, .heb, or game directory."),
        };

        var fi = new FileInfo(canonical);
        return new PackageCacheKey(canonical, fi.LastWriteTimeUtc, fi.Length, kind);
    }

    private static (DateTime NewestWriteUtc, long FileCountAndSizeStamp) ComputeDirectoryStamp(string dirPath)
    {
        DateTime newest = Directory.GetLastWriteTimeUtc(dirPath);
        long stamp = 0L;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".erb", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".erh", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".erd", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".config", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".heb", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fi = new FileInfo(file);
                if (fi.LastWriteTimeUtc > newest)
                {
                    newest = fi.LastWriteTimeUtc;
                }

                stamp = unchecked((stamp * 31L) + fi.Length + 1L);
            }
        }
        catch
        {
            // Fall back to root directory timestamp if enumeration is partially restricted.
        }

        return (newest, stamp);
    }

    private CacheEntry LoadEntry(LoadSlotKey slotKey)
    {
        PackageCacheKey key = slotKey.PackageKey;
        HepReadOptions hepOptions = CreateHepReadOptions(slotKey.AllowLargePackage);
        BytecodeReadOptions bytecodeOptions = CreateBytecodeReadOptions(slotKey.AllowLargePackage);

        IVirtualFileSystem? vfs = null;
        try
        {
            SharedGamePackage package;
            switch (key.SourceKind)
            {
                case PackageSourceKind.HepArchive:
                {
                    byte[] raw = ReadAllBytesNonLocking(key.CanonicalPath);
                    vfs = new HepArchiveVfs(
                        new MemoryStream(raw, writable: false),
                        key.CanonicalPath,
                        leaveOpen: false,
                        options: hepOptions);
                    package = HyperaGameHost.LoadSharedPackage(
                        vfs,
                        usePrebuiltBytecode: true,
                        bytecodeReadOptions: bytecodeOptions);
                    break;
                }

                case PackageSourceKind.ZipArchive:
                {
                    byte[] raw = ReadAllBytesNonLocking(key.CanonicalPath);
                    vfs = new ZipArchiveVfs(
                        new MemoryStream(raw, writable: false),
                        key.CanonicalPath,
                        leaveOpen: false,
                        options: hepOptions);
                    package = HyperaGameHost.LoadSharedPackage(
                        vfs,
                        usePrebuiltBytecode: true,
                        bytecodeReadOptions: bytecodeOptions);
                    break;
                }

                case PackageSourceKind.HebModule:
                {
                    byte[] raw = ReadAllBytesNonLocking(key.CanonicalPath);
                    BytecodeModule module;
                    using (var ms = new MemoryStream(raw, writable: false))
                    {
                        module = BytecodeSerializer.Deserialize(
                            ms,
                            bytecodeOptions,
                            verify: bytecodeOptions.VerifyBytecode);
                    }

                    string parentDir = Path.GetDirectoryName(key.CanonicalPath) ?? Environment.CurrentDirectory;
                    vfs = new PhysicalDirectoryVfs(parentDir);
                    ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
                    GameData gameData = CsvGameDataLoader.Default.Load(vfs, config.CompilerOptions);
                    CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, config.CompilerOptions.IgnoreCase);
                    SymbolTable symbols = RuntimeDynamicCompiler.CreateSharedSymbolTable(module, external);
                    package = new SharedGamePackage
                    {
                        Module = module,
                        Config = config,
                        GameData = gameData,
                        SharedSymbols = symbols,
                        LoadedFromPrebuiltBytecode = true,
                    };
                    break;
                }

                case PackageSourceKind.PhysicalDirectory:
                {
                    vfs = new PhysicalDirectoryVfs(key.CanonicalPath);
                    package = HyperaGameHost.LoadSharedPackage(
                        vfs,
                        usePrebuiltBytecode: true,
                        bytecodeReadOptions: bytecodeOptions);
                    break;
                }

                default:
                    throw new NotSupportedException($"Unsupported package source kind: {key.SourceKind}.");
            }

            return new CacheEntry
            {
                SlotKey = slotKey,
                Package = package,
                FileSystem = vfs,
            };
        }
        catch (ResourceLimitExceededException limitEx)
        {
            vfs?.Dispose();
            throw new McpSessionException(
                McpErrorCodes.ResourceLimitExceeded,
                FormatResourceLimitMessage(limitEx.Context, key.CanonicalPath),
                limitEx);
        }
        catch (InvalidDataException dataEx) when (IsLegacyBytecodeVersionException(dataEx, out string? detectedVersion))
        {
            vfs?.Dispose();
            throw new McpSessionException(
                McpErrorCodes.LegacyBytecodeVersion,
                FormatLegacyBytecodeMessage(dataEx, key.CanonicalPath, detectedVersion),
                dataEx);
        }
        catch (Exception ex) when (ex is not McpSessionException)
        {
            vfs?.Dispose();
            throw new McpSessionException(
                McpErrorCodes.PackageLoadFailed,
                $"Failed to load game package '{key.CanonicalPath}': {ex.Message}",
                ex);
        }
    }

    internal static string FormatResourceLimitMessage(ResourceLimitPromptContext ctx, string fallbackPackagePath)
    {
        string packageDisplay = !string.IsNullOrWhiteSpace(ctx.PackagePath) ? ctx.PackagePath : fallbackPackagePath;
        string entryDisplay = !string.IsNullOrWhiteSpace(ctx.EntryPath) ? ctx.EntryPath : "(archive total)";
        string ratioDisplay = double.IsPositiveInfinity(ctx.CompressionRatio) || (ctx.UncompressedBytes > 0 && ctx.CompressedBytes <= 0)
            ? "inf"
            : double.IsNaN(ctx.CompressionRatio) || (ctx.UncompressedBytes <= 0 && ctx.CompressedBytes <= 0)
                ? "N/A"
                : string.Create(CultureInfo.InvariantCulture, $"{ctx.CompressionRatio:0.00}x");
        string unitSuffix = string.IsNullOrWhiteSpace(ctx.UnitLabel) ? string.Empty : $" {ctx.UnitLabel}";
        string fingerprintDisplay = !string.IsNullOrWhiteSpace(ctx.PackageFingerprint) ? ctx.PackageFingerprint : "(none)";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Package soft resource limit exceeded (fail-safe deny) | kind={ctx.Kind} | package={packageDisplay} | " +
            $"entry={entryDisplay} | compressed={ctx.CompressedBytes} bytes | uncompressed={ctx.UncompressedBytes} bytes | " +
            $"ratio={ratioDisplay} | limit={ctx.LimitBytesOrCount}{unitSuffix} | actual={ctx.ActualBytesOrCount}{unitSuffix} | " +
            $"fingerprint={fingerprintDisplay} | hint=Retry load_hep with allowLargePackage=true or launch hypera-mcp with --allow-large-package for trusted packages.");
    }

    internal static bool IsLegacyBytecodeVersionException(InvalidDataException ex, out string? detectedVersion)
    {
        const string prefix = "Unsupported .heb bytecode format version ";
        string message = ex.Message ?? string.Empty;
        int idx = message.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            detectedVersion = null;
            return false;
        }

        int start = idx + prefix.Length;
        int end = start;
        while (end < message.Length && char.IsDigit(message[end]))
        {
            end++;
        }

        detectedVersion = end > start ? message[start..end] : null;
        return true;
    }

    internal static string FormatLegacyBytecodeMessage(InvalidDataException ex, string packagePath, string? detectedVersion)
    {
        string foundVer = string.IsNullOrWhiteSpace(detectedVersion) ? "?" : detectedVersion;
        ushort expectedVer = BytecodeModuleHeader.CurrentVersion;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Incompatible legacy .heb bytecode in '{packagePath}' (found=v{foundVer}, expected=v{expectedVer}). " +
            $"Recompile ERB scripts or repackage the .hep archive for HEB v{expectedVer}. Detail: {ex.Message}");
    }

    private static byte[] ReadAllBytesNonLocking(string filePath)
    {
        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream(fs.CanSeek && fs.Length <= int.MaxValue ? (int)fs.Length : 0);
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}
