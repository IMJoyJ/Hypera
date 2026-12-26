using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Hypera.Persistence;
using Hypera.Platform.Domain;
using Hypera.VirtualFs;

namespace Hypera.Platform.Services;

public sealed partial class PackagePipelineService
{
    private static async Task<long> PersistBoundedStreamAsync(
        Stream source,
        string destinationFullPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        long total = 0;

        await using var outFs = new FileStream(
            destinationFullPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        while (true)
        {
            int read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException(
                    $"Uploaded archive stream exceeds maximum allowed size of {maxBytes} bytes.");
            }

            await outFs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await outFs.FlushAsync(cancellationToken).ConfigureAwait(false);
        return total;
    }

    private static List<SubmissionBinaryEntry> InspectZipAndScanBinaries(
        string zipFullPath,
        Guid submissionId,
        bool scanBinaries = true,
        HepReadOptions? hepReadOptions = null,
        string? packagePath = null)
    {
        HepReadOptions effectiveHepOptions = hepReadOptions ?? HepReadOptions.Default;
        long softSingleEntryLimit = effectiveHepOptions.MaxSingleEntryUncompressedBytes;
        string effectivePackagePath = !string.IsNullOrWhiteSpace(packagePath)
            ? Path.GetFullPath(packagePath)
            : Path.GetFullPath(zipFullPath);

        using var fs = new FileStream(zipFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        if (archive.Entries.Count > MaxZipEntryCount)
        {
            throw new InvalidDataException(
                $"Archive contains {archive.Entries.Count} entries, exceeding limit of {MaxZipEntryCount}.");
        }

        var binaries = new List<SubmissionBinaryEntry>();
        long declaredUncompressedTotal = 0;
        long actualUncompressedTotal = 0;
        byte[] buffer = new byte[65536];

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            ValidateSafeRelativeEntryPath(entry.FullName);

            bool isDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            if (isDir)
            {
                continue;
            }

            if (entry.Length < 0 || entry.Length > ResourceLimitPolicy.HardMaxByteArrayLength)
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' declared uncompressed size ({entry.Length} bytes) is invalid or exceeds CLR byte[] hard limit ({ResourceLimitPolicy.HardMaxByteArrayLength} bytes).");
            }

            string normalizedPath = VfsPathNormalizer.Normalize(entry.FullName);
            if (normalizedPath.Length == 0)
            {
                continue;
            }

            long compressedBytes = Math.Max(0L, entry.CompressedLength);
            bool singleEntrySoftLimitApproved = false;
            if (entry.Length > softSingleEntryLimit)
            {
                EnforceSingleEntrySoftLimit(
                    effectiveHepOptions,
                    effectivePackagePath,
                    normalizedPath,
                    compressedBytes,
                    entry.Length);
                singleEntrySoftLimitApproved = true;
            }

            if (entry.Length > MaxUncompressedTotalBytes - declaredUncompressedTotal)
            {
                throw new InvalidDataException(
                    $"Archive declared uncompressed size exceeds limit of {MaxUncompressedTotalBytes} bytes (zip bomb protection).");
            }

            declaredUncompressedTotal += entry.Length;

            string ext = VfsPathNormalizer.GetExtension(normalizedPath);
            bool isScannedBinary = scanBinaries && ScannedBinaryExtensions.Contains(ext);

            using Stream entryStream = entry.Open();
            using IncrementalHash? hasher = isScannedBinary ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;

            long entryActualBytes = 0;
            while (true)
            {
                int read = entryStream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                entryActualBytes += read;
                if (entryActualBytes > ResourceLimitPolicy.HardMaxByteArrayLength)
                {
                    throw new InvalidDataException(
                        $"Archive entry '{entry.FullName}' decompressed payload exceeds CLR byte[] hard limit ({ResourceLimitPolicy.HardMaxByteArrayLength} bytes).");
                }

                if (!singleEntrySoftLimitApproved && entryActualBytes > softSingleEntryLimit)
                {
                    EnforceSingleEntrySoftLimit(
                        effectiveHepOptions,
                        effectivePackagePath,
                        normalizedPath,
                        compressedBytes,
                        entryActualBytes);
                    singleEntrySoftLimitApproved = true;
                }

                actualUncompressedTotal += read;
                if (actualUncompressedTotal > MaxUncompressedTotalBytes)
                {
                    throw new InvalidDataException(
                        $"Archive decompressed payload exceeds limit of {MaxUncompressedTotalBytes} bytes (zip bomb protection).");
                }

                hasher?.AppendData(buffer, 0, read);
            }

            if (hasher is not null)
            {
                string shaHex = Convert.ToHexStringLower(hasher.GetHashAndReset());
                binaries.Add(new SubmissionBinaryEntry
                {
                    Id = Guid.NewGuid(),
                    SubmissionId = submissionId,
                    RelativePath = normalizedPath,
                    Sha256Hex = shaHex,
                    ByteSize = entryActualBytes,
                });
            }
        }

        return binaries;
    }

