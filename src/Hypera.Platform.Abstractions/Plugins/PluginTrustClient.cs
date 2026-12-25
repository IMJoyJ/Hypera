using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hypera.Localization;
using Hypera.Plugins;
using Hypera.VirtualFs;

namespace Hypera.Platform.Plugins;

public sealed record PluginTrustClientOptions
{
    /// <summary>Base URL of the trust service (e.g. <c>https://era.duels.link/plugin-trust</c>), or null to disable network refresh.</summary>
    public string? ServiceBaseUrl { get; init; } = OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl();

    /// <summary>Directory storing <c>trust-bundle.json</c>, <c>trust-state.json</c>, and <c>keys/*.pub</c>.</summary>
    public string CacheDirectory { get; init; } = OfficialPluginTrustDefaults.ResolveDefaultCacheDirectory();

    /// <summary>Pinned ML-DSA-87 root public keys trusted to verify trust documents.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> RootPublicKeys { get; init; } = OfficialPluginTrustDefaults.GetPinnedRootPublicKeys();

    /// <summary>Optional bundled floor trust document used when no cached document or mark exists yet.</summary>
    public ReadOnlyMemory<byte>? FloorTrustDocument { get; init; } = OfficialPluginTrustDefaults.GetBundledFloorTrustDocument();

    /// <summary>Optional additional local author public keys attached to every opened bundle.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> AdditionalAuthorPublicKeys { get; init; } = [];

    /// <summary>Optional injected <see cref="HttpClient"/> (caller retains ownership if provided).</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Optional time provider for deterministic testing.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

public sealed record PluginTrustLocalSnapshot(
    PluginTrustBundle? Bundle,
    PluginTrustMark? Mark,
    string? ETag,
    bool NeedsRefresh,
    bool IsStale,
    DateTimeOffset MonotonicNowUtc,
    string? Warning);

public sealed record PluginTrustRefreshResult(
    bool Updated,
    bool NotModified,
    bool Skipped,
    PluginTrustBundle? Bundle,
    PluginTrustMark? Mark,
    string? ETag,
    bool IsStale,
    string? Warning);

/// <summary>
/// Section-8 compliant client for Hypera's plugin trust service:
/// conditional <c>If-None-Match</c>/<c>304</c> refreshes, rollback-proof monotonic <see cref="PluginTrustMark"/>
/// persistence, monotonic clock floor, exponential failure backoff, automatic on-demand <c>/v1/keys/{keyId}</c>
/// hydration for <see cref="PluginTrustState.Unverifiable"/> plugins, and non-blocking offline staleness warnings.
/// </summary>
public sealed class PluginTrustClient : IDisposable
{
    private const string BundleFileName = "trust-bundle.json";
    private const string StateFileName = "trust-state.json";
    private const string KeysDirName = "keys";
    private const int MaxKeyBytes = HepPqcSigner.MlDsa87PublicKeyBytes;

    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private sealed record StoredTrustState(
        string Issuer,
        long Version,
        string Digest,
        DateTimeOffset IssuedAt,
        string? ETag,
        DateTimeOffset LastNowUtc,
        DateTimeOffset? LastRefreshAttemptUtc,
        int ConsecutiveFailures,
        DateTimeOffset? NextRetryAfterUtc);

    private readonly PluginTrustClientOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly object _sync = new();

    private string BundlePath => Path.Combine(_options.CacheDirectory, BundleFileName);
    private string StatePath => Path.Combine(_options.CacheDirectory, StateFileName);
    private string KeysDirectory => Path.Combine(_options.CacheDirectory, KeysDirName);

    public PluginTrustClient(PluginTrustClientOptions? options = null)
    {
        _options = options ?? new PluginTrustClientOptions();
        if (_options.HttpClient is not null)
        {
            _http = _options.HttpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(15),
            };
            _ownsHttp = true;
        }
    }

    public string? ServiceBaseUrl => string.IsNullOrWhiteSpace(_options.ServiceBaseUrl)
        ? null
        : _options.ServiceBaseUrl.TrimEnd('/');

