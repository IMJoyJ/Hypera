using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Database.Sqlite;
using Hypera.Diagnostics;
using Hypera.Input.Models;
using Hypera.Localization;
using Hypera.Network;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;

namespace Hypera.Cli;

public static class Program
{
    private static readonly JsonSerializerOptions StrictOverrideJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };
    public static int Main(string[] args)
    {
        // Self-detect YU-RIS style HYPRBNDL trailer appended to the running executable (e.g., Game.exe).
        string? processPath = Environment.ProcessPath;
        if (SingleFileBundler.TryDetectTrailer(processPath, out BundleTrailer trailer) && processPath is not null)
        {
            return RunBundledExecutable(processPath, trailer, args);
        }

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        if (args[0] is "-v" or "--version" or "version")
        {
            Console.WriteLine($"hypera {GetVersionString()}");
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] commandArgs = args[1..];

        return command switch
        {
            "run" => HandleRun(commandArgs),
            "replay" => CliReplayCommand.Handle(commandArgs),
            "compile" => HandleCompile(commandArgs),
            "pack" => HandlePack(commandArgs),
            "bundle" => HandleBundle(commandArgs),
            "plugin" => CliPluginCommand.Handle(commandArgs),
            _ => ReportUnknownCommand(command),
        };
    }

    private static int RunBundledExecutable(string exePath, BundleTrailer trailer, string[] args)
    {
        if (!TryParseRunFlags(
                args,
                out string? headlessFramesDir,
                out List<string> inputs,
                out KeyboardInputMode? inputModeOverride,
                out bool allowLargePackage,
                out int decodeParallelism,
                out _,
                out _,
                out _,
                out CliPluginRunOptions pluginOptions,
                out string? flagError))
        {
            Console.Error.WriteLine($"[hypera] {flagError}");
            return 2;
        }

        if (!CliPluginCommand.TryBuildPluginPolicy(pluginOptions, out PluginPolicy pluginPolicy, out string? policyError))
        {
            Console.Error.WriteLine($"[hypera] {policyError}");
            return 1;
        }

        string baseDir = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory;
        string localPluginsDir = Path.Combine(baseDir, "plugins");
        if (Directory.Exists(localPluginsDir) &&
            !pluginOptions.PluginDirectories.Any(d => string.Equals(Path.GetFullPath(d), Path.GetFullPath(localPluginsDir), StringComparison.OrdinalIgnoreCase)))
        {
            pluginOptions.PluginDirectories.Add(localPluginsDir);
        }

        InputPreferences inputPreferences = CliInputPreferencesStore.LoadForDirectory(
            baseDir,
            AppContext.BaseDirectory,
            inputModeOverride);
        UndoPreference? undoPreference = CliInputPreferencesStore.LoadUndoPreferenceForDirectory(
            baseDir,
            AppContext.BaseDirectory);
        (HepReadOptions hepReadOptions, BytecodeReadOptions bytecodeReadOptions) =
            ResourceLimitPromptHelper.CreateReadOptions(allowLargePackage, decodeParallelism);

        try
        {
            using MemoryStream payloadStream = SingleFileBundler.ExtractPayloadToMemory(exePath, trailer);
            using var host = new AnsiConsoleHost(
                headlessFramesDir: headlessFramesDir,
                scriptedInputs: inputs,
                inputPreferences: inputPreferences);

            if (trailer.PayloadKind == BundlePayloadKind.Heb)
            {
                BytecodeModule module = HebBinaryCodec.Read(payloadStream, bytecodeReadOptions);
                using var vfs = new PhysicalDirectoryVfs(baseDir);
                if (!CliPluginCommand.TryResolveForVfs(
                        vfs,
                        baseDir,
                        pluginOptions,
                        pluginPolicy,
                        persistSettings: true,
                        out PluginCatalog catalog,
                        out PluginResolution resolution,
                        out string? resolveError))
                {
                    Console.Error.WriteLine($"[hypera] {resolveError}");
                    return 1;
                }

                CliPluginCommand.ReportPluginDiagnostics(catalog, resolution, Console.Error);
                using HyperaGameHost gameHost = HyperaGameHost.LoadFromVfs(
                    vfs,
                    ownsVfs: false,
                    options: CreateCliLoadOptions(
                        hepReadOptions,
                        bytecodeReadOptions,
                        plugins: resolution.Packages,
                        pluginPolicy: pluginPolicy,
                        declarePluginInstructions: pluginOptions.DeclarePluginInstructions),
                    preloadedModule: module);
                if (pluginOptions.PrintPluginReport)
                {
                    Console.WriteLine(gameHost.Binding.ToText(HyperaLocalizer.Default));
                }

                ApplyUndoPreferenceIfPresent(gameHost.Engine, undoPreference);
                return host.RunHost(gameHost);
            }

            if (trailer.PayloadKind == BundlePayloadKind.Hep)
            {
                var vfs = new HepArchiveVfs(payloadStream, exePath, leaveOpen: true, options: hepReadOptions);
                try
                {
                    if (!CliPluginCommand.TryResolveForVfs(
                            vfs,
                            baseDir,
                            pluginOptions,
                            pluginPolicy,
                            persistSettings: true,
                            out PluginCatalog catalog,
                            out PluginResolution resolution,
                            out string? resolveError))
                    {
                        vfs.Dispose();
                        Console.Error.WriteLine($"[hypera] {resolveError}");
                        return 1;
                    }

                    CliPluginCommand.ReportPluginDiagnostics(catalog, resolution, Console.Error);
                    using PluginNetwork? bundledNetwork = pluginOptions.AllowPluginNetwork
                        ? new PluginNetwork(new PluginNetworkOptions
                        {
                            Guard = pluginOptions.PublicOnlyPluginNetwork ? NetworkGuard.PublicOnly : NetworkGuard.Desktop,
                        })
                        : null;
                    string bundledSaveDir = baseDir;
                    PluginConfigValues bundledCfg = PluginConfigValues.Empty;
                    _ = CliPluginCommand.TryLoadPluginConfigValues(pluginOptions, bundledSaveDir, out bundledCfg, out _);
                    var bundledStorage = new WritableSaveDirectory(bundledSaveDir);
                    using HyperaGameHost gameHost = HyperaGameHost.LoadFromVfs(
                        vfs,
                        ownsVfs: true,
                        options: CreateCliLoadOptions(
                            hepReadOptions,
                            bytecodeReadOptions,
                            plugins: resolution.Packages,
                            pluginPolicy: pluginPolicy,
                            declarePluginInstructions: pluginOptions.DeclarePluginInstructions,
                            pluginConfig: bundledCfg,
                            capabilities: new PluginCapabilities
                            {
                                Network = bundledNetwork?.For((pid, key) => pluginOptions.PluginSecrets.GetValueOrDefault((pid, key))),
                                Storage = new PluginFileStorage(bundledStorage),
                            },
                            writableStorage: bundledStorage));
                    if (pluginOptions.PrintPluginReport)
                    {
                        Console.WriteLine(gameHost.Binding.ToText(HyperaLocalizer.Default));
                    }

                    ApplyUndoPreferenceIfPresent(gameHost.Engine, undoPreference);
                    return host.RunHost(gameHost);
                }
                catch
                {
                    vfs.Dispose();
                    throw;
                }
            }

            Console.Error.WriteLine("[hypera] Embedded HYPRBNDL payload is neither .heb nor .hep.");
            return 1;
        }
        catch (EmueraCompileException ex)
        {
            return ReportCompileDiagnostics(ex);
        }
        catch (Exception ex) when (IsHandledRuntimeException(ex))
        {
            return ReportRuntimeFailure(ex);
        }
    }

    private static HyperaGameLoadOptions CreateCliLoadOptions(
        HepReadOptions? hepReadOptions = null,
        BytecodeReadOptions? bytecodeReadOptions = null,
        long? randomSeed = null,
        ImmutableArray<PluginPackage> plugins = default,
        PluginPolicy? pluginPolicy = null,
        bool declarePluginInstructions = false,
        PluginConfigValues? pluginConfig = null,
        PluginCapabilities? capabilities = null,
        IWritableUserStorage? writableStorage = null) => new()
    {
        DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
        HepReadOptions = hepReadOptions,
        BytecodeReadOptions = bytecodeReadOptions,
        RandomSeed = randomSeed,
        Plugins = plugins.IsDefault ? [] : plugins,
        PluginPolicy = pluginPolicy,
        DeclarePluginInstructions = declarePluginInstructions,
        PluginConfig = pluginConfig,
        Capabilities = capabilities,
        WritableStorage = writableStorage,
        HostEnvironment = new HyperaEnvironment(
            "cli",
            PluginsAllowed: pluginPolicy?.AllowPlugins ?? true,
            NetworkAllowed: capabilities?.Network is not null),
    };

    private static int HandleRun(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera run <game-directory-or-heb-or-hep-or-zip> [--headless-frames <dir>] [--input-mode <legacy|modern>] [--seed <long>] [--record-replay <out.hrp>] [--keyframe-interval <N>] [--allow-large-package] [--decode-parallelism <N>] [--plugins-dir <dir>]... [--no-plugins] [--no-shipped-plugins] [--declare-plugin-instructions] [--strict-plugin-conflicts] [--require-verified-plugins] [--trust-bundle <json> --trust-root-key <pub>...] [--plugin-settings <plugins.json>] [--print-plugin-report]");
            return 2;
        }

        string targetPath = args[0];
        if (!File.Exists(targetPath) && !Directory.Exists(targetPath))
        {
            Console.Error.WriteLine($"[hypera] Target not found: '{targetPath}'.");
            return 2;
        }

        if (!TryParseRunFlags(
                args[1..],
                out string? headlessFramesDir,
                out List<string> inputs,
                out KeyboardInputMode? inputModeOverride,
                out bool allowLargePackage,
                out int decodeParallelism,
                out long? randomSeed,
                out string? recordReplayPath,
                out int keyframeInterval,
                out CliPluginRunOptions pluginOptions,
                out string? flagError))
        {
            Console.Error.WriteLine($"[hypera] {flagError}");
            return 2;
        }

        if (!CliPluginCommand.TryBuildPluginPolicy(pluginOptions, out PluginPolicy pluginPolicy, out string? policyError))
        {
            Console.Error.WriteLine($"[hypera] {policyError}");
            return 1;
        }

        (HepReadOptions hepReadOptions, BytecodeReadOptions bytecodeReadOptions) =
            ResourceLimitPromptHelper.CreateReadOptions(allowLargePackage, decodeParallelism);

        try
        {
            string fullTargetPath = Path.GetFullPath(targetPath);
            bool isHebFile = File.Exists(fullTargetPath) &&
                Path.GetExtension(fullTargetPath).Equals(".heb", StringComparison.OrdinalIgnoreCase);

            string cliSaveDir = Directory.Exists(fullTargetPath)
                ? fullTargetPath
                : (Path.GetDirectoryName(fullTargetPath) ?? Environment.CurrentDirectory);

            if (!CliPluginCommand.TryLoadPluginConfigValues(pluginOptions, cliSaveDir, out PluginConfigValues pluginConfigValues, out string? cfgError))
            {
                Console.Error.WriteLine($"[hypera] {cfgError}");
                return 1;
            }

            using PluginNetwork? cliNetwork = pluginOptions.AllowPluginNetwork
                ? new PluginNetwork(new PluginNetworkOptions
                {
                    Guard = pluginOptions.PublicOnlyPluginNetwork ? NetworkGuard.PublicOnly : NetworkGuard.Desktop,
                })
                : null;
            var cliWritableStorage = new WritableSaveDirectory(cliSaveDir);
            var cliCapabilities = new PluginCapabilities
            {
                Network = cliNetwork?.For((pid, key) => pluginOptions.PluginSecrets.GetValueOrDefault((pid, key))),
                Storage = new PluginFileStorage(cliWritableStorage),
            };

            HyperaGameHost gameHost;
            if (isHebFile)
            {
                string parentDir = Path.GetDirectoryName(fullTargetPath) ?? Environment.CurrentDirectory;
                using var scanVfs = new PhysicalDirectoryVfs(parentDir);
                if (!CliPluginCommand.TryResolveForVfs(
                        scanVfs,
                        parentDir,
                        pluginOptions,
                        pluginPolicy,
                        persistSettings: true,
                        out PluginCatalog catalog,
                        out PluginResolution resolution,
                        out string? resolveError))
                {
                    Console.Error.WriteLine($"[hypera] {resolveError}");
                    return 1;
                }

                CliPluginCommand.ReportPluginDiagnostics(catalog, resolution, Console.Error);
                gameHost = HyperaGameHost.LoadFromHebFile(
                    fullTargetPath,
                    CreateCliLoadOptions(
                        hepReadOptions,
                        bytecodeReadOptions,
                        randomSeed,
                        resolution.Packages,
                        pluginPolicy,
                        pluginOptions.DeclarePluginInstructions,
                        pluginConfigValues,
                        cliCapabilities,
                        cliWritableStorage));
            }
            else
            {
                IVirtualFileSystem vfs = CliPluginCommand.OpenTargetVfs(fullTargetPath, hepReadOptions, out string? defaultConfigDir);
                try
                {
                    if (!CliPluginCommand.TryResolveForVfs(
                            vfs,
                            defaultConfigDir,
                            pluginOptions,
                            pluginPolicy,
                            persistSettings: true,
                            out PluginCatalog catalog,
                            out PluginResolution resolution,
                            out string? resolveError))
                    {
                        vfs.Dispose();
                        Console.Error.WriteLine($"[hypera] {resolveError}");
                        return 1;
                    }

                    CliPluginCommand.ReportPluginDiagnostics(catalog, resolution, Console.Error);
                    gameHost = HyperaGameHost.LoadFromVfs(
                        vfs,
                        ownsVfs: true,
                        options: CreateCliLoadOptions(
                            hepReadOptions,
                            bytecodeReadOptions,
                            randomSeed,
                            resolution.Packages,
                            pluginPolicy,
                            pluginOptions.DeclarePluginInstructions,
                            pluginConfigValues,
                            cliCapabilities,
                            cliWritableStorage));
                }
                catch
                {
                    vfs.Dispose();
                    throw;
                }
            }

            using (gameHost)
            {
                if (pluginOptions.PrintPluginReport)
                {
                    Console.WriteLine(gameHost.Binding.ToText(HyperaLocalizer.Default));
                }

                string? preferredConfigDir = ResolvePreferredConfigDirectory(targetPath, gameHost);
                InputPreferences inputPreferences = CliInputPreferencesStore.LoadForDirectory(
                    preferredConfigDir,
                    AppContext.BaseDirectory,
                    inputModeOverride);
                UndoPreference? undoPreference = CliInputPreferencesStore.LoadUndoPreferenceForDirectory(
                    preferredConfigDir,
                    AppContext.BaseDirectory);
                ApplyUndoPreferenceIfPresent(gameHost.Engine, undoPreference);

                using ReplayRecorder? recorder = !string.IsNullOrWhiteSpace(recordReplayPath)
                    ? new ReplayRecorder(
                        gameHost.Engine,
                        new ReplayRecordingOptions
                        {
                            CaptureFromCurrentState = false,
                            KeyframeIntervalInputs = keyframeInterval,
                        })
                    : null;

                if (recorder is not null && gameHost.Engine.IsAtCleanInitialState)
                {
                    gameHost.Engine.StartSystemFlow();
                }

                using var host = new AnsiConsoleHost(
                    headlessFramesDir: headlessFramesDir,
                    scriptedInputs: inputs,
                    inputPreferences: inputPreferences);
                int exitCode = host.RunHost(gameHost);

                if (recorder is not null && !string.IsNullOrWhiteSpace(recordReplayPath))
                {
                    recorder.Stop();
                    recorder.SaveToFile(recordReplayPath);
                    Console.WriteLine($"[hypera] Saved deterministic replay to '{Path.GetFullPath(recordReplayPath)}' ({recorder.InputEventCount} inputs, {recorder.EventCount} events, {recorder.KeyframeCount} keyframes).");
                }

                return exitCode;
            }
        }
        catch (EmueraCompileException ex)
        {
            return ReportCompileDiagnostics(ex);
        }
        catch (Exception ex) when (IsHandledRuntimeException(ex))
        {
            return ReportRuntimeFailure(ex);
        }
    }

    private static string? ResolvePreferredConfigDirectory(string targetPath, HyperaGameHost gameHost)
    {
        if (!string.IsNullOrWhiteSpace(gameHost.SaveDirectory?.RootDirectory))
        {
            return gameHost.SaveDirectory.RootDirectory;
        }

        string fullPath = Path.GetFullPath(targetPath);
        return Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
    }

    private static void ApplyUndoPreferenceIfPresent(EmueraEngine engine, UndoPreference? undoPreference)
    {
        if (undoPreference is not null)
        {
            engine.MaxUndoSteps = undoPreference.NormalizedMaxSteps;
        }
    }

    private static int HandleCompile(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera compile <game-directory> [-o <output.heb>] [--profile <debug-unoptimized|debug|release>] [--debug-unoptimized|--release] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--new-random|--old-random] [--reduce-arg-on-load <no|once|yes>] [--function-not-found <ignore|later|once|display>] [--skia-real|--no-skia-real] [--compati-error-line|--no-compati-error-line] [--include-dot-dirs] [--compiler-options-json <json>]");
            return 2;
        }

        string sourceDir = args[0];
        if (!Directory.Exists(sourceDir))
        {
            Console.Error.WriteLine($"[hypera] Directory not found: '{sourceDir}'.");
            return 2;
        }

        string[] flagArgs = args[1..];
        if (!TryParseRandomModeOverride(flagArgs, out bool? useNewRandomOverride, out string? randomModeError))
        {
            Console.Error.WriteLine($"[hypera] {randomModeError}");
            return 2;
        }

        if (!TryParseReduceArgOnLoadOverride(flagArgs, out ReduceArgumentOnLoadFlag? reduceArgOverride, out string? reduceArgError))
        {
            Console.Error.WriteLine($"[hypera] {reduceArgError}");
            return 2;
        }

        if (!TryParseFunctionNotFoundWarningOverride(flagArgs, out DisplayWarningFlag? fnNotFoundOverride, out string? fnNotFoundError))
        {
            Console.Error.WriteLine($"[hypera] {fnNotFoundError}");
            return 2;
        }

        if (!TryParseSkiaRealOverride(flagArgs, out bool? skiaRealOverride, out string? skiaRealError))
        {
            Console.Error.WriteLine($"[hypera] {skiaRealError}");
            return 2;
        }

        if (!TryParseCompatiErrorLineOverride(flagArgs, out bool? compatiErrorLineOverride, out string? compatiErrorLineError))
        {
            Console.Error.WriteLine($"[hypera] {compatiErrorLineError}");
            return 2;
        }

        if (!TryParseOptimizationOverrides(
                flagArgs,
                out BytecodeOptimizationProfile? optimizationProfileOverride,
                out bool? stripDebugStatementsOverride,
                out bool? adceElideBoundsChecksOverride,
                out bool? forceDiscardDeadArgParamsOverride,
                out bool? compactInstructionsOverride,
                out string? optimizationError))
        {
            Console.Error.WriteLine($"[hypera] {optimizationError}");
            return 2;
        }

        if (!TryParseCompilerOptionsJson(flagArgs, out CompilerOptionsOverride? jsonOverride, out string? jsonError))
        {
            Console.Error.WriteLine($"[hypera] {jsonError}");
            return 2;
        }

        CompilerOptionsOverride? mergedOverride = MergeExtraOverrides(
            jsonOverride,
            compatiErrorLineOverride,
            optimizationProfileOverride,
            stripDebugStatementsOverride,
            adceElideBoundsChecksOverride,
            forceDiscardDeadArgParamsOverride,
            compactInstructionsOverride);
        bool includeDotDirs = HasIncludeDotDirsFlag(flagArgs);
        string outputPath = ParseOptionValue(flagArgs, "-o", "--output")
            ?? Path.Combine(Path.GetFullPath(sourceDir), "game.heb");

        try
        {
            CompilationResult compilation = CliCompilerBridge.CompileDirectoryWithResult(
                sourceDir,
                useNewRandomOverride,
                includeDotDirs,
                reduceArgOverride,
                skiaRealOverride,
                fnNotFoundOverride,
                mergedOverride);

            BytecodeModule module = compilation.Module;
            int warningCount = compilation.Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);

            string? outDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                HebBinaryCodec.Write(fs, module);
            }

            Console.WriteLine($"[hypera] Compiled {module.Functions.Length} functions ({module.Instructions.Length} instructions, {warningCount} warning(s)) -> '{outputPath}'.");
            ReportInfoDiagnostics(compilation.Diagnostics);
            return 0;
        }
        catch (EmueraCompileException ex)
        {
            return ReportCompileDiagnostics(ex);
        }
        catch (Exception ex) when (IsHandledRuntimeException(ex))
        {
            return ReportRuntimeFailure(ex);
        }
    }

    private static int HandlePack(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera pack <game-directory> [-o <output.hep>] [--no-compress] [--compiled-only] [--profile <debug-unoptimized|debug|release>] [--debug-unoptimized|--release] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--new-random|--old-random] [--reduce-arg-on-load <no|once|yes>] [--function-not-found <ignore|later|once|display>] [--skia-real|--no-skia-real] [--compati-error-line|--no-compati-error-line] [--include-dot-dirs] [--compiler-options-json <json>] [--exclude <path>]...");
            return 2;
        }

        string sourceDir = args[0];
        if (!Directory.Exists(sourceDir))
        {
            Console.Error.WriteLine($"[hypera] Directory not found: '{sourceDir}'.");
            return 2;
        }

        string[] flagArgs = args[1..];
        if (!TryParseRandomModeOverride(flagArgs, out bool? useNewRandomOverride, out string? randomModeError))
        {
            Console.Error.WriteLine($"[hypera] {randomModeError}");
            return 2;
        }

        if (!TryParseReduceArgOnLoadOverride(flagArgs, out ReduceArgumentOnLoadFlag? reduceArgOverride, out string? reduceArgError))
        {
            Console.Error.WriteLine($"[hypera] {reduceArgError}");
            return 2;
        }

        if (!TryParseFunctionNotFoundWarningOverride(flagArgs, out DisplayWarningFlag? fnNotFoundOverride, out string? fnNotFoundError))
        {
            Console.Error.WriteLine($"[hypera] {fnNotFoundError}");
            return 2;
        }

        if (!TryParseSkiaRealOverride(flagArgs, out bool? skiaRealOverride, out string? skiaRealError))
        {
            Console.Error.WriteLine($"[hypera] {skiaRealError}");
            return 2;
        }

        if (!TryParseCompatiErrorLineOverride(flagArgs, out bool? compatiErrorLineOverride, out string? compatiErrorLineError))
        {
            Console.Error.WriteLine($"[hypera] {compatiErrorLineError}");
            return 2;
        }

        if (!TryParseOptimizationOverrides(
                flagArgs,
                out BytecodeOptimizationProfile? optimizationProfileOverride,
                out bool? stripDebugStatementsOverride,
                out bool? adceElideBoundsChecksOverride,
                out bool? forceDiscardDeadArgParamsOverride,
                out bool? compactInstructionsOverride,
                out string? optimizationError))
        {
            Console.Error.WriteLine($"[hypera] {optimizationError}");
            return 2;
        }

        if (!TryParseCompilerOptionsJson(flagArgs, out CompilerOptionsOverride? jsonOverride, out string? jsonError))
        {
            Console.Error.WriteLine($"[hypera] {jsonError}");
            return 2;
        }

        CompilerOptionsOverride? mergedOverride = MergeExtraOverrides(
            jsonOverride,
            compatiErrorLineOverride,
            optimizationProfileOverride,
            stripDebugStatementsOverride,
            adceElideBoundsChecksOverride,
            forceDiscardDeadArgParamsOverride,
            compactInstructionsOverride);
        string outputPath = ParseOptionValue(flagArgs, "-o", "--output")
            ?? Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileName(Path.GetFullPath(sourceDir).TrimEnd('\\', '/')) + ".hep");
        bool compress = !args.Contains("--no-compress", StringComparer.OrdinalIgnoreCase);
        bool compiledOnly = args.Contains("--compiled-only", StringComparer.OrdinalIgnoreCase) ||
                            args.Contains("--strip-erb", StringComparer.OrdinalIgnoreCase);
        bool includePlugins = !args.Contains("--no-plugins", StringComparer.OrdinalIgnoreCase);
        bool declarePluginInstructions = args.Contains("--declare-plugin-instructions", StringComparer.OrdinalIgnoreCase);
        bool includeDotDirs = HasIncludeDotDirsFlag(flagArgs) || (mergedOverride?.IncludeDotDirectories == true);
        List<string> excludes = ParseOptionValues(flagArgs, "--exclude", "-x");

        try
        {
            Func<string, bool>? baseFilter = null;
            if (compiledOnly)
            {
                baseFilter = HepPackageWriter.CreateCompiledDistributionFilter(excludes, includeDotDirs);
            }
            else if (excludes.Count > 0)
            {
                var excludeSet = excludes
                    .Where(static e => !string.IsNullOrWhiteSpace(e))
                    .Select(static e => VfsPathNormalizer.Normalize(e))
                    .Where(static e => e.Length > 0)
                    .ToList();
                baseFilter = normalizedPath =>
                {
                    foreach (string ex in excludeSet)
                    {
                        if (normalizedPath.Equals(ex, StringComparison.OrdinalIgnoreCase) ||
                            normalizedPath.StartsWith(ex + "/", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }

                    return true;
                };
            }

            ShippedPlugins? shipped = null;
            ImmutableArray<PluginInstruction> providedInstructions = [];
            Func<string, bool>? filter = baseFilter;
            if (includePlugins)
            {
                shipped = PluginPackageWriter.PackShipped(sourceDir, include: baseFilter);
                if (shipped.Failed)
                {
                    CliPluginCommand.ReportShippedPackFailures(shipped, Console.Error);
                    return 1;
                }

                CliPluginCommand.ReportShippedPackWarnings(shipped, Console.Error);
                if (declarePluginInstructions && !shipped.Included.IsEmpty)
                {
                    providedInstructions = [.. shipped.Included.SelectMany(static p => p.Manifest.Instructions)];
                }

                if (!shipped.Folders.IsEmpty)
                {
                    ShippedPlugins capturedShipped = shipped;
                    filter = normalizedPath =>
                        (baseFilter is null || baseFilter(normalizedPath)) && !capturedShipped.IsSource(normalizedPath);
                }
            }
            else
            {
                filter = CliPluginCommand.CreateNoPluginsExclusionFilter(sourceDir, baseFilter);
            }

            CompilationResult compilation = CliCompilerBridge.CompileDirectoryWithResult(
                sourceDir,
                useNewRandomOverride,
                includeDotDirs,
                reduceArgOverride,
                skiaRealOverride,
                fnNotFoundOverride,
                mergedOverride,
                providedInstructions);

            BytecodeModule? module = compilation.Module;
            int warningCount = compilation.Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);

            if (module.Functions.Length == 0 && module.Instructions.Length == 0)
            {
                module = null;
            }

            ArchivePackageHeader header = HepPackageCodec.PackDirectory(
                sourceDir,
                outputPath,
                out long prebuiltBytecodeUncompressedBytes,
                compress,
                module,
                filter,
                includeDotDirs,
                compiledOnly,
                extraEntries: shipped is { Entries.IsEmpty: false } ? shipped.Entries : null);
            long sizeBytes = new FileInfo(outputPath).Length;
            int packedPlugins = shipped?.Included.Length ?? 0;
            string pluginSummary = packedPlugins > 0 ? $", plugins={packedPlugins}" : string.Empty;
            Console.WriteLine(
                $"[hypera] Packed '{sourceDir}' ({header.EntryCount} entries, {sizeBytes:N0} bytes, compiledOnly={compiledOnly}{pluginSummary}, {warningCount} warning(s)) -> '{outputPath}'.");
            ReportInfoDiagnostics(compilation.Diagnostics);
            ReportPackSoftLimitWarnings(outputPath, module, prebuiltBytecodeUncompressedBytes);
            return 0;
        }
        catch (EmueraCompileException ex)
        {
            return ReportCompileDiagnostics(ex);
        }
        catch (Exception ex) when (IsHandledRuntimeException(ex))
        {
            return ReportRuntimeFailure(ex);
        }
    }

    private static int HandleBundle(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera bundle <source-heb-or-hep> [--host <apphost-template>] -o <Game.exe>");
            return 2;
        }

        string sourcePayload = args[0];
        string? hostTemplate = ParseOptionValue(args[1..], "--host") ?? Environment.ProcessPath;
        string? outputExe = ParseOptionValue(args[1..], "-o", "--output");

        if (string.IsNullOrWhiteSpace(hostTemplate))
        {
            Console.Error.WriteLine("[hypera] Unable to locate host executable template. Specify --host <path>.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(outputExe))
        {
            outputExe = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(sourcePayload)) ?? Environment.CurrentDirectory,
                Path.GetFileNameWithoutExtension(sourcePayload) + ".exe");
        }

        try
        {
            BundleTrailer trailer = SingleFileBundler.PackBundle(sourcePayload, hostTemplate, outputExe);
            Console.WriteLine($"[hypera] Bundled '{sourcePayload}' ({trailer.PayloadLength} bytes, {trailer.PayloadKind}) -> '{outputExe}' (offset={trailer.PayloadOffset}).");
            return 0;
        }
        catch (Exception ex) when (IsHandledRuntimeException(ex))
        {
            return ReportRuntimeFailure(ex);
        }
    }

    internal static bool TryParseRunFlags(
        string[] args,
        out string? headlessFramesDir,
        out List<string> inputs,
        out KeyboardInputMode? inputModeOverride,
        out string? error) =>
        TryParseRunFlags(
            args,
            out headlessFramesDir,
            out inputs,
            out inputModeOverride,
            out _,
            out _,
            out error);

    internal static bool TryParseRunFlags(
        string[] args,
        out string? headlessFramesDir,
        out List<string> inputs,
        out KeyboardInputMode? inputModeOverride,
        out bool allowLargePackage,
        out int decodeParallelism,
        out string? error) =>
        TryParseRunFlags(
            args,
            out headlessFramesDir,
            out inputs,
            out inputModeOverride,
            out allowLargePackage,
            out decodeParallelism,
            out _,
            out _,
            out _,
            out error);

    internal static bool TryParseRunFlags(
        string[] args,
        out string? headlessFramesDir,
        out List<string> inputs,
        out KeyboardInputMode? inputModeOverride,
        out bool allowLargePackage,
        out int decodeParallelism,
        out long? randomSeed,
        out string? recordReplayPath,
        out int keyframeInterval,
        out string? error) =>
        TryParseRunFlags(
            args,
            out headlessFramesDir,
            out inputs,
            out inputModeOverride,
            out allowLargePackage,
            out decodeParallelism,
            out randomSeed,
            out recordReplayPath,
            out keyframeInterval,
            out _,
            out error);

    internal static bool TryParseRunFlags(
        string[] args,
        out string? headlessFramesDir,
        out List<string> inputs,
        out KeyboardInputMode? inputModeOverride,
        out bool allowLargePackage,
        out int decodeParallelism,
        out long? randomSeed,
        out string? recordReplayPath,
        out int keyframeInterval,
        out CliPluginRunOptions pluginOptions,
        out string? error)
    {
        headlessFramesDir = null;
        inputs = [];
        inputModeOverride = null;
        allowLargePackage = false;
        decodeParallelism = 0;
        randomSeed = null;
        recordReplayPath = null;
        keyframeInterval = 10;
        pluginOptions = new CliPluginRunOptions();
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (CliPluginCommand.TryConsumeRunPluginFlag(args, ref i, pluginOptions, out string? pluginError))
            {
                continue;
            }

            if (pluginError is not null)
            {
                error = pluginError;
                return false;
            }

            if (arg is "--headless-frames" && i + 1 < args.Length)
            {
                headlessFramesDir = args[++i];
            }
            else if (arg is "--input" && i + 1 < args.Length)
            {
                inputs.Add(args[++i]);
            }
            else if (arg.Equals("--seed", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !long.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSeed))
                {
                    error = "Invalid or missing integer value for '--seed'.";
                    return false;
                }

                randomSeed = parsedSeed;
            }
            else if (arg.StartsWith("--seed=", StringComparison.OrdinalIgnoreCase))
            {
                string rawSeed = arg["--seed=".Length..];
                if (!long.TryParse(rawSeed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSeed))
                {
                    error = $"Invalid integer value '{rawSeed}' for '--seed'.";
                    return false;
                }

                randomSeed = parsedSeed;
            }
            else if (arg.Equals("--record-replay", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = "Missing output file path for '--record-replay'.";
                    return false;
                }

                recordReplayPath = args[++i];
            }
            else if (arg.StartsWith("--record-replay=", StringComparison.OrdinalIgnoreCase))
            {
                string rawPath = arg["--record-replay=".Length..];
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    error = "Missing output file path for '--record-replay'.";
                    return false;
                }

                recordReplayPath = rawPath;
            }
            else if (arg.Equals("--keyframe-interval", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInterval) || parsedInterval < 0)
                {
                    error = "Invalid or missing non-negative integer for '--keyframe-interval'.";
                    return false;
                }

                keyframeInterval = parsedInterval;
            }
            else if (arg.StartsWith("--keyframe-interval=", StringComparison.OrdinalIgnoreCase))
            {
                string rawInt = arg["--keyframe-interval=".Length..];
                if (!int.TryParse(rawInt, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInterval) || parsedInterval < 0)
                {
                    error = $"Invalid non-negative integer '{rawInt}' for '--keyframe-interval'.";
                    return false;
                }

                keyframeInterval = parsedInterval;
            }
            else if (arg.Equals("--allow-large-package", StringComparison.OrdinalIgnoreCase))
            {
                allowLargePackage = true;
            }
            else if (arg.Equals("--decode-parallelism", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for '--decode-parallelism'. Expected a non-negative integer (0 = auto, 1 = single-threaded).";
                    return false;
                }

                if (!TryParseDecodeParallelism(args[++i], out decodeParallelism, out error))
                {
                    return false;
                }
            }
            else if (arg.StartsWith("--decode-parallelism=", StringComparison.OrdinalIgnoreCase))
            {
                string rawParallelism = arg["--decode-parallelism=".Length..];
                if (!TryParseDecodeParallelism(rawParallelism, out decodeParallelism, out error))
                {
                    return false;
                }
            }
            else if (arg.Equals("--input-mode", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for '--input-mode'. Expected one of: legacy, modern.";
                    return false;
                }

                if (!TryParseKeyboardInputMode(args[++i], out KeyboardInputMode parsedMode, out error))
                {
                    return false;
                }

                inputModeOverride = parsedMode;
            }
            else if (arg.StartsWith("--input-mode=", StringComparison.OrdinalIgnoreCase))
            {
                string rawMode = arg["--input-mode=".Length..];
                if (!TryParseKeyboardInputMode(rawMode, out KeyboardInputMode parsedMode, out error))
                {
                    return false;
                }

                inputModeOverride = parsedMode;
            }
        }

        if (!CliPluginCommand.ValidateRunPluginOptions(pluginOptions, out error))
        {
            return false;
        }

        return true;
    }

    private static bool TryParseDecodeParallelism(string raw, out int parallelism, out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            parallelism = 0;
            error = "Missing value for '--decode-parallelism'. Expected a non-negative integer (0 = auto, 1 = single-threaded).";
            return false;
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0)
        {
            parallelism = parsed;
            error = null;
            return true;
        }

        parallelism = 0;
        error = $"Invalid value '{raw}' for '--decode-parallelism'. Expected a non-negative integer (0 = auto, 1 = single-threaded).";
        return false;
    }

    private static bool TryParseKeyboardInputMode(string raw, out KeyboardInputMode mode, out string? error)
    {
        if (raw.Equals("legacy", StringComparison.OrdinalIgnoreCase))
        {
            mode = KeyboardInputMode.Legacy;
            error = null;
            return true;
        }

        if (raw.Equals("modern", StringComparison.OrdinalIgnoreCase))
        {
            mode = KeyboardInputMode.Modern;
            error = null;
            return true;
        }

        mode = KeyboardInputMode.Legacy;
        error = string.IsNullOrWhiteSpace(raw)
            ? "Missing value for '--input-mode'. Expected one of: legacy, modern."
            : $"Invalid value '{raw}' for '--input-mode'. Expected one of: legacy, modern.";
        return false;
    }

    private static List<string> ParseOptionValues(string[] args, params string[] names)
    {
        var values = new List<string>();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (names.Contains(args[i], StringComparer.OrdinalIgnoreCase))
            {
                values.Add(args[++i]);
            }
        }

        return values;
    }

    private static string? ParseOptionValue(string[] args, params string[] names)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (names.Contains(args[i], StringComparer.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static int ReportCompileDiagnostics(EmueraCompileException ex)
    {
        IReadOnlyList<Diagnostic> diagnostics = ex.Diagnostics;
        var ordered = diagnostics
            .OrderByDescending(static d => (int)d.Severity)
            .ThenBy(static d => d.FilePath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static d => d.Span.StartLine)
            .ThenBy(static d => d.Span.StartColumn)
            .ToList();

        foreach (Diagnostic d in ordered)
        {
            Console.Error.WriteLine(d.ToString());
        }

        int errorCount = diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Error);
        int warningCount = diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);
        int fileCount = diagnostics
            .Select(static d => !string.IsNullOrEmpty(d.FilePath) ? d.FilePath : $"#{d.Span.FileId}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        Console.Error.WriteLine($"[hypera] Compilation failed: {errorCount} error(s), {warningCount} warning(s) across {fileCount} file(s).");
        return 1;
    }

    private static int ReportUnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: '{command}'.");
        PrintUsage();
        return 2;
    }

    private static string GetVersionString()
    {
        string? info = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plusIdx = info.IndexOf('+');
            return plusIdx >= 0 ? info[..plusIdx] : info;
        }

        Version? version = typeof(Program).Assembly.GetName().Version;
        return version is not null ? $"{version.Major}.{version.Minor}.{version.Build}" : "1.0.0";
    }

    private static bool TryParseRandomModeOverride(string[] args, out bool? useNewRandom, out string? error)
    {
        bool hasNew = args.Contains("--new-random", StringComparer.OrdinalIgnoreCase);
        bool hasOld = args.Contains("--old-random", StringComparer.OrdinalIgnoreCase);
        if (hasNew && hasOld)
        {
            useNewRandom = null;
            error = "Cannot specify both '--new-random' and '--old-random' at the same time.";
            return false;
        }

        useNewRandom = hasNew ? true : hasOld ? false : null;
        error = null;
        return true;
    }

    private static bool TryParseReduceArgOnLoadOverride(string[] args, out ReduceArgumentOnLoadFlag? value, out string? error)
    {
        value = null;
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? raw = null;
            if (arg.Equals("--reduce-arg-on-load", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for '--reduce-arg-on-load'. Expected one of: no, once, yes.";
                    return false;
                }

                raw = args[++i];
            }
            else if (arg.StartsWith("--reduce-arg-on-load=", StringComparison.OrdinalIgnoreCase))
            {
                raw = arg["--reduce-arg-on-load=".Length..];
            }
            else
            {
                continue;
            }

            if (raw.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                value = ReduceArgumentOnLoadFlag.NO;
            }
            else if (raw.Equals("once", StringComparison.OrdinalIgnoreCase))
            {
                value = ReduceArgumentOnLoadFlag.ONCE;
            }
            else if (raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                value = ReduceArgumentOnLoadFlag.YES;
            }
            else
            {
                error = $"Invalid value '{raw}' for '--reduce-arg-on-load'. Expected one of: no, once, yes.";
                return false;
            }
        }

        return true;
    }

    private static bool TryParseSkiaRealOverride(string[] args, out bool? skiaReal, out string? error)
    {
        bool hasOn = args.Contains("--skia-real", StringComparer.OrdinalIgnoreCase);
        bool hasOff = args.Contains("--no-skia-real", StringComparer.OrdinalIgnoreCase);
        if (hasOn && hasOff)
        {
            skiaReal = null;
            error = "Cannot specify both '--skia-real' and '--no-skia-real' at the same time.";
            return false;
        }

        skiaReal = hasOn ? true : hasOff ? false : null;
        error = null;
        return true;
    }

    private static bool TryParseFunctionNotFoundWarningOverride(string[] args, out DisplayWarningFlag? value, out string? error)
    {
        value = null;
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? raw = null;
            if (arg.Equals("--function-not-found", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for '--function-not-found'. Expected one of: ignore, later, once, display.";
                    return false;
                }

                raw = args[++i];
            }
            else if (arg.StartsWith("--function-not-found=", StringComparison.OrdinalIgnoreCase))
            {
                raw = arg["--function-not-found=".Length..];
            }
            else
            {
                continue;
            }

            if (raw.Equals("ignore", StringComparison.OrdinalIgnoreCase))
            {
                value = DisplayWarningFlag.IGNORE;
            }
            else if (raw.Equals("later", StringComparison.OrdinalIgnoreCase))
            {
                value = DisplayWarningFlag.LATER;
            }
            else if (raw.Equals("once", StringComparison.OrdinalIgnoreCase))
            {
                value = DisplayWarningFlag.ONCE;
            }
            else if (raw.Equals("display", StringComparison.OrdinalIgnoreCase))
            {
                value = DisplayWarningFlag.DISPLAY;
            }
            else
            {
                error = $"Invalid value '{raw}' for '--function-not-found'. Expected one of: ignore, later, once, display.";
                return false;
            }
        }

        return true;
    }

    private static bool TryParseCompatiErrorLineOverride(string[] args, out bool? compatiErrorLine, out string? error)
    {
        bool hasOn = args.Contains("--compati-error-line", StringComparer.OrdinalIgnoreCase);
        bool hasOff = args.Contains("--no-compati-error-line", StringComparer.OrdinalIgnoreCase);
        if (hasOn && hasOff)
        {
            compatiErrorLine = null;
            error = "Cannot specify both '--compati-error-line' and '--no-compati-error-line' at the same time.";
            return false;
        }

        compatiErrorLine = hasOn ? true : hasOff ? false : null;
        error = null;
        return true;
    }

    private static bool TryParseCompilerOptionsJson(string[] args, out CompilerOptionsOverride? value, out string? error)
    {
        value = null;
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? raw = null;
            if (arg.Equals("--compiler-options-json", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for '--compiler-options-json'.";
                    return false;
                }

                raw = args[++i];
            }
            else if (arg.StartsWith("--compiler-options-json=", StringComparison.OrdinalIgnoreCase))
            {
                raw = arg["--compiler-options-json=".Length..];
            }
            else
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Missing value for '--compiler-options-json'.";
                return false;
            }

            try
            {
                CompilerOptionsOverride? parsed = JsonSerializer.Deserialize<CompilerOptionsOverride>(raw, StrictOverrideJsonOptions);
                if (parsed is null)
                {
                    error = "Invalid JSON object for '--compiler-options-json'.";
                    return false;
                }

                value = value is null ? parsed : value.MergeWith(parsed);
            }
            catch (JsonException ex)
            {
                error = $"Invalid JSON for '--compiler-options-json': {ex.Message}";
                return false;
            }
        }

        return true;
    }

    private static bool TryParseOptimizationOverrides(
        string[] args,
        out BytecodeOptimizationProfile? profile,
        out bool? stripDebugStatements,
        out bool? adceElideBoundsChecks,
        out bool? forceDiscardDeadArgParams,
        out bool? compactInstructions,
        out string? error)
    {
        profile = null;
        stripDebugStatements = null;
        adceElideBoundsChecks = null;
        forceDiscardDeadArgParams = null;
        compactInstructions = null;
        error = null;

        string? firstProfileSource = null;
        bool hasStripDebug = false;
        bool hasNoStripDebug = false;
        bool hasAdceElide = false;
        bool hasNoAdceElide = false;
        bool hasForceDiscard = false;
        bool hasNoForceDiscard = false;
        bool hasCompact = false;
        bool hasNoCompact = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (IsSeparateValueCompileOption(arg))
            {
                i++;
                continue;
            }

            if (arg.Equals("--profile", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for '--profile'. Expected one of: debug-unoptimized (o0), debug (debug-optimized, o1), release.";
                    return false;
                }

                string raw = args[++i];
                if (!TryParseOptimizationProfileValue(raw, out BytecodeOptimizationProfile parsed))
                {
                    error = $"Invalid value '{raw}' for '--profile'. Expected one of: debug-unoptimized (o0), debug (debug-optimized, o1), release.";
                    return false;
                }

                if (!TryAssignProfile(ref profile, ref firstProfileSource, parsed, $"--profile {raw}", out error))
                {
                    return false;
                }
            }
            else if (arg.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                string raw = arg["--profile=".Length..];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    error = "Missing value for '--profile'. Expected one of: debug-unoptimized (o0), debug (debug-optimized, o1), release.";
                    return false;
                }

                if (!TryParseOptimizationProfileValue(raw, out BytecodeOptimizationProfile parsed))
                {
                    error = $"Invalid value '{raw}' for '--profile'. Expected one of: debug-unoptimized (o0), debug (debug-optimized, o1), release.";
                    return false;
                }

                if (!TryAssignProfile(ref profile, ref firstProfileSource, parsed, arg, out error))
                {
                    return false;
                }
            }
            else if (arg.Equals("--debug-unoptimized", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryAssignProfile(ref profile, ref firstProfileSource, BytecodeOptimizationProfile.DebugUnoptimized, "--debug-unoptimized", out error))
                {
                    return false;
                }
            }
            else if (arg.Equals("--release", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryAssignProfile(ref profile, ref firstProfileSource, BytecodeOptimizationProfile.Release, "--release", out error))
                {
                    return false;
                }
            }
            else if (arg.Equals("--strip-debug-statements", StringComparison.OrdinalIgnoreCase))
            {
                hasStripDebug = true;
            }
            else if (arg.Equals("--no-strip-debug-statements", StringComparison.OrdinalIgnoreCase))
            {
                hasNoStripDebug = true;
            }
            else if (arg.Equals("--adce-elide-bounds-checks", StringComparison.OrdinalIgnoreCase))
            {
                hasAdceElide = true;
            }
            else if (arg.Equals("--no-adce-elide-bounds-checks", StringComparison.OrdinalIgnoreCase))
            {
                hasNoAdceElide = true;
            }
            else if (arg.Equals("--force-discard-dead-arg-params", StringComparison.OrdinalIgnoreCase))
            {
                hasForceDiscard = true;
            }
            else if (arg.Equals("--no-force-discard-dead-arg-params", StringComparison.OrdinalIgnoreCase))
            {
                hasNoForceDiscard = true;
            }
            else if (arg.Equals("--compact-instructions", StringComparison.OrdinalIgnoreCase))
            {
                hasCompact = true;
            }
            else if (arg.Equals("--no-compact-instructions", StringComparison.OrdinalIgnoreCase))
            {
                hasNoCompact = true;
            }
        }

        if (hasStripDebug && hasNoStripDebug)
        {
            error = "Cannot specify both '--strip-debug-statements' and '--no-strip-debug-statements' at the same time.";
            return false;
        }

        if (hasAdceElide && hasNoAdceElide)
        {
            error = "Cannot specify both '--adce-elide-bounds-checks' and '--no-adce-elide-bounds-checks' at the same time.";
            return false;
        }

        if (hasForceDiscard && hasNoForceDiscard)
        {
            error = "Cannot specify both '--force-discard-dead-arg-params' and '--no-force-discard-dead-arg-params' at the same time.";
            return false;
        }

        if (hasCompact && hasNoCompact)
        {
            error = "Cannot specify both '--compact-instructions' and '--no-compact-instructions' at the same time.";
            return false;
        }

        stripDebugStatements = hasStripDebug ? true : hasNoStripDebug ? false : null;
        adceElideBoundsChecks = hasAdceElide ? true : hasNoAdceElide ? false : null;
        forceDiscardDeadArgParams = hasForceDiscard ? true : hasNoForceDiscard ? false : null;
        compactInstructions = hasCompact ? true : hasNoCompact ? false : null;
        return true;
    }

    private static bool IsSeparateValueCompileOption(string arg) =>
        arg.Equals("-o", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("--output", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("-x", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("--exclude", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("--reduce-arg-on-load", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("--function-not-found", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("--compiler-options-json", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseOptimizationProfileValue(string raw, out BytecodeOptimizationProfile profile)
    {
        if (raw.Equals("debug-unoptimized", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("o0", StringComparison.OrdinalIgnoreCase))
        {
            profile = BytecodeOptimizationProfile.DebugUnoptimized;
            return true;
        }

        if (raw.Equals("debug", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("debug-optimized", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("o1", StringComparison.OrdinalIgnoreCase))
        {
            profile = BytecodeOptimizationProfile.DebugOptimized;
            return true;
        }

        if (raw.Equals("release", StringComparison.OrdinalIgnoreCase))
        {
            profile = BytecodeOptimizationProfile.Release;
            return true;
        }

        profile = default;
        return false;
    }

    private static bool TryAssignProfile(
        ref BytecodeOptimizationProfile? current,
        ref string? firstSource,
        BytecodeOptimizationProfile next,
        string nextSource,
        out string? error)
    {
        if (current is BytecodeOptimizationProfile existing && existing != next)
        {
            error = $"Conflicting optimization profile flags: '{firstSource}' and '{nextSource}' specify different profiles.";
            return false;
        }

        current = next;
        firstSource ??= nextSource;
        error = null;
        return true;
    }

    private static bool IsHandledRuntimeException(Exception ex) =>
        ex is ResourceLimitExceededException
            or InvalidDataException
            or UnauthorizedAccessException
            or IOException
            or ArgumentException;

    private static int ReportRuntimeFailure(Exception ex)
    {
        switch (ex)
        {
            case ResourceLimitExceededException limitEx:
                Console.Error.WriteLine($"[hypera] {ResourceLimitPromptHelper.FormatExceptionMessage(limitEx)}");
                return 1;

            case InvalidDataException dataEx:
                Console.Error.WriteLine($"[hypera] Invalid data: {dataEx.Message}");
                return 1;

            case UnauthorizedAccessException accessEx:
                Console.Error.WriteLine($"[hypera] Access denied: {accessEx.Message}");
                return 1;

            case IOException ioEx:
                Console.Error.WriteLine($"[hypera] I/O error: {ioEx.Message}");
                return 1;

            default:
                Console.Error.WriteLine($"[hypera] {ex.Message}");
                return 1;
        }
    }

    private static void ReportInfoDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
    {
        foreach (Diagnostic diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Info)
            {
                Console.WriteLine($"[hypera] info: {diagnostic}");
            }
        }
    }

    private static void ReportPackSoftLimitWarnings(
        string outputHepPath,
        BytecodeModule? module,
        long uncompressedHebBytes)
    {
        if (module is null || uncompressedHebBytes <= 0)
        {
            return;
        }

        bool exceedsAny =
            uncompressedHebBytes > HepReadOptions.Default.MaxSingleEntryUncompressedBytes ||
            module.Instructions.Length > BytecodeReadOptions.Default.MaxInstructionCount ||
            module.StaticVariables.Length > BytecodeReadOptions.Default.MaxStaticVariableCount;
        if (!exceedsAny)
        {
            return;
        }

        long? compressedHebBytes = ResourceLimitPromptHelper.TryReadPackedEntryCompressedBytes(
            outputHepPath,
            HepPackageCodec.EmbeddedModuleVirtualPath);
        IReadOnlyList<string> warnings = ResourceLimitPromptHelper.BuildPackSoftLimitWarnings(
            module,
            uncompressedHebBytes,
            compressedHebBytes,
            HepPackageCodec.EmbeddedModuleVirtualPath);
        foreach (string warning in warnings)
        {
            Console.WriteLine($"[hypera] warning: {warning}");
        }
    }

    private static CompilerOptionsOverride? MergeExtraOverrides(
        CompilerOptionsOverride? jsonOverride,
        bool? compatiErrorLineOverride,
        BytecodeOptimizationProfile? optimizationProfileOverride,
        bool? stripDebugStatementsOverride,
        bool? adceElideBoundsChecksOverride,
        bool? forceDiscardDeadArgParamsOverride,
        bool? compactInstructionsOverride)
    {
        if (jsonOverride is null &&
            !compatiErrorLineOverride.HasValue &&
            !optimizationProfileOverride.HasValue &&
            !stripDebugStatementsOverride.HasValue &&
            !adceElideBoundsChecksOverride.HasValue &&
            !forceDiscardDeadArgParamsOverride.HasValue &&
            !compactInstructionsOverride.HasValue)
        {
            return null;
        }

        CompilerOptionsOverride merged = (jsonOverride ?? new CompilerOptionsOverride()) with
        {
            CompatiErrorLine = compatiErrorLineOverride ?? jsonOverride?.CompatiErrorLine,
            OptimizationProfile = optimizationProfileOverride ?? jsonOverride?.OptimizationProfile,
            StripDebugStatements = stripDebugStatementsOverride ?? jsonOverride?.StripDebugStatements,
            AdceElideBoundsChecks = adceElideBoundsChecksOverride ?? jsonOverride?.AdceElideBoundsChecks,
            ForceDiscardDeadArgParams = forceDiscardDeadArgParamsOverride ?? jsonOverride?.ForceDiscardDeadArgParams,
            CompactInstructions = compactInstructionsOverride ?? jsonOverride?.CompactInstructions,
        };
        return merged.HasAnyOverride ? merged : null;
    }

    private static bool HasIncludeDotDirsFlag(string[] args) =>
        args.Contains("--include-dot-dirs", StringComparer.OrdinalIgnoreCase) ||
        args.Contains("--include-vcs", StringComparer.OrdinalIgnoreCase);

    private static void PrintUsage()
    {
        Console.WriteLine("Hypera Engine CLI (hypera)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  hypera run <path> [--headless-frames <dir>] [--input-mode <legacy|modern>] [--seed <long>] [--record-replay <out.hrp>] [--keyframe-interval <N>] [--allow-large-package] [--decode-parallelism <N>] [plugin-options]  Run a game directory, .heb, .hep, or .zip");
        Console.WriteLine("  hypera replay <info|verify|play|trim> ...              Inspect, verify, play, or trim deterministic .hrp replay tapes");
        Console.WriteLine($"  hypera compile <dir> [-o <out.heb>] [compile-options]  Compile scripts to HEB v{BytecodeModuleHeader.CurrentVersion} bytecode (.heb)");
        Console.WriteLine("  hypera pack <dir> [-o <out.hep>] [--no-compress] [--compiled-only] [--no-plugins] [compile-options] [--exclude <p>]  Pack into a .hep archive (Zstd)");
        Console.WriteLine("  hypera bundle <heb-or-hep> --host <exe> -o <Game.exe>  Create single-file HYPRBNDL executable");
        Console.WriteLine("  hypera plugin <check|pack|keygen|verify|list> ...      Validate, compile/sign (.hpx), verify, and inspect native plugins");
        Console.WriteLine();
        Console.WriteLine("Optimization & bytecode options (compile / pack):");
        Console.WriteLine("  --profile <debug-unoptimized|debug|release>  Bytecode optimization tier (aliases: o0, o1, debug-optimized; default: debug)");
        Console.WriteLine("  --debug-unoptimized                          Shorthand for --profile debug-unoptimized (O0)");
        Console.WriteLine("  --release                                    Shorthand for --profile release (omits line source map)");
        Console.WriteLine("  --strip-debug-statements / --no-strip-debug-statements          Strip DEBUGPRINT/DEBUGCLEAR calls");
        Console.WriteLine("  --adce-elide-bounds-checks / --no-adce-elide-bounds-checks      Allow ADCE to elide unused array reads/bounds checks");
        Console.WriteLine("  --force-discard-dead-arg-params / --no-force-discard-dead-arg-params  Allow discarding dead optional ARG defaults");
        Console.WriteLine("  --compact-instructions / --no-compact-instructions              Override AoS-Compact PC-rel instruction encoding");
        Console.WriteLine();
        Console.WriteLine("Compatibility & compiler options (compile / pack):");
        Console.WriteLine("  --new-random / --old-random                  Override UseNewRandom");
        Console.WriteLine("  --reduce-arg-on-load <no|once|yes>           Override ReduceArgumentOnLoad");
        Console.WriteLine("  --function-not-found <ignore|later|once|display>  Override FunctionNotFoundWarning");
        Console.WriteLine("  --skia-real / --no-skia-real                 Enable/disable SkiaRealNumericProfile");
        Console.WriteLine("  --compati-error-line / --no-compati-error-line  Enable/disable CompatiErrorLine");
        Console.WriteLine("  --include-dot-dirs                           Include dot-prefixed directories (alias: --include-vcs)");
        Console.WriteLine("  --compiler-options-json <json>               Apply CompilerOptionsOverride JSON (CLI flags win)");
        Console.WriteLine();
        Console.WriteLine("Run / resource limit options (run / bundled exe):");
        Console.WriteLine("  --allow-large-package                        Approve soft .hep/.heb resource caps without prompting");
        Console.WriteLine($"  --decode-parallelism <N>                     Max HEB v{BytecodeModuleHeader.CurrentVersion} section decode threads (0 = auto, 1 = single-threaded)");
        Console.WriteLine("  --plugins-dir <dir>                          Add external plugin directory (repeatable; highest priority first)");
        Console.WriteLine("  --no-plugins                                 Disable all native plugins");
        Console.WriteLine("  --no-shipped-plugins                         Disable plugins shipped inside the game package");
        Console.WriteLine("  --declare-plugin-instructions                Allow game scripts to call plugin instructions without declarations");
        Console.WriteLine("  --strict-plugin-conflicts                    Refuse conflicting plugins instead of allowing higher-order overrides");
        Console.WriteLine("  --require-verified-plugins                   Refuse unsigned or untrusted plugins");
        Console.WriteLine("  --trust-bundle <bundle.json>                 DSSE-signed plugin trust bundle");
        Console.WriteLine("  --trust-root-key <root.pub>                  Trusted ML-DSA-87 root public key for --trust-bundle (repeatable)");
        Console.WriteLine("  --author-key <author.pub>                    Additional ML-DSA-87 author public key for --trust-bundle (repeatable)");
        Console.WriteLine("  --plugin-settings <plugins.json>             Explicit plugin enable/order settings file");
        Console.WriteLine("  --print-plugin-report                        Print resolved plugin binding/wrap/state report before starting");
        Console.WriteLine();
        Console.WriteLine("Directory filtering:");
        Console.WriteLine("  Dot-prefixed directories (.git, .hg, .svn, .github, .vs, .vscode, etc.) are excluded by default during");
        Console.WriteLine("  compile and pack to avoid bundling VCS metadata and bloating .hep packages.");
        Console.WriteLine("  Pass --include-dot-dirs (alias: --include-vcs) to opt in if a project stores assets in dot-prefixed directories.");
    }
}
