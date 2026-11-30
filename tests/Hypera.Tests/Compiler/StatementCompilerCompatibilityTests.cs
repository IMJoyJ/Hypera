using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class StatementCompilerCompatibilityTests
{
    [Fact]
    public void H01_OmittedArgs_ArgArgsAndPrivateDim_ImplicitlyDefaultEvenWhenCompatiOff()
    {
        string erb = """
            @WITH_ARG_AND_PRIVATE(ARG, ARGS, STAT_N, DYN_S, EXPLICIT_N = 42)
            #DIM STAT_N
            #DIMS DYNAMIC DYN_S
            #DIM DYNAMIC EXPLICIT_N
            A:0 = ARG
            STR:0 '= ARGS
            A:1 = STAT_N
            STR:1 '= DYN_S
            A:2 = EXPLICIT_N
            STAT_N = 999
            RETURN

            @METHOD_OMIT(ARG, DYN_N, DYN_S)
            #FUNCTION
            #DIM DYNAMIC DYN_N
            #DIMS DYNAMIC DYN_S
            RETURNF ARG * 100 + DYN_N * 10 + STRLENS(DYN_S)

            @MAIN
            ; First call populates STAT_N to 999 inside callee
            CALL WITH_ARG_AND_PRIVATE, 7, "hi", 12, "ab", 55
            A:10 = A:0
            A:11 = A:1
            A:12 = A:2
            STR:10 '= STR:0
            STR:11 '= STR:1

            ; Second call omits all args even with CompatiFuncArgOptional = false -> resets ARG/ARGS/STAT_N/DYN_S to 0/"" and uses explicit 42
            CALL WITH_ARG_AND_PRIVATE
            A:20 = A:0
            A:21 = A:1
            A:22 = A:2
            STR:20 '= STR:0
            STR:21 '= STR:1

            ; Middle omitted arguments in statement and expression calls
            CALL WITH_ARG_AND_PRIVATE, , "mid", , "xyz"
            A:30 = A:0
            A:31 = A:1
            STR:30 '= STR:0
            STR:31 '= STR:1

            A:40 = METHOD_OMIT()
            A:41 = METHOD_OMIT(, 3, "abcd")
            A:42 = METHOD_OMIT(2, , )
            """;

        CompilerOptions strictOpt = CompilerOptions.Default with
        {
            CompatiFuncArgOptional = false,
            IgnoreUncalledFunction = false,
            ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
        };

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: strictOpt);
        Assert.Equal(7L, run.GetInt("A", 10));
        Assert.Equal(12L, run.GetInt("A", 11));
        Assert.Equal(55L, run.GetInt("A", 12));
        Assert.Equal("hi", run.GetStr("STR", 10));
        Assert.Equal("ab", run.GetStr("STR", 11));

        // Omitted ARG/ARGS/static #DIM/dynamic #DIMS reset to 0 / "" (explicit default 42 kept)
        Assert.Equal(0L, run.GetInt("A", 20));
        Assert.Equal(0L, run.GetInt("A", 21));
        Assert.Equal(42L, run.GetInt("A", 22));
        Assert.Equal(string.Empty, run.GetStr("STR", 20));
        Assert.Equal(string.Empty, run.GetStr("STR", 21));

        // Middle omission
        Assert.Equal(0L, run.GetInt("A", 30));
        Assert.Equal(0L, run.GetInt("A", 31));
        Assert.Equal("mid", run.GetStr("STR", 30));
        Assert.Equal("xyz", run.GetStr("STR", 31));

        // Expression calls with omissions
        Assert.Equal(0L, run.GetInt("A", 40));
        Assert.Equal(34L, run.GetInt("A", 41));
        Assert.Equal(200L, run.GetInt("A", 42));

        // Global and LOCAL/LOCALS parameters MUST still fail when CompatiFuncArgOptional = false
        var exGlobalStmt = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("""
                @TAKE_GLOBAL(A:0)
                RETURN
                @MAIN
                CALL TAKE_GLOBAL
                """, options: strictOpt));
        Assert.Contains(exGlobalStmt.Diagnostics, d => d.Code == "ERA1623");

        var exLocalStmt = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("""
                @TAKE_LOCAL(LOCAL:0)
                RETURN
                @MAIN
                CALL TAKE_LOCAL
                """, options: strictOpt));
        Assert.Contains(exLocalStmt.Diagnostics, d => d.Code == "ERA1623");

        var exGlobalExpr = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("""
                @TAKE_GLOBAL_F(A:0)
                #FUNCTION
                RETURNF A:0
                @MAIN
                B:0 = TAKE_GLOBAL_F()
                """, options: strictOpt));
        Assert.Contains(exGlobalExpr.Diagnostics, d => d.Code == "ERA1441");

        // REF parameters can NEVER be omitted, even when CompatiFuncArgOptional = true
        CompilerOptions optionalOn = strictOpt with { CompatiFuncArgOptional = true };
        var exRefStmt = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("""
                @TAKE_REF(ARR)
                #DIM REF ARR
                RETURN
                @MAIN
                CALL TAKE_REF
                """, options: optionalOn));
        Assert.Contains(exRefStmt.Diagnostics, d => d.Code == "ERA1622");

        var exRefExpr = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("""
                @TAKE_REF_F(ARR)
                #FUNCTION
                #DIM REF ARR
                RETURNF ARR:0
                @MAIN
                B:0 = TAKE_REF_F()
                """, options: optionalOn));
        Assert.Contains(exRefExpr.Diagnostics, d => d.Code == "ERA1438");
    }

    [Fact]
    public void H01_OmittedGlobalAndLocalParams_WhenCompatiOn_LeaveTargetsUnmodified()
    {
        string erb = """
            @USE_GLOBALS(A:0, STR:0, LOCAL:0)
            B:0 = A:0
            STR:1 '= STR:0
            B:1 = LOCAL:0
            RETURN

            @USE_GLOBAL_F(A:1, STR:2)
            #FUNCTION
            STR:3 '= STR:2
            RETURNF A:1

            @MAIN
            A:0 = 777
            STR:0 '= "keep_str"
            LOCAL@USE_GLOBALS:0 = 555
            CALL USE_GLOBALS
            B:10 = B:0
            STR:10 '= STR:1
            B:11 = B:1

            ; Middle omit leaves A:0 and LOCAL:0 intact while updating STR:0
            CALL USE_GLOBALS, , "updated_str",
            B:20 = B:0
            STR:20 '= STR:1
            B:21 = B:1

            ; Expression function with omitted global parameters leaves A:1 and STR:2 unmodified
            A:1 = 888
            STR:2 '= "keep_expr_str"
            B:30 = USE_GLOBAL_F()
            STR:30 '= STR:3
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: CompilerOptions.Default with
            {
                CompatiFuncArgOptional = true,
                IgnoreUncalledFunction = false,
            });

        Assert.Equal(777L, run.GetInt("B", 10));
        Assert.Equal("keep_str", run.GetStr("STR", 10));
        Assert.Equal(555L, run.GetInt("B", 11));

        Assert.Equal(777L, run.GetInt("B", 20));
        Assert.Equal("updated_str", run.GetStr("STR", 20));
        Assert.Equal(555L, run.GetInt("B", 21));

        Assert.Equal(888L, run.GetInt("B", 30));
        Assert.Equal("keep_expr_str", run.GetStr("STR", 30));
    }

    [Fact]
    public void H01_CompatiErrorLine_DeadBrokenLinesRunClean_AndLiveBrokenLinesThrowAtRuntime()
    {
        string erb = """
            @BROKEN_HEADER(UNKNOWN_PARAM_XYZ)
            A:9 = 1
            RETURN

            @RUN_CASE(MODE)
            #DIM DYNAMIC MODE
            A:0 = 10
            IF MODE == 1
                NO_SUCH_VAR = 123
            ELSEIF MODE == 2
                IF NO_SUCH_COND == 1
                    A:1 = 1
                ENDIF
            ELSEIF MODE == 3
                SIF NO_SUCH_SIF
                    A:1 = 2
            ELSEIF MODE == 4
                GOTO MISSING_LABEL_XYZ
            ELSEIF MODE == 5
                CALL BROKEN_HEADER, 1
            ENDIF
            A:0 = 99
            RETURN

            @MAIN
            CALL RUN_CASE, 0
            """;

        // Default CompatiErrorLine = false rejects broken lines at compile time
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                erb,
                options: CompilerOptions.Default with { CompatiErrorLine = false, IgnoreUncalledFunction = false }));

        // CompatiErrorLine = true downgrades errors to warnings and emits runtime THROW traps
        CompilerOptions failSoftOpts = CompilerOptions.Default with
        {
            CompatiErrorLine = true,
            IgnoreUncalledFunction = false,
        };
        ExecutedRun cleanRun = CompilerTestHarness.CompileAndRun(erb, options: failSoftOpts);
        Assert.DoesNotContain(cleanRun.Compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.True(cleanRun.Compilation.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning) >= 5);
        Assert.Equal(99L, cleanRun.GetInt("A", 0));

        // Executing each broken branch traps with InvalidOperationException carrying the compile error message
        foreach (int mode in new[] { 1, 2, 3, 4, 5 })
        {
            string liveErb = erb.Replace("CALL RUN_CASE, 0", $"CALL RUN_CASE, {mode}", StringComparison.Ordinal);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                CompilerTestHarness.CompileAndRun(liveErb, options: failSoftOpts));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
    }

    [Fact]
    public void H04_FunctionNotFoundWarning_HonorsAllModes_AndLateBindsDeadVsLiveCalls()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("ERB/FILE_A.ERB", """
                @MAIN
                A:0 = 1
                IF A:1 == 1
                    CALL MISSING_FUNC_A1, 10
                ELSEIF A:1 == 2
                    JUMP MISSING_FUNC_A2
                ELSEIF A:1 == 3
                    CALLF MISSING_METHOD_A3(5)
                ENDIF
                CALL FILE_B_HELPER
                A:0 = 42
                """)
            .AddFile("ERB/FILE_B.ERB", """
                @FILE_B_HELPER
                IF 0
                    CALL MISSING_FUNC_B1
                    CALL MISSING_FUNC_B2
                ENDIF
                RETURN
                """);

        // 1. IGNORE: zero diagnostics, compiles cleanly and dead branches run cleanly
        ExecutedRun ignoreRun = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            options: CompilerOptions.Default with
            {
                FunctionNotFoundWarning = DisplayWarningFlag.IGNORE,
                IgnoreUncalledFunction = false,
            });
        Assert.Empty(ignoreRun.Compilation.Diagnostics);
        Assert.Equal(42L, ignoreRun.GetInt("A", 0));

        // 2. ONCE: 1 warning per file (2 files -> 2 warnings total), 0 errors
        CompilationResult onceRes = CompilerTestHarness.Compile(
            vfs,
            options: CompilerOptions.Default with
            {
                FunctionNotFoundWarning = DisplayWarningFlag.ONCE,
                IgnoreUncalledFunction = false,
            });
        Assert.DoesNotContain(onceRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, onceRes.Diagnostics.Count(d => d.Code is "ERA1612" or "ERA1616"));

        // 3. DISPLAY: every missing call site produces a warning (5 total), 0 errors
        CompilationResult displayRes = CompilerTestHarness.Compile(
            vfs,
            options: CompilerOptions.Default with
            {
                FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY,
                IgnoreUncalledFunction = false,
            });
        Assert.DoesNotContain(displayRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(4, displayRes.Diagnostics.Count(d => d.Code == "ERA1612"));
        Assert.Equal(1, displayRes.Diagnostics.Count(d => d.Code == "ERA1616"));

        // 4. LATER: deferred warnings appended at end, 0 errors
        CompilationResult laterRes = CompilerTestHarness.Compile(
            vfs,
            options: CompilerOptions.Default with
            {
                FunctionNotFoundWarning = DisplayWarningFlag.LATER,
                IgnoreUncalledFunction = false,
            });
        Assert.DoesNotContain(laterRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(5, laterRes.Diagnostics.Count(d => d.Code is "ERA1612" or "ERA1616"));

        // 5. Reaching an unresolved CALL, JUMP, or CALLF at runtime throws KeyNotFoundException
        foreach (string stmt in new[] { "CALL MISSING_LIVE", "JUMP MISSING_LIVE", "CALLF MISSING_LIVE_F(1)" })
        {
            var ex = Assert.Throws<KeyNotFoundException>(() =>
                CompilerTestHarness.CompileAndRun(
                    $"@MAIN\n{stmt}\n",
                    options: CompilerOptions.Default with
                    {
                        FunctionNotFoundWarning = DisplayWarningFlag.IGNORE,
                        IgnoreUncalledFunction = false,
                    }));
            Assert.Contains("MISSING_LIVE", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 6. Expression-position unknown method calls now late-bind under FunctionNotFoundWarning,
        //    report ERA1436 warning when DISPLAY is enabled, succeed when dead, and throw KeyNotFoundException if reached.
        CompilationResult exprDisplayRes = CompilerTestHarness.CompileSingleErb(
            "@MAIN\nIF 0\n    A:0 = UNKNOWN_EXPR_FN(1)\nENDIF\n",
            options: CompilerOptions.Default with
            {
                FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY,
                ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
            });
        Assert.DoesNotContain(exprDisplayRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(exprDisplayRes.Diagnostics, d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning);

        var exLiveExpr = Assert.Throws<KeyNotFoundException>(() =>
            CompilerTestHarness.CompileAndRun(
                "@MAIN\nA:0 = UNKNOWN_EXPR_FN(1)\n",
                options: CompilerOptions.Default with { FunctionNotFoundWarning = DisplayWarningFlag.IGNORE }));
        Assert.Contains("UNKNOWN_EXPR_FN", exLiveExpr.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void H05_SetIdentifier_CompilesAndRunsAsVariableAndArray()
    {
        string erb = """
            @DOUBLE_VAL(X)
            #FUNCTION
            #DIM DYNAMIC X
            RETURNF X * 2

            @MAIN
            #DIM Set
            #DIM set_arr, 2
            Set=1
            A:0 = Set
            Set=DOUBLE_VAL(21)
            A:1 = Set
            set = 0
            A:2 = set

            CALL SUB_ARRAY_SET
            """;

        string erb2 = """
            @SUB_ARRAY_SET
            #DIM set, 2
            LOCAL = 77
            set = 5
            set:1 = LOCAL
            A:3 = set:0
            A:4 = set:1
            RETURN
            """;

        var vfs = new CompilerMemoryVfs()
            .AddFile("ERB/MAIN.ERB", erb)
            .AddFile("ERB/SUB.ERB", erb2);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            options: CompilerOptions.Default with { IgnoreUncalledFunction = false });
        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(42L, run.GetInt("A", 1));
        Assert.Equal(0L, run.GetInt("A", 2));
        Assert.Equal(5L, run.GetInt("A", 3));
        Assert.Equal(77L, run.GetInt("A", 4));
    }

    [Fact]
    public void H09_TrailingAndMiddleEmptyInstructionArgs_CompileAndRun_WhileRequiredArgsStayStrict()
    {
        string erb = """
            @MAIN
            #DIMS DYNAMIC DSTR, 4
            #DIM DYNAMIC NUMS, 5
            #DIM DYNAMIC IDX
            #DIM DYNAMIC SUM_VAL

            DSTR:0 '= "alpha"
            DSTR:1 '= "beta"
            VARSET DSTR, 
            STR:0 '= DSTR:0
            STR:1 '= DSTR:1

            NUMS:0 = 10
            NUMS:1 = 20
            NUMS:2 = 30
            NUMS:3 = 40
            VARSET NUMS, , 1, 3
            A:0 = NUMS:0
            A:1 = NUMS:1
            A:2 = NUMS:2
            A:3 = NUMS:3

            VARSET NUMS, 9, 2, 
            A:4 = NUMS:1
            A:5 = NUMS:2
            A:6 = NUMS:4

            ; FOR with trailing comma defaults step to 1
            SUM_VAL = 0
            FOR IDX, 0, 4,
                SUM_VAL += IDX
            NEXT
            A:7 = SUM_VAL

            ; CVARSET with trailing empty value clears character string array
            ADDVOIDCHARA
            CSTR:0:0 '= "dirty"
            CVARSET CSTR, 0, 
            STR:2 '= CSTR:0:0

            ; Preventive optional-arg audit: SPLIT, ARRAYSHIFT, ARRAYSORT, HTML_TAGSPLIT, PRINT_IMG, DT_COLUMN_OPTIONS
            SPLIT "p,q,r", ",", 
            A:8 = RESULT
            STR:3 '= RESULTS:1

            ARRAYSHIFT NUMS, 1, 5, 
            ARRAYSORT NUMS, FORWARD, 
            HTML_TAGSPLIT "<b>hi</b>", 
            A:9 = RESULT
            DT_CREATE "OPT_TBL"
            DT_COLUMN_ADD "OPT_TBL", "VAL", "int64"
            DT_COLUMN_OPTIONS "OPT_TBL", "VAL", DEFAULT, 

            ; Comment-only trailing argument on optional-arg instructions must be treated as empty
            FONTSTYLE ;reset to default
            SORTCHARA ;default sort
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: CompilerOptions.Default with
            {
                ReplaceContinuationBR = " ",
                IgnoreUncalledFunction = false,
            });
        Assert.Equal(string.Empty, run.GetStr("STR", 0));
        Assert.Equal(string.Empty, run.GetStr("STR", 1));
        Assert.Equal(10L, run.GetInt("A", 0));
        Assert.Equal(0L, run.GetInt("A", 1));
        Assert.Equal(0L, run.GetInt("A", 2));
        Assert.Equal(40L, run.GetInt("A", 3));
        Assert.Equal(0L, run.GetInt("A", 4));
        Assert.Equal(9L, run.GetInt("A", 5));
        Assert.Equal(9L, run.GetInt("A", 6));
        Assert.Equal(6L, run.GetInt("A", 7));
        Assert.Equal(string.Empty, run.GetStr("STR", 2));
        Assert.Equal(3L, run.GetInt("A", 8));
        Assert.Equal("q", run.GetStr("STR", 3));
        Assert.True(run.GetInt("A", 9) >= 3L);

        // Comment-only AWAIT compiles cleanly without ERA1419
        CompilationResult awaitRes = CompilerTestHarness.CompileSingleErb("@MAIN\nAWAIT ;500\n");
        Assert.DoesNotContain(awaitRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        // Required args remain strict (FOR is FORCE_SETARG even under NO; BAR/PRINTBUTTON under ReduceArgumentOnLoad=YES)
        var strictOpts = CompilerOptions.Default with { ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES };
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nFOR LOCAL, 0, \nNEXT\n"));
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nBAR 1\n", options: strictOpts));
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nPRINTBUTTON \"btn\"\n", options: strictOpts));
    }

    [Fact]
    public void H13_PutFormInHelper_AndLabelBeforeFirstCaseInSelectCase()
    {
        string erb = """
            @APPEND_SAVE_DESC(DAY_NUM)
            #DIM DYNAMIC DAY_NUM
            PUTFORM Day {DAY_NUM} - OK
            RETURN

            @SAVEINFO
            CALL APPEND_SAVE_DESC, 15
            RETURN

            @TEST_SELECT(MODE)
            #FUNCTION
            #DIM DYNAMIC MODE
            #DIM DYNAMIC OUT_VAL
            OUT_VAL = 0
            IF MODE == 10
                GOTO PRE_CASE_LABEL
            ENDIF
            IF MODE == 20
                GOTO MID_CASE_LABEL
            ENDIF
            SELECTCASE MODE
                $PRE_CASE_LABEL
                CASE 1
                    OUT_VAL = 101
                    $MID_CASE_LABEL
                    OUT_VAL += 5
                CASE 2
                    OUT_VAL = 202
                CASEELSE
                    OUT_VAL = 303
            ENDSELECT
            RETURNF OUT_VAL

            @MAIN
            CALL SAVEINFO
            A:0 = TEST_SELECT(1)
            A:1 = TEST_SELECT(2)
            A:2 = TEST_SELECT(9)
            A:3 = TEST_SELECT(10)
            A:4 = TEST_SELECT(20)
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: CompilerOptions.Default with
            {
                ReplaceContinuationBR = " ",
                IgnoreUncalledFunction = false,
            });
        Assert.Equal("Day 15 - OK", run.Variables.SaveDataText);
        Assert.Equal(106L, run.GetInt("A", 0)); // CASE 1: 101 + 5
        Assert.Equal(202L, run.GetInt("A", 1)); // CASE 2
        Assert.Equal(303L, run.GetInt("A", 2)); // CASEELSE
        Assert.Equal(0L, run.GetInt("A", 3));   // GOTO pre-CASE label hits CASE boundary -> exits past ENDSELECT
        Assert.Equal(5L, run.GetInt("A", 4));   // GOTO mid-CASE label runs OUT_VAL += 5, hits CASE 2 -> exits past ENDSELECT
    }

    [Fact]
    public void H20_CVarSet_SupportsIntLiteralKeywordAliasAndDynamicStringKeyword()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/Cflag.csv", "10,FlagAlpha\n25,FlagBeta\n")
            .AddFile("CSV/Cflag.als", "25,AliasBeta\n")
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                ADDVOIDCHARA
                ADDVOIDCHARA
                ; Constant CSV keyword (compile-time folded)
                CVARSET CFLAG, "FlagAlpha", 42
                ; Constant .als alias (compile-time folded)
                CVARSET CFLAG, "AliasBeta", 77
                ; Dynamic string expression (runtime KeywordSubscriptExpr)
                LOCALS:0 '= "FlagAlpha"
                CVARSET CFLAG, LOCALS:0, 99, 1, 2
                ; Integer index regression check
                CVARSET CFLAG, 3, 55

                A:0 = CFLAG:0:10
                A:1 = CFLAG:1:10
                A:2 = CFLAG:0:25
                A:3 = CFLAG:1:25
                A:4 = CFLAG:0:3
                A:5 = CFLAG:1:3
                """);

        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            options: CompilerOptions.Default with { IgnoreUncalledFunction = false },
            external: external,
            gameData: gameData);

        Assert.Equal(42L, run.GetInt("A", 0));
        Assert.Equal(99L, run.GetInt("A", 1));
        Assert.Equal(77L, run.GetInt("A", 2));
        Assert.Equal(77L, run.GetInt("A", 3));
        Assert.Equal(55L, run.GetInt("A", 4));
        Assert.Equal(55L, run.GetInt("A", 5));

        // Unknown constant keyword MUST emit ERA1434 under ReduceArgumentOnLoad=YES
        var badVfs = new CompilerMemoryVfs()
            .AddFile("CSV/Cflag.csv", "10,FlagAlpha\n")
            .AddFile("ERB/MAIN.ERB", "@MAIN\nADDVOIDCHARA\nCVARSET CFLAG, \"NoSuchCflagKey\", 1\n");
        GameData badData = CsvGameDataLoader.Default.Load(badVfs, CompilerOptions.Default);
        var ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.Compile(
                badVfs,
                options: CompilerOptions.Default with
                {
                    IgnoreUncalledFunction = false,
                    ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
                },
                external: CompilerExternalContext.FromGameData(badData, ignoreCase: true)));
        Assert.Contains(ex.Diagnostics, d => d.Code == "ERA1434");
    }

    [Fact]
    public void H21_BareMethodStatements_WithAssignmentLikeTokensInArgs_AndCaseSensitivity()
    {
        string erb = """
            @BARE_USER_FN(COND_FLAG, VAL)
            #FUNCTION
            #DIM DYNAMIC COND_FLAG
            #DIM DYNAMIC VAL
            RETURNF COND_FLAG * 100 + VAL

            @MAIN
            #DIM DYNAMIC SEQ
            #DIM DYNAMIC TRIGGER_ID
            #DIM DYNAMIC ROW_ID
            #DIM DYNAMIC X
            SEQ = 10
            TRIGGER_ID = 7

            DT_CREATE "ACTION_TBL"
            DT_COLUMN_ADD "ACTION_TBL", "TRIGGER_ID", "int64"
            DT_COLUMN_ADD "ACTION_TBL", "SEQUENCE", "int64"
            DT_COLUMN_ADD "ACTION_TBL", "LABEL", "string"

            {
                DT_ROW_ADD "ACTION_TBL"
                    , "TRIGGER_ID", TRIGGER_ID
                    , "SEQUENCE", SEQ++
                    , "LABEL", "first"
            }
            ROW_ID = RESULT
            A:0 = DT_CELL_GET("ACTION_TBL", ROW_ID, "TRIGGER_ID", 1)
            A:1 = DT_CELL_GET("ACTION_TBL", ROW_ID, "SEQUENCE", 1)
            A:2 = SEQ
            STR:0 '= DT_CELL_GETS("ACTION_TBL", ROW_ID, "LABEL", 1)

            ; Bare method call with == and prefix ++ inside arguments (must NOT be misread as assignment)
            X = 5
            BARE_USER_FN X == 5, ++X
            A:3 = RESULT
            A:4 = X

            ; Dynamic FORM table name
            DT_CREATE @"DYN_TBL_{TRIGGER_ID}"
            DT_COLUMN_ADD @"DYN_TBL_{TRIGGER_ID}", "PRICE", "int64"
            DT_ROW_ADD @"DYN_TBL_{TRIGGER_ID}", "PRICE", 50
            A:5 = DT_CELL_GET(@"DYN_TBL_{TRIGGER_ID}", RESULT, "PRICE", 1)
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: CompilerOptions.Default with
            {
                ReplaceContinuationBR = " ",
                IgnoreUncalledFunction = false,
            });
        Assert.Equal(7L, run.GetInt("A", 0));
        Assert.Equal(10L, run.GetInt("A", 1));
        Assert.Equal(11L, run.GetInt("A", 2));
        Assert.Equal("first", run.GetStr("STR", 0));
        Assert.Equal(106L, run.GetInt("A", 3));
        Assert.Equal(6L, run.GetInt("A", 4));
        Assert.Equal(50L, run.GetInt("A", 5));

        // CompatiFunctionNoIgnoreCase = true enforces exact casing on bare method statements
        CompilerOptions caseSensitiveFnOpts = CompilerOptions.Default with
        {
            IgnoreCase = true,
            CompatiFunctionNoIgnoreCase = true,
            IgnoreUncalledFunction = false,
        };
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\ndt_create \"T\"\n", options: caseSensitiveFnOpts));

        ExecutedRun exactCaseRun = CompilerTestHarness.CompileAndRun(
            "@MAIN\nDT_CREATE \"T\"\nA:0 = RESULT\n",
            options: caseSensitiveFnOpts);
        Assert.Equal(1L, exactCaseRun.GetInt("A", 0));
    }
}
