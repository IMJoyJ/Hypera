using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Plugins;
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
