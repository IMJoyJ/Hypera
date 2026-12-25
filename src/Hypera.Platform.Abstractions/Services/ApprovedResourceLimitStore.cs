using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.Platform.Domain;
using Hypera.VirtualFs;

namespace Hypera.Platform.Services;

/// <summary>
/// Manages host-scoped <see cref="HepReadOptions"/> and <see cref="BytecodeReadOptions"/> construction
/// together with fail-safe soft resource limit approval policies.
/// In <see cref="PlatformHostMode.MultiUserServer"/> mode, soft limits are strictly fail-closed unless
/// <see cref="PlatformHostOptions.AllowSoftLimitOverride"/> is explicitly enabled by the operator.
/// In <see cref="PlatformHostMode.SingleUserLocalAdmin"/> mode, supports per-launch one-time approvals
/// and JSON-persisted per-package fingerprint approvals bounded by the approved maximum threshold.
/// </summary>
public interface ISoftLimitApprovalStore
{
    HepReadOptions CreateHepReadOptions(Action? onOneTimeApprovalUsed = null);

    BytecodeReadOptions CreateBytecodeReadOptions(bool verifyBytecode = false, Action? onOneTimeApprovalUsed = null);

    bool IsApproved(ResourceLimitPromptContext context);

    bool IsApproved(ResourceLimitPromptContext context, out bool usedOneTimeApproval);

    void ApproveOnce(ResourceLimitPromptContext context);

    void ClearOneTimeApprovals(string? packageKey = null);

    void RememberApproval(ResourceLimitPromptContext context);

    void ClearPersistedApprovals();

    IReadOnlyDictionary<string, IReadOnlyDictionary<ResourceLimitKind, long>> GetPersistedApprovals();
}

