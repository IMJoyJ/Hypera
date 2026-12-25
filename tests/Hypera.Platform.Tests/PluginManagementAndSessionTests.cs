using System.Net;
using System.Net.Sockets;
using System.Text;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Plugins;
using Hypera.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class PluginManagementAndSessionTests
{
    private const string GameErh = "#HPR_FUNCS MOOD_NAME(INT level)\n";

    private const string GameErb = """
        @SYSTEM_TITLE
        PRINTFORML HOST=%HPR_ENV_HOST% PLUGINS={HPR_ENV_PLUGINS}
        IF HPR_HASINSTR("MOOD_NAME")
            PRINTFORML MOOD=%MOOD_NAME(1)%
        ELSE
            PRINTL MOOD=none
        ENDIF
        WAIT
        QUIT
        """;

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
    public async Task MultiUserServer_BlocksShippedPluginsByDefault_AllowsOperatorPluginsAndUserOrder()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.MultiUserServer);
        AuthResult reg = await ws.Auth.RegisterAsync("srv_admin", "StrongPass123!");
        Assert.True(reg.Succeeded);
        Guid userId = reg.User!.Id;

        GameApp app = await ws.Catalog.CreateAppAsync(userId, "Server Plugin Game", "Tests tenant plugin safety");

        byte[] lanternHpx = BuildHpxBytes("alice.lantern", LanternManifest, LanternErb);
        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(
            textEntries: new Dictionary<string, string>
            {
                ["CSV/GameBase.csv"] = "タイトル,ServerPluginGame\nバージョン,1000\n",
                ["ERB/EXTENSIONS.ERH"] = GameErh,
                ["ERB/TITLE.ERB"] = GameErb,
            },
            binaryEntries: new Dictionary<string, byte[]>
            {
                ["plugins/alice.lantern.hpx"] = lanternHpx,
            });

        _ = await ws.UploadAndPublishAsync(userId, userId, app.Id, "1.0.0", "en", zip);

        // 1. MultiUserServer defaults AllowShipped=false -> shipped plugin does NOT execute!
        RuntimeSessionSnapshot snap1 = await ws.Sessions.StartSessionAsync(userId, app.Id);
        string text1 = CollectText(snap1);
        Assert.Contains("HOST=server PLUGINS=1", text1);
        Assert.Contains("MOOD=none", text1);

        IPluginManagementService pluginSvc = ws.Services.GetRequiredService<IPluginManagementService>();
        Assert.True(pluginSvc.IsSupported);

        PluginOverviewDto overview1 = await pluginSvc.GetOverviewAsync(snap1.Summary.SessionId, userId, app.Id, "en");
        Assert.True(overview1.Policy.IsMultiUserServer);
        Assert.False(overview1.Policy.AllowShipped);
        Assert.False(overview1.Policy.CanEditPolicy);
        Assert.False(overview1.Policy.CanInstallPackages);
        Assert.Empty(overview1.Plugins);

        // Server rejects user policy mutation and .hpx upload
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            pluginSvc.SavePolicyAsync(userId, app.Id, new PluginPolicyUpdateDto(true, true, true, false, false)));
        PluginInstallResultDto blockedInstall = await pluginSvc.InstallPluginArchiveAsync(userId, app.Id, "alice.hpx", lanternHpx);
        Assert.False(blockedInstall.Succeeded);

        // 2. Operator installs alice.lantern.hpx into global server plugins directory -> runs!
        PlatformHostOptions opts = ws.Services.GetRequiredService<PlatformHostOptions>();
        File.WriteAllBytes(Path.Combine(opts.GetPluginsDirectory(), "alice.lantern.hpx"), lanternHpx);

        RuntimeSessionSnapshot snap2 = await ws.Sessions.RestartSessionAsync(userId, app.Id);
        string text2 = CollectText(snap2);
        Assert.Contains("MOOD=at ease", text2);

        PluginOverviewDto overview2 = await pluginSvc.GetOverviewAsync(snap2.Summary.SessionId, userId, app.Id, "en");
        PluginEntryDto entry = Assert.Single(overview2.Plugins);
        Assert.Equal("alice.lantern", entry.Id);
        Assert.Equal("Linked", entry.BindingState);
        Assert.False(entry.IsShipped);
        Assert.False(entry.CanRemove);
        Assert.Contains("MOOD_NAME", overview2.BindingReportText);

        // 3. User disables operator plugin in their own per-app plugins.json -> MOOD=none
        await pluginSvc.SaveOrderAsync(userId, app.Id, [new PluginOrderItemUpdate("alice.lantern", Enabled: false)]);
        RuntimeSessionSnapshot snap3 = await ws.Sessions.RestartSessionAsync(userId, app.Id);
        string text3 = CollectText(snap3);
        Assert.Contains("MOOD=none", text3);
    }

    [Fact]
    public async Task SingleUserLocalAdmin_ShippedInstallWrapPolicyAndRemoveRoundtrip()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin);
        AppUser localAdmin = await ws.Auth.GetOrEnsureLocalAdminAsync();
        Guid userId = localAdmin.Id;

        GameApp app = await ws.Catalog.CreateAppAsync(userId, "Local MAUI Plugin Game", "Tests local plugin manager");

        byte[] lanternHpx = BuildHpxBytes("alice.lantern", LanternManifest, LanternErb);
        byte[] candleHpx = BuildHpxBytes("bob.candle", CandleManifest, CandleErb);

        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(
            textEntries: new Dictionary<string, string>
            {
                ["CSV/GameBase.csv"] = "タイトル,LocalPluginGame\nバージョン,1000\n",
                ["ERB/EXTENSIONS.ERH"] = GameErh,
                ["ERB/TITLE.ERB"] = GameErb,
            },
            binaryEntries: new Dictionary<string, byte[]>
            {
                ["plugins/alice.lantern.hpx"] = lanternHpx,
            });

        _ = await ws.UploadAndPublishAsync(userId, userId, app.Id, "1.0.0", "en", zip);

        // 1. Local mode runs shipped plugin automatically
        RuntimeSessionSnapshot snap1 = await ws.Sessions.StartSessionAsync(userId, app.Id);
        string text1 = CollectText(snap1);
        Assert.Contains("MOOD=at ease", text1);

        IPluginManagementService pluginSvc = ws.Services.GetRequiredService<IPluginManagementService>();

        // Invalid .hpx upload is rejected cleanly
        PluginInstallResultDto badInstall = await pluginSvc.InstallPluginArchiveAsync(userId, app.Id, "corrupt.hpx", [1, 2, 3, 4]);
        Assert.False(badInstall.Succeeded);

        // 2. Install bob.candle.hpx -> wraps shipped alice.lantern with HPR_CALL_BASE!
        PluginInstallResultDto goodInstall = await pluginSvc.InstallPluginArchiveAsync(userId, app.Id, "bob.candle.hpx", candleHpx);
        Assert.True(goodInstall.Succeeded, goodInstall.ErrorMessage);
        Assert.Equal("bob.candle", goodInstall.PluginId);

        RuntimeSessionSnapshot snap2 = await ws.Sessions.RestartSessionAsync(userId, app.Id);
        string text2 = CollectText(snap2);
        Assert.Contains("MOOD=at ease by candlelight", text2);

        PluginOverviewDto overview = await pluginSvc.GetOverviewAsync(snap2.Summary.SessionId, userId, app.Id, "en");
        Assert.True(overview.Policy.CanEditPolicy);
        Assert.True(overview.Policy.CanInstallPackages);
        Assert.Equal(2, overview.Plugins.Count);
        PluginEntryDto candleRow = overview.Plugins.Single(static p => p.Id == "bob.candle");
        Assert.True(candleRow.CanRemove);
        Assert.Equal(1, candleRow.WrapCount);
        Assert.Contains("bob.candle", overview.BindingReportText);

        // 3. Turn off AllowShipped via local policy -> shipped alice.lantern excluded (and bob.candle requires it, so MOOD=none)
        await pluginSvc.SavePolicyAsync(userId, app.Id, new PluginPolicyUpdateDto(
            AllowPlugins: true,
            AllowShipped: false,
            AutoEnableNewPlugins: true,
            StrictConflicts: false,
            RequireVerified: false));
        RuntimeSessionSnapshot snap3 = await ws.Sessions.RestartSessionAsync(userId, app.Id);
        string text3 = CollectText(snap3);
        Assert.Contains("MOOD=none", text3);

        // 4. Remove installed bob.candle and re-enable shipped -> back to alice.lantern alone
        Assert.True(await pluginSvc.RemoveInstalledPluginAsync(userId, app.Id, "bob.candle"));
        await pluginSvc.SavePolicyAsync(userId, app.Id, new PluginPolicyUpdateDto(
            AllowPlugins: true,
            AllowShipped: true,
            AutoEnableNewPlugins: true,
            StrictConflicts: false,
            RequireVerified: false));
        RuntimeSessionSnapshot snap4 = await ws.Sessions.RestartSessionAsync(userId, app.Id);
        string text4 = CollectText(snap4);
        Assert.Contains("MOOD=at ease", text4);
        Assert.DoesNotContain("by candlelight", text4);
    }

    [Fact]
    public async Task SingleUserLocalAdmin_ConfigSecretsConsentHotApplyAndAsyncYieldPump_WorkEndToEnd()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin);
        AppUser localAdmin = await ws.Auth.GetOrEnsureLocalAdminAsync();
        Guid userId = localAdmin.Id;

        GameApp app = await ws.Catalog.CreateAppAsync(userId, "Async Plugin Host Game", "Tests v6.1 config/secret/consent/async pump");

        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string? receivedAuth = null;
        byte[] wavBytes = BuildMinimalSilentWav();
        string wavBase64 = Convert.ToBase64String(wavBytes);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Task serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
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

                receivedAuth = ctx.Request.Headers["Authorization"];
                await Task.Delay(60, cts.Token);
                byte[] reply = Encoding.UTF8.GetBytes("PONG");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                ctx.Response.ContentLength64 = reply.Length;
                await ctx.Response.OutputStream.WriteAsync(reply);
                ctx.Response.Close();
            }
        }, cts.Token);

        try
        {
            const string asyncManifest = """
                {
                  "schema": 1,
                  "id": "demo.async",
                  "version": "1.0.0",
                  "name": "Demo Async",
                  "author": "Tester",
                  "engine": "6.1",
                  "capabilities": {
                    "network": ["config:endpoint"],
                    "storage": true
                  },
                  "config": [
                    { "key": "endpoint", "type": "string", "label": "Endpoint", "default": "http://127.0.0.1:9/ping" },
                    { "key": "prefix", "type": "string", "label": "Prefix", "default": "INIT" },
                    { "key": "apiKey", "type": "secret", "label": "API Key" }
                  ],
                  "instructions": [
                    { "name": "PING_API", "params": ["STR wavB64"], "handler": "PING_API_IMPL" }
                  ]
                }
                """;

            const string asyncErb = """
                @PING_API_IMPL(WAV_B64)
                #DIMS WAV_B64
                #DIM DYNAMIC TID
                TID = HPR_HTTP("GET", HPR_CFG_GETS("endpoint"))
                IF HPR_CFG_GET("apiKey") == 1
                    HPR_HTTP_SECRET TID, "Authorization", "Bearer ", "apiKey"
                ENDIF
                HPR_HTTP_SEND TID
                HPR_TASK_WAIT TID, 10000
                IF RESULT == 3 && HPR_HTTP_STATUS(TID) == 200
                    HPR_STORE_SAVE "last", HPR_TASK_TEXT(TID)
                    HPR_AUDIO_PLAY 2, WAV_B64
                    PRINTFORML REPLY=%HPR_CFG_GETS("prefix")%:%HPR_TASK_TEXT(TID)%
                ELSE
                    PRINTFORML FAILED=%HPR_CFG_GETS("prefix")%:%HPR_TASK_ERROR(TID)%
                ENDIF
                RETURN
                """;

            byte[] asyncHpx = BuildHpxBytes("demo.async", asyncManifest, asyncErb);
            string gameErb = $$"""
                @SYSTEM_TITLE
                PRINTL READY
                $LOOP
                INPUT
                IF RESULT == 1
                    PING_API "{{wavBase64}}"
                    GOTO LOOP
                ENDIF
                QUIT
                """;

            using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(
                textEntries: new Dictionary<string, string>
                {
                    ["CSV/GameBase.csv"] = "タイトル,AsyncHostTest\nバージョン,1000\n",
                    ["ERB/EXTENSIONS.ERH"] = "#HPR_INSTR PING_API(STR wavB64)\n",
                    ["ERB/TITLE.ERB"] = gameErb,
                },
                binaryEntries: new Dictionary<string, byte[]>
                {
                    ["plugins/demo.async.hpx"] = asyncHpx,
                });

            _ = await ws.UploadAndPublishAsync(userId, userId, app.Id, "1.0.0", "en", zip);

            IPluginManagementService pluginSvc = ws.Services.GetRequiredService<IPluginManagementService>();
            PlatformHostOptions hostOpts = ws.Services.GetRequiredService<PlatformHostOptions>();

            // 1. Start before network consent: overview exposes needs & config schema, network blocked by consent
            RuntimeSessionSnapshot snap1 = await ws.Sessions.StartSessionAsync(userId, app.Id);
            Assert.Equal(EngineStepStatus.WaitingInput, snap1.Summary.EngineStatus);

            PluginOverviewDto overview1 = await pluginSvc.GetOverviewAsync(snap1.Summary.SessionId, userId, app.Id, "en");
            PluginEntryDto entry1 = Assert.Single(overview1.Plugins);
            Assert.Equal("demo.async", entry1.Id);
            Assert.False(entry1.NetworkAllowed);
            Assert.NotNull(entry1.Needs);
            Assert.Contains("config:endpoint", entry1.Needs!.NetworkHosts);
            Assert.True(entry1.Needs.Storage);
            Assert.NotNull(entry1.ConfigFields);
            Assert.Equal(3, entry1.ConfigFields!.Count);
            PluginConfigFieldDto secretField1 = entry1.ConfigFields.Single(static f => f.Key == "apiKey");
            Assert.Equal("secret", secretField1.Kind);
            Assert.False(secretField1.IsSecretSet);

            // 2. Save config + secret + network consent -> hot-applies to active session and separates secrets from settings
            string endpointUrl = $"http://127.0.0.1:{port}/ping";
            await pluginSvc.SavePluginConfigAsync(
                snap1.Summary.SessionId,
                userId,
                app.Id,
                "demo.async",
                new Dictionary<string, string?>
                {
                    ["endpoint"] = endpointUrl,
                    ["prefix"] = "HOT",
                },
                new Dictionary<string, string?>
                {
                    ["apiKey"] = "tok-super-secret-99",
                },
                allowNetwork: true);

            string settingsFile = hostOpts.GetUserAppPluginConfigPath(userId, app.Id);
            string secretsFile = hostOpts.GetUserAppPluginSecretsPath(userId, app.Id);
            Assert.True(File.Exists(settingsFile));
            Assert.True(File.Exists(secretsFile));
            string settingsText = File.ReadAllText(settingsFile);
            Assert.Contains("HOT", settingsText, StringComparison.Ordinal);
            Assert.DoesNotContain("tok-super-secret-99", settingsText, StringComparison.Ordinal);
            Assert.Contains("tok-super-secret-99", File.ReadAllText(secretsFile), StringComparison.Ordinal);

            PluginOverviewDto overview2 = await pluginSvc.GetOverviewAsync(snap1.Summary.SessionId, userId, app.Id, "en");
            PluginEntryDto entry2 = Assert.Single(overview2.Plugins);
            Assert.True(entry2.NetworkAllowed);
            PluginConfigFieldDto secretField2 = entry2.ConfigFields!.Single(static f => f.Key == "apiKey");
            Assert.True(secretField2.IsSecretSet);
            Assert.Equal(string.Empty, secretField2.Value);
            Assert.Equal("HOT", entry2.ConfigFields!.Single(static f => f.Key == "prefix").Value);

            // 3. Submit input=1 -> triggers WaitingAsync -> YieldPump awaits WhenAsyncReady -> resumes & plays HPR_AUDIO_PLAY!
            using ISessionFrameSubscription sub = ws.Sessions.SubscribeSessionFrames(snap1.Summary.SessionId, userId);
            long gen = snap1.Display.PendingInput!.GenerationId;
            RuntimeSessionSnapshot afterSubmit = await ws.Sessions.SubmitInputAsync(
                snap1.Summary.SessionId,
                userId,
                new InputResponse(gen, IntValue: 1));

            // Wait for background async yield pump to finish and return to WaitingInput
            if (afterSubmit.Summary.EngineStatus != EngineStepStatus.WaitingInput)
            {
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await foreach (SessionFrameSignal sig in sub.Frames.ReadAllAsync(waitCts.Token))
                {
                    if (sig.EngineStatus == EngineStepStatus.WaitingInput)
                    {
                        break;
                    }
                }
            }

            RuntimeSessionRenderState? finalState = await ws.Sessions.GetSessionRenderStateAsync(snap1.Summary.SessionId, userId);
            Assert.NotNull(finalState);
            Assert.Equal(EngineStepStatus.WaitingInput, finalState!.Summary.EngineStatus);
            string renderedText = string.Join('\n', finalState.Scene.VisibleLines.Select(static l => l.PlainText));
            Assert.Contains("REPLY=HOT:PONG", renderedText, StringComparison.Ordinal);
            Assert.Equal("Bearer tok-super-secret-99", receivedAuth);

            // Verify HPR_AUDIO_PLAY propagated into WebAudioTracker as PlaySoundEffectData
            Assert.Contains(
                finalState.Audio.RecentEvents,
                static e => e.Kind == WebAudioEventKind.PlaySoundEffectData
                    && e.ChannelIndex == 1
                    && !string.IsNullOrWhiteSpace(e.InlineAudioBase64));

            // Verify HPR_STORE_SAVE persisted in per-app save directory
            string storeFile = Path.Combine(hostOpts.GetUserAppSaveDirectory(userId, app.Id), "dat", "plugin_demo.async.json");
            Assert.True(File.Exists(storeFile));
            Assert.Contains("PONG", File.ReadAllText(storeFile), StringComparison.Ordinal);
        }
        finally
        {
            cts.Cancel();
            listener.Close();
            try { await serverTask; } catch { }
        }
    }

    private static byte[] BuildMinimalSilentWav()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII);
        bw.Write("RIFF"u8);
        bw.Write(40);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(8000);
        bw.Write(16000);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(4);
        bw.Write(0);
        return ms.ToArray();
    }

    private static string CollectText(RuntimeSessionSnapshot snapshot) =>
        string.Join('\n', snapshot.Display.Operations.Where(static o => o.Text is not null).Select(static o => o.Text));

    private static byte[] BuildHpxBytes(string folderName, string manifestJson, string erbContent)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_hpx_build_{Guid.NewGuid():N}", folderName);
        Directory.CreateDirectory(Path.Combine(tempDir, "ERB"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "plugin.json"), manifestJson);
            File.WriteAllText(Path.Combine(tempDir, "ERB", "MAIN.ERB"), erbContent);
            PluginLoadResult loaded = PluginPackage.Open(tempDir);
            Assert.True(loaded.Package is not null, string.Join('\n', loaded.Problems.Select(static p => p.ToString())));
            return PluginPackageWriter.ToBytes(loaded.Package);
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
}
