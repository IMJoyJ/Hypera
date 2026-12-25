using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Hypera.Wasm.Protocol;
using Hypera.Wasm.Session;
using Xunit;

namespace Hypera.Wasm.Tests;

public sealed class WasmPluginAndGlyphRasterizerTests
{
    private const string LanternManifest = """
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

    private const string CandleManifest = """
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

    [Fact]
    public void WasmSessionRegistry_ShippedExternalWrapAndSettings_WorkEndToEnd()
    {
        byte[] lanternHpx = BuildHpxBytes("alice.lantern", LanternManifest, LanternErb);
        byte[] candleHpx = BuildHpxBytes("bob.candle", CandleManifest, CandleErb);
        byte[] gameHep = BuildGameHepWithShippedPlugin(lanternHpx);

        using var registry = new WasmSessionRegistry();

        // 1. Shipped plugin inside .hep runs cleanly in browser host environment
        WasmMountResultDto mount1 = registry.MountHepBytes(gameHep);
        Assert.Equal(1, mount1.ActivePluginCount);
        WasmRenderStateDto state1 = registry.CaptureRenderState(mount1.SessionId);
        string text1 = string.Join('\n', state1.VisibleLines.Select(static l => l.PlainText));
        Assert.Contains("HOST=browser PLUGINS=1", text1);
        Assert.Contains("MOOD=at ease", text1);

        WasmPluginReportDto report1 = registry.GetPluginReport(mount1.SessionId, "en");
        Assert.True(report1.AllowPlugins);
        Assert.True(report1.AllowShipped);
        Assert.Equal(1, report1.ActiveCount);
        Assert.Equal(0, report1.BrokenCount);
        Assert.Contains("alice.lantern", report1.BindingReportText);

        // Verify JSON serialization roundtrip via AOT WasmJsonContext
        string reportJson = WasmSessionRegistry.Serialize(report1);
        Assert.Contains("alice.lantern", reportJson);

        // 2. External wrap plugin mounted via WasmMountOptionsDto.ExternalPlugins chains HPR_CALL_BASE!
        var wrapOptions = new WasmMountOptionsDto(
            ExternalPlugins: [new WasmMountedPluginArchiveDto("browser://bob.candle.hpx", Convert.ToBase64String(candleHpx))]);
        WasmMountResultDto mount2 = registry.MountHepBytes(gameHep, wrapOptions);
        Assert.Equal(2, mount2.ActivePluginCount);
        WasmRenderStateDto state2 = registry.CaptureRenderState(mount2.SessionId);
        string text2 = string.Join('\n', state2.VisibleLines.Select(static l => l.PlainText));
        Assert.Contains("MOOD=at ease by candlelight", text2);

        WasmPluginReportDto report2 = registry.GetPluginReport(mount2.SessionId, "en");
        Assert.Equal(2, report2.ActiveCount);
        Assert.Contains("bob.candle", report2.BindingReportText);

        // 3. Disabling bob.candle via PluginSettingsJson restores base shipped output
        var disabledOpts = wrapOptions with
        {
            PluginSettingsJson = """{"plugins":[{"id":"bob.candle","enabled":false},{"id":"alice.lantern","enabled":true}]}""",
        };
        WasmMountResultDto mount3 = registry.MountHepBytes(gameHep, disabledOpts);
        Assert.Equal(1, mount3.ActivePluginCount);
        string text3 = string.Join('\n', registry.CaptureRenderState(mount3.SessionId).VisibleLines.Select(static l => l.PlainText));
        Assert.Contains("MOOD=at ease", text3);
        Assert.DoesNotContain("by candlelight", text3);

        // 4. Disabling all plugins sets HPR_ENV_PLUGINS=0
        WasmMountResultDto mount4 = registry.MountHepBytes(gameHep, new WasmMountOptionsDto(AllowPlugins: false));
        Assert.Equal(0, mount4.ActivePluginCount);
        string text4 = string.Join('\n', registry.CaptureRenderState(mount4.SessionId).VisibleLines.Select(static l => l.PlainText));
        Assert.Contains("HOST=browser PLUGINS=0", text4);
        Assert.Contains("MOOD=none", text4);
    }

