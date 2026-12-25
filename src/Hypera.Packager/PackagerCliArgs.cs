using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hypera.Configuration;
using Hypera.Data;

namespace Hypera.Packager;

public enum PackagerLaunchMode : byte
{
    Gui = 0,
    CliPack = 1,
    ShowHelp = 2,
    ShowVersion = 3,
    InvalidCli = 4,
}

public sealed record PackagerLaunchOptions(
    PackagerLaunchMode Mode,
    string? InitialSourceDirectory = null,
    string? InitialOutputHepPath = null,
    bool AutoStartPack = false,
    bool CompiledOnly = true,
    bool Compress = true,
    RandomModeOverride RandomMode = RandomModeOverride.FollowSettingJson,
    IReadOnlyList<string>? ExcludePaths = null,
    string LanguageCode = PackagerStrings.DefaultLanguage,
    string? CliErrorMessage = null,
    bool IncludeDotDirectories = false,
    CompilerOptionsOverride? CompilerOptionsOverride = null,
    bool IncludePlugins = true);

/// <summary>
/// Parses command-line arguments for both Windows Explorer <c>%1</c> drag-drop auto-pack
/// and headless <c>--cli-pack</c> smoke/automation mode.
/// </summary>
public static class PackagerCliArgs
{
    private static readonly JsonSerializerOptions StrictOverrideJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static PackagerLaunchOptions Parse(string[] args)
    {
        if (args is null || args.Length == 0)
        {
            return new PackagerLaunchOptions(PackagerLaunchMode.Gui);
        }

        string language = PackagerStrings.DefaultLanguage;
        bool hasCliPack = false;
        bool hasHelp = false;
        bool hasVersion = false;
        bool compiledOnly = true;
        bool compress = true;
        bool includeDotDirectoriesFlag = false;
        bool hasIncludePlugins = false;
        bool hasNoPlugins = false;
        bool hasNewRandom = false;
        bool hasOldRandom = false;
        bool hasSkiaReal = false;
        bool hasNoSkiaReal = false;
        bool hasCompatiErrorLine = false;
        bool hasNoCompatiErrorLine = false;
        bool hasUseScopedVar = false;
        bool hasNoUseScopedVar = false;
        bool hasStripDebugStatements = false;
        bool hasNoStripDebugStatements = false;
        bool hasAdceElideBoundsChecks = false;
        bool hasNoAdceElideBoundsChecks = false;
        bool hasForceDiscardDeadArgParams = false;
        bool hasNoForceDiscardDeadArgParams = false;
        bool hasCompactInstructions = false;
        bool hasNoCompactInstructions = false;
        BytecodeOptimizationProfile? optimizationProfile = null;
        string? firstProfileSource = null;
        ReduceArgumentOnLoadFlag? reduceArgOnLoad = null;
        DisplayWarningFlag? functionNotFoundWarning = null;
        CompilerOptionsOverride? jsonBaseOverride = null;
        string? explicitOutput = null;
        string? positionalPath = null;
        var excludes = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            if (arg.Equals("--cli-pack", StringComparison.OrdinalIgnoreCase))
            {
                hasCliPack = true;
                continue;
            }

            if (arg is "-h" or "--help" or "/?")
            {
                hasHelp = true;
                continue;
            }

            if (arg is "-v" or "--version")
            {
                hasVersion = true;
                continue;
            }

            if (arg is "-o" or "--output")
            {
                if (i + 1 >= args.Length)
                {
                    return Invalid($"Missing value for '{arg}'.");
                }

                explicitOutput = CleanPathArg(args[++i]);
                continue;
            }

            if (arg.Equals("--no-compress", StringComparison.OrdinalIgnoreCase))
            {
                compress = false;
                continue;
            }

            if (arg.Equals("--compress", StringComparison.OrdinalIgnoreCase))
            {
                compress = true;
                continue;
            }

            if (arg.Equals("--compiled-only", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--strip-erb", StringComparison.OrdinalIgnoreCase))
            {
                compiledOnly = true;
                continue;
            }

            if (arg.Equals("--no-compiled-only", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--include-source", StringComparison.OrdinalIgnoreCase))
            {
                compiledOnly = false;
                continue;
            }

            if (arg.Equals("--new-random", StringComparison.OrdinalIgnoreCase))
            {
                hasNewRandom = true;
                continue;
            }

            if (arg.Equals("--old-random", StringComparison.OrdinalIgnoreCase))
            {
                hasOldRandom = true;
                continue;
            }

            if (arg.Equals("--include-dot-dirs", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--include-vcs", StringComparison.OrdinalIgnoreCase))
            {
                includeDotDirectoriesFlag = true;
                continue;
            }

            if (arg.Equals("--no-plugins", StringComparison.OrdinalIgnoreCase))
            {
                hasNoPlugins = true;
                continue;
            }

            if (arg.Equals("--include-plugins", StringComparison.OrdinalIgnoreCase))
            {
                hasIncludePlugins = true;
                continue;
            }

            if (arg.Equals("--skia-real", StringComparison.OrdinalIgnoreCase))
            {
                hasSkiaReal = true;
                continue;
            }

            if (arg.Equals("--no-skia-real", StringComparison.OrdinalIgnoreCase))
            {
                hasNoSkiaReal = true;
                continue;
            }

            if (arg.Equals("--compati-error-line", StringComparison.OrdinalIgnoreCase))
            {
                hasCompatiErrorLine = true;
                continue;
            }

            if (arg.Equals("--no-compati-error-line", StringComparison.OrdinalIgnoreCase))
            {
                hasNoCompatiErrorLine = true;
                continue;
            }

            if (arg.Equals("--use-scoped-var", StringComparison.OrdinalIgnoreCase))
            {
                hasUseScopedVar = true;
                continue;
            }

            if (arg.Equals("--no-use-scoped-var", StringComparison.OrdinalIgnoreCase))
            {
                hasNoUseScopedVar = true;
                continue;
            }

            if (arg.Equals("--debug-unoptimized", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryAssignProfile(ref optimizationProfile, ref firstProfileSource, BytecodeOptimizationProfile.DebugUnoptimized, "--debug-unoptimized", out string? profileConflict))
                {
                    return Invalid(profileConflict!);
                }

                continue;
            }

            if (arg.Equals("--release", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryAssignProfile(ref optimizationProfile, ref firstProfileSource, BytecodeOptimizationProfile.Release, "--release", out string? profileConflict))
                {
                    return Invalid(profileConflict!);
                }

                continue;
            }

            if (TryReadOptionValue(args, ref i, "--profile", out string? rawProfile, out bool missingProfile))
            {
                if (missingProfile)
                {
                    return Invalid("Missing value for '--profile'. Expected one of: debug-unoptimized (o0), debug (debug-optimized, o1), release.");
                }

                if (!TryParseOptimizationProfile(rawProfile!, out BytecodeOptimizationProfile parsedProfile))
                {
                    return Invalid($"Invalid value '{rawProfile}' for '--profile'. Expected one of: debug-unoptimized (o0), debug (debug-optimized, o1), release.");
                }

                if (!TryAssignProfile(ref optimizationProfile, ref firstProfileSource, parsedProfile, $"--profile {rawProfile}", out string? profileConflict))
                {
                    return Invalid(profileConflict!);
                }

                continue;
            }

            if (arg.Equals("--strip-debug-statements", StringComparison.OrdinalIgnoreCase))
            {
                hasStripDebugStatements = true;
                continue;
            }

            if (arg.Equals("--no-strip-debug-statements", StringComparison.OrdinalIgnoreCase))
            {
                hasNoStripDebugStatements = true;
                continue;
            }

            if (arg.Equals("--adce-elide-bounds-checks", StringComparison.OrdinalIgnoreCase))
            {
                hasAdceElideBoundsChecks = true;
                continue;
            }

            if (arg.Equals("--no-adce-elide-bounds-checks", StringComparison.OrdinalIgnoreCase))
            {
                hasNoAdceElideBoundsChecks = true;
                continue;
            }

            if (arg.Equals("--force-discard-dead-arg-params", StringComparison.OrdinalIgnoreCase))
            {
                hasForceDiscardDeadArgParams = true;
                continue;
            }

            if (arg.Equals("--no-force-discard-dead-arg-params", StringComparison.OrdinalIgnoreCase))
            {
                hasNoForceDiscardDeadArgParams = true;
                continue;
            }

            if (arg.Equals("--compact-instructions", StringComparison.OrdinalIgnoreCase))
            {
                hasCompactInstructions = true;
                continue;
            }

            if (arg.Equals("--no-compact-instructions", StringComparison.OrdinalIgnoreCase))
            {
                hasNoCompactInstructions = true;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--reduce-arg-on-load", out string? rawReduceArg, out bool missingReduceArg))
            {
                if (missingReduceArg)
                {
                    return Invalid("Missing value for '--reduce-arg-on-load'. Expected one of: no, once, yes.");
                }

                if (!TryParseReduceArgOnLoad(rawReduceArg!, out ReduceArgumentOnLoadFlag parsedReduceArg))
                {
                    return Invalid($"Invalid value '{rawReduceArg}' for '--reduce-arg-on-load'. Expected one of: no, once, yes.");
                }

                reduceArgOnLoad = parsedReduceArg;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--function-not-found", out string? rawFnNotFound, out bool missingFnNotFound))
            {
                if (missingFnNotFound)
                {
                    return Invalid("Missing value for '--function-not-found'. Expected one of: ignore, later, once, display.");
                }

                if (!TryParseFunctionNotFoundWarning(rawFnNotFound!, out DisplayWarningFlag parsedFnNotFound))
                {
                    return Invalid($"Invalid value '{rawFnNotFound}' for '--function-not-found'. Expected one of: ignore, later, once, display.");
                }

                functionNotFoundWarning = parsedFnNotFound;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--compiler-options-json", out string? rawJson, out bool missingJson))
            {
                if (missingJson || string.IsNullOrWhiteSpace(rawJson))
                {
                    return Invalid("Missing value for '--compiler-options-json'.");
                }

                try
                {
                    CompilerOptionsOverride? parsed = JsonSerializer.Deserialize<CompilerOptionsOverride>(rawJson, StrictOverrideJsonOptions);
                    if (parsed is null)
                    {
                        return Invalid("Invalid JSON object for '--compiler-options-json'.");
                    }

                    jsonBaseOverride = jsonBaseOverride is null ? parsed : jsonBaseOverride.MergeWith(parsed);
                }
                catch (JsonException ex)
                {
                    return Invalid($"Invalid JSON for '--compiler-options-json': {ex.Message}");
                }

                continue;
            }

            if (arg is "--exclude" or "-x")
            {
                if (i + 1 >= args.Length)
                {
                    return Invalid($"Missing value for '{arg}'.");
                }

                excludes.AddRange(PackagerPathHelper.ParseExcludePaths(args[++i]));
                continue;
            }

            if (arg.Equals("--lang", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    return Invalid("Missing value for '--lang'.");
                }

                language = PackagerStrings.NormalizeLanguage(args[++i]);
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                return Invalid($"Unknown option: '{arg}'.");
            }

            if (positionalPath is null)
            {
                positionalPath = CleanPathArg(arg);
            }
            else
            {
                return Invalid($"Unexpected positional argument: '{arg}'.");
            }
        }

        if (hasHelp)
        {
            return new PackagerLaunchOptions(PackagerLaunchMode.ShowHelp, LanguageCode: language);
        }

        if (hasVersion)
        {
            return new PackagerLaunchOptions(PackagerLaunchMode.ShowVersion, LanguageCode: language);
        }

        if (hasNewRandom && hasOldRandom)
        {
            return Invalid("Cannot specify both '--new-random' and '--old-random' at the same time.");
        }

        if (hasSkiaReal && hasNoSkiaReal)
        {
            return Invalid("Cannot specify both '--skia-real' and '--no-skia-real' at the same time.");
        }

        if (hasCompatiErrorLine && hasNoCompatiErrorLine)
        {
            return Invalid("Cannot specify both '--compati-error-line' and '--no-compati-error-line' at the same time.");
        }

        if (hasUseScopedVar && hasNoUseScopedVar)
        {
            return Invalid("Cannot specify both '--use-scoped-var' and '--no-use-scoped-var' at the same time.");
        }

        if (hasStripDebugStatements && hasNoStripDebugStatements)
        {
            return Invalid("Cannot specify both '--strip-debug-statements' and '--no-strip-debug-statements' at the same time.");
        }

        if (hasAdceElideBoundsChecks && hasNoAdceElideBoundsChecks)
        {
            return Invalid("Cannot specify both '--adce-elide-bounds-checks' and '--no-adce-elide-bounds-checks' at the same time.");
        }

        if (hasForceDiscardDeadArgParams && hasNoForceDiscardDeadArgParams)
        {
            return Invalid("Cannot specify both '--force-discard-dead-arg-params' and '--no-force-discard-dead-arg-params' at the same time.");
        }

        if (hasCompactInstructions && hasNoCompactInstructions)
        {
            return Invalid("Cannot specify both '--compact-instructions' and '--no-compact-instructions' at the same time.");
        }

        if (hasIncludePlugins && hasNoPlugins)
        {
            return Invalid("Cannot specify both '--include-plugins' and '--no-plugins' at the same time.");
        }

        bool includePlugins = !hasNoPlugins;

        var cliOverlay = new CompilerOptionsOverride
        {
            UseNewRandom = hasNewRandom ? true : hasOldRandom ? false : null,
            IncludeDotDirectories = includeDotDirectoriesFlag ? true : null,
            ReduceArgumentOnLoad = reduceArgOnLoad,
            FunctionNotFoundWarning = functionNotFoundWarning,
            SkiaRealNumericProfile = hasSkiaReal ? true : hasNoSkiaReal ? false : null,
            CompatiErrorLine = hasCompatiErrorLine ? true : hasNoCompatiErrorLine ? false : null,
            UseScopedVariableInstruction = hasUseScopedVar ? true : hasNoUseScopedVar ? false : null,
            OptimizationProfile = optimizationProfile,
            StripDebugStatements = hasStripDebugStatements ? true : hasNoStripDebugStatements ? false : null,
            AdceElideBoundsChecks = hasAdceElideBoundsChecks ? true : hasNoAdceElideBoundsChecks ? false : null,
            ForceDiscardDeadArgParams = hasForceDiscardDeadArgParams ? true : hasNoForceDiscardDeadArgParams ? false : null,
            CompactInstructions = hasCompactInstructions ? true : hasNoCompactInstructions ? false : null,
        };

        CompilerOptionsOverride merged = (jsonBaseOverride ?? new CompilerOptionsOverride()).MergeWith(cliOverlay);
        CompilerOptionsOverride? effectiveOverride = merged.HasAnyOverride ? merged : null;

        RandomModeOverride randomMode = effectiveOverride?.UseNewRandom switch
        {
            true => RandomModeOverride.NewRandom,
            false => RandomModeOverride.OldSfmt,
            null => RandomModeOverride.FollowSettingJson,
        };
        bool effectiveIncludeDotDirectories = effectiveOverride?.IncludeDotDirectories == true;

        if (hasCliPack)
        {
            if (string.IsNullOrWhiteSpace(positionalPath))
            {
                return Invalid("Usage: Hypera.Packager --cli-pack <game-directory> [-o <output.hep>] [--no-compress] [--no-compiled-only] [--profile <debug-unoptimized|debug|release>] [--debug-unoptimized|--release] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--new-random|--old-random] [--reduce-arg-on-load <no|once|yes>] [--function-not-found <ignore|later|once|display>] [--skia-real|--no-skia-real] [--include-dot-dirs] [--exclude <path>]");
            }

            string resolvedSource = TryGetFullPath(positionalPath);
            string resolvedOutput = !string.IsNullOrWhiteSpace(explicitOutput)
                ? TryGetFullPath(explicitOutput)
                : PackagerPathHelper.GetDefaultOutputHepPath(resolvedSource);

            return new PackagerLaunchOptions(
                Mode: PackagerLaunchMode.CliPack,
                InitialSourceDirectory: resolvedSource,
                InitialOutputHepPath: resolvedOutput,
                AutoStartPack: true,
                CompiledOnly: compiledOnly,
                Compress: compress,
                RandomMode: randomMode,
                ExcludePaths: excludes,
                LanguageCode: language,
                IncludeDotDirectories: effectiveIncludeDotDirectories,
                CompilerOptionsOverride: effectiveOverride,
                IncludePlugins: includePlugins);
        }

        if (!string.IsNullOrWhiteSpace(positionalPath))
        {
            string resolvedSource = TryGetFullPath(positionalPath);
            string resolvedOutput = !string.IsNullOrWhiteSpace(explicitOutput)
                ? TryGetFullPath(explicitOutput)
                : PackagerPathHelper.GetDefaultOutputHepPath(resolvedSource);

            return new PackagerLaunchOptions(
                Mode: PackagerLaunchMode.Gui,
                InitialSourceDirectory: resolvedSource,
                InitialOutputHepPath: resolvedOutput,
                AutoStartPack: true,
                CompiledOnly: compiledOnly,
                Compress: compress,
                RandomMode: randomMode,
                ExcludePaths: excludes,
                LanguageCode: language,
                IncludeDotDirectories: effectiveIncludeDotDirectories,
                CompilerOptionsOverride: effectiveOverride,
                IncludePlugins: includePlugins);
        }

        return new PackagerLaunchOptions(
            Mode: PackagerLaunchMode.Gui,
            InitialSourceDirectory: null,
            InitialOutputHepPath: explicitOutput is not null ? TryGetFullPath(explicitOutput) : null,
            AutoStartPack: false,
            CompiledOnly: compiledOnly,
            Compress: compress,
            RandomMode: randomMode,
            ExcludePaths: excludes,
            LanguageCode: language,
            IncludeDotDirectories: effectiveIncludeDotDirectories,
            CompilerOptionsOverride: effectiveOverride,
            IncludePlugins: includePlugins);
    }

    private static bool TryReadOptionValue(
        string[] args,
        ref int index,
        string optionName,
        out string? value,
        out bool missingValue)
    {
        string arg = args[index];
        if (arg.Equals(optionName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length)
            {
                value = null;
                missingValue = true;
                return true;
            }

            value = args[++index];
            missingValue = false;
            return true;
        }

        string prefix = optionName + "=";
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg[prefix.Length..];
            missingValue = value.Length == 0;
            return true;
        }

        value = null;
        missingValue = false;
        return false;
    }

    private static bool TryParseReduceArgOnLoad(string raw, out ReduceArgumentOnLoadFlag result)
    {
        if (raw.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            result = ReduceArgumentOnLoadFlag.NO;
            return true;
        }

        if (raw.Equals("once", StringComparison.OrdinalIgnoreCase))
        {
            result = ReduceArgumentOnLoadFlag.ONCE;
            return true;
        }

        if (raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            result = ReduceArgumentOnLoadFlag.YES;
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseFunctionNotFoundWarning(string raw, out DisplayWarningFlag result)
    {
        if (raw.Equals("ignore", StringComparison.OrdinalIgnoreCase))
        {
            result = DisplayWarningFlag.IGNORE;
            return true;
        }

        if (raw.Equals("later", StringComparison.OrdinalIgnoreCase))
        {
            result = DisplayWarningFlag.LATER;
            return true;
        }

        if (raw.Equals("once", StringComparison.OrdinalIgnoreCase))
        {
            result = DisplayWarningFlag.ONCE;
            return true;
        }

        if (raw.Equals("display", StringComparison.OrdinalIgnoreCase))
        {
            result = DisplayWarningFlag.DISPLAY;
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseOptimizationProfile(string raw, out BytecodeOptimizationProfile result)
    {
        if (raw.Equals("debug-unoptimized", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("o0", StringComparison.OrdinalIgnoreCase))
        {
            result = BytecodeOptimizationProfile.DebugUnoptimized;
            return true;
        }

        if (raw.Equals("debug", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("debug-optimized", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("o1", StringComparison.OrdinalIgnoreCase))
        {
            result = BytecodeOptimizationProfile.DebugOptimized;
            return true;
        }

        if (raw.Equals("release", StringComparison.OrdinalIgnoreCase))
        {
            result = BytecodeOptimizationProfile.Release;
            return true;
        }

        result = default;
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

    private static PackagerLaunchOptions Invalid(string message) =>
        new(PackagerLaunchMode.InvalidCli, CliErrorMessage: message);

    private static string CleanPathArg(string value) =>
        value.Trim().Trim('"');

    private static string TryGetFullPath(string path)
    {
        string cleaned = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (cleaned.Length == 0)
        {
            return path;
        }

        try
        {
            // Keep drive root suffix if needed (e.g., "D:")
            if (cleaned.Length == 2 && cleaned[1] == ':')
            {
                cleaned += Path.DirectorySeparatorChar;
            }

            return Path.GetFullPath(cleaned);
        }
        catch
        {
            return path;
        }
    }
}
