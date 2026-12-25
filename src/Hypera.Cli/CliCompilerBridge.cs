using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Plugins;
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
        bool? skiaRealNumericProfileOverride = null,
        DisplayWarningFlag? functionNotFoundWarningOverride = null,
        CompilerOptionsOverride? compilerOptionsOverride = null) =>
        CompileDirectoryWithResult(
            gameDirectory,
            useNewRandomOverride,
            includeDotDirectories,
            reduceArgumentOnLoadOverride,
            skiaRealNumericProfileOverride,
            functionNotFoundWarningOverride,
            compilerOptionsOverride).Module;

    public static CompilationResult CompileDirectoryWithResult(
        string gameDirectory,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false,
        ReduceArgumentOnLoadFlag? reduceArgumentOnLoadOverride = null,
        bool? skiaRealNumericProfileOverride = null,
        DisplayWarningFlag? functionNotFoundWarningOverride = null,
        CompilerOptionsOverride? compilerOptionsOverride = null,
        ImmutableArray<PluginInstruction> providedInstructions = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        bool effectiveIncludeDotDirs = includeDotDirectories || (compilerOptionsOverride?.IncludeDotDirectories == true);
        using var vfs = new PhysicalDirectoryVfs(gameDirectory, includeDotDirectories: effectiveIncludeDotDirs);
        return CompileVfsWithResult(
            vfs,
            useNewRandomOverride,
            includeDotDirectories,
            reduceArgumentOnLoadOverride,
            skiaRealNumericProfileOverride,
            functionNotFoundWarningOverride,
            compilerOptionsOverride,
            providedInstructions);
    }

    public static BytecodeModule CompileVfs(
        IVirtualFileSystem vfs,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false,
        ReduceArgumentOnLoadFlag? reduceArgumentOnLoadOverride = null,
        bool? skiaRealNumericProfileOverride = null,
        DisplayWarningFlag? functionNotFoundWarningOverride = null,
        CompilerOptionsOverride? compilerOptionsOverride = null) =>
        CompileVfsWithResult(
            vfs,
            useNewRandomOverride,
            includeDotDirectories,
            reduceArgumentOnLoadOverride,
            skiaRealNumericProfileOverride,
            functionNotFoundWarningOverride,
            compilerOptionsOverride).Module;

    public static CompilationResult CompileVfsWithResult(
        IVirtualFileSystem vfs,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false,
        ReduceArgumentOnLoadFlag? reduceArgumentOnLoadOverride = null,
        bool? skiaRealNumericProfileOverride = null,
        DisplayWarningFlag? functionNotFoundWarningOverride = null,
        CompilerOptionsOverride? compilerOptionsOverride = null,
        ImmutableArray<PluginInstruction> providedInstructions = default)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
        CompilerOptions baseOptions = compilerOptionsOverride is not null
            ? compilerOptionsOverride.ApplyTo(config.CompilerOptions)
            : config.CompilerOptions;
        CompilerOptions compilerOptions = baseOptions with
        {
            UseNewRandom = useNewRandomOverride ?? baseOptions.UseNewRandom,
            IncludeDotDirectories = includeDotDirectories || baseOptions.IncludeDotDirectories,
            ReduceArgumentOnLoad = reduceArgumentOnLoadOverride ?? baseOptions.ReduceArgumentOnLoad,
            FunctionNotFoundWarning = functionNotFoundWarningOverride ?? baseOptions.FunctionNotFoundWarning,
            SkiaRealNumericProfile = skiaRealNumericProfileOverride ?? baseOptions.SkiaRealNumericProfile,
        };
        ConfigLoadResult effectiveConfig = ReferenceEquals(compilerOptions, config.CompilerOptions)
            ? config
            : config with { CompilerOptions = compilerOptions };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, compilerOptions);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, compilerOptions.IgnoreCase);
        var compiler = new ErbProjectCompiler(compilerOptions, external, effectiveConfig, gameData)
        {
            ProvidedInstructions = providedInstructions.IsDefault ? [] : providedInstructions,
        };
        return compiler.CompileProject(vfs, throwOnError: true);
    }
}
