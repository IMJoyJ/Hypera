using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class TimedInputExtendedSemanticsTests
{
    private static EmueraEngine CompileAndCreateEngine(
        string erbSource,
        CompilerOptions? compilerOptions = null,
        RuntimeOptions? runtimeOptions = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erbSource);
        CompilerOptions opts = compilerOptions ?? CompilerOptions.Default;
        var compiler = new ErbProjectCompiler(opts);
        CompilationResult res = compiler.CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(res.Module, vfs, runtimeOptions ?? RuntimeOptions.Default)
        {
            DynamicEvaluator = new RuntimeDynamicCompiler(res.Module),
        };
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        return engine;
    }

    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 64 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    [Fact]
    public void InstructionStructSize_Remains16Bytes()
    {
        Assert.Equal(16, Unsafe.SizeOf<Instruction>());
    }

    [Theory]
    [InlineData("TINPUT 500, 10", InputRequestKind.IntValue, false, false, false, true)]
    [InlineData("TINPUT 500, 10, 0, \"\", 1", InputRequestKind.IntValue, false, true, false, false)]
    [InlineData("TINPUT 500, 10, 0, \"\", 1, 1", InputRequestKind.IntValue, false, true, true, false)]
    [InlineData("TINPUTNF 500, 10", InputRequestKind.IntValue, true, false, false, true)]
    [InlineData("TINPUTNF 500, 10, 0, \"\", 1", InputRequestKind.IntValue, true, true, false, false)]
    [InlineData("TINPUTNF 500, 10, 0, \"\", 1, 1", InputRequestKind.IntValue, true, true, true, false)]
    [InlineData("TINPUTS 500, \"DEF\"", InputRequestKind.StringValue, false, false, false, true)]
    [InlineData("TINPUTS 500, \"DEF\", 0, \"\", 1", InputRequestKind.StringValue, false, true, false, false)]
    [InlineData("TINPUTS 500, \"DEF\", 0, \"\", 1, 1", InputRequestKind.StringValue, false, true, true, false)]
    [InlineData("TINPUTSNF 500, \"DEF\"", InputRequestKind.StringValue, true, false, false, true)]
    [InlineData("TINPUTSNF 500, \"DEF\", 0, \"\", 1", InputRequestKind.StringValue, true, true, false, false)]
    [InlineData("TINPUTSNF 500, \"DEF\", 0, \"\", 1, 1", InputRequestKind.StringValue, true, true, true, false)]
    [InlineData("TONEINPUT 500, 3", InputRequestKind.OneInt, false, false, false, true)]
    [InlineData("TONEINPUT 500, 3, 0, \"\", 1", InputRequestKind.OneInt, false, true, false, false)]
    [InlineData("TONEINPUT 500, 3, 0, \"\", 1, 1", InputRequestKind.OneInt, false, true, true, false)]
    [InlineData("TONEINPUTNF 500, 3", InputRequestKind.OneInt, true, false, false, true)]
    [InlineData("TONEINPUTNF 500, 3, 0, \"\", 1", InputRequestKind.OneInt, true, true, false, false)]
    [InlineData("TONEINPUTNF 500, 3, 0, \"\", 1, 1", InputRequestKind.OneInt, true, true, true, false)]
    [InlineData("TONEINPUTS 500, \"A\"", InputRequestKind.OneString, false, false, false, true)]
    [InlineData("TONEINPUTS 500, \"A\", 0, \"\", 1", InputRequestKind.OneString, false, true, false, false)]
    [InlineData("TONEINPUTS 500, \"A\", 0, \"\", 1, 1", InputRequestKind.OneString, false, true, true, false)]
    [InlineData("TONEINPUTSNF 500, \"A\"", InputRequestKind.OneString, true, false, false, true)]
    [InlineData("TONEINPUTSNF 500, \"A\", 0, \"\", 1", InputRequestKind.OneString, true, true, false, false)]
    [InlineData("TONEINPUTSNF 500, \"A\", 0, \"\", 1, 1", InputRequestKind.OneString, true, true, true, false)]
    public void AllEightTimedInputVariants_2And5And6Args_PopulateInputRequestMetadata(
        string statement,
        InputRequestKind expectedKind,
        bool expectedNoFocus,
        bool expectedMouseExtended,
        bool expectedSkipWithDefault,
        bool expectedDisplayTime)
    {
        string erb = $"""
@MAIN
{statement}
RETURN
""";
        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        InputRequest req = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(expectedKind, req.Kind);
        Assert.Equal(500L, req.TimeoutMilliseconds);
        Assert.Equal(expectedNoFocus, req.NoFocus);
        Assert.Equal(expectedMouseExtended, req.MouseExtended);
        Assert.Equal(expectedSkipWithDefault, req.SkipWithDefault);
        Assert.Equal(expectedDisplayTime, req.DisplayTime);
    }

    [Fact]
    public void TInput_SkipWithDefault_Arg5Zero_WritesSlot0ImmediatelyWithoutWaitingOrAllocation()
    {
        const string erb = """
@MAIN
; Prime ISTIMEOUT = 1 via an actual timeout first to verify skip clears ISTIMEOUT!
TINPUT 10, 7, 0, ""
FLAG:0 = ISTIMEOUT
INPUT
SKIPDISP 1
RESULT:0 = -1
RESULT:1 = 777
RESULTS:0 '= "KEEP_OLD_0"
RESULTS:1 '= "KEEP_OLD_1"
TINPUT 10, 123, 0, "", 0, 1
FLAG:1 = RESULT:0
FLAG:2 = RESULT:1
FLAG:3 = ISTIMEOUT
TINPUTS 10, "SKIPPED_STR", 0, "", 0, 1
SAVESTR:0 = %RESULTS:0%
SAVESTR:1 = %RESULTS:1%
FLAG:4 = ISTIMEOUT
TONEINPUTNF 10, 5, 0, "", 0, 1
FLAG:5 = RESULT:0
TONEINPUTSNF 10, "Z", 0, "", 0, 1
SAVESTR:2 = %RESULTS:0%
SKIPDISP 0
INPUT
RETURN
""";

        var frameEvents = new List<DisplayFrameNotification>();
        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.FrameReady += frameEvents.Add;

        // 1. First TINPUT times out -> ISTIMEOUT == 1
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IsTimeout: true));
        StepUntilNotRunning(engine);

        // 2. First normal INPUT records baseline generationId
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        long genBeforeSkips = engine.PendingInputRequest!.GenerationId;
        frameEvents.Clear();
        engine.SubmitInput(new InputResponse(genBeforeSkips, IntValue: 1));

        // 3. All four arg6=1 timed inputs under SKIPDISP 1 complete without suspending,
        //    landing directly at the final INPUT with generationId == genBeforeSkips + 1!
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        InputRequest finalReq = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(genBeforeSkips + 1, finalReq.GenerationId);

        // Only the final INPUT emitted a WaitingInput notification; zero WaitingInput frames during the 4 skipped TINPUT* calls.
        int waitingNotifications = frameEvents.Count(n => n.Reason == DisplayFrameReason.WaitingInput);
        Assert.Equal(1, waitingNotifications);
        Assert.Equal(finalReq, frameEvents.Single(n => n.Reason == DisplayFrameReason.WaitingInput).PendingInput);

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(1L, vars.GetInt("FLAG", 0));
        Assert.Equal(123L, vars.GetInt("FLAG", 1));
        Assert.Equal(777L, vars.GetInt("FLAG", 2)); // RESULT:1 untouched when arg5 == 0
        Assert.Equal(0L, vars.GetInt("FLAG", 3));   // ISTIMEOUT == 0 on skip
        Assert.Equal("SKIPPED_STR", vars.GetStr("SAVESTR", 0));
        Assert.Equal("KEEP_OLD_1", vars.GetStr("SAVESTR", 1)); // RESULTS:1 untouched when arg5 == 0
        Assert.Equal(0L, vars.GetInt("FLAG", 4));
        Assert.Equal(5L, vars.GetInt("FLAG", 5));
        Assert.Equal("Z", vars.GetStr("SAVESTR", 2));
    }

    [Fact]
    public void TInput_SkipWithDefault_Arg5NonZero_WritesSlot1AndPreservesSlot0()
    {
        const string erb = """
@MAIN
SKIPDISP 1
RESULT:0 = 55
RESULT:1 = 0
RESULTS:0 '= "PRESERVED"
RESULTS:1 '= ""
TINPUT 10, 321, 0, "", 1, 1
FLAG:0 = RESULT:0
FLAG:1 = RESULT:1
FLAG:2 = ISTIMEOUT
TINPUTS 10, "TIME_OVER", 0, "", 1, 1
SAVESTR:0 = %RESULTS:0%
SAVESTR:1 = %RESULTS:1%
FLAG:3 = ISTIMEOUT
TONEINPUT 10, 8, 0, "", 1, 1
FLAG:4 = RESULT:1
TONEINPUTS 10, "Q", 0, "", 1, 1
SAVESTR:2 = %RESULTS:1%
SKIPDISP 0
RETURN
""";

        var frameEvents = new List<DisplayFrameNotification>();
        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.FrameReady += frameEvents.Add;
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Null(engine.PendingInputRequest);
        Assert.DoesNotContain(frameEvents, n => n.PendingInput is not null);

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(55L, vars.GetInt("FLAG", 0));          // RESULT:0 untouched
        Assert.Equal(321L, vars.GetInt("FLAG", 1));         // RESULT:1 receives default
        Assert.Equal(0L, vars.GetInt("FLAG", 2));           // ISTIMEOUT == 0
        Assert.Equal("PRESERVED", vars.GetStr("SAVESTR", 0)); // RESULTS:0 untouched
        Assert.Equal("TIME_OVER", vars.GetStr("SAVESTR", 1)); // RESULTS:1 receives default
        Assert.Equal(0L, vars.GetInt("FLAG", 3));           // ISTIMEOUT == 0
        Assert.Equal(8L, vars.GetInt("FLAG", 4));
        Assert.Equal("Q", vars.GetStr("SAVESTR", 2));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TInputS_SkipWithDefault_AlsoTriggersUnderMessageSkipAndMouseSkip(bool useMessageSkip, bool useMouseSkip)
    {
        const string erb = """
@MAIN
VARSET RESULT
VARSET RESULTS
TINPUTS 500, "TIME_OVER", 0, "", 1, 1
SAVESTR:0 = %RESULTS:0%
SAVESTR:1 = %RESULTS:1%
FLAG:0 = ISTIMEOUT
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.IsMessageSkip = useMessageSkip;
        engine.IsMouseSkip = useMouseSkip;
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Null(engine.PendingInputRequest);
        Assert.Equal(string.Empty, engine.FastVariables!.GetStr("SAVESTR", 0));
        Assert.Equal("TIME_OVER", engine.FastVariables.GetStr("SAVESTR", 1));
        Assert.Equal(0L, engine.FastVariables.GetInt("FLAG", 0));
    }

    [Theory]
    [InlineData(1, InputHitTestSlots.ShiftKeyBit, "BTN_LEFT")]
    [InlineData(2, InputHitTestSlots.ControlKeyBit, "BTN_RIGHT")]
    [InlineData(3, InputHitTestSlots.AltKeyBit, "BTN_MID")]
    [InlineData(1, InputHitTestSlots.ShiftKeyBit | InputHitTestSlots.ControlKeyBit | InputHitTestSlots.AltKeyBit, "BTN_ALL_MODS")]
    [InlineData(2, 0, "")]
    public void TInputS_Arg5MouseExtended_PopulatesMouseButtonModifiersEmptyResults0AndButtonResults1(
        int mouseButton,
        int modifierBits,
        string buttonValue)
    {
        const string erb = """
@MAIN
RESULT:1 = 99
RESULT:2 = 99
RESULTS:0 '= "STALE_0"
RESULTS:1 '= "STALE_1"
TINPUTS 5000, "TIME_OVER", 0, "", 1
FLAG:0 = RESULT:1
FLAG:1 = RESULT:2
FLAG:2 = ISTIMEOUT
SAVESTR:0 = %RESULTS:0%
SAVESTR:1 = %RESULTS:1%
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        InputRequest req = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.True(req.MouseExtended);

        var hit = new InputHitTestSlots(
            HasHitColor: false,
            Result3PrimaryColor: -1,
            Result4SecondaryColor: -1,
            Result6HoverOrAuxColor: -1,
            LogicalX: 120,
            LogicalY: 80,
            MouseButton: mouseButton,
            ModifierKeyBits: modifierBits);

        string? submittedStr = buttonValue.Length > 0 ? buttonValue : null;
        engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: submittedStr, HitTest: hit));
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        VariableStore vars = engine.FastVariables!;
        Assert.Equal(mouseButton, vars.GetInt("FLAG", 0));   // RESULT:1
        Assert.Equal(modifierBits, vars.GetInt("FLAG", 1));  // RESULT:2
        Assert.Equal(0L, vars.GetInt("FLAG", 2));            // ISTIMEOUT == 0
        Assert.Equal(string.Empty, vars.GetStr("SAVESTR", 0)); // RESULTS:0 == ""
        Assert.Equal(buttonValue, vars.GetStr("SAVESTR", 1));  // RESULTS:1 == clicked button or ""
    }

    [Fact]
    public void TInput_Arg5MouseExtended_HandlesIntButtonEmptyClickStringButtonAndHitColors()
    {
        const string erb = """
@MAIN
RESULTS:0 '= "UNTOUCHED"
TINPUT 5000, 99, 0, "", 1
FLAG:0 = RESULT:0
FLAG:1 = RESULT:1
FLAG:2 = RESULT:2
FLAG:3 = RESULT:3
FLAG:4 = RESULT:4
FLAG:5 = RESULT:6
SAVESTR:0 = %RESULTS:0%
SAVESTR:1 = %RESULTS:1%

TINPUT 5000, 77, 0, "", 1
FLAG:10 = RESULT:0
FLAG:11 = RESULT:1
FLAG:12 = RESULT:2
SAVESTR:2 = %RESULTS:1%

TINPUTNF 5000, 88, 0, "", 1
FLAG:20 = RESULT:0
FLAG:21 = RESULT:1
FLAG:22 = RESULT:2
SAVESTR:3 = %RESULTS:1%
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);

        // 1. Click integer button 42 with Left + Shift + hit colors
        StepUntilNotRunning(engine);
        var hit1 = new InputHitTestSlots(
            HasHitColor: true,
            Result3PrimaryColor: 0x112233,
            Result4SecondaryColor: 0x445566,
            Result6HoverOrAuxColor: 0x778899,
            LogicalX: 50,
            LogicalY: 60,
            MouseButton: 1,
            ModifierKeyBits: InputHitTestSlots.ShiftKeyBit);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 42, HitTest: hit1));

        // 2. Click empty area with Right + Ctrl -> defaults to 77, RESULTS:1 == ""
        StepUntilNotRunning(engine);
        var hit2 = new InputHitTestSlots(
            HasHitColor: false,
            Result3PrimaryColor: -1,
            Result4SecondaryColor: -1,
            Result6HoverOrAuxColor: -1,
            LogicalX: 10,
            LogicalY: 20,
            MouseButton: 2,
            ModifierKeyBits: InputHitTestSlots.ControlKeyBit);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, HitTest: hit2));

        // 3. Click string button "BTN_CANCEL" with Middle + Alt on TINPUTNF -> defaults to 88, RESULTS:1 == "BTN_CANCEL"
        StepUntilNotRunning(engine);
        Assert.True(engine.PendingInputRequest!.NoFocus);
        var hit3 = new InputHitTestSlots(
            HasHitColor: false,
            Result3PrimaryColor: -1,
            Result4SecondaryColor: -1,
            Result6HoverOrAuxColor: -1,
            LogicalX: 15,
            LogicalY: 25,
            MouseButton: 3,
            ModifierKeyBits: InputHitTestSlots.AltKeyBit);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, StringValue: "BTN_CANCEL", HitTest: hit3));

        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableStore vars = engine.FastVariables!;
        // Click 1
        Assert.Equal(42L, vars.GetInt("FLAG", 0));
        Assert.Equal(1L, vars.GetInt("FLAG", 1));
        Assert.Equal(InputHitTestSlots.ShiftKeyBit, vars.GetInt("FLAG", 2));
        Assert.Equal(0x112233L, vars.GetInt("FLAG", 3));
        Assert.Equal(0x445566L, vars.GetInt("FLAG", 4));
        Assert.Equal(0x778899L, vars.GetInt("FLAG", 5));
        Assert.Equal("UNTOUCHED", vars.GetStr("SAVESTR", 0)); // Int input does not clobber RESULTS:0
        Assert.Equal("42", vars.GetStr("SAVESTR", 1));

        // Click 2
        Assert.Equal(77L, vars.GetInt("FLAG", 10));
        Assert.Equal(2L, vars.GetInt("FLAG", 11));
        Assert.Equal(InputHitTestSlots.ControlKeyBit, vars.GetInt("FLAG", 12));
        Assert.Equal(string.Empty, vars.GetStr("SAVESTR", 2));

        // Click 3
        Assert.Equal(88L, vars.GetInt("FLAG", 20));
        Assert.Equal(3L, vars.GetInt("FLAG", 21));
        Assert.Equal(InputHitTestSlots.AltKeyBit, vars.GetInt("FLAG", 22));
        Assert.Equal("BTN_CANCEL", vars.GetStr("SAVESTR", 3));
    }

    [Fact]
    public void TInput_Arg5And6OmittedOrZero_PreservesLegacyBehavior()
    {
        const string erb = """
@MAIN
RESULT:1 = 777
RESULT:2 = 888
RESULTS:1 '= "LEGACY_SLOT1"
TINPUTS 3000, "TIME_OVER", 1, "EXPIRED", 0, 0
SAVESTR:0 = %RESULTS:0%
SAVESTR:1 = %RESULTS:1%
FLAG:0 = RESULT:1
FLAG:1 = RESULT:2
FLAG:2 = ISTIMEOUT

SKIPDISP 1
; Arg 6 = 0 must STILL wait even when SKIPDISP 1 is active!
TINPUT 1000, 42, 0, "TIMEOUT_MSG", 0, 0
FLAG:3 = RESULT:0
FLAG:4 = ISTIMEOUT
SKIPDISP 0
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);

        // First TINPUTS: countdown rendered, mouseExtended=false -> mouse click writes directly to RESULTS:0 and does NOT overwrite RESULT:1/2 or RESULTS:1
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.False(engine.PendingInputRequest!.MouseExtended);
        Assert.False(engine.PendingInputRequest.SkipWithDefault);
        Assert.Equal("残り 3.0", engine.ConsoleBuffer.GetAllPlainTextLines()[^1]);

        var mouseHit = new InputHitTestSlots(
            HasHitColor: false,
            Result3PrimaryColor: -1,
            Result4SecondaryColor: -1,
            Result6HoverOrAuxColor: -1,
            LogicalX: 5,
            LogicalY: 5,
            MouseButton: 1,
            ModifierKeyBits: InputHitTestSlots.ShiftKeyBit);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId, StringValue: "BTN_LEGACY", HitTest: mouseHit));
        StepUntilNotRunning(engine);

        // Second TINPUT under SKIPDISP 1 with arg 6 = 0 must STILL enter WaitingInput!
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IsTimeout: true));
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        VariableStore vars = engine.FastVariables!;
        Assert.Equal("BTN_LEGACY", vars.GetStr("SAVESTR", 0));
        Assert.Equal("LEGACY_SLOT1", vars.GetStr("SAVESTR", 1));
        Assert.Equal(777L, vars.GetInt("FLAG", 0));
        Assert.Equal(888L, vars.GetInt("FLAG", 1));
        Assert.Equal(0L, vars.GetInt("FLAG", 2));
        Assert.Equal(42L, vars.GetInt("FLAG", 3));
        Assert.Equal(1L, vars.GetInt("FLAG", 4));
    }

    [Fact]
    public void BasicOneAndButtonInputFamily_SharesMouseExtendedAndSkipWithDefaultSemantics()
    {
        const string erb = """
@MAIN
; 1. INPUTS with omitted arg 0, arg 1 = 1 (mouse extended)
INPUTS , 1
SAVESTR:0 = %RESULTS:0%
SAVESTR:1 = %RESULTS:1%
FLAG:0 = RESULT:1
FLAG:1 = RESULT:2

; 2. BINPUT with active button [10] and mouseExtended = 1
PRINTBUTTON "[10] Confirm", 10
PRINTL
BINPUT 0, 1
FLAG:2 = RESULT:0
FLAG:3 = RESULT:1
FLAG:4 = RESULT:2
SAVESTR:2 = %RESULTS:1%

; 3. Skip-with-default across INPUT, INPUTS, ONEINPUT, ONEINPUTS, BINPUT (even with zero buttons!), BINPUTS
SKIPDISP 1
RESULT:0 = -9
RESULT:1 = -9
INPUT 41, 0, 1
FLAG:10 = RESULT:0
INPUT 42, 1, 1
FLAG:11 = RESULT:1

RESULTS:0 '= "KEEP"
RESULTS:1 '= ""
INPUTS "S1", 0, 1
SAVESTR:10 = %RESULTS:0%
INPUTS "S2", 1, 1
SAVESTR:11 = %RESULTS:1%

ONEINPUT 7, 1, 1
FLAG:12 = RESULT:1
ONEINPUTS "X", 1, 1
SAVESTR:12 = %RESULTS:1%

BINPUT 99, 1, 1
FLAG:13 = RESULT:1
BINPUTS "BDEF", 0, 1
SAVESTR:13 = %RESULTS:0%
SKIPDISP 0
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);

        // 1. INPUTS , 1 -> right-click button "ACT_2" with Ctrl
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.True(engine.PendingInputRequest!.MouseExtended);
        engine.SubmitInput(new InputResponse(
            engine.PendingInputRequest.GenerationId,
            StringValue: "ACT_2",
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: 2, ModifierKeyBits: InputHitTestSlots.ControlKeyBit)));

        // 2. BINPUT 0, 1 -> invalid click on 999 must be rejected without mutating RESULT:1/2/RESULTS:1
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        long binputGen = engine.PendingInputRequest!.GenerationId;
        engine.SubmitInput(new InputResponse(
            binputGen,
            IntValue: 999,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: 3, ModifierKeyBits: InputHitTestSlots.AltKeyBit)));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(2L, engine.FastVariables!.GetInt("RESULT", 1)); // Unchanged after rejected BINPUT

        // Valid click on active button [10] with Middle + Shift
        engine.SubmitInput(new InputResponse(
            binputGen,
            IntValue: 10,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: 3, ModifierKeyBits: InputHitTestSlots.ShiftKeyBit)));

        // 3. All remaining skipped inputs finish immediately with zero further WaitingInput suspensions!
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Null(engine.PendingInputRequest);

        VariableStore vars = engine.FastVariables;
        Assert.Equal(string.Empty, vars.GetStr("SAVESTR", 0));
        Assert.Equal("ACT_2", vars.GetStr("SAVESTR", 1));
        Assert.Equal(2L, vars.GetInt("FLAG", 0));
        Assert.Equal(InputHitTestSlots.ControlKeyBit, vars.GetInt("FLAG", 1));

        Assert.Equal(10L, vars.GetInt("FLAG", 2));
        Assert.Equal(3L, vars.GetInt("FLAG", 3));
        Assert.Equal(InputHitTestSlots.ShiftKeyBit, vars.GetInt("FLAG", 4));
        Assert.Equal("10", vars.GetStr("SAVESTR", 2));

        Assert.Equal(41L, vars.GetInt("FLAG", 10));
        Assert.Equal(42L, vars.GetInt("FLAG", 11));
        Assert.Equal("S1", vars.GetStr("SAVESTR", 10));
        Assert.Equal("S2", vars.GetStr("SAVESTR", 11));
        Assert.Equal(7L, vars.GetInt("FLAG", 12));
        Assert.Equal("X", vars.GetStr("SAVESTR", 12));
        Assert.Equal(99L, vars.GetInt("FLAG", 13));
        Assert.Equal("BDEF", vars.GetStr("SAVESTR", 13));
    }

    [Fact]
    public void AnimationWaitLoop_ToggleableSkipConfig_MatchesUpstreamResultsAndExitPaths()
    {
        const string erb = """
@MAIN
; Case 1: Skip config ON + SKIPDISP 1 -> exits immediately without waiting, RESULTS:1 == "TIME_OVER"
SKIPDISP 1
CALL ANIM_WAIT_LOOP(1)
FLAG:0 = RESULT
FLAG:1 = FLAG:100
SAVESTR:0 = %SAVESTR:10%
SAVESTR:1 = %SAVESTR:11%

; Case 2: Skip config OFF + SKIPDISP 1 -> waits, loops once on timeout, exits on left mouse click
CALL ANIM_WAIT_LOOP(0)
FLAG:2 = RESULT
FLAG:3 = FLAG:100
SAVESTR:2 = %SAVESTR:10%
SAVESTR:3 = %SAVESTR:11%
SKIPDISP 0
RETURN

@ANIM_WAIT_LOOP(ALLOW_SKIP)
#DIM ALLOW_SKIP
#DIM DYNAMIC CNT
VARSET RESULT
VARSET RESULTS
$INPUT_LOOP
IF ALLOW_SKIP
    TINPUTS 500, "TIME_OVER", 0, "", 1, 1
ELSE
    TINPUTS 500, "TIME_OVER", 0, "", 1
ENDIF
FLAG:100 = RESULT:1
SAVESTR:10 = %RESULTS:0%
SAVESTR:11 = %RESULTS:1%
IF RESULT:1 == 0 && RESULTS == "TIME_OVER"
    CNT++
    IF CNT < 3
        GOTO INPUT_LOOP
    ENDIF
ENDIF
RETURN CNT
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);

        // Case 1 (ALLOW_SKIP=1) completes with zero WaitingInput; execution stops at Case 2's first TINPUTS
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        VariableStore vars = engine.FastVariables!;
        Assert.Equal(0L, vars.GetInt("FLAG", 0));             // CNT == 0 (exited immediately)
        Assert.Equal(0L, vars.GetInt("FLAG", 1));             // RESULT:1 == 0
        Assert.Equal(string.Empty, vars.GetStr("SAVESTR", 0)); // RESULTS:0 == ""
        Assert.Equal("TIME_OVER", vars.GetStr("SAVESTR", 1));  // RESULTS:1 == "TIME_OVER"

        // Case 2 iteration 1: timeout -> RESULTS:0 == "TIME_OVER", RESULT:1 == 0 -> CNT increments to 1 and loops!
        InputRequest req1 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.True(req1.MouseExtended);
        Assert.False(req1.SkipWithDefault);
        engine.SubmitInput(new InputResponse(req1.GenerationId, IsTimeout: true));
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal("TIME_OVER", vars.GetStr("SAVESTR", 10));
        Assert.Equal(0L, vars.GetInt("FLAG", 100));

        // Case 2 iteration 2: Left click -> RESULT:1 == 1, RESULTS:0 == "" -> exits loop immediately with CNT == 1!
        InputRequest req2 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        engine.SubmitInput(new InputResponse(
            req2.GenerationId,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 0, 0, MouseButton: 1)));
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(1L, vars.GetInt("FLAG", 2));             // CNT == 1
        Assert.Equal(1L, vars.GetInt("FLAG", 3));             // RESULT:1 == 1 (Left click)
        Assert.Equal(string.Empty, vars.GetStr("SAVESTR", 2)); // RESULTS:0 == ""
        Assert.Equal(string.Empty, vars.GetStr("SAVESTR", 3)); // RESULTS:1 == ""
    }
}
