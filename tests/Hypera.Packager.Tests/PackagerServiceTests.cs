using System.IO;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Packager.Tests;

public sealed class PackagerServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public PackagerServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"hypera_packager_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void ExecutePack_ValidProjectCompiledOnly_CreatesHepWithBytecodeAndStripsSourcesAndExcludes()
    {
        string gameDir = Path.Combine(_tempRoot, "ValidGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "sav"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resources"));
        Directory.CreateDirectory(Path.Combine(gameDir, "custom_skip"));

        File.WriteAllText(
            Path.Combine(gameDir, "ERB", "Title.erb"),
            "@SYSTEM_TITLE\nPRINTL Hello Packager\nWAIT\nQUIT\n");
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "コード,1000\nバージョン,100\n");
        File.WriteAllText(Path.Combine(gameDir, "resources", "readme.txt"), "runtime asset");
        File.WriteAllText(Path.Combine(gameDir, "sav", "save00.sav"), "dummy save");
        File.WriteAllText(Path.Combine(gameDir, "custom_skip", "secret.txt"), "skip me");
        File.WriteAllText(Path.Combine(gameDir, "Emuera.exe"), "dummy binary");

        string outHep = Path.Combine(_tempRoot, "ValidGame.hep");
        PackResult result = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: outHep,
            CompiledOnly: true,
            Compress: true,
            RandomMode: RandomModeOverride.NewRandom,
            ExcludePaths: ["custom_skip/"]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(File.Exists(outHep));
        Assert.True(result.OutputSizeBytes > 0);
        Assert.True(result.IncludesPrebuiltBytecode);
        Assert.True(result.FunctionCount >= 1);

        using var archive = new HepArchiveVfs(outHep);
        Assert.Equal(HepHeaderV2.CurrentVersion, archive.FormatVersion);
        Assert.True(archive.HeaderV2!.Value.Flags.HasFlag(HepV2Flags.CompiledOnly));
        Assert.True(archive.Manifest?.CompiledOnly);
        Assert.True(archive.VerifyIntegrityDigest());
        Assert.True(archive.FileExists("game.heb"));
        Assert.True(archive.FileExists("resources/readme.txt"));
        Assert.True(archive.FileExists("csv/gamebase.csv"));
        Assert.False(archive.FileExists("erb/title.erb"));
        Assert.False(archive.FileExists("sav/save00.sav"));
        Assert.False(archive.FileExists("custom_skip/secret.txt"));
        Assert.False(archive.FileExists("emuera.exe"));

        using MemoryStream ms = new(archive.ReadAllBytes("game.heb"));
        BytecodeModule module = BytecodeSerializer.Deserialize(ms);
        Assert.True(module.CompilerOptions.UseNewRandom);
    }

    [Fact]
    public void ExecutePack_OldRandomOverride_BakesUseNewRandomFalseEvenIfSettingJsonTrue()
    {
        string gameDir = Path.Combine(_tempRoot, "SettingGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        File.WriteAllText(Path.Combine(gameDir, "setting.json"), "{\"UseNewRandom\":true}");
        File.WriteAllText(Path.Combine(gameDir, "ERB", "Title.erb"), "@SYSTEM_TITLE\nQUIT\n");

        string outHep = Path.Combine(_tempRoot, "SettingGame.hep");
        PackResult result = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: outHep,
            CompiledOnly: true,
            Compress: true,
            RandomMode: RandomModeOverride.OldSfmt));

        Assert.True(result.Success, result.ErrorMessage);
        using var archive = new HepArchiveVfs(outHep);
        using MemoryStream ms = new(archive.ReadAllBytes("game.heb"));
        BytecodeModule module = BytecodeSerializer.Deserialize(ms);
        Assert.False(module.CompilerOptions.UseNewRandom);
    }

    [Fact]
    public void ExecutePack_IncludeSourceMode_KeepsErbAndSkipsSelfOutputFile()
    {
        string gameDir = Path.Combine(_tempRoot, "IncludeSourceGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        File.WriteAllText(Path.Combine(gameDir, "ERB", "Title.erb"), "@SYSTEM_TITLE\nQUIT\n");

        // Intentionally place output inside sourceDir to verify self-exclusion prevents sharing violation.
        string outHep = Path.Combine(gameDir, "self.hep");
        PackResult result = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: outHep,
            CompiledOnly: false,
            Compress: false));

        Assert.True(result.Success, result.ErrorMessage);
        using var archive = new HepArchiveVfs(outHep);
        Assert.True(archive.FileExists("erb/title.erb"));
        Assert.False(archive.FileExists("self.hep"));
    }

    [Fact]
    public void ExecutePack_BrokenErb_CapturesFullCompileDiagnosticsAndFormatsAcrossLocales()
    {
        string gameDir = Path.Combine(_tempRoot, "BrokenGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        File.WriteAllText(Path.Combine(gameDir, "emuera.config"), "ロード時に引数を解析する:YES\n");
        File.WriteAllText(
            Path.Combine(gameDir, "ERB", "Broken.erb"),
            "@SYSTEM_TITLE\nA:0 = NON_EXISTENT_VAR_XYZ\n");

        string outHep = Path.Combine(_tempRoot, "BrokenGame.hep");
        PackResult result = PackagerService.ExecutePack(new PackRequest(gameDir, outHep));

        Assert.False(result.Success);
        Assert.True(result.HasCompileFailure);
        Assert.True(result.ErrorCount >= 1);
        Assert.NotEmpty(result.Diagnostics);
        Assert.False(File.Exists(outHep));

        foreach (string lang in new[] { "ja", "zh-CN", "en" })
        {
            string formatted = DiagnosticFormatter.FormatResult(result, lang);
            Assert.Contains("NON_EXISTENT_VAR_XYZ", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Broken.erb", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(result.Diagnostics[0].Code, formatted, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExecutePack_CompatiErrorLineEnabled_SucceedsWithWarnings()
    {
        string gameDir = Path.Combine(_tempRoot, "CompatiErrorGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        File.WriteAllText(Path.Combine(gameDir, "emuera.config"), "解釈不可能な行があっても実行する:YES\n");
        File.WriteAllText(
            Path.Combine(gameDir, "ERB", "Title.erb"),
            "@SYSTEM_TITLE\nIF 0\n    UNKNOWN_INVALID_DIRECTIVE_XYZ 123\nENDIF\nQUIT\n");

        string outHep = Path.Combine(_tempRoot, "CompatiErrorGame.hep");
        PackResult result = PackagerService.ExecutePack(new PackRequest(gameDir, outHep));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, result.ErrorCount);
        Assert.True(result.WarningCount >= 1);
        Assert.True(File.Exists(outHep));
    }

    [Fact]
    public void ExecuteNonGui_CliPackValidAndInvalid_ReturnsExpectedExitCodes()
    {
        string validDir = Path.Combine(_tempRoot, "CliValid");
        Directory.CreateDirectory(Path.Combine(validDir, "ERB"));
        File.WriteAllText(Path.Combine(validDir, "ERB", "Title.erb"), "@SYSTEM_TITLE\nQUIT\n");
        string outHep = Path.Combine(_tempRoot, "cli_out.hep");

        using var outOk = new StringWriter();
        using var errOk = new StringWriter();
        int codeOk = Program.ExecuteNonGui(
            PackagerCliArgs.Parse(["--cli-pack", validDir, "-o", outHep]),
            outOk,
            errOk);

        Assert.Equal(0, codeOk);
        Assert.True(File.Exists(outHep));
        Assert.Contains("Packed", outOk.ToString(), StringComparison.Ordinal);

        string brokenDir = Path.Combine(_tempRoot, "CliBroken");
        Directory.CreateDirectory(Path.Combine(brokenDir, "ERB"));
        File.WriteAllText(Path.Combine(brokenDir, "ERB", "Bad.erb"), "@SYSTEM_TITLE\nIF MISSING_TARGET\nENDIF\n");
        string badHep = Path.Combine(_tempRoot, "cli_bad.hep");

        using var outBad = new StringWriter();
        using var errBad = new StringWriter();
        int codeBad = Program.ExecuteNonGui(
            PackagerCliArgs.Parse(["--cli-pack", brokenDir, "-o", badHep, "--lang", "en"]),
            outBad,
            errBad);

        Assert.Equal(1, codeBad);
        Assert.False(File.Exists(badHep));
        Assert.Contains("MISSING_TARGET", errBad.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExecutePack_DotDirectories_ExcludedByDefaultAndIncludedWhenOptedIn()
    {
        string gameDir = Path.Combine(_tempRoot, "DotDirPackagerGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".git"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".vscode"));
        File.WriteAllText(Path.Combine(gameDir, "ERB", "Title.erb"), "@SYSTEM_TITLE\nQUIT\n");
        File.WriteAllText(Path.Combine(gameDir, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(gameDir, ".vscode", "settings.json"), "{}");

        string defaultHep = Path.Combine(_tempRoot, "default_nodot.hep");
        PackResult defaultResult = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: defaultHep,
            CompiledOnly: false,
            Compress: true));
        Assert.True(defaultResult.Success, defaultResult.ErrorMessage);
        using (var archive = new HepArchiveVfs(defaultHep))
        {
            Assert.True(archive.FileExists("erb/title.erb"));
            Assert.False(archive.FileExists(".git/HEAD"));
            Assert.False(archive.FileExists(".vscode/settings.json"));
            BytecodeModule mod = BytecodeSerializer.Deserialize(archive.ReadAllBytes("game.heb"));
            Assert.False(mod.CompilerOptions.IncludeDotDirectories);
        }

        string optInHep = Path.Combine(_tempRoot, "optin_dot.hep");
        PackResult optInResult = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: optInHep,
            CompiledOnly: true,
            Compress: true,
            IncludeDotDirectories: true));
        Assert.True(optInResult.Success, optInResult.ErrorMessage);
        using (var archive = new HepArchiveVfs(optInHep))
        {
            Assert.True(archive.FileExists(".git/HEAD"));
            Assert.True(archive.FileExists(".vscode/settings.json"));
            BytecodeModule mod = BytecodeSerializer.Deserialize(archive.ReadAllBytes("game.heb"));
            Assert.True(mod.CompilerOptions.IncludeDotDirectories);
        }
    }

    [Fact]
    public void ExecutePack_NewCompileTimeConstants_HonorsReduceArgFunctionNotFoundSkiaRealAndConstantFolding()
    {
        // 1. ReduceArgumentOnLoad override: NO defers undeclared assignment arg; YES hard-fails at compile time
        string deferDir = Path.Combine(_tempRoot, "ReduceArgGame");
        Directory.CreateDirectory(Path.Combine(deferDir, "ERB"));
        File.WriteAllText(
            Path.Combine(deferDir, "ERB", "Title.erb"),
            "@SYSTEM_TITLE\nIF 0\n    A:0 = UNDECLARED_DEFERRED_SYMBOL\nENDIF\nCALL MISSING_OPTIONAL_FN\nQUIT\n");

        string noReduceHep = Path.Combine(_tempRoot, "no_reduce.hep");
        PackResult noReduceResult = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: deferDir,
            OutputHepPath: noReduceHep,
            CompilerOptionsOverride: new CompilerOptionsOverride
            {
                ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.NO,
                FunctionNotFoundWarning = DisplayWarningFlag.DISPLAY,
            }));
        Assert.True(noReduceResult.Success, noReduceResult.ErrorMessage);
        Assert.True(noReduceResult.WarningCount >= 1);
        using (var archive = new HepArchiveVfs(noReduceHep))
        {
            BytecodeModule mod = BytecodeSerializer.Deserialize(archive.ReadAllBytes("game.heb"));
            Assert.Equal(ReduceArgumentOnLoadFlag.NO, mod.CompilerOptions.ReduceArgumentOnLoad);
            Assert.Equal(DisplayWarningFlag.DISPLAY, mod.CompilerOptions.FunctionNotFoundWarning);
        }

        foreach (string lang in new[] { "ja", "zh-CN", "en" })
        {
            string summary = DiagnosticFormatter.FormatResult(noReduceResult, lang);
            Assert.Contains("ReduceArgumentOnLoad=NO", summary, StringComparison.Ordinal);
            Assert.Contains("FunctionNotFoundWarning=DISPLAY", summary, StringComparison.Ordinal);
        }

        string eagerReduceHep = Path.Combine(_tempRoot, "eager_reduce.hep");
        PackResult eagerResult = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: deferDir,
            OutputHepPath: eagerReduceHep,
            CompilerOptionsOverride: new CompilerOptionsOverride
            {
                ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
            }));
        Assert.False(eagerResult.Success);
        Assert.True(eagerResult.HasCompileFailure);
        Assert.False(File.Exists(eagerReduceHep));

        // 2. SkiaRealNumericProfile + DRAWLINESTR / GETCONFIG constant folding
        string skiaDir = Path.Combine(_tempRoot, "SkiaAndConfigGame");
        Directory.CreateDirectory(Path.Combine(skiaDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(skiaDir, "CSV"));
        File.WriteAllText(Path.Combine(skiaDir, "CSV", "GameBase.csv"), "タイトル,SkiaPackTest\nバージョン,123\n");
        File.WriteAllText(
            Path.Combine(skiaDir, "ERB", "Defs.erh"),
            "#DIM CONST VER_CONST = GAMEBASE_VERSION\n#DIM CONST LINE_LEN = STRLENS(DRAWLINESTR)\n");
        File.WriteAllText(
            Path.Combine(skiaDir, "ERB", "Title.erb"),
            "@SYSTEM_TITLE\n#DIMF DYNAMIC R = 2.5\nPRINTVL VER_CONST\nPRINTVL LINE_LEN\nPRINTVL R\nQUIT\n");

        string skiaFailHep = Path.Combine(_tempRoot, "skia_off.hep");
        PackResult skiaOff = PackagerService.ExecutePack(new PackRequest(skiaDir, skiaFailHep));
        Assert.False(skiaOff.Success);

        string skiaOkHep = Path.Combine(_tempRoot, "skia_on.hep");
        using var outSkia = new StringWriter();
        using var errSkia = new StringWriter();
        int exitCode = Program.ExecuteNonGui(
            PackagerCliArgs.Parse([
                "--cli-pack", skiaDir,
                "-o", skiaOkHep,
                "--skia-real",
                "--reduce-arg-on-load", "yes",
                "--function-not-found", "once",
            ]),
            outSkia,
            errSkia);
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(skiaOkHep));
        using (var archive = new HepArchiveVfs(skiaOkHep))
        {
            BytecodeModule mod = BytecodeSerializer.Deserialize(archive.ReadAllBytes("game.heb"));
            Assert.True(mod.CompilerOptions.SkiaRealNumericProfile);
            Assert.Equal(ReduceArgumentOnLoadFlag.YES, mod.CompilerOptions.ReduceArgumentOnLoad);
            Assert.Equal(DisplayWarningFlag.ONCE, mod.CompilerOptions.FunctionNotFoundWarning);
        }
    }
}