    /// <summary>
    /// Synchronously loads the verified cached (or bundled floor) trust bundle without performing network I/O.
    /// Never blocks offline play; stale bundles surface a warning while preserving evaluated trust states.
    /// </summary>
    public PluginTrustLocalSnapshot LoadLocal()
    {
        lock (_sync)
        {
            StoredTrustState? state = TryReadState();
            PluginTrustMark? storedMark = state is null
                ? null
                : new PluginTrustMark(state.Issuer, state.Version, state.Digest, state.IssuedAt);

            PluginTrustBundle? bundle = null;
            string? warning = null;

            // 1. Try cached trust-bundle.json against stored mark (preventing downgrade/tampering)
            if (File.Exists(BundlePath))
            {
                try
                {
                    byte[] cachedBytes = File.ReadAllBytes(BundlePath);
                    PluginTrustLoadResult loaded = PluginTrustBundle.Open(cachedBytes, _options.RootPublicKeys, storedMark);
                    if (loaded.Bundle is not null)
                    {
                        bundle = loaded.Bundle;
                    }
                    else if (loaded.Problem is { } problem)
                    {
                        warning = $"Cached trust bundle rejected ({problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}).";
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warning = $"Could not read cached trust bundle: {ex.Message}";
                }
            }

            // 2. Fall back to bundled floor document if no valid cached bundle exists (Section 8 Rule 4)
            if (bundle is null && _options.FloorTrustDocument is { Length: > 0 } floorBytes)
            {
                PluginTrustLoadResult floorLoad = PluginTrustBundle.Open(floorBytes, _options.RootPublicKeys, storedMark);
                if (floorLoad.Bundle is not null)
                {
                    bundle = floorLoad.Bundle;
                    if (storedMark is null)
                    {
                        storedMark = bundle.Mark;
                        DateTimeOffset initialNow = ComputeMonotonicNow(storedMark, null);
                        TrySaveBundleAndStateAtomic(
                            floorBytes.ToArray(),
                            new StoredTrustState(
                                storedMark.Issuer,
                                storedMark.Version,
                                storedMark.Digest,
                                storedMark.IssuedAt,
                                ETag: null,
                                LastNowUtc: initialNow,
                                LastRefreshAttemptUtc: null,
                                ConsecutiveFailures: 0,
                                NextRetryAfterUtc: null));
                    }
                }
                else if (storedMark is not null && floorLoad.Problem is { Code: "HPX1312" })
                {
                    // Stored mark is newer than the bundled floor (e.g., cache bundle deleted while mark kept per Rule 4).
                    // Keep the mark intact and report that a network refresh is needed rather than downgrading!
                    warning = CombineWarnings(
                        warning,
                        $"Trust bundle cache is missing while version {storedMark.Version} mark is pinned; waiting for refresh.");
                }
                else if (floorLoad.Problem is { } floorProblem)
                {
                    warning = CombineWarnings(
                        warning,
                        $"Bundled floor trust document failed verification ({floorProblem.Code}: {floorProblem.FormatMessage(HyperaLocalizer.Default)}).");
                }
            }

            if (bundle is not null)
            {
                bundle = AttachLocalKeys(bundle);
            }

            DateTimeOffset monotonicNow = ComputeMonotonicNow(bundle?.Mark ?? storedMark, state?.LastNowUtc);
            if (state is not null && monotonicNow > state.LastNowUtc)
            {
                TryWriteStateAtomic(state with { LastNowUtc = monotonicNow });
            }

            bool needsRefresh = bundle is null || bundle.NeedsRefresh(monotonicNow);
            bool isStale = bundle is not null && bundle.IsStale(monotonicNow);
            if (isStale)
            {
                warning = CombineWarnings(
                    warning,
                    $"Plugin trust data expired at {bundle!.ExpiresAt:yyyy-MM-ddTHH:mm:ssZ}; offline verification continues with cached data.");
            }

            return new PluginTrustLocalSnapshot(
                bundle,
                bundle?.Mark ?? storedMark,
                state?.ETag,
                needsRefresh,
                isStale,
                monotonicNow,
                warning);
        }
    }

    /// <summary>
    /// Refreshes the trust document from <c>{ServiceBaseUrl}/v1/trust</c> using <c>If-None-Match</c>,
    /// honoring rate limits, failure backoff, and strict rollback protection via <see cref="PluginTrustMark"/>.
    /// Sends zero user, game, or plugin identifying information.
    /// </summary>
    public async Task<PluginTrustRefreshResult> RefreshAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        PluginTrustLocalSnapshot local = LoadLocal();
        string? baseUrl = ServiceBaseUrl;
        if (baseUrl is null)
        {
            return new PluginTrustRefreshResult(
                Updated: false,
                NotModified: false,
                Skipped: true,
                local.Bundle,
                local.Mark,
                local.ETag,
                local.IsStale,
                local.Warning);
        }

        StoredTrustState? state = TryReadState();
        DateTimeOffset nowUtc = _options.TimeProvider.GetUtcNow();

        if (!force)
        {
            if (state?.NextRetryAfterUtc is { } retryAfter && nowUtc < retryAfter)
            {
                return new PluginTrustRefreshResult(false, false, Skipped: true, local.Bundle, local.Mark, local.ETag, local.IsStale, local.Warning);
            }

            if (!local.NeedsRefresh
                && state?.LastRefreshAttemptUtc is { } lastAttempt
                && nowUtc - lastAttempt < MinRefreshInterval)
            {
                return new PluginTrustRefreshResult(false, false, Skipped: true, local.Bundle, local.Mark, local.ETag, local.IsStale, local.Warning);
            }
        }

        string url = $"{baseUrl}/v1/trust";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(local.ETag) && local.Bundle is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", local.ETag);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            RecordFailure(state, local.Mark, nowUtc);
            return new PluginTrustRefreshResult(
                false,
                false,
                Skipped: false,
                local.Bundle,
                local.Mark,
                local.ETag,
                local.IsStale,
                CombineWarnings(local.Warning, $"Trust refresh failed ({ex.Message}); continuing with cached data."));
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                string? newEtag = ReadETag(response) ?? local.ETag;
                lock (_sync)
                {
                    if (state is not null)
                    {
                        DateTimeOffset mono = ComputeMonotonicNow(local.Mark, state.LastNowUtc);
                        TryWriteStateAtomic(state with
                        {
                            ETag = newEtag,
                            LastNowUtc = mono,
                            LastRefreshAttemptUtc = nowUtc,
                            ConsecutiveFailures = 0,
                            NextRetryAfterUtc = null,
                        });
                    }
                }

                return new PluginTrustRefreshResult(false, NotModified: true, Skipped: false, local.Bundle, local.Mark, newEtag, local.IsStale, local.Warning);
            }