    private static void EnforceSingleEntrySoftLimit(
        HepReadOptions hepReadOptions,
        string packagePath,
        string normalizedEntryPath,
        long compressedBytes,
        long uncompressedBytes)
    {
        var context = new ResourceLimitPromptContext(
            Kind: ResourceLimitKind.HepSingleEntryUncompressedBytes,
            PackagePath: packagePath,
            EntryPath: normalizedEntryPath,
            PackageFingerprint: null,
            CompressedBytes: compressedBytes,
            UncompressedBytes: uncompressedBytes,
            CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(uncompressedBytes, compressedBytes),
            LimitBytesOrCount: hepReadOptions.MaxSingleEntryUncompressedBytes,
            ActualBytesOrCount: uncompressedBytes,
            UnitLabel: "bytes");

        if (hepReadOptions.SoftLimitApprovalCallback is not null && hepReadOptions.SoftLimitApprovalCallback(context))
        {
            return;
        }

        var rawEx = new ResourceLimitExceededException(
            context,
            $"ZIP entry '{normalizedEntryPath}' uncompressed size ({uncompressedBytes}) exceeds MaxSingleEntryUncompressedBytes ({hepReadOptions.MaxSingleEntryUncompressedBytes}).");
        throw new ResourceLimitExceededException(
            context,
            ResourceLimitMessageFormatter.FormatExceptionSummary(rawEx),
            rawEx);
    }