    [Fact]
    public void WasmSessionRegistry_TrustBundleVerificationAndRevocation_WorkOffline()
    {
        HepPqcKeyPair root = HepPqcSigner.GenerateKeyPair();
        HepPqcKeyPair alice = HepPqcSigner.GenerateKeyPair();

        byte[] signedLantern = BuildHpxBytes("alice.lantern", LanternManifest, LanternErb, signerKey: alice);
        PluginPackage opened = PluginPackage.Open(new MemoryStream(signedLantern), "alice.lantern.hpx").Package!;
        byte[] gameHep = BuildGameHepWithShippedPlugin(signedLantern);

        byte[] validBundle = CreateSignedTrustBundle(root, alice, "alice", "Alice", ["alice"], revokedPackageDigest: null);
        byte[] revokedBundle = CreateSignedTrustBundle(root, alice, "alice", "Alice", ["alice"], revokedPackageDigest: opened.PackageDigest);

        using var registry = new WasmSessionRegistry();

        // Verified signed plugin runs under RequireVerifiedPlugins=true
        WasmMountResultDto verifiedMount = registry.MountHepBytes(gameHep, new WasmMountOptionsDto(
            RequireVerifiedPlugins: true,
            TrustBundleBase64: Convert.ToBase64String(validBundle),
            TrustRootKeysBase64: [Convert.ToBase64String(root.PublicKey)]));
        Assert.Equal(1, verifiedMount.ActivePluginCount);
        WasmPluginReportDto verifiedReport = registry.GetPluginReport(verifiedMount.SessionId, "en");
        Assert.Equal("Verified", verifiedReport.Plugins.Single().Trust.State);
        Assert.Equal("Alice", verifiedReport.Plugins.Single().Trust.AuthorName);

        // Revoked plugin is strictly refused even without RequireVerifiedPlugins
        WasmMountResultDto revokedMount = registry.MountHepBytes(gameHep, new WasmMountOptionsDto(
            RequireVerifiedPlugins: false,
            TrustBundleBase64: Convert.ToBase64String(revokedBundle),
            TrustRootKeysBase64: [Convert.ToBase64String(root.PublicKey)]));
        Assert.Equal(0, revokedMount.ActivePluginCount);
        WasmPluginReportDto revokedReport = registry.GetPluginReport(revokedMount.SessionId, "en");
        Assert.Equal(1, revokedReport.LeftOutCount);
        Assert.Equal("Revoked", revokedReport.Plugins.Single().Trust.State);
        Assert.True(revokedReport.Plugins.Single().Trust.MustNotRun);
    }

    [Fact]
    public void WasmSessionRegistry_GlyphRasterizer_PaintsMissingUnicodeGlyphsIntoRenderedFrame()
    {
        // Supplementary Private Use Area-A codepoint (U+F0123) guaranteed absent from all system & embedded fonts
        string rareChar = char.ConvertFromUtf32(0xF0123);
        byte[] hepBytes = BuildSimplePrintHep($"GLYPH_CHECK:{rareChar}");

        var spy = new SolidBlockSpyRasterizer();
        using var registryWithRasterizer = new WasmSessionRegistry(defaultGlyphRasterizer: spy);
        using var registryWithoutRasterizer = new WasmSessionRegistry(defaultGlyphRasterizer: null);

        WasmMountResultDto withMount = registryWithRasterizer.MountHepBytes(hepBytes);
        WasmMountResultDto withoutMount = registryWithoutRasterizer.MountHepBytes(hepBytes);

        (WasmFrameRgbaMetaDto metaWith, byte[] pixelsWith) = registryWithRasterizer.RenderFrameRgba(withMount.SessionId, 400, 120);
        (WasmFrameRgbaMetaDto metaWithout, byte[] pixelsWithout) = registryWithoutRasterizer.RenderFrameRgba(withoutMount.SessionId, 400, 120);

        Assert.Equal(400, metaWith.Width);
        Assert.Equal(120, metaWith.Height);
        Assert.Equal(pixelsWithout.Length, pixelsWith.Length);
        Assert.True(spy.CallCount >= 1, "Expected IGlyphRasterizer.Rasterize to be invoked for missing PUA glyph.");
        Assert.Contains(spy.SeenCells, cell => cell.Contains(rareChar, StringComparison.Ordinal));

        // Verify the custom rasterizer actually altered rendered frame pixels (not identical to fallback box)
        int differingBytes = 0;
        for (int i = 0; i < pixelsWith.Length; i++)
        {
            if (pixelsWith[i] != pixelsWithout[i])
            {
                differingBytes++;
            }
        }

        Assert.True(differingBytes > 50, $"Expected rasterized mask to visibly paint pixels, but only {differingBytes} bytes differed.");
    }

