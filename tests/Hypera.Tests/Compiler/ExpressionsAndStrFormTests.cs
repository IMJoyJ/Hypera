using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class ExpressionsAndStrFormTests
{
    [Fact]
    public void Expressions_RespectOperatorPrecedence_ShortCircuiting_IncDec_AndOrdinalStringComparisons()
    {
        string erb = """
            @SIDE_EFFECT()
            #FUNCTION
            B:0 += 1
            RETURNF 1

            @MAIN
            ; Precedence: * before +, << before <, & before ^ before |, && before ||
            A:0 = 2 + 3 * 4
            A:1 = (1 << 3) + 2
            A:2 = 0b1100 & 0b1010 | 0b0001
            A:3 = !0 && 0 || 1
            A:4 = 1 !& 1
            A:5 = 0 !| 0
            A:6 = 1 ^^ 1
            A:7 = 1 ^^ 0

            ; Short-circuit: false && SIDE_EFFECT() and true || SIDE_EFFECT() must NOT invoke SIDE_EFFECT()!
            A:8 = 0 && SIDE_EFFECT()
            A:9 = 1 || SIDE_EFFECT()
            A:10 = B:0

            ; Pre/Post ++ and --
            LOCAL:0 = 10
            A:11 = LOCAL:0++
            A:12 = ++LOCAL:0
            A:13 = LOCAL:0--
            A:14 = --LOCAL:0

            ; Ternary cond ? a # b
            A:15 = (A:0 > 10) ? 100 # 200

            ; Ordinal string comparison ("a" (0x61) > "Z" (0x5A)) and string * repeat / + concat
            A:16 = "a" > "Z"
            A:17 = "Alpha" == "Alpha"
            STR:0 '= "Ab" * 3 + "!"
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(14L, run.GetInt("A", 0));
        Assert.Equal(10L, run.GetInt("A", 1));
        Assert.Equal(0b1001L, run.GetInt("A", 2));
        Assert.Equal(1L, run.GetInt("A", 3));
        Assert.Equal(0L, run.GetInt("A", 4));
        Assert.Equal(1L, run.GetInt("A", 5));
        Assert.Equal(0L, run.GetInt("A", 6));
        Assert.Equal(1L, run.GetInt("A", 7));
        Assert.Equal(0L, run.GetInt("A", 8));
        Assert.Equal(1L, run.GetInt("A", 9));
        Assert.Equal(0L, run.GetInt("A", 10)); // Short-circuit verified!
        Assert.Equal(10L, run.GetInt("A", 11));
        Assert.Equal(12L, run.GetInt("A", 12));
        Assert.Equal(12L, run.GetInt("A", 13));
        Assert.Equal(10L, run.GetInt("A", 14));
        Assert.Equal(100L, run.GetInt("A", 15));
        Assert.Equal(1L, run.GetInt("A", 16));
        Assert.Equal(1L, run.GetInt("A", 17));
        Assert.Equal("AbAbAb!", run.GetStr("STR", 0));
    }

    [Fact]
    public void StrForm_LowersFormatting_Alignment_NestedConditionals_AndTripleSymbolsToStrFormOpcodes()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/Chara0.csv", "番号,0\n名前,霊夢\n呼び名,レイム\n")
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                ADDCHARA 0
                MASTER = 0
                TARGET = 0
                LOCAL:0 = 42
                LOCALS:0 '= "Hi"
                PRINTFORML [%LOCALS:0, 5, LEFT%|{LOCAL:0, 5, RIGHT}]
                PRINTFORML \@ LOCAL:0 > 40 ? Big({LOCAL:0}) # Small \@
                PRINTFORML Master=+++ Target=***
                """);

        var options = CompilerOptions.Default with { SystemIgnoreTripleSymbol = false };
        GameData gd = CsvGameDataLoader.Default.Load(vfs, options);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gd, options.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: options, external: ext, gameData: gd);

        // Verify emitted bytecode uses StrFormBegin .. StrFormBuild opcodes!
        var ops = run.Compilation.Module.Instructions.Select(i => i.Op).ToList();
        Assert.Contains(OpCode.StrFormBegin, ops);
        Assert.Contains(OpCode.StrFormAppendFormatted, ops);
        Assert.Contains(OpCode.StrFormBuild, ops);

        Assert.Equal("[Hi   |   42]", run.PrintedLines[0]);
        Assert.Equal("Big(42)", run.PrintedLines[1]);
        Assert.Equal("Master=レイム Target=霊夢", run.PrintedLines[2]);
    }

    [Fact]
    public void BuiltinMethods_UserFunctionOverloading_OptionalArgs_AndAutoTostrSwitches()
    {
        string erb = """
            @ABS(X)
            #FUNCTION
            RETURNF X + 1000

            @GREET(WHO = "Guest", MSG)
            #FUNCTIONS
            #DIMS DYNAMIC WHO
            #DIMS DYNAMIC MSG
            RETURNF WHO + ":" + MSG

            @MAIN
            B:0 = -5
            ; User @ABS overrides built-in ABS when AllowFunctionOverloading == true!
            A:0 = ABS(B:0)
            A:1 = MAX(10, 25, 7)
            C:0 = 10
            C:1 = 20
            C:2 = 30
            A:2 = SUMARRAY(C, 0, 3)
            ; Optional argument 1 omitted -> uses "Guest"; argument 2 passes int 99 -> auto-converted via CompatiFuncArgAutoConvert!
            STR:0 '= GREET(, 99)
            """;

        ExecutedRun overloadedRun = CompilerTestHarness.CompileAndRun(
            erb,
            options: CompilerOptions.Default with
            {
                AllowFunctionOverloading = true,
                CompatiFuncArgOptional = true,
                CompatiFuncArgAutoConvert = true,
            });

        Assert.Equal(995L, overloadedRun.GetInt("A", 0));
        Assert.Equal(25L, overloadedRun.GetInt("A", 1));
        Assert.Equal(60L, overloadedRun.GetInt("A", 2));
        Assert.Equal("Guest:99", overloadedRun.GetStr("STR", 0));

        // When AllowFunctionOverloading == false, declaring @ABS is a compile error!
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                erb,
                options: CompilerOptions.Default with { AllowFunctionOverloading = false }));

        // When CompatiFuncArgAutoConvert == false, passing int 99 to string param MSG is a compile error under strict load!
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                erb,
                options: CompilerOptions.Default with
                {
                    CompatiFuncArgAutoConvert = false,
                    ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
                }));
    }

    [Fact]
    public void MethodSafety_ForbidsInputWaitAndPrintwInsideSharpFunction()
    {
        string badInputInFunc = """
            @ILLEGAL_FUNC()
            #FUNCTION
            INPUT
            RETURNF 1

            @MAIN
            A:0 = ILLEGAL_FUNC()
            """;

        var ex1 = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(badInputInFunc));
        Assert.Contains(ex1.Diagnostics, d => d.Code == "ERA1540" && d.Span.StartLine == 3);

        string badPrintwInFuncs = """
            @ILLEGAL_STR_FUNC()
            #FUNCTIONS
            PRINTW Cannot wait here
            RETURNF "nope"

            @MAIN
            STR:0 '= ILLEGAL_STR_FUNC()
            """;

        var ex2 = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(badPrintwInFuncs));
        Assert.Contains(ex2.Diagnostics, d => d.Code == "ERA1540" && d.Span.StartLine == 3);
    }

    [Fact]
    public void NestedColonSubscripts_ValidExpressions_CompileAndEvaluateCorrectly()
    {
        string erb = """
            @MAIN
            #DIM IDX_A, 5
            #DIM IDX_B, 5
            #DIM VALUES, 10
            ADDCHARA 0
            ADDCHARA 0
            IDX_A:0 = 2
            IDX_A:1 = 4
            IDX_B:2 = 7
            VALUES:2 = 200
            VALUES:4 = 400
            VALUES:7 = 777
            STR:2 '= "Two"
            STR:4 '= "Four"
            ABL:1:4 = 55
            LOCAL:0 = 1
            LOCAL:1 = 0
            FLAG:0 = 1

            ; X:(Y:Z)
            A:0 = VALUES:(IDX_A:0)
            ; X:A:(Y:Z)
            A:1 = ABL:LOCAL:(IDX_A:1)
            ; X:(Y:(Z:W)) three-level nesting
            A:2 = VALUES:(IDX_B:(IDX_A:0))
            ; Ternary inside subscript X:(cond ? B:0 # C:0)
            A:3 = VALUES:(FLAG:0 ? IDX_A:1 # IDX_A:0)
            FLAG:0 = 0
            A:4 = VALUES:(FLAG:0 ? IDX_A:1 # IDX_A:0)
            ; Nested subscript in first dimension X:(Y:Z):W
            ABL:(LOCAL:0):2 = 88
            A:5 = ABL:(LOCAL:0):2
            ; Assignment LHS with nested colon subscript
            ABL:1:(IDX_A:0) = 99
            A:6 = ABL:1:2
            ; Function call with colon args inside subscript
            A:7 = VALUES:MAX(IDX_A:0, IDX_A:1)

            ; SELECTCASE X:(LOCAL:1)
            SELECTCASE IDX_A:(LOCAL:1)
                CASE 2
                    A:8 = 123
                CASEELSE
                    A:8 = -1
            ENDSELECT

            ; PRINTBUTTON with nested colon subscript
            PRINTBUTTON " " + STR:(IDX_A:1), LOCAL:0
            PRINTL
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(200L, run.GetInt("A", 0));
        Assert.Equal(55L, run.GetInt("A", 1));
        Assert.Equal(777L, run.GetInt("A", 2));
        Assert.Equal(400L, run.GetInt("A", 3));
        Assert.Equal(200L, run.GetInt("A", 4));
        Assert.Equal(88L, run.GetInt("A", 5));
        Assert.Equal(99L, run.GetInt("A", 6));
        Assert.Equal(400L, run.GetInt("A", 7));
        Assert.Equal(123L, run.GetInt("A", 8));
        Assert.Equal([" Four"], run.PrintedLines);
    }

    [Fact]
    public void NestedColonSubscripts_UnknownInnerVariable_RecoversWithoutCascadingErrors()
    {
        string erb = """
            @MAIN
            PRINTBUTTON " " + STR:(MISSING_A:LOCAL), LOCAL
            A:0 = ABL:0:(MISSING_B:LOCAL)
            ABL:0:(MISSING_C:LOCAL) = 1
            SELECTCASE MISSING_D:(LOCAL:1)
                CASE 0
                    A:1 = 1
            ENDSELECT
            """;

        var ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                erb,
                options: CompilerOptions.Default with { ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES }));

        // Only the 4 genuine ERA1426 unknown-identifier diagnostics should fire — zero cascading ERA1418/1428/1430/1554/1561/1574/1741!
        var codes = ex.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).ToList();
        Assert.Equal(["ERA1426", "ERA1426", "ERA1426", "ERA1426"], codes);
    }

    [Fact]
    public void BareCharacterVariables_RespectSystemNoTarget_AndPreserveByRefSemantics()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/Chara0.csv", "番号,10\n名前,First\n")
            .AddFile("CSV/Chara1.csv", "番号,99\n名前,Second\n")
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                ADDCHARA 10
                ADDCHARA 99
                TARGET = 1
                TALENT:0:0 = 0
                TALENT:1:0 = 1
                TEQUIP:0:0 = 5
                TEQUIP:1:0 = 12

                IF NO == 99
                    A:0 = 1
                ENDIF
                SIF TALENT
                    A:1 = 1
                A:2 = TEQUIP
                A:3 = NO + 1
                STR:0 '= NAME
                PRINTFORML %NAME%|{NO}

                ; ByRef / CharaVar operations must still treat bare chara variables as full-array references
                A:4 = FINDCHARA(NO, 99)
                A:5 = FINDCHARA(TALENT, 1)
                CVARSET TEQUIP, 0
                A:6 = TEQUIP:0:0 + TEQUIP:1:0
                """);

        var options = CompilerOptions.Default with { SystemNoTarget = false };
        GameData gd = CsvGameDataLoader.Default.Load(vfs, options);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gd, options.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: options, external: ext, gameData: gd);
        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(1L, run.GetInt("A", 1));
        Assert.Equal(12L, run.GetInt("A", 2));
        Assert.Equal(100L, run.GetInt("A", 3));
        Assert.Equal("Second", run.GetStr("STR", 0));
        Assert.Equal(["Second|99"], run.PrintedLines);
        Assert.Equal(1L, run.GetInt("A", 4));
        Assert.Equal(1L, run.GetInt("A", 5));
        Assert.Equal(0L, run.GetInt("A", 6));

        // When SystemNoTarget is enabled, bare character variables in scalar positions MUST be rejected under strict load
        var noTargetOpts = CompilerOptions.Default with
        {
            SystemNoTarget = true,
            ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
        };
        var exEq = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nIF NO == 99\nENDIF", options: noTargetOpts));
        Assert.Contains(exEq.Diagnostics, d => d.Code == "ERA1450");

        var exSif = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nSIF TALENT\n\tA:0 = 1", options: noTargetOpts));
        Assert.Contains(exSif.Diagnostics, d => d.Code == "ERA1450");

        var exFormCurly = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nPRINTFORML {NO}", options: noTargetOpts));
        Assert.Equal(["ERA1450"], exFormCurly.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code));

        var exFormPercent = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nPRINTFORML %NAME%", options: noTargetOpts));
        Assert.Equal(["ERA1450"], exFormPercent.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code));

        var exOneSub = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nA:0 = TALENT:1", options: noTargetOpts));
        Assert.Contains(exOneSub.Diagnostics, d => d.Code == "ERA1429");

        // Explicit subscripts and ByRef array calls remain valid even with SystemNoTarget = true
        ExecutedRun explicitRun = CompilerTestHarness.CompileAndRun("""
            @MAIN
            ADDCHARA 0
            NO:0 = 7
            TALENT:0:0 = 3
            A:0 = NO:0 + TALENT:0:0
            A:1 = FINDCHARA(TALENT, 3)
            """, options: noTargetOpts);
        Assert.Equal(10L, explicitRun.GetInt("A", 0));
        Assert.Equal(0L, explicitRun.GetInt("A", 1));
    }

    [Fact]
    public void StrForm_StrictPlaceholderTyping_CascadeSuppression_AndCommutativeStringRepetition()
    {
        string erb = """
            @MAIN
            LOCAL:0 = 3
            LOCAL:1 = 42
            LOCALS:0 '= "Hi"

            ; Commutative Int * Str and Str * Int string repetition (both standalone and inside FORM)
            PRINTFORML %" " + LOCAL:0 * UNICODE(0x258B)%
            PRINTFORML [%3 * "ab"%|%"cd" * 2%]
            PRINTFORML [{LOCAL:1, 5, LEFT}|%LOCALS:0, 4, RIGHT%]
            STR:0 '= 4 * "Ab"
            STR:1 '= "Cd" * 2
            STR:2 '= 0 * "Z"
            STR:3 '= (-2) * "Z"
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(" \u258B\u258B\u258B", run.PrintedLines[0]);
        Assert.Equal("[ababab|cdcd]", run.PrintedLines[1]);
        Assert.Equal("[42   |  Hi]", run.PrintedLines[2]);
        Assert.Equal("AbAbAbAb", run.GetStr("STR", 0));
        Assert.Equal("CdCd", run.GetStr("STR", 1));
        Assert.Equal(string.Empty, run.GetStr("STR", 2));
        Assert.Equal(string.Empty, run.GetStr("STR", 3));

        // Upstream StrForm strictly rejects {strExpr} (ERA1303) and %intExpr% (ERA1304) under strict load
        var strictOpts = CompilerOptions.Default with
        {
            ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
            FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY,
        };
        var exCurlyStr = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nPRINTFORML {\"123\"}", options: strictOpts));
        Assert.Contains(exCurlyStr.Diagnostics, d => d.Code == "ERA1303");

        var exPercentInt = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nPRINTFORML %LOCAL:0%", options: strictOpts));
        Assert.Contains(exPercentInt.Diagnostics, d => d.Code == "ERA1304");

        // Unknown function/variable inside %...% must NOT emit a redundant secondary ERA1304 cascade
        var exCascade = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("""
                @MAIN
                PRINTFORML %UNKNOWN_METHOD()%
                PRINTFORML %UNKNOWN_VAR:0%
                """, options: strictOpts));
        Assert.DoesNotContain(exCascade.Diagnostics, d => d.Code == "ERA1304");
        Assert.Contains(exCascade.Diagnostics, d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning);
        var cascadeErrCodes = exCascade.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).ToList();
        Assert.Equal(["ERA1426"], cascadeErrCodes);
    }

    [Fact]
    public void BuiltinLookup_FollowsUpstreamICFunction_IgnoreCaseAndCompatiFunctionNoIgnoreCase()
    {
        // Default (IgnoreCase = true, CompatiFunctionNoIgnoreCase = false): mixed-case builtins, instructions, and user functions resolve
        string erb = """
            @MY_HELPER(X)
            #FUNCTION
            RETURNF X * 2

            @MAIN
            A:0 = LiMIT(15, 0, 10)
            A:1 = limit(-5, 0, 10)
            A:2 = my_helper(7)
            STR:0 '= tostr(42)
            printl ok
            """;

        ExecutedRun defaultRun = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(10L, defaultRun.GetInt("A", 0));
        Assert.Equal(0L, defaultRun.GetInt("A", 1));
        Assert.Equal(14L, defaultRun.GetInt("A", 2));
        Assert.Equal("42", defaultRun.GetStr("STR", 0));
        Assert.Equal(["ok"], defaultRun.PrintedLines);

        // Upstream ICFunction = IgnoreCase && !CompatiFunctionNoIgnoreCase:
        // When CompatiFunctionNoIgnoreCase = true, BOTH user functions and built-in expression methods are case-sensitive,
        // while variables remain case-insensitive (ICVariable = IgnoreCase = true).
        var compatiFuncNoIgnore = CompilerOptions.Default with
        {
            IgnoreCase = true,
            CompatiFunctionNoIgnoreCase = true,
            IgnoreUncalledFunction = false,
        };

        ExecutedRun exactFuncMixedVarRun = CompilerTestHarness.CompileAndRun("""
            @MY_HELPER(X)
            #FUNCTION
            RETURNF X * 2

            @MAIN
            local:0 = 7
            a:0 = LIMIT(15, 0, 10)
            a:1 = MY_HELPER(local:0)
            str:0 '= TOSTR(42)
            """, options: compatiFuncNoIgnore);
        Assert.Equal(10L, exactFuncMixedVarRun.GetInt("A", 0));
        Assert.Equal(14L, exactFuncMixedVarRun.GetInt("A", 1));
        Assert.Equal("42", exactFuncMixedVarRun.GetStr("STR", 0));

        var compatiFuncNoIgnoreDisplay = compatiFuncNoIgnore with { FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY };
        CompilationResult mixedBuiltinRes = CompilerTestHarness.CompileSingleErb(
            "@MAIN\nA:0 = LiMIT(15, 0, 10)",
            options: compatiFuncNoIgnoreDisplay);
        Assert.Contains(mixedBuiltinRes.Diagnostics, d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Throws<KeyNotFoundException>(() =>
            CompilerTestHarness.CompileAndRun("@MAIN\nA:0 = LiMIT(15, 0, 10)", options: compatiFuncNoIgnore));

        string mixedUserErb = """
            @MY_HELPER(X)
            #FUNCTION
            RETURNF X * 2
            @MAIN
            A:0 = my_helper(7)
            """;
        CompilationResult mixedUserRes = CompilerTestHarness.CompileSingleErb(mixedUserErb, options: compatiFuncNoIgnoreDisplay);
        Assert.Contains(mixedUserRes.Diagnostics, d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Throws<KeyNotFoundException>(() =>
            CompilerTestHarness.CompileAndRun(mixedUserErb, options: compatiFuncNoIgnore));

        // IgnoreCase = false: mixed-case built-in method MUST NOT resolve (emits ERA1436 warning and faults at runtime), exact uppercase succeeds
        var caseSensitiveOpts = CompilerOptions.Default with
        {
            IgnoreCase = false,
            IgnoreUncalledFunction = false,
            FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY,
        };
        CompilationResult caseSensitiveRes = CompilerTestHarness.CompileSingleErb("@MAIN\nA:0 = LiMIT(5, 0, 10)", options: caseSensitiveOpts);
        Assert.Contains(caseSensitiveRes.Diagnostics, d => d.Code == "ERA1436" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Throws<KeyNotFoundException>(() =>
            CompilerTestHarness.CompileAndRun("@MAIN\nA:0 = LiMIT(5, 0, 10)", options: caseSensitiveOpts));

        ExecutedRun exactCaseRun = CompilerTestHarness.CompileAndRun("@MAIN\nA:0 = LIMIT(15, 0, 10)", options: caseSensitiveOpts);
        Assert.Equal(10L, exactCaseRun.GetInt("A", 0));

        // Direct catalog lookup verification
        Assert.True(BuiltinMethodCatalog.TryGet("LiMIT", ignoreCase: true, out _));
        Assert.False(BuiltinMethodCatalog.TryGet("LiMIT", ignoreCase: false, out _));
        Assert.True(BuiltinMethodCatalog.TryGet("LIMIT", ignoreCase: false, out _));
        Assert.True(BuiltinInstructionCatalog.TryGet("printl", ignoreCase: true, allowScopedVarInstructions: false, out _));
        Assert.False(BuiltinInstructionCatalog.TryGet("printl", ignoreCase: false, allowScopedVarInstructions: false, out _));
    }

    [Fact]
    public void GraphicsSetPen_AcceptsTwoOrThreeArguments_AndUpdatesPenWidth()
    {
        string erb = """
            @MAIN
            GCREATE 1, 64, 64
            ; 2-argument call (default penWidth = 1)
            A:0 = GSETPEN(1, 0xFF112233)
            A:1 = GGETPEN(1)
            A:2 = GGETPENWIDTH(1)
            ; 3-argument expression call
            A:3 = GSETPEN(1, 0xFF445566, 3)
            A:4 = GGETPEN(1)
            A:5 = GGETPENWIDTH(1)
            ; 3-argument statement-form call (including penWidth = 0)
            GSETPEN 1, 0xFF778899, 5
            A:6 = GGETPEN(1)
            A:7 = GGETPENWIDTH(1)
            GSETPEN 1, 0xFF000000, 0
            A:8 = GGETPENWIDTH(1)
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(0xFF112233L, run.GetInt("A", 1));
        Assert.Equal(1L, run.GetInt("A", 2));
        Assert.Equal(1L, run.GetInt("A", 3));
        Assert.Equal(0xFF445566L, run.GetInt("A", 4));
        Assert.Equal(3L, run.GetInt("A", 5));
        Assert.Equal(0xFF778899L, run.GetInt("A", 6));
        Assert.Equal(5L, run.GetInt("A", 7));
        Assert.Equal(0L, run.GetInt("A", 8));

        // 1 argument and 4 arguments MUST still fail ERA1444 under ReduceArgumentOnLoad=YES
        var strictOpts = CompilerOptions.Default with { ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES };
        var exTooFew = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nA:0 = GSETPEN(1)", options: strictOpts));
        Assert.Contains(exTooFew.Diagnostics, d => d.Code == "ERA1444");

        var exTooMany = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nA:0 = GSETPEN(1, 0, 1, 2)", options: strictOpts));
        Assert.Contains(exTooMany.Diagnostics, d => d.Code == "ERA1444");
    }
}
