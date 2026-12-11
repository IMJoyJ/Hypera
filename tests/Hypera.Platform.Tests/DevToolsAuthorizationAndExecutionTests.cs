using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class DevToolsAuthorizationAndExecutionTests
{
    private static MemoryStream CreateDevToolsTestZip() => PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
    {
        ["CSV/GameBase.csv"] = "タイトル,DevToolsTest\nバージョン,1000\n",
        ["CSV/Base.csv"] = "0,体力\n",
        ["CSV/Chara0.csv"] = "番号,0\n名前,Tester\n呼び名,Tester\n基礎,0,500\n",
        ["ERB/MAIN.ERB"] = """
            @SYSTEM_TITLE
            MONEY = 1000
            ADDCHARA 0
            TARGET = 0
            PRINTL Ready
            INPUT
            MONEY -= 250
            INPUT
            QUIT
            """,
    });

    [Fact]
    public async Task MultiUserServer_BlocksRegularUsers_AndAllowsAdminsOnOwnSession()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.MultiUserServer);
        AppUser admin = (await ws.Auth.RegisterAsync("admin_user", "StrongPass!123")).User!;
        AppUser player = (await ws.Auth.RegisterAsync("normal_player", "StrongPass!123")).User!;
        Assert.Equal(UserRole.Admin, admin.Role);
        Assert.Equal(UserRole.User, player.Role);

        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "DevToolsAuthApp");
        using MemoryStream zip = CreateDevToolsTestZip();
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "zh-CN", zip);

        // Regular player starts a session -> all DevTools APIs MUST reject with UnauthorizedAccessException.
        RuntimeSessionSnapshot playerSnap = await ws.Sessions.StartSessionAsync(player.Id, app.Id);
        Guid playerSid = playerSnap.Summary.SessionId;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.GetSessionCharactersAsync(playerSid, player.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.ListSessionVariablesAsync(playerSid, player.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.SetSessionVariableAsync(playerSid, player.Id, VariableInspectorScope.Global, "MONEY", [], "99999"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.ScanSessionVariablesAsync(playerSid, player.Id, SessionVariableScanAction.FirstScan, new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 1000)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.ExecuteSessionSideConsoleAsync(playerSid, player.Id, "MONEY = 99999"));

        // Admin cannot access another user's session either (session ownership check).
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.ListSessionVariablesAsync(playerSid, admin.Id));

        // Admin on their own session can inspect, edit (with Undo), scan, and run Side Console blocks.
        RuntimeSessionSnapshot adminSnap = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        Guid adminSid = adminSnap.Summary.SessionId;

        IReadOnlyList<CharacterRosterEntry> chars = await ws.Sessions.GetSessionCharactersAsync(adminSid, admin.Id);
        Assert.Single(chars);
        Assert.Equal("Tester", chars[0].Name);

        VariableMutationResult edit = await ws.Sessions.SetSessionVariableAsync(
            adminSid,
            admin.Id,
            VariableInspectorScope.Global,
            "MONEY",
            [],
            "4321",
            captureUndoCheckpoint: true);
        Assert.True(edit.Success);
        Assert.Equal("1000", edit.PreviousValue);
        Assert.Equal("4321", edit.NewValue);

        SideConsoleExecutionResult block = await ws.Sessions.ExecuteSessionSideConsoleAsync(
            adminSid,
            admin.Id,
            "FOR LOCAL, 0, 3\nMONEY += 100\nNEXT\nPRINTFORML NOW={MONEY}");
        Assert.True(block.Success, block.ErrorMessage);
        Assert.True(block.ExecutedAsBlock);
        Assert.Contains("NOW=4621", block.OutputText);

        // Undo reverts Side Console mutation back to 4321.
        await ws.Sessions.UndoSessionAsync(adminSid, admin.Id);
        VariableElementsPage? moneyPage = await ws.Sessions.InspectSessionVariableAsync(adminSid, admin.Id, "MONEY");
        Assert.NotNull(moneyPage);
        Assert.Equal(4321L, moneyPage!.Entries[0].IntValue);
    }

    [Fact]
    public async Task SingleUserLocalAdmin_SupportsScannerAndSideConsoleEndToEnd()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin);
        AppUser localAdmin = await ws.Auth.GetOrEnsureLocalAdminAsync();
        GameApp app = await ws.Catalog.CreateAppAsync(localAdmin.Id, "LocalDevToolsApp");
        using MemoryStream zip = CreateDevToolsTestZip();
        await ws.UploadAndPublishAsync(localAdmin.Id, localAdmin.Id, app.Id, "v1.0", "zh-CN", zip);

        RuntimeSessionSnapshot started = await ws.Sessions.StartSessionAsync(localAdmin.Id, app.Id);
        Guid sid = started.Summary.SessionId;

        VariableScanResult first = await ws.Sessions.ScanSessionVariablesAsync(
            sid,
            localAdmin.Id,
            SessionVariableScanAction.FirstScan,
            new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 1000));
        Assert.Contains(first.Candidates, c => c.VariableName.Equals("MONEY", StringComparison.OrdinalIgnoreCase));

        RuntimeSessionRenderState? state0 = await ws.Sessions.GetSessionRenderStateAsync(sid, localAdmin.Id);
        await ws.Sessions.SubmitInputAsync(sid, localAdmin.Id, new InputResponse(state0!.PendingInput!.GenerationId, IntValue: 0));

        VariableScanResult narrowed = await ws.Sessions.ScanSessionVariablesAsync(
            sid,
            localAdmin.Id,
            SessionVariableScanAction.NextScan,
            new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 750));
        Assert.Contains(narrowed.Candidates, c => c.VariableName.Equals("MONEY", StringComparison.OrdinalIgnoreCase) && c.CurrentIntValue == 750);
    }
}
