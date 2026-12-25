using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class PluginTrustClientTests
{
    [Fact]
    public void OfficialDefaults_OpenBundledFloorBundle_And_RespectUrlOverrides()
    {
        ReadOnlyMemory<byte> rootKey = OfficialPluginTrustDefaults.GetPinnedRootPublicKey();
        Assert.Equal(HepPqcSigner.MlDsa87PublicKeyBytes, rootKey.Length);
        Assert.Equal(OfficialPluginTrustDefaults.PrimaryRootKeyId, HepPqcSigner.ComputeKeyId(rootKey.Span));

        PluginTrustLoadResult floor = OfficialPluginTrustDefaults.OpenBundledFloorBundle();
        Assert.Null(floor.Problem);
        Assert.NotNull(floor.Bundle);
        Assert.Equal(OfficialPluginTrustDefaults.DefaultIssuer, floor.Bundle!.Mark.Issuer);
        Assert.True(floor.Bundle.Mark.Version >= 1);

        Assert.Equal("https://era.duels.link/plugin-trust", OfficialPluginTrustDefaults.DefaultServiceBaseUrl);
        Assert.Equal("https://custom.example/trust", OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl("https://custom.example/trust/"));
        Assert.Null(OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl("off"));
        Assert.Null(OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl("none"));
        Assert.Null(OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl("disabled"));
    }

    [Fact]
    public async Task PluginTrustClient_Refresh304_RollbackProtection_MarkSurvival_MonotonicClock_And_KeyHydration()
    {
        string cacheDir = Path.Combine(Path.GetTempPath(), $"hypera-trust-client-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);
        try
        {
            HepPqcKeyPair root = HepPqcSigner.GenerateKeyPair();
            HepPqcKeyPair author = HepPqcSigner.GenerateKeyPair();

            var fakeTime = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero));
            byte[] docV1 = BuildSignedTrustDocument(root, "mock.issuer", version: 1, fakeTime.GetUtcNow(), authorKeyId: null);
            byte[] docV2 = BuildSignedTrustDocument(root, "mock.issuer", version: 2, fakeTime.GetUtcNow().AddHours(1), authorKeyId: author.KeyId);

            // Build a signed .hpx by author (with non-inline key in v2 so Evaluate starts Unverifiable!)
            PluginPackage signedPkg = BuildSignedPackage("alice.demo", "1.0.0", author);

            var handler = new StubTrustHandler();
            handler.TrustResponses.Enqueue(new StubResponse(HttpStatusCode.OK, docV2, "\"v2-etag\""));
            handler.TrustResponses.Enqueue(new StubResponse(HttpStatusCode.NotModified, [], "\"v2-etag\""));
            handler.TrustResponses.Enqueue(new StubResponse(HttpStatusCode.OK, docV1, "\"v1-downgrade\"")); // rollback attempt!
            handler.TrustResponses.Enqueue(new StubResponse(HttpStatusCode.InternalServerError, [], null));
            handler.KeyResponses[author.KeyId] = author.PublicKey;

            using var http = new HttpClient(handler);
            using var client = new PluginTrustClient(new PluginTrustClientOptions
            {
                ServiceBaseUrl = "https://trust.test/plugin-trust",
                CacheDirectory = cacheDir,
                RootPublicKeys = [root.PublicKey],
                FloorTrustDocument = docV1,
                HttpClient = http,
                TimeProvider = fakeTime,
            });

            // 1. Initial LoadLocal uses floor v1 and pins mark v1
            PluginTrustLocalSnapshot initial = client.LoadLocal();
            Assert.NotNull(initial.Bundle);
            Assert.Equal(1, initial.Bundle!.Mark.Version);
            Assert.False(initial.IsStale);

            // 2. Refresh upgrades cleanly to v2
            PluginTrustRefreshResult r1 = await client.RefreshAsync(force: true);
            Assert.True(r1.Updated);
            Assert.False(r1.NotModified);
            Assert.Equal(2, r1.Bundle!.Mark.Version);
            Assert.Equal("\"v2-etag\"", r1.ETag);

            // 3. Second refresh sends If-None-Match and treats 304 as fresh!
            PluginTrustRefreshResult r2 = await client.RefreshAsync(force: true);
            Assert.False(r2.Updated);
            Assert.True(r2.NotModified);
            Assert.Equal("\"v2-etag\"", handler.LastIfNoneMatch);

            // 4. Key hydration fetches /v1/keys/{keyId} for Unverifiable package and flips it to Verified!
            Assert.Equal(PluginTrustState.Unverifiable, r2.Bundle!.Evaluate(signedPkg).State);
            PluginTrustBundle hydrated = await client.HydrateMissingKeysAsync(r2.Bundle, [signedPkg]);
            Assert.Equal(PluginTrustState.Verified, hydrated.Evaluate(signedPkg).State);
            Assert.Equal("Alice", hydrated.Evaluate(signedPkg).Author?.Name);

            // 5. Downgrade attack (server sends v1 after v2 seen) is REJECTED, keeping v2!
            PluginTrustRefreshResult r3 = await client.RefreshAsync(force: true);
            Assert.False(r3.Updated);
            Assert.Equal(2, r3.Bundle!.Mark.Version);
            Assert.Contains("HPX1312", r3.Warning, StringComparison.Ordinal);

            // 6. HTTP 500 triggers failure backoff (subsequent non-forced refresh is skipped!)
            PluginTrustRefreshResult r4 = await client.RefreshAsync(force: true);
            Assert.False(r4.Updated);
            PluginTrustRefreshResult r5 = await client.RefreshAsync(force: false);
            Assert.True(r5.Skipped);

            // 7. Monotonic clock floor: advancing past ExpiresAt marks IsStale, and turning clock BACK cannot un-stale it!
            fakeTime.SetUtcNow(new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));
            PluginTrustLocalSnapshot staleSnap = client.LoadLocal();
            Assert.True(staleSnap.IsStale);
            Assert.NotNull(staleSnap.Bundle); // Never blocks offline play!
            Assert.Contains("expired", staleSnap.Warning, StringComparison.OrdinalIgnoreCase);

            fakeTime.SetUtcNow(new DateTimeOffset(2026, 12, 26, 2, 0, 0, TimeSpan.Zero));
            PluginTrustLocalSnapshot clockTurnedBack = client.LoadLocal();
            Assert.True(clockTurnedBack.IsStale); // Monotonic floor defeated clock rollback!

            // 8. Rule 4: deleting trust-bundle.json keeps trust-state.json mark (refuses floor v1 downgrade!)
            File.Delete(Path.Combine(cacheDir, "trust-bundle.json"));
            PluginTrustLocalSnapshot afterBundleDelete = client.LoadLocal();
            Assert.Null(afterBundleDelete.Bundle);
            Assert.NotNull(afterBundleDelete.Mark);
            Assert.Equal(2, afterBundleDelete.Mark!.Version);
            Assert.True(afterBundleDelete.NeedsRefresh);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
            }
        }
    }

    private static byte[] BuildSignedTrustDocument(
        HepPqcKeyPair root,
        string issuer,
        long version,
        DateTimeOffset issuedAt,
        string? authorKeyId)
    {
        string issued = issuedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string refresh = issuedAt.AddDays(1).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string expires = issuedAt.AddDays(30).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        string authorsJson = authorKeyId is null
            ? "[]"
            : $$"""[{"id":"alice","name":"Alice","namespaces":["alice"],"keys":[{"keyId":"{{authorKeyId}}"}]}]""";

        string payloadJson = $$"""
            {
              "format": 1,
              "issuer": "{{issuer}}",
              "version": {{version}},
              "issuedAt": "{{issued}}",
              "refreshAfter": "{{refresh}}",
              "expiresAt": "{{expires}}",
              "authors": {{authorsJson}},
              "revocations": []
            }
            """;

        byte[] payload = Encoding.UTF8.GetBytes(payloadJson);
        string paePrefix = string.Create(
            CultureInfo.InvariantCulture,
            $"DSSEv1 {PluginTrustBundle.PayloadType.Length} {PluginTrustBundle.PayloadType} {payload.Length} ");
        byte[] pae = [.. Encoding.ASCII.GetBytes(paePrefix), .. payload];
        byte[] sig = HepPqcSigner.Sign(pae, root.PrivateKey, PluginTrustBundle.SignatureContext);

        string envelope = JsonSerializer.Serialize(new
        {
            payloadType = PluginTrustBundle.PayloadType,
            payload = Convert.ToBase64String(payload),
            signatures = new[]
            {
                new { keyid = root.KeyId, sig = Convert.ToBase64String(sig) },
            },
        });
        return Encoding.UTF8.GetBytes(envelope);
    }

    private static PluginPackage BuildSignedPackage(string id, string version, HepPqcKeyPair authorKey)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera-trust-pkg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "ERB"));
        try
        {
            string manifest = $$"""
                {
                  "schema": 1,
                  "id": "{{id}}",
                  "version": "{{version}}",
                  "name": "{{id}}",
                  "engine": "6.0",
                  "instructions": [
                    { "name": "ALICE_PING", "kind": "int", "handler": "ALICE_PING" }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "plugin.json"), manifest, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(tempDir, "ERB", "main.erb"), "@ALICE_PING\nRETURN 1\n", new UTF8Encoding(false));
            PluginPackage unsigned = PluginPackage.Open(tempDir).Package!;
            byte[] signedBytes = PluginPackageWriter.ToSignedBytes(unsigned, PluginSigner.FromKey(authorKey));
            using var ms = new MemoryStream(signedBytes, writable: false);
            return PluginPackage.Open(ms, $"{id}.hpx").Package!;
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed record StubResponse(HttpStatusCode Status, byte[] Body, string? ETag);

    private sealed class StubTrustHandler : HttpMessageHandler
    {
        public Queue<StubResponse> TrustResponses { get; } = new();
        public Dictionary<string, byte[]> KeyResponses { get; } = new(StringComparer.Ordinal);
        public string? LastIfNoneMatch { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/v1/trust", StringComparison.Ordinal))
            {
                LastIfNoneMatch = request.Headers.IfNoneMatch.ToString();
                StubResponse next = TrustResponses.Dequeue();
                var resp = new HttpResponseMessage(next.Status);
                if (next.Body.Length > 0)
                {
                    resp.Content = new ByteArrayContent(next.Body);
                    resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }

                if (!string.IsNullOrWhiteSpace(next.ETag))
                {
                    resp.Headers.TryAddWithoutValidation("ETag", next.ETag);
                }

                return Task.FromResult(resp);
            }

            const string keyPrefix = "/v1/keys/";
            int keyIdx = path.IndexOf(keyPrefix, StringComparison.Ordinal);
            if (keyIdx >= 0)
            {
                string keyId = path[(keyIdx + keyPrefix.Length)..];
                if (KeyResponses.TryGetValue(keyId, out byte[]? keyBytes))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(keyBytes),
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;

        public void SetUtcNow(DateTimeOffset utc) => _now = utc;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