    [Fact]
    public async Task WasmRuntimeSession_WaitingAsync_SkipAsyncWait_AndPluginFileStorage_WorkEndToEnd()
    {
        const string asyncManifest = """
            {
              "schema": 1,
              "id": "demo.wasm-async",
              "version": "1.0.0",
              "name": "WASM Async Demo",
              "author": "Tester",
              "engine": "6.1",
              "capabilities": {
                "network": ["https://api.example.test"],
                "storage": true
              },
              "instructions": [
                { "name": "WASM_FETCH", "params": ["STR path", "INT skippable"], "handler": "WASM_FETCH_IMPL" }
              ]
            }
            """;

        const string asyncErb = """
            @WASM_FETCH_IMPL(PATH, SKIPPABLE)
            #DIMS PATH
            #DIM SKIPPABLE
            #DIM DYNAMIC TID
            TID = HPR_HTTP("GET", "https://api.example.test" + PATH)
            HPR_HTTP_SEND TID
            HPR_TASK_WAIT TID, 60000, SKIPPABLE
            IF RESULT == 3
                HPR_STORE_SAVE "saved_val", HPR_TASK_TEXT(TID)
                PRINTFORML GOT=%HPR_TASK_TEXT(TID)%
            ELSE
                PRINTFORML SKIPPED={RESULT}
            ENDIF
            RETURN
            """;

        byte[] asyncHpx = BuildHpxBytes("demo.wasm-async", asyncManifest, asyncErb);
        byte[] gameHep = BuildTempHep(dir =>
        {
            WriteText(dir, "CSV/GameBase.csv", "タイトル,WasmAsyncTest\nバージョン,1000\n");
            WriteText(dir, "ERB/EXTENSIONS.ERH", "#HPR_INSTR WASM_FETCH(STR path, INT skippable)\n");
            WriteText(dir, "ERB/TITLE.ERB", """
                @SYSTEM_TITLE
                WASM_FETCH "/fast", 0
                WASM_FETCH "/slow", 1
                WAIT
                QUIT
                """);
            string pluginFile = Path.Combine(dir, "plugins", "demo.wasm-async.hpx");
            Directory.CreateDirectory(Path.GetDirectoryName(pluginFile)!);
            File.WriteAllBytes(pluginFile, asyncHpx);
        });

        var fastGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockNet = new ControlledMockPluginNetwork(fastGate, slowGate);

        using var ms = new MemoryStream(gameHep, writable: false);
        using WasmRuntimeSession session = WasmRuntimeSession.OpenHepStream(ms, "async.hep", leaveOpen: false, new WasmSessionOptions
        {
            AutoStartSystemFlow = true,
            PluginCapabilities = new PluginCapabilities
            {
                Network = mockNet,
            },
        });

        // 1. First request suspends cleanly in WaitingAsync without blocking caller
        Assert.Equal(EngineStepStatus.WaitingAsync, session.EffectiveStatus);

        // 2. Completing mock network wakes WhenAsyncReady(); pump StepTurn() until /fast completes and /slow suspends
        fastGate.SetResult("WASM_OK");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (session.EffectiveStatus == EngineStepStatus.WaitingAsync && session.Engine.AsyncWait?.CanSkip != true)
        {
            await session.WhenAsyncReady(cts.Token);
            session.StepTurn();
        }

        // Now paused on the second (/slow) skippable request
        Assert.Equal(EngineStepStatus.WaitingAsync, session.EffectiveStatus);
        Assert.True(session.Engine.AsyncWait?.CanSkip);

        // 3. SetMessageSkip(true) immediately skips the 60s skippable wait via SkipAsyncWait()
        EngineStepStatus afterSkip = session.SetMessageSkip(true);
        Assert.Equal(EngineStepStatus.WaitingInput, afterSkip);

        string output = string.Join('\n', session.Engine.ConsoleBuffer.GetAllPlainTextLines());
        Assert.Contains("GOT=WASM_OK", output, StringComparison.Ordinal);
        Assert.Contains("SKIPPED=", output, StringComparison.Ordinal);

        // 4. PluginFileStorage persisted into writable storage and surfaces as a dirty change for IndexedDB sync
        IReadOnlyList<(string RelativePath, byte[]? DataOrNullIfDeleted)> dirty = session.DrainDirtySaveChanges();
        (string RelativePath, byte[]? DataOrNullIfDeleted) storeChange = Assert.Single(
            dirty,
            static c => c.RelativePath.Equals("dat/plugin_demo.wasm-async.json", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(storeChange.DataOrNullIfDeleted);
        Assert.Contains("WASM_OK", Encoding.UTF8.GetString(storeChange.DataOrNullIfDeleted!), StringComparison.Ordinal);
    }

    private sealed class ControlledMockPluginNetwork(
        TaskCompletionSource<string> fastGate,
        TaskCompletionSource<string> slowGate) : IPluginNetwork
    {
        public bool HasSecret(string pluginId, string key) => false;

        public async Task SendAsync(PluginExchange exchange, CancellationToken cancellationToken)
        {
            TaskCompletionSource<string> gate = exchange.Address.AbsolutePath.Contains("fast", StringComparison.Ordinal)
                ? fastGate
                : slowGate;
            string payload = await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            exchange.Started(200, [new KeyValuePair<string, string>("Content-Type", "text/plain")]);
            exchange.Receive(Encoding.UTF8.GetBytes(payload));
        }
    }

    private sealed class SolidBlockSpyRasterizer : IGlyphRasterizer
    {
        public int CallCount { get; private set; }
        public List<string> SeenCells { get; } = [];

        public GlyphMask? Rasterize(GlyphRun run)
        {
            CallCount++;
            SeenCells.AddRange(run.Cells);
            int w = Math.Max(16, (int)MathF.Ceiling(run.Offsets[^1]) + 4);
            int h = Math.Max(16, (int)MathF.Ceiling(run.FontSize) + 4);
            byte[] alpha = new byte[w * h];
            Array.Fill(alpha, (byte)255);
            return new GlyphMask(w, h, OriginX: 2, OriginY: h - 4, alpha);
        }
    }

    private static byte[] BuildSimplePrintHep(string line)
    {
        return BuildTempHep(dir =>
        {
            WriteText(dir, "CSV/GameBase.csv", "タイトル,GlyphTest\nバージョン,1000\n");
            WriteText(dir, "emuera.config", "ウィンドウ幅:400\nウィンドウ高さ:120\n");
            WriteText(dir, "ERB/TITLE.ERB", $"@SYSTEM_TITLE\nPRINTL {line}\nWAIT\nQUIT\n");
        });
    }

    private static byte[] BuildGameHepWithShippedPlugin(byte[] shippedHpx)
    {
        return BuildTempHep(dir =>
        {
            WriteText(dir, "CSV/GameBase.csv", "タイトル,WasmPluginTest\nバージョン,1000\n");
            WriteText(dir, "ERB/EXTENSIONS.ERH", "#HPR_FUNCS MOOD_NAME(INT level)\n");
            WriteText(
                dir,
                "ERB/TITLE.ERB",
                """
                @SYSTEM_TITLE
                PRINTFORML HOST=%HPR_ENV_HOST% PLUGINS={HPR_ENV_PLUGINS}
                IF HPR_HASINSTR("MOOD_NAME")
                    PRINTFORML MOOD=%MOOD_NAME(1)%
                ELSE
                    PRINTL MOOD=none
                ENDIF
                WAIT
                QUIT
                """);
            string pluginFile = Path.Combine(dir, "plugins", "alice.lantern.hpx");
            Directory.CreateDirectory(Path.GetDirectoryName(pluginFile)!);
            File.WriteAllBytes(pluginFile, shippedHpx);
        });
    }

    private static byte[] BuildTempHep(Action<string> populate)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"hypera_wasm_hep_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            populate(dir);
            using var vfs = new PhysicalDirectoryVfs(dir);
            ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
            GameData gameData = CsvGameDataLoader.Default.Load(vfs, config.CompilerOptions);
            CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, config.CompilerOptions.IgnoreCase);
            var compiler = new ErbProjectCompiler(config.CompilerOptions, external, config, gameData);
            CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);
            byte[] heb = BytecodeSerializer.Serialize(compiled.Module);