/// <summary>
/// Thread-safe, cross-platform implementation of <see cref="ISoftLimitApprovalStore"/> backed by
/// atomic JSON persistence at <see cref="PlatformHostOptions.GetApprovedResourceLimitsFilePath"/>.
/// </summary>
public sealed class ApprovedResourceLimitStore : ISoftLimitApprovalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly PlatformHostOptions _hostOptions;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, Dictionary<ResourceLimitKind, long>> _oneTimeApprovals = new(StringComparer.Ordinal);
    private Dictionary<string, Dictionary<ResourceLimitKind, long>>? _persistedApprovals;

    public ApprovedResourceLimitStore(PlatformHostOptions hostOptions)
    {
        ArgumentNullException.ThrowIfNull(hostOptions);
        _hostOptions = hostOptions;
    }

    public static string? ResolvePackageKey(ResourceLimitPromptContext context, bool allowEntryFallback = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.IsNullOrWhiteSpace(context.PackageFingerprint))
        {
            return $"fp:{context.PackageFingerprint.Trim().ToLowerInvariant()}";
        }

        if (!string.IsNullOrWhiteSpace(context.PackagePath))
        {
            try
            {
                string full = Path.GetFullPath(context.PackagePath.Trim());
                return $"path:{(OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full)}";
            }
            catch (Exception)
            {
                return $"path:{context.PackagePath.Trim()}";
            }
        }

        if (allowEntryFallback && !string.IsNullOrWhiteSpace(context.EntryPath))
        {
            return $"entry:{context.EntryPath.Trim()}";
        }

        return null;
    }

    public HepReadOptions CreateHepReadOptions(Action? onOneTimeApprovalUsed = null)
    {
        HepReadOptions defaults = HepReadOptions.Default;
        long maxSingle = _hostOptions.MaxHepSingleEntryUncompressedBytes is { } configuredSingle && configuredSingle > 0
            ? configuredSingle
            : defaults.MaxSingleEntryUncompressedBytes;

        return new HepReadOptions
        {
            MaxSingleEntryUncompressedBytes = maxSingle,
            SoftLimitApprovalCallback = CreateCallback(onOneTimeApprovalUsed),
        };
    }

    public BytecodeReadOptions CreateBytecodeReadOptions(bool verifyBytecode = false, Action? onOneTimeApprovalUsed = null)
    {
        BytecodeReadOptions defaults = BytecodeReadOptions.Default;
        int maxInsns = _hostOptions.MaxBytecodeInstructionCount is { } configuredInsns && configuredInsns > 0
            ? configuredInsns
            : defaults.MaxInstructionCount;
        int maxStatics = _hostOptions.MaxBytecodeStaticVariableCount is { } configuredStatics && configuredStatics > 0
            ? configuredStatics
            : defaults.MaxStaticVariableCount;

        return new BytecodeReadOptions
        {
            MaxInstructionCount = maxInsns,
            MaxStaticVariableCount = maxStatics,
            MaxDecodeParallelism = _hostOptions.MaxDecodeParallelism,
            VerifyBytecode = verifyBytecode,
            SoftLimitApprovalCallback = CreateCallback(onOneTimeApprovalUsed),
        };
    }

    public bool IsApproved(ResourceLimitPromptContext context) =>
        IsApproved(context, out _);

    public bool IsApproved(ResourceLimitPromptContext context, out bool usedOneTimeApproval)
    {
        ArgumentNullException.ThrowIfNull(context);
        usedOneTimeApproval = false;

        if (_hostOptions.AllowSoftLimitOverride)
        {
            return true;
        }

        if (_hostOptions.HostMode != PlatformHostMode.SingleUserLocalAdmin)
        {
            return false;
        }

        long actual = context.ActualBytesOrCount;
        if (actual < 0)
        {
            return false;
        }

        lock (_sync)
        {
            string? persistentKey = ResolvePackageKey(context, allowEntryFallback: false);
            if (persistentKey is not null)
            {
                Dictionary<string, Dictionary<ResourceLimitKind, long>> persisted = EnsureLoadedLocked();
                if (persisted.TryGetValue(persistentKey, out Dictionary<ResourceLimitKind, long>? limits) &&
                    limits.TryGetValue(context.Kind, out long approvedMax) &&
                    actual <= approvedMax)
                {
                    return true;
                }
            }

            string? oneTimeKey = ResolvePackageKey(context, allowEntryFallback: true);
            if (oneTimeKey is not null &&
                _oneTimeApprovals.TryGetValue(oneTimeKey, out Dictionary<ResourceLimitKind, long>? onceLimits) &&
                onceLimits.TryGetValue(context.Kind, out long onceMax) &&
                actual <= onceMax)
            {
                usedOneTimeApproval = true;
                return true;
            }
        }

        return false;
    }

    public void ApproveOnce(ResourceLimitPromptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_hostOptions.HostMode != PlatformHostMode.SingleUserLocalAdmin || context.ActualBytesOrCount < 0)
        {
            return;
        }

        string? key = ResolvePackageKey(context, allowEntryFallback: true);
        if (key is null)
        {
            return;
        }

        lock (_sync)
        {
            if (!_oneTimeApprovals.TryGetValue(key, out Dictionary<ResourceLimitKind, long>? map))
            {
                map = [];
                _oneTimeApprovals[key] = map;
            }

            if (!map.TryGetValue(context.Kind, out long current) || context.ActualBytesOrCount > current)
            {
                map[context.Kind] = context.ActualBytesOrCount;
            }
        }
    }

    public void ClearOneTimeApprovals(string? packageKey = null)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(packageKey))
            {
                _oneTimeApprovals.Clear();
            }
            else
            {
                _oneTimeApprovals.Remove(packageKey);
            }
        }
    }

    public void RememberApproval(ResourceLimitPromptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_hostOptions.HostMode != PlatformHostMode.SingleUserLocalAdmin || context.ActualBytesOrCount < 0)
        {
            return;
        }

        string? key = ResolvePackageKey(context, allowEntryFallback: false);
        if (key is null)
        {
            return;
        }

        lock (_sync)
        {
            Dictionary<string, Dictionary<ResourceLimitKind, long>> persisted = EnsureLoadedLocked();
            if (!persisted.TryGetValue(key, out Dictionary<ResourceLimitKind, long>? map))
            {
                map = [];
                persisted[key] = map;
            }

            if (!map.TryGetValue(context.Kind, out long current) || context.ActualBytesOrCount > current)
            {
                map[context.Kind] = context.ActualBytesOrCount;
                SaveLocked(persisted);
            }
        }
    }

    public void ClearPersistedApprovals()
    {
        lock (_sync)
        {
            _persistedApprovals = new Dictionary<string, Dictionary<ResourceLimitKind, long>>(StringComparer.Ordinal);
            string filePath = _hostOptions.GetApprovedResourceLimitsFilePath();
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (IOException)
            {
                // Best-effort removal.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort removal.
            }
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<ResourceLimitKind, long>> GetPersistedApprovals()
    {
        lock (_sync)
        {
            Dictionary<string, Dictionary<ResourceLimitKind, long>> persisted = EnsureLoadedLocked();
            var copy = new Dictionary<string, IReadOnlyDictionary<ResourceLimitKind, long>>(persisted.Count, StringComparer.Ordinal);
            foreach ((string pkg, Dictionary<ResourceLimitKind, long> limits) in persisted)
            {
                copy[pkg] = new Dictionary<ResourceLimitKind, long>(limits);
            }

            return copy;
        }
    }

    private Func<ResourceLimitPromptContext, bool>? CreateCallback(Action? onOneTimeApprovalUsed)
    {
        if (_hostOptions.AllowSoftLimitOverride)
        {
            return static _ => true;
        }

        // Strict fail-safe deny on multi-user untrusted Web servers.
        if (_hostOptions.HostMode != PlatformHostMode.SingleUserLocalAdmin)
        {
            return null;
        }

        return ctx =>
        {
            if (IsApproved(ctx, out bool usedOnce))
            {
                if (usedOnce)
                {
                    onOneTimeApprovalUsed?.Invoke();
                }

                return true;
            }

            return false;
        };
    }

    private Dictionary<string, Dictionary<ResourceLimitKind, long>> EnsureLoadedLocked()
    {
        if (_persistedApprovals is not null)
        {
            return _persistedApprovals;
        }

        var loaded = new Dictionary<string, Dictionary<ResourceLimitKind, long>>(StringComparer.Ordinal);
        string filePath = _hostOptions.GetApprovedResourceLimitsFilePath();
        if (File.Exists(filePath))
        {
            try
            {
                string json = File.ReadAllText(filePath);
                PersistedApprovalDocument? doc = JsonSerializer.Deserialize<PersistedApprovalDocument>(json, JsonOptions);
                if (doc?.Packages is not null)
                {
                    foreach ((string pkgKey, Dictionary<string, long> rawLimits) in doc.Packages)
                    {
                        if (string.IsNullOrWhiteSpace(pkgKey) || rawLimits is null)
                        {
                            continue;
                        }

                        var parsedLimits = new Dictionary<ResourceLimitKind, long>();
                        foreach ((string kindName, long maxVal) in rawLimits)
                        {
                            if (maxVal >= 0 && Enum.TryParse(kindName, ignoreCase: true, out ResourceLimitKind kind))
                            {
                                parsedLimits[kind] = maxVal;
                            }
                        }

                        if (parsedLimits.Count > 0)
                        {
                            loaded[pkgKey] = parsedLimits;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore unreadable or corrupt approval file and start fail-closed.
            }
        }

        _persistedApprovals = loaded;
        return loaded;
    }

    private void SaveLocked(Dictionary<string, Dictionary<ResourceLimitKind, long>> persisted)
    {
        string filePath = _hostOptions.GetApprovedResourceLimitsFilePath();
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var dto = new PersistedApprovalDocument
        {
            Version = 1,
            Packages = new Dictionary<string, Dictionary<string, long>>(persisted.Count, StringComparer.Ordinal),
        };

        foreach ((string pkgKey, Dictionary<ResourceLimitKind, long> limits) in persisted)
        {
            var rawLimits = new Dictionary<string, long>(limits.Count, StringComparer.Ordinal);
            foreach ((ResourceLimitKind kind, long maxVal) in limits)
            {
                rawLimits[kind.ToString()] = maxVal;
            }

            dto.Packages[pkgKey] = rawLimits;
        }

        string tempPath = $"{filePath}.tmp.{Guid.NewGuid():N}";
        try
        {
            string json = JsonSerializer.Serialize(dto, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore best-effort temp cleanup failure.
            }

            throw;
        }
    }

    private sealed class PersistedApprovalDocument
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, Dictionary<string, long>> Packages { get; set; } = [];
    }
}

/// <summary>
/// Shared formatting and prebuilt HEB header validation helpers for <see cref="ResourceLimitExceededException"/>
/// and legacy <c>.heb</c> v3 diagnostics across platform services and UI layers.
/// </summary>
public static class ResourceLimitMessageFormatter
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "0 B";
        }

        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int idx = 0;
        while (value >= 1024.0 && idx < units.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }

        return idx == 0
            ? $"{bytes} B"
            : $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[idx]}";
    }

    public static string FormatRatio(double compressionRatio) =>
        double.IsNaN(compressionRatio) || double.IsInfinity(compressionRatio)
            ? "∞"
            : $"{compressionRatio.ToString("0.00", CultureInfo.InvariantCulture)}x";

    public static string FormatQuantity(long value, string? unitLabel)
    {
        if (string.Equals(unitLabel, "bytes", StringComparison.OrdinalIgnoreCase))
        {
            return $"{FormatBytes(value)} ({value.ToString("N0", CultureInfo.InvariantCulture)} B)";
        }

        string suffix = string.IsNullOrWhiteSpace(unitLabel) ? string.Empty : $" {unitLabel}";
        return $"{value.ToString("N0", CultureInfo.InvariantCulture)}{suffix}";
    }

    public static string FormatExceptionSummary(ResourceLimitExceededException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ResourceLimitPromptContext ctx = exception.Context;
        string entry = string.IsNullOrWhiteSpace(ctx.EntryPath) ? "(archive)" : ctx.EntryPath;
        string actual = FormatQuantity(ctx.ActualBytesOrCount, ctx.UnitLabel);
        string limit = FormatQuantity(ctx.LimitBytesOrCount, ctx.UnitLabel);

        return $"Soft resource limit exceeded ({ctx.Kind}) for '{entry}': actual {actual} exceeds limit {limit} " +
               $"(compressed: {FormatBytes(ctx.CompressedBytes)}, uncompressed: {FormatBytes(ctx.UncompressedBytes)}, ratio: {FormatRatio(ctx.CompressionRatio)}).";
    }

    public static bool IsLegacyBytecodeVersionMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (message.Contains("needs a newer Hypera", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("newer Hypera is required", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Update to a newer version of Hypera", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return (message.Contains("HEB", StringComparison.OrdinalIgnoreCase) ||
                message.Contains(".heb", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("bytecode", StringComparison.OrdinalIgnoreCase)) &&
               (message.Contains("version", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("recompile", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("v3", StringComparison.OrdinalIgnoreCase));
    }

    public static string FormatInvalidDataMessage(InvalidDataException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (BytecodeCompatibilityException.Find(exception) is { } compat &&
            compat.Reason != BytecodeIncompatibility.VersionTooOld)
        {
            return exception.Message;
        }

        if (IsLegacyBytecodeVersionMessage(exception.Message) &&
            !exception.Message.Contains("recompile", StringComparison.OrdinalIgnoreCase))
        {
            return $"{exception.Message} Recompile or repack the package for HEB v{BytecodeModuleHeader.CurrentVersion}.";
        }

        return exception.Message;
    }

    /// <summary>
    /// Sequentially inspects the first 28 bytes of embedded prebuilt bytecode (no seeking) to fail fast
    /// with an actionable upgrade message when importing a prebuilt incompatible <c>.hep</c> package.
    /// </summary>
    public static void ValidatePrebuiltBytecodeHeader(IVirtualFileSystem hepVfs, string bytecodeVirtualPath)
    {
        ArgumentNullException.ThrowIfNull(hepVfs);
        if (!hepVfs.FileExists(bytecodeVirtualPath))
        {
            return;
        }

        Span<byte> headerBuf = stackalloc byte[BytecodeModuleHeader.SizeInBytes];
        int bytesRead;
        using (Stream stream = hepVfs.OpenRead(bytecodeVirtualPath))
        {
            bytesRead = stream.ReadAtLeast(headerBuf, headerBuf.Length, throwOnEndOfStream: false);
        }

        if (bytesRead == 0)
        {
            return;
        }

        if (bytesRead < BytecodeModuleHeader.SizeInBytes)
        {
            throw new InvalidDataException(
                $"Prebuilt bytecode '{bytecodeVirtualPath}' is truncated ({bytesRead} bytes; expected at least {BytecodeModuleHeader.SizeInBytes} bytes). Recompile or repack this package.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf[0..4]);
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(headerBuf[4..6]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(headerBuf[6..8]);

        if (magic != BytecodeModuleHeader.ExpectedMagic)
        {
            throw new InvalidDataException(
                $"Prebuilt bytecode '{bytecodeVirtualPath}' has an invalid magic header (0x{magic:X8}). Recompile or repack this package.");
        }

        if (version < BytecodeModuleHeader.LowestReadableVersion || version > BytecodeModuleHeader.CurrentVersion)
        {
            string supportedRange = BytecodeModuleHeader.LowestReadableVersion == BytecodeModuleHeader.CurrentVersion
                ? $"HEB v{BytecodeModuleHeader.CurrentVersion}"
                : $"HEB v{BytecodeModuleHeader.LowestReadableVersion}–v{BytecodeModuleHeader.CurrentVersion}";
            string hint = version < BytecodeModuleHeader.LowestReadableVersion
                ? $"Recompile or repack the package for HEB v{BytecodeModuleHeader.CurrentVersion}."
                : "Update to a newer version of Hypera to open this package.";
            throw new InvalidDataException(
                $"Prebuilt bytecode '{bytecodeVirtualPath}' uses unsupported HEB v{version} (this runtime reads {supportedRange}). {hint}");
        }

        if ((flags & ~(ushort)BytecodeModuleFlags.KnownMask) != 0)
        {
            throw new InvalidDataException(
                $"Prebuilt bytecode '{bytecodeVirtualPath}' contains unsupported reserved header flags (0x{flags:X4}).");
        }
    }
}
