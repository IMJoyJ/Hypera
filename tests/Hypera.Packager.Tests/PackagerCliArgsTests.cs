using System.IO;
using Hypera.Data;
using Xunit;

namespace Hypera.Packager.Tests;

public sealed class PackagerCliArgsTests
{
    [Fact]
    public void Parse_NoArgs_StartsInteractiveGuiWithJapaneseDefault()
    {
        PackagerLaunchOptions opts = PackagerCliArgs.Parse([]);

        Assert.Equal(PackagerLaunchMode.Gui, opts.Mode);
        Assert.False(opts.AutoStartPack);
        Assert.Null(opts.InitialSourceDirectory);
        Assert.Equal("ja", opts.LanguageCode);
        Assert.True(opts.CompiledOnly);
        Assert.True(opts.Compress);
        Assert.False(opts.IncludeDotDirectories);
    }

    [Fact]
    public void Parse_PercentOneDirectory_SetsSourceDefaultOutputAndAutoStartPack()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), "DragDropGame");
        PackagerLaunchOptions opts = PackagerCliArgs.Parse([gameDir]);

        Assert.Equal(PackagerLaunchMode.Gui, opts.Mode);
        Assert.True(opts.AutoStartPack);
        Assert.Equal(Path.GetFullPath(gameDir), opts.InitialSourceDirectory);
        Assert.Equal(PackagerPathHelper.GetDefaultOutputHepPath(gameDir), opts.InitialOutputHepPath);
    }

    [Fact]
    public void Parse_CliPackWithAllOptions_ParsesFlagsCorrectly()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), "CliGame");
        string outHep = Path.Combine(Path.GetTempPath(), "custom.hep");

        PackagerLaunchOptions opts = PackagerCliArgs.Parse([
            "--cli-pack", gameDir,
            "-o", outHep,
            "--no-compress",
            "--no-compiled-only",
            "--new-random",
            "-x", "temp/;debug.log",
            "--lang", "zh-CN",
        ]);

        Assert.Equal(PackagerLaunchMode.CliPack, opts.Mode);
        Assert.Equal(Path.GetFullPath(gameDir), opts.InitialSourceDirectory);
        Assert.Equal(Path.GetFullPath(outHep), opts.InitialOutputHepPath);
        Assert.False(opts.Compress);
        Assert.False(opts.CompiledOnly);
        Assert.Equal(RandomModeOverride.NewRandom, opts.RandomMode);
        Assert.Equal(["temp/", "debug.log"], opts.ExcludePaths);
        Assert.Equal("zh-CN", opts.LanguageCode);
    }

    [Fact]
    public void Parse_ConflictingRandomFlags_ReturnsInvalidCli()
    {
        PackagerLaunchOptions opts = PackagerCliArgs.Parse(["--cli-pack", "game", "--new-random", "--old-random"]);
        Assert.Equal(PackagerLaunchMode.InvalidCli, opts.Mode);
        Assert.NotNull(opts.CliErrorMessage);
    }

    [Theory]
    [InlineData("--include-dot-dirs")]
    [InlineData("--include-vcs")]
    public void Parse_IncludeDotDirsAndAlias_SetsIncludeDotDirectoriesTrue(string flag)
    {
        string gameDir = Path.Combine(Path.GetTempPath(), "DotDirGame");
        PackagerLaunchOptions opts = PackagerCliArgs.Parse(["--cli-pack", gameDir, flag]);
        Assert.Equal(PackagerLaunchMode.CliPack, opts.Mode);
        Assert.True(opts.IncludeDotDirectories);
    }

    [Fact]
    public void Parse_NewCompileTimeConstantFlags_PopulatesCompilerOptionsOverride()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), "ConstantsGame");
        PackagerLaunchOptions opts = PackagerCliArgs.Parse([
            "--cli-pack", gameDir,
            "--reduce-arg-on-load", "yes",
            "--function-not-found=display",
            "--skia-real",
            "--compati-error-line",
            "--use-scoped-var",
            "--include-dot-dirs",
        ]);

        Assert.Equal(PackagerLaunchMode.CliPack, opts.Mode);
        Assert.NotNull(opts.CompilerOptionsOverride);
        Assert.Equal(ReduceArgumentOnLoadFlag.YES, opts.CompilerOptionsOverride!.ReduceArgumentOnLoad);
        Assert.Equal(DisplayWarningFlag.DISPLAY, opts.CompilerOptionsOverride.FunctionNotFoundWarning);
        Assert.True(opts.CompilerOptionsOverride.SkiaRealNumericProfile);
        Assert.True(opts.CompilerOptionsOverride.CompatiErrorLine);
        Assert.True(opts.CompilerOptionsOverride.UseScopedVariableInstruction);
        Assert.True(opts.CompilerOptionsOverride.IncludeDotDirectories);
        Assert.True(opts.IncludeDotDirectories);
    }

    [Fact]
    public void Parse_CompilerOptionsJson_MergesWithCliFlagsTakingPrecedence()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), "JsonGame");
        PackagerLaunchOptions opts = PackagerCliArgs.Parse([
            "--cli-pack", gameDir,
            "--compiler-options-json", "{\"UseNewRandom\":true,\"ReduceArgumentOnLoad\":\"ONCE\",\"CompatiCallEvent\":true,\"SkiaRealNumericProfile\":true}",
            "--old-random",
            "--no-skia-real",
        ]);

        Assert.Equal(PackagerLaunchMode.CliPack, opts.Mode);
        Assert.Equal(RandomModeOverride.OldSfmt, opts.RandomMode);
        Assert.NotNull(opts.CompilerOptionsOverride);
        Assert.False(opts.CompilerOptionsOverride!.UseNewRandom);
        Assert.Equal(ReduceArgumentOnLoadFlag.ONCE, opts.CompilerOptionsOverride.ReduceArgumentOnLoad);
        Assert.True(opts.CompilerOptionsOverride.CompatiCallEvent);
        Assert.False(opts.CompilerOptionsOverride.SkiaRealNumericProfile);
    }

    [Theory]
    [InlineData("--skia-real", "--no-skia-real")]
    [InlineData("--compati-error-line", "--no-compati-error-line")]
    [InlineData("--use-scoped-var", "--no-use-scoped-var")]
    public void Parse_ConflictingBooleanFlags_ReturnsInvalidCli(string first, string second)
    {
        PackagerLaunchOptions opts = PackagerCliArgs.Parse(["--cli-pack", "game", first, second]);
        Assert.Equal(PackagerLaunchMode.InvalidCli, opts.Mode);
        Assert.NotNull(opts.CliErrorMessage);
    }

    [Theory]
    [InlineData("--reduce-arg-on-load", "bogus")]
    [InlineData("--function-not-found", "bogus")]
    [InlineData("--compiler-options-json", "{invalid-json")]
    public void Parse_InvalidOptionValues_ReturnsInvalidCli(string flag, string badValue)
    {
        PackagerLaunchOptions opts = PackagerCliArgs.Parse(["--cli-pack", "game", flag, badValue]);
        Assert.Equal(PackagerLaunchMode.InvalidCli, opts.Mode);
        Assert.NotNull(opts.CliErrorMessage);
    }
}
