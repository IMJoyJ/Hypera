using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class CompilerCompatibilityR2Tests
{
    private static readonly CompilerOptions StrictLoadOptions = CompilerOptions.Default with
    {
        ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
        IgnoreUncalledFunction = false,
    };

    private static readonly CompilerOptions OnceLoadOptions = CompilerOptions.Default with
    {
        ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.ONCE,
        IgnoreUncalledFunction = false,
    };

    private static readonly CompilerOptions DeferredLoadOptions = CompilerOptions.Default with
    {
        ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.NO,
        IgnoreUncalledFunction = false,
    };

    // =========================================================================
    // 1. ReduceArgumentOnLoad (NO vs YES/ONCE) — non-FORCE_SETARG deferred trap
    // =========================================================================

    [Fact]
    public void ReduceArgumentOnLoad_No_DefersNonForceSetArgStatements_AndTrapsOnlyWhenExecuted()
    {
        const string deadErb = """
            @HELPER_FN(ARG)
            #FUNCTION
            IF ARG
                RETURNF UNDEFINED_RET_VAR
            ENDIF
            RETURNF 42

            @MAIN
            A:0 = 0
            IF 0
                A:0 = UNDEFINED_ASSIGN_VAR + 1
                UNDEFINED_INC_VAR++
                ++UNDEFINED_PRE_VAR
                PRINTFORML %UNDEFINED_PRINT_VAR%
                PRINTBUTTON "missing_second_arg"
                VARSET UNDEFINED_ARR, 0
                TIMES UNDEFINED_TIMES_VAR, 1.5
                REPEAT UNDEFINED_REP_COUNT
                REND
                WHILE UNDEFINED_WHILE_COND
                WEND
            ENDIF
            A:1 = HELPER_FN(0)
            RETURN
            """;

        // Under NO (upstream default): compiles with warnings and executes cleanly when dead lines are skipped
        ExecutedRun deadRun = CompilerTestHarness.CompileAndRun(deadErb, options: DeferredLoadOptions);
        Assert.DoesNotContain(deadRun.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(deadRun.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning);
        Assert.Equal(42L, deadRun.GetInt("A", 1));

        // Under YES and ONCE: strict compile-time error
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(deadErb, options: StrictLoadOptions));
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(deadErb, options: OnceLoadOptions));

        // Reaching a deferred broken statement at runtime MUST trap via THROW (never silent no-op!)
        const string liveAssignErb = """
            @MAIN
            A:0 = UNDEFINED_LIVE_VAR + 1
            RETURN
            """;
        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(liveAssignErb, options: DeferredLoadOptions));

        // Reaching a deferred REPEAT header error traps before entering loop
        const string liveRepeatErb = """
            @MAIN
            REPEAT UNDEFINED_COUNT
                A:0 = 99
            REND
            RETURN
            """;
        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(liveRepeatErb, options: DeferredLoadOptions));

        // Reaching a deferred WHILE header error traps before entering loop
        const string liveWhileErb = """
            @MAIN
            WHILE UNDEFINED_COND
                A:0 = 99
            WEND
            RETURN
            """;
        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(liveWhileErb, options: DeferredLoadOptions));

        // Reaching a deferred RETURNF error inside #FUNCTION traps at runtime
        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(
                deadErb + "\n@TRIGGER_RET\nA:0 = HELPER_FN(1)\nRETURN\n",
                entryFunctionName: "TRIGGER_RET",
                options: DeferredLoadOptions));
    }

    [Theory]
    [InlineData("@MAIN\nIF UNDEFINED_COND\nENDIF\n")]
    [InlineData("@MAIN\nIF 0\nELSEIF UNDEFINED_COND\nENDIF\n")]
    [InlineData("@MAIN\nSELECTCASE UNDEFINED_SUBJ\nCASE 1\nENDSELECT\n")]
    [InlineData("@MAIN\nSELECTCASE 1\nCASE UNDEFINED_CASE\nENDSELECT\n")]
    [InlineData("@MAIN\nFOR LOCAL, 0, UNDEFINED_LIMIT\nNEXT\n")]
    [InlineData("@MAIN\nDO\nLOOP UNDEFINED_COND\n")]
    [InlineData("@MAIN\nSIF UNDEFINED_COND\n    A:0 = 1\n")]
    [InlineData("@SUB(X)\nRETURN\n@MAIN\nCALL SUB, 1, 2\n")]
    [InlineData("@MAIN\nNOT_A_KNOWN_INSTRUCTION 123\n")]
    [InlineData("@MAIN\nRETURNF 1\n")]
    public void ReduceArgumentOnLoad_No_StillRejectsForceSetArgAndInvalidLineErrors(string erb)
    {
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(erb, options: DeferredLoadOptions));
    }

    [Fact]
    public void ReduceArgumentOnLoad_No_PreservesSurroundingLabelsWhenStatementTruncates()
    {
        const string erb = """
            @MAIN
            GOTO $AFTER_DEAD
            A:0 = UNDEFINED_BROKEN_VAR + 1
            $AFTER_DEAD
            A:1 = 777
            RETURN
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: DeferredLoadOptions);
        Assert.Equal(0L, run.GetInt("A", 0));
        Assert.Equal(777L, run.GetInt("A", 1));
    }

    // =========================================================================
    // 2. VARI / VARS — shadowing built-ins, const dims, init lists, re-entry
    // =========================================================================

    [Fact]
    public void ScopedVariables_ShadowBuiltins_ConstDims_InitLists_AndReentryClearing()
    {
        const string erh = """
            #DIM CONST BUF_LEN = 4
            #DIM CONST EXTRA_SLOTS = 2
            """;

        const string erb = """
            @SHADOW_WORKER
            VARI LOCAL = 100
            VARI STR = 55
            VARI COUNT = 9
            VARS LOCALS = "inner_locals"
            VARS ARGS = "inner_args"
            LOCAL += 23
            STR += 5
            A:0 = LOCAL
            A:1 = STR
            A:2 = COUNT
            SAVESTR:0 '= LOCALS
            SAVESTR:1 '= ARGS
            RETURN

            @REENTRY_TEST
            A:5 = 0
            $AGAIN
            VARI PARTIAL_I, BUF_LEN = 11, 22
            VARS PARTIAL_S, BUF_LEN = "p0", "p1"
            VARI INFERRED_I = 3, 6, 9
            VARS INFERRED_S = "s0", "s1", "s2"
            VARI UNINIT_ARR, EXTRA_SLOTS + 1
            VARI GRID, 2, 2
            IF A:5 == 0
                ; Capture initial values, then dirty all slots before re-entering via GOTO
                A:6 = PARTIAL_I:0 + PARTIAL_I:1 + PARTIAL_I:2 + PARTIAL_I:3
                A:7 = INFERRED_I:0 + INFERRED_I:1 + INFERRED_I:2
                SAVESTR:2 '= PARTIAL_S:0 + "|" + PARTIAL_S:1 + "|" + PARTIAL_S:2 + "|" + PARTIAL_S:3
                SAVESTR:3 '= INFERRED_S:0 + "|" + INFERRED_S:1 + "|" + INFERRED_S:2
                PARTIAL_I:0 = 999
                PARTIAL_I:2 = 888
                PARTIAL_I:3 = 777
                PARTIAL_S:2 '= "dirty"
                UNINIT_ARR:1 = 444
                GRID:1:1 = 555
                A:5 = 1
                GOTO $AGAIN
            ENDIF
            ; After re-entry: initialized slots reset, trailing slots zeroed, uninitialized 1D/2D arrays zeroed!
            A:8 = PARTIAL_I:0
            A:9 = PARTIAL_I:2
            A:10 = PARTIAL_I:3
            A:11 = UNINIT_ARR:1
            A:12 = GRID:1:1
            SAVESTR:4 '= PARTIAL_S:2
            RETURN

            @MAIN
            LOCAL = 7
            STR:0 '= "outer_str"
            LOCALS '= "outer_locals"
            CALL SHADOW_WORKER
            A:3 = LOCAL
            SAVESTR:5 '= STR:0
            SAVESTR:6 '= LOCALS
            CALL REENTRY_TEST
            RETURN
            """;

        CompilerOptions scopedOpts = StrictLoadOptions with { UseScopedVariableInstruction = true };
        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh, options: scopedOpts);

        // Built-in shadowing inside @SHADOW_WORKER
        Assert.Equal(123L, run.GetInt("A", 0));
        Assert.Equal(60L, run.GetInt("A", 1));
        Assert.Equal(9L, run.GetInt("A", 2));
        Assert.Equal("inner_locals", run.GetStr("SAVESTR", 0));
        Assert.Equal("inner_args", run.GetStr("SAVESTR", 1));

        // Caller's built-ins untouched
        Assert.Equal(7L, run.GetInt("A", 3));
        Assert.Equal("outer_str", run.GetStr("SAVESTR", 5));
        Assert.Equal("outer_locals", run.GetStr("SAVESTR", 6));

        // Initializer lists & const-folded dims
        Assert.Equal(33L, run.GetInt("A", 6));
        Assert.Equal(18L, run.GetInt("A", 7));
        Assert.Equal("p0|p1||", run.GetStr("SAVESTR", 2));
        Assert.Equal("s0|s1|s2", run.GetStr("SAVESTR", 3));

        // Re-entry array zeroing
        Assert.Equal(11L, run.GetInt("A", 8));
        Assert.Equal(0L, run.GetInt("A", 9));
        Assert.Equal(0L, run.GetInt("A", 10));
        Assert.Equal(0L, run.GetInt("A", 11));
        Assert.Equal(0L, run.GetInt("A", 12));
        Assert.Equal(string.Empty, run.GetStr("SAVESTR", 4));
    }

    [Theory]
    [InlineData("@MAIN\nVARI CONST = 1\n", "ERA1521")]
    [InlineData("@MAIN\nVARI IS = 1\n", "ERA1521")]
    [InlineData("@MAIN\nVARI PRINTL = 1\n", "ERA1521")]
    [InlineData("@MAIN\nVARI LIMIT = 1\n", "ERA1521")]
    [InlineData("@MAIN\nVARI ARR, 2 = 1, 2, 3\n", "ERA1522")]
    [InlineData("@MAIN\nVARI GRID, 2, 2 = 1, 2\n", "ERA1522")]
    [InlineData("@MAIN\nVARS BAD_STR = 123\n", "ERA1402")]
    public void ScopedVariables_RejectForbiddenKeywordsAndInvalidInitializers(string erb, string expectedCode)
    {
        CompilerOptions scopedOpts = StrictLoadOptions with { UseScopedVariableInstruction = true };
        var ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(erb, options: scopedOpts));
        Assert.Contains(ex.Diagnostics, d => d.Code == expectedCode);
    }

    // =========================================================================
    // 3. Expression-position user function deferred binding
    // =========================================================================

    [Fact]
    public void ExpressionDeferredBinding_CompilesInIntStrAndStrFormContexts_AndRespectsWarningModes()
    {
        const string erb = """
            @STR_DISPATCH(X)
            #FUNCTIONS
            IF X == 0
                RETURNF "ok"
            ENDIF
            RETURNF MISSING_RET_STR(X)

            @MAIN
            A:0 = 0
            IF 0
                A:0 = MISSING_INT_FN(1) + MISSING_INT_FN(2)
                STR:0 = %MISSING_PERCENT_FN(10)%
                STR:1 '= MISSING_RHS_STR_FN() + "_tail"
                STR:2 '= MISSING_COND_FN() ? "y" # "n"
                IF MISSING_CMP_STR_FN() == "target"
                    PRINTFORML %MISSING_PERCENT_FN(20)%
                ENDIF
            ENDIF
            SAVESTR:0 '= STR_DISPATCH(0)
            RETURN
            """;

        // IGNORE: 0 errors, 0 ERA1436 warnings, runs clean even under ReduceArgumentOnLoad = YES
        CompilerOptions ignoreOpts = StrictLoadOptions with { FunctionNotFoundWarning = DisplayWarningFlag.IGNORE };
        ExecutedRun runIgnore = CompilerTestHarness.CompileAndRun(erb, options: ignoreOpts);
        Assert.DoesNotContain(runIgnore.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(runIgnore.Compilation.Diagnostics, d => d.Code == "ERA1436" || d.Code == "ERA1304");
        Assert.Equal("ok", runIgnore.GetStr("SAVESTR", 0));

        // ONCE: emits at most 1 warning per source file (matches upstream FunctionNotFoundWarning=ONCE)
        CompilerOptions onceOpts = StrictLoadOptions with { FunctionNotFoundWarning = DisplayWarningFlag.ONCE };
        CompilationResult resOnce = CompilerTestHarness.CompileSingleErb(erb, options: onceOpts);
        Assert.DoesNotContain(resOnce.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(resOnce.Diagnostics, d => d.Code == "ERA1304");
        Assert.Single(resOnce.Diagnostics, d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning);

        // LATER: defers all missing-function warnings cleanly without errors
        CompilerOptions laterOpts = StrictLoadOptions with { FunctionNotFoundWarning = DisplayWarningFlag.LATER };
        CompilationResult resLater = CompilerTestHarness.CompileSingleErb(erb, options: laterOpts);
        Assert.DoesNotContain(resLater.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(resLater.Diagnostics, d => d.Code == "ERA1304");
        Assert.Equal(8, resLater.Diagnostics.Count(d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning));

        // DISPLAY: warns at every call site
        CompilerOptions displayOpts = StrictLoadOptions with { FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY };
        CompilationResult resDisplay = CompilerTestHarness.CompileSingleErb(erb, options: displayOpts);
        Assert.DoesNotContain(resDisplay.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(resDisplay.Diagnostics, d => d.Code == "ERA1304");
        Assert.Equal(2, resDisplay.Diagnostics.Count(d => d.Code == "ERA1436" && d.Message.Contains("MISSING_INT_FN", StringComparison.Ordinal)));
        Assert.Equal(2, resDisplay.Diagnostics.Count(d => d.Code == "ERA1436" && d.Message.Contains("MISSING_PERCENT_FN", StringComparison.Ordinal)));

        // Live execution of unresolved int or str expression call throws KeyNotFoundException
        Assert.Throws<KeyNotFoundException>(() =>
            CompilerTestHarness.CompileAndRun("@MAIN\nA:0 = LIVE_MISSING_INT(1)\nRETURN\n", options: ignoreOpts));
        Assert.Throws<KeyNotFoundException>(() =>
            CompilerTestHarness.CompileAndRun("@MAIN\nSTR:0 = %LIVE_MISSING_STR(1)%\nRETURN\n", options: ignoreOpts));

        // #DIM CONST typo MUST still fail compile-time constant folding!
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                "@MAIN\nRETURN\n",
                erhSource: "#DIM CONST BAD_CONST = NON_EXISTENT_CONST_FN()\n",
                options: ignoreOpts));
    }

    [Fact]
    public void DynamicDimInitializer_ForwardDeclaredFunctions_BindStatically_AndMissingDimSDeferred()
    {
        const string forwardErb = """
            @MAIN
            #DIM DYNAMIC FWD_I = FORWARD_INT_FN(21)
            #DIMS DYNAMIC FWD_S = FORWARD_STR_FN("hi")
            A:0 = FWD_I
            SAVESTR:0 '= FWD_S
            RETURN

            @FORWARD_INT_FN(X)
            #FUNCTION
            RETURNF X * 2

            @FORWARD_STR_FN(S)
            #FUNCTIONS
            #DIMS S
            RETURNF S + "_ok"
            """;

        CompilerOptions strictDisplayOpts = StrictLoadOptions with { FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY };
        ExecutedRun run = CompilerTestHarness.CompileAndRun(forwardErb, options: strictDisplayOpts);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Code == "ERA1436");
        Assert.Equal(42L, run.GetInt("A", 0));
        Assert.Equal("hi_ok", run.GetStr("SAVESTR", 0));

        // Forward-declared #FUNCTION / #FUNCTIONS MUST defer to Phase 4 static OpCode.Call (zero CallDynamic!)
        Assert.Contains(run.Compilation.Module.Instructions, insn => insn.Op == OpCode.Call);
        Assert.DoesNotContain(run.Compilation.Module.Instructions, insn => insn.Op == OpCode.CallDynamic);

        // Phase 4 static binding still enforces arity on forward-declared #FUNCTION initializers
        const string badArityErb = """
            @MAIN
            #DIM DYNAMIC BAD_I = FORWARD_INT_FN(1, 2)
            A:0 = BAD_I
            RETURN

            @FORWARD_INT_FN(X)
            #FUNCTION
            RETURNF X
            """;
        var arityEx = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(badArityErb, options: StrictLoadOptions));
        Assert.Contains(arityEx.Diagnostics, d => d.Code == "ERA1437");

        // Genuinely missing function in #DIMS/#DIM DYNAMIC late-binds with expected ValueKind (no ERA1521!)
        const string missingDynamicErb = """
            @DEAD_INIT_HELPER
            #DIMS DYNAMIC MISSING_S = NO_SUCH_INIT_STR_FN()
            #DIM DYNAMIC MISSING_I = NO_SUCH_INIT_INT_FN()
            SAVESTR:1 '= MISSING_S
            A:1 = MISSING_I
            RETURN

            @MAIN
            A:0 = 7
            RETURN
            """;

        CompilerOptions strictIgnoreOpts = StrictLoadOptions with { FunctionNotFoundWarning = DisplayWarningFlag.IGNORE };
        ExecutedRun missingIgnoreRun = CompilerTestHarness.CompileAndRun(missingDynamicErb, options: strictIgnoreOpts);
        Assert.DoesNotContain(missingIgnoreRun.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(missingIgnoreRun.Compilation.Diagnostics, d => d.Code is "ERA1521" or "ERA1436");
        Assert.Equal(7L, missingIgnoreRun.GetInt("A", 0));
        Assert.Contains(missingIgnoreRun.Compilation.Module.Instructions, insn => insn.Op == OpCode.CallDynamic);

        CompilationResult missingDisplayRes = CompilerTestHarness.CompileSingleErb(missingDynamicErb, options: strictDisplayOpts);
        Assert.DoesNotContain(missingDisplayRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, missingDisplayRes.Diagnostics.Count(d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning));

        Assert.Throws<KeyNotFoundException>(() =>
            CompilerTestHarness.CompileAndRun(
                missingDynamicErb,
                entryFunctionName: "DEAD_INIT_HELPER",
                options: strictIgnoreOpts));
    }

    [Fact]
    public void Ternary_DeferredUnknownCall_InNeutralSelectCaseContext_HarmonizesBothBranchOrders()
    {
        const string erb = """
            @MAIN
            FLAG:0 = 0
            FLAG:1 = 1
            SELECTCASE FLAG:0 ? MISSING_TRUE_STR() # "ok_a"
                CASE "ok_a"
                    A:0 = 11
            ENDSELECT
            SELECTCASE FLAG:1 ? "ok_b" # MISSING_FALSE_STR()
                CASE "ok_b"
                    A:1 = 22
            ENDSELECT
            SELECTCASE FLAG:0 ? MISSING_TRUE_INT() # 77
                CASE 77
                    A:2 = 33
            ENDSELECT
            SELECTCASE FLAG:1 ? 88 # MISSING_FALSE_INT()
                CASE 88
                    A:3 = 44
            ENDSELECT
            PRINTVL FLAG:0 ? MISSING_PRINTV_TRUE() # "pv1", "|", FLAG:1 ? "pv2" # MISSING_PRINTV_FALSE()
            RETURN
            """;

        CompilerOptions strictIgnoreOpts = StrictLoadOptions with { FunctionNotFoundWarning = DisplayWarningFlag.IGNORE };
        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: strictIgnoreOpts);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Code == "ERA1414");
        Assert.Equal(11L, run.GetInt("A", 0));
        Assert.Equal(22L, run.GetInt("A", 1));
        Assert.Equal(33L, run.GetInt("A", 2));
        Assert.Equal(44L, run.GetInt("A", 3));
        Assert.Equal(["pv1|pv2"], run.PrintedLines);

        // Concrete mismatched branches in neutral SELECTCASE MUST still report ERA1414!
        var mismatchEx = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                "@MAIN\nSELECTCASE FLAG:0 ? \"ok\" # 123\nCASE 123\nENDSELECT\nRETURN\n",
                options: strictIgnoreOpts));
        Assert.Contains(mismatchEx.Diagnostics, d => d.Code == "ERA1414");
    }

    // =========================================================================
    // 4. VARSET / CVARSET type mismatch (warn + THROW under YES & NO)
    // =========================================================================

    [Theory]
    [InlineData(ReduceArgumentOnLoadFlag.NO)]
    [InlineData(ReduceArgumentOnLoadFlag.YES)]
    public void VarSetAndCVarSet_TypeMismatch_WarnsAndTrapsUnderBothYesAndNo(ReduceArgumentOnLoadFlag loadMode)
    {
        CompilerOptions opts = CompilerOptions.Default with
        {
            ReduceArgumentOnLoad = loadMode,
            IgnoreUncalledFunction = false,
        };

        const string deadErb = """
            @MAIN
            ADDVOIDCHARA
            STR:0 '= "keep_str"
            A:0 = 123
            CSTR:0:0 '= "keep_cstr"
            CFLAG:0:0 = 456
            IF 0
                VARSET STR, 0
                VARSET A, "bad_int"
                CVARSET CSTR, 0, -1
                CVARSET CFLAG, 0, "bad_cflag"
            ENDIF
            RETURN
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(deadErb, options: opts);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, run.Compilation.Diagnostics.Count(d => d.Code == "ERA1402" && d.Severity == DiagnosticSeverity.Warning));
        Assert.Equal(2, run.Compilation.Diagnostics.Count(d => d.Code == "ERA1401" && d.Severity == DiagnosticSeverity.Warning));
        Assert.Equal("keep_str", run.GetStr("STR", 0));
        Assert.Equal(123L, run.GetInt("A", 0));

        // Executed mismatched VARSET / CVARSET MUST trap at runtime (not silent no-op)
        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun("@MAIN\nVARSET STR, 0\nRETURN\n", options: opts));
        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun("@MAIN\nADDVOIDCHARA\nCVARSET CSTR, 0, -1\nRETURN\n", options: opts));
    }

    [Fact]
    public void PrintDataAndStrData_MismatchedTargetVar_WarnsAndTrapsAtRuntime()
    {
        const string deadErb = """
            @MAIN
            IF 0
                PRINTDATA STR:0
                    DATA hello
                ENDDATA
                STRDATA A:0
                    DATA world
                ENDDATA
            ENDIF
            A:1 = 1
            RETURN
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(deadErb, options: StrictLoadOptions);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(run.Compilation.Diagnostics, d => d.Code == "ERA1723" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(run.Compilation.Diagnostics, d => d.Code == "ERA1722" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Equal(1L, run.GetInt("A", 1));

        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun("@MAIN\nPRINTDATA STR:0\nDATA hi\nENDDATA\nRETURN\n", options: StrictLoadOptions));
    }

    // =========================================================================
    // 5. BEGIN unknown phase compile-time warning + ICFunction + no unwind
    // =========================================================================

    [Fact]
    public void BeginUnknownPhase_WarnsAtCompile_ObeysFunctionCase_AndFaultsBeforeUnwind()
    {
        const string deadErb = """
            @MAIN
            IF 0
                BEGIN EVENTBUY
            ENDIF
            A:0 = 99
            RETURN
            """;

        ExecutedRun deadRun = CompilerTestHarness.CompileAndRun(deadErb, options: StrictLoadOptions);
        Assert.DoesNotContain(deadRun.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(deadRun.Compilation.Diagnostics, d => d.Code == "ERA1635" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Equal(99L, deadRun.GetInt("A", 0));

        // Executed BEGIN EVENTBUY inside nested CALL faults BEFORE unwinding the call stack!
        const string liveErb = """
            @INNER
            BEGIN EVENTBUY
            RETURN

            @MAIN
            CALL INNER
            RETURN
            """;
        CompilationResult liveComp = CompilerTestHarness.CompileSingleErb(liveErb, options: StrictLoadOptions);
        Assert.Contains(liveComp.Diagnostics, d => d.Code == "ERA1635" && d.Severity == DiagnosticSeverity.Warning);

        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", liveErb);
        using var engine = new EmueraEngine(liveComp.Module, vfs);
        engine.PushEntryFrame(liveComp.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        EngineStepStatus status = engine.Step(10_000);
        Assert.Equal(EngineStepStatus.Faulted, status);
        var faultEx = Assert.IsType<InvalidOperationException>(engine.FaultException);
        Assert.Contains("Unknown BEGIN", faultEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, engine.CallStack.Count); // Both MAIN and INNER frames intact — not unwound!

        // ICFunction = IgnoreCase && !CompatiFunctionNoIgnoreCase
        CompilerOptions ignoreFuncCase = StrictLoadOptions with { IgnoreCase = true, CompatiFunctionNoIgnoreCase = false };
        CompilationResult lowerOk = CompilerTestHarness.CompileSingleErb("@MAIN\nBEGIN shop\nRETURN\n", options: ignoreFuncCase);
        Assert.DoesNotContain(lowerOk.Diagnostics, d => d.Code == "ERA1635");

        CompilerOptions exactFuncCase = StrictLoadOptions with { IgnoreCase = true, CompatiFunctionNoIgnoreCase = true };
        CompilationResult lowerWarn = CompilerTestHarness.CompileSingleErb("@MAIN\nBEGIN shop\nRETURN\n", options: exactFuncCase);
        Assert.Contains(lowerWarn.Diagnostics, d => d.Code == "ERA1635" && d.Severity == DiagnosticSeverity.Warning);
    }

    // =========================================================================
    // 6. CompatiFuncArgAutoConvert — compile-time TOSTR on static CALL/JUMP/CALLF
    // =========================================================================

    [Fact]
    public void CompatiFuncArgAutoConvert_StaticCallJumpCallf_ConvertsIntToStr_AndRejectsStrToInt()
    {
        const string erb = """
            @ACCEPT_STR, ARGS:0, ARG:0
            SAVESTR:(ARG:0) '= ARGS:0
            RETURN

            @ACCEPT_STR_JUMP, ARGS:0
            SAVESTR:2 '= ARGS:0
            RETURN

            @ACCEPT_STR_F(ARGS:0)
            #FUNCTIONS
            RETURNF "[" + ARGS:0 + "]"

            @DO_JUMP
            LOCAL = -7
            JUMP ACCEPT_STR_JUMP, LOCAL * 3

            @MAIN
            LOCAL = 120
            CALL ACCEPT_STR, 42, 0
            CALL ACCEPT_STR, LOCAL + 3, 1
            CALL DO_JUMP
            CALLF ACCEPT_STR_F(99)
            SAVESTR:3 '= ACCEPT_STR_F(LOCAL + 5)
            RETURN
            """;

        // Default (CompatiFuncArgAutoConvert = false) rejects Int -> Str under strict load
        var exStrict = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(erb, options: StrictLoadOptions with { CompatiFuncArgAutoConvert = false }));
        Assert.Contains(exStrict.Diagnostics, d => d.Code == "ERA1625");

        // CompatiFuncArgAutoConvert = true: compiles and converts both constant and dynamic Int args cleanly
        CompilerOptions autoOpts = StrictLoadOptions with { CompatiFuncArgAutoConvert = true };
        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: autoOpts);
        Assert.Equal("42", run.GetStr("SAVESTR", 0));
        Assert.Equal("123", run.GetStr("SAVESTR", 1));
        Assert.Equal("-21", run.GetStr("SAVESTR", 2));
        Assert.Equal("[125]", run.GetStr("SAVESTR", 3));

        // Verify literal Int arg in static CALL folded directly to string constant (zero TOSTR call emitted!)
        const string literalOnlyErb = """
            @TAKE_S, ARGS
            SAVESTR:0 '= ARGS
            RETURN
            @MAIN
            CALL TAKE_S, 42
            RETURN
            """;
        CompilationResult foldedRes = CompilerTestHarness.CompileSingleErb(literalOnlyErb, options: autoOpts);
        bool hasToStrCall = foldedRes.Module.Instructions.Any(insn =>
            insn.Op == OpCode.BuiltinCallStr && insn.Immediate == (int)BuiltinMethodKind.TOSTR);
        Assert.False(hasToStrCall);

        // Str -> Int MUST still be rejected even when CompatiFuncArgAutoConvert = true
        const string strToIntErb = """
            @TAKE_I, ARG
            RETURN
            @MAIN
            CALL TAKE_I, "123"
            RETURN
            """;
        var exStrToInt = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(strToIntErb, options: autoOpts));
        Assert.Contains(exStrToInt.Diagnostics, d => d.Code == "ERA1625");
    }

    // =========================================================================
    // 7. INPUTS / ONEINPUTS / BINPUTS / ONEBINPUTS arg 0 as FORM string
    // =========================================================================

    [Fact]
    public void StringInputFamily_Arg0ParsedAsFormString_WithPlainTextAndInterpolation()
    {
        const string erb = """
            @MAIN
            LOCALS:0 '= "dynamic_val"
            A:0 = 7
            SKIPDISP 1
            INPUTS 決定, 0, 1
            SAVESTR:0 '= RESULTS:0
            INPUTS %LOCALS:0%, 0, 1
            SAVESTR:1 '= RESULTS:0
            ONEINPUTS %LOCALS:0%_{A:0 + 1}, 0, 1
            SAVESTR:2 '= RESULTS:0
            BINPUTS 確認, 0, 1
            SAVESTR:3 '= RESULTS:0
            ONEBINPUTS %LOCALS:0%, 0, 1
            SAVESTR:4 '= RESULTS:0
            SKIPDISP 0
            RETURN
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: StrictLoadOptions);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("決定", run.GetStr("SAVESTR", 0));
        Assert.Equal("dynamic_val", run.GetStr("SAVESTR", 1));
        Assert.Equal("dynamic_val_8", run.GetStr("SAVESTR", 2));
        Assert.Equal("確認", run.GetStr("SAVESTR", 3));
        Assert.Equal("dynamic_val", run.GetStr("SAVESTR", 4));

        // Omitted arg 0 and 0-arg forms remain valid
        CompilationResult emptyAndOmitted = CompilerTestHarness.CompileSingleErb(
            "@MAIN\nINPUTS\nINPUTS , 1, 1\nONEINPUTS\nBINPUTS\nONEBINPUTS\nRETURN\n",
            options: StrictLoadOptions);
        Assert.DoesNotContain(emptyAndOmitted.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        // TINPUTS arg 1 remains a standard Str expression (bare unknown identifier rejected under strict load)
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nTINPUTS 100, UNQUOTED_IDENT\nRETURN\n", options: StrictLoadOptions));
    }

    // =========================================================================
    // 8. TINPUT* arg 4 requires non-omitted arg 3
    // =========================================================================

    [Theory]
    [InlineData("TINPUT 100, 0, , \"timeout\"")]
    [InlineData("TINPUTS 100, \"def\", , \"timeout\"")]
    [InlineData("TONEINPUT 100, 0, , \"timeout\"")]
    [InlineData("TONEINPUTS 100, \"d\", , \"timeout\"")]
    [InlineData("TINPUTNF 100, 0, , \"timeout\"")]
    [InlineData("TINPUTSNF 100, \"def\", , \"timeout\"")]
    [InlineData("TONEINPUTNF 100, 0, , \"timeout\"")]
    [InlineData("TONEINPUTSNF 100, \"d\", , \"timeout\"")]
    public void TimedInputFamily_OmittedArg3WithArg4_FailsCompileUnderYes_AndTrapsUnderNo(string stmt)
    {
        string erb = $"@MAIN\n{stmt}\nRETURN\n";

        var ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(erb, options: StrictLoadOptions));
        Assert.Contains(ex.Diagnostics, d => d.Code == "ERA1599");

        // Under NO: compiles with warning and traps at runtime if executed
        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(erb, options: DeferredLoadOptions));
    }

    [Fact]
    public void TimedInputFamily_Arg3AndArg4BothPresent_CompilesCleanly()
    {
        const string erb = """
            @MAIN
            TINPUT 100, 0, 0, "timeout"
            TINPUTS 100, "def", 1, "timeout"
            TONEINPUTNF 100, 0, 0, "timeout", 1, 1
            TONEINPUTSNF 100, "d", 1, "timeout", 1, 1
            RETURN
            """;

        CompilationResult res = CompilerTestHarness.CompileSingleErb(erb, options: StrictLoadOptions);
        Assert.DoesNotContain(res.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    // =========================================================================
    // 9. RETURN supports >64 return values (both constant and dynamic lists)
    // =========================================================================

    [Fact]
    public void Return_MoreThan64Values_ConstantAndDynamic_PopulateResultSlotsAccurately()
    {
        const int count = 170;
        string constVals = string.Join(", ", Enumerable.Range(0, count).Select(i => (1000 + i).ToString()));
        string dynVals = string.Join(", ", Enumerable.Range(0, count).Select(i => $"LOCAL + {i}"));

        string erb = $$"""
            @RET_CONST
            RETURN {{constVals}}

            @RET_DYN
            LOCAL = 2000
            RETURN {{dynVals}}

            @MAIN
            CALL RET_CONST
            A:0 = RESULT:0
            A:1 = RESULT:64
            A:2 = RESULT:169
            CALL RET_DYN
            A:3 = RESULT:0
            A:4 = RESULT:64
            A:5 = RESULT:169
            RETURN
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: StrictLoadOptions);
        Assert.DoesNotContain(run.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(1000L, run.GetInt("A", 0));
        Assert.Equal(1064L, run.GetInt("A", 1));
        Assert.Equal(1169L, run.GetInt("A", 2));
        Assert.Equal(2000L, run.GetInt("A", 3));
        Assert.Equal(2064L, run.GetInt("A", 4));
        Assert.Equal(2169L, run.GetInt("A", 5));
    }
}
