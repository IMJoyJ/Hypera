using System.IO;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.VirtualFs;

namespace Hypera.Packager;

/// <summary>
/// Authoritative compile + pack execution pipeline delegating directly to <c>Hypera.Core</c>.
/// </summary>
public static class PackagerService
{
    public static PackResult ExecutePack(
        PackRequest request,
        IProgress<PackProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string sourceRaw = request.SourceDirectory?.Trim().Trim('"') ?? string.Empty;
        string outputRaw = request.OutputHepPath?.Trim().Trim('"') ?? string.Empty;

        if (string.IsNullOrWhiteSpace(sourceRaw))
        {
            return ValidationFailure(sourceRaw, outputRaw, "ValidationMissingSource", "Source directory is required.");
        }

        string sourceDir;
        try
        {
            sourceDir = Path.GetFullPath(sourceRaw);
        }
        catch (Exception ex)
        {
            return new PackResult(
                Success: false,
                SourceDirectory: sourceRaw,
                OutputHepPath: outputRaw,
                EntryCount: 0,
                OutputSizeBytes: 0,
                FunctionCount: 0,
                InstructionCount: 0,
                IncludesPrebuiltBytecode: false,
                WarningCount: 0,
                ErrorCount: 0,
                Diagnostics: [],
                ErrorMessage: ex.Message,
                Exception: ex);
        }

        if (!Directory.Exists(sourceDir))
        {
            return ValidationFailure(sourceDir, outputRaw, "ValidationSourceNotFound", $"Source directory not found: '{sourceDir}'.");
        }

        if (string.IsNullOrWhiteSpace(outputRaw))
        {
            return ValidationFailure(sourceDir, outputRaw, "ValidationMissingOutput", "Output .hep path is required.");
        }

        string outputHepPath;
        try
        {
            outputHepPath = Path.GetFullPath(outputRaw);
        }
        catch (Exception ex)
        {
            return new PackResult(
                Success: false,
                SourceDirectory: sourceDir,
                OutputHepPath: outputRaw,
                EntryCount: 0,
                OutputSizeBytes: 0,
                FunctionCount: 0,
                InstructionCount: 0,
                IncludesPrebuiltBytecode: false,
                WarningCount: 0,
                ErrorCount: 0,
                Diagnostics: [],
                ErrorMessage: ex.Message,
                Exception: ex);
        }

        if (Directory.Exists(outputHepPath))
        {
            return ValidationFailure(sourceDir, outputHepPath, "ValidationOutputIsDirectory", $"Output path is an existing directory: '{outputHepPath}'.");
        }

        IReadOnlyList<(string Key, string Value)>? appliedOverrides = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new PackProgress("StageLoadingConfig"));

            CompilerOptionsOverride? effectiveOverride = ResolveEffectiveOverride(request);
            appliedOverrides = effectiveOverride?.DescribeOverrides();
            bool initialIncludeDotDirs = effectiveOverride?.IncludeDotDirectories ?? false;

