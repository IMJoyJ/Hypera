using System.Globalization;
using System.Text.Json;
using Hypera.Bytecode;
using Hypera.VirtualFs;

namespace Hypera.Cli;

/// <summary>
/// Builds <see cref="HepReadOptions"/> and <see cref="BytecodeReadOptions"/> with fail-safe soft-limit
/// enforcement, <c>--allow-large-package</c> bypass, interactive terminal confirmation prompts, and
/// per-package persisted approvals stored in <c>%LocalAppData%/Hypera/approved-limits.json</c>.
/// Also formats soft-limit exceptions and pack-time exceedance warnings.
/// </summary>
public static class ResourceLimitPromptHelper
{
    private const int StoreSchemaVersion = 1;
    private static readonly object PromptSync = new();
    private static readonly StringComparer PackageKeyComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    public static string GetDefaultApprovalConfigPath()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Path.Combine(baseDir, "Hypera", "approved-limits.json");
    }

    public static (HepReadOptions Hep, BytecodeReadOptions Bytecode) CreateReadOptions(
        bool allowLargePackage,
        int decodeParallelism = 0,
        string? configPath = null,
        Func<bool>? isInteractive = null,
        TextReader? input = null,
        TextWriter? promptOutput = null)
    {
        int normalizedParallelism = decodeParallelism < 0 ? 1 : decodeParallelism;
        Func<ResourceLimitPromptContext, bool> callback = allowLargePackage
            ? static _ => true
            : CreateApprovalCallback(configPath, isInteractive, input, promptOutput);

        var hepOptions = new HepReadOptions
        {
            SoftLimitApprovalCallback = callback,
        };
        var bytecodeOptions = new BytecodeReadOptions
        {
            SoftLimitApprovalCallback = callback,
            MaxDecodeParallelism = normalizedParallelism,
        };
        return (hepOptions, bytecodeOptions);
    }

    public static Func<ResourceLimitPromptContext, bool> CreateApprovalCallback(
        string? configPath = null,
        Func<bool>? isInteractive = null,
        TextReader? input = null,
        TextWriter? promptOutput = null)
    {
        string resolvedConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? GetDefaultApprovalConfigPath()
            : configPath;
        Func<bool> interactiveCheck = isInteractive ?? DefaultIsInteractive;
        var sessionAlwaysApproved = new Dictionary<string, Dictionary<string, long>>(PackageKeyComparer);

        return context =>
        {
            ArgumentNullException.ThrowIfNull(context);
            lock (PromptSync)
            {
                string? packageKey = ResolvePackageKey(context);
                string kindKey = context.Kind.ToString();

                if (packageKey is not null)
                {
                    if (HasApprovedThreshold(sessionAlwaysApproved, packageKey, kindKey, context.ActualBytesOrCount))
                    {
                        return true;
                    }

                    Dictionary<string, Dictionary<string, long>> persisted = LoadApprovalStore(resolvedConfigPath);
                    if (HasApprovedThreshold(persisted, packageKey, kindKey, context.ActualBytesOrCount))
                    {
                        return true;
                    }
                }

                if (!interactiveCheck())
                {
                    return false;
                }

                TextWriter writer = promptOutput ?? Console.Error;
                TextReader reader = input ?? Console.In;

                writer.WriteLine($"[hypera] Soft resource limit exceeded ({context.Kind}).");
                writer.WriteLine($"  Target:       {FormatTarget(context)}");
                writer.WriteLine($"  Actual/Limit: {FormatQuantity(context.ActualBytesOrCount, context.UnitLabel)} / {FormatQuantity(context.LimitBytesOrCount, context.UnitLabel)}");
                writer.WriteLine($"  Sizes:        compressed {FormatByteSize(context.CompressedBytes)}, uncompressed {FormatByteSize(context.UncompressedBytes)}, ratio {FormatCompressionRatio(context.CompressionRatio)}");
                if (!string.IsNullOrWhiteSpace(context.PackageFingerprint))
                {
                    writer.WriteLine($"  Fingerprint:  {context.PackageFingerprint}");
                }

                writer.Write("[hypera] Allow loading? [y] allow once / [a] always allow for this package / [N] cancel: ");
                writer.Flush();

                string? response = reader.ReadLine()?.Trim();
                if (string.IsNullOrEmpty(response))
                {
                    return false;
                }

                if (response.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                    response.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (response.Equals("a", StringComparison.OrdinalIgnoreCase) ||
                    response.Equals("always", StringComparison.OrdinalIgnoreCase))
                {
                    if (packageKey is not null)
                    {
                        SetApprovedThreshold(sessionAlwaysApproved, packageKey, kindKey, context.ActualBytesOrCount);
                        TryPersistApproval(resolvedConfigPath, packageKey, kindKey, context.ActualBytesOrCount, writer);
                    }

                    return true;
                }

                return false;
            }
        };
    }

    public static string? ResolvePackageKey(ResourceLimitPromptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.IsNullOrWhiteSpace(context.PackageFingerprint))
        {
            return context.PackageFingerprint.Trim().ToLowerInvariant();
        }

        string? pathCandidate = !string.IsNullOrWhiteSpace(context.PackagePath)
            ? context.PackagePath
            : context.EntryPath;
        if (string.IsNullOrWhiteSpace(pathCandidate))
        {
            return null;
        }

        string trimmed = pathCandidate.Trim();
        try
        {
            string fullPath = Path.GetFullPath(trimmed);
            return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? fullPath.ToLowerInvariant()
                : fullPath;
        }
        catch
        {
            return trimmed;
        }
    }

    public static string FormatExceptionMessage(ResourceLimitExceededException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ResourceLimitPromptContext ctx = exception.Context;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Soft resource limit exceeded ({ctx.Kind}) for {FormatTarget(ctx)}: actual {FormatQuantity(ctx.ActualBytesOrCount, ctx.UnitLabel)} > limit {FormatQuantity(ctx.LimitBytesOrCount, ctx.UnitLabel)} (compressed: {FormatByteSize(ctx.CompressedBytes)}, uncompressed: {FormatByteSize(ctx.UncompressedBytes)}, ratio: {FormatCompressionRatio(ctx.CompressionRatio)}). Re-run with --allow-large-package to approve soft limits (hard structural and CRC limits cannot be bypassed).");
    }

    public static IReadOnlyList<string> BuildPackSoftLimitWarnings(
        BytecodeModule module,
        long uncompressedHebBytes,
        long? compressedHebBytes,
        string entryPath = HepPackageWriter.DefaultPrebuiltBytecodePath,
        long? maxSingleEntryUncompressedBytes = null,
        int? maxInstructionCount = null,
        int? maxStaticVariableCount = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        long entryCap = maxSingleEntryUncompressedBytes ?? HepReadOptions.Default.MaxSingleEntryUncompressedBytes;
        int insnCap = maxInstructionCount ?? BytecodeReadOptions.Default.MaxInstructionCount;
        int staticCap = maxStaticVariableCount ?? BytecodeReadOptions.Default.MaxStaticVariableCount;

        var warnings = new List<string>();
        string sizeDetail = FormatPackSizeSummary(uncompressedHebBytes, compressedHebBytes);

        if (uncompressedHebBytes > entryCap)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"'{entryPath}' uncompressed size {FormatByteSize(uncompressedHebBytes)} exceeds the default soft limit of {FormatByteSize(entryCap)} ({sizeDetail}). Packaging succeeded, but players using default limits will need to approve loading or pass --allow-large-package."));
        }

        if (module.Instructions.Length > insnCap)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"'{entryPath}' instruction count {module.Instructions.Length:N0} exceeds the default soft limit of {insnCap:N0} ({sizeDetail}). Packaging succeeded, but players using default limits will need to approve loading or pass --allow-large-package."));
        }

        if (module.StaticVariables.Length > staticCap)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"'{entryPath}' static variable count {module.StaticVariables.Length:N0} exceeds the default soft limit of {staticCap:N0} ({sizeDetail}). Packaging succeeded, but players using default limits will need to approve loading or pass --allow-large-package."));
        }

        return warnings;
    }

    internal static long? TryReadPackedEntryCompressedBytes(string hepPath, string entryVirtualPath)
    {
        try
        {
            var opts = new HepReadOptions { SoftLimitApprovalCallback = static _ => true };
            using var vfs = new HepArchiveVfs(hepPath, options: opts);
            if (vfs.TryGetDescriptor(entryVirtualPath, out ArchiveEntryDescriptor descriptor) &&
                descriptor.StoredByteLength <= long.MaxValue)
            {
                return (long)descriptor.StoredByteLength;
            }
        }
        catch
        {
            // Non-fatal: pack already succeeded; report warning without compressed byte detail.
        }

        return null;
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0)
        {
            return "n/a";
        }

        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;

        if (bytes >= gb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / gb:0.00} GiB ({bytes:N0} bytes)");
        }

        if (bytes >= mb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / mb:0.00} MiB ({bytes:N0} bytes)");
        }

        if (bytes >= kb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / kb:0.00} KiB ({bytes:N0} bytes)");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes:N0} bytes");
    }

    public static string FormatCompressionRatio(double ratio)
    {
        if (double.IsNaN(ratio) || ratio < 0.0)
        {
            return "n/a";
        }

        if (double.IsPositiveInfinity(ratio))
        {
            return "inf";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{ratio:0.00}x");
    }

    private static string FormatPackSizeSummary(long uncompressedBytes, long? compressedBytes)
    {
        if (compressedBytes is long compressed)
        {
            double ratio = ResourceLimitPolicy.ComputeCompressionRatio(uncompressedBytes, compressed);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"compressed: {FormatByteSize(compressed)}, uncompressed: {FormatByteSize(uncompressedBytes)}, ratio: {FormatCompressionRatio(ratio)}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"uncompressed: {FormatByteSize(uncompressedBytes)}");
    }

    private static string FormatTarget(ResourceLimitPromptContext context)
    {
        bool hasEntry = !string.IsNullOrWhiteSpace(context.EntryPath);
        bool hasPackage = !string.IsNullOrWhiteSpace(context.PackagePath);

        if (hasEntry && hasPackage)
        {
            return $"'{context.EntryPath}' in '{context.PackagePath}'";
        }

        if (hasEntry)
        {
            return $"'{context.EntryPath}'";
        }

        if (hasPackage)
        {
            return $"'{context.PackagePath}'";
        }

        return "<stream>";
    }

    private static string FormatQuantity(long value, string? unitLabel)
    {
        if (string.Equals(unitLabel, "bytes", StringComparison.OrdinalIgnoreCase))
        {
            return FormatByteSize(value);
        }

        return string.IsNullOrWhiteSpace(unitLabel)
            ? string.Create(CultureInfo.InvariantCulture, $"{value:N0}")
            : string.Create(CultureInfo.InvariantCulture, $"{value:N0} {unitLabel}");
    }

    private static bool DefaultIsInteractive() =>
        !Console.IsInputRedirected && !Console.IsErrorRedirected;

    private static bool HasApprovedThreshold(
        Dictionary<string, Dictionary<string, long>> store,
        string packageKey,
        string kindKey,
        long actualBytesOrCount) =>
        store.TryGetValue(packageKey, out Dictionary<string, long>? limits) &&
        limits.TryGetValue(kindKey, out long approvedMax) &&
        approvedMax > 0 &&
        approvedMax >= actualBytesOrCount;

    private static void SetApprovedThreshold(
        Dictionary<string, Dictionary<string, long>> store,
        string packageKey,
        string kindKey,
        long actualBytesOrCount)
    {
        if (!store.TryGetValue(packageKey, out Dictionary<string, long>? limits))
        {
            limits = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            store[packageKey] = limits;
        }

        if (!limits.TryGetValue(kindKey, out long existing) || actualBytesOrCount > existing)
        {
            limits[kindKey] = actualBytesOrCount;
        }
    }

    private static Dictionary<string, Dictionary<string, long>> LoadApprovalStore(string configPath)
    {
        var result = new Dictionary<string, Dictionary<string, long>>(PackageKeyComparer);
        if (!File.Exists(configPath))
        {
            return result;
        }

        try
        {
            byte[] jsonBytes = File.ReadAllBytes(configPath);
            using JsonDocument doc = JsonDocument.Parse(jsonBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            if (!doc.RootElement.TryGetProperty("packages", out JsonElement packagesElem) ||
                packagesElem.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty pkgProp in packagesElem.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(pkgProp.Name) || pkgProp.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var limits = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty limitProp in pkgProp.Value.EnumerateObject())
                {
                    if (limitProp.Value.ValueKind == JsonValueKind.Number &&
                        limitProp.Value.TryGetInt64(out long threshold) &&
                        threshold > 0)
                    {
                        limits[limitProp.Name] = threshold;
                    }
                }

                if (limits.Count > 0)
                {
                    result[pkgProp.Name] = limits;
                }
            }
        }
        catch
        {
            // Treat corrupt or unreadable approval files as empty (fail-safe).
            result.Clear();
        }

        return result;
    }

    private static void TryPersistApproval(
        string configPath,
        string packageKey,
        string kindKey,
        long actualBytesOrCount,
        TextWriter warningOutput)
    {
        string? tempPath = null;
        try
        {
            string fullPath = Path.GetFullPath(configPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Dictionary<string, Dictionary<string, long>> store = LoadApprovalStore(fullPath);
            SetApprovedThreshold(store, packageKey, kindKey, actualBytesOrCount);

            tempPath = $"{fullPath}.tmp.{Guid.NewGuid():N}";
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", StoreSchemaVersion);
                writer.WriteStartObject("packages");
                foreach (KeyValuePair<string, Dictionary<string, long>> pkg in store.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject(pkg.Key);
                    foreach (KeyValuePair<string, long> limit in pkg.Value.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                    {
                        writer.WriteNumber(limit.Key, limit.Value);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.Flush();
                fs.Flush();
            }

            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = null;
        }
        catch (Exception ex)
        {
            warningOutput.WriteLine($"[hypera] Warning: failed to persist limit approval to '{configPath}': {ex.Message}");
        }
        finally
        {
            if (tempPath is not null)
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
                    // Ignore cleanup errors.
                }
            }
        }
    }
}
