using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Data;
using Hypera.VirtualFs;

namespace Hypera.Cli;

/// <summary>
/// Delegates <c>hypera compile</c> and <c>hypera pack</c> directly to <c>Hypera.Core</c>'s authoritative
/// <see cref="ConfigLoader"/>, <see cref="CsvGameDataLoader"/>, and <see cref="ErbProjectCompiler"/> pipeline.
/// </summary>
public static class CliCompilerBridge
{
    public static BytecodeModule CompileDirectory(
        string gameDirectory,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false,
        ReduceArgumentOnLoadFlag? reduceArgumentOnLoadOverride = null,
        bool? skiaRealNumericProfileOverride = null) =>
        CompileDirectoryWithResult(
            gameDirectory,
            useNewRandomOverride,
            includeDotDirectories,
            reduceArgumentOnLoadOverride,
            skiaRealNumericProfileOverride).Module;

    public static CompilationResult CompileDirectoryWithResult(
        string gameDirectory,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false,
        ReduceArgumentOnLoadFlag? reduceArgumentOnLoadOverride = null,
        bool? skiaRealNumericProfileOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        using var vfs = new PhysicalDirectoryVfs(gameDirectory, includeDotDirectories: includeDotDirectories);
        return CompileVfsWithResult(
            vfs,
            useNewRandomOverride,
            includeDotDirectories,
            reduceArgumentOnLoadOverride,
            skiaRealNumericProfileOverride);
    }

    public static BytecodeModule CompileVfs(
        IVirtualFileSystem vfs,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false,
        ReduceArgumentOnLoadFlag? reduceArgumentOnLoadOverride = null,
        bool? skiaRealNumericProfileOverride = null) =>
        CompileVfsWithResult(
            vfs,
            useNewRandomOverride,
            includeDotDirectories,
            reduceArgumentOnLoadOverride,
            skiaRealNumericProfileOverride).Module;

    public static CompilationResult CompileVfsWithResult(
        IVirtualFileSystem vfs,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false,
        ReduceArgumentOnLoadFlag? reduceArgumentOnLoadOverride = null,
        bool? skiaRealNumericProfileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
        Configuration.CompilerOptions compilerOptions = config.CompilerOptions with
        {
            UseNewRandom = useNewRandomOverride ?? config.CompilerOptions.UseNewRandom,
            IncludeDotDirectories = includeDotDirectories || config.CompilerOptions.IncludeDotDirectories,
            ReduceArgumentOnLoad = reduceArgumentOnLoadOverride ?? config.CompilerOptions.ReduceArgumentOnLoad,
            SkiaRealNumericProfile = skiaRealNumericProfileOverride ?? config.CompilerOptions.SkiaRealNumericProfile,
        };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, compilerOptions);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, compilerOptions.IgnoreCase);
        var compiler = new ErbProjectCompiler(compilerOptions, external, config, gameData);
        return compiler.CompileProject(vfs, throwOnError: true);
    }
}