            if (!response.IsSuccessStatusCode)
            {
                RecordFailure(state, local.Mark, nowUtc);
                return new PluginTrustRefreshResult(
                    false,
                    false,
                    Skipped: false,
                    local.Bundle,
                    local.Mark,
                    local.ETag,
                    local.IsStale,
                    CombineWarnings(local.Warning, $"Trust service returned HTTP {(int)response.StatusCode}; continuing with cached data."));
            }

            byte[] downloaded = await ReadBoundedAsync(response.Content, PluginTrustBundle.MaxBytes, cancellationToken);
            string? etag = ReadETag(response);

            lock (_sync)
            {
                StoredTrustState? latestState = TryReadState();
                PluginTrustMark? latestMark = latestState is null
                    ? local.Mark
                    : new PluginTrustMark(latestState.Issuer, latestState.Version, latestState.Digest, latestState.IssuedAt);

                PluginTrustLoadResult opened = PluginTrustBundle.Open(downloaded, _options.RootPublicKeys, latestMark);
                if (opened.Bundle is null)
                {
                    RecordFailureLocked(latestState, latestMark, nowUtc);
                    string problemMsg = opened.Problem is { } diag
                        ? $"{diag.Code}: {diag.FormatMessage(HyperaLocalizer.Default)}"
                        : "Invalid trust document";
                    return new PluginTrustRefreshResult(
                        false,
                        false,
                        Skipped: false,
                        local.Bundle,
                        local.Mark,
                        local.ETag,
                        local.IsStale,
                        CombineWarnings(local.Warning, $"Downloaded trust document rejected ({problemMsg}); keeping stored copy."));
                }

                PluginTrustBundle bundle = AttachLocalKeys(opened.Bundle);
                DateTimeOffset monoNow = ComputeMonotonicNow(bundle.Mark, latestState?.LastNowUtc);
                var updatedState = new StoredTrustState(
                    bundle.Mark.Issuer,
                    bundle.Mark.Version,
                    bundle.Mark.Digest,
                    bundle.Mark.IssuedAt,
                    etag,
                    monoNow,
                    nowUtc,
                    ConsecutiveFailures: 0,
                    NextRetryAfterUtc: null);

                TrySaveBundleAndStateAtomic(downloaded, updatedState);
                bool isStale = bundle.IsStale(monoNow);
                string? warning = isStale
                    ? $"Plugin trust data expired at {bundle.ExpiresAt:yyyy-MM-ddTHH:mm:ssZ}."
                    : null;

                return new PluginTrustRefreshResult(
                    Updated: true,
                    NotModified: false,
                    Skipped: false,
                    bundle,
                    bundle.Mark,
                    etag,
                    isStale,
                    warning);
            }
        }
    }

    /// <summary>
    /// Section 8 Rule 5: fetches <c>/v1/keys/{keyId}</c> for every plugin that currently evaluates as
    /// <see cref="PluginTrustState.Unverifiable"/>, checks <c>SHA-512(bytes) == keyId</c>, caches the raw key,
    /// and returns the hydrated <see cref="PluginTrustBundle"/>.
    /// </summary>
    public async Task<PluginTrustBundle> HydrateMissingKeysAsync(
        PluginTrustBundle bundle,
        IEnumerable<PluginPackage> packages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(packages);

        string? baseUrl = ServiceBaseUrl;
        PluginTrustBundle current = AttachLocalKeys(bundle);
        var fetched = new HashSet<string>(StringComparer.Ordinal);

        foreach (PluginPackage pkg in packages)
        {
            PluginTrust trust = current.Evaluate(pkg);
            if (trust.State != PluginTrustState.Unverifiable || pkg.Signature is not { } sig)
            {
                continue;
            }

            string keyId = sig.KeyId;
            if (!IsLowerSha512Hex(keyId) || !fetched.Add(keyId))
            {
                continue;
            }

            string localKeyPath = Path.Combine(KeysDirectory, $"{keyId}.pub");
            if (TryReadValidatedKey(localKeyPath, keyId, out byte[] cachedKey))
            {
                current = current.WithPublicKey(cachedKey);
                continue;
            }

            if (baseUrl is null)
            {
                continue;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/keys/{keyId}");
                using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                byte[] keyBytes = await ReadBoundedAsync(resp.Content, MaxKeyBytes, cancellationToken);
                if (keyBytes.Length == MaxKeyBytes && string.Equals(HepPqcSigner.ComputeKeyId(keyBytes), keyId, StringComparison.Ordinal))
                {
                    TryWriteAtomic(localKeyPath, keyBytes);
                    current = current.WithPublicKey(keyBytes);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidDataException && !cancellationToken.IsCancellationRequested)
            {
                // Best-effort offline tolerance: leave plugin Unverifiable without crashing.
            }
        }

        return current;
    }

    private PluginTrustBundle AttachLocalKeys(PluginTrustBundle bundle)
    {
        PluginTrustBundle resolved = bundle;
        foreach (ReadOnlyMemory<byte> extra in _options.AdditionalAuthorPublicKeys)
        {
            if (extra.Length > 0)
            {
                resolved = resolved.WithPublicKey(extra.Span);
            }
        }

        if (Directory.Exists(KeysDirectory))
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(KeysDirectory, "*.pub"))
                {
                    string expectedKeyId = Path.GetFileNameWithoutExtension(file);
                    if (TryReadValidatedKey(file, expectedKeyId, out byte[] keyBytes))
                    {
                        resolved = resolved.WithPublicKey(keyBytes);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore transient filesystem errors when scanning optional key cache.
            }
        }

        return resolved;
    }

    private DateTimeOffset ComputeMonotonicNow(PluginTrustMark? mark, DateTimeOffset? storedLastNow)
    {
        DateTimeOffset now = _options.TimeProvider.GetUtcNow();
        if (mark is not null && mark.IssuedAt > now)
        {
            now = mark.IssuedAt;
        }

        if (storedLastNow is { } prev && prev > now)
        {
            now = prev;
        }

        return now;
    }

    private void RecordFailure(StoredTrustState? state, PluginTrustMark? mark, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            RecordFailureLocked(TryReadState() ?? state, mark, nowUtc);
        }
    }

    private void RecordFailureLocked(StoredTrustState? state, PluginTrustMark? mark, DateTimeOffset nowUtc)
    {
        if (state is null && mark is null)
        {
            return;
        }

        int failures = (state?.ConsecutiveFailures ?? 0) + 1;
        double multiplier = Math.Pow(2, Math.Min(failures - 1, 10));
        TimeSpan delay = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, (long)(InitialBackoff.Ticks * multiplier)));
        DateTimeOffset monoNow = ComputeMonotonicNow(mark, state?.LastNowUtc);

        StoredTrustState next = state is not null
            ? state with
            {
                LastNowUtc = monoNow,
                LastRefreshAttemptUtc = nowUtc,
                ConsecutiveFailures = failures,
                NextRetryAfterUtc = nowUtc + delay,
            }
            : new StoredTrustState(
                mark!.Issuer,
                mark.Version,
                mark.Digest,
                mark.IssuedAt,
                ETag: null,
                LastNowUtc: monoNow,
                LastRefreshAttemptUtc: nowUtc,
                ConsecutiveFailures: failures,
                NextRetryAfterUtc: nowUtc + delay);

        TryWriteStateAtomic(next);
    }

    private StoredTrustState? TryReadState()
    {
        if (!File.Exists(StatePath))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(StatePath, Encoding.UTF8);
            StoredTrustState? parsed = JsonSerializer.Deserialize<StoredTrustState>(json, StateJsonOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Issuer) || parsed.Version <= 0 || string.IsNullOrWhiteSpace(parsed.Digest))
            {
                return null;
            }

            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private void TrySaveBundleAndStateAtomic(byte[] bundleBytes, StoredTrustState state)
    {
        if (TryWriteAtomic(BundlePath, bundleBytes))
        {
            TryWriteStateAtomic(state);
        }
    }

    private void TryWriteStateAtomic(StoredTrustState state)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, StateJsonOptions));
        TryWriteAtomic(StatePath, jsonBytes);
    }

    private static bool TryWriteAtomic(string path, byte[] bytes)
    {
        string tmp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
            }

            return false;
        }
    }

    private static bool TryReadValidatedKey(string path, string expectedKeyId, out byte[] keyBytes)
    {
        keyBytes = [];
        if (!File.Exists(path) || !IsLowerSha512Hex(expectedKeyId))
        {
            return false;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length != MaxKeyBytes)
            {
                return false;
            }

            if (!string.Equals(HepPqcSigner.ComputeKeyId(raw), expectedKeyId, StringComparison.Ordinal))
            {
                return false;
            }

            keyBytes = raw;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Response exceeded maximum allowed {maxBytes} bytes.");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static string? ReadETag(HttpResponseMessage response) =>
        response.Headers.ETag?.ToString()
        ?? (response.Headers.TryGetValues("ETag", out IEnumerable<string>? values) ? values.FirstOrDefault() : null);

    private static bool IsLowerSha512Hex(string value) =>
        value.Length == SHA512.HashSizeInBytes * 2 && value.All(char.IsAsciiHexDigitLower);

    private static string? CombineWarnings(string? first, string? second) =>
        string.IsNullOrWhiteSpace(first)
            ? second
            : string.IsNullOrWhiteSpace(second)
                ? first
                : $"{first} | {second}";

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
