using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class ErhConstantFoldingAndRefTests
{
    // =========================================================================
    // H-19: #DIM REF Empty Dimension Slot Counting & Binding Validation
    // =========================================================================

    [Fact]
    public void RefDimEmptySlots_2DVariants_MatchExplicitZerosAndMutateCallerArray()
    {
        string erb = """
            @SET_EMPTY_SPACED(ARR)
            #DIM REF ARR, ,
            ARR:0:0 = 11
            ARR:2:1 = 12
            RETURN

            @SET_EMPTY_COMPACT(ARR)
            #DIM REF ARR,,
            ARR:1:0 = 21
            ARR:3:2 = 22
            RETURN

            @SET_EXPLICIT_ZEROS(ARR)
            #DIM REF ARR, 0, 0
            ARR:4:1 = 31
            RETURN

            @SET_MIXED_A(ARR)
            #DIM REF ARR, 0,
            ARR:5:2 = 41
            RETURN

            @SET_MIXED_B(ARR)
            #DIM REF ARR, , 0
            ARR:6:0 = 51
            RETURN

            @MAIN
            #DIM MYARR, 10, 3
            CALL SET_EMPTY_SPACED(MYARR)
            CALL SET_EMPTY_COMPACT(MYARR)
            CALL SET_EXPLICIT_ZEROS(MYARR)
            CALL SET_MIXED_A(MYARR)
            CALL SET_MIXED_B(MYARR)
            A:0 = MYARR:0:0
            A:1 = MYARR:2:1
            A:2 = MYARR:1:0
            A:3 = MYARR:3:2
            A:4 = MYARR:4:1
            A:5 = MYARR:5:2
            A:6 = MYARR:6:0
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(11L, run.GetInt("A", 0));
        Assert.Equal(12L, run.GetInt("A", 1));
        Assert.Equal(21L, run.GetInt("A", 2));
        Assert.Equal(22L, run.GetInt("A", 3));
        Assert.Equal(31L, run.GetInt("A", 4));
        Assert.Equal(41L, run.GetInt("A", 5));
        Assert.Equal(51L, run.GetInt("A", 6));
    }

    [Fact]
    public void RefDimEmptySlots_1DAnd3DAndStringRef_CountCommaSlotsAccurately()
    {
        string erh = """
            #DIM CONST ZERO_DIM = 0
            """;

        string erb = """
            @SET_1D_BARE(ARR)
            #DIM REF ARR
            ARR:0 = 101
            RETURN

            @SET_1D_TRAILING_COMMA(ARR)
            #DIM REF ARR,
            ARR:1 = 102
            RETURN

            @SET_1D_CONST_ZERO(ARR)
            #DIM REF ARR, ZERO_DIM
            ARR:2 = 103
            RETURN

            @SET_3D_EMPTY(CUBE)
            #DIM REF CUBE, , ,
            CUBE:1:2:1 = 303
            RETURN

            @SET_2D_STR(GRID)
            #DIMS REF GRID, ,
            GRID:1:2 '= "ok-2d"
            RETURN

            @SUM_1D_METHOD(ARR)
            #FUNCTION
            #DIM REF ARR,
            RETURNF ARR:0 + ARR:1 + ARR:2

            @READ_2D_METHOD(MAT)
            #FUNCTION
            #DIM REF MAT,,
            RETURNF MAT:1:1

            @MAIN
            #DIM ONE_D, 4
            #DIM TWO_D, 3, 3
            #DIM THREE_D, 2, 3, 2
            #DIMS STR_GRID, 2, 3
            TWO_D:1:1 = 77
            CALL SET_1D_BARE(ONE_D)
            CALL SET_1D_TRAILING_COMMA(ONE_D)
            CALL SET_1D_CONST_ZERO(ONE_D)
            CALL SET_3D_EMPTY(THREE_D)
            CALL SET_2D_STR(STR_GRID)
            A:0 = SUM_1D_METHOD(ONE_D)
            A:1 = READ_2D_METHOD(TWO_D)
            A:2 = THREE_D:1:2:1
            STR:0 '= STR_GRID:1:2
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);
        Assert.Equal(306L, run.GetInt("A", 0));
        Assert.Equal(77L, run.GetInt("A", 1));
        Assert.Equal(303L, run.GetInt("A", 2));
        Assert.Equal("ok-2d", run.GetStr("STR", 0));
    }

    [Fact]
    public void RefDim_Rejects4DAndNonZeroCount_AndValidatesBindingRank()
    {
        string tooManyDims = """
            @BAD(ARR)
            #DIM REF ARR, , , ,
            RETURN
            """;
        CompilationResult res4d = CompilerTestHarness.CompileSingleErb(tooManyDims, throwOnError: false);
        Assert.Contains(res4d.Diagnostics, d => d.Code == "ERA1526");

        string nonZeroDim = """
            @BAD(ARR)
            #DIM REF ARR, 5
            RETURN
            """;
        CompilationResult resNz = CompilerTestHarness.CompileSingleErb(nonZeroDim, throwOnError: false);
        Assert.Contains(resNz.Diagnostics, d => d.Code == "ERA1512");

        string rankMismatch = """
            @NEEDS_2D_CALL(ARR)
            #DIM REF ARR, ,
            ARR:0:0 = 1
            RETURN

            @NEEDS_2D_FN(ARR)
            #FUNCTION
            #DIM REF ARR, ,
            RETURNF ARR:0:0

            @MAIN
            #DIM ONLY_1D, 5
            CALL NEEDS_2D_CALL(ONLY_1D)
            A:0 = NEEDS_2D_FN(ONLY_1D)
            """;
        CompilationResult resMismatch = CompilerTestHarness.CompileSingleErb(rankMismatch, throwOnError: false);
        Assert.Equal(2, resMismatch.Diagnostics.Count(d => d.Code == "ERA1440"));
    }

    // =========================================================================
    // H-8: #DIM(S) Compile-Time Constant Folding
    // =========================================================================

    [Fact]
    public void ConstInitializers_FoldGameBaseFormStrings_ConfigValues_AndStringMathBuiltins()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/GameBase.csv", """
                コード,98765
                バージョン,1050
                タイトル,SampleTitle
                作者,StudioDev
                製作年,2026
                追加情報,DemoInfo
                """)
            .AddFile("CSV/_Replace.csv", """
                DRAWLINE文字,=-
                お金の単位,G
                単位の位置,NO
                """)
            .AddFile("emuera.config", """
                フォントサイズ:22
                フォント名:Consolas
                表示するセーブデータ数:30
                文字色:0x112233
                """)
            .AddFile("ERH/CONSTS.ERH", """
                #DIM CONST MAX_NAME_LEN = STRLENS("あいうABC") + 1
                #DIM CONST UNI_LEN = STRLENSU("あいうABC")
                #DIM CONST COL_MIX = 0x44000000 + COLOR_FROMNAME("dimgray")
                #DIM CONST RGB_PACKED = COLOR_FROMRGB(0x12, 0x34, 0x56)
                #DIM CONST LINE_STR_LEN = STRLENS(GETLINESTR("="))
                #DIM CONST DRAW_UNIT_LEN = STRLENS(DRAWLINESTR)
                #DIM CONST MATH_COMBO = MAX(ABS(-7), POWER(2, 4), LIMIT(99, 0, 12)) + SQRT(25) + GETBIT(0b1010, 3) + TOINT("42")
                #DIMS CONST HALF_TEXT = TOHALF("ＡＢＣ１２３")
                #DIMS CONST FULL_TEXT = TOFULL("ABC")
                #DIMS CONST SUB_TEXT = SUBSTRING("あいうえお", 2, 4)
                #DIMS CONST MONEY_TEXT = MONEYSTR(500)
                """)
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                #DIMS CONST STARTUP_TEXT = TOUPPER(@"%GAMEBASE_AUTHOR% presents")
                #DIMS CONST VERSION_TAG = @"%GAMEBASE_TITLE% v{GAMEBASE_VERSION}"
                #DIM CONST FONT_SIZE = GETCONFIG("フォントサイズ")
                #DIMS CONST FONT_NAME = GETCONFIGS("フォント名")
                #DIM CONST DEF_COLOR = GETDEFCOLOR()
                #DIM CONST SAVE_SLOTS = SAVENOS()
                #DIM CONST CODE_SUM = GAMEBASE_GAMECODE + GAMEBASE_VERSION
                STR:0 '= STARTUP_TEXT
                STR:1 '= VERSION_TAG
                STR:2 '= FONT_NAME
                STR:3 '= HALF_TEXT
                STR:4 '= FULL_TEXT
                STR:5 '= SUB_TEXT
                STR:6 '= MONEY_TEXT
                A:0 = FONT_SIZE
                A:1 = DEF_COLOR
                A:2 = SAVE_SLOTS
                A:3 = MAX_NAME_LEN
                A:4 = UNI_LEN
                A:5 = COL_MIX
                A:6 = RGB_PACKED
                A:7 = DRAW_UNIT_LEN
                A:8 = MATH_COMBO
                A:9 = CODE_SUM
                A:10 = LINE_STR_LEN
                """);

        CompilerOptions opts = CompilerOptions.Default with { IgnoreUncalledFunction = false };
        GameData gd = CsvGameDataLoader.Default.Load(vfs, opts);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gd, opts.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: opts, external: ext, gameData: gd);

        Assert.Equal("STUDIODEV PRESENTS", run.GetStr("STR", 0));
        Assert.Equal("SampleTitle v1050", run.GetStr("STR", 1));
        Assert.Equal("Consolas", run.GetStr("STR", 2));
        Assert.Equal("ABC123", run.GetStr("STR", 3));
        Assert.Equal("ＡＢＣ", run.GetStr("STR", 4));
        Assert.Equal("いう", run.GetStr("STR", 5));
        Assert.Equal("500G", run.GetStr("STR", 6));

        Assert.Equal(22L, run.GetInt("A", 0));
        Assert.Equal(0x112233L, run.GetInt("A", 1));
        Assert.Equal(30L, run.GetInt("A", 2));
        Assert.Equal(10L, run.GetInt("A", 3)); // 3*2 + 3 + 1
        Assert.Equal(6L, run.GetInt("A", 4));
        Assert.Equal(0x44696969L, run.GetInt("A", 5));
        Assert.Equal(0x123456L, run.GetInt("A", 6));
        Assert.Equal(2L, run.GetInt("A", 7)); // STRLENS("=-")
        Assert.Equal(64L, run.GetInt("A", 8)); // 16 + 5 + 1 + 42
        Assert.Equal(99815L, run.GetInt("A", 9)); // 98765 + 1050
        Assert.True(run.GetInt("A", 10) > 0);
    }

    [Fact]
    public void DimInitializers_FoldGetNumAndGetNumB_IncludingContinuationBlocksAndDynamicReinit()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/Abl.csv", """
                12,Desire
                50,Martial
                52,Strategy
                53,Politics
                """)
            .AddFile("CSV/Talent.csv", """
                10,Devoted
                """)
            .AddFile("ERB/MAIN.ERB", """
                @INIT_DYNAMIC_CHECK
                #DIM DYNAMIC DYN_NUMS, 4 = GETNUM(ABL, "Martial"), GETNUM(ABL, "Politics")
                A:5 = DYN_NUMS:0
                DYN_NUMS:0 = 999
                RETURN

                @MAIN
                {
                #DIM HEAD_NUM, 10 =
                    GETNUM(ABL, "Martial"),
                    GETNUM(ABL, "Strategy"),
                    GETNUM(ABL, "Politics"),
                    GETNUM(ABL, "Desire"),
                }
                #DIM CONST TRAIT_ID = GETNUM(TALENT, "Devoted")
                #DIM CONST BY_NAME = GETNUMB("ABL", "Strategy")
                #DIM CONST UNKNOWN_ID = GETNUM(ABL, "NoSuchEntry")
                A:0 = HEAD_NUM:0
                A:1 = HEAD_NUM:1
                A:2 = HEAD_NUM:3
                A:3 = TRAIT_ID
                A:4 = BY_NAME
                A:6 = UNKNOWN_ID
                CALL INIT_DYNAMIC_CHECK
                CALL INIT_DYNAMIC_CHECK
                """);

        CompilerOptions opts = ConfigLoader.Default.Load(vfs).CompilerOptions with { IgnoreUncalledFunction = false };
        GameData gd = CsvGameDataLoader.Default.Load(vfs, opts);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gd, opts.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: opts, external: ext, gameData: gd);

        Assert.Equal(50L, run.GetInt("A", 0));
        Assert.Equal(52L, run.GetInt("A", 1));
        Assert.Equal(12L, run.GetInt("A", 2));
        Assert.Equal(10L, run.GetInt("A", 3));
        Assert.Equal(52L, run.GetInt("A", 4));
        Assert.Equal(50L, run.GetInt("A", 5)); // Reset on second call because DYNAMIC
        Assert.Equal(-1L, run.GetInt("A", 6));
    }

    [Fact]
    public void DimDimensions_AndLocalSize_FoldConstantExpressions()
    {
        string erh = """
            #DIM CONST ROWS = STRLENS("あいう") / 2
            #DIM GRID, ROWS + 1, MAX(2, 4)
            """;

        string erb = """
            @MAIN
            #LOCALSIZE STRLENS("abcd") * 5
            GRID:3:3 = 42
            LOCAL:19 = 88
            A:0 = VARSIZE("GRID", 0)
            A:1 = VARSIZE("GRID", 1)
            A:2 = GRID:3:3
            A:3 = LOCAL:19
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);
        Assert.Equal(4L, run.GetInt("A", 0));
        Assert.Equal(4L, run.GetInt("A", 1));
        Assert.Equal(42L, run.GetInt("A", 2));
        Assert.Equal(88L, run.GetInt("A", 3));
    }

    [Fact]
    public void NonConstantInitializer_EmitsERA1521WithDetail_AndPreservesPlaceholderWithoutCascades()
    {
        string erh = """
            #DIM CONST BAD_GLOBAL = RAND(10)
            """;

        string erb = """
            @MAIN
            #DIMS CONST BAD_STR = GETFONT()
            #DIM CONST BAD_INT = RAND(5)
            PRINTFORML %BAD_STR%
            A:0 = BAD_INT + BAD_GLOBAL
            A:1 = STRLENS(BAD_STR)
            """;

        CompilationResult res = CompilerTestHarness.CompileSingleErb(
            erb,
            erhSource: erh,
            options: CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: false);

        var errors = res.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Equal(3, errors.Count);
        Assert.All(errors, d => Assert.Equal("ERA1521", d.Code));
        Assert.Contains(errors, d => d.Message.Contains("GETFONT", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, d => d.Message.Contains("RAND", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(res.Diagnostics, d => d.Code is "ERA1426" or "ERA1444" or "ERA1410");
    }

    // =========================================================================
    // H-10: Function Default Parameters Referencing #DIM CONST & Arity Accounting
    // =========================================================================

    [Fact]
    public void FunctionDefaultParameters_AcceptConstSymbolsAndFoldableExpressions_WithCorrectArity()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("emuera.config", "フォントサイズ:20\n文字色:0xC0C0C0\n")
            .AddFile("ERH/COLOR.ERH", """
                #DIM CONST COLOR_DARK_GRAY = 0x303030
                #DIM CONST PALETTE = 0x111111, 0x222222
                #DIMS CONST DEFAULT_TAG = TOUPPER("default")
                """)
            .AddFile("ERB/MAIN.ERB", """
                @DRAW_LINE_COLOR(ARG:0, PICK_COLOR = COLOR_DARK_GRAY)
                #DIM PICK_COLOR = GETDEFCOLOR()
                A:(ARG:0) = PICK_COLOR
                RETURN

                @COMPUTE_WITH_DEFAULTS(X, Y = PALETTE:1, Z = GETCONFIG("フォントサイズ") * 2, TAG = DEFAULT_TAG)
                #FUNCTION
                #DIM X
                #DIM Y
                #DIM Z
                #DIMS TAG
                STR:0 '= TAG
                RETURNF X + Y + Z

                @LITERAL_DEFAULTS(ARG:0 = 100, ARGS:0 = "hello")
                A:4 = ARG:0
                STR:1 '= ARGS:0
                RETURN

                @MAIN
                CALL DRAW_LINE_COLOR(0)
                CALL DRAW_LINE_COLOR(1, GETDEFCOLOR())
                CALL DRAW_LINE_COLOR(2, 0xABCDEF)
                A:3 = COMPUTE_WITH_DEFAULTS(5)
                CALL LITERAL_DEFAULTS()
                A:5 = COMPUTE_WITH_DEFAULTS(5, 10, 20, "custom")
                STR:2 '= STR:0
                """);

        CompilerOptions opts = CompilerOptions.Default with { IgnoreUncalledFunction = false };
        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: opts);

        Assert.Equal(0x303030L, run.GetInt("A", 0));
        Assert.Equal(0xC0C0C0L, run.GetInt("A", 1));
        Assert.Equal(0xABCDEFL, run.GetInt("A", 2));
        Assert.Equal(5L + 0x222222L + 40L, run.GetInt("A", 3));
        Assert.Equal(100L, run.GetInt("A", 4));
        Assert.Equal(35L, run.GetInt("A", 5));
        Assert.Equal("hello", run.GetStr("STR", 1));
        Assert.Equal("custom", run.GetStr("STR", 2));
    }

    [Fact]
    public void FunctionDefaultParameters_RejectMutableVariable_WithoutCorruptingParameterArity()
    {
        string erh = """
            #DIM MUTABLE_GLOBAL = 123
            """;

        string erb = """
            @WITH_BAD_DEFAULT(X, Y = MUTABLE_GLOBAL)
            #DIM X
            #DIM Y
            A:0 = X + Y
            RETURN

            @MAIN
            CALL WITH_BAD_DEFAULT(1, 2)
            """;

        CompilationResult resValidCall = CompilerTestHarness.CompileSingleErb(
            erb,
            erhSource: erh,
            options: CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: false);

        var errors = resValidCall.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Single(errors);
        Assert.Equal("ERA1536", errors[0].Code);
        Assert.Contains("MUTABLE_GLOBAL", errors[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain(resValidCall.Diagnostics, d => d.Code is "ERA1621" or "ERA1410");

        string tooManyCall = erb.Replace("CALL WITH_BAD_DEFAULT(1, 2)", "CALL WITH_BAD_DEFAULT(1, 2, 3)");
        CompilationResult resTooMany = CompilerTestHarness.CompileSingleErb(
            tooManyCall,
            erhSource: erh,
            options: CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: false);
        Assert.Contains(resTooMany.Diagnostics, d => d.Code == "ERA1621");
    }
}
