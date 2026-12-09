using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hypera.VirtualFs;

namespace Hypera.Standalone;

/// <summary>
/// Persists user-approved soft resource-limit thresholds per package alongside the Standalone
/// host configuration directory (<c>hypera.large-package-approvals.json</c>).
/// Entries are keyed by <see cref="ResourceLimitPromptContext.PackageFingerprint"/> when available
/// (CNSA 2.0 SHA-512 trailer digest for <c>.hep</c> v2), falling back to the normalized full path
/// for <c>.hep</c> v1 or standalone <c>.heb</c> files.
/// </summary>
internal static class PackageSoftLimitApprovalStore
{
    public const string StoreFileName = "hypera.large-package-approvals.json";
    private const int CurrentSchemaVersion = 1;
    private const string VersionKey = "version";
    private const string PackagesKey = "packages";
    private const string LimitsKey = "limits";
    private const string UpdatedUtcKey = "updatedUtc";

    private static readonly Lock s_sync = new();
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonDocumentOptions s_readDocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
    private static readonly JsonNodeOptions s_nodeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };
    private static readonly JsonSerializerOptions s_writeIndentedOptions = new()
    {
        WriteIndented = true,
    };

    public static string ResolveFilePath(string? configFilePath, string? fallbackDirectory = null)
    {
        string? dir = null;
        if (!string.IsNullOrWhiteSpace(configFilePath))
        {
            dir = Path.GetDirectoryName(Path.GetFullPath(configFilePath));
        }

        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = !string.IsNullOrWhiteSpace(fallbackDirectory)
                ? Path.GetFullPath(fallbackDirectory)
                : AppContext.BaseDirectory;
        }

        return Path.Combine(dir, StoreFileName);
    }

    public static string ResolvePackageKey(ResourceLimitPromptContext context, string? fallbackTargetPath = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrWhiteSpace(context.PackageFingerprint))
        {
            return "fingerprint:" + context.PackageFingerprint.Trim().ToLowerInvariant();
        }

        string? rawPath = !string.IsNullOrWhiteSpace(context.PackagePath)
            ? context.PackagePath
            : !string.IsNullOrWhiteSpace(fallbackTargetPath)
                ? fallbackTargetPath
                : context.EntryPath;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return "path:unknown";
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(rawPath.Trim());
        }
        catch
        {
            normalized = rawPath.Trim();
        }

        string? root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root) || !string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        if (OperatingSystem.IsWindows())
        {
            normalized = normalized.ToLowerInvariant();
        }

        return "path:" + normalized;
    }

    public static bool IsApproved(
        string? storeFilePath,
        ResourceLimitPromptContext context,
        string? fallbackTargetPath = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(storeFilePath))
        {
            return false;
        }

        string packageKey = ResolvePackageKey(context, fallbackTargetPath);
        string limitKey = context.Kind.ToString();

        lock (s_sync)
        {
            if (!File.Exists(storeFilePath))
            {
                return false;
            }

            try
            {
                string json = File.ReadAllText(storeFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return false;
                }

                using JsonDocument doc = JsonDocument.Parse(json, s_readDocOptions);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (!TryGetPropertyIgnoreCase(doc.RootElement, PackagesKey, out JsonElement packagesElem) ||
                    packagesElem.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (!TryGetPropertyByPackageKey(packagesElem, packageKey, out JsonElement pkgElem) ||
                    pkgElem.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (!TryGetPropertyIgnoreCase(pkgElem, LimitsKey, out JsonElement limitsElem) ||
                    limitsElem.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (TryGetPropertyIgnoreCase(limitsElem, limitKey, out JsonElement thresholdElem) &&
                    thresholdElem.ValueKind == JsonValueKind.Number &&
                    thresholdElem.TryGetInt64(out long approvedThreshold))
                {
                    return approvedThreshold >= context.ActualBytesOrCount;
                }

                return false;
            }
            catch
            {
                // Corrupt or unreadable approval store fails safe (re-prompts user).
                return false;
            }
        }
    }

    public static bool TryRememberApproval(
        string? storeFilePath,
        ResourceLimitPromptContext context,
        string? fallbackTargetPath = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(storeFilePath))
        {
            return false;
        }

        string packageKey = ResolvePackageKey(context, fallbackTargetPath);
        string limitKey = context.Kind.ToString();

        lock (s_sync)
        {
            try
            {
                string fullPath = Path.GetFullPath(storeFilePath);
                string? parentDir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                JsonObject root = ReadOrCreateRootObject(fullPath);
                root[VersionKey] = CurrentSchemaVersion;

                if (root[PackagesKey] is not JsonObject packages)
                {
                    packages = new JsonObject();
                    root[PackagesKey] = packages;
                }

                JsonObject? pkgObj = FindPackageObject(packages, packageKey);
                if (pkgObj is null)
                {
                    pkgObj = new JsonObject();
                    packages[packageKey] = pkgObj;
                }

                if (pkgObj[LimitsKey] is not JsonObject limits)
                {
                    limits = new JsonObject();
                    pkgObj[LimitsKey] = limits;
                }

                long existingThreshold = 0L;
                if (limits[limitKey] is JsonValue existingVal && existingVal.TryGetValue(out long parsed))
                {
                    existingThreshold = parsed;
                }

                limits[limitKey] = Math.Max(existingThreshold, context.ActualBytesOrCount);
                pkgObj[UpdatedUtcKey] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                string outputJson = root.ToJsonString(s_writeIndentedOptions);
                WriteAtomicUtf8(fullPath, outputJson);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private static JsonObject ReadOrCreateRootObject(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return new JsonObject();
        }

        try
        {
            string existing = File.ReadAllText(fullPath, Encoding.UTF8);
            if (JsonNode.Parse(existing, s_nodeOptions, s_readDocOptions) is JsonObject obj)
            {
                return obj;
            }
        }
        catch
        {
            // Ignore malformed JSON on write and overwrite cleanly.
        }

        return new JsonObject();
    }

    private static JsonObject? FindPackageObject(JsonObject packages, string packageKey)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (KeyValuePair<string, JsonNode?> kv in packages)
        {
            if (string.Equals(kv.Key, packageKey, cmp) && kv.Value is JsonObject obj)
            {
                return obj;
            }
        }

        return null;
    }

    private static bool TryGetPropertyByPackageKey(JsonElement obj, string packageKey, out JsonElement value)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, packageKey, cmp))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static void WriteAtomicUtf8(string fullPath, string json)
    {
        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, s_utf8NoBom);
            File.Move(tempPath, fullPath, overwrite: true);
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
            }

            throw;
        }
    }
}
