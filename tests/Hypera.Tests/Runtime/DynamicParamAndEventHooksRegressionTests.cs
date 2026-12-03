using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class DynamicParamAndEventHooksRegressionTests
{
    [Fact]
    public void AnimeRunStyle_SubscriptedDynamicStrArrayParams_BindViaCallAndCallForm_AndRoundTripHeb()
    {
        string erb = """
            @ANIME_RUN(表示文章:0,表示文章:1,表示文章:2,特殊演出,ボス画像)
            #DIMS DYNAMIC 表示文章 , 10
            #DIM DYNAMIC 特殊演出
            #DIM DYNAMIC ボス画像
            #DIM DYNAMIC 表示文字数
            表示文字数 = STRLENSU(表示文章:0)
            A:0 = 表示文字数
            A:1 = 特殊演出
            A:2 = ボス画像
            STR:0 '= 表示文章:0
            STR:1 '= 表示文章:1
            STR:2 '= 表示文章:2
            STR:3 '= GETVARS("表示文章:0")
            STR:4 '= GETVARS("表示文章:1")
            STR:5 '= GETVARS("表示文章:2")
            PRINTFORML %表示文章:0%
            PRINTFORML %表示文章:1%
            PRINTFORML %表示文章:2%
            RETURN

            @MAIN
            ; 1) Direct CALL
            CALL ANIME_RUN("時空検閲執行機関", "終末記録体アイン", "CHRONO ARCHIVE AIN", 7, 42)
            STR:10 '= STR:0
            STR:11 '= STR:1
            STR:12 '= STR:2
            A:10 = A:0

            ; 2) Dynamic CALLFORM (reuses pooled CallFrame!)
            CALLFORM %"ANIME_RUN"%("時空検閲執行機関", "終末記録体アイン", "CHRONO ARCHIVE AIN", 0, 0)
            STR:20 '= STR:0
            STR:21 '= STR:1
            STR:22 '= STR:2
            STR:23 '= STR:3
            STR:24 '= STR:4
            STR:25 '= STR:5
            A:20 = A:0

            ; 3) Dynamic TRYCALLFORM with omitted 3rd element (must clear pooled frame slot to "")
            TRYCALLFORM %"ANIME_RUN"%("第一行", "第二行")
            STR:30 '= STR:0
            STR:31 '= STR:1
            STR:32 '= STR:2
            RETURN
            """;

        CompilerMemoryVfs vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilerOptions opts = CompilerOptions.Default with { IgnoreUncalledFunction = false };
        CompilationResult compiled = CompilerTestHarness.Compile(vfs, opts, throwOnError: true);
        Assert.DoesNotContain(compiled.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        // Verify descriptor encoded subscripts cleanly
        FunctionDescriptor animeDesc = Assert.Single(compiled.Module.Functions, f => f.Name == "ANIME_RUN");
        Assert.Equal("表示文章:0", animeDesc.Parameters[0].Name);
        Assert.Equal("表示文章:1", animeDesc.Parameters[1].Name);
        Assert.Equal("表示文章:2", animeDesc.Parameters[2].Name);
        Assert.Equal("特殊演出", animeDesc.Parameters[3].Name);
        Assert.Equal("ボス画像", animeDesc.Parameters[4].Name);

        // Round-trip through .heb binary serializer!
        byte[] hebBytes = BytecodeSerializer.Serialize(compiled.Module);
        BytecodeModule deserialized = BytecodeSerializer.Deserialize(hebBytes);

        foreach (BytecodeModule mod in new[] { compiled.Module, deserialized })
        {
            using var engine = new EmueraEngine(mod, vfs);
            var vars = engine.FastVariables!;
            new RuntimeDynamicCompiler(mod).AttachTo(engine);

            FunctionDescriptor mainFn = mod.Functions.First(f => f.Name == "MAIN");
            engine.PushEntryFrame(mainFn);
            Assert.Equal(EngineStepStatus.Completed, engine.Step(500_000));

            // 1) Direct CALL
            Assert.Equal("時空検閲執行機関", vars.GetStr("STR", 10));
            Assert.Equal("終末記録体アイン", vars.GetStr("STR", 11));
            Assert.Equal("CHRONO ARCHIVE AIN", vars.GetStr("STR", 12));
            Assert.Equal(8L, vars.GetInt("A", 10));

            // 2) CALLFORM + GETVARS dynamic resolution
            Assert.Equal("時空検閲執行機関", vars.GetStr("STR", 20));
            Assert.Equal("終末記録体アイン", vars.GetStr("STR", 21));
            Assert.Equal("CHRONO ARCHIVE AIN", vars.GetStr("STR", 22));
            Assert.Equal("時空検閲執行機関", vars.GetStr("STR", 23));
            Assert.Equal("終末記録体アイン", vars.GetStr("STR", 24));
            Assert.Equal("CHRONO ARCHIVE AIN", vars.GetStr("STR", 25));
            Assert.Equal(8L, vars.GetInt("A", 20));

            // 3) TRYCALLFORM with omitted element
            Assert.Equal("第一行", vars.GetStr("STR", 30));
            Assert.Equal("第二行", vars.GetStr("STR", 31));
            Assert.Equal(string.Empty, vars.GetStr("STR", 32));

            IReadOnlyList<string> lines = engine.ConsoleBuffer.GetAllPlainTextLines();
            Assert.Contains("時空検閲執行機関", lines);
            Assert.Contains("終末記録体アイン", lines);
            Assert.Contains("CHRONO ARCHIVE AIN", lines);
        }
    }

    [Fact]
    public void SubscriptedFormalParams_DynamicAndGlobal_1D2D3D_IntAndStr_WithDefaultsAndConstSubscripts()
    {
        string erh = """
            #DIM CONST IDX_A = 1
            #DIM CONST IDX_B = 2
            #DIM GMAT, 3, 4
            #DIM GCUBE, 2, 2, 3
            #DIMS GSTR, 2, 3
            """;

        string erb = """
            @TEST_DYN_ND(V:0, V:2 = 77, GRID:IDX_A:IDX_B = 99, CUBE:0:1:2 = 55, SGRID:1:0 = "DEF_S", SGRID:1:1)
            #DIM DYNAMIC V, 4
            #DIM DYNAMIC GRID, 3, 4
            #DIM DYNAMIC CUBE, 2, 2, 3
            #DIMS DYNAMIC SGRID, 2, 3
            A:0 = V:0
            A:1 = V:1
            A:2 = V:2
            A:3 = GRID:1:2
            A:4 = CUBE:0:1:2
            STR:0 '= SGRID:1:0
            STR:1 '= SGRID:1:1
            RETURN

            @TEST_GLOBAL_ND(GMAT:1:2, GCUBE:0:1:2, GSTR:1:2)
            RETURN

            @TEST_DYN_INIT_MIX(MIX:0, MIX:1)
            #DIMS DYNAMIC MIX, 4 = "init0", "init1", "KEEP2", "KEEP3"
            STR:10 '= MIX:0
            STR:11 '= MIX:1
            STR:12 '= MIX:2
            STR:13 '= MIX:3
            RETURN

            @EXPR_DYN_ARR(ITEMS:0, ITEMS:1 = "TAIL")
            #FUNCTIONS
            #DIMS DYNAMIC ITEMS, 3
            RETURNF ITEMS:0 + ":" + ITEMS:1

            @MAIN
            ; Test 1D/2D/3D dynamic arrays with explicit args via CALL
            CALL TEST_DYN_ND(11, 22, 33, 44, "HELLO", "WORLD")
            A:10 = A:0
            A:11 = A:1
            A:12 = A:2
            A:13 = A:3
            A:14 = A:4
            STR:20 '= STR:0
            STR:21 '= STR:1

            ; Test defaults when omitted via CALLFORM
            CALLFORM %"TEST_DYN_ND"%(5, , , , , "ONLY_SECOND")
            A:20 = A:0
            A:22 = A:2
            A:23 = A:3
            A:24 = A:4
            STR:30 '= STR:0
            STR:31 '= STR:1

            ; Test 2D/3D globals (explicit + omitted preserving existing global value)
            GMAT:1:2 = 888
            CALL TEST_GLOBAL_ND(, 321, "GLOBAL_2D")
            A:30 = GMAT:1:2
            A:31 = GCUBE:0:1:2
            STR:40 '= GSTR:1:2

            ; Test #DIMS DYNAMIC initializer not clobbering bound parameter slots while keeping unbound slots
            CALL TEST_DYN_INIT_MIX("ARG0", "ARG1")

            ; Test #FUNCTIONS expression call with subscripted dynamic array parameters
            STR:50 '= EXPR_DYN_ARR("HEAD")
            STR:51 '= EXPR_DYN_ARR("HEAD", "CUSTOM")
            RETURN
            """;

        CompilerMemoryVfs vfs = new CompilerMemoryVfs()
            .AddFile("ERH/HEADER.ERH", erh)
            .AddFile("ERB/MAIN.ERB", erb);
        CompilerOptions opts = CompilerOptions.Default with
        {
            IgnoreUncalledFunction = false,
            CompatiFuncArgOptional = true,
        };
        CompilationResult compiled = CompilerTestHarness.Compile(vfs, opts, throwOnError: true);
        byte[] hebBytes = BytecodeSerializer.Serialize(compiled.Module);
        BytecodeModule deserialized = BytecodeSerializer.Deserialize(hebBytes);

        using var engine = new EmueraEngine(deserialized, vfs);
        var vars = engine.FastVariables!;
        new RuntimeDynamicCompiler(deserialized).AttachTo(engine);
        engine.PushEntryFrame(deserialized.Functions.First(f => f.Name == "MAIN"));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(500_000));

        // Explicit 1D/2D/3D dynamic
        Assert.Equal(11L, vars.GetInt("A", 10));
        Assert.Equal(0L, vars.GetInt("A", 11));
        Assert.Equal(22L, vars.GetInt("A", 12));
        Assert.Equal(33L, vars.GetInt("A", 13));
        Assert.Equal(44L, vars.GetInt("A", 14));
        Assert.Equal("HELLO", vars.GetStr("STR", 20));
        Assert.Equal("WORLD", vars.GetStr("STR", 21));

        // Omitted defaults via CALLFORM
        Assert.Equal(5L, vars.GetInt("A", 20));
        Assert.Equal(77L, vars.GetInt("A", 22));
        Assert.Equal(99L, vars.GetInt("A", 23));
        Assert.Equal(55L, vars.GetInt("A", 24));
        Assert.Equal("DEF_S", vars.GetStr("STR", 30));
        Assert.Equal("ONLY_SECOND", vars.GetStr("STR", 31));

        // Global 2D/3D (omitted GMAT:1:2 preserves 888!)
        Assert.Equal(888L, vars.GetInt("A", 30));
        Assert.Equal(321L, vars.GetInt("A", 31));
        Assert.Equal("GLOBAL_2D", vars.GetStr("STR", 40));

        // #DIMS DYNAMIC partial initializer
        Assert.Equal("ARG0", vars.GetStr("STR", 10));
        Assert.Equal("ARG1", vars.GetStr("STR", 11));
        Assert.Equal("KEEP2", vars.GetStr("STR", 12));
        Assert.Equal("KEEP3", vars.GetStr("STR", 13));

        // #FUNCTIONS expression calls
        Assert.Equal("HEAD:TAIL", vars.GetStr("STR", 50));
        Assert.Equal("HEAD:CUSTOM", vars.GetStr("STR", 51));
    }

    [Fact]
    public void FormalParam_NonConstantSecondSubscript_ReportsERA1534()
    {
        string erb = """
            @BAD(GRID:0:X)
            #DIM DYNAMIC GRID, 3, 3
            #DIM DYNAMIC X
            RETURN
            """;

        var ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(erb, options: CompilerOptions.Default with { IgnoreUncalledFunction = false }));
        Assert.Contains(ex.Diagnostics, d => d.Code == "ERA1534");
    }

    [Fact]
    public void EventTurnEnd_BeginShop_DispatchesEventShop_PriorityOrder_AutoSave_AndShowShop_AfterHebRoundTrip()
    {
        string fileA = """
            @EVENTFIRST
            DAY = 1
            FLAG:0 = 0
            BEGIN SHOP

            @EVENTSHOP
            #LATER
            FLAG:0 = FLAG:0 * 10 + 3
            PRINTFORML EVENTSHOP_LATER_DAY_{DAY}
            RETURN 0

            @SYSTEM_AUTOSAVE
            FLAG:0 = FLAG:0 * 10 + 4
            SAVEDATA 99, "AUTOSAVE"
            RETURN

            @SHOW_SHOP
            FLAG:0 = FLAG:0 * 10 + 5
            PRINTFORML SHOP_SCREEN_DAY_{DAY}
            RETURN

            @USERSHOP
            IF RESULT == 100
                BEGIN ABLUP
            ELSEIF RESULT == 200
                LOADDATA 99
            ENDIF
            RETURN

            @SHOW_JUEL
            RETURN

            @SHOW_ABLUP_SELECT
            PRINTL [100] - OK
            RETURN

            @USERABLUP
            IF RESULT == 100
                BEGIN TURNEND
            ENDIF
            RETURN

            @EVENTTURNEND
            DAY += 1
            FLAG:0 = 0
            BEGIN SHOP

            @SYSTEM_LOADEND
            FLAG:1 = FLAG:1 * 10 + 1
            RETURN

            @EVENTLOAD
            FLAG:1 = FLAG:1 * 10 + 2
            RETURN
            """;

        string fileB = """
            @EVENTSHOP
            #PRI
            FLAG:0 = FLAG:0 * 10 + 1
            PRINTFORML EVENTSHOP_PRI_DAY_{DAY}
            RETURN 0

            @EVENTSHOP
            FLAG:0 = FLAG:0 * 10 + 2
            PRINTFORMW EVENTSHOP_NORMAL_WAIT_DAY_{DAY}
            RETURN 0
            """;

        CompilerMemoryVfs vfs = new CompilerMemoryVfs()
            .AddFile("ERB/01_SYSTEM.ERB", fileA)
            .AddFile("ERB/02_EXTRA_EVENTSHOP.ERB", fileB);
        CompilationResult compiled = CompilerTestHarness.Compile(vfs, CompilerOptions.Default, throwOnError: true);

        byte[] hebBytes = BytecodeSerializer.Serialize(compiled.Module);
        BytecodeModule roundTripped = BytecodeSerializer.Deserialize(hebBytes);

        using var engine = new EmueraEngine(roundTripped, vfs, RuntimeOptions.Default with { AutoSave = true });
        new RuntimeDynamicCompiler(roundTripped).AttachTo(engine);
        var vars = engine.FastVariables!;

        // 1) Start FIRST -> BEGIN SHOP -> #PRI(1) -> Normal(2, waits!) -> #LATER(3) -> SYSTEM_AUTOSAVE(4) -> SHOW_SHOP(5)
        engine.StartSystemFlow(SystemPhaseKind.First);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(500_000));
        Assert.Equal(InputRequestKind.AnyKey, engine.PendingInputRequest!.Kind);
        Assert.Equal(12L, vars.GetInt("FLAG", 0)); // #PRI(1) + Normal(2) ran, paused at PRINTFORMW before #LATER!

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(500_000));
        Assert.Equal(SystemFlowState.ShopWaitInput, engine.SystemFlow.State);
        Assert.Equal(12345L, vars.GetInt("FLAG", 0));

        // 2) USERSHOP [100] -> BEGIN ABLUP -> [100] -> BEGIN TURNEND -> EVENTTURNEND (DAY=2) -> BEGIN SHOP -> EVENTSHOP!
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 100));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(500_000));
        Assert.Equal(SystemFlowState.AblUpWaitInput, engine.SystemFlow.State);

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 100));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(500_000));
        Assert.Equal(InputRequestKind.AnyKey, engine.PendingInputRequest!.Kind);
        Assert.Equal(2L, vars.GetInt("DAY", 0));
        Assert.Equal(12L, vars.GetInt("FLAG", 0));

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(500_000));
        Assert.Equal(SystemFlowState.ShopWaitInput, engine.SystemFlow.State);
        Assert.Equal(12345L, vars.GetInt("FLAG", 0));

        IReadOnlyList<string> lines = engine.ConsoleBuffer.GetAllPlainTextLines();
        Assert.Contains("EVENTSHOP_PRI_DAY_2", lines);
        Assert.Contains("EVENTSHOP_NORMAL_WAIT_DAY_2", lines);
        Assert.Contains("EVENTSHOP_LATER_DAY_2", lines);
        Assert.Contains("SHOP_SCREEN_DAY_2", lines);

        // 3) USERSHOP [200] -> LOADDATA 99 -> SYSTEM_LOADEND(1) -> EVENTLOAD(2) -> SHOW_SHOP (must NOT re-run EVENTSHOP or AUTOSAVE!)
        vars.SetInt("FLAG", 0, 1);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 200));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(500_000));
        Assert.Equal(SystemFlowState.ShopWaitInput, engine.SystemFlow.State);
        Assert.Equal(12L, vars.GetInt("FLAG", 1)); // SYSTEM_LOADEND(1) then EVENTLOAD(2)
        // Saved value was FLAG:0 == 1234 (at SYSTEM_AUTOSAVE before SHOW_SHOP); after load ONLY SHOW_SHOP(5) appended -> 12345!
        Assert.Equal(12345L, vars.GetInt("FLAG", 0));
    }

    [Fact]
    public void DynamicCallToEventFunction_RespectsCompatiCallEvent_AndDispatchesFullEventGroup()
    {
        string erb = """
            @EVENTSHOP
            #PRI
            A:0 = A:0 * 10 + 1
            RETURN 0

            @EVENTSHOP
            #SINGLE
            A:0 = A:0 * 10 + 2
            RETURN 1

            @EVENTSHOP
            A:0 = A:0 * 10 + 9
            RETURN 0

            @EVENTSHOP
            #LATER
            A:0 = A:0 * 10 + 3
            RETURN 77

            @CALL_DYNAMIC_TRYC
            TRYCCALLFORM %"EVENTSHOP"%
                A:1 = 1
            CATCH
                A:1 = 99
            ENDCATCH
            RETURN

            @CALL_DYNAMIC_STRICT
            CALLFORM %"EVENTSHOP"%
            RETURN

            @CALL_EVENT_STMT
            CALLEVENT EVENTSHOP
            A:2 = RESULT
            RETURN

            @JUMP_EVENT_WRAPPER
            JUMP EVENTSHOP

            @CALL_JUMP_EVENT
            CALL JUMP_EVENT_WRAPPER
            A:3 = RESULT
            RETURN
            """;

        // 1) CompatiCallEvent = false: TRYCCALLFORM EVENTSHOP must enter CATCH, CALLFORM EVENTSHOP must fault!
        CompilerOptions strictOpts = CompilerOptions.Default with
        {
            IgnoreUncalledFunction = false,
            CompatiCallEvent = false,
        };
        ExecutedRun catchRun = CompilerTestHarness.CompileAndRun(
            erb.Replace("JUMP EVENTSHOP", "RETURN 0"),
            entryFunctionName: "CALL_DYNAMIC_TRYC",
            options: strictOpts);
        Assert.Equal(0L, catchRun.GetInt("A", 0));
        Assert.Equal(99L, catchRun.GetInt("A", 1));

        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(
                erb.Replace("JUMP EVENTSHOP", "RETURN 0"),
                entryFunctionName: "CALL_DYNAMIC_STRICT",
                options: strictOpts));

        // CALLEVENT still works even when CompatiCallEvent = false and dispatches full #PRI -> #SINGLE(1) -> #LATER!
        ExecutedRun callEventRun = CompilerTestHarness.CompileAndRun(
            erb.Replace("JUMP EVENTSHOP", "RETURN 0"),
            entryFunctionName: "CALL_EVENT_STMT",
            options: strictOpts);
        Assert.Equal(123L, callEventRun.GetInt("A", 0));
        Assert.Equal(77L, callEventRun.GetInt("A", 2));

        // 2) CompatiCallEvent = true: CALLFORM EVENTSHOP dispatches full event group (123, skipping 9 via #SINGLE),
        //    and static JUMP EVENTSHOP preserves RESULT == 77!
        CompilerOptions compatiOpts = CompilerOptions.Default with
        {
            IgnoreUncalledFunction = false,
            CompatiCallEvent = true,
        };
        ExecutedRun dynRun = CompilerTestHarness.CompileAndRun(erb, entryFunctionName: "CALL_DYNAMIC_TRYC", options: compatiOpts);
        Assert.Equal(123L, dynRun.GetInt("A", 0));
        Assert.Equal(1L, dynRun.GetInt("A", 1));

        ExecutedRun jumpRun = CompilerTestHarness.CompileAndRun(erb, entryFunctionName: "CALL_JUMP_EVENT", options: compatiOpts);
        Assert.Equal(123L, jumpRun.GetInt("A", 0));
        Assert.Equal(77L, jumpRun.GetInt("A", 3));
    }

    [Fact]
    public void BeginTrain_ResetsCharacterPalam_AndLoadDataResetsSkipDisplay()
    {
        string erb = """
            @EVENTFIRST
            ADDVOIDCHARA
            PALAM:0:0 = 555
            EX:0:0 = 77
            SAVEDATA 0, "TEST"
            BEGIN TRAIN

            @EVENTTRAIN
            A:0 = PALAM:0:0
            A:1 = EX:0:0
            SKIPDISP 1
            LOADDATA 0
            RETURN

            @SHOW_SHOP
            A:2 = 1
            RETURN
            """;

        CompilerMemoryVfs vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = CompilerTestHarness.Compile(vfs, CompilerOptions.Default, throwOnError: true);

        using var engine = new EmueraEngine(compiled.Module, vfs);
        var vars = engine.FastVariables!;
        engine.StartSystemFlow(SystemPhaseKind.First);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(500_000));
        Assert.Equal(SystemFlowState.ShopWaitInput, engine.SystemFlow.State);

        // PALAM and EX were both cleared on BEGIN TRAIN!
        Assert.Equal(0L, vars.GetInt("A", 0));
        Assert.Equal(0L, vars.GetInt("A", 1));
        Assert.Equal(1L, vars.GetInt("A", 2));
        // SKIPDISP was reset to false upon LOADDATA!
        Assert.False(engine.IsSkipDisplay);
    }
}
