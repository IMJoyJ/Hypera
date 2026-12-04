using System.IO.Enumeration;
using System.Text;
using Hypera.Mcp.Sessions;
using Hypera.VirtualFs;

namespace Hypera.Mcp.Storage;

/// <summary>
/// Copy-on-Write <see cref="IWritableUserStorage"/> combining an optional strictly read-only seed directory
/// (lower layer, never created/mutated/deleted) with a private per-session <see cref="InMemoryWritableStorage"/>
/// upper layer and private deleted-path tombstones.
/// Transparently bridges both game-root layouts (<c>&lt;seed&gt;/sav/save00.sav</c>) and direct <c>sav/</c>
/// directory pointers (<c>&lt;seed&gt;/save00.sav</c>).
/// </summary>
public sealed class CopyOnWriteUserStorage : IWritableUserStorage
{
    public const long DefaultMaxUpperBytes = McpSessionDefaults.DefaultMaxCowBytes;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly Lock _sync = new();
    private readonly InMemoryWritableStorage _upper;
    private readonly HashSet<string> _deletedPaths = new(VfsPathNormalizer.Comparer);
    private readonly IEncodingDetector _encodingDetector;
    private readonly string? _seedRootFullPath;
    private readonly string? _seedRootWithSeparator;
    private readonly bool _seedRootIsFlatSavDir;

