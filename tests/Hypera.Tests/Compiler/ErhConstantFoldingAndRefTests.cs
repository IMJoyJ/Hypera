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
                #DIM CONST DRAW_LINE_LEN = STRLENS(DRAWLINESTR)
                #DIMS CONST DRAW_UNIT_RAW = GETCONFIGS("DRAWLINE文字")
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
                STR:7 '= DRAW_UNIT_RAW
                A:0 = FONT_SIZE
                A:1 = DEF_COLOR
                A:2 = SAVE_SLOTS
                A:3 = MAX_NAME_LEN
                A:4 = UNI_LEN
                A:5 = COL_MIX
                A:6 = RGB_PACKED
                A:7 = DRAW_LINE_LEN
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
        Assert.Equal("=-", run.GetStr("STR", 7)); // GETCONFIGS("DRAWLINE文字") keeps raw unit pattern

        Assert.Equal(22L, run.GetInt("A", 0));
        Assert.Equal(0x112233L, run.GetInt("A", 1));
        Assert.Equal(30L, run.GetInt("A", 2));
        Assert.Equal(10L, run.GetInt("A", 3)); // 3*2 + 3 + 1
        Assert.Equal(6L, run.GetInt("A", 4));
        Assert.Equal(0x44696969L, run.GetInt("A", 5));
        Assert.Equal(0x123456L, run.GetInt("A", 6));
        Assert.Equal(68L, run.GetInt("A", 7)); // WindowX(760)/(22/2)=69 cols -> 34 repeats of "=-" = 68
        Assert.Equal(64L, run.GetInt("A", 8)); // 16 + 5 + 1 + 42
        Assert.Equal(99815L, run.GetInt("A", 9)); // 98765 + 1050
        Assert.True(run.GetInt("A", 10) > 0);
    }

    [Fact]
    public void ConstInitializers_DrawLineStr_FoldsFullLineWidth_AndSizesDerivedDimArrays()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("emuera.config", """
                ウィンドウ幅:800
                フォントサイズ:20
                """)
            .AddFile("CSV/_Replace.csv", """
                DRAWLINE文字,-
                """)
            .AddFile("ERH/LAYOUT.ERH", """
                #DIM CONST FULL_WIDTH = STRLENS(DRAWLINESTR)
                #DIM CONST HALF_WIDTH = STRLENS(DRAWLINESTR) / 2
                #DIM CONST BOARD_HEIGHT = 4
                #DIM CONST BOARD_CELLS = HALF_WIDTH * BOARD_HEIGHT
                #DIMS BOARD_SIGN, BOARD_CELLS
                #DIMS CONST RAW_DRAW_UNIT = GETCONFIGS("DRAWLINE文字")
                """)
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                BOARD_SIGN:0 '= "OK"
                A:0 = HALF_WIDTH
                A:1 = VARSIZE("BOARD_SIGN")
                A:2 = FULL_WIDTH
                STR:0 '= BOARD_SIGN:0
                STR:1 '= RAW_DRAW_UNIT
                """);

        CompilerOptions opts = ConfigLoader.Default.Load(vfs).CompilerOptions with { IgnoreUncalledFunction = false };
        GameData gd = CsvGameDataLoader.Default.Load(vfs, opts);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gd, opts.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: opts, external: ext, gameData: gd);

        // WindowX(800) / (FontSize(20) / 2) = 80 cols; unit "-" (width 1) repeated 80 times -> HALF_WIDTH = 40.
        Assert.Equal(40L, run.GetInt("A", 0));
        Assert.Equal(160L, run.GetInt("A", 1));
        Assert.Equal(80L, run.GetInt("A", 2));
        Assert.Equal("OK", run.GetStr("STR", 0));
        Assert.Equal("-", run.GetStr("STR", 1));
    }

    [Fact]
    public void ConstInitializers_DebugLocationBuiltins_AlignWithDebugAndNonDebugAndErh()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("ERH/HEADER.ERH", """
                #DIMS CONST ERH_FILE = __FILE__
                #DIMS CONST ERH_FUNC = __FUNCTION__
                #DIM CONST ERH_LINE = __LINE__
                """)
            .AddFile("ERB/SUB/MAIN.ERB", """
                @MAIN
                #DIMS CONST ERB_FILE = __FILE__
                #DIMS CONST ERB_FUNC = __FUNCTION__
                #DIM CONST ERB_LINE = __LINE__
                STR:0 '= ERH_FILE
                STR:1 '= ERH_FUNC
                A:0 = ERH_LINE
                STR:2 '= ERB_FILE
                STR:3 '= ERB_FUNC
                A:1 = ERB_LINE
                """);

        CompilerOptions opts = CompilerOptions.Default with
        {
            IgnoreUncalledFunction = false,
            SearchSubdirectory = true,
        };

        // Non-debug mode: __FILE__="", __FUNCTION__="", __LINE__=0 everywhere (including .ERH), zero errors.
        ExecutedRun nonDebugRun = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            options: opts,
            external: new CompilerExternalContext { IsDebugMode = false });

        Assert.Equal(string.Empty, nonDebugRun.GetStr("STR", 0));
        Assert.Equal(string.Empty, nonDebugRun.GetStr("STR", 1));
        Assert.Equal(0L, nonDebugRun.GetInt("A", 0));
        Assert.Equal(string.Empty, nonDebugRun.GetStr("STR", 2));
        Assert.Equal(string.Empty, nonDebugRun.GetStr("STR", 3));
        Assert.Equal(0L, nonDebugRun.GetInt("A", 1));

        // Debug mode: filename, activeFunction?.Name ?? "", lineNo > 0 ? lineNo : -1L (never failing in .ERH).
        ExecutedRun debugRun = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            options: opts,
            external: new CompilerExternalContext { IsDebugMode = true });

        Assert.Equal("HEADER.ERH", debugRun.GetStr("STR", 0));
        Assert.Equal(string.Empty, debugRun.GetStr("STR", 1));
        Assert.Equal(3L, debugRun.GetInt("A", 0));
        Assert.Equal("MAIN.ERB", debugRun.GetStr("STR", 2));
        Assert.Equal("MAIN", debugRun.GetStr("STR", 3));
        Assert.Equal(4L, debugRun.GetInt("A", 1));

        // Direct folder check: DebugMode with lineNo == 0 returns -1L (matching upstream Debug__LINE__Token).
        var debugSymbols = new SymbolTable(opts, new CompilerExternalContext { IsDebugMode = true });
        var folder = new CompileTimeConstantFolder(debugSymbols);
        Assert.True(debugSymbols.TryResolveVariable("__LINE__", explicitSubFunctionName: null, activeFunction: null, out ResolvedVariable? lineVar));
        Assert.True(folder.TryFoldInt(
            new VariableAccessExpr(lineVar!, [], IsBareArrayReference: false, Span: default),
            out long fallbackLine,
            out _,
            out _,
            activeFunction: null,
            filePath: null,
            lineNo: 0));
        Assert.Equal(-1L, fallbackLine);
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

    // =========================================================================
    // Non-CONST FunctionDynamic Private #DIM/#DIMS Runtime Initializers
    // =========================================================================

    [Fact]
    public void DynamicPrivateDim_RuntimeInitializers_ReEvaluatePerCall_IsolateRecursion_AndSkipOnRestart()
    {
        string erb = """
            @CALC_DYN(ARG:0, ARGS:0)
            #DIM DYNAMIC SCALAR_VAL = ARG:0 * 10 + FLAG:0
            #DIM DYNAMIC CHAINED = SCALAR_VAL + 5
            #DIM DYNAMIC MIX_ARR, 4 = 100, ARG:0 + 1, 300, FLAG:0 * 2
            #DIMS DYNAMIC LABEL_STR = @"%ARGS:0%:{ARG:0}"
            A:0 = SCALAR_VAL
            A:1 = CHAINED
            A:2 = MIX_ARR:0
            A:3 = MIX_ARR:1
            A:4 = MIX_ARR:2
            A:5 = MIX_ARR:3
            STR:0 '= LABEL_STR
            ; Mutate dynamic slots to verify subsequent calls re-initialize cleanly
            SCALAR_VAL = -999
            MIX_ARR:1 = -888
            LABEL_STR '= "MUTATED"
            RETURN

            @REC_DYN(DEPTH)
            #FUNCTION
            #DIM DYNAMIC DEPTH
            #DIM DYNAMIC SNAP = DEPTH * 10
            IF DEPTH > 1
                LOCAL:0 = REC_DYN(DEPTH - 1)
                RETURNF SNAP + LOCAL:0
            ENDIF
            RETURNF SNAP

            @RESTART_DYN(ARG:0)
            #DIM DYNAMIC COUNT_VAL = ARG:0
            IF FLAG:5 == 0
                FLAG:5 = 1
                COUNT_VAL += 50
                RESTART
            ENDIF
            A:8 = COUNT_VAL
            RETURN

            @MAIN
            FLAG:0 = 7
            CALL CALC_DYN(3, "First")
            A:10 = A:0
            A:11 = A:1
            A:12 = A:3
            STR:1 '= STR:0

            FLAG:0 = 20
            CALL CALC_DYN(5, "Second")
            A:6 = REC_DYN(3)
            CALL RESTART_DYN(9)
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);

        // First call: ARG:0=3, FLAG:0=7
        Assert.Equal(37L, run.GetInt("A", 10));
        Assert.Equal(42L, run.GetInt("A", 11));
        Assert.Equal(4L, run.GetInt("A", 12));
        Assert.Equal("First:3", run.GetStr("STR", 1));

        // Second call: ARG:0=5, FLAG:0=20 (re-evaluated fresh, no leaked mutation)
        Assert.Equal(70L, run.GetInt("A", 0));
        Assert.Equal(75L, run.GetInt("A", 1));
        Assert.Equal(100L, run.GetInt("A", 2));
        Assert.Equal(6L, run.GetInt("A", 3));
        Assert.Equal(300L, run.GetInt("A", 4));
        Assert.Equal(40L, run.GetInt("A", 5));
        Assert.Equal("Second:5", run.GetStr("STR", 0));

        // Recursive frames preserve their own SNAP (30 + 20 + 10 = 60)
        Assert.Equal(60L, run.GetInt("A", 6));

        // RESTART jumps after prologue initializers (9 + 50 = 59, not reset back to 9)
        Assert.Equal(59L, run.GetInt("A", 8));
    }

    [Fact]
    public void FoldableGetNumDim_ProducesZeroPrologueStores_WhileConstStaticAndTypeMismatchesStillFail()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/Abl.csv", """
                10,Focus
                25,Resolve
                """)
            .AddFile("ERB/MAIN.ERB", """
                @STATIC_FOLDED_ONLY
                #DIM ABILITY_IDS = GETNUM(ABL, "Focus"), GETNUM(ABL, "Resolve")
                RETURN ABILITY_IDS:0 + ABILITY_IDS:1

                @DYNAMIC_FOLDED_ONLY
                #DIM DYNAMIC DYN_IDS = GETNUM(ABL, "Focus"), GETNUM(ABL, "Resolve")
                RETURN DYN_IDS:0 + DYN_IDS:1

                @MAIN
                CALL STATIC_FOLDED_ONLY
                A:0 = RESULT
                CALL DYNAMIC_FOLDED_ONLY
                A:1 = RESULT
                """);

        CompilerOptions opts = ConfigLoader.Default.Load(vfs).CompilerOptions with { IgnoreUncalledFunction = false };
        GameData gd = CsvGameDataLoader.Default.Load(vfs, opts);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gd, opts.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: opts, external: ext, gameData: gd);
        CompilationResult compiled = run.Compilation;

        // Static #DIM with foldable GETNUM must emit ZERO frame-local stores and ZERO GETNUM runtime calls.
        Hypera.Bytecode.FunctionDescriptor staticFn = compiled.Module.Functions.Single(f => f.Name == "STATIC_FOLDED_ONLY");
        var staticInsns = compiled.Module.Instructions.AsSpan(staticFn.EntryPc, staticFn.InstructionCount).ToArray();
        Assert.DoesNotContain(staticInsns, insn => insn.Op is Hypera.Bytecode.OpCode.StoreStaticInt1D or Hypera.Bytecode.OpCode.StoreStaticInt);
        Assert.DoesNotContain(staticInsns, insn => insn.Op == Hypera.Bytecode.OpCode.BuiltinCallInt);

        // Dynamic #DIM with foldable GETNUM folds to integer literals with ZERO GETNUM runtime calls.
        Hypera.Bytecode.FunctionDescriptor dynFn = compiled.Module.Functions.Single(f => f.Name == "DYNAMIC_FOLDED_ONLY");
        var dynInsns = compiled.Module.Instructions.AsSpan(dynFn.EntryPc, dynFn.InstructionCount).ToArray();
        Assert.DoesNotContain(dynInsns, insn => insn.Op == Hypera.Bytecode.OpCode.BuiltinCallInt);

        Assert.Equal(35L, run.GetInt("A", 0));
        Assert.Equal(35L, run.GetInt("A", 1));

        // CONST, static private, global, and mismatched dynamic types must still emit ERA1521.
        string badErh = "#DIM GLOBAL_NON_CONST = RAND(10)\n";
        string badErb = """
            @BAD_INITS(ARG:0, ARGS:0)
            #DIM CONST BAD_CONST = RAND(5)
            #DIM BAD_STATIC = FLAG:0
            #DIM DYNAMIC BAD_INT_FROM_LIT = "not_int"
            #DIM DYNAMIC BAD_INT_FROM_STR = ARGS:0
            #DIMS DYNAMIC BAD_STR_FROM_INT = ARG:0
            RETURN
            """;

        CompilationResult badRes = CompilerTestHarness.CompileSingleErb(
            badErb,
            erhSource: badErh,
            options: CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: false);

        var errors = badRes.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Equal(6, errors.Count);
        Assert.All(errors, d => Assert.Equal("ERA1521", d.Code));
    }
}
