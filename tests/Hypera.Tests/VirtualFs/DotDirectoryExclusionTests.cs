using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.VirtualFs;

public sealed class DotDirectoryExclusionTests
{
    [Theory]
    [InlineData(".git/HEAD", true)]
    [InlineData(".git/objects/pack/pack-abc.pack", true)]
    [InlineData(".hg/store/00manifest.i", true)]
    [InlineData(".svn/wc.db", true)]
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData(".vs/solution.suo", true)]
    [InlineData(".vscode/settings.json", true)]
    [InlineData("erb/common/.git/HEAD", true)]
    [InlineData("resources/.cache/thumb.png", true)]
    [InlineData("..hidden/file.txt", true)]
    [InlineData(".a/file.txt", true)]
    [InlineData(".git/", true)]
    [InlineData(".gitignore", false)]
    [InlineData(".gitmodules", false)]
    [InlineData("erb/.hidden.erb", false)]
    [InlineData("csv/.keep", false)]
    [InlineData("./erb/main.erb", false)]
    [InlineData("../erb/main.erb", false)]
    [InlineData("erb/sub/main.erb", false)]
    [InlineData("", false)]
    public void HasDotDirectorySegment_MatchesOnlyDotPrefixedDirectorySegments(string path, bool expected)
    {
        Assert.Equal(expected, HepPackageWriter.HasDotDirectorySegment(path));
    }

    [Theory]
    [InlineData(".git", true)]
    [InlineData(".vscode", true)]
    [InlineData("erb/common/.git", true)]
    [InlineData("resources/.cache/nested", true)]
    [InlineData("..hidden", true)]
    [InlineData("erb/sub", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("", false)]
    public void IsDotDirectoryPath_MatchesAnyDotPrefixedDirectorySegment(string dirPath, bool expected)
    {
        Assert.Equal(expected, HepPackageWriter.IsDotDirectoryPath(dirPath));
    }

    [Fact]
    public void PhysicalDirectoryVfs_ExcludesAllDotDirectoriesByDefault_AndIncludesWhenOptedIn()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_dotdir_vfs_{Guid.NewGuid():N}");
        try
        {
            CreateSampleProjectWithDotDirectories(workDir);

            // Mark .git as Hidden on Windows to ensure includeDotDirectories: true still discovers hidden directories.
            if (OperatingSystem.IsWindows())
            {
                string gitDir = Path.Combine(workDir, ".git");
                File.SetAttributes(gitDir, File.GetAttributes(gitDir) | FileAttributes.Hidden);
            }

            using (var defaultVfs = new PhysicalDirectoryVfs(workDir))
            {
                Assert.False(defaultVfs.IncludeDotDirectories);
                Assert.True(defaultVfs.FileExists("ERB/Main.erb"));
                Assert.True(defaultVfs.FileExists("CSV/GameBase.csv"));
                Assert.True(defaultVfs.FileExists(".gitignore"));
                Assert.True(defaultVfs.FileExists("resources/.keep"));

                Assert.False(defaultVfs.FileExists(".git/HEAD"));
                Assert.False(defaultVfs.FileExists(".git/objects/pack/data.pack"));
                Assert.False(defaultVfs.FileExists(".hg/requires"));
                Assert.False(defaultVfs.FileExists(".svn/wc.db"));
                Assert.False(defaultVfs.FileExists(".github/workflows/build.yml"));
                Assert.False(defaultVfs.FileExists(".vs/config.xml"));
                Assert.False(defaultVfs.FileExists(".vscode/settings.json"));
                Assert.False(defaultVfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.False(defaultVfs.DirectoryExists(".git"));
                Assert.False(defaultVfs.DirectoryExists(".vscode"));
                Assert.False(defaultVfs.DirectoryExists("ERB/sub/.git"));
            }

            using (var optInVfs = new PhysicalDirectoryVfs(workDir, includeDotDirectories: true))
            {
                Assert.True(optInVfs.IncludeDotDirectories);
                Assert.True(optInVfs.FileExists(".git/HEAD"));
                Assert.True(optInVfs.FileExists(".git/objects/pack/data.pack"));
                Assert.True(optInVfs.FileExists(".hg/requires"));
                Assert.True(optInVfs.FileExists(".svn/wc.db"));
                Assert.True(optInVfs.FileExists(".github/workflows/build.yml"));
                Assert.True(optInVfs.FileExists(".vs/config.xml"));
                Assert.True(optInVfs.FileExists(".vscode/settings.json"));
                Assert.True(optInVfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.True(optInVfs.DirectoryExists(".git"));
                Assert.True(optInVfs.DirectoryExists(".vscode"));
            }
        }
        finally
        {
            ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HepPackageWriter_PackVfsAndCompiledDistributionFilter_RespectIncludeDotDirectories()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_dotdir_pack_{Guid.NewGuid():N}");
        try
        {
            string gameDir = Path.Combine(workDir, "Game");
            CreateSampleProjectWithDotDirectories(gameDir);
            Directory.CreateDirectory(Path.Combine(gameDir, ".empty_dot_dir"));
            Directory.CreateDirectory(Path.Combine(gameDir, "resources", "EMPTY_ASSET_DIR"));

            // 1. PackDirectory default excludes all dot-directories (including empty ones) while keeping normal empty dirs.
            string defaultHep = Path.Combine(workDir, "default.hep");
            HepPackageWriter.PackDirectory(gameDir, defaultHep);
            using (var vfs = new HepArchiveVfs(defaultHep))
            {
                Assert.True(vfs.FileExists("ERB/Main.erb"));
                Assert.True(vfs.FileExists(".gitignore"));
                Assert.True(vfs.DirectoryExists("resources/EMPTY_ASSET_DIR"));
                Assert.False(vfs.FileExists(".git/HEAD"));
                Assert.False(vfs.FileExists(".vscode/settings.json"));
                Assert.False(vfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.False(vfs.DirectoryExists(".empty_dot_dir"));
            }

            // 2. PackDirectory with includeDotDirectories: true preserves dot-directories.
            string optInHep = Path.Combine(workDir, "optin.hep");
            HepPackageWriter.PackDirectory(gameDir, optInHep, includeDotDirectories: true);
            using (var vfs = new HepArchiveVfs(optInHep))
            {
                Assert.True(vfs.FileExists(".git/HEAD"));
                Assert.True(vfs.FileExists(".vscode/settings.json"));
                Assert.True(vfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.True(vfs.DirectoryExists(".empty_dot_dir"));
            }

            // 3. PackVfs from a ZipArchiveVfs containing .git/ strips dot-directories by default!
            string zipPath = Path.Combine(workDir, "source.zip");
            ZipFile.CreateFromDirectory(gameDir, zipPath);
            using (var zipVfs = new ZipArchiveVfs(zipPath))
            {
                using var msDefault = new MemoryStream();
                HepPackageWriter.PackVfs(zipVfs, msDefault);
                msDefault.Position = 0;
                using var hepFromZip = new HepArchiveVfs(msDefault, "from_zip.hep");
                Assert.True(hepFromZip.FileExists("ERB/Main.erb"));
                Assert.False(hepFromZip.FileExists(".git/HEAD"));
                Assert.False(hepFromZip.FileExists(".github/workflows/build.yml"));

                using var msOptIn = new MemoryStream();
                HepPackageWriter.PackVfs(zipVfs, msOptIn, includeDotDirectories: true);
                msOptIn.Position = 0;
                using var hepOptIn = new HepArchiveVfs(msOptIn, "from_zip_optin.hep");
                Assert.True(hepOptIn.FileExists(".git/HEAD"));
                Assert.True(hepOptIn.FileExists(".github/workflows/build.yml"));
            }

            // 4. CreateCompiledDistributionFilter excludes dot-directories by default and allows them when opted in.
            Func<string, bool> defaultFilter = HepPackageWriter.CreateCompiledDistributionFilter();
            Assert.False(defaultFilter(".git/HEAD"));
            Assert.False(defaultFilter(".vscode/settings.json"));
            Assert.False(defaultFilter("resources/.cache/data.bin"));
            Assert.True(defaultFilter("resources/sprite.png"));

            Func<string, bool> optInFilter = HepPackageWriter.CreateCompiledDistributionFilter(includeDotDirectories: true);
            Assert.True(optInFilter(".git/HEAD"));
            Assert.True(optInFilter(".vscode/settings.json"));
            Assert.True(optInFilter("resources/.cache/data.bin"));
            Assert.False(optInFilter("erb/Main.erb"));
        }
        finally
        {
            ForceDeleteDirectory(workDir);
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
            string hyperaDll = Path.Combine(LocateHyperaCliOutputDirectory(), "hypera.dll");

            // Help documents --include-dot-dirs and --include-vcs
            string helpOutput = RunProcess("dotnet", [hyperaDll, "--help"], workDir);
            Assert.Contains("--include-dot-dirs", helpOutput, StringComparison.Ordinal);
            Assert.Contains("--include-vcs", helpOutput, StringComparison.Ordinal);

            // Default pack excludes dot-directories and records IncludeDotDirectories == false in game.heb
            string defaultHep = Path.Combine(workDir, "default.hep");
            RunProcess("dotnet", [hyperaDll, "pack", gameDir, "-o", defaultHep], workDir);
            using (var vfs = new HepArchiveVfs(defaultHep))
            {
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
            RunProcess("dotnet", [hyperaDll, "pack", gameDir, "--compiled-only", "-o", compiledOnlyHep], workDir);
            using (var vfs = new HepArchiveVfs(compiledOnlyHep))
            {
                Assert.True(vfs.FileExists("game.heb"));
                Assert.False(vfs.FileExists("ERB/Main.erb"));
                Assert.False(vfs.FileExists(".git/HEAD"));
                Assert.False(vfs.FileExists(".vscode/settings.json"));
            }

            // --include-dot-dirs includes dot-directories and records IncludeDotDirectories == true in game.heb
            string optInHep = Path.Combine(workDir, "optin.hep");
            RunProcess("dotnet", [hyperaDll, "pack", gameDir, "--include-dot-dirs", "-o", optInHep], workDir);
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
            RunProcess("dotnet", [hyperaDll, "pack", gameDir, "--include-vcs", "-o", aliasHep], workDir);
            using (var vfs = new HepArchiveVfs(aliasHep))
            {
                Assert.True(vfs.FileExists(".git/HEAD"));
                Assert.True(vfs.FileExists(".hg/requires"));
                Assert.True(vfs.FileExists(".svn/wc.db"));
            }

            // compile --include-dot-dirs bakes IncludeDotDirectories == true into standalone .heb
            string hebPath = Path.Combine(workDir, "optin.heb");
            RunProcess("dotnet", [hyperaDll, "compile", gameDir, "--include-dot-dirs", "-o", hebPath], workDir);
            BytecodeModule compiledMod = BytecodeSerializer.Deserialize(File.ReadAllBytes(hebPath));
            Assert.True(compiledMod.CompilerOptions.IncludeDotDirectories);
        }
        finally
        {
            ForceDeleteDirectory(workDir);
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

    private static string LocateHyperaCliOutputDirectory()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string tfm = Path.GetFileName(baseDir);
        string? configDir = Path.GetDirectoryName(baseDir);
        string configName = configDir is not null ? Path.GetFileName(configDir) : "Release";

        DirectoryInfo? dir = new(baseDir);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hypera.slnx")) ||
                Directory.Exists(Path.Combine(dir.FullName, "src", "Hypera.Cli")))
            {
                string matched = Path.Combine(dir.FullName, "src", "Hypera.Cli", "bin", configName, tfm);
                if (File.Exists(Path.Combine(matched, "hypera.dll")))
                {
                    return matched;
                }

                break;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate Hypera.Cli build output relative to '{AppContext.BaseDirectory}'.");
    }

    private static string RunProcess(string fileName, IEnumerable<string> arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000);

        Assert.True(proc.ExitCode == 0, $"Command '{fileName} {string.Join(' ', arguments)}' exited with {proc.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        return stdout;
    }

    private static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(entry, FileAttributes.Normal);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