    public CopyOnWriteUserStorage(
        string? seedSaveDir = null,
        IEnumerable<string>? validTextExtensions = null,
        long maxUpperBytes = DefaultMaxUpperBytes,
        IEncodingDetector? encodingDetector = null)
    {
        if (maxUpperBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUpperBytes), maxUpperBytes, "CoW quota must be positive.");
        }

        _encodingDetector = encodingDetector ?? EncodingDetector.Default;
        _upper = new InMemoryWritableStorage(
            storageDescription: "cow://upper",
            validTextExtensions: validTextExtensions,
            maxTotalBytes: maxUpperBytes,
            encodingDetector: _encodingDetector);

        if (!string.IsNullOrWhiteSpace(seedSaveDir))
        {
            string full = Path.GetFullPath(seedSaveDir.Trim());
            if (!Directory.Exists(full))
            {
                throw new DirectoryNotFoundException($"Seed save directory not found: '{full}'.");
            }

            _seedRootFullPath = full;
            _seedRootWithSeparator = full.EndsWith(Path.DirectorySeparatorChar)
                ? full
                : full + Path.DirectorySeparatorChar;
            _seedRootIsFlatSavDir = DetectFlatSavDirectory(full);
            StorageDescription = $"cow://{full}";
        }
        else
        {
            StorageDescription = "cow://memory-only";
        }
    }

    public string StorageDescription { get; }
    public string? SeedSaveDirectory => _seedRootFullPath;
    public bool SeedIsFlatSavDirectory => _seedRootIsFlatSavDir;
    public long UpperTotalBytes => _upper.TotalBytes;
    public long? MaxUpperBytes => _upper.MaxTotalBytes;
    public IReadOnlyCollection<string> ValidTextExtensions => _upper.ValidTextExtensions;

    public bool IsExtensionAllowed(string virtualPath) => _upper.IsExtensionAllowed(virtualPath);

    public string GetSaveSlotVirtualPath(int saveNo, bool useSaveFolder) =>
        WritableUserStoragePaths.GetSaveSlotVirtualPath(saveNo, useSaveFolder);

    public string GetGlobalSaveVirtualPath(bool useSaveFolder) =>
        WritableUserStoragePaths.GetGlobalSaveVirtualPath(useSaveFolder);

    public string GetDatVirtualPath(string name, bool isCharaVar) =>
        WritableUserStoragePaths.GetDatVirtualPath(name, isCharaVar);

    /// <summary>
    /// Lists all virtual paths currently present in the writable CoW upper layer (sorted deterministically).
    /// </summary>
    public IReadOnlyList<string> ListWrittenFiles()
    {
        lock (_sync)
        {
            return [.. _upper.EnumerateFiles(recursive: true)];
        }
    }

    /// <summary>
    /// Lists all virtual paths and byte lengths currently present in the writable CoW upper layer.
    /// </summary>
    public IReadOnlyList<McpSessionFileEntry> ListWrittenFileEntries()
    {
        lock (_sync)
        {
            IReadOnlyDictionary<string, byte[]> snapshot = _upper.SnapshotAllFiles();
            var list = new List<McpSessionFileEntry>(snapshot.Count);
            foreach (string path in snapshot.Keys.OrderBy(static k => k, VfsPathNormalizer.Comparer))
            {
                list.Add(new McpSessionFileEntry(path, snapshot[path].LongLength));
            }

            return list;
        }
    }

    /// <summary>
    /// Reads a file written to the CoW upper layer for explicit export without touching the lower layer.
    /// </summary>
    public bool TryReadWrittenFile(string relativePath, out byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            bytes = [];
            return false;
        }

        string normalized = VfsPathNormalizer.Normalize(relativePath);
        if (normalized.Length == 0)
        {
            bytes = [];
            return false;
        }

        lock (_sync)
        {
            if (!_upper.FileExists(normalized))
            {
                bytes = [];
                return false;
            }

            bytes = _upper.ReadAllBytes(normalized);
            return true;
        }
    }

    public bool FileExists(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        string normalized = VfsPathNormalizer.Normalize(relativePath);
        if (normalized.Length == 0)
        {
            return false;
        }

        lock (_sync)
        {
            if (IsTombstonedLocked(normalized))
            {
                return false;
            }

            if (_upper.FileExists(normalized))
            {
                return true;
            }
        }

        return TryResolveLowerLayerFile(normalized, out _);
    }

    public bool DirectoryExists(string relativeDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(relativeDirectoryPath))
        {
            return true;
        }

        if (Path.IsPathRooted(relativeDirectoryPath))
        {
            return false;
        }

        string normalized = VfsPathNormalizer.Normalize(relativeDirectoryPath);
        if (normalized.Length == 0)
        {
            return true;
        }

        lock (_sync)
        {
            if (_upper.DirectoryExists(normalized))
            {
                return true;
            }
        }

        return LowerDirectoryExists(normalized);
    }

    public byte[] ReadAllBytes(string relativePath)
    {
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);

        lock (_sync)
        {
            if (IsTombstonedLocked(normalized))
            {
                throw new FileNotFoundException($"File was deleted in CoW session storage: '{normalized}'.", normalized);
            }

            if (_upper.FileExists(normalized))
            {
                return _upper.ReadAllBytes(normalized);
            }
        }

        if (TryResolveLowerLayerFile(normalized, out string? physicalPath) && physicalPath is not null)
        {
            return ReadFileShared(physicalPath);
        }

        throw new FileNotFoundException($"File not found in CoW user storage: '{normalized}'.", normalized);
    }

    public void WriteAllBytes(string relativePath, ReadOnlySpan<byte> data)
    {
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);

        lock (_sync)
        {
            _upper.WriteAllBytes(normalized, data);
            ClearTombstoneLocked(normalized);
        }
    }

    public void DeleteFile(string relativePath)
    {
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);

        lock (_sync)
        {
            _upper.DeleteFile(normalized);
            if (TryResolveLowerLayerFile(normalized, out _))
            {
                AddTombstoneLocked(normalized);
            }
        }
    }

    public void SaveText(string relativePath, string content, Encoding? encoding = null)
    {
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
        EnsureAllowedTextExtension(normalized);

        Encoding enc = encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        byte[] preamble = enc.GetPreamble();
        byte[] body = enc.GetBytes(content ?? string.Empty);
        byte[] combined = preamble.Length > 0 ? [.. preamble, .. body] : body;
        WriteAllBytes(normalized, combined);
    }

    public string LoadText(string relativePath, Encoding? overrideEncoding = null)
    {
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
        EnsureAllowedTextExtension(normalized);
        byte[] bytes = ReadAllBytes(normalized);
        return overrideEncoding is not null
            ? overrideEncoding.GetString(bytes)
            : _encodingDetector.Decode(bytes, out _);
    }

    public IEnumerable<string> EnumerateFiles(
        string directoryRelativePath = "",
        string searchPattern = "*",
        bool recursive = true)
    {
        string prefix = string.IsNullOrWhiteSpace(directoryRelativePath)
            ? string.Empty
            : VfsPathNormalizer.Normalize(directoryRelativePath);
        string pattern = string.IsNullOrEmpty(searchPattern) ? "*" : searchPattern;

        var merged = new HashSet<string>(VfsPathNormalizer.Comparer);

        if (_seedRootFullPath is not null && Directory.Exists(_seedRootFullPath))
        {
            foreach (string candidate in EnumerateLowerCandidates(prefix, recursive))
            {
                if (MatchesPattern(candidate, pattern))
                {
                    merged.Add(candidate);
                }
            }
        }

        lock (_sync)
        {
            merged.RemoveWhere(IsTombstonedLocked);
            foreach (string upperPath in _upper.EnumerateFiles(prefix, pattern, recursive))
            {
                merged.Add(upperPath);
            }
        }

        var sorted = new List<string>(merged);
        sorted.Sort(VfsPathNormalizer.Comparer);
        return sorted;
    }

    private IEnumerable<string> EnumerateLowerCandidates(string prefix, bool recursive)
    {
        if (_seedRootFullPath is null)
        {
            yield break;
        }

        SearchOption opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

        // 1. Direct physical enumeration under <seed>/<prefix>
        string? directDir = prefix.Length == 0
            ? _seedRootFullPath
            : TryCombineConfined(_seedRootFullPath, _seedRootWithSeparator!, prefix);
        if (directDir is not null && Directory.Exists(directDir))
        {
            foreach (string fullFile in Directory.EnumerateFiles(directDir, "*", opt))
            {
                string rel = VfsPathNormalizer.Normalize(Path.GetRelativePath(_seedRootFullPath, fullFile));
                if (rel.Length > 0)
                {
                    yield return rel;
                }
            }
        }

        // 2. Flat sav/ alias: when seedSaveDir points directly at .../sav/, map files under "sav/<rel>" too.
        if (_seedRootIsFlatSavDir)
        {
            if (prefix.Equals("sav", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string fullFile in Directory.EnumerateFiles(_seedRootFullPath, "*", opt))
                {
                    string rel = VfsPathNormalizer.Normalize(Path.GetRelativePath(_seedRootFullPath, fullFile));
                    if (rel.Length > 0)
                    {
                        yield return "sav/" + rel;
                    }
                }
            }
            else if (prefix.StartsWith("sav/", StringComparison.OrdinalIgnoreCase))
            {
                string sub = prefix[4..];
                string? aliasedDir = TryCombineConfined(_seedRootFullPath, _seedRootWithSeparator!, sub);
                if (aliasedDir is not null && Directory.Exists(aliasedDir))
                {
                    foreach (string fullFile in Directory.EnumerateFiles(aliasedDir, "*", opt))
                    {
                        string rel = VfsPathNormalizer.Normalize(Path.GetRelativePath(_seedRootFullPath, fullFile));
                        if (rel.Length > 0)
                        {
                            yield return "sav/" + rel;
                        }
                    }
                }
            }
            else if (prefix.Length == 0 && recursive)
            {
                foreach (string fullFile in Directory.EnumerateFiles(_seedRootFullPath, "*", SearchOption.AllDirectories))
                {
                    string rel = VfsPathNormalizer.Normalize(Path.GetRelativePath(_seedRootFullPath, fullFile));
                    if (rel.Length > 0 && !rel.StartsWith("sav/", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return "sav/" + rel;
                    }
                }
            }
        }
    }

    private bool TryResolveLowerLayerFile(string normalized, out string? physicalPath)
    {
        physicalPath = null;
        if (_seedRootFullPath is null || _seedRootWithSeparator is null)
        {
            return false;
        }

        string? direct = TryCombineConfined(_seedRootFullPath, _seedRootWithSeparator, normalized);
        if (direct is not null && File.Exists(direct))
        {
            physicalPath = direct;
            return true;
        }

        // If seed points directly at a sav/ folder, map "sav/save01.sav" -> "<seed>/save01.sav".
        if (_seedRootIsFlatSavDir && normalized.StartsWith("sav/", StringComparison.OrdinalIgnoreCase))
        {
            string stripped = normalized[4..];
            if (stripped.Length > 0)
            {
                string? flat = TryCombineConfined(_seedRootFullPath, _seedRootWithSeparator, stripped);
                if (flat is not null && File.Exists(flat))
                {
                    physicalPath = flat;
                    return true;
                }
            }
        }

        // Conversely, if seed points at a game root with sav/, map flat "save01.sav" -> "<seed>/sav/save01.sav".
        if (!_seedRootIsFlatSavDir && !normalized.Contains('/') && normalized.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))
        {
            string? nested = TryCombineConfined(_seedRootFullPath, _seedRootWithSeparator, "sav/" + normalized);
            if (nested is not null && File.Exists(nested))
            {
                physicalPath = nested;
                return true;
            }
        }

        return false;
    }

    private bool LowerDirectoryExists(string normalized)
    {
        if (_seedRootFullPath is null || _seedRootWithSeparator is null)
        {
            return false;
        }

        string? direct = TryCombineConfined(_seedRootFullPath, _seedRootWithSeparator, normalized);
        if (direct is not null && Directory.Exists(direct))
        {
            return true;
        }

        if (_seedRootIsFlatSavDir)
        {
            if (normalized.Equals("sav", StringComparison.OrdinalIgnoreCase))
            {
                return Directory.Exists(_seedRootFullPath);
            }

            if (normalized.StartsWith("sav/", StringComparison.OrdinalIgnoreCase))
            {
                string stripped = normalized[4..];
                string? flatDir = stripped.Length > 0
                    ? TryCombineConfined(_seedRootFullPath, _seedRootWithSeparator, stripped)
                    : _seedRootFullPath;
                return flatDir is not null && Directory.Exists(flatDir);
            }
        }

        return false;
    }

    private bool IsTombstonedLocked(string normalized)
    {
        if (_deletedPaths.Contains(normalized))
        {
            return true;
        }

        if (TryGetSavAlias(normalized, out string? alias) && alias is not null && _deletedPaths.Contains(alias))
        {
            return true;
        }

        return false;
    }

    private void AddTombstoneLocked(string normalized)
    {
        _deletedPaths.Add(normalized);
        if (TryGetSavAlias(normalized, out string? alias) && alias is not null)
        {
            _deletedPaths.Add(alias);
        }
    }

    private void ClearTombstoneLocked(string normalized)
    {
        _deletedPaths.Remove(normalized);
        if (TryGetSavAlias(normalized, out string? alias) && alias is not null)
        {
            _deletedPaths.Remove(alias);
        }
    }

    private bool TryGetSavAlias(string normalized, out string? alias)
    {
        if (_seedRootIsFlatSavDir)
        {
            if (normalized.StartsWith("sav/", StringComparison.OrdinalIgnoreCase) && normalized.Length > 4)
            {
                alias = normalized[4..];
                return true;
            }

            if (!normalized.Contains('/'))
            {
                alias = "sav/" + normalized;
                return true;
            }
        }
        else if (_seedRootFullPath is not null)
        {
            if (!normalized.Contains('/') && normalized.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))
            {
                alias = "sav/" + normalized;
                return true;
            }

            if (normalized.StartsWith("sav/", StringComparison.OrdinalIgnoreCase) &&
                normalized.EndsWith(".sav", StringComparison.OrdinalIgnoreCase) &&
                normalized.IndexOf('/', 4) < 0)
            {
                alias = normalized[4..];
                return true;
            }
        }

        alias = null;
        return false;
    }

    private static bool DetectFlatSavDirectory(string fullDir)
    {
        string nestedSav = Path.Combine(fullDir, "sav");
        if (Directory.Exists(nestedSav))
        {
            return false;
        }

        string dirName = Path.GetFileName(fullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (dirName.Equals("sav", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            return Directory.EnumerateFiles(fullDir, "*.sav", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    private static string? TryCombineConfined(string rootFull, string rootWithSep, string normalizedRelative)
    {
        if (string.IsNullOrEmpty(normalizedRelative))
        {
            return null;
        }

        string combined = Path.GetFullPath(Path.Combine(rootFull, normalizedRelative.Replace('/', Path.DirectorySeparatorChar)));
        return combined.StartsWith(rootWithSep, PathComparison) ? combined : null;
    }

    private static byte[] ReadFileShared(string physicalPath)
    {
        using var fs = new FileStream(
            physicalPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream(fs.CanSeek && fs.Length <= int.MaxValue ? (int)fs.Length : 0);
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static bool MatchesPattern(string normalizedPath, string searchPattern)
    {
        if (searchPattern == "*")
        {
            return true;
        }

        ReadOnlySpan<char> fileName = VfsPathNormalizer.GetFileName(normalizedPath);
        return FileSystemName.MatchesSimpleExpression(searchPattern, fileName, ignoreCase: true);
    }

    private void EnsureAllowedTextExtension(string relativePath)
    {
        if (!IsExtensionAllowed(relativePath))
        {
            string ext = VfsPathNormalizer.GetExtension(relativePath);
            throw new UnauthorizedAccessException(
                $"File extension '{ext}' is not permitted by ValidExtension whitelist for '{relativePath}'.");
        }
    }
}
