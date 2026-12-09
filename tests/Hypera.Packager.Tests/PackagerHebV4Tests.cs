using System.IO;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Packager.Tests;

public sealed class PackagerHebV4Tests : IDisposable
{
    private readonly string _tempRoot;

    public PackagerHebV4Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"hypera_packager_v4_{Guid.NewGuid():N}");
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
    public void ExecutePack_ZeroErbDirectory_EmitsNoGameHebAndIncludesPrebuiltBytecodeFalse()
    {
        string gameDir = Path.Combine(_tempRoot, "ZeroErbGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resources"));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "タイトル,ZeroErbPackager\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(gameDir, "resources", "notes.txt"), "asset only", Encoding.UTF8);

        string outHep = Path.Combine(_tempRoot, "ZeroErbGame.hep");
        PackResult result = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: outHep,
            CompiledOnly: true,
            Compress: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(result.IncludesPrebuiltBytecode);
        Assert.Equal(0, result.FunctionCount);
        Assert.Equal(0, result.InstructionCount);

        using var archive = new HepArchiveVfs(outHep);
        Assert.Equal(HepHeaderV2.CurrentVersion, archive.FormatVersion);
        Assert.False(archive.HasPrebuiltBytecode);
        Assert.False(archive.HeaderV2!.Value.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode));
        Assert.False(archive.FileExists("game.heb"));
        Assert.True(archive.FileExists("resources/notes.txt"));
    }

    [Theory]
    [InlineData("--profile", "debug-unoptimized", BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData("--profile", "o0", BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData("--profile", "debug", BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData("--profile", "debug-optimized", BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData("--profile", "o1", BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData("--profile", "release", BytecodeOptimizationProfile.Release)]
    public void PackagerCliArgs_ProfileOptionAndAliases_ParseCorrectly(
        string flag,
        string value,
        BytecodeOptimizationProfile expected)
    {
        PackagerLaunchOptions opts = PackagerCliArgs.Parse(["--cli-pack", "game", flag, value]);
        Assert.Equal(PackagerLaunchMode.CliPack, opts.Mode);
        Assert.NotNull(opts.CompilerOptionsOverride);
        Assert.Equal(expected, opts.CompilerOptionsOverride!.OptimizationProfile);
    }

    [Fact]
    public void PackagerCliArgs_ShorthandsOptInFlagsAndJsonPrecedence_ParseCorrectly()
    {
        PackagerLaunchOptions o0 = PackagerCliArgs.Parse([
            "--cli-pack", "game",
            "--debug-unoptimized",
            "--no-strip-debug-statements",
            "--no-adce-elide-bounds-checks",
            "--no-force-discard-dead-arg-params",
            "--compact-instructions",
        ]);
        Assert.Equal(PackagerLaunchMode.CliPack, o0.Mode);
        Assert.Equal(BytecodeOptimizationProfile.DebugUnoptimized, o0.CompilerOptionsOverride!.OptimizationProfile);
        Assert.False(o0.CompilerOptionsOverride.StripDebugStatements);
        Assert.False(o0.CompilerOptionsOverride.AdceElideBoundsChecks);
        Assert.False(o0.CompilerOptionsOverride.ForceDiscardDeadArgParams);
        Assert.True(o0.CompilerOptionsOverride.CompactInstructions);

        PackagerLaunchOptions rel = PackagerCliArgs.Parse([
            "--cli-pack", "game",
            "--compiler-options-json", "{\"OptimizationProfile\":\"DebugUnoptimized\",\"CompactInstructions\":true,\"StripDebugStatements\":false}",
            "--release",
            "--strip-debug-statements",
            "--adce-elide-bounds-checks",
            "--force-discard-dead-arg-params",
            "--no-compact-instructions",
        ]);
        Assert.Equal(PackagerLaunchMode.CliPack, rel.Mode);
        Assert.Equal(BytecodeOptimizationProfile.Release, rel.CompilerOptionsOverride!.OptimizationProfile);
        Assert.True(rel.CompilerOptionsOverride.StripDebugStatements);
        Assert.True(rel.CompilerOptionsOverride.AdceElideBoundsChecks);
        Assert.True(rel.CompilerOptionsOverride.ForceDiscardDeadArgParams);
        Assert.False(rel.CompilerOptionsOverride.CompactInstructions);
    }

    [Theory]
    [InlineData("--debug-unoptimized", "--release")]
    [InlineData("--profile=debug", "--release")]
    [InlineData("--profile=o0", "--profile=release")]
    [InlineData("--strip-debug-statements", "--no-strip-debug-statements")]
    [InlineData("--adce-elide-bounds-checks", "--no-adce-elide-bounds-checks")]
    [InlineData("--force-discard-dead-arg-params", "--no-force-discard-dead-arg-params")]
    [InlineData("--compact-instructions", "--no-compact-instructions")]
    public void PackagerCliArgs_ConflictingOptimizationFlags_ReturnInvalidCli(string first, string second)
    {
        PackagerLaunchOptions opts = PackagerCliArgs.Parse(["--cli-pack", "game", first, second]);
        Assert.Equal(PackagerLaunchMode.InvalidCli, opts.Mode);
        Assert.NotNull(opts.CliErrorMessage);
    }

    [Fact]
    public void PackagerCliArgs_InvalidOrMissingProfileValue_ReturnsInvalidCli()
    {
        Assert.Equal(PackagerLaunchMode.InvalidCli, PackagerCliArgs.Parse(["--cli-pack", "game", "--profile"]).Mode);
        Assert.Equal(PackagerLaunchMode.InvalidCli, PackagerCliArgs.Parse(["--cli-pack", "game", "--profile", "turbo"]).Mode);
        Assert.Equal(PackagerLaunchMode.InvalidCli, PackagerCliArgs.Parse(["--cli-pack", "game", "--profile="]).Mode);
    }

    [Fact]
    public void ExecutePack_ThreeOptimizationProfiles_ProduceExpectedHebV4ModuleFlags()
    {
        string gameDir = Path.Combine(_tempRoot, "ProfileGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "タイトル,ProfilePackager\n", Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(gameDir, "ERB", "Title.erb"),
            "@SYSTEM_TITLE\nDEBUGPRINTL trace\nPRINTL Hello\nQUIT\n",
            Encoding.UTF8);

        // 1. DebugUnoptimized (O0)
        string o0Hep = Path.Combine(_tempRoot, "o0.hep");
        PackResult o0Res = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: o0Hep,
            CompilerOptionsOverride: new CompilerOptionsOverride
            {
                OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized,
            }));
        Assert.True(o0Res.Success, o0Res.ErrorMessage);
        using (var vfs = new HepArchiveVfs(o0Hep))
        using (Stream s = vfs.OpenRead("game.heb"))
        {
            BytecodeModule mod = BytecodeSerializer.Deserialize(s);
            Assert.Equal(BytecodeModuleHeader.CurrentVersion, mod.Header.Version);
            Assert.Equal(BytecodeOptimizationProfile.DebugUnoptimized, mod.CompilerOptions.OptimizationProfile);
            Assert.False(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsOptimized));
            Assert.False(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsReleaseBuild));
            Assert.False(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));
            Assert.True(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.HasLineSourceMap));
        }

        // 2. DebugOptimized (default)
        string o1Hep = Path.Combine(_tempRoot, "o1.hep");
        PackResult o1Res = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: o1Hep,
            CompilerOptionsOverride: new CompilerOptionsOverride
            {
                OptimizationProfile = BytecodeOptimizationProfile.DebugOptimized,
            }));
        Assert.True(o1Res.Success, o1Res.ErrorMessage);
        using (var vfs = new HepArchiveVfs(o1Hep))
        using (Stream s = vfs.OpenRead("game.heb"))
        {
            BytecodeModule mod = BytecodeSerializer.Deserialize(s);
            Assert.Equal(BytecodeModuleHeader.CurrentVersion, mod.Header.Version);
            Assert.True(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsOptimized));
            Assert.False(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsReleaseBuild));
            Assert.True(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));
            Assert.True(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.HasLineSourceMap));
        }

        // 3. Release + StripDebugStatements + CompactInstructions=false
        string relHep = Path.Combine(_tempRoot, "release.hep");
        PackResult relRes = PackagerService.ExecutePack(new PackRequest(
            SourceDirectory: gameDir,
            OutputHepPath: relHep,
            CompilerOptionsOverride: new CompilerOptionsOverride
            {
                OptimizationProfile = BytecodeOptimizationProfile.Release,
                StripDebugStatements = true,
                CompactInstructions = false,
            }));
        Assert.True(relRes.Success, relRes.ErrorMessage);
        using (var vfs = new HepArchiveVfs(relHep))
        using (Stream s = vfs.OpenRead("game.heb"))
        {
            BytecodeModule mod = BytecodeSerializer.Deserialize(s);
            Assert.Equal(BytecodeModuleHeader.CurrentVersion, mod.Header.Version);
            Assert.True(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsReleaseBuild));
            Assert.True(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsOptimized));
            Assert.False(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.HasLineSourceMap));
            Assert.False(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));
            Assert.True(mod.ModuleFlags.HasFlag(BytecodeModuleFlags.DebugStatementsStripped));
        }
    }

    [Fact]
    public void PackagerService_SoftLimitWarnings_FormatWithCompressionRatioInAllLanguages()
    {
        IReadOnlyList<PackSoftLimitWarning> warnings = PackagerService.EvaluateSoftLimitWarnings(
            BytecodeModule.Empty,
            uncompressedHebBytes: 512L * 1024,
            compressedHebBytes: 64L * 1024,
            maxSingleEntryUncompressedBytes: 256L * 1024,
            maxInstructionCount: -1,
            maxStaticVariableCount: -1);
        Assert.Equal(3, warnings.Count);

        var result = new PackResult(
            Success: true,
            SourceDirectory: "src",
            OutputHepPath: "out.hep",
            EntryCount: 1,
            OutputSizeBytes: 64 * 1024,
            FunctionCount: 1,
            InstructionCount: 1,
            IncludesPrebuiltBytecode: true,
            WarningCount: 0,
            ErrorCount: 0,
            Diagnostics: [],
            SoftLimitWarnings: warnings);

        foreach (string lang in new[] { "ja", "zh-CN", "en" })
        {
            string formatted = DiagnosticFormatter.FormatResult(result, lang);
            Assert.Contains(PackagerStrings.Get(lang, "SummarySoftLimitWarningsHeader"), formatted, StringComparison.Ordinal);
            Assert.Contains("game.heb", formatted, StringComparison.Ordinal);
            Assert.Contains("8.00x", formatted, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PackagerStringsAndHelp_UseZstdInsteadOfDeflate()
    {
        foreach (string lang in new[] { "ja", "zh-CN", "en" })
        {
            foreach (string key in PackagerStrings.AllKeys)
            {
                string value = PackagerStrings.Get(lang, key);
                Assert.DoesNotContain("Deflate", value, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Contains("Zstd", PackagerStrings.Get(lang, "CompressLabel"), StringComparison.Ordinal);
            Assert.Contains("Zstd", PackagerStrings.Get(lang, "CompressTooltip"), StringComparison.Ordinal);
        }

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exitCode = Program.ExecuteNonGui(new PackagerLaunchOptions(PackagerLaunchMode.ShowHelp), stdout, stderr);
        Assert.Equal(0, exitCode);
        string help = stdout.ToString();
        Assert.Contains("Zstd", help, StringComparison.Ordinal);
        Assert.DoesNotContain("Deflate", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--profile", help, StringComparison.Ordinal);
        Assert.Contains("--strip-debug-statements", help, StringComparison.Ordinal);
        Assert.Contains("--compact-instructions", help, StringComparison.Ordinal);
    }
}