    internal static void ValidateSafeRelativeEntryPath(string rawEntryPath)
    {
        if (string.IsNullOrWhiteSpace(rawEntryPath))
        {
            throw new InvalidDataException("Archive entry path cannot be whitespace.");
        }

        if (rawEntryPath.Contains('\0') ||
            rawEntryPath.StartsWith('/') ||
            rawEntryPath.StartsWith('\\') ||
            rawEntryPath.Contains(':'))
        {
            throw new UnauthorizedAccessException($"Unsafe rooted or device path in archive entry: '{rawEntryPath}'.");
        }

        string unified = rawEntryPath.Replace('\\', '/');
        string[] segments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == "..")
            {
                throw new UnauthorizedAccessException($"Path traversal ('..') is forbidden in archive entry: '{rawEntryPath}'.");
            }
        }
    }

    private static IVirtualFileSystem UnwrapSingleTopFolderIfNeeded(
        IVirtualFileSystem rootVfs,
        bool includeDotDirectories = false)
    {
        if (rootVfs.DirectoryExists("erb") || rootVfs.DirectoryExists("csv"))
        {
            return rootVfs;
        }

        // Check if all files reside inside a single top-level wrapper folder (e.g. "MyEraGame/ERB/SYSTEM.ERB").
        string? singleTopFolder = null;
        foreach (string file in rootVfs.EnumerateFiles(string.Empty, "*", recursive: true))
        {
            if (!includeDotDirectories && HepPackageWriter.HasDotDirectorySegment(file))
            {
                continue;
            }

            int slash = file.IndexOf('/');
            if (slash <= 0)
            {
                return rootVfs; // Root-level file exists; do not unwrap.
            }

            string top = file[..slash];
            if (singleTopFolder is null)
            {
                singleTopFolder = top;
            }
            else if (!string.Equals(singleTopFolder, top, StringComparison.OrdinalIgnoreCase))
            {
                return rootVfs; // Multiple distinct top-level folders.
            }
        }

        if (!string.IsNullOrEmpty(singleTopFolder) &&
            (rootVfs.DirectoryExists($"{singleTopFolder}/erb") || rootVfs.DirectoryExists($"{singleTopFolder}/csv")))
        {
            return new SubdirectoryVirtualFileSystem(rootVfs, singleTopFolder);
        }

        return rootVfs;
    }

    internal string ResolveStoragePath(string relativeStoragePath)
    {
        ValidateSafeRelativeEntryPath(relativeStoragePath);
        string normalized = VfsPathNormalizer.Normalize(relativeStoragePath);
        string root = _hostOptions.GetResolvedDataRoot();
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));

        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, cmp))
        {
            throw new UnauthorizedAccessException($"Storage path '{relativeStoragePath}' escapes data root.");
        }

        return combined;
    }

    private static void TryDeleteFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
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

    private sealed class SubdirectoryVirtualFileSystem : IVirtualFileSystem
    {
        private readonly IVirtualFileSystem _inner;
        private readonly string _prefix;
        private readonly string _prefixWithSlash;

        public SubdirectoryVirtualFileSystem(IVirtualFileSystem inner, string subRoot)
        {
            _inner = inner;
            _prefix = VfsPathNormalizer.Normalize(subRoot);
            _prefixWithSlash = _prefix + "/";
            RootDescription = $"{inner.RootDescription}/{_prefix}";
        }

        public string RootDescription { get; }

        public bool FileExists(string virtualPath)
        {
            string norm = VfsPathNormalizer.Normalize(virtualPath);
            return norm.Length > 0 && _inner.FileExists(_prefixWithSlash + norm);
        }

        public bool DirectoryExists(string virtualPath)
        {
            string norm = VfsPathNormalizer.Normalize(virtualPath);
            return norm.Length == 0 ? _inner.DirectoryExists(_prefix) : _inner.DirectoryExists(_prefixWithSlash + norm);
        }

        public Stream OpenRead(string virtualPath) => _inner.OpenRead(ToInnerPath(virtualPath));

        public byte[] ReadAllBytes(string virtualPath) => _inner.ReadAllBytes(ToInnerPath(virtualPath));

        public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null) =>
            _inner.ReadAllText(ToInnerPath(virtualPath), overrideEncoding);

        public IEnumerable<string> EnumerateFiles(
            string directoryVirtualPath = "",
            string searchPattern = "*",
            bool recursive = true)
        {
            string normDir = VfsPathNormalizer.Normalize(directoryVirtualPath);
            string innerDir = normDir.Length == 0 ? _prefix : _prefixWithSlash + normDir;

            foreach (string innerFile in _inner.EnumerateFiles(innerDir, searchPattern, recursive))
            {
                if (innerFile.StartsWith(_prefixWithSlash, StringComparison.OrdinalIgnoreCase))
                {
                    yield return innerFile[_prefixWithSlash.Length..];
                }
            }
        }

        public void Dispose()
        {
            // Owned and disposed by outer caller.
        }

        private string ToInnerPath(string virtualPath)
        {
            string norm = VfsPathNormalizer.Normalize(virtualPath);
            if (norm.Length == 0)
            {
                throw new FileNotFoundException("Empty virtual file path.");
            }

            return _prefixWithSlash + norm;
        }
    }
}
