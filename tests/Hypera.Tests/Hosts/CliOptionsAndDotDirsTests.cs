using System.Text;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class CliOptionsAndDotDirsTests
{
    [Fact]
    public void HyperaCli_SupportsReduceArgAndSkiaRealFlags_AndPrintsWarningCountOnSuccess()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), "hypera_cli_opts_" + Guid.NewGuid().ToString("N"));
        string gameDir = Path.Combine(workDir, "game");
        Directory.CreateDirectory(Path.Combine(gameDir, "csv"));
        Directory.CreateDirectory(Path.Combine(gameDir, "erb"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "csv", "GameBase.csv"), "タイトル,CliOptsTest\n", Encoding.UTF8);
            // Deliberately out-of-bounds CSV row triggers 1 ERA1801 warning while compilation still succeeds.
            File.WriteAllText(Path.Combine(gameDir, "csv", "VariableSize.csv"), "ABL,5\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(gameDir, "csv", "Abl.csv"), "0,SKILL_A\n99,OUT_OF_RANGE\n", Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(gameDir, "erb", "Main.erb"),
                """
                @SYSTEM_TITLE
                PRINTL OK
                QUIT
                """,
                Encoding.UTF8);

            string hebPath = Path.Combine(workDir, "out.heb");
            string hepPath = Path.Combine(workDir, "out.hep");

            // 1. compile with --reduce-arg-on-load yes --skia-real
            (int compileExit, string compileOut, string compileErr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "compile", gameDir, "-o", hebPath, "--reduce-arg-on-load", "yes", "--skia-real"],
                workDir);
            Assert.Equal(0, compileExit);
            Assert.Contains("1 warning(s)", compileOut, StringComparison.Ordinal);
            Assert.True(string.IsNullOrWhiteSpace(compileErr));

            BytecodeModule compiledMod = BytecodeSerializer.Deserialize(File.ReadAllBytes(hebPath));
            Assert.Equal(ReduceArgumentOnLoadFlag.YES, compiledMod.CompilerOptions.ReduceArgumentOnLoad);
            Assert.True(compiledMod.CompilerOptions.SkiaRealNumericProfile);

            // 2. pack with --reduce-arg-on-load=once (without --skia-real -> defaults false)
            (int packExit, string packOut, _) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "pack", gameDir, "-o", hepPath, "--reduce-arg-on-load=once"],
                workDir);
            Assert.Equal(0, packExit);
            Assert.Contains("1 warning(s)", packOut, StringComparison.Ordinal);

            using (var hepFs = File.OpenRead(hepPath))
            using (var hepVfs = new HepArchiveVfs(hepFs, hepPath))
            {
                Assert.Equal(HepHeaderV2.CurrentVersion, hepVfs.FormatVersion);
                Assert.True(hepVfs.VerifyIntegrityDigest());
                Assert.True(hepVfs.FileExists("game.heb"));
                BytecodeModule packedMod = BytecodeSerializer.Deserialize(hepVfs.ReadAllBytes("game.heb"));
                Assert.Equal(ReduceArgumentOnLoadFlag.ONCE, packedMod.CompilerOptions.ReduceArgumentOnLoad);
                Assert.False(packedMod.CompilerOptions.SkiaRealNumericProfile);
            }

            // 3. invalid --reduce-arg-on-load value fails with exit code 2
            (int badExit, _, string badErr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "compile", gameDir, "-o", hebPath, "--reduce-arg-on-load", "invalid_mode"],
                workDir);
            Assert.Equal(2, badExit);
            Assert.Contains("--reduce-arg-on-load", badErr, StringComparison.Ordinal);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_PackAndCompile_ExcludeDotDirsByDefault_AndHonorIncludeDotDirsAndAlias()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_dotdirs_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "SampleGame");
        try
        {
            CreateSampleProjectWithDotDirectories(gameDir);
            string hyperaDll = Path.Combine(SuiteTestProcessHelper.LocateHyperaCliOutputDirectory(), "hypera.dll");

            // Help documents --include-dot-dirs and --include-vcs
            string helpOutput = SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "--help"], workDir);
            Assert.Contains("--include-dot-dirs", helpOutput, StringComparison.Ordinal);
            Assert.Contains("--include-vcs", helpOutput, StringComparison.Ordinal);

            // Default pack excludes dot-directories and records IncludeDotDirectories == false in game.heb
            string defaultHep = Path.Combine(workDir, "default.hep");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "-o", defaultHep], workDir);
            using (var vfs = new HepArchiveVfs(defaultHep))
            {
                Assert.Equal(HepHeaderV2.CurrentVersion, vfs.FormatVersion);
                Assert.True(vfs.VerifyIntegrityDigest());
                Assert.True(vfs.FileExists("game.heb"));
                Assert.True(vfs.FileExists("ERB/Main.erb"));
                Assert.False(vfs.FileExists(".git/HEAD"));
                Assert.False(vfs.FileExists(".vscode/settings.json"));
                Assert.False(vfs.FileExists(".github/workflows/build.yml"));
                Assert.False(vfs.FileExists("ERB/sub/.git/HEAD"));

                BytecodeModule mod = BytecodeSerializer.Deserialize(vfs.ReadAllBytes("game.heb"));
                Assert.False(mod.CompilerOptions.IncludeDotDirectories);
            }

            // --compiled-only also excludes dot-directories by default
            string compiledOnlyHep = Path.Combine(workDir, "compiled_only.hep");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "--compiled-only", "-o", compiledOnlyHep], workDir);
            using (var vfs = new HepArchiveVfs(compiledOnlyHep))
            {
                Assert.True(vfs.HeaderV2!.Value.Flags.HasFlag(HepV2Flags.CompiledOnly));
                Assert.True(vfs.FileExists("game.heb"));
                Assert.False(vfs.FileExists("ERB/Main.erb"));
                Assert.False(vfs.FileExists(".git/HEAD"));
                Assert.False(vfs.FileExists(".vscode/settings.json"));
            }

            // --include-dot-dirs includes dot-directories and records IncludeDotDirectories == true in game.heb
            string optInHep = Path.Combine(workDir, "optin.hep");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "--include-dot-dirs", "-o", optInHep], workDir);
            using (var vfs = new HepArchiveVfs(optInHep))
            {
                Assert.True(vfs.FileExists(".git/HEAD"));
                Assert.True(vfs.FileExists(".vscode/settings.json"));
                Assert.True(vfs.FileExists(".github/workflows/build.yml"));
                Assert.True(vfs.FileExists("ERB/sub/.git/HEAD"));

                BytecodeModule mod = BytecodeSerializer.Deserialize(vfs.ReadAllBytes("game.heb"));
                Assert.True(mod.CompilerOptions.IncludeDotDirectories);
            }

            // --include-vcs alias behaves identically
            string aliasHep = Path.Combine(workDir, "alias.hep");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "--include-vcs", "-o", aliasHep], workDir);
            using (var vfs = new HepArchiveVfs(aliasHep))
            {
                Assert.True(vfs.FileExists(".git/HEAD"));
                Assert.True(vfs.FileExists(".hg/requires"));
                Assert.True(vfs.FileExists(".svn/wc.db"));
            }

            // compile --include-dot-dirs bakes IncludeDotDirectories == true into standalone .heb
            string hebPath = Path.Combine(workDir, "optin.heb");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "compile", gameDir, "--include-dot-dirs", "-o", hebPath], workDir);
            BytecodeModule compiledMod = BytecodeSerializer.Deserialize(File.ReadAllBytes(hebPath));
            Assert.True(compiledMod.CompilerOptions.IncludeDotDirectories);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    private static void CreateSampleProjectWithDotDirectories(string gameDir)
    {
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB", "sub", ".git"));
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resources"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".git", "objects", "pack"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".hg"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".svn"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".github", "workflows"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".vs"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".vscode"));

        File.WriteAllText(Path.Combine(gameDir, "ERB", "Main.erb"), "@SYSTEM_TITLE\nPRINTL Hello\nQUIT\n");
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "タイトル,DotDirTest\nコード,100\nバージョン,1\n");
        File.WriteAllText(Path.Combine(gameDir, ".gitignore"), "*.sav\n");
        File.WriteAllText(Path.Combine(gameDir, "resources", ".keep"), "keep");
        File.WriteAllText(Path.Combine(gameDir, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllBytes(Path.Combine(gameDir, ".git", "objects", "pack", "data.pack"), Encoding.ASCII.GetBytes("PACK_DATA"));
        File.WriteAllText(Path.Combine(gameDir, ".hg", "requires"), "revlogv1\n");
        File.WriteAllText(Path.Combine(gameDir, ".svn", "wc.db"), "sqlite");
        File.WriteAllText(Path.Combine(gameDir, ".github", "workflows", "build.yml"), "name: CI\n");
        File.WriteAllText(Path.Combine(gameDir, ".vs", "config.xml"), "<vs/>");
        File.WriteAllText(Path.Combine(gameDir, ".vscode", "settings.json"), "{}");
        File.WriteAllText(Path.Combine(gameDir, "ERB", "sub", ".git", "HEAD"), "ref: refs/heads/main\n");
    }
}
