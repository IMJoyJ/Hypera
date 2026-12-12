using Hypera.Persistence.Replay;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class ReplaySessionTests
{
    private static MemoryStream CreateReplayGameZip() => PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
    {
        ["CSV/GameBase.csv"] = "タイトル,PlatformReplayTest\nコード,4200\nバージョン,1000\n",
        ["ERB/MAIN.ERB"] = """
            @SYSTEM_TITLE
            #DIM DYNAMIC TURN = 0
            #DIM DYNAMIC DENOM = 1
            MONEY = 0
            WHILE TURN < 8
                RANDOMIZE
                MONEY += RAND(1000)
                PRINTFORML TURN={TURN}|MONEY={MONEY}|MS={GETMILLISECOND()}
                INPUT
                IF RESULT == 999
                    DENOM = 0
                    PRINTFORML CRASH={100 / DENOM}
                ENDIF
                MONEY += RESULT
                TURN += 1
            WEND
            PRINTFORML DONE={MONEY}
            QUIT
            """,
    });

    [Fact]
    public async Task MultiUserServer_EnforcesOwnership_AndSupportsRecordPlaySeekAndTakeover()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.MultiUserServer);
        AppUser admin = (await ws.Auth.RegisterAsync("replay_admin", "StrongPass!123")).User!;
        AppUser playerA = (await ws.Auth.RegisterAsync("replay_player_a", "StrongPass!123")).User!;
        AppUser playerB = (await ws.Auth.RegisterAsync("replay_player_b", "StrongPass!123")).User!;

        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "ReplayApp");
        using MemoryStream zip = CreateReplayGameZip();
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "en", zip);

        // Regular player CAN record & replay their own session, while other users are strictly blocked.
        RuntimeSessionSnapshot started = await ws.Sessions.StartSessionAsync(playerA.Id, app.Id);
        Guid sid = started.Summary.SessionId;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.StartSessionReplayRecordingAsync(sid, playerB.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ws.Sessions.ExportSessionMinimalReproAsync(sid, playerB.Id));

        // Start recording on playerA's own session with keyframe every 2 inputs
        ReplayLiveSnapshot recStart = await ws.Sessions.StartSessionReplayRecordingAsync(sid, playerA.Id, keyframeInterval: 2);
        Assert.Equal(ReplayMode.Recording, recStart.Mode);
        Assert.True(recStart.StartsFromSnapshot);

        long[] inputs = [10, 20, 30, 40];
        for (int i = 0; i < inputs.Length; i++)
        {
            RuntimeSessionRenderState? rs = await ws.Sessions.GetSessionRenderStateAsync(sid, playerA.Id);
            Assert.NotNull(rs?.PendingInput);
            await ws.Sessions.SubmitInputAsync(sid, playerA.Id, new InputResponse(rs!.PendingInput!.GenerationId, IntValue: inputs[i]));
        }

        RuntimeReplayExport? export = await ws.Sessions.StopSessionReplayRecordingAsync(sid, playerA.Id, saveTape: true);
        Assert.NotNull(export);
        Assert.Equal(4, export!.Header.InputEventCount);
        Assert.True(export.Header.KeyframeCount >= 2);
        Assert.NotEmpty(export.HrepBytes);

        // Start playback of the exported tape on a fresh session for playerB
        RuntimeSessionSnapshot sessionB = await ws.Sessions.StartSessionAsync(playerB.Id, app.Id);
        Guid sidB = sessionB.Summary.SessionId;

        SessionReplayPlaybackResult playInit = await ws.Sessions.StartSessionReplayPlaybackAsync(sidB, playerB.Id, export.HrepBytes);
        Assert.True(playInit.Succeeded, playInit.ErrorMessage);
        Assert.Equal(ReplayMode.Playing, playInit.Status.Mode);
        Assert.Equal(4, playInit.Status.TotalInputCount);

        // Step forward 2 turns, then seek to turn 4, then seek back to turn 1
        SessionReplayStepResult step2 = await ws.Sessions.StepSessionReplayAsync(sidB, playerB.Id, steps: 2);
        Assert.True(step2.Succeeded, step2.ErrorMessage);
        Assert.Equal(2, step2.Status.CurrentInputIndex);

        SessionReplayStepResult seek4 = await ws.Sessions.SeekSessionReplayAsync(sidB, playerB.Id, 4);
        Assert.True(seek4.Succeeded, seek4.ErrorMessage);
        Assert.Equal(4, seek4.Status.CurrentInputIndex);

        SessionReplayStepResult seek1 = await ws.Sessions.SeekSessionReplayAsync(sidB, playerB.Id, 1);
        Assert.True(seek1.Succeeded, seek1.ErrorMessage);
        Assert.Equal(1, seek1.Status.CurrentInputIndex);

        // Detach and take over live play seamlessly
        RuntimeSessionSnapshot liveSnap = await ws.Sessions.StopSessionReplayPlaybackAsync(sidB, playerB.Id);
        Assert.Equal(EngineStepStatus.WaitingInput, liveSnap.Summary.EngineStatus);
        ReplayLiveSnapshot afterTakeover = await ws.Sessions.GetSessionReplayStatusAsync(sidB, playerB.Id);
        Assert.Equal(ReplayMode.Idle, afterTakeover.Mode);
    }

    [Fact]
    public async Task AutoRollbackFault_ExportsMinimalRepro_ThatReproducesCrash()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin);
        AppUser localAdmin = await ws.Auth.GetOrEnsureLocalAdminAsync();

        GameApp app = await ws.Catalog.CreateAppAsync(localAdmin.Id, "FaultReproApp");
        using MemoryStream zip = CreateReplayGameZip();
        await ws.UploadAndPublishAsync(localAdmin.Id, localAdmin.Id, app.Id, "v1.0", "en", zip);

        RuntimeSessionSnapshot started = await ws.Sessions.StartSessionAsync(localAdmin.Id, app.Id);
        Guid sid = started.Summary.SessionId;

        // Play one normal turn, then send 999 to trigger DivideByZeroException (auto-rolled back by platform).
        RuntimeSessionRenderState? s0 = await ws.Sessions.GetSessionRenderStateAsync(sid, localAdmin.Id);
        await ws.Sessions.SubmitInputAsync(sid, localAdmin.Id, new InputResponse(s0!.PendingInput!.GenerationId, IntValue: 5));

        RuntimeSessionRenderState? s1 = await ws.Sessions.GetSessionRenderStateAsync(sid, localAdmin.Id);
        RuntimeSessionSnapshot faultSnap = await ws.Sessions.SubmitInputAsync(sid, localAdmin.Id, new InputResponse(s1!.PendingInput!.GenerationId, IntValue: 999));
        Assert.True(faultSnap.AutoRolledBackOnFault);

        // Export minimal repro package without ever manually recording!
        RuntimeReplayExport repro = await ws.Sessions.ExportSessionMinimalReproAsync(sid, localAdmin.Id);
        Assert.True(repro.Header.IsMinimalRepro);
        Assert.Equal(1, repro.Header.InputEventCount);
        Assert.NotNull(repro.Header.FaultSummary);
        Assert.Equal(nameof(DivideByZeroException), repro.Header.FaultSummary!.ExceptionType);

        // Loading and stepping the minimal repro reproduces the exact crash!
        SessionReplayPlaybackResult init = await ws.Sessions.StartSessionReplayPlaybackAsync(sid, localAdmin.Id, repro.HrepBytes);
        Assert.True(init.Succeeded, init.ErrorMessage);
        SessionReplayStepResult step = await ws.Sessions.StepSessionReplayAsync(sid, localAdmin.Id, steps: 1);
        Assert.True(step.Succeeded, step.ErrorMessage);
        Assert.True(step.FaultReproduced);
    }
}