            using var vfs = new PhysicalDirectoryVfs(sourceDir, includeDotDirectories: initialIncludeDotDirs);
            ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
            CompilerOptions compilerOptions = effectiveOverride is not null
                ? effectiveOverride.ApplyTo(config.CompilerOptions)
                : config.CompilerOptions;
            ConfigLoadResult effectiveConfig = ReferenceEquals(compilerOptions, config.CompilerOptions)
                ? config
                : config with { CompilerOptions = compilerOptions };
            bool effectiveIncludeDotDirs = compilerOptions.IncludeDotDirectories;

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new PackProgress("StageLoadingCsv"));
            GameData gameData = CsvGameDataLoader.Default.Load(vfs, compilerOptions);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new PackProgress("StageCompiling"));
            CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, compilerOptions.IgnoreCase);
            var compiler = new ErbProjectCompiler(compilerOptions, external, effectiveConfig, gameData);
            CompilationResult compileResult = compiler.CompileProject(vfs, throwOnError: true);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new PackProgress("StagePackingPlugins"));

            Func<string, bool>? baseFilter = BuildIncludeFilter(
                sourceDir,
                outputHepPath,
                request.CompiledOnly,
                request.ExcludePaths,
                effectiveIncludeDotDirs);

            ShippedPlugins? shipped = null;
            Func<string, bool>? filter = baseFilter;
            List<Diagnostic> allDiagnostics = [.. compileResult.Diagnostics];
            if (request.IncludePlugins)
            {
                shipped = PluginPackageWriter.PackShipped(sourceDir, include: baseFilter);
                foreach (PluginLoadResult pluginResult in shipped.Results)
                {
                    allDiagnostics.AddRange(pluginResult.Problems);
                }

                if (shipped.Failed)
                {
                    int pluginErrors = allDiagnostics.Count(static d => d.Severity == DiagnosticSeverity.Error);
                    int pluginWarnings = allDiagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);
                    return new PackResult(
                        Success: false,
                        SourceDirectory: sourceDir,
                        OutputHepPath: outputHepPath,
                        EntryCount: 0,
                        OutputSizeBytes: 0,
                        FunctionCount: compileResult.Module.Functions.Length,
                        InstructionCount: compileResult.Module.Instructions.Length,
                        IncludesPrebuiltBytecode: false,
                        WarningCount: pluginWarnings,
                        ErrorCount: pluginErrors,
                        Diagnostics: allDiagnostics,
                        ErrorMessage: "Shipped plugin packaging failed.",
                        AppliedCompilerOverrides: appliedOverrides);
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
                filter = BuildNoPluginsExclusionFilter(sourceDir, baseFilter);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new PackProgress("StagePacking"));

            bool hasBytecode = compileResult.Module.Functions.Length > 0 || compileResult.Module.Instructions.Length > 0;
            ReadOnlyMemory<byte>? prebuiltBytes = null;
            long uncompressedHebBytes = 0L;
            if (hasBytecode)
            {
                byte[] raw = BytecodeSerializer.Serialize(
                    compileResult.Module,
                    options: new BytecodeReadOptions { SoftLimitApprovalCallback = static _ => true });
                if (raw.Length > 0)
                {
                    prebuiltBytes = raw;
                    uncompressedHebBytes = raw.LongLength;
                }
                else
                {
                    hasBytecode = false;
                }
            }

            HepWriteOptions writeOptions = new()
            {
                Compress = request.Compress,
                CompiledOnly = request.CompiledOnly,
                CompiledBytecodeModule = hasBytecode ? compileResult.Module : null,
                CompilerOptions = compilerOptions,
            };

            HepHeaderV2 header = HepPackageWriter.PackDirectoryV2(
                sourceDirectory: sourceDir,
                outputHepPath: outputHepPath,
                options: writeOptions,
                prebuiltBytecode: prebuiltBytes,
                prebuiltBytecodeVirtualPath: HepPackageWriter.DefaultPrebuiltBytecodePath,
                includeFileFilter: filter,
                includeDotDirectories: effectiveIncludeDotDirs,
                extraEntries: shipped is { Entries.IsEmpty: false } ? shipped.Entries : null);

            long sizeBytes = new FileInfo(outputHepPath).Length;
            int warnings = allDiagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);
            IReadOnlyList<PackSoftLimitWarning>? softLimitWarnings = BuildPackSoftLimitWarnings(
                outputHepPath,
                hasBytecode ? compileResult.Module : null,
                uncompressedHebBytes);

            return new PackResult(
                Success: true,
                SourceDirectory: sourceDir,
                OutputHepPath: outputHepPath,
                EntryCount: header.EntryCount,
                OutputSizeBytes: sizeBytes,
                FunctionCount: compileResult.Module.Functions.Length,
                InstructionCount: compileResult.Module.Instructions.Length,
                IncludesPrebuiltBytecode: hasBytecode,
                WarningCount: warnings,
                ErrorCount: 0,
                Diagnostics: allDiagnostics,
                AppliedCompilerOverrides: appliedOverrides,
                SoftLimitWarnings: softLimitWarnings,
                PackedPluginCount: shipped?.Included.Length ?? 0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EmueraCompileException ex)
        {
            int errors = ex.Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Error);
            int warnings = ex.Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);
            return new PackResult(
                Success: false,
                SourceDirectory: sourceDir,
                OutputHepPath: outputHepPath,
                EntryCount: 0,
                OutputSizeBytes: 0,
                FunctionCount: 0,
                InstructionCount: 0,
                IncludesPrebuiltBytecode: false,
                WarningCount: warnings,
                ErrorCount: errors,
                Diagnostics: ex.Diagnostics,
                ErrorMessage: ex.Message,
                Exception: ex,
                AppliedCompilerOverrides: appliedOverrides);
        }
        catch (Exception ex)
        {
            return new PackResult(
                Success: false,
                SourceDirectory: sourceDir,
                OutputHepPath: outputHepPath,
                EntryCount: 0,
                OutputSizeBytes: 0,
                FunctionCount: 0,
                InstructionCount: 0,
                IncludesPrebuiltBytecode: false,
                WarningCount: 0,
                ErrorCount: 0,
                Diagnostics: [],
                ErrorMessage: ex.Message,
                Exception: ex);
        }
    }

    internal static CompilerOptionsOverride? ResolveEffectiveOverride(PackRequest request)
    {
        CompilerOptionsOverride effective = request.CompilerOptionsOverride ?? new CompilerOptionsOverride();
        if (request.RandomMode == RandomModeOverride.OldSfmt)
        {
            effective = effective with { UseNewRandom = false };
        }
        else if (request.RandomMode == RandomModeOverride.NewRandom)
        {
            effective = effective with { UseNewRandom = true };
        }

        if (request.IncludeDotDirectories)
        {
            effective = effective with { IncludeDotDirectories = true };
        }

        return effective.HasAnyOverride ? effective : null;
    }

    private static Func<string, bool>? BuildIncludeFilter(
        string sourceDir,
        string outputHepPath,
        bool compiledOnly,
        IReadOnlyList<string>? excludes,
        bool includeDotDirectories)
    {
        List<string> effectiveExcludes = excludes is { Count: > 0 }
            ? [.. excludes]
            : [];

        // Guard against self-inclusion sharing violation if output .hep is placed inside sourceDir when compiledOnly is false.
        string normalizedSource = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string normalizedOutput = Path.GetFullPath(outputHepPath);
        if (normalizedOutput.StartsWith(normalizedSource, StringComparison.OrdinalIgnoreCase))
        {
            string relativeOut = Path.GetRelativePath(sourceDir, normalizedOutput);
            effectiveExcludes.Add(relativeOut);
        }

        if (compiledOnly)
        {
            return HepPackageWriter.CreateCompiledDistributionFilter(effectiveExcludes, includeDotDirectories);
        }

        if (effectiveExcludes.Count == 0)
        {
            return null;
        }

        var exactSet = new HashSet<string>(VfsPathNormalizer.Comparer);
        var prefixList = new List<string>();
        foreach (string raw in effectiveExcludes)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            bool dirPrefix = raw.EndsWith('/') || raw.EndsWith('\\');
            string norm = VfsPathNormalizer.Normalize(raw);
            if (norm.Length == 0)
            {
                continue;
            }

            if (dirPrefix)
            {
                prefixList.Add(norm + "/");
            }
            else
            {
                exactSet.Add(norm);
                prefixList.Add(norm + "/");
            }
        }

        return normalizedPath =>
        {
            if (exactSet.Contains(normalizedPath))
            {
                return false;
            }

            foreach (string prefix in prefixList)
            {
                if (normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        };
    }

    private static Func<string, bool> BuildNoPluginsExclusionFilter(
        string sourceDirectory,
        Func<string, bool>? baseFilter)
    {
        string pluginsRoot = Path.Combine(sourceDirectory, "plugins");
        var excludedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(pluginsRoot))
        {
            foreach (string dir in Directory.EnumerateDirectories(pluginsRoot))
            {
                string name = Path.GetFileName(dir);
                if (!name.StartsWith('.') && File.Exists(Path.Combine(dir, PluginManifest.FileName)))
                {
                    excludedFolders.Add("plugins/" + name + "/");
                }
            }
        }

        return normalizedPath =>
        {
            if (baseFilter is not null && !baseFilter(normalizedPath))
            {
                return false;
            }

            if (normalizedPath.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase))
            {
                string remainder = normalizedPath["plugins/".Length..];
                if (!remainder.Contains('/') && remainder.EndsWith(PluginPackage.Extension, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                foreach (string prefix in excludedFolders)
                {
                    if (normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            return true;
        };
    }

    internal static IReadOnlyList<PackSoftLimitWarning> EvaluateSoftLimitWarnings(
        BytecodeModule module,
        long uncompressedHebBytes,
        long? compressedHebBytes,
        string entryPath = HepPackageWriter.DefaultPrebuiltBytecodePath,
        long? maxSingleEntryUncompressedBytes = null,
        int? maxInstructionCount = null,
        int? maxStaticVariableCount = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        long entryCap = maxSingleEntryUncompressedBytes ?? HepReadOptions.Default.MaxSingleEntryUncompressedBytes;
        int insnCap = maxInstructionCount ?? BytecodeReadOptions.Default.MaxInstructionCount;
        int staticCap = maxStaticVariableCount ?? BytecodeReadOptions.Default.MaxStaticVariableCount;

        var list = new List<PackSoftLimitWarning>();
        if (uncompressedHebBytes > entryCap)
        {
            list.Add(new PackSoftLimitWarning(
                "SoftLimitWarningEntrySize",
                entryPath,
                uncompressedHebBytes,
                entryCap,
                uncompressedHebBytes,
                compressedHebBytes));
        }

        if (module.Instructions.Length > insnCap)
        {
            list.Add(new PackSoftLimitWarning(
                "SoftLimitWarningInstructionCount",
                entryPath,
                module.Instructions.Length,
                insnCap,
                uncompressedHebBytes,
                compressedHebBytes));
        }

        if (module.StaticVariables.Length > staticCap)
        {
            list.Add(new PackSoftLimitWarning(
                "SoftLimitWarningStaticVarCount",
                entryPath,
                module.StaticVariables.Length,
                staticCap,
                uncompressedHebBytes,
                compressedHebBytes));
        }

        return list;
    }

    private static IReadOnlyList<PackSoftLimitWarning>? BuildPackSoftLimitWarnings(
        string outputHepPath,
        BytecodeModule? module,
        long uncompressedHebBytes)
    {
        if (module is null || uncompressedHebBytes <= 0)
        {
            return null;
        }

        bool exceedsAny =
            uncompressedHebBytes > HepReadOptions.Default.MaxSingleEntryUncompressedBytes ||
            module.Instructions.Length > BytecodeReadOptions.Default.MaxInstructionCount ||
            module.StaticVariables.Length > BytecodeReadOptions.Default.MaxStaticVariableCount;
        if (!exceedsAny)
        {
            return null;
        }

        long? compressedBytes = TryReadPackedEntryCompressedBytes(
            outputHepPath,
            HepPackageWriter.DefaultPrebuiltBytecodePath);
        IReadOnlyList<PackSoftLimitWarning> warnings = EvaluateSoftLimitWarnings(
            module,
            uncompressedHebBytes,
            compressedBytes,
            HepPackageWriter.DefaultPrebuiltBytecodePath);
        return warnings.Count > 0 ? warnings : null;
    }

    private static long? TryReadPackedEntryCompressedBytes(string hepPath, string entryVirtualPath)
    {
        try
        {
            var opts = new HepReadOptions { SoftLimitApprovalCallback = static _ => true };
            using var vfs = new HepArchiveVfs(hepPath, options: opts);
            if (vfs.TryGetDescriptor(entryVirtualPath, out ArchiveEntryDescriptor descriptor) &&
                descriptor.StoredByteLength <= long.MaxValue)
            {
                return (long)descriptor.StoredByteLength;
            }
        }
        catch
        {
            // Non-fatal: pack succeeded; report warning without compressed size detail.
        }

        return null;
    }

    private static PackResult ValidationFailure(string sourceDir, string outputPath, string key, string fallbackMessage) =>
        new(
            Success: false,
            SourceDirectory: sourceDir,
            OutputHepPath: outputPath,
            EntryCount: 0,
            OutputSizeBytes: 0,
            FunctionCount: 0,
            InstructionCount: 0,
            IncludesPrebuiltBytecode: false,
            WarningCount: 0,
            ErrorCount: 0,
            Diagnostics: [],
            ValidationErrorKey: key,
            ErrorMessage: fallbackMessage);
}
