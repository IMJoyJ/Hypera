using Hypera.Mcp.Sessions;
using Hypera.Runtime;
using SkiaSharp;
using Xunit;

namespace Hypera.Mcp.Tests;

public sealed class DisplayAndAnimationTests
{
    [Fact]
    public async Task Stepping_TimedWait_ShortRefreshTinput_AndAnyKeyWaitAutoAdvanceAndOverride()
    {
        const string script = """
            @SYSTEM_TITLE
            PRINTL STEP_START
            TWAIT 5000, 1
            TINPUT 1, 0, 0, ""
            CLEARLINE 1
            PRINTW WAIT_LINE_1
            PRINTW WAIT_LINE_2
            PRINTW WAIT_LINE_3
            PRINTL [0] Trigger Manual Wait
            PRINTL [1] End
            INPUT
            IF RESULT == 0
                PRINTW MANUAL_WAIT_1
                PRINTW MANUAL_WAIT_2
                PRINTL AFTER_MANUAL_WAITS
                INPUT
            ENDIF
            """;

        using var tmp = new TempTestDir();
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "waits", script);
        await using var manager = new McpSessionManager();

        McpTurnResult boot = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir });
        Assert.Equal(EngineStepStatus.WaitingInput, boot.Status);
        Assert.NotNull(boot.PendingInput);
        Assert.Equal(InputRequestKind.IntValue, boot.PendingInput!.Kind);
        Assert.True(boot.Counters.TimedWaitsSkipped >= 2);
        Assert.Equal(3, boot.Counters.WaitsSkipped);
        Assert.Contains("WAIT_LINE_1", boot.FormattedOutput);
        Assert.Contains("WAIT_LINE_3", boot.FormattedOutput);
        Assert.Contains("[INPUT] kind=IntValue", boot.FormattedOutput);
        Assert.Contains("loc=@SYSTEM_TITLE:", boot.FormattedOutput);
        Assert.DoesNotContain("sav_mode", boot.FormattedOutput, StringComparison.OrdinalIgnoreCase);

        // Single-turn override: autoAdvanceWait=false stops at the first PRINTW (AnyKey)
        McpTurnResult paused = await manager.SendInputAsync(
            boot.SessionId,
            new McpInputOptions { Value = "0", AutoAdvanceWait = false });
        Assert.Equal(EngineStepStatus.WaitingInput, paused.Status);
        Assert.Equal(InputRequestKind.AnyKey, paused.PendingInput!.Kind);
        Assert.Contains("MANUAL_WAIT_1", paused.FormattedOutput);
        Assert.DoesNotContain("MANUAL_WAIT_2", paused.FormattedOutput);

        // Resume with default autoAdvanceWait=true advances through remaining waits
        McpTurnResult resumed = await manager.SendInputAsync(
            boot.SessionId,
            new McpInputOptions { Value = "", IncludeLoc = false });
        Assert.Equal(InputRequestKind.IntValue, resumed.PendingInput!.Kind);
        Assert.Contains("MANUAL_WAIT_2", resumed.FormattedOutput);
        Assert.Contains("AFTER_MANUAL_WAITS", resumed.FormattedOutput);
        Assert.DoesNotContain("| loc=", resumed.FormattedOutput);
    }

    [Fact]
    public async Task Stepping_ShortTimeoutMouseClickAnimation_AutoSkipFallbackAndUntimedMouseClick()
    {
        const string script = """
            @SYSTEM_TITLE
            PRINTL [1] Finite Animation
            PRINTL [2] Infinite Animation
            PRINTL [3] Untimed MouseClick
            INPUT
            IF RESULT == 1
                FOR LOCAL, 0, 5
                    PRINTFORML FRAME_{LOCAL}
                    INPUTMOUSEKEY 80
                    CLEARLINE 1
                NEXT
                PRINTL FINITE_ANIM_DONE
                INPUT
            ELSEIF RESULT == 2
                LOCAL = 0
                WHILE 1
                    PRINTFORML INF_FRAME_{LOCAL}
                    INPUTMOUSEKEY 80
                    CLEARLINE 1
                    IF RESULT:0 == 1 || RESULT:0 == 3
                        BREAK
                    ENDIF
                    LOCAL += 1
                WEND
                PRINTFORML INF_BROKEN_AT_{LOCAL}
                INPUT
            ELSEIF RESULT == 3
                PRINTL CLICK_ME
                INPUTMOUSEKEY
                PRINTFORML MOUSE_RES {RESULT:0} {RESULT:1} {RESULT:2} {RESULT:3} {MOUSEX()} {MOUSEY()}
                INPUT
            ENDIF
            """;

        using var tmp = new TempTestDir();
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "anim", script);
        await using var manager = new McpSessionManager();

        // 1. Finite 5-frame animation auto-skips cleanly
        McpTurnResult s1 = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir, MaxAnimationFrames = 20 });
        McpTurnResult r1 = await manager.SendInputAsync(s1.SessionId, new McpInputOptions { Value = "1" });
        Assert.Equal(5, r1.Counters.AnimationFramesSkipped);
        Assert.False(r1.Counters.AnimationInterruptedByFallback);
        Assert.Contains("FINITE_ANIM_DONE", r1.FormattedOutput);
        Assert.Equal(InputRequestKind.IntValue, r1.PendingInput!.Kind);

        // 2. Infinite animation hits threshold (10) and breaks via click fallback
        McpTurnResult s2 = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir, MaxAnimationFrames = 10 });
        McpTurnResult r2 = await manager.SendInputAsync(s2.SessionId, new McpInputOptions { Value = "2" });
        Assert.Equal(10, r2.Counters.AnimationFramesSkipped);
        Assert.True(r2.Counters.AnimationInterruptedByFallback);
        Assert.Contains("INF_BROKEN_AT_10", r2.FormattedOutput);
        Assert.Contains("[NOTE]", r2.FormattedOutput);

        // 3. Untimed INPUTMOUSEKEY pauses as a real prompt and accepts mouse coords
        McpTurnResult s3 = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir });
        McpTurnResult r3 = await manager.SendInputAsync(s3.SessionId, new McpInputOptions { Value = "3" });
        Assert.Equal(InputRequestKind.MouseClick, r3.PendingInput!.Kind);
        Assert.Null(r3.PendingInput.TimeoutMilliseconds);

        McpTurnResult clickRes = await manager.SendInputAsync(
            s3.SessionId,
            new McpInputOptions { MouseX = 120, MouseY = 240, MouseButton = 1 });
        Assert.Contains("MOUSE_RES 1 1048576 120 -360 120 -360", clickRes.FormattedOutput);
    }

    [Fact]
    public async Task Stepping_NormalTimedTinput_VirtualClockPause_SupportsInTimeAndTimeoutBranches()
    {
        const string script = """
            @SYSTEM_TITLE
            PRINTL QUICK_DRAW
            TINPUT 30000, 99, 1, "TIMED_OUT_MSG"
            IF RESULT == 99
                PRINTL BRANCH_TIMEOUT
            ELSE
                PRINTFORML BRANCH_ANSWERED_{RESULT}
            ENDIF
            INPUT
            """;

        using var tmp = new TempTestDir();
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "tinput", script);
        await using var manager = new McpSessionManager();

        McpTurnResult boot = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir });
        Assert.Equal(InputRequestKind.IntValue, boot.PendingInput!.Kind);
        Assert.Equal(30000L, boot.PendingInput.TimeoutMilliseconds);
        Assert.Contains("timeout=30000ms", boot.FormattedOutput);

        await manager.SaveMemorySnapshotAsync(boot.SessionId, "at_tinput");

        // Answered in time
        McpTurnResult answered = await manager.SendInputAsync(boot.SessionId, new McpInputOptions { Value = "42" });
        Assert.Contains("BRANCH_ANSWERED_42", answered.FormattedOutput);

        // Restore and test timeout branch
        await manager.RestoreMemorySnapshotAsync(boot.SessionId, "at_tinput");
        McpTurnResult timedOut = await manager.SendInputAsync(boot.SessionId, new McpInputOptions { Timeout = true });
        Assert.Contains("TIMED_OUT_MSG", timedOut.FormattedOutput);
        Assert.Contains("BRANCH_TIMEOUT", timedOut.FormattedOutput);
    }

    [Fact]
    public async Task Stepping_BatchQueue_BinputRejectStopsEarly_AndStepGuardCatchesInfiniteLoop()
    {
        const string script = """
            @SYSTEM_TITLE
            PRINTL [1] Valid One
            PRINTL [2] Loop Forever
            BINPUT
            IF RESULT == 1
                PRINTL ENTERED_STEP_2
                PRINTL [10] Finish
                BINPUT
                PRINTFORML FINAL_{RESULT}
                QUIT
            ELSEIF RESULT == 2
                PRINTL ENTERING_INFINITE_LOOP
                WHILE 1
                    LOCAL += 1
                WEND
            ENDIF
            """;

        using var tmp = new TempTestDir();
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "binput", script);
        await using var manager = new McpSessionManager();

        // 1. BINPUT indicator + single & batch invalid button rejection notes
        McpTurnResult s1 = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir });
        Assert.True(s1.PendingInput!.IsButtonOnly);
        Assert.Contains("kind=IntValue(BINPUT)", s1.FormattedOutput);

        McpTurnResult badSingle = await manager.SendInputAsync(
            s1.SessionId,
            new McpInputOptions { Value = "999" });
        Assert.True(badSingle.Counters.StoppedEarly);
        Assert.Contains("[NOTE] Input not accepted:", badSingle.FormattedOutput);
        Assert.DoesNotContain("Batch input stopped early", badSingle.FormattedOutput);

        McpTurnResult badBatch = await manager.SendInputAsync(
            s1.SessionId,
            new McpInputOptions { Inputs = ["999", "1"] });
        Assert.True(badBatch.Counters.StoppedEarly);
        Assert.Equal(0, badBatch.Counters.BatchInputsConsumed);
        Assert.Contains("[NOTE] Batch input stopped early (0/2 consumed):", badBatch.FormattedOutput);
        Assert.Contains("rejected", badBatch.Counters.EarlyStopReason, StringComparison.OrdinalIgnoreCase);

        // Valid batch runs both inputs sequentially to completion
        McpTurnResult okBatch = await manager.SendInputAsync(
            s1.SessionId,
            new McpInputOptions { Inputs = ["1", "10"] });
        Assert.Equal(2, okBatch.Counters.BatchInputsConsumed);
        Assert.Equal(EngineStepStatus.Completed, okBatch.Status);
        Assert.Contains("FINAL_10", okBatch.FormattedOutput);

        // 2. Infinite loop triggers VM step guard cleanly
        McpTurnResult s2 = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir, MaxStepIterations = 5_000 });
        McpTurnResult guarded = await manager.SendInputAsync(s2.SessionId, new McpInputOptions { Value = "2" });
        Assert.True(guarded.StepGuardTriggered);
        Assert.Contains("ENTERING_INFINITE_LOOP", guarded.FormattedOutput);
        Assert.Contains("StepGuardExceeded", guarded.FormattedOutput);
        Assert.Contains("call input with empty value to continue", guarded.FormattedOutput);
        Assert.Contains("loc=@SYSTEM_TITLE:", guarded.FormattedOutput);
    }

    [Fact]
    public async Task Stepping_StepGuardExceeded_ContinuesCleanlyOnEmptyInput_AndDefaultLimitIs200M()
    {
        Assert.Equal(200_000_000, McpSessionDefaults.DefaultMaxStepIterations);

        const string script = """
            @SYSTEM_TITLE
            PRINTL [1] Run Long Loop
            BINPUT
            LOCAL = 0
            FOR LOCAL:1, 0, 4000
                LOCAL += 1
            NEXT
            PRINTFORML LOOP_DONE_{LOCAL}
            PRINTL [9] Exit
            BINPUT
            QUIT
            """;

        using var tmp = new TempTestDir();
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "stepguard_continue", script);
        await using var manager = new McpSessionManager();

        McpTurnResult boot = await manager.LoadGameAsync(new McpLoadGameOptions
        {
            Path = gameDir,
            MaxStepIterations = 3_000,
        });

        McpTurnResult turn = await manager.SendInputAsync(boot.SessionId, new McpInputOptions { Value = "1" });
        Assert.True(turn.StepGuardTriggered);
        Assert.Contains("StepGuardExceeded", turn.FormattedOutput);

        int continuations = 0;
        while (turn.StepGuardTriggered && continuations < 20)
        {
            continuations++;
            turn = await manager.SendInputAsync(boot.SessionId, new McpInputOptions());
        }

        Assert.False(turn.StepGuardTriggered);
        Assert.Equal(EngineStepStatus.WaitingInput, turn.Status);
        Assert.Contains("LOOP_DONE_4000", turn.FormattedOutput);
        Assert.Contains("[9]", turn.FormattedOutput);
    }

    [Fact]
    public async Task DisplayFormatter_IncrementalVsRedraw_Images_Cbg_ButtonCap_AndSkiaScreenshot()
    {
        // Create a tiny valid 8x8 PNG resource so SpriteRegistry resolves a file-backed sprite too
        byte[] pngBytes;
        using (var bmp = new SKBitmap(8, 8))
        {
            bmp.Erase(SKColors.CornflowerBlue);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            pngBytes = data.ToArray();
        }

        const string script = """
            @SYSTEM_TITLE
            GCREATE 5, 64, 48
            GCLEAR 5, 0xFF336699
            SPRITECREATE "dyn_card", 5
            HTML_PRINT "<img src='hero_icon' width='32px' height='32px'> <button value='7'><img src='dyn_card' width='64px' height='48px'></button>"
            CBGSETBUTTONSPRITE 77, "dyn_card", "dyn_card", 10, 20, -1, "Card Button"
            SETBGIMAGE hero_icon, 5, 100
            PRINTL INITIAL_LINE
            FOR LOCAL, 0, 46
                PRINTFORML [{LOCAL}] Option {LOCAL}
            NEXT
            INPUT
            IF RESULT == 0
                PRINTL INCREMENTAL_ONLY_LINE
                INPUT
            ELSEIF RESULT == 1
                CLEARLINE 50
                PRINTL REDRAWN_FRESH_SCREEN
                INPUT
            ENDIF
            """;

        using var tmp = new TempTestDir();
        var extra = new Dictionary<string, byte[]>
        {
            ["resources/hero.png"] = pngBytes,
            ["resources/sprites.csv"] = "hero_icon,hero.png,0,0,8,8\r\n"u8.ToArray(),
        };
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "display", script, extraFiles: extra);
        await using var manager = new McpSessionManager();

        McpTurnResult boot = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir });
        Assert.False(boot.ScreenRedrawn);
        Assert.Contains("[IMG src=\"hero_icon\" 32x32 -> resources/hero.png]", boot.FormattedOutput);
        Assert.Contains("[IMG_BTN value=7 src=\"dyn_card\" 64x48 -> G:5]", boot.FormattedOutput);
        Assert.Contains("[CBG_BTN value=77 pos=(10,20) depth=-1 src=\"dyn_card\" tooltip=\"Card Button\"]", boot.FormattedOutput);
        Assert.Contains("[BG] hero_icon", boot.FormattedOutput);
        // 46 regular buttons (0..45) + button 77 (CBG) = 47 total -> capped at 40 in turn footer!
        Assert.Contains("more, call get_screen)", boot.FormattedOutput);
        Assert.DoesNotContain("sav_mode", boot.FormattedOutput, StringComparison.OrdinalIgnoreCase);

        // get_screen returns ALL buttons and CBG layer metadata
        McpScreenResult fullScreen = await manager.GetScreenAsync(boot.SessionId, includeAllButtons: true);
        Assert.True(fullScreen.PendingInput!.TotalActiveButtons >= 46);
        Assert.Contains("[45] Option 45", fullScreen.FormattedScreen);
        Assert.DoesNotContain("more, call get_screen)", fullScreen.FormattedScreen);
        Assert.Single(fullScreen.CbgLayers);
        Assert.Equal(77, fullScreen.CbgLayers[0].ButtonValue);

        // Skia PNG screenshot (both default path and explicit path)
        McpScreenshotResult shotDefault = await manager.TakeScreenshotAsync(boot.SessionId);
        Assert.True(File.Exists(shotDefault.OutputPath));
        Assert.Equal(800, shotDefault.Width);
        Assert.Equal(600, shotDefault.Height);
        Assert.True(shotDefault.Bytes > 100);
        byte[] header = File.ReadAllBytes(shotDefault.OutputPath)[..8];
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header);
        using (SKBitmap decoded = SKBitmap.Decode(shotDefault.OutputPath))
        {
            Assert.NotNull(decoded);
            Assert.Equal(800, decoded.Width);
            Assert.Equal(600, decoded.Height);
        }

        string customShotPath = tmp.Combine("shots", "custom.png");
        McpScreenshotResult shotCustom = await manager.TakeScreenshotAsync(boot.SessionId, customShotPath);
        Assert.Equal(Path.GetFullPath(customShotPath), shotCustom.OutputPath);
        Assert.True(File.Exists(customShotPath));

        // Save snapshot before testing incremental vs redraw
        await manager.SaveMemorySnapshotAsync(boot.SessionId, "base");

        // Normal scroll -> strictly incremental (does NOT repeat INITIAL_LINE)
        McpTurnResult inc = await manager.SendInputAsync(boot.SessionId, new McpInputOptions { Value = "0" });
        Assert.False(inc.ScreenRedrawn);
        Assert.Contains("INCREMENTAL_ONLY_LINE", inc.FormattedOutput);
        Assert.DoesNotContain("INITIAL_LINE", inc.FormattedOutput);

        // Major CLEARLINE -> triggers [screen_redrawn]
        await manager.RestoreMemorySnapshotAsync(boot.SessionId, "base");
        McpTurnResult redrawn = await manager.SendInputAsync(boot.SessionId, new McpInputOptions { Value = "1" });
        Assert.True(redrawn.ScreenRedrawn);
        Assert.StartsWith("[screen_redrawn]", redrawn.FormattedOutput);
        Assert.Contains("REDRAWN_FRESH_SCREEN", redrawn.FormattedOutput);
    }

    [Fact]
    public async Task DisplayFormatter_RejoinsSoftWrappedLines_WhilePreservingExplicitBr()
    {
        const string longPayload = "LOADED_NOTE=TAG=BRANCH_A;VAL=111 | CHKDATA1=0 | SAVEINFO=MCP_SAVE_111";
        const string literalBrPayload = "LITERAL_<br>_WRAP_CHECK_0123456789_ABCDEFGHIJ_KLMNOPQRST";
        const string script = """
            @SYSTEM_TITLE
            PRINTL LOADED_NOTE=TAG=BRANCH_A;VAL=111 | CHKDATA1=0 | SAVEINFO=MCP_SAVE_111
            PRINTL LITERAL_<br>_WRAP_CHECK_0123456789_ABCDEFGHIJ_KLMNOPQRST
            HTML_PRINT "EXPLICIT_BR_TOP<br>EXPLICIT_BR_BOTTOM"
            INPUT
            """;

        using var tmp = new TempTestDir();
        var extra = new Dictionary<string, byte[]>
        {
            ["emuera.config"] = System.Text.Encoding.UTF8.GetBytes(
                "ウィンドウ幅:240\nウィンドウ高さ:600\nフォントサイズ:18\n一行の高さ:22\n"),
        };
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "softwrap", script, extraFiles: extra);
        await using var manager = new McpSessionManager();

        McpTurnResult boot = await manager.LoadGameAsync(new McpLoadGameOptions { Path = gameDir });
        McpScreenResult fullScreen = await manager.GetScreenAsync(boot.SessionId);

        // Narrow 240px viewport must genuinely soft-wrap the 3 logical lines into > 5 physical ConsoleLines.
        Assert.True(
            fullScreen.TotalVisibleLines >= 6,
            $"Expected narrow viewport soft-wrap (>=6 physical lines), got {fullScreen.TotalVisibleLines}.");

        Assert.Contains(longPayload, boot.FormattedOutput, StringComparison.Ordinal);
        Assert.Contains(longPayload, fullScreen.FormattedScreen, StringComparison.Ordinal);
        Assert.Contains(literalBrPayload, boot.FormattedOutput, StringComparison.Ordinal);
        Assert.Contains(literalBrPayload, fullScreen.FormattedScreen, StringComparison.Ordinal);

        Assert.DoesNotContain("EXPLICIT_BR_TOPEXPLICIT_BR_BOTTOM", boot.FormattedOutput, StringComparison.Ordinal);
        string normalized = boot.FormattedOutput.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("EXPLICIT_BR_TOP\nEXPLICIT_BR_BOTTOM", normalized, StringComparison.Ordinal);
    }
}
