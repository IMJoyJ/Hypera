using System.Globalization;
using System.Reflection;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Runtime;

/// <summary>
/// End-to-end verification suite for <see cref="CompilerOptions.SkiaRealNumericProfile"/>:
/// standard-profile isolation and zero overhead, IEEE-754 double arithmetic and promotion,
/// profile-gated math/trig methods, compile-time folding, verified 2-arg <c>EXISTVAR(cell, flag)</c>,
/// formatting/dynamic access without raw bit leakage, and <c>T_FLOAT*</c> save round-trips.
/// </summary>
public sealed class SkiaRealNumericProfileTests
{
    private static readonly CompilerOptions StandardOptions = CompilerOptions.Default with
    {
        IgnoreUncalledFunction = false,
        ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
        SkiaRealNumericProfile = false,
    };

    private static readonly CompilerOptions SkiaOptions = CompilerOptions.Default with
    {
        IgnoreUncalledFunction = false,
        ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
        SkiaRealNumericProfile = true,
    };

    private static (EmueraEngine Engine, VariableStore Vars, CompilationResult Compiled) CompileAndRun(
        CompilerMemoryVfs vfs,
        CompilerOptions options,
        bool attachDynamicCompiler = true,
        string entryFunctionName = "MAIN")
    {
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, options);
        var ext = CompilerExternalContext.FromGameData(gameData, options.IgnoreCase);
        CompilationResult res = CompilerTestHarness.Compile(vfs, options, ext, throwOnError: true);

