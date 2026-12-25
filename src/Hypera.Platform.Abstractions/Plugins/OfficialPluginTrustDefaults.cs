using System.Reflection;
using Hypera.Plugins;
using Hypera.VirtualFs;

namespace Hypera.Platform.Plugins;

/// <summary>
/// Default public trust-service routing and pinned verification material for Hypera outer hosts.
/// <para>
/// Contains ONLY public cryptographic verification material (the 2,592-byte ML-DSA-87 root public key,
/// its SHA-512 <c>KeyId</c>, the public service base URL, and the signed v1 floor trust document).
/// All defaults can be overridden for self-hosting or disabled entirely via <c>HYPERA_TRUST_URL=off</c>.
/// </para>
/// </summary>
public static class OfficialPluginTrustDefaults
{
    public const string DefaultServiceBaseUrl = "https://era.duels.link/plugin-trust";
    public const string DefaultIssuer = "era.duels.link";

    public const string PrimaryRootKeyId =
        "23b84d7a55e3672a3027f748e7f08afd6d3f44b1f0d998e5dcf6418ec64b16142bef9a592a677c17b4d6eb701d57e13850bc4643cb5dec8d46e0e185f32989ac";

    public const string TrustUrlEnvironmentVariable = "HYPERA_TRUST_URL";
    public const string TrustCacheDirEnvironmentVariable = "HYPERA_TRUST_CACHE_DIR";

    private const string RootKeyResourceName = "Hypera.Platform.Resources.official-root-key-1.pub";
    private const string FloorBundleResourceName = "Hypera.Platform.Resources.official-trust-floor-v1.json";

    private static readonly Lazy<byte[]> CachedRootKey = new(LoadPinnedRootKey);
    private static readonly Lazy<byte[]> CachedFloorBundle = new(LoadFloorBundle);

    public static ReadOnlyMemory<byte> GetPinnedRootPublicKey() => CachedRootKey.Value;

    public static IReadOnlyList<ReadOnlyMemory<byte>> GetPinnedRootPublicKeys() => [CachedRootKey.Value];

    public static ReadOnlyMemory<byte> GetBundledFloorTrustDocument() => CachedFloorBundle.Value;

    public static PluginTrustLoadResult OpenBundledFloorBundle(PluginTrustMark? newest = null) =>
        PluginTrustBundle.Open(CachedFloorBundle.Value, GetPinnedRootPublicKeys(), newest);

    /// <summary>
    /// Resolves the effective plugin trust service base URL from explicit configuration, the
    /// <c>HYPERA_TRUST_URL</c> environment variable, or <see cref="DefaultServiceBaseUrl"/>.
    /// Returns <see langword="null"/> when explicitly disabled (<c>off</c>, <c>none</c>, or <c>disabled</c>).
    /// </summary>
    public static string? ResolveConfiguredBaseUrl(string? explicitOverride = null)
    {
        string? raw = !string.IsNullOrWhiteSpace(explicitOverride)
            ? explicitOverride.Trim()
            : Environment.GetEnvironmentVariable(TrustUrlEnvironmentVariable)?.Trim();

        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultServiceBaseUrl;
        }

        if (raw.Equals("off", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("none", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("disabled", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return raw.TrimEnd('/');
    }

    public static string ResolveDefaultCacheDirectory()
    {
        string? envDir = Environment.GetEnvironmentVariable(TrustCacheDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.GetFullPath(envDir.Trim());
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "Hypera", "trust");
        }

        return Path.Combine(Path.GetTempPath(), "hypera-trust-cache");
    }

    private static byte[] LoadPinnedRootKey()
    {
        byte[] bytes = ReadEmbeddedResource(RootKeyResourceName);
        if (bytes.Length != HepPqcSigner.MlDsa87PublicKeyBytes)
        {
            throw new InvalidDataException($"Embedded root public key has unexpected length {bytes.Length}.");
        }

        string computedId = HepPqcSigner.ComputeKeyId(bytes);
        if (!string.Equals(computedId, PrimaryRootKeyId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Embedded root public key KeyId does not match PrimaryRootKeyId.");
        }

        return bytes;
    }

    private static byte[] LoadFloorBundle() => ReadEmbeddedResource(FloorBundleResourceName);

    private static byte[] ReadEmbeddedResource(string resourceName)
    {
        Assembly asm = typeof(OfficialPluginTrustDefaults).Assembly;
        using Stream stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded trust resource '{resourceName}'.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
