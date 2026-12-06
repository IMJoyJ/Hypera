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
using Hypera.Runtime;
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
            "compile" => HandleCompile(commandArgs),
            "pack" => HandlePack(commandArgs),
            "bundle" => HandleBundle(commandArgs),
            _ => ReportUnknownCommand(command),
        };
    }

    private static int RunBundledExecutable(string exePath, BundleTrailer trailer, string[] args)
    {
        if (!TryParseRunFlags(args, out string? headlessFramesDir, out List<string> inputs, out KeyboardInputMode? inputModeOverride, out string? flagError))
        {
            Console.Error.WriteLine($"[hypera] {flagError}");
            return 2;
        }

        string baseDir = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory;
        InputPreferences inputPreferences = CliInputPreferencesStore.LoadForDirectory(
            baseDir,
            AppContext.BaseDirectory,
            inputModeOverride);
        UndoPreference? undoPreference = CliInputPreferencesStore.LoadUndoPreferenceForDirectory(
            baseDir,
            AppContext.BaseDirectory);

        using MemoryStream payloadStream = SingleFileBundler.ExtractPayloadToMemory(exePath, trailer);
        using var host = new AnsiConsoleHost(
            headlessFramesDir: headlessFramesDir,
            scriptedInputs: inputs,
            inputPreferences: inputPreferences);

        if (trailer.PayloadKind == BundlePayloadKind.Heb)
        {
            BytecodeModule module = HebBinaryCodec.Read(payloadStream);
            using var vfs = new PhysicalDirectoryVfs(baseDir);
            using HyperaGameHost gameHost = HyperaGameHost.LoadFromVfs(
                vfs,
                ownsVfs: false,
                options: CreateCliLoadOptions(),
                preloadedModule: module);
            ApplyUndoPreferenceIfPresent(gameHost.Engine, undoPreference);
            return host.RunHost(gameHost);
        }

        if (trailer.PayloadKind == BundlePayloadKind.Hep)
        {
            using HyperaGameHost gameHost = HyperaGameHost.LoadFromHepStream(
                payloadStream,
                exePath,
                leaveOpen: true,
                options: CreateCliLoadOptions());
            ApplyUndoPreferenceIfPresent(gameHost.Engine, undoPreference);
            return host.RunHost(gameHost);
        }

        Console.Error.WriteLine("[hypera] Embedded HYPRBNDL payload is neither .heb nor .hep.");
        return 1;
    }

    private static HyperaGameLoadOptions CreateCliLoadOptions() => new()
    {
        DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
    };

    private static int HandleRun(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera run <game-directory-or-heb-or-hep-or-zip> [--headless-frames <dir>] [--input-mode <legacy|modern>]");
            return 2;
        }

        string targetPath = args[0];
        if (!File.Exists(targetPath) && !Directory.Exists(targetPath))
        {
            Console.Error.WriteLine($"[hypera] Target not found: '{targetPath}'.");
            return 2;
        }

        if (!TryParseRunFlags(args[1..], out string? headlessFramesDir, out List<string> inputs, out KeyboardInputMode? inputModeOverride, out string? flagError))
        {
            Console.Error.WriteLine($"[hypera] {flagError}");
            return 2;
        }

        try
        {
            using HyperaGameHost gameHost = HyperaGameHost.Load(targetPath, CreateCliLoadOptions());
            string? preferredConfigDir = ResolvePreferredConfigDirectory(targetPath, gameHost);
            InputPreferences inputPreferences = CliInputPreferencesStore.LoadForDirectory(
                preferredConfigDir,
                AppContext.BaseDirectory,
                inputModeOverride);
            UndoPreference? undoPreference = CliInputPreferencesStore.LoadUndoPreferenceForDirectory(
                preferredConfigDir,
                AppContext.BaseDirectory);
            ApplyUndoPreferenceIfPresent(gameHost.Engine, undoPreference);

            using var host = new AnsiConsoleHost(
                headlessFramesDir: headlessFramesDir,
                scriptedInputs: inputs,
                inputPreferences: inputPreferences);
            return host.RunHost(gameHost);
        }
        catch (EmueraCompileException ex)
        {
            return ReportCompileDiagnostics(ex);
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
            Console.Error.WriteLine("Usage: hypera compile <game-directory> [-o <output.heb>] [--new-random | --old-random] [--reduce-arg-on-load <no|once|yes>] [--function-not-found <ignore|later|once|display>] [--skia-real|--no-skia-real] [--compati-error-line|--no-compati-error-line] [--include-dot-dirs] [--compiler-options-json <json>]");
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

        if (!TryParseCompilerOptionsJson(flagArgs, out CompilerOptionsOverride? jsonOverride, out string? jsonError))
        {
            Console.Error.WriteLine($"[hypera] {jsonError}");
            return 2;
        }

        CompilerOptionsOverride? mergedOverride = MergeExtraOverrides(jsonOverride, compatiErrorLineOverride);
        bool includeDotDirs = HasIncludeDotDirsFlag(flagArgs);
        string outputPath = ParseOptionValue(flagArgs, "-o", "--output")
            ?? Path.Combine(Path.GetFullPath(sourceDir), "game.heb");

        CompilationResult compilation;
        try
        {
            compilation = CliCompilerBridge.CompileDirectoryWithResult(
                sourceDir,
                useNewRandomOverride,
                includeDotDirs,
                reduceArgOverride,
                skiaRealOverride,
                fnNotFoundOverride,
                mergedOverride);
        }
        catch (EmueraCompileException ex)
        {
            return ReportCompileDiagnostics(ex);
        }

        BytecodeModule module = compilation.Module;
        int warningCount = compilation.Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        HebBinaryCodec.Write(fs, module);
        Console.WriteLine($"[hypera] Compiled {module.Functions.Length} functions ({module.Instructions.Length} instructions, {warningCount} warning(s)) -> '{outputPath}'.");
        return 0;
    }

    private static int HandlePack(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera pack <game-directory> [-o <output.hep>] [--no-compress] [--compiled-only] [--new-random | --old-random] [--reduce-arg-on-load <no|once|yes>] [--function-not-found <ignore|later|once|display>] [--skia-real|--no-skia-real] [--compati-error-line|--no-compati-error-line] [--include-dot-dirs] [--compiler-options-json <json>] [--exclude <path>]...");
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

        if (!TryParseCompilerOptionsJson(flagArgs, out CompilerOptionsOverride? jsonOverride, out string? jsonError))
        {
            Console.Error.WriteLine($"[hypera] {jsonError}");
            return 2;
        }

        CompilerOptionsOverride? mergedOverride = MergeExtraOverrides(jsonOverride, compatiErrorLineOverride);
        string outputPath = ParseOptionValue(flagArgs, "-o", "--output")
            ?? Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileName(Path.GetFullPath(sourceDir).TrimEnd('\\', '/')) + ".hep");
        bool compress = !args.Contains("--no-compress", StringComparer.OrdinalIgnoreCase);
        bool compiledOnly = args.Contains("--compiled-only", StringComparer.OrdinalIgnoreCase) ||
                            args.Contains("--strip-erb", StringComparer.OrdinalIgnoreCase);
        bool includeDotDirs = HasIncludeDotDirsFlag(flagArgs) || (mergedOverride?.IncludeDotDirectories == true);
        List<string> excludes = ParseOptionValues(flagArgs, "--exclude", "-x");

        CompilationResult compilation;
        try
        {
            compilation = CliCompilerBridge.CompileDirectoryWithResult(
                sourceDir,
                useNewRandomOverride,
                includeDotDirs,
                reduceArgOverride,
                skiaRealOverride,
                fnNotFoundOverride,
                mergedOverride);
        }
        catch (EmueraCompileException ex)
        {
            return ReportCompileDiagnostics(ex);
        }

        BytecodeModule? module = compilation.Module;
        int warningCount = compilation.Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);

        if (module.Functions.Length == 0 && module.Instructions.Length == 0)
        {
            module = null;
        }

        Func<string, bool>? filter = null;
        if (compiledOnly)
        {
            filter = HepPackageWriter.CreateCompiledDistributionFilter(excludes, includeDotDirs);
        }
        else if (excludes.Count > 0)
        {
            var excludeSet = excludes
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Select(static e => VfsPathNormalizer.Normalize(e))
                .Where(static e => e.Length > 0)
                .ToList();
            filter = normalizedPath =>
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

        ArchivePackageHeader header = HepPackageCodec.PackDirectory(
            sourceDir,
            outputPath,
            compress,
            module,
            filter,
            includeDotDirs,
            compiledOnly);
        long sizeBytes = new FileInfo(outputPath).Length;
        Console.WriteLine(
            $"[hypera] Packed '{sourceDir}' ({header.EntryCount} entries, {sizeBytes:N0} bytes, compiledOnly={compiledOnly}, {warningCount} warning(s)) -> '{outputPath}'.");
        return 0;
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

        BundleTrailer trailer = SingleFileBundler.PackBundle(sourcePayload, hostTemplate, outputExe);
        Console.WriteLine($"[hypera] Bundled '{sourcePayload}' ({trailer.PayloadLength} bytes, {trailer.PayloadKind}) -> '{outputExe}' (offset={trailer.PayloadOffset}).");
        return 0;
    }

    internal static bool TryParseRunFlags(
        string[] args,
        out string? headlessFramesDir,
        out List<string> inputs,
        out KeyboardInputMode? inputModeOverride,
        out string? error)
    {
        headlessFramesDir = null;
        inputs = [];
        inputModeOverride = null;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--headless-frames" && i + 1 < args.Length)
            {
                headlessFramesDir = args[++i];
            }
            else if (arg is "--input" && i + 1 < args.Length)
            {
                inputs.Add(args[++i]);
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

        return true;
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

    private static CompilerOptionsOverride? MergeExtraOverrides(
        CompilerOptionsOverride? jsonOverride,
        bool? compatiErrorLineOverride)
    {
        if (jsonOverride is null && !compatiErrorLineOverride.HasValue)
        {
            return null;
        }

        CompilerOptionsOverride merged = (jsonOverride ?? new CompilerOptionsOverride()) with
        {
            CompatiErrorLine = compatiErrorLineOverride ?? jsonOverride?.CompatiErrorLine,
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
        Console.WriteLine("  hypera run <path> [--headless-frames <dir>] [--input-mode <legacy|modern>]  Run a game directory, .heb, .hep, or .zip");
        Console.WriteLine("  hypera compile <dir> [-o <out.heb>] [--new-random|--old-random] [--reduce-arg-on-load <no|once|yes>] [--function-not-found <ignore|later|once|display>] [--skia-real|--no-skia-real] [--compati-error-line|--no-compati-error-line] [--include-dot-dirs] [--compiler-options-json <json>]  Compile scripts to .heb bytecode");
        Console.WriteLine("  hypera pack <dir> [-o <out.hep>] [--compiled-only] [--new-random|--old-random] [--reduce-arg-on-load <no|once|yes>] [--function-not-found <ignore|later|once|display>] [--skia-real|--no-skia-real] [--compati-error-line|--no-compati-error-line] [--include-dot-dirs] [--compiler-options-json <json>] [--exclude <p>]  Pack into a .hep archive");
        Console.WriteLine("  hypera bundle <heb-or-hep> --host <exe> -o <Game.exe>  Create single-file HYPRBNDL executable");
        Console.WriteLine();
        Console.WriteLine("Directory filtering:");
        Console.WriteLine("  Dot-prefixed directories (.git, .hg, .svn, .github, .vs, .vscode, etc.) are excluded by default during");
        Console.WriteLine("  compile and pack to avoid bundling VCS metadata and bloating .hep packages.");
        Console.WriteLine("  Pass --include-dot-dirs (alias: --include-vcs) to opt in if a project stores assets in dot-prefixed directories.");
    }
}
