using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Hypera.Plugins;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class CliPluginTests
{
    private const string LanternManifestJson = """
        {
          "schema": 1,
          "id": "alice.lantern",
          "version": "1.0.0",
          "name": "Lantern",
          "author": "Alice",
          "engine": "6.0",
          "priority": 10,
          "instructions": [
            { "name": "MOOD_NAME", "params": ["INT level"], "returns": "STR", "handler": "LANTERN_MOOD" }
          ]
        }
        """;

    private const string LanternErb = """
        @LANTERN_MOOD(ARG)
        #FUNCTIONS
        RETURNF ARG > 0 ? "at ease" # "gloomy"
        """;

    private const string CandleManifestJson = """
        {
          "schema": 1,
          "id": "bob.candle",
          "version": "1.0.0",
          "name": "Candle",
          "author": "Bob",
          "engine": "6.1",
          "requires": { "alice.lantern": "1.0" },
          "wraps": [
            { "target": "MOOD_NAME", "handler": "CANDLE_MOOD" }
          ]
        }
        """;

    private const string CandleErb = """
        @CANDLE_MOOD(LEVEL)
        #FUNCTIONS
        #DIM LEVEL
        HPR_CALL_BASE LEVEL
        RETURNF RESULTS + " by candlelight"
        """;

    private const string GameErh = """
        #HPR_FUNCS MOOD_NAME(INT level)
        """;

    private const string GameTitleErb = """
        @SYSTEM_TITLE
        PRINTFORML ENV=%HPR_ENV_HOST% PLUGINS={HPR_ENV_PLUGINS}
        IF HPR_HASINSTR("MOOD_NAME")
            PRINTFORML MOOD=%MOOD_NAME(1)%
        ELSE
            PRINTL MOOD=none
        ENDIF
        QUIT
        """;

    [Fact]
    public void HyperaCli_PluginSubcommands_CheckKeygenPackSignVerifyAndTrustBundle()
    {
        string hyperaDll = Path.Combine(SuiteTestProcessHelper.LocateHyperaCliOutputDirectory(), "hypera.dll");
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_plugin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string pluginDir = Path.Combine(workDir, "alice.lantern");
            WriteFile(pluginDir, "plugin.json", LanternManifestJson);
            WriteFile(pluginDir, "ERB/LANTERN.ERB", LanternErb);

            // 1. plugin check on valid folder
            string checkOut = SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "plugin", "check", pluginDir], workDir);
            Assert.Contains("Plugin ID:      alice.lantern", checkOut);
            Assert.Contains("Signature:      unsigned", checkOut);

            // 2. plugin check on broken folder fails with HPX error
            string brokenDir = Path.Combine(workDir, "broken.plugin");
            WriteFile(brokenDir, "plugin.json", "{ \"schema\": 1, \"id\": \"BAD_ID\", \"version\": \"1.0.0\", \"engine\": \"6.0\" }");
            var brokenRes = SuiteTestProcessHelper.RunProcessCapturingExit("dotnet", [hyperaDll, "plugin", "check", brokenDir], workDir);
            Assert.Equal(1, brokenRes.ExitCode);
            Assert.Contains("HPX1005", brokenRes.Stderr);

            // 3. plugin keygen for author + root
            string authorPriv = Path.Combine(workDir, "keys", "alice.key");
            string authorPub = Path.Combine(workDir, "keys", "alice.pub");
            string rootPriv = Path.Combine(workDir, "keys", "root.key");
            string rootPub = Path.Combine(workDir, "keys", "root.pub");
            string keygenOut = SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "plugin", "keygen", "-o", authorPriv, "--public-key", authorPub], workDir);
            Assert.Contains("Generated ML-DSA-87 key pair.", keygenOut);
            Assert.True(File.Exists(authorPriv));
            Assert.True(File.Exists(authorPub));
            SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "plugin", "keygen", "-o", rootPriv, "--public-key", rootPub], workDir);

            // 4. plugin pack --sign-key
            string signedHpx = Path.Combine(workDir, "alice.lantern.hpx");
            string packOut = SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "plugin", "pack", pluginDir, "-o", signedHpx, "--sign-key", authorPriv], workDir);
            Assert.Contains("Packed and signed plugin 'alice.lantern'", packOut);
            Assert.True(File.Exists(signedHpx));

            // 5. plugin verify --public-key passes with authorPub, fails with wrong key
            string verifyPubOut = SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "plugin", "verify", signedHpx, "--public-key", authorPub], workDir);
            Assert.Contains("Key Verify:     VALID", verifyPubOut);

            var wrongKeyRes = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet", [hyperaDll, "plugin", "verify", signedHpx, "--public-key", rootPub], workDir);
            Assert.Equal(1, wrongKeyRes.ExitCode);
            Assert.Contains("Key Verify:     FAILED", wrongKeyRes.Stdout);

            // 6. plugin verify with DSSE-signed trust bundle (Verified + Revoked)
            byte[] rootPrivBytes = File.ReadAllBytes(rootPriv);
            byte[] rootPubBytes = File.ReadAllBytes(rootPub);
            byte[] authorPubBytes = File.ReadAllBytes(authorPub);
            string bundlePath = Path.Combine(workDir, "trust.json");
            File.WriteAllBytes(bundlePath, CreateSignedTrustBundle(
                rootPrivBytes,
                rootPubBytes,
                authorId: "alice",
                authorName: "Alice",
                namespaces: ["alice"],
                authorPublicKey: authorPubBytes,
                revokedPackageDigest: null));

            string verifyBundleOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "plugin", "verify", signedHpx, "--trust-bundle", bundlePath, "--trust-root-key", rootPub, "--require-verified"],
                workDir);
            Assert.Contains("Trust State:    Verified", verifyBundleOut);
            Assert.Contains("Author:         Alice (alice)", verifyBundleOut);

            // Revoke the package digest -> verify must return 1 even without --require-verified
            PluginPackage opened = PluginPackage.Open(signedHpx).Package!;
            string revokedBundlePath = Path.Combine(workDir, "trust-revoked.json");
            File.WriteAllBytes(revokedBundlePath, CreateSignedTrustBundle(
                rootPrivBytes,
                rootPubBytes,
                authorId: "alice",
                authorName: "Alice",
                namespaces: ["alice"],
                authorPublicKey: authorPubBytes,
                revokedPackageDigest: opened.PackageDigest));

            var revokedRes = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "plugin", "verify", signedHpx, "--trust-bundle", revokedBundlePath, "--trust-root-key", rootPub],
                workDir);
            Assert.Equal(1, revokedRes.ExitCode);
            Assert.Contains("Trust State:    Revoked", revokedRes.Stdout);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_PackShippedPlugins_RunWrapOverrideAndSettingsRoundtrip()
    {
        string hyperaDll = Path.Combine(SuiteTestProcessHelper.LocateHyperaCliOutputDirectory(), "hypera.dll");
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_pack_plugins_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string gameDir = Path.Combine(workDir, "Game");
            WriteFile(gameDir, "ERB/EXTENSIONS.ERH", GameErh);
            WriteFile(gameDir, "ERB/TITLE.ERB", GameTitleErb);
            WriteFile(gameDir, "plugins/alice.lantern/plugin.json", LanternManifestJson);
            WriteFile(gameDir, "plugins/alice.lantern/ERB/LANTERN.ERB", LanternErb);

            // 1. hypera pack compiles plugins/alice.lantern -> plugins/alice.lantern.hpx without raw folder files
            string hepPath = Path.Combine(workDir, "game.hep");
            string packOut = SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "pack", gameDir, "--compiled-only", "-o", hepPath], workDir);
            Assert.Contains("plugins=1", packOut);

            using (var archive = new HepArchiveVfs(hepPath))
            {
                Assert.True(archive.FileExists("plugins/alice.lantern.hpx"));
                Assert.False(archive.FileExists("plugins/alice.lantern/plugin.json"));
                Assert.False(archive.FileExists("plugins/alice.lantern/ERB/LANTERN.ERB"));
            }

            // 2. hypera run <hep> executes shipped plugin and reports HPR_ENV_HOST=cli, HPR_ENV_PLUGINS=1
            string shippedRunOut = SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "run", hepPath, "--print-plugin-report"], workDir);
            Assert.Contains("ENV=cli PLUGINS=1", shippedRunOut);
            Assert.Contains("MOOD=at ease", shippedRunOut);
            Assert.Contains("alice.lantern", shippedRunOut);

            // 3. hypera run <hep> --no-plugins disables plugins and sets HPR_ENV_PLUGINS=0
            string noPluginsOut = SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "run", hepPath, "--no-plugins"], workDir);
            Assert.Contains("ENV=cli PLUGINS=0", noPluginsOut);
            Assert.Contains("MOOD=none", noPluginsOut);

            // 4. External wrap plugin (--plugins-dir) chains HPR_CALL_BASE on top of shipped plugin
            string extPluginsDir = Path.Combine(workDir, "ExtPlugins");
            WriteFile(extPluginsDir, "bob.candle/plugin.json", CandleManifestJson);
            WriteFile(extPluginsDir, "bob.candle/ERB/CANDLE.ERB", CandleErb);

            string settingsPath = Path.Combine(workDir, "plugins.json");
            string wrapRunOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "run", hepPath, "--plugins-dir", extPluginsDir, "--plugin-settings", settingsPath, "--print-plugin-report"],
                workDir);
            Assert.Contains("MOOD=at ease by candlelight", wrapRunOut);
            Assert.Contains("bob.candle", wrapRunOut);
            Assert.True(File.Exists(settingsPath), "Expected explicit --plugin-settings file to be persisted.");

            // 5. hypera plugin list displays both external and shipped plugins in order
            string listOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "plugin", "list", hepPath, "--plugins-dir", extPluginsDir, "--plugin-settings", settingsPath],
                workDir);
            Assert.Contains("bob.candle", listOut);
            Assert.Contains("[external,", listOut);
            Assert.Contains("alice.lantern", listOut);
            Assert.Contains("[shipped,", listOut);

            // 6. Disabling bob.candle via plugins.json falls back cleanly to alice.lantern
            File.WriteAllText(
                settingsPath,
                """
                {
                  "plugins": [
                    { "id": "bob.candle", "enabled": false },
                    { "id": "alice.lantern", "enabled": true }
                  ]
                }
                """);
            string disabledWrapOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "run", hepPath, "--plugins-dir", extPluginsDir, "--plugin-settings", settingsPath],
                workDir);
            Assert.Contains("MOOD=at ease", disabledWrapOut);
            Assert.DoesNotContain("by candlelight", disabledWrapOut);

            // 7. Broken shipped plugin fails hypera pack, while --no-plugins strips plugins cleanly
            WriteFile(gameDir, "plugins/broken/ERB/BAD.ERB", "@ONLY_NO_MANIFEST\nPRINTL nope\n");
            string brokenHep = Path.Combine(workDir, "broken.hep");
            var brokenPack = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet", [hyperaDll, "pack", gameDir, "-o", brokenHep], workDir);
            Assert.Equal(1, brokenPack.ExitCode);
            Assert.Contains("HPX1108", brokenPack.Stderr);
            Assert.False(File.Exists(brokenHep));

            string noPluginHep = Path.Combine(workDir, "no-plugins.hep");
            SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "pack", gameDir, "--compiled-only", "--no-plugins", "-o", noPluginHep], workDir);
            using (var archive = new HepArchiveVfs(noPluginHep))
            {
                Assert.False(archive.FileExists("plugins/alice.lantern.hpx"));
                Assert.False(archive.FileExists("plugins/alice.lantern/plugin.json"));
            }
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    private static byte[] CreateSignedTrustBundle(
        byte[] rootPrivateKey,
        byte[] rootPublicKey,
        string authorId,
        string authorName,
        string[] namespaces,
        byte[] authorPublicKey,
        string? revokedPackageDigest)
    {
        string authorKeyId = HepPqcSigner.ComputeKeyId(authorPublicKey);
        string rootKeyId = HepPqcSigner.ComputeKeyId(rootPublicKey);
        var revocations = new JsonArray();
        if (!string.IsNullOrWhiteSpace(revokedPackageDigest))
        {
            revocations.Add(new JsonObject
            {
                ["package"] = revokedPackageDigest,
                ["reason"] = "compromised",
                ["note"] = "Test revocation",
            });
        }

        var nsArray = new JsonArray();
        foreach (string ns in namespaces)
        {
            nsArray.Add(ns);
        }

        var payloadObj = new JsonObject
        {
            ["format"] = 1,
            ["issuer"] = "test-issuer",
            ["version"] = 1,
            ["issuedAt"] = "2026-01-01T00:00:00Z",
            ["refreshAfter"] = "2026-01-02T00:00:00Z",
            ["expiresAt"] = "2099-01-01T00:00:00Z",
            ["authors"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = authorId,
                    ["name"] = authorName,
                    ["namespaces"] = nsArray,
                    ["keys"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["keyId"] = authorKeyId,
                            ["publicKey"] = Convert.ToBase64String(authorPublicKey),
                        },
                    },
                },
            },
            ["revocations"] = revocations,
        };

        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadObj.ToJsonString());
        string payloadType = PluginTrustBundle.PayloadType;
        byte[] paePrefix = Encoding.ASCII.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"DSSEv1 {payloadType.Length} {payloadType} {payloadBytes.Length} "));
        byte[] pae = [.. paePrefix, .. payloadBytes];
        byte[] sig = HepPqcSigner.Sign(pae, rootPrivateKey, PluginTrustBundle.SignatureContext);

        var envelope = new JsonObject
        {
            ["payloadType"] = payloadType,
            ["payload"] = Convert.ToBase64String(payloadBytes),
            ["signatures"] = new JsonArray
            {
                new JsonObject
                {
                    ["keyid"] = rootKeyId,
                    ["sig"] = Convert.ToBase64String(sig),
                },
            },
        };
        return Encoding.UTF8.GetBytes(envelope.ToJsonString());
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        string path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task PluginSubmitAndDownload_SendsIdempotencyKey_And_VerifiesPackageDigest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"hypera-cli-submit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string hyperaDll = Path.Combine(SuiteTestProcessHelper.LocateHyperaCliOutputDirectory(), "hypera.dll");

        // Pick an ephemeral localhost port
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var listener = new HttpListener();
        string prefix = $"http://127.0.0.1:{port}/plugin-trust/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        try
        {
            string pluginDir = Path.Combine(tempRoot, "alice-demo");
            WriteFile(pluginDir, "plugin.json", """
                {
                  "schema": 1,
                  "id": "alice.submit.demo",
                  "version": "1.0.0",
                  "name": "Submit Demo",
                  "engine": "6.0",
                  "instructions": [
                    { "name": "ALICE_SUB", "kind": "int", "handler": "ALICE_SUB" }
                  ]
                }
                """);
            WriteFile(pluginDir, "ERB/main.erb", "@ALICE_SUB\nRETURN 1\n");

            PluginPackage unsignedPkg = PluginPackage.Open(pluginDir).Package!;
            HepPqcKeyPair authorKey = HepPqcSigner.GenerateKeyPair();
            byte[] signedBytes = PluginPackageWriter.ToSignedBytes(unsignedPkg, PluginSigner.FromKey(authorKey));
            string digest = unsignedPkg.PackageDigest;

            string? capturedAuth = null;
            string? capturedIdem = null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            Task serverLoop = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested && listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await listener.GetContextAsync();
                    }
                    catch
                    {
                        break;
                    }

                    string path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                    if (ctx.Request.HttpMethod == "POST" && path.EndsWith("/v1/submissions", StringComparison.Ordinal))
                    {
                        capturedAuth = ctx.Request.Headers["Authorization"];
                        capturedIdem = ctx.Request.Headers["Idempotency-Key"];
                        string json = $$"""
                            {
                              "submissionId": "SUB12345",
                              "state": "signed",
                              "pluginId": "alice.submit.demo",
                              "version": "1.0.0",
                              "packageDigest": "{{digest}}",
                              "codeFingerprint": "{{unsignedPkg.Fingerprint}}",
                              "problems": []
                            }
                            """;
                        byte[] respBytes = Encoding.UTF8.GetBytes(json);
                        ctx.Response.StatusCode = 202;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.ContentLength64 = respBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(respBytes);
                        ctx.Response.Close();
                        continue;
                    }

                    if (ctx.Request.HttpMethod == "GET" && path.EndsWith("/v1/submissions/SUB12345", StringComparison.Ordinal))
                    {
                        string json = $$"""
                            {
                              "submissionId": "SUB12345",
                              "state": "signed",
                              "pluginId": "alice.submit.demo",
                              "version": "1.0.0",
                              "packageDigest": "{{digest}}",
                              "codeFingerprint": "{{unsignedPkg.Fingerprint}}",
                              "problems": []
                            }
                            """;
                        byte[] respBytes = Encoding.UTF8.GetBytes(json);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.ContentLength64 = respBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(respBytes);
                        ctx.Response.Close();
                        continue;
                    }

                    if (ctx.Request.HttpMethod == "GET" && path.EndsWith($"/v1/packages/{digest}", StringComparison.Ordinal))
                    {
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/octet-stream";
                        ctx.Response.ContentLength64 = signedBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(signedBytes);
                        ctx.Response.Close();
                        continue;
                    }

                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }
            }, cts.Token);

            string baseUrl = $"http://127.0.0.1:{port}/plugin-trust";
            string outSigned = Path.Combine(tempRoot, "downloaded-signed.hpx");
            string submitOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "plugin", "submit", pluginDir, "--trust-url", baseUrl, "--token", "hpc_author_test_token_123456", "-o", outSigned],
                tempRoot);

            Assert.Contains("Submission ID:  SUB12345", submitOut);
            Assert.Equal("Bearer hpc_author_test_token_123456", capturedAuth);
            Assert.False(string.IsNullOrWhiteSpace(capturedIdem));
            Assert.True(File.Exists(outSigned));

            PluginPackage downloaded = PluginPackage.Open(outSigned).Package!;
            Assert.Equal(digest, downloaded.PackageDigest);
            Assert.True(downloaded.VerifySignature(authorKey.PublicKey));

            string statusOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "plugin", "submission", "SUB12345", "--trust-url", baseUrl, "--token", "hpc_author_test_token_123456"],
                tempRoot);
            Assert.Contains("State:          signed", statusOut);

            string outDirect = Path.Combine(tempRoot, "direct-download.hpx");
            string dlOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "plugin", "download", digest, "-o", outDirect, "--trust-url", baseUrl],
                tempRoot);
            Assert.Contains("Downloaded verified signed plugin", dlOut);
            Assert.True(File.Exists(outDirect));

            cts.Cancel();
            listener.Stop();
            await serverLoop;
        }
        finally
        {
            listener.Close();
            SuiteTestProcessHelper.ForceDeleteDirectory(tempRoot);
        }
    }
}
