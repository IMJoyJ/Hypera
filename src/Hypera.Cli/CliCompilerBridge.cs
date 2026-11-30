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
        bool includeDotDirectories = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        using var vfs = new PhysicalDirectoryVfs(gameDirectory, includeDotDirectories: includeDotDirectories);
        return CompileVfs(vfs, useNewRandomOverride, includeDotDirectories);
    }

    public static BytecodeModule CompileVfs(
        IVirtualFileSystem vfs,
        bool? useNewRandomOverride = null,
        bool includeDotDirectories = false)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
        Configuration.CompilerOptions compilerOptions = config.CompilerOptions with
        {
            UseNewRandom = useNewRandomOverride ?? config.CompilerOptions.UseNewRandom,
            IncludeDotDirectories = includeDotDirectories || config.CompilerOptions.IncludeDotDirectories,
        };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, compilerOptions);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, compilerOptions.IgnoreCase);
        var compiler = new ErbProjectCompiler(compilerOptions, external);
        return compiler.CompileProject(vfs, throwOnError: true).Module;
    }
}