        var engine = new EmueraEngine(res.Module, vfs, RuntimeOptions.Default);
        var vars = (VariableStore)engine.Variables!;
        engine.ApplyGameData(gameData);
        res.ApplyStaticInitializers(vars);
        if (attachDynamicCompiler)
        {
            new RuntimeDynamicCompiler(res.Module, res.Symbols).AttachTo(engine);
        }

        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals(entryFunctionName, StringComparison.OrdinalIgnoreCase)));
        EngineStepStatus step = engine.Step(500_000);
        Assert.Null(engine.FaultException);
        Assert.Equal(EngineStepStatus.Completed, step);
        return (engine, vars, res);
    }

    private static long GetInt(VariableStore vars, string name, params long[] indices)
    {
        Assert.True(vars.TryResolveSlot(name, out int slotId), $"Variable '{name}' not found.");
        return vars.GetInt(slotId, indices);
    }

    private static double GetReal(VariableStore vars, string name, params long[] indices) =>
        BitConverter.Int64BitsToDouble(GetInt(vars, name, indices));

    private static string GetStr(VariableStore vars, string name, params long[] indices)
    {
        Assert.True(vars.TryResolveSlot(name, out int slotId), $"Variable '{name}' not found.");
        return vars.GetStr(slotId, indices);
    }

    // =========================================================================
    // 1. Standard Profile Isolation & Zero Overhead
    // =========================================================================

    [Fact]
    public void StandardProfile_RejectsRealLiteralsDimfPowerRealAndToIntNumeric()
    {
        string[] failingSnippets =
        [
            """
            @MAIN
            A:0 = 3.14
            """,
            """
            @MAIN
            A:0 = POWER(1.4, 2)
            """,
            """
            @MAIN
            A:0 = TOINT(1)
            """,
            """
            @MAIN
            #DIMF DYNAMIC X = 1
            """,
            """
            @MAIN
            LOCALF:0 = 1
            """,
            """
            @MAIN
            RESULTF:0 = 1
            """,
        ];

        foreach (string erb in failingSnippets)
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("ERB/MAIN.ERB", erb);
            CompilationResult res = CompilerTestHarness.Compile(vfs, StandardOptions, throwOnError: false);
            Assert.True(res.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error), $"Expected compile error in standard profile for:\n{erb}");
        }
    }

    [Fact]
    public void StandardProfile_UserDefinedSinCosTan_CompileAndRunWithoutCollision()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            A:0 = SIN(30)
            A:1 = COS(60)
            A:2 = TAN(45)
            A:3 = TOINT("42")
            A:4 = POWER(2, 5)

            @SIN(ARG)
            #FUNCTION
            RETURNF ARG * 100

            @COS(ARG)
            #FUNCTION
            RETURNF ARG + 1000

            @TAN(ARG)
            #FUNCTION
            RETURNF ARG * 2 + 1
            """);

        var (engine, vars, _) = CompileAndRun(vfs, StandardOptions);
        using (engine)
        {
            Assert.Equal(3000L, GetInt(vars, "A", 0));
            Assert.Equal(1060L, GetInt(vars, "A", 1));
            Assert.Equal(91L, GetInt(vars, "A", 2));
            Assert.Equal(42L, GetInt(vars, "A", 3));
            Assert.Equal(32L, GetInt(vars, "A", 4));
        }
    }

    [Fact]
    public void StandardProfile_ZeroCallFrameOverhead_AndIdenticalIntegerBytecode()
    {
        // Iron rule: CallFrame must have zero double/double[] fields or properties.
        BindingFlags allMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (FieldInfo f in typeof(CallFrame).GetFields(allMembers))
        {
            Assert.NotEqual(typeof(double), f.FieldType);
            Assert.NotEqual(typeof(double[]), f.FieldType);
        }

        foreach (PropertyInfo p in typeof(CallFrame).GetProperties(allMembers))
        {
            Assert.NotEqual(typeof(double), p.PropertyType);
            Assert.NotEqual(typeof(double[]), p.PropertyType);
        }

        // Standard catalogs remain untouched.
        Assert.Equal(289, BuiltinMethodCatalog.All.Length);
        Assert.Equal(168, BuiltinVariableCatalog.All.Length);

        // Pure integer ERB emits identical instruction streams under standard profile with zero *Real opcodes.
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            #DIM DYNAMIC X = 7
            #DIM DYNAMIC Y = 2
            A:0 = X + Y * 3
            A:1 = X / Y
            A:2 = POWER(Y, 4)
            """);

        CompilationResult stdRes = CompilerTestHarness.Compile(vfs, StandardOptions, throwOnError: true);
        CompilationResult skiaRes = CompilerTestHarness.Compile(vfs, SkiaOptions, throwOnError: true);

        Assert.DoesNotContain(stdRes.Module.Instructions, insn => (ushort)insn.Op >= (ushort)OpCode.IntToReal);
        Assert.Equal(stdRes.Module.Instructions.Length, skiaRes.Module.Instructions.Length);
        for (int i = 0; i < stdRes.Module.Instructions.Length; i++)
        {
            Assert.Equal(stdRes.Module.Instructions[i].Op, skiaRes.Module.Instructions[i].Op);
        }
    }

    // =========================================================================
    // 2. Skia Profile Variables, Declarations, Parameters, Promotion & Folding
    // =========================================================================

    [Fact]
    public void SkiaProfile_DimfLocalfResultfArgfFloatParamAndRef_ExecuteAccurately()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/HEADER.ERH", """
            #DIMF GLOBAL_R, 4
            #DIMF CONST CONST_HALF = 0.5
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            #DIMF DYNAMIC VAL = 1.25
            #DIMF DYNAMIC ARR, 3
            GLOBAL_R:0 = 2.5
            GLOBAL_R:1 = GLOBAL_R:0 * CONST_HALF
            LOCALF:0 = 0.01 * 50
            LOCALF:0 += 1.25
            ARR:0 = 1.5
            ARR:1 = 2.5
            CALL MUTATE_REF, ARR
            GLOBAL_R:2 = ARR:0
            GLOBAL_R:3 = SCALE_PAIR(3.0, 2)
            CALLF REAL_METHOD, 4.5
            A:0 = TOINT(VAL * 4)
            A:1 = TOINT(LOCALF:0 * 100)
            A:2 = TOINT(RESULTF:0 * 10)
            CALL DYNAMIC_REINIT_TEST
            CALL DYNAMIC_REINIT_TEST

            @MUTATE_REF(REF_ARR)
            #DIMF REF REF_ARR
            REF_ARR:0 *= 2.0
            REF_ARR:0 += 0.75

            @SCALE_PAIR(FLOAT X = 1.5, Y = 2)
            #FUNCTIONF
            RETURNF X * Y + 0.25

            @REAL_METHOD(ARGF)
            #FUNCTIONF
            RETURNF ARGF:0 * 2.0

            @DYNAMIC_REINIT_TEST
            #DIMF DYNAMIC FRESH = 1.5
            FRESH += 2.0
            B:0 += TOINT(FRESH * 10)
            """);

        var (engine, vars, res) = CompileAndRun(vfs, SkiaOptions);
        using (engine)
        {
            Assert.Equal(2.5, GetReal(vars, "GLOBAL_R", 0), precision: 12);
            Assert.Equal(1.25, GetReal(vars, "GLOBAL_R", 1), precision: 12);
            Assert.Equal(3.75, GetReal(vars, "GLOBAL_R", 2), precision: 12);
            Assert.Equal(6.25, GetReal(vars, "GLOBAL_R", 3), precision: 12);
            Assert.Equal(5L, GetInt(vars, "A", 0));
            Assert.Equal(175L, GetInt(vars, "A", 1));
            Assert.Equal(90L, GetInt(vars, "A", 2));
            // DYNAMIC_REINIT_TEST called twice: each call starts at FRESH = 1.5 -> 3.5 -> +35 => 70 total.
            Assert.Equal(70L, GetInt(vars, "B", 0));

            // Verify bytecode round-trip preserves SkiaRealNumericProfile bit & Real slot descriptors.
            byte[] heb = BytecodeSerializer.Serialize(res.Module);
            BytecodeModule reloaded = BytecodeSerializer.Deserialize(heb);
            Assert.True(reloaded.CompilerOptions.SkiaRealNumericProfile);
            Assert.Contains(reloaded.StaticVariables, v => v.Name.Equals("GLOBAL_R", StringComparison.OrdinalIgnoreCase) && v.ValueKind == VariableValueKind.Real);
        }
    }

    [Fact]
    public void SkiaProfile_PromotionTruncationCompoundAssignControlFlowAndConstantFolding()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/HEADER.ERH", """
            #DIMF OUT_R, 16
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            #DIM DYNAMIC IVAL = 10
            #DIMF DYNAMIC RVAL = 1.5

            ; Int/Int stays integer division; mixed Int/Real promotes to double
            A:0 = 7 / 2
            OUT_R:0 = 7 / 2.0
            OUT_R:1 = 7.0 / 2

            ; Truncation toward zero (TOINT and Real -> Int assignment)
            A:1 = TOINT(1.9)
            A:2 = TOINT(-1.9)
            A:3 = TOINT(42)
            A:4 = TOINT("123")
            A:5 = 2.95
            A:6 = -2.95

            ; Mixed compound assignment on Int and Real
            IVAL *= 1.5
            A:7 = IVAL
            RVAL *= 2
            RVAL += 0.25
            TIMES RVAL, 2.0
            OUT_R:2 = RVAL

            ; Unary negation, logical not, inc/dec
            OUT_R:3 = -RVAL
            A:8 = !0.5
            A:9 = !0.0
            RVAL++
            OUT_R:4 = RVAL
            --RVAL
            OUT_R:5 = RVAL

            ; Truthiness of fractional non-zero double in IF, SIF, ternary, and StrForm \@
            IF 0.5
                A:10 = 1
            ELSE
                A:10 = 0
            ENDIF
            SIF 0.25
                A:11 = 1
            A:12 = (0.1 ? 77 # 88)
            STR:0 '= @"\@ 0.25 ? TRUTHY # FALSY \@"

            ; SELECTCASE on Real
            SELECTCASE OUT_R:0
                CASE IS < 3.0
                    A:13 = 1
                CASE 3.0 TO 4.0
                    A:13 = 2
                CASEELSE
                    A:13 = 3
            ENDSELECT

            ; Compile-time folded Real expression
            OUT_R:6 = 2.0 + 3 * 0.5
            OUT_R:7 = POWER(1.4, 2)
            """);

        var (engine, vars, res) = CompileAndRun(vfs, SkiaOptions);
        using (engine)
        {
            Assert.Equal(3L, GetInt(vars, "A", 0));
            Assert.Equal(3.5, GetReal(vars, "OUT_R", 0), precision: 12);
            Assert.Equal(3.5, GetReal(vars, "OUT_R", 1), precision: 12);

            Assert.Equal(1L, GetInt(vars, "A", 1));
            Assert.Equal(-1L, GetInt(vars, "A", 2));
            Assert.Equal(42L, GetInt(vars, "A", 3));
            Assert.Equal(123L, GetInt(vars, "A", 4));
            Assert.Equal(2L, GetInt(vars, "A", 5));
            Assert.Equal(-2L, GetInt(vars, "A", 6));

            Assert.Equal(15L, GetInt(vars, "A", 7));
            Assert.Equal(6.5, GetReal(vars, "OUT_R", 2), precision: 12);
            Assert.Equal(-6.5, GetReal(vars, "OUT_R", 3), precision: 12);
            Assert.Equal(0L, GetInt(vars, "A", 8));
            Assert.Equal(1L, GetInt(vars, "A", 9));
            Assert.Equal(7.5, GetReal(vars, "OUT_R", 4), precision: 12);
            Assert.Equal(6.5, GetReal(vars, "OUT_R", 5), precision: 12);

            Assert.Equal(1L, GetInt(vars, "A", 10));
            Assert.Equal(1L, GetInt(vars, "A", 11));
            Assert.Equal(77L, GetInt(vars, "A", 12));
            Assert.Equal("TRUTHY", GetStr(vars, "STR", 0));
            Assert.Equal(2L, GetInt(vars, "A", 13));

            Assert.Equal(3.5, GetReal(vars, "OUT_R", 6), precision: 12);
            Assert.Equal(1.96, GetReal(vars, "OUT_R", 7), precision: 12);

            // Constant-folded POWER(1.4, 2) should NOT emit runtime PowerReal opcode.
            Assert.DoesNotContain(res.Module.Instructions, insn => insn.Op == OpCode.PowerReal);
        }
    }

    // =========================================================================
    // 3. Math, Radian Trig, Sorting & Formatting
    // =========================================================================

    [Fact]
    public void SkiaProfile_MathTrigPowerAndRealSorting_WorkAtRuntimeAndCompileTime()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/HEADER.ERH", """
            #DIMF OUT_M, 20
            #DIMF SORT_ARR, 5
            #DIMF CHARADATA CH_SCORE
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            #DIMF DYNAMIC BASE_V = 1.4
            #DIM DYNAMIC EXP_V = 2
            #DIMF DYNAMIC HALF_PI = 1.5707963267948966

            ; Runtime POWER(Real, Int) vs POWER(Int, Int)
            OUT_M:0 = POWER(BASE_V, EXP_V)
            A:0 = POWER(2, 3)

            ; ROUND / FLOOR / CEIL (runtime & folded)
            OUT_M:1 = ROUND(BASE_V + 1.2)
            OUT_M:2 = FLOOR(BASE_V + 1.5)
            OUT_M:3 = CEIL(BASE_V + 0.7)
            A:1 = TOINT(ROUND(100 * 0.95))
            OUT_M:4 = FLOOR(-2.1)
            OUT_M:5 = CEIL(-2.9)

            ; Radian trig
            OUT_M:6 = SIN(HALF_PI)
            OUT_M:7 = COS(HALF_PI)
            OUT_M:8 = TAN(0.0)
            OUT_M:9 = ASIN(1.0)
            OUT_M:10 = ACOS(0.0)
            OUT_M:11 = ATAN(1.0)

            ; Real overloads for ABS / MIN / MAX / LIMIT / SQRT / LOG / LOG10 / EXPONENT
            OUT_M:12 = ABS(-BASE_V)
            OUT_M:13 = MIN(1.5, -0.5, BASE_V)
            OUT_M:14 = MAX(1.5, 2.75, BASE_V)
            OUT_M:15 = LIMIT(3.5, 0.0, 2.5)
            OUT_M:16 = SQRT(2.25)
            OUT_M:17 = LOG10(100.0)

            ; ARRAYSORT on Real array (including negatives — verifies double comparison, not signed Int64 bits)
            SORT_ARR:0 = 1.5
            SORT_ARR:1 = -2.5
            SORT_ARR:2 = 0.0
            SORT_ARR:3 = -0.5
            SORT_ARR:4 = 0.25
            ARRAYSORT SORT_ARR, FORWARD, 0, 5

            ; SORTCHARA on Real CHARADATA (chara 0 is MASTER so characters 1..3 are sorted)
            ADDVOIDCHARA
            ADDVOIDCHARA
            ADDVOIDCHARA
            ADDVOIDCHARA
            CH_SCORE:0:0 = 99.0
            CH_SCORE:1:0 = 2.5
            CH_SCORE:2:0 = -3.25
            CH_SCORE:3:0 = -0.5
            NO:0 = 0
            NO:1 = 10
            NO:2 = 20
            NO:3 = 30
            SORTCHARA CH_SCORE:0:0, FORWARD
            A:2 = NO:1
            A:3 = NO:2
            A:4 = NO:3
            """);

        var (engine, vars, _) = CompileAndRun(vfs, SkiaOptions);
        using (engine)
        {
            Assert.Equal(1.96, GetReal(vars, "OUT_M", 0), precision: 12);
            Assert.Equal(8L, GetInt(vars, "A", 0));
            Assert.Equal(3.0, GetReal(vars, "OUT_M", 1), precision: 12);
            Assert.Equal(2.0, GetReal(vars, "OUT_M", 2), precision: 12);
            Assert.Equal(3.0, GetReal(vars, "OUT_M", 3), precision: 12);
            Assert.Equal(95L, GetInt(vars, "A", 1));
            Assert.Equal(-3.0, GetReal(vars, "OUT_M", 4), precision: 12);
            Assert.Equal(-2.0, GetReal(vars, "OUT_M", 5), precision: 12);

            Assert.Equal(1.0, GetReal(vars, "OUT_M", 6), precision: 12);
            Assert.Equal(0.0, GetReal(vars, "OUT_M", 7), precision: 12);
            Assert.Equal(0.0, GetReal(vars, "OUT_M", 8), precision: 12);
            Assert.Equal(Math.PI / 2.0, GetReal(vars, "OUT_M", 9), precision: 12);
            Assert.Equal(Math.PI / 2.0, GetReal(vars, "OUT_M", 10), precision: 12);
            Assert.Equal(Math.PI / 4.0, GetReal(vars, "OUT_M", 11), precision: 12);

            Assert.Equal(1.4, GetReal(vars, "OUT_M", 12), precision: 12);
            Assert.Equal(-0.5, GetReal(vars, "OUT_M", 13), precision: 12);
            Assert.Equal(2.75, GetReal(vars, "OUT_M", 14), precision: 12);
            Assert.Equal(2.5, GetReal(vars, "OUT_M", 15), precision: 12);
            Assert.Equal(1.5, GetReal(vars, "OUT_M", 16), precision: 12);
            Assert.Equal(2.0, GetReal(vars, "OUT_M", 17), precision: 12);

            Assert.Equal(-2.5, GetReal(vars, "SORT_ARR", 0), precision: 12);
            Assert.Equal(-0.5, GetReal(vars, "SORT_ARR", 1), precision: 12);
            Assert.Equal(0.0, GetReal(vars, "SORT_ARR", 2), precision: 12);
            Assert.Equal(0.25, GetReal(vars, "SORT_ARR", 3), precision: 12);
            Assert.Equal(1.5, GetReal(vars, "SORT_ARR", 4), precision: 12);

            Assert.Equal(20L, GetInt(vars, "A", 2));
            Assert.Equal(30L, GetInt(vars, "A", 3));
            Assert.Equal(10L, GetInt(vars, "A", 4));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkiaProfile_FormattingStrFormPrintVStrJoinGetMethAndGetSetVar_NeverLeakRawInt64Bits(bool attachDynamicCompiler)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/HEADER.ERH", """
            #DIMF REAL_VAL
            #DIMF REAL_ARR, 3
            #DIM INT_VAL
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            REAL_VAL = 3.75
            REAL_ARR:0 = 1.5
            REAL_ARR:1 = -2.25
            REAL_ARR:2 = 0.0
            STR:0 '= TOSTR(REAL_VAL)
            STR:1 '= TOSTR(3.14159, "F2")
            STR:2 '= @"V={REAL_VAL}|P=%REAL_VAL%|W={REAL_VAL,6,LEFT}!"
            STR:3 '= STRFORM("DYN={REAL_VAL}|PCT=%REAL_VAL%|PAD={REAL_VAL,6,LEFT}!")
            STR:6 '= TOSTR(REAL_VAL, )
            STR:7 '= STRJOIN(REAL_ARR, "|", 0, 3)
            PRINTVL REAL_VAL

            ; GETVAR and GETMETH(#FUNCTIONF) truncate Real toward zero (never leak IEEE-754 bits)
            A:0 = GETVAR("REAL_VAL")
            A:2 = GETMETH("GET_REAL_POS", 0)
            A:3 = GETMETH("GET_REAL_NEG", 0)

            ; SETVAR converts Real/Int safely
            CALLF SETVAR("REAL_VAL", 2.5)
            STR:4 '= TOSTR(REAL_VAL)
            CALLF SETVAR("REAL_VAL", 4)
            STR:5 '= TOSTR(REAL_VAL)
            CALLF SETVAR("INT_VAL", 9.8)
            A:1 = INT_VAL

            @GET_REAL_POS
            #FUNCTIONF
            RETURNF 7.85

            @GET_REAL_NEG
            #FUNCTIONF
            RETURNF -4.9
            """);

        var (engine, vars, _) = CompileAndRun(vfs, SkiaOptions, attachDynamicCompiler: attachDynamicCompiler);
        using (engine)
        {
            Assert.Equal("3.75", GetStr(vars, "STR", 0));
            Assert.Equal("3.14", GetStr(vars, "STR", 1));
            Assert.Equal("V=3.75|P=3.75|W=3.75  !", GetStr(vars, "STR", 2));
            Assert.Equal("DYN=3.75|PCT=3.75|PAD=3.75  !", GetStr(vars, "STR", 3));
            Assert.Equal("2.5", GetStr(vars, "STR", 4));
            Assert.Equal("4", GetStr(vars, "STR", 5));
            Assert.Equal("3.75", GetStr(vars, "STR", 6));
            Assert.Equal("1.5|-2.25|0", GetStr(vars, "STR", 7));
            Assert.Equal(3L, GetInt(vars, "A", 0));
            Assert.Equal(9L, GetInt(vars, "A", 1));
            Assert.Equal(7L, GetInt(vars, "A", 2));
            Assert.Equal(-4L, GetInt(vars, "A", 3));

            string consoleText = engine.ConsoleBuffer.GetDisplayLineTopIndexed(0);
            Assert.Contains("3.75", consoleText, StringComparison.Ordinal);
            Assert.DoesNotContain(BitConverter.DoubleToInt64Bits(3.75).ToString(CultureInfo.InvariantCulture), consoleText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SkiaProfile_ConstantRealDivisionOrModuloByZero_ReportsERA1449()
    {
        string[] divZeroSnippets =
        [
            """
            @MAIN
            #DIMF DYNAMIC X = 1.0 / 0.0
            """,
            """
            @MAIN
            #DIMF DYNAMIC X = 1.0 % 0.0
            """,
            """
            @MAIN
            #DIMF CONST BAD_DIV = 2.5 / 0
            """,
        ];

        foreach (string erb in divZeroSnippets)
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("ERB/MAIN.ERB", erb);
            CompilationResult res = CompilerTestHarness.Compile(vfs, SkiaOptions, throwOnError: false);
            Assert.Contains(res.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "ERA1449");
        }
    }

    // =========================================================================
    // 4. Verified 2-Arg EXISTVAR(varCellExpr, flag)
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkiaProfile_ExistVar2Arg_ValidatesConcreteCellExistenceAndBounds(bool attachDynamicCompiler)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("CSV/Cflag.csv", """
            10,STAT_A
            """);
        vfs.AddFile("CSV/Item.csv", """
            5,POTION_A,100
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            ; 1-arg semantics: bare variable name exists (1), subscripted cell string returns 0
            A:0 = EXISTVAR("CFLAG")
            A:1 = EXISTVAR("CFLAG:0:0")
            A:2 = EXISTVAR("NON_EXISTENT")

            ; 2-arg with flag=0 matches 1-arg
            A:3 = EXISTVAR("CFLAG", 0)
            A:4 = EXISTVAR("CFLAG:0:0", 0)

            ; 2-arg with flag=1 BEFORE any character exists -> CFLAG:0:0 is out of bounds (0)
            A:5 = EXISTVAR("CFLAG:0:0", 1)

            ; Add one character (CHARANUM=1, TARGET=0)
            ADDVOIDCHARA
            TARGET = 0
            A:6 = EXISTVAR("CFLAG:0:0", 1)
            A:7 = EXISTVAR("CFLAG:1:0", 1)
            A:8 = EXISTVAR("CFLAG:0:999999", 1)
            A:9 = EXISTVAR("CFLAG:0:-1", 1)
            A:10 = EXISTVAR("CFLAG:STAT_A", 1)
            A:11 = EXISTVAR("CFLAG:NO_SUCH_KEY", 1)
            A:12 = EXISTVAR("ITEM:POTION_A", 1)
            A:13 = EXISTVAR("FLAG:0", 1)
            A:14 = EXISTVAR("FLAG:999999", 1)
            A:15 = EXISTVAR("NO_SUCH_VAR:0", 1)
            """);

        var (engine, vars, _) = CompileAndRun(vfs, SkiaOptions, attachDynamicCompiler: attachDynamicCompiler);
        using (engine)
        {
            Assert.Equal(1L, GetInt(vars, "A", 0));
            Assert.Equal(0L, GetInt(vars, "A", 1));
            Assert.Equal(0L, GetInt(vars, "A", 2));
            Assert.Equal(1L, GetInt(vars, "A", 3));
            Assert.Equal(0L, GetInt(vars, "A", 4));
            Assert.Equal(0L, GetInt(vars, "A", 5));
            Assert.Equal(1L, GetInt(vars, "A", 6));
            Assert.Equal(0L, GetInt(vars, "A", 7));
            Assert.Equal(0L, GetInt(vars, "A", 8));
            Assert.Equal(0L, GetInt(vars, "A", 9));
            Assert.Equal(1L, GetInt(vars, "A", 10));
            Assert.Equal(0L, GetInt(vars, "A", 11));
            Assert.Equal(1L, GetInt(vars, "A", 12));
            Assert.Equal(1L, GetInt(vars, "A", 13));
            Assert.Equal(0L, GetInt(vars, "A", 14));
            Assert.Equal(0L, GetInt(vars, "A", 15));
        }
    }

    // =========================================================================
    // 5. T_FLOAT* Binary, GZipBinary & Text Save Round-Trip
    // =========================================================================

    [Theory]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    [InlineData(EraSaveFormat.Text)]
    public void EraSaveSerializer_FloatTags_RoundTripAllRanks(EraSaveFormat format)
    {
        var arr1 = new[] { 0.0, -3.141592653589793, 0.01, 1e-12, 123456.789 };
        var arr2 = new double[2, 2] { { 1.25, -2.5 }, { 0.0, 42.125 } };
        var arr3 = new double[2, 1, 2] { { { 0.5, -0.75 } }, { { 3.25, 0.0 } } };

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(1001, 1, "float-test", EraSaveFileType.Normal, EraSaveSerializer.CurrentBinaryVersion, format),
            Variables =
            {
                ["F_SCALAR"] = EraSaveValue.FromFloat(-98.7654321),
                ["F_1D"] = EraSaveValue.FromFloatArray(arr1),
                ["F_2D"] = EraSaveValue.FromFloatArray2D(arr2),
                ["F_3D"] = EraSaveValue.FromFloatArray3D(arr3),
            },
        };

        byte[] payload = EraSaveSerializer.Save(snap, format);

        if (format == EraSaveFormat.Binary)
        {
            // Verify fork wire tags T_FLOAT=0x04, T_FLOAT_A=0x05, T_FLOAT_A2=0x06, T_FLOAT_A3=0x07 exist in payload.
            Assert.Contains((byte)EraSaveDataType.Float, payload);
            Assert.Contains((byte)EraSaveDataType.FloatArray, payload);
            Assert.Contains((byte)EraSaveDataType.FloatArray2D, payload);
            Assert.Contains((byte)EraSaveDataType.FloatArray3D, payload);
        }

        EraSaveSnapshot loaded = EraSaveSerializer.Load(payload);
        Assert.Equal(EraSaveDataType.Float, loaded.Variables["F_SCALAR"].DataType);
        Assert.Equal(-98.7654321, loaded.Variables["F_SCALAR"].AsFloat());
        Assert.Equal(arr1, loaded.Variables["F_1D"].AsFloatArray());
        Assert.Equal(arr2, loaded.Variables["F_2D"].AsFloatArray2D());
        Assert.Equal(arr3, loaded.Variables["F_3D"].AsFloatArray3D());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void SkiaProfile_SaveAndLoadGame_RoundTripsRealSavedataAndCharaData(bool saveInBinary, bool zipSave)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "hypera_real_sav_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("CSV/GameBase.csv", "コード,7777\nバージョン,100\n");
            vfs.AddFile("emuera.config",
                $"セーブデータをバイナリ形式で保存する:{(saveInBinary ? "YES" : "NO")}\n" +
                $"セーブデータを圧縮して保存する:{(zipSave ? "YES" : "NO")}\n" +
                "セーブデータをSAVフォルダ内に作成する:YES\n");
            vfs.AddFile("ERB/HEADER.ERH", """
                #DIMF SAVEDATA G_REAL_1D, 4
                #DIMF SAVEDATA G_REAL_2D, 2, 2
                #DIMF CHARADATA SAVEDATA C_REAL, 3
                """);
            vfs.AddFile("ERB/MAIN.ERB", """
                @SYSTEM_TITLE
                G_REAL_1D:0 = 1.4142135623730951
                G_REAL_1D:2 = -0.0125
                G_REAL_2D:1:0 = 9.75
                ADDVOIDCHARA
                C_REAL:0:1 = 3.141592653589793
                C_REAL:0:2 = -7.5
                SAVEDATA 0, "real-roundtrip"
                G_REAL_1D:0 = 0.0
                G_REAL_1D:2 = 0.0
                G_REAL_2D:1:0 = 0.0
                C_REAL:0:1 = 0.0
                C_REAL:0:2 = 0.0
                LOADDATA 0

                @EVENTLOAD
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, new HyperaGameLoadOptions
            {
                SaveDirectory = tempDir,
                AutoStartSystemFlow = true,
                CompilerOptionsOverride = SkiaOptions,
            });

            EmueraEngine engine = host.Engine;
            for (int i = 0; i < 20 && engine.Step(100_000) == EngineStepStatus.Running; i++) { }
            Assert.Null(engine.FaultException);
            Assert.Equal(EngineStepStatus.Completed, engine.Status);

            // Inspect the written .sav file on disk to verify T_FLOAT* tags were persisted (never raw Int64)
            string savPath = Path.Combine(tempDir, "sav", "save00.sav");
            Assert.True(File.Exists(savPath), $"Expected save file at '{savPath}'.");
            byte[] rawBytes = File.ReadAllBytes(savPath);
            EraSaveSnapshot persisted = EraSaveSerializer.Load(rawBytes);
            Assert.Equal(EraSaveDataType.FloatArray, persisted.Variables["G_REAL_1D"].DataType);
            Assert.Equal(EraSaveDataType.FloatArray2D, persisted.Variables["G_REAL_2D"].DataType);
            Assert.Equal(EraSaveDataType.FloatArray, persisted.Characters[0].UserVariables["C_REAL"].DataType);

            // Verify restored runtime values match bit-accurately after LOADDATA 0
            VariableStore vars = engine.FastVariables!;
            Assert.Equal(1.4142135623730951, GetReal(vars, "G_REAL_1D", 0), precision: 15);
            Assert.Equal(0.0, GetReal(vars, "G_REAL_1D", 1), precision: 15);
            Assert.Equal(-0.0125, GetReal(vars, "G_REAL_1D", 2), precision: 15);
            Assert.Equal(9.75, GetReal(vars, "G_REAL_2D", 1, 0), precision: 15);
            Assert.Equal(3.141592653589793, GetReal(vars, "C_REAL", 0, 1), precision: 15);
            Assert.Equal(-7.5, GetReal(vars, "C_REAL", 0, 2), precision: 15);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
