using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.DataAndSave;

public sealed class CsvCapacityAndAliasTests
{
    [Fact]
    public void PalamName_Juel_GotJuel_DefaultTo200_WhilePalamRemains100_AndIndex100WorksAtRuntime()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("csv/Palam.csv", """
            0,快Ｃ
            10,恭順
            100,否定
            """);
        vfs.AddFile("csv/Chara0.csv", """
            番号,0
            名前,テスト
            呼び名,テスト
            珠,否定,50
            """);
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            ADDCHARA 0
            A:0 = JUEL:0:否定
            JUEL:0:否定 += 25
            A:1 = JUEL:0:否定
            GOTJUEL:0:否定 = 77
            A:2 = GOTJUEL:0:否定
            A:3 = GETNUM(JUEL, "否定")
            A:4 = GETNUM(GOTJUEL, "否定")
            A:5 = VARSIZE("PALAMNAME")
            A:6 = VARSIZE("JUEL")
            A:7 = VARSIZE("GOTJUEL")
            A:8 = VARSIZE("PALAM")
            TSTR:0 '= PALAMNAME:100
            QUIT
            """);

        GameData data = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);

        Assert.Equal(200, data.NameTables["PALAMNAME"].Length);
        Assert.Equal(200, data.GetVariableSize("PALAMNAME"));
        Assert.Equal(200, data.GetVariableSize("JUEL"));
        Assert.Equal(200, data.GetVariableSize("GOTJUEL"));
        Assert.Equal(100, data.GetVariableSize("PALAM"));
        Assert.Equal("否定", data.NameTables["PALAMNAME"][100]);
        Assert.True(data.NameTables["PALAMNAME"].TryGetIndex("否定", out int negIdx));
        Assert.Equal(100, negIdx);
        Assert.Empty(data.Diagnostics);

        CompilerExternalContext external = CompilerExternalContext.FromGameData(data, CompilerOptions.Default.IgnoreCase);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default, external);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);
        Assert.DoesNotContain(compiled.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error);

        var engine = new EmueraEngine(compiled.Module, vfs);
        engine.ApplyGameData(data);
        engine.StartSystemFlow();

        Assert.Equal(EngineStepStatus.Completed, engine.Step());

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(50L, vars.GetInt("A", 0));
        Assert.Equal(75L, vars.GetInt("A", 1));
        Assert.Equal(77L, vars.GetInt("A", 2));
        Assert.Equal(100L, vars.GetInt("A", 3));
        Assert.Equal(100L, vars.GetInt("A", 4));
        Assert.Equal(200L, vars.GetInt("A", 5));
        Assert.Equal(200L, vars.GetInt("A", 6));
        Assert.Equal(200L, vars.GetInt("A", 7));
        Assert.Equal(100L, vars.GetInt("A", 8));
        Assert.Equal("否定", vars.GetStr("TSTR", 0));

        // PALAM still has default length 100 -> index 100 is out of bounds at runtime
        Assert.Throws<IndexOutOfRangeException>(() => vars.Characters.GetInt1D(0, vars.Characters.PalamSlotId, 100));
        // JUEL and GOTJUEL have length 200 -> index 199 is in bounds, 200 is out of bounds
        vars.Characters.SetInt1D(0, vars.Characters.JuelSlotId, 199, 123L);
        Assert.Equal(123L, vars.Characters.GetInt1D(0, vars.Characters.JuelSlotId, 199));
        Assert.Throws<IndexOutOfRangeException>(() => vars.Characters.GetInt1D(0, vars.Characters.JuelSlotId, 200));
    }

    [Fact]
    public void CsvNameTable_OutOfBoundsRow_EmitsWarningWithFileLineAndIndex_WhileTruncating()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("csv/Palam.csv", """
            ; comment line 1
            0,快Ｃ
            199,上限内
            200,範囲外
            -1,負数
            """);

        GameData data = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);

        Assert.True(data.NameTables["PALAMNAME"].TryGetIndex("上限内", out int okIdx));
        Assert.Equal(199, okIdx);
        Assert.False(data.NameTables["PALAMNAME"].TryGetIndex("範囲外", out _));
        Assert.False(data.NameTables["PALAMNAME"].TryGetIndex("負数", out _));

        Diagnostic[] oobWarnings = data.Diagnostics.Where(static d => d.Code == "ERA1801").ToArray();
        Assert.Equal(2, oobWarnings.Length);
        Assert.All(oobWarnings, static w => Assert.Equal(DiagnosticSeverity.Warning, w.Severity));
        Assert.Contains(oobWarnings, static w =>
            string.Equals(w.FilePath, "csv/Palam.csv", StringComparison.OrdinalIgnoreCase)
            && w.Span.StartLine == 4
            && w.Message.Contains("200", StringComparison.Ordinal));
        Assert.Contains(oobWarnings, static w =>
            string.Equals(w.FilePath, "csv/Palam.csv", StringComparison.OrdinalIgnoreCase)
            && w.Span.StartLine == 5
            && w.Message.Contains("-1", StringComparison.Ordinal));

        // Ensure CSV warnings surface through ErbProjectCompiler diagnostics without turning into errors
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            QUIT
            """);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult result = compiler.CompileProject(vfs, throwOnError: true);
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Code == "ERA1801" && d.Severity == DiagnosticSeverity.Warning));
    }

    [Fact]
    public void VariableSize_PalamAndPalamName_FollowsUpstreamDecideActualArraySizeLinkage()
    {
        // Case 1: Only PALAMNAME shrunk below JUEL(200) -> PALAM follows 150, PALAMNAME clamped back to 200 with warning
        var vfs1 = new CompilerMemoryVfs();
        vfs1.AddFile("csv/VariableSize.csv", "PALAMNAME,150\n");
        GameData d1 = CsvGameDataLoader.Default.Load(vfs1, CompilerOptions.Default);
        Assert.Equal(150, d1.GetVariableSize("PALAM"));
        Assert.Equal(200, d1.GetVariableSize("JUEL"));
        Assert.Equal(200, d1.GetVariableSize("PALAMNAME"));
        Assert.Equal(200, d1.NameTables["PALAMNAME"].Length);
        Assert.Contains(d1.Diagnostics, static d => d.Code == "ERA1802" && d.Severity == DiagnosticSeverity.Warning);

        // Case 2: Only PALAMNAME expanded above 200 -> PALAM follows 300, no warning
        var vfs2 = new CompilerMemoryVfs();
        vfs2.AddFile("csv/VariableSize.csv", "PALAMNAME,300\n");
        GameData d2 = CsvGameDataLoader.Default.Load(vfs2, CompilerOptions.Default);
        Assert.Equal(300, d2.GetVariableSize("PALAM"));
        Assert.Equal(300, d2.GetVariableSize("PALAMNAME"));
        Assert.Equal(300, d2.NameTables["PALAMNAME"].Length);
        Assert.DoesNotContain(d2.Diagnostics, static d => d.Code == "ERA1802");

        // Case 3: Only PALAM expanded to 300 -> PALAMNAME follows max(300, 200) = 300, no warning
        var vfs3 = new CompilerMemoryVfs();
        vfs3.AddFile("csv/VariableSize.csv", "PALAM,300\n");
        GameData d3 = CsvGameDataLoader.Default.Load(vfs3, CompilerOptions.Default);
        Assert.Equal(300, d3.GetVariableSize("PALAM"));
        Assert.Equal(300, d3.GetVariableSize("PALAMNAME"));
        Assert.Equal(300, d3.NameTables["PALAMNAME"].Length);
        Assert.DoesNotContain(d3.Diagnostics, static d => d.Code == "ERA1802");

        // Case 4: Only PALAM set to 120 -> PALAMNAME stays max(120, JUEL=200) = 200, no warning
        var vfs4 = new CompilerMemoryVfs();
        vfs4.AddFile("csv/VariableSize.csv", "PALAM,120\n");
        GameData d4 = CsvGameDataLoader.Default.Load(vfs4, CompilerOptions.Default);
        Assert.Equal(120, d4.GetVariableSize("PALAM"));
        Assert.Equal(200, d4.GetVariableSize("PALAMNAME"));
        Assert.Equal(200, d4.NameTables["PALAMNAME"].Length);
        Assert.DoesNotContain(d4.Diagnostics, static d => d.Code == "ERA1802");

        // Case 5: Both PALAM and PALAMNAME set unequally -> takes max (350) with warning
        var vfs5 = new CompilerMemoryVfs();
        vfs5.AddFile("csv/VariableSize.csv", "PALAM,250\nPALAMNAME,350\n");
        GameData d5 = CsvGameDataLoader.Default.Load(vfs5, CompilerOptions.Default);
        Assert.Equal(350, d5.GetVariableSize("PALAM"));
        Assert.Equal(350, d5.GetVariableSize("PALAMNAME"));
        Assert.Equal(350, d5.NameTables["PALAMNAME"].Length);
        Assert.Contains(d5.Diagnostics, static d => d.Code == "ERA1802" && d.Severity == DiagnosticSeverity.Warning);

        // Case 6: Only JUEL expanded to 260 -> PALAM stays 100, PALAMNAME follows 260
        var vfs6 = new CompilerMemoryVfs();
        vfs6.AddFile("csv/VariableSize.csv", "JUEL,260\n");
        GameData d6 = CsvGameDataLoader.Default.Load(vfs6, CompilerOptions.Default);
        Assert.Equal(100, d6.GetVariableSize("PALAM"));
        Assert.Equal(260, d6.GetVariableSize("JUEL"));
        Assert.Equal(260, d6.GetVariableSize("PALAMNAME"));
        Assert.Equal(260, d6.NameTables["PALAMNAME"].Length);
        Assert.DoesNotContain(d6.Diagnostics, static d => d.Code == "ERA1802");

        // Case 7: Both PALAM and JUEL explicitly shrunk to 100 (without PALAMNAME) -> PALAMNAME follows max(100,100)=100
        var vfs7 = new CompilerMemoryVfs();
        vfs7.AddFile("csv/VariableSize.csv", "PALAM,100\nJUEL,100\n");
        GameData d7 = CsvGameDataLoader.Default.Load(vfs7, CompilerOptions.Default);
        Assert.Equal(100, d7.GetVariableSize("PALAM"));
        Assert.Equal(100, d7.GetVariableSize("JUEL"));
        Assert.Equal(100, d7.GetVariableSize("PALAMNAME"));
        Assert.Equal(100, d7.NameTables["PALAMNAME"].Length);
        Assert.DoesNotContain(d7.Diagnostics, static d => d.Code == "ERA1802");
    }

    [Fact]
    public void StrName_NotShadowedByStrCsv_SupportsLargeIndicesAndVariableSizeLinkage()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("csv/VariableSize.csv", "STR,10000\n");
        vfs.AddFile("csv/Str.csv", "0,InitialValue0\n");
        vfs.AddFile("csv/StrName.csv", """
            72,DailyEvent
            107,ExecCondition
            """);
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            TSTR:0 '= STR:0
            STR:DailyEvent '= "Morning"
            STR:ExecCondition '= "Ready"
            TSTR:1 '= STR:72
            TSTR:2 '= STR:107
            TSTR:3 '= STRNAME:107
            A:0 = GETNUM(STR, "DailyEvent")
            A:1 = GETNUM(STR, "ExecCondition")
            A:2 = VARSIZE("STRNAME")
            QUIT
            """);

        GameData data = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        Assert.Equal(10000, data.NameTables["STRNAME"].Length);
        Assert.Empty(data.Diagnostics);

        CompilerExternalContext external = CompilerExternalContext.FromGameData(data, CompilerOptions.Default.IgnoreCase);
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default, external).CompileProject(vfs, throwOnError: true);

        var engine = new EmueraEngine(compiled.Module, vfs);
        engine.ApplyGameData(data);
        engine.StartSystemFlow();
        Assert.Equal(EngineStepStatus.Completed, engine.Step());

        VariableStore vars = engine.FastVariables!;
        Assert.Equal("InitialValue0", vars.GetStr("TSTR", 0));
        Assert.Equal("Morning", vars.GetStr("TSTR", 1));
        Assert.Equal("Ready", vars.GetStr("TSTR", 2));
        Assert.Equal("ExecCondition", vars.GetStr("TSTR", 3));
        Assert.Equal(72L, vars.GetInt("A", 0));
        Assert.Equal(107L, vars.GetInt("A", 1));
        Assert.Equal(10000L, vars.GetInt("A", 2));
    }

    [Fact]
    public void AlsFiles_BindByVariableFilename_SupportMultiAliasColumns_CoexistWithPrimaryCsv_AndWorkInCompileAndRuntime()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("csv/_Rename.csv", "FLAG:5,[[RENAMED_SLOT]]\n");
        vfs.AddFile("csv/Abl.csv", """
            0,主能力
            1,副能力
            """);
        vfs.AddFile("csv/Abl.als", """
            0,体力,スタミナ
            1,気力,メンタル,;trailing comment
            """);
        vfs.AddFile("csv/Mark.csv", """
            2,顺从刻印
            """);
        vfs.AddFile("csv/Mark.als", """
            2,不埒刻印,
            """);
        vfs.AddFile("csv/Palam.csv", """
            0,快Ｃ
            100,否定
            """);
        vfs.AddFile("csv/Juel.als", """
            0,快Ｃ
            100,否定別名
            """);
        vfs.AddFile("csv/Item.csv", """
            0,药草,3000
            1,魔药,3000
            """);
        vfs.AddFile("csv/Item.als", """
            0,薬草,3000,
            1,ポーション,3000,マジックポーション
            """);
        vfs.AddFile("csv/Chara0.csv", """
            番号,0
            名前,主人公
            呼び名,主人公
            能力,スタミナ,4
            刻印,不埒刻印,2
            """);
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            ADDCHARA 0
            A:0 = ABL:0:主能力
            A:1 = ABL:0:体力
            A:2 = ABL:0:スタミナ
            A:3 = ABL:0:"体力"
            A:4 = ABL:0:"スタミナ"
            ABL:0:メンタル = 9
            A:5 = ABL:0:気力
            A:6 = MARK:0:顺从刻印
            A:7 = MARK:0:不埒刻印
            JUEL:0:否定別名 = 33
            A:8 = JUEL:0:100
            A:9 = GETNUM(ABL, "スタミナ")
            A:10 = GETNUM(MARK, "不埒刻印")
            A:11 = GETNUM(JUEL, "否定別名")
            [[RENAMED_SLOT]] = 42
            A:12 = FLAG:5
            TSTR:0 '= ABLNAME:0
            TSTR:1 '= MARKNAME:2
            QUIT
            """);

        var options = new CompilerOptions { UseRenameFile = true };
        GameData data = CsvGameDataLoader.Default.Load(vfs, options);

        // Same name + same index (0,快Ｃ in both Palam.csv and Juel.als) and Item.als numeric price columns must NOT warn
        Assert.Empty(data.Diagnostics);
        Assert.Equal("主能力", data.NameTables["ABLNAME"][0]);
        Assert.Equal("顺从刻印", data.NameTables["MARKNAME"][2]);
        Assert.True(data.NameTables["ITEMNAME"].TryGetIndex("薬草", out int itemAlias0));
        Assert.Equal(0, itemAlias0);
        Assert.True(data.NameTables["ITEMNAME"].TryGetIndex("ポーション", out int itemAlias1));
        Assert.Equal(1, itemAlias1);
        Assert.True(data.NameTables["ITEMNAME"].TryGetIndex("マジックポーション", out int itemAlias1b));
        Assert.Equal(1, itemAlias1b);
        Assert.False(data.NameTables["ITEMNAME"].TryGetIndex("3000", out _));

        CompilerExternalContext external = CompilerExternalContext.FromGameData(data, options.IgnoreCase);
        CompilationResult compiled = new ErbProjectCompiler(options, external).CompileProject(vfs, throwOnError: true);

        var engine = new EmueraEngine(compiled.Module, vfs);
        engine.ApplyGameData(data);
        engine.StartSystemFlow();
        Assert.Equal(EngineStepStatus.Completed, engine.Step());

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(4L, vars.GetInt("A", 0));
        Assert.Equal(4L, vars.GetInt("A", 1));
        Assert.Equal(4L, vars.GetInt("A", 2));
        Assert.Equal(4L, vars.GetInt("A", 3));
        Assert.Equal(4L, vars.GetInt("A", 4));
        Assert.Equal(9L, vars.GetInt("A", 5));
        Assert.Equal(2L, vars.GetInt("A", 6));
        Assert.Equal(2L, vars.GetInt("A", 7));
        Assert.Equal(33L, vars.GetInt("A", 8));
        Assert.Equal(0L, vars.GetInt("A", 9));
        Assert.Equal(2L, vars.GetInt("A", 10));
        Assert.Equal(100L, vars.GetInt("A", 11));
        Assert.Equal(42L, vars.GetInt("A", 12));
        // Primary CSV names are preserved (never overwritten by .als aliases)
        Assert.Equal("主能力", vars.GetStr("TSTR", 0));
        Assert.Equal("顺从刻印", vars.GetStr("TSTR", 1));
    }

    [Fact]
    public void AlsFiles_EmitWarningsOnOutOfBoundsAndConflictingAliases_AndKeepFirstMapping()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("csv/VariableSize.csv", "ABL,50\n");
        vfs.AddFile("csv/Abl.csv", """
            0,従順
            1,欲望
            """);
        vfs.AddFile("csv/Abl.als", """
            0,従順
            2,従順
            3,共通別名
            4,共通別名
            50,範囲外別名
            """);

        GameData data = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);

        // Keep-first semantics: 従順 stays 0, 共通別名 stays 3, 範囲外別名 ignored
        Assert.True(data.NameTables["ABLNAME"].TryGetIndex("従順", out int idx0));
        Assert.Equal(0, idx0);
        Assert.True(data.NameTables["ABLNAME"].TryGetIndex("共通別名", out int idx3));
        Assert.Equal(3, idx3);
        Assert.False(data.NameTables["ABLNAME"].TryGetIndex("範囲外別名", out _));

        // 2 conflicts (line 2: 従順->2 vs 0; line 4: 共通別名->4 vs 3) and 1 OOB (line 5: index 50 >= 50)
        Diagnostic[] conflicts = data.Diagnostics.Where(static d => d.Code == "ERA1804").ToArray();
        Assert.Equal(2, conflicts.Length);
        Assert.Contains(conflicts, static d => d.Span.StartLine == 2 && d.Message.Contains("従順", StringComparison.Ordinal));
        Assert.Contains(conflicts, static d => d.Span.StartLine == 4 && d.Message.Contains("共通別名", StringComparison.Ordinal));

        Diagnostic oob = Assert.Single(data.Diagnostics, static d => d.Code == "ERA1803");
        Assert.Equal(DiagnosticSeverity.Warning, oob.Severity);
        Assert.Equal(5, oob.Span.StartLine);
        Assert.Contains("50", oob.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomCsvErdAndCompanionAls_ResolvePrimaryAndAlias_WhileErdNamePreservesPrimary()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("csv/CUSTOM_STAT.csv", """
            1,气力
            10,情绪
            """);
        vfs.AddFile("csv/CUSTOM_STAT.als", """
            1,気力
            10,ムード,情緒
            """);
        vfs.AddFile("erb/Defs.erh", """
            #DIM CHARADATA CUSTOM_STAT, 20
            """);
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            ADDVOIDCHARA
            CUSTOM_STAT:0:気力 = 15
            CUSTOM_STAT:0:ムード = 25
            A:0 = CUSTOM_STAT:0:气力
            A:1 = CUSTOM_STAT:0:情緒
            A:2 = GETNUM(CUSTOM_STAT, "ムード")
            TSTR:0 '= ERDNAME(CUSTOM_STAT, 10)
            QUIT
            """);

        var options = new CompilerOptions { UseERD = true };
        GameData data = CsvGameDataLoader.Default.Load(vfs, options);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(data, options.IgnoreCase);
        CompilationResult compiled = new ErbProjectCompiler(options, external).CompileProject(vfs, throwOnError: true);

        var engine = new EmueraEngine(compiled.Module, vfs);
        engine.ApplyGameData(data);
        engine.StartSystemFlow();
        Assert.Equal(EngineStepStatus.Completed, engine.Step());

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(15L, vars.GetInt("A", 0));
        Assert.Equal(25L, vars.GetInt("A", 1));
        Assert.Equal(10L, vars.GetInt("A", 2));
        Assert.Equal("情绪", vars.GetStr("TSTR", 0));
    }

    [Fact]
    public void BuiltinVariableCatalog_RespectsIgnoreCase_AndDoesNotCollideWithLowercaseUserVarsWhenCaseSensitive()
    {
        Assert.True(BuiltinVariableCatalog.TryGet("palam", ignoreCase: true, out BuiltinVariableSpec? ciSpec));
        Assert.NotNull(ciSpec);
        Assert.Equal("PALAM", ciSpec.Name);
        Assert.Equal<int>([100], ciSpec.DefaultDimensions);

        Assert.True(BuiltinVariableCatalog.TryGet("palamname", ignoreCase: true, out BuiltinVariableSpec? nameSpec));
        Assert.NotNull(nameSpec);
        Assert.Equal<int>([200], nameSpec.DefaultDimensions);

        Assert.True(BuiltinVariableCatalog.TryGet("juel", ignoreCase: true, out BuiltinVariableSpec? juelSpec));
        Assert.NotNull(juelSpec);
        Assert.Equal<int>([200], juelSpec.DefaultDimensions);

        Assert.True(BuiltinVariableCatalog.TryGet("gotjuel", ignoreCase: true, out BuiltinVariableSpec? gotJuelSpec));
        Assert.NotNull(gotJuelSpec);
        Assert.Equal<int>([200], gotJuelSpec.DefaultDimensions);

        Assert.False(BuiltinVariableCatalog.TryGet("palam", ignoreCase: false, out _));
        Assert.True(BuiltinVariableCatalog.TryGet("PALAM", ignoreCase: false, out _));

        // When IgnoreCase=false, a lowercase user variable named "palam" must not be treated as built-in CHARADATA PALAM
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("erb/Defs.erh", "#DIM palam, 10\n");
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            palam:3 = 88
            A:0 = palam:3
            QUIT
            """);

        var caseSensitiveOpts = new CompilerOptions { IgnoreCase = false };
        GameData data = CsvGameDataLoader.Default.Load(vfs, caseSensitiveOpts);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(data, ignoreCase: false);
        CompilationResult compiled = new ErbProjectCompiler(caseSensitiveOpts, external).CompileProject(vfs, throwOnError: true);

        var engine = new EmueraEngine(compiled.Module, vfs);
        engine.ApplyGameData(data);
        engine.StartSystemFlow();
        Assert.Equal(EngineStepStatus.Completed, engine.Step());
        Assert.Equal(88L, engine.FastVariables!.GetInt("A", 0));
    }
}