            using var ms = new MemoryStream();
            HepPackageWriter.PackVfsV2(
                vfs,
                ms,
                options: new HepWriteOptions
                {
                    Compress = true,
                    CompiledOnly = true,
                    CompiledBytecodeModule = compiled.Module,
                    CompilerOptions = config.CompilerOptions,
                },
                prebuiltBytecode: heb);
            return ms.ToArray();
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static void WriteText(string root, string rel, string content)
    {
        string path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static byte[] BuildHpxBytes(string folderName, string manifestJson, string erbContent, HepPqcKeyPair? signerKey = null)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_wasm_hpx_{Guid.NewGuid():N}", folderName);
        Directory.CreateDirectory(Path.Combine(tempDir, "ERB"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "plugin.json"), manifestJson);
            File.WriteAllText(Path.Combine(tempDir, "ERB", "MAIN.ERB"), erbContent);
            PluginLoadResult loaded = PluginPackage.Open(tempDir);
            Assert.True(loaded.Package is not null, string.Join('\n', loaded.Problems.Select(static p => p.ToString())));
            return signerKey is not null
                ? PluginPackageWriter.ToSignedBytes(loaded.Package, PluginSigner.FromKey(signerKey))
                : PluginPackageWriter.ToBytes(loaded.Package);
        }
        finally
        {
            string? root = Path.GetDirectoryName(tempDir);
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static byte[] CreateSignedTrustBundle(
        HepPqcKeyPair root,
        HepPqcKeyPair author,
        string authorId,
        string authorName,
        string[] namespaces,
        string? revokedPackageDigest)
    {
        var revocations = new JsonArray();
        if (!string.IsNullOrWhiteSpace(revokedPackageDigest))
        {
            revocations.Add(new JsonObject
            {
                ["package"] = revokedPackageDigest,
                ["reason"] = "compromised",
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
            ["issuer"] = "wasm-test-issuer",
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
                            ["keyId"] = author.KeyId,
                            ["publicKey"] = Convert.ToBase64String(author.PublicKey),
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
        byte[] sig = HepPqcSigner.Sign(pae, root.PrivateKey, PluginTrustBundle.SignatureContext);

        var envelope = new JsonObject
        {
            ["payloadType"] = payloadType,
            ["payload"] = Convert.ToBase64String(payloadBytes),
            ["signatures"] = new JsonArray
            {
                new JsonObject
                {
                    ["keyid"] = root.KeyId,
                    ["sig"] = Convert.ToBase64String(sig),
                },
            },
        };
        return Encoding.UTF8.GetBytes(envelope.ToJsonString());
    }
}
