using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.VirtualFs;

namespace Hypera.Cli;

internal sealed class CliPluginRunOptions
{
    public bool AllowPlugins { get; set; } = true;
    public bool AllowShipped { get; set; } = true;
    public bool AllowPluginNetwork { get; set; }
    public bool PublicOnlyPluginNetwork { get; set; }
    public bool DeclarePluginInstructions { get; set; }
    public PluginConflictPolicy ConflictPolicy { get; set; } = PluginConflictPolicy.Override;
    public bool RequireVerified { get; set; }
    public bool PrintPluginReport { get; set; }
    public List<string> PluginDirectories { get; } = [];
    public string? PluginSettingsPath { get; set; }
    public string? PluginConfigPath { get; set; }
    public Dictionary<(string PluginId, string Key), string> PluginSecrets { get; } = [];
    public string? TrustBundlePath { get; set; }
    public string? TrustServiceUrl { get; set; }
    public string? TrustCacheDirectory { get; set; }
    public bool SyncTrust { get; set; }
    public bool DisableDefaultTrust { get; set; }
    public List<string> TrustRootKeyPaths { get; } = [];
    public List<string> AuthorKeyPaths { get; } = [];
}

/// <summary>
/// Implements the <c>hypera plugin</c> CLI subcommands (<c>check</c>, <c>pack</c>, <c>keygen</c>, <c>verify</c>, <c>list</c>)
/// and shared plugin discovery, trust, and policy resolution helpers for <c>hypera run</c> / <c>hypera pack</c>.
/// </summary>
internal static class CliPluginCommand
{
    public static int Handle(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintPluginUsage();
            return 0;
        }

        string sub = args[0].ToLowerInvariant();
        string[] subArgs = args[1..];
        return sub switch
        {
            "check" => HandleCheck(subArgs),
            "pack" => HandlePack(subArgs),
            "keygen" => HandleKeygen(subArgs),
            "verify" => HandleVerify(subArgs),
            "list" => HandleList(subArgs),
            "trust-sync" => HandleTrustSync(subArgs),
            "submit" => CliPluginTrustCommands.HandleSubmit(subArgs),
            "submission" => CliPluginTrustCommands.HandleSubmissionStatus(subArgs),
            "download" => CliPluginTrustCommands.HandleDownload(subArgs),
            _ => ReportUnknownSubcommand(sub),
        };
    }

    internal static bool TryConsumeRunPluginFlag(
        string[] args,
        ref int index,
        CliPluginRunOptions options,
        out string? error)
    {
        error = null;
        string arg = args[index];

        if (arg.Equals("--no-plugins", StringComparison.OrdinalIgnoreCase))
        {
            options.AllowPlugins = false;
            return true;
        }

        if (arg.Equals("--no-shipped-plugins", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("--no-shipped", StringComparison.OrdinalIgnoreCase))
        {
            options.AllowShipped = false;
            return true;
        }

        if (arg.Equals("--declare-plugin-instructions", StringComparison.OrdinalIgnoreCase))
        {
            options.DeclarePluginInstructions = true;
            return true;
        }

        if (arg.Equals("--strict-plugin-conflicts", StringComparison.OrdinalIgnoreCase))
        {
            options.ConflictPolicy = PluginConflictPolicy.Refuse;
            return true;
        }

        if (arg.Equals("--require-verified-plugins", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("--require-verified", StringComparison.OrdinalIgnoreCase))
        {
            options.RequireVerified = true;
            return true;
        }

        if (arg.Equals("--print-plugin-report", StringComparison.OrdinalIgnoreCase))
        {
            options.PrintPluginReport = true;
            return true;
        }

        if (TryReadValueOption(args, ref index, "--plugins-dir", out string? pluginsDir, out bool missingPluginsDir))
        {
            if (missingPluginsDir || string.IsNullOrWhiteSpace(pluginsDir))
            {
                error = "Missing directory path for '--plugins-dir'.";
                return false;
            }

            options.PluginDirectories.Add(pluginsDir);
            return true;
        }

        if (TryReadValueOption(args, ref index, "--plugin-settings", out string? settingsPath, out bool missingSettings))
        {
            if (missingSettings || string.IsNullOrWhiteSpace(settingsPath))
            {
                error = "Missing file path for '--plugin-settings'.";
                return false;
            }

            options.PluginSettingsPath = settingsPath;
            return true;
        }

        if (TryReadValueOption(args, ref index, "--trust-bundle", out string? bundlePath, out bool missingBundle))
        {
            if (missingBundle || string.IsNullOrWhiteSpace(bundlePath))
            {
                error = "Missing file path for '--trust-bundle'.";
                return false;
            }

            options.TrustBundlePath = bundlePath;
            return true;
        }

        if (TryReadValueOption(args, ref index, "--trust-root-key", out string? rootKeyPath, out bool missingRootKey))
        {
            if (missingRootKey || string.IsNullOrWhiteSpace(rootKeyPath))
            {
                error = "Missing file path for '--trust-root-key'.";
                return false;
            }

            options.TrustRootKeyPaths.Add(rootKeyPath);
            return true;
        }

        if (TryReadValueOption(args, ref index, "--author-key", out string? authorKeyPath, out bool missingAuthorKey))
        {
            if (missingAuthorKey || string.IsNullOrWhiteSpace(authorKeyPath))
            {
                error = "Missing file path for '--author-key'.";
                return false;
            }

            options.AuthorKeyPaths.Add(authorKeyPath);
            return true;
        }

        if (TryReadValueOption(args, ref index, "--trust-url", out string? trustUrl, out bool missingTrustUrl))
        {
            if (missingTrustUrl || string.IsNullOrWhiteSpace(trustUrl))
            {
                error = "Missing URL for '--trust-url'.";
                return false;
            }

            options.TrustServiceUrl = trustUrl;
            return true;
        }

        if (TryReadValueOption(args, ref index, "--trust-cache", out string? trustCache, out bool missingTrustCache))
        {
            if (missingTrustCache || string.IsNullOrWhiteSpace(trustCache))
            {
                error = "Missing directory path for '--trust-cache'.";
                return false;
            }

            options.TrustCacheDirectory = trustCache;
            return true;
        }

        if (arg.Equals("--sync-trust", StringComparison.OrdinalIgnoreCase))
        {
            options.SyncTrust = true;
            return true;
        }

        if (arg.Equals("--no-default-trust", StringComparison.OrdinalIgnoreCase))
        {
            options.DisableDefaultTrust = true;
            return true;
        }

        if (arg.Equals("--allow-plugin-network", StringComparison.OrdinalIgnoreCase))
        {
            options.AllowPluginNetwork = true;
            return true;
        }

        if (arg.Equals("--plugin-network-public-only", StringComparison.OrdinalIgnoreCase))
        {
            options.AllowPluginNetwork = true;
            options.PublicOnlyPluginNetwork = true;
            return true;
        }

        if (TryReadValueOption(args, ref index, "--plugin-config", out string? cfgPath, out bool missingCfg))
        {
            if (missingCfg || string.IsNullOrWhiteSpace(cfgPath))
            {
                error = "Missing file path for '--plugin-config'.";
                return false;
            }

            options.PluginConfigPath = cfgPath;
            return true;
        }

        if (TryReadValueOption(args, ref index, "--plugin-secret", out string? rawSecret, out bool missingSecret))
        {
            if (missingSecret || string.IsNullOrWhiteSpace(rawSecret) || !TryParseSecretAssignment(rawSecret, fromEnv: false, out string pid, out string skey, out string sval, out error))
            {
                error ??= "Expected '--plugin-secret <pluginId>:<key>=<value>'.";
                return false;
            }

            options.PluginSecrets[(pid, skey)] = sval;
            return true;
        }

        if (TryReadValueOption(args, ref index, "--plugin-secret-env", out string? envSecret, out bool missingEnvSecret))
        {
            if (missingEnvSecret || string.IsNullOrWhiteSpace(envSecret) || !TryParseSecretAssignment(envSecret, fromEnv: true, out string pid, out string skey, out string sval, out error))
            {
                error ??= "Expected '--plugin-secret-env <pluginId>:<key>=<ENV_VAR>'.";
                return false;
            }

            options.PluginSecrets[(pid, skey)] = sval;
            return true;
        }

        return false;
    }

    internal static bool ValidateRunPluginOptions(CliPluginRunOptions options, out string? error)
    {
        if (!string.IsNullOrWhiteSpace(options.TrustBundlePath) && options.TrustRootKeyPaths.Count == 0)
        {
            error = "'--trust-bundle' requires at least one '--trust-root-key <public-key-file>'.";
            return false;
        }

        error = null;
        return true;
    }

    internal static bool TryBuildPluginPolicy(
        CliPluginRunOptions options,
        out PluginPolicy policy,
        out string? error)
    {
        error = null;
        IPluginTrustProvider? trustProvider = null;

        if (!string.IsNullOrWhiteSpace(options.TrustBundlePath))
        {
            if (!TryLoadTrustBundle(
                    options.TrustBundlePath,
                    options.TrustRootKeyPaths,
                    options.AuthorKeyPaths,
                    out PluginTrustBundle? bundle,
                    out error))
            {
                policy = PluginPolicy.Default;
                return false;
            }

            trustProvider = bundle;
        }
        else if (!options.DisableDefaultTrust)
        {
            if (!TryCreateDefaultTrustClient(
                    options.TrustServiceUrl,
                    options.TrustCacheDirectory,
                    options.TrustRootKeyPaths,
                    options.AuthorKeyPaths,
                    out PluginTrustClient? client,
                    out error))
            {
                policy = PluginPolicy.Default;
                return false;
            }

            using (client!)
            {
                if (options.SyncTrust)
                {
                    PluginTrustRefreshResult synced = client.RefreshAsync(force: true).GetAwaiter().GetResult();
                    if (!string.IsNullOrWhiteSpace(synced.Warning))
                    {
                        Console.Error.WriteLine($"[hypera] warning: {synced.Warning}");
                    }

                    trustProvider = synced.Bundle;
                }
                else
                {
                    PluginTrustLocalSnapshot local = client.LoadLocal();
                    if (!string.IsNullOrWhiteSpace(local.Warning))
                    {
                        Console.Error.WriteLine($"[hypera] warning: {local.Warning}");
                    }

                    trustProvider = local.Bundle;
                }
            }
        }

        policy = new PluginPolicy
        {
            AllowPlugins = options.AllowPlugins,
            AllowShipped = options.AllowShipped,
            AutoEnableNewPlugins = true,
            Conflicts = options.ConflictPolicy,
            Trust = trustProvider,
            RequireVerified = options.RequireVerified,
        };
        return true;
    }

    internal static bool TryResolveForVfs(
        IVirtualFileSystem? gameVfs,
        string? defaultConfigDir,
        CliPluginRunOptions options,
        PluginPolicy policy,
        bool persistSettings,
        out PluginCatalog catalog,
        out PluginResolution resolution,
        out string? error)
    {
        error = null;
        if (!policy.AllowPlugins)
        {
            catalog = new PluginCatalog([], []);
            resolution = new PluginResolution([], [], PluginSettings.Empty);
            return true;
        }

        var sources = new List<PluginSource>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in options.PluginDirectories)
        {
            string full = Path.GetFullPath(dir);
            if (seenDirs.Add(full))
            {
                sources.Add(PluginSource.FromDirectory(full));
            }
        }

        if (gameVfs is not null && policy.AllowShipped)
        {
            sources.Add(PluginSource.FromPackage(gameVfs, "plugins"));
        }

        string? settingsPath = ResolveSettingsPath(options.PluginSettingsPath, defaultConfigDir, out bool explicitSettingsPath);
        PluginSettings settings = PluginSettings.Empty;
        bool loadedExistingSettings = false;
        if (!string.IsNullOrWhiteSpace(settingsPath) && File.Exists(settingsPath))
        {
            byte[] raw;
            try
            {
                raw = File.ReadAllBytes(settingsPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"Failed to read plugin settings '{settingsPath}': {ex.Message}";
                catalog = new PluginCatalog([], []);
                resolution = new PluginResolution([], [], PluginSettings.Empty);
                return false;
            }

            if (!PluginSettings.TryParse(raw, settingsPath, out PluginSettings parsed, out Diagnostic? parseProblem))
            {
                if (parseProblem is { } diag)
                {
                    Console.Error.WriteLine($"[hypera] warning: {FormatDiagnostic(diag)}");
                }
                if (explicitSettingsPath)
                {
                    error = $"Invalid plugin settings file '{settingsPath}'.";
                    catalog = new PluginCatalog([], []);
                    resolution = new PluginResolution([], [], PluginSettings.Empty);
                    return false;
                }
            }
            else
            {
                settings = parsed;
                loadedExistingSettings = true;
            }
        }

        catalog = PluginCatalog.Scan(sources);
        resolution = PluginSelection.Resolve(catalog.Plugins, settings, policy);

        if (persistSettings &&
            !string.IsNullOrWhiteSpace(settingsPath) &&
            (explicitSettingsPath || loadedExistingSettings) &&
            !resolution.Settings.Equals(settings))
        {
            TryWriteSettingsAtomically(settingsPath, resolution.Settings, reportErrors: explicitSettingsPath);
        }

        return true;
    }

    internal static void ReportPluginDiagnostics(
        PluginCatalog catalog,
        PluginResolution resolution,
        TextWriter stderr)
    {
        foreach (PluginLoadResult broken in catalog.Broken)
        {
            foreach (Diagnostic problem in broken.Problems)
            {
                stderr.WriteLine($"[hypera] plugin error: {broken.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
            }
        }

        foreach (LeftOutPlugin leftOut in resolution.LeftOut)
        {
            stderr.WriteLine($"[hypera] plugin skipped ({leftOut.Candidate.Package.Id}): {leftOut.Reason.Code}: {leftOut.Reason.FormatMessage(HyperaLocalizer.Default)}");
        }

        foreach (Diagnostic note in resolution.Notes)
        {
            stderr.WriteLine($"[hypera] plugin note: {note.Code}: {note.FormatMessage(HyperaLocalizer.Default)}");
        }
    }

    internal static void ReportShippedPackFailures(ShippedPlugins shipped, TextWriter stderr)
    {
        foreach (PluginLoadResult result in shipped.Results)
        {
            if (result.Package is not null)
            {
                continue;
            }

            foreach (Diagnostic problem in result.Problems)
            {
                stderr.WriteLine($"[hypera] plugin {problem.Severity.ToString().ToLowerInvariant()}: {result.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
            }

            stderr.WriteLine($"[hypera] hint: fix the plugin or pass --exclude \"{PluginPackageWriter.ExclusionOf(result)}\" (or --no-plugins).");
        }
    }

    internal static void ReportShippedPackWarnings(ShippedPlugins shipped, TextWriter stderr)
    {
        foreach (PluginLoadResult result in shipped.Results)
        {
            foreach (Diagnostic problem in result.Problems)
            {
                if (problem.Severity == DiagnosticSeverity.Warning)
                {
                    stderr.WriteLine($"[hypera] plugin warning: {result.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
                }
            }
        }
    }

    internal static Func<string, bool> CreateNoPluginsExclusionFilter(string sourceDirectory, Func<string, bool>? baseFilter)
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

    private static int HandleCheck(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera plugin check <plugin-dir-or-hpx>");
            return 2;
        }

        string targetPath = args[0];
        if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
        {
            Console.Error.WriteLine($"[hypera] Plugin path not found: '{targetPath}'.");
            return 2;
        }

        PluginLoadResult result = PluginPackage.Check(targetPath);
        foreach (Diagnostic problem in result.Problems)
        {
            TextWriter writer = problem.Severity == DiagnosticSeverity.Error ? Console.Error : Console.Out;
            writer.WriteLine($"[{problem.Severity.ToString().ToLowerInvariant()}] {result.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
        }

        if (result.Package is not { } pkg)
        {
            int errors = result.Problems.Count(static d => d.Severity == DiagnosticSeverity.Error);
            Console.Error.WriteLine($"[hypera] Plugin check failed ({errors} error(s)).");
            return 1;
        }

        if (PluginSelection.CheckEngine(pkg) is { } engineCheck)
        {
            Console.Error.WriteLine($"[warning] {result.PlaceOf(engineCheck)}: {engineCheck.Code}: {engineCheck.FormatMessage(HyperaLocalizer.Default)}");
        }

        Console.WriteLine($"Plugin ID:      {pkg.Id}");
        Console.WriteLine($"Name:           {pkg.Manifest.Name}");
        Console.WriteLine($"Version:        {pkg.Version}");
        if (!string.IsNullOrWhiteSpace(pkg.Manifest.Author))
        {
            Console.WriteLine($"Author:         {pkg.Manifest.Author}");
        }

        Console.WriteLine($"Engine API:     {pkg.Manifest.Engine} (host offers {PluginInterface.Version})");
        Console.WriteLine($"Priority:       {pkg.Manifest.Priority}");
        if (pkg.Manifest.State != pkg.Id)
        {
            Console.WriteLine($"Shared State:   {pkg.Manifest.State}");
        }

        Console.WriteLine($"Instructions:   {pkg.Manifest.Instructions.Length}");
        Console.WriteLine($"Wraps:          {pkg.Manifest.Wraps.Length}");
        if (!pkg.Manifest.Requires.IsEmpty || !pkg.Manifest.After.IsEmpty || !pkg.Manifest.Replaces.IsEmpty)
        {
            Console.WriteLine($"Relations:      requires={pkg.Manifest.Requires.Length}, after={pkg.Manifest.After.Length}, replaces={pkg.Manifest.Replaces.Length}");
        }

        Console.WriteLine($"Fingerprint:    {pkg.Fingerprint}");
        Console.WriteLine($"Package Digest: {pkg.PackageDigest}");
        Console.WriteLine(pkg.Signature is { } sig
            ? $"Signature:      {sig.Algorithm} (keyId={sig.KeyId})"
            : "Signature:      unsigned");
        return 0;
    }

    private static int HandlePack(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera plugin pack <plugin-dir-or-hpx> [-o <out.hpx>] [--sign-key <private-key-file>]");
            return 2;
        }

        string sourcePath = args[0];
        if (!Directory.Exists(sourcePath) && !File.Exists(sourcePath))
        {
            Console.Error.WriteLine($"[hypera] Plugin source not found: '{sourcePath}'.");
            return 2;
        }

        string? outputPath = null;
        string? signKeyPath = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (TryReadValueOption(args, ref i, "-o", out string? outVal, out bool missingOut) ||
                TryReadValueOption(args, ref i, "--output", out outVal, out missingOut))
            {
                if (missingOut || string.IsNullOrWhiteSpace(outVal))
                {
                    Console.Error.WriteLine("[hypera] Missing value for '--output'.");
                    return 2;
                }

                outputPath = outVal;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--sign-key", out string? keyVal, out bool missingKey))
            {
                if (missingKey || string.IsNullOrWhiteSpace(keyVal))
                {
                    Console.Error.WriteLine("[hypera] Missing value for '--sign-key'.");
                    return 2;
                }

                signKeyPath = keyVal;
                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin pack': '{args[i]}'.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            string fullSource = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            outputPath = Directory.Exists(fullSource)
                ? Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileName(fullSource) + PluginPackage.Extension)
                : Path.Combine(
                    Directory.GetCurrentDirectory(),
                    Path.GetFileNameWithoutExtension(fullSource) + (signKeyPath is not null ? ".signed" : ".repacked") + PluginPackage.Extension);
        }

        PluginSigner? signer = null;
        if (!string.IsNullOrWhiteSpace(signKeyPath))
        {
            if (!TryLoadKeyBytes(signKeyPath, out byte[] privateKeyBytes, out string? keyError))
            {
                Console.Error.WriteLine($"[hypera] {keyError}");
                return 1;
            }

            try
            {
                byte[] publicKey = HepPqcSigner.DerivePublicKey(privateKeyBytes);
                signer = new PluginSigner(publicKey, (msg, ctx) => HepPqcSigner.Sign(msg, privateKeyBytes, ctx));
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException or InvalidDataException)
            {
                Console.Error.WriteLine($"[hypera] Failed to load ML-DSA-87 signing key '{signKeyPath}': {ex.Message}");
                return 1;
            }
        }

        try
        {
            string fullOutput = Path.GetFullPath(outputPath);
            string? parentDir = Path.GetDirectoryName(fullOutput);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            PluginLoadResult result = signer is not null
                ? PluginPackageWriter.PackSigned(sourcePath, fullOutput, signer)
                : PluginPackageWriter.Pack(sourcePath, fullOutput);

            foreach (Diagnostic problem in result.Problems)
            {
                TextWriter writer = problem.Severity == DiagnosticSeverity.Error ? Console.Error : Console.Out;
                writer.WriteLine($"[{problem.Severity.ToString().ToLowerInvariant()}] {result.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
            }

            if (result.Package is not { } pkg)
            {
                Console.Error.WriteLine("[hypera] Plugin pack failed.");
                return 1;
            }

            long sizeBytes = new FileInfo(fullOutput).Length;
            Console.WriteLine(signer is not null
                ? $"[hypera] Packed and signed plugin '{pkg.Id}' v{pkg.Version} ({sizeBytes:N0} bytes, keyId={signer.KeyId}) -> '{fullOutput}'."
                : $"[hypera] Packed plugin '{pkg.Id}' v{pkg.Version} ({sizeBytes:N0} bytes, unsigned) -> '{fullOutput}'.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            Console.Error.WriteLine($"[hypera] Failed to pack plugin: {ex.Message}");
            return 1;
        }
    }

    private static int HandleKeygen(string[] args)
    {
        string? privateKeyOut = null;
        string? publicKeyOut = null;
        bool exportPkcs8 = false;
        bool exportSpki = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (TryReadValueOption(args, ref i, "-o", out string? outVal, out bool missingOut) ||
                TryReadValueOption(args, ref i, "--output", out outVal, out missingOut))
            {
                if (missingOut || string.IsNullOrWhiteSpace(outVal))
                {
                    Console.Error.WriteLine("[hypera] Missing output file path for '--output'.");
                    return 2;
                }

                privateKeyOut = outVal;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--public-key", out string? pubVal, out bool missingPub))
            {
                if (missingPub || string.IsNullOrWhiteSpace(pubVal))
                {
                    Console.Error.WriteLine("[hypera] Missing output file path for '--public-key'.");
                    return 2;
                }

                publicKeyOut = pubVal;
                continue;
            }

            if (args[i].Equals("--pkcs8", StringComparison.OrdinalIgnoreCase))
            {
                exportPkcs8 = true;
                continue;
            }

            if (args[i].Equals("--spki", StringComparison.OrdinalIgnoreCase))
            {
                exportSpki = true;
                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin keygen': '{args[i]}'.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(privateKeyOut))
        {
            Console.Error.WriteLine("Usage: hypera plugin keygen -o <private.key> [--public-key <public.key>] [--pkcs8] [--spki]");
            return 2;
        }

        try
        {
            HepPqcKeyPair pair = HepPqcSigner.GenerateKeyPair();
            string fullPriv = Path.GetFullPath(privateKeyOut);
            string fullPub = string.IsNullOrWhiteSpace(publicKeyOut)
                ? fullPriv + ".pub"
                : Path.GetFullPath(publicKeyOut);

            Directory.CreateDirectory(Path.GetDirectoryName(fullPriv)!);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPub)!);

            byte[] privBytes = exportPkcs8
                ? HepPqcSigner.ExportPkcs8PrivateKey(pair.PrivateSeed ?? pair.PrivateKey)
                : pair.PrivateKey;
            byte[] pubBytes = exportSpki
                ? HepPqcSigner.ExportSubjectPublicKeyInfo(pair.PublicKey)
                : pair.PublicKey;

            File.WriteAllBytes(fullPriv, privBytes);
            File.WriteAllBytes(fullPub, pubBytes);

            Console.WriteLine($"[hypera] Generated ML-DSA-87 key pair.");
            Console.WriteLine($"Key ID:      {pair.KeyId}");
            Console.WriteLine($"Private Key: {fullPriv} ({privBytes.Length:N0} bytes)");
            Console.WriteLine($"Public Key:  {fullPub} ({pubBytes.Length:N0} bytes)");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Console.Error.WriteLine($"[hypera] Failed to generate ML-DSA-87 key pair: {ex.Message}");
            return 1;
        }
    }

    private static int HandleVerify(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera plugin verify <file.hpx> [--public-key <pub>] [--trust-bundle <bundle.json> --trust-root-key <root.pub>... [--author-key <pub>...]] [--require-verified]");
            return 2;
        }

        string targetPath = args[0];
        if (!File.Exists(targetPath))
        {
            Console.Error.WriteLine($"[hypera] Plugin archive not found: '{targetPath}'.");
            return 2;
        }

        string? publicKeyPath = null;
        string? trustBundlePath = null;
        string? trustUrl = null;
        string? trustCache = null;
        var rootKeyPaths = new List<string>();
        var authorKeyPaths = new List<string>();
        bool requireVerified = false;
        bool syncTrust = false;
        bool disableDefaultTrust = false;

        for (int i = 1; i < args.Length; i++)
        {
            if (TryReadValueOption(args, ref i, "--public-key", out string? pubVal, out bool missingPub))
            {
                if (missingPub || string.IsNullOrWhiteSpace(pubVal))
                {
                    Console.Error.WriteLine("[hypera] Missing path for '--public-key'.");
                    return 2;
                }

                publicKeyPath = pubVal;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--trust-bundle", out string? bundleVal, out bool missingBundle))
            {
                if (missingBundle || string.IsNullOrWhiteSpace(bundleVal))
                {
                    Console.Error.WriteLine("[hypera] Missing path for '--trust-bundle'.");
                    return 2;
                }

                trustBundlePath = bundleVal;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--trust-root-key", out string? rootVal, out bool missingRoot))
            {
                if (missingRoot || string.IsNullOrWhiteSpace(rootVal))
                {
                    Console.Error.WriteLine("[hypera] Missing path for '--trust-root-key'.");
                    return 2;
                }

                rootKeyPaths.Add(rootVal);
                continue;
            }

            if (TryReadValueOption(args, ref i, "--author-key", out string? authorVal, out bool missingAuthor))
            {
                if (missingAuthor || string.IsNullOrWhiteSpace(authorVal))
                {
                    Console.Error.WriteLine("[hypera] Missing path for '--author-key'.");
                    return 2;
                }

                authorKeyPaths.Add(authorVal);
                continue;
            }

            if (TryReadValueOption(args, ref i, "--trust-url", out string? urlVal, out bool missingUrl))
            {
                if (missingUrl || string.IsNullOrWhiteSpace(urlVal))
                {
                    Console.Error.WriteLine("[hypera] Missing URL for '--trust-url'.");
                    return 2;
                }

                trustUrl = urlVal;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--trust-cache", out string? cacheVal, out bool missingCache))
            {
                if (missingCache || string.IsNullOrWhiteSpace(cacheVal))
                {
                    Console.Error.WriteLine("[hypera] Missing directory for '--trust-cache'.");
                    return 2;
                }

                trustCache = cacheVal;
                continue;
            }

            if (args[i].Equals("--sync-trust", StringComparison.OrdinalIgnoreCase))
            {
                syncTrust = true;
                continue;
            }

            if (args[i].Equals("--no-default-trust", StringComparison.OrdinalIgnoreCase))
            {
                disableDefaultTrust = true;
                continue;
            }

            if (args[i].Equals("--require-verified", StringComparison.OrdinalIgnoreCase))
            {
                requireVerified = true;
                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin verify': '{args[i]}'.");
            return 2;
        }

        if (!string.IsNullOrWhiteSpace(trustBundlePath) && rootKeyPaths.Count == 0)
        {
            Console.Error.WriteLine("[hypera] '--trust-bundle' requires at least one '--trust-root-key <public-key-file>'.");
            return 2;
        }

        PluginLoadResult opened = PluginPackage.Open(targetPath);
        if (opened.Package is not { } pkg)
        {
            foreach (Diagnostic problem in opened.Problems)
            {
                Console.Error.WriteLine($"[error] {opened.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
            }

            return 1;
        }

        Console.WriteLine($"Plugin ID:      {pkg.Id} v{pkg.Version}");
        Console.WriteLine($"Fingerprint:    {pkg.Fingerprint}");
        Console.WriteLine($"Package Digest: {pkg.PackageDigest}");
        Console.WriteLine(pkg.Signature is { } sig
            ? $"Signature:      {sig.Algorithm} (keyId={sig.KeyId})"
            : "Signature:      unsigned");

        if (!string.IsNullOrWhiteSpace(publicKeyPath))
        {
            if (!TryLoadKeyBytes(publicKeyPath, out byte[] pubBytes, out string? keyError))
            {
                Console.Error.WriteLine($"[hypera] {keyError}");
                return 1;
            }

            bool ok = pkg.VerifySignature(pubBytes);
            Console.WriteLine($"Key Verify:     {(ok ? "VALID" : "FAILED")}");
            if (!ok)
            {
                return 1;
            }
        }

        if (!string.IsNullOrWhiteSpace(trustBundlePath))
        {
            if (!TryLoadTrustBundle(trustBundlePath, rootKeyPaths, authorKeyPaths, out PluginTrustBundle? bundle, out string? bundleError))
            {
                Console.Error.WriteLine($"[hypera] {bundleError}");
                return 1;
            }

            PluginTrust trust = bundle!.Evaluate(pkg);
            Console.WriteLine($"Trust State:    {trust.State}");
            if (trust.Author is { } author)
            {
                Console.WriteLine($"Author:         {author.Name} ({author.Id}) [{string.Join(", ", author.Namespaces)}]");
            }

            if (trust.Revocation is { } rev)
            {
                Console.WriteLine($"Revocation:     {rev.Kind} ({rev.Reason}){(rev.Note is not null ? ": " + rev.Note : string.Empty)}");
            }

            if (!trust.ForeignIds.IsDefaultOrEmpty)
            {
                Console.WriteLine($"Foreign IDs:    {string.Join(", ", trust.ForeignIds)}");
            }

            if (trust.Reason is { } reason)
            {
                Console.WriteLine($"Reason:         {reason.Code}: {reason.FormatMessage(HyperaLocalizer.Default)}");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (bundle.IsStale(now))
            {
                Console.Error.WriteLine($"[hypera] warning: trust bundle expired at {bundle.ExpiresAt:O}.");
            }

            if (trust.MustNotRun || (requireVerified && trust.State != PluginTrustState.Verified))
            {
                return 1;
            }

            return 0;
        }

        if (string.IsNullOrWhiteSpace(publicKeyPath))
        {
            if (!disableDefaultTrust)
            {
                if (!TryCreateDefaultTrustClient(trustUrl, trustCache, rootKeyPaths, authorKeyPaths, out PluginTrustClient? client, out string? clientErr))
                {
                    Console.Error.WriteLine($"[hypera] {clientErr}");
                    return 1;
                }

                using (client!)
                {
                    PluginTrustBundle? defaultBundle;
                    string? trustWarning;
                    if (syncTrust)
                    {
                        PluginTrustRefreshResult synced = client.RefreshAsync(force: true).GetAwaiter().GetResult();
                        defaultBundle = synced.Bundle;
                        trustWarning = synced.Warning;
                    }
                    else
                    {
                        PluginTrustLocalSnapshot local = client.LoadLocal();
                        defaultBundle = local.Bundle;
                        trustWarning = local.Warning;
                    }

                    if (!string.IsNullOrWhiteSpace(trustWarning))
                    {
                        Console.Error.WriteLine($"[hypera] warning: {trustWarning}");
                    }

                    if (defaultBundle is not null)
                    {
                        if (syncTrust)
                        {
                            defaultBundle = client.HydrateMissingKeysAsync(defaultBundle, [pkg]).GetAwaiter().GetResult();
                        }

                        PluginTrust defaultTrust = defaultBundle.Evaluate(pkg);
                        Console.WriteLine($"Trust Issuer:   {defaultBundle.Mark.Issuer} (v{defaultBundle.Mark.Version})");
                        Console.WriteLine($"Trust State:    {defaultTrust.State}");
                        if (defaultTrust.Author is { } author)
                        {
                            Console.WriteLine($"Author:         {author.Name} ({author.Id}) [{string.Join(", ", author.Namespaces)}]");
                        }

                        if (defaultTrust.Revocation is { } rev)
                        {
                            Console.WriteLine($"Revocation:     {rev.Kind} ({rev.Reason}){(rev.Note is not null ? ": " + rev.Note : string.Empty)}");
                        }

                        if (!defaultTrust.ForeignIds.IsDefaultOrEmpty)
                        {
                            Console.WriteLine($"Foreign IDs:    {string.Join(", ", defaultTrust.ForeignIds)}");
                        }

                        if (defaultTrust.Reason is { } reason)
                        {
                            Console.WriteLine($"Reason:         {reason.Code}: {reason.FormatMessage(HyperaLocalizer.Default)}");
                        }

                        if (defaultTrust.MustNotRun || (requireVerified && defaultTrust.State != PluginTrustState.Verified))
                        {
                            return 1;
                        }

                        return 0;
                    }
                }
            }

            PluginTrust noData = PluginTrust.WithoutTrustData(pkg);
            Console.WriteLine($"Trust State:    {noData.State}");
            if (requireVerified)
            {
                return 1;
            }
        }

        return 0;
    }

    private static int HandleTrustSync(string[] args)
    {
        string? trustUrl = null;
        string? trustCache = null;
        var rootKeyPaths = new List<string>();
        bool force = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "-h" or "--help")
            {
                Console.WriteLine("Usage: hypera plugin trust-sync [--trust-url <url>] [--trust-root-key <pub>...] [--trust-cache <dir>] [--force]");
                return 0;
            }

            if (TryReadValueOption(args, ref i, "--trust-url", out string? urlVal, out bool missingUrl))
            {
                if (missingUrl || string.IsNullOrWhiteSpace(urlVal))
                {
                    Console.Error.WriteLine("[hypera] Missing URL for '--trust-url'.");
                    return 2;
                }

                trustUrl = urlVal;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--trust-cache", out string? cacheVal, out bool missingCache))
            {
                if (missingCache || string.IsNullOrWhiteSpace(cacheVal))
                {
                    Console.Error.WriteLine("[hypera] Missing directory for '--trust-cache'.");
                    return 2;
                }

                trustCache = cacheVal;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--trust-root-key", out string? rootVal, out bool missingRoot))
            {
                if (missingRoot || string.IsNullOrWhiteSpace(rootVal))
                {
                    Console.Error.WriteLine("[hypera] Missing path for '--trust-root-key'.");
                    return 2;
                }

                rootKeyPaths.Add(rootVal);
                continue;
            }

            if (args[i].Equals("--force", StringComparison.OrdinalIgnoreCase))
            {
                force = true;
                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin trust-sync': '{args[i]}'.");
            return 2;
        }

        if (!TryCreateDefaultTrustClient(trustUrl, trustCache, rootKeyPaths, [], out PluginTrustClient? client, out string? error))
        {
            Console.Error.WriteLine($"[hypera] {error}");
            return 1;
        }

        using (client!)
        {
            PluginTrustRefreshResult res = client.RefreshAsync(force: force).GetAwaiter().GetResult();
            Console.WriteLine($"Trust Service:  {client.ServiceBaseUrl ?? "(offline)"}");
            Console.WriteLine($"Status:         {(res.Updated ? "UPDATED" : res.NotModified ? "UP-TO-DATE (304)" : res.Skipped ? "CACHED" : "FALLBACK")}");
            if (res.Bundle is { } bundle)
            {
                Console.WriteLine($"Issuer:         {bundle.Mark.Issuer}");
                Console.WriteLine($"Version:        {bundle.Mark.Version}");
                Console.WriteLine($"Issued At:      {bundle.Mark.IssuedAt:yyyy-MM-ddTHH:mm:ssZ}");
                Console.WriteLine($"Expires At:     {bundle.ExpiresAt:yyyy-MM-ddTHH:mm:ssZ}");
                Console.WriteLine($"Authors:        {bundle.Authors.Length}");
                Console.WriteLine($"Revocations:    {bundle.Revocations.Count()}");
                if (!string.IsNullOrWhiteSpace(res.ETag))
                {
                    Console.WriteLine($"ETag:           {res.ETag}");
                }
            }

            if (!string.IsNullOrWhiteSpace(res.Warning))
            {
                Console.Error.WriteLine($"[hypera] warning: {res.Warning}");
            }

            return res.Bundle is not null ? 0 : 1;
        }
    }

    internal static bool TryLoadPluginConfigValues(
        CliPluginRunOptions options,
        string? defaultConfigDir,
        out PluginConfigValues values,
        out string? error)
    {
        values = PluginConfigValues.Empty;
        error = null;
        string? path = !string.IsNullOrWhiteSpace(options.PluginConfigPath)
            ? Path.GetFullPath(options.PluginConfigPath)
            : !string.IsNullOrWhiteSpace(defaultConfigDir)
                ? Path.Combine(defaultConfigDir, "plugin-settings.json")
                : null;
        bool isExplicit = !string.IsNullOrWhiteSpace(options.PluginConfigPath);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            if (isExplicit)
            {
                error = $"Plugin config file not found: '{path}'.";
                return false;
            }

            return true;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(path);
            if (!PluginConfigValues.TryParse(raw, path, out values, out Diagnostic? problem))
            {
                if (problem is { } diag)
                {
                    Console.Error.WriteLine($"[hypera] warning: {FormatDiagnostic(diag)}");
                }

                if (isExplicit)
                {
                    error = $"Invalid plugin config file '{path}'.";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Failed to read plugin config '{path}': {ex.Message}";
            return !isExplicit;
        }
    }

    private static bool TryParseSecretAssignment(
        string raw,
        bool fromEnv,
        out string pluginId,
        out string key,
        out string value,
        out string? error)
    {
        pluginId = string.Empty;
        key = string.Empty;
        value = string.Empty;
        error = null;

        int eq = raw.IndexOf('=');
        int colon = eq > 0 ? raw.IndexOf(':', 0, eq) : -1;
        if (colon <= 0 || eq <= colon + 1)
        {
            error = fromEnv
                ? "Expected '--plugin-secret-env <pluginId>:<key>=<ENV_VAR>'."
                : "Expected '--plugin-secret <pluginId>:<key>=<value>'.";
            return false;
        }

        pluginId = raw[..colon].Trim();
        key = raw[(colon + 1)..eq].Trim();
        string rhs = raw[(eq + 1)..];
        if (fromEnv)
        {
            string? envVal = Environment.GetEnvironmentVariable(rhs.Trim());
            if (string.IsNullOrEmpty(envVal))
            {
                error = $"Environment variable '{rhs.Trim()}' for plugin secret '{pluginId}:{key}' is not set.";
                return false;
            }

            value = envVal;
        }
        else
        {
            value = rhs;
        }

        return true;
    }

    private static bool TryCreateDefaultTrustClient(
        string? trustUrl,
        string? trustCacheDir,
        IReadOnlyList<string> rootKeyPaths,
        IReadOnlyList<string> authorKeyPaths,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PluginTrustClient? client,
        out string? error)
    {
        client = null;
        error = null;

        IReadOnlyList<ReadOnlyMemory<byte>> rootKeys;
        ReadOnlyMemory<byte>? floorDoc;
        if (rootKeyPaths.Count > 0)
        {
            var customRoots = new List<ReadOnlyMemory<byte>>(rootKeyPaths.Count);
            foreach (string rootPath in rootKeyPaths)
            {
                if (!TryLoadKeyBytes(rootPath, out byte[] keyBytes, out error))
                {
                    return false;
                }

                customRoots.Add(keyBytes);
            }

            rootKeys = customRoots;
            floorDoc = null;
        }
        else
        {
            rootKeys = OfficialPluginTrustDefaults.GetPinnedRootPublicKeys();
            floorDoc = OfficialPluginTrustDefaults.GetBundledFloorTrustDocument();
        }

        var extraAuthors = new List<ReadOnlyMemory<byte>>(authorKeyPaths.Count);
        foreach (string authorPath in authorKeyPaths)
        {
            if (!TryLoadKeyBytes(authorPath, out byte[] authorBytes, out error))
            {
                return false;
            }

            extraAuthors.Add(authorBytes);
        }

        client = new PluginTrustClient(new PluginTrustClientOptions
        {
            ServiceBaseUrl = OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl(trustUrl),
            CacheDirectory = string.IsNullOrWhiteSpace(trustCacheDir)
                ? OfficialPluginTrustDefaults.ResolveDefaultCacheDirectory()
                : Path.GetFullPath(trustCacheDir),
            RootPublicKeys = rootKeys,
            FloorTrustDocument = floorDoc,
            AdditionalAuthorPublicKeys = extraAuthors,
        });
        return true;
    }

    private static int HandleList(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera plugin list <game-target> [--plugins-dir <dir>]... [--no-shipped] [--plugin-settings <plugins.json>] [--trust-bundle <bundle.json> --trust-root-key <root.pub>...] [--strict-plugin-conflicts] [--require-verified] [--allow-large-package] [--decode-parallelism <N>]");
            return 2;
        }

        string targetPath = args[0];
        if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
        {
            Console.Error.WriteLine($"[hypera] Target not found: '{targetPath}'.");
            return 2;
        }

        var pluginOptions = new CliPluginRunOptions();
        bool allowLargePackage = false;
        int decodeParallelism = 0;

        for (int i = 1; i < args.Length; i++)
        {
            if (TryConsumeRunPluginFlag(args, ref i, pluginOptions, out string? pluginFlagError))
            {
                continue;
            }

            if (pluginFlagError is not null)
            {
                Console.Error.WriteLine($"[hypera] {pluginFlagError}");
                return 2;
            }

            if (args[i].Equals("--allow-large-package", StringComparison.OrdinalIgnoreCase))
            {
                allowLargePackage = true;
                continue;
            }

            if (TryReadValueOption(args, ref i, "--decode-parallelism", out string? rawPar, out bool missingPar))
            {
                if (missingPar || !int.TryParse(rawPar, NumberStyles.Integer, CultureInfo.InvariantCulture, out decodeParallelism) || decodeParallelism < 0)
                {
                    Console.Error.WriteLine("[hypera] Invalid value for '--decode-parallelism'.");
                    return 2;
                }

                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin list': '{args[i]}'.");
            return 2;
        }

        if (!ValidateRunPluginOptions(pluginOptions, out string? validationError))
        {
            Console.Error.WriteLine($"[hypera] {validationError}");
            return 2;
        }

        if (!TryBuildPluginPolicy(pluginOptions, out PluginPolicy policy, out string? policyError))
        {
            Console.Error.WriteLine($"[hypera] {policyError}");
            return 1;
        }

        (HepReadOptions hepReadOptions, _) = ResourceLimitPromptHelper.CreateReadOptions(allowLargePackage, decodeParallelism);
        try
        {
            using IVirtualFileSystem vfs = OpenTargetVfs(targetPath, hepReadOptions, out string? defaultConfigDir);
            if (!TryResolveForVfs(
                    vfs,
                    defaultConfigDir,
                    pluginOptions,
                    policy,
                    persistSettings: false,
                    out PluginCatalog catalog,
                    out PluginResolution resolution,
                    out string? resolveError))
            {
                Console.Error.WriteLine($"[hypera] {resolveError}");
                return 1;
            }

            Console.WriteLine($"Active plugins ({resolution.Plugins.Length}, in claim/load order):");
            if (resolution.Plugins.IsEmpty)
            {
                Console.WriteLine("  (none)");
            }
            else
            {
                for (int i = 0; i < resolution.Plugins.Length; i++)
                {
                    PluginCandidate c = resolution.Plugins[i];
                    string origin = c.IsShipped ? "shipped" : "external";
                    string trustInfo = resolution.Trust.TryGetValue(c.Package.Id, out PluginTrust? trust)
                        ? FormatTrustBadge(trust)
                        : "Unsigned";
                    Console.WriteLine($"  {i + 1}. {c.Package.Id} v{c.Package.Version} [{origin}, {trustInfo}] ({c.Package.Location})");
                }
            }

            var activeIds = resolution.Plugins.Select(static p => p.Package.Id).ToHashSet(StringComparer.Ordinal);
            var leftOutIds = resolution.LeftOut.Select(static l => l.Candidate.Package.Id).ToHashSet(StringComparer.Ordinal);
            List<PluginCandidate> disabled =
            [
                .. catalog.Plugins.Where(c => !activeIds.Contains(c.Package.Id) && !leftOutIds.Contains(c.Package.Id)),
            ];
            if (disabled.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine($"Disabled plugins ({disabled.Count}):");
                foreach (PluginCandidate c in disabled)
                {
                    Console.WriteLine($"  - {c.Package.Id} v{c.Package.Version} [{(c.IsShipped ? "shipped" : "external")}] ({c.Package.Location})");
                }
            }

            if (!resolution.LeftOut.IsEmpty)
            {
                Console.WriteLine();
                Console.WriteLine($"Left-out plugins ({resolution.LeftOut.Length}):");
                foreach (LeftOutPlugin l in resolution.LeftOut)
                {
                    Console.WriteLine($"  - {l.Candidate.Package.Id} v{l.Candidate.Package.Version}: {l.Reason.Code}: {l.Reason.FormatMessage(HyperaLocalizer.Default)}");
                }
            }

            if (!catalog.Broken.IsEmpty)
            {
                Console.WriteLine();
                Console.WriteLine($"Broken plugins ({catalog.Broken.Length}):");
                foreach (PluginLoadResult b in catalog.Broken)
                {
                    foreach (Diagnostic problem in b.Problems)
                    {
                        Console.WriteLine($"  - {b.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
                    }
                }
            }

            if (!resolution.Notes.IsEmpty)
            {
                Console.WriteLine();
                Console.WriteLine("Notes:");
                foreach (Diagnostic note in resolution.Notes)
                {
                    Console.WriteLine($"  - {note.Code}: {note.FormatMessage(HyperaLocalizer.Default)}");
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ResourceLimitExceededException)
        {
            Console.Error.WriteLine($"[hypera] Failed to inspect plugins: {ex.Message}");
            return 1;
        }
    }

    internal static IVirtualFileSystem OpenTargetVfs(
        string targetPath,
        HepReadOptions hepReadOptions,
        out string? defaultConfigDir)
    {
        string fullPath = Path.GetFullPath(targetPath);
        if (Directory.Exists(fullPath))
        {
            defaultConfigDir = fullPath;
            return new PhysicalDirectoryVfs(fullPath);
        }

        string ext = Path.GetExtension(fullPath);
        defaultConfigDir = Path.GetDirectoryName(fullPath);
        if (ext.Equals(".hep", StringComparison.OrdinalIgnoreCase))
        {
            return new HepArchiveVfs(fullPath, options: hepReadOptions);
        }

        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return new ZipArchiveVfs(fullPath, options: hepReadOptions);
        }

        if (ext.Equals(".heb", StringComparison.OrdinalIgnoreCase))
        {
            string parentDir = defaultConfigDir ?? Environment.CurrentDirectory;
            return new PhysicalDirectoryVfs(parentDir);
        }

        throw new NotSupportedException($"Unsupported Hypera game target extension '{ext}' for '{fullPath}'.");
    }

    private static bool TryLoadTrustBundle(
        string bundlePath,
        IReadOnlyList<string> rootKeyPaths,
        IReadOnlyList<string> authorKeyPaths,
        out PluginTrustBundle? bundle,
        out string? error)
    {
        bundle = null;
        error = null;
        if (!File.Exists(bundlePath))
        {
            error = $"Trust bundle file not found: '{bundlePath}'.";
            return false;
        }

        byte[] bundleBytes;
        try
        {
            bundleBytes = File.ReadAllBytes(bundlePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Failed to read trust bundle '{bundlePath}': {ex.Message}";
            return false;
        }

        var rootKeys = new List<ReadOnlyMemory<byte>>(rootKeyPaths.Count);
        foreach (string rootPath in rootKeyPaths)
        {
            if (!TryLoadKeyBytes(rootPath, out byte[] keyBytes, out error))
            {
                return false;
            }

            rootKeys.Add(keyBytes);
        }

        PluginTrustLoadResult load;
        try
        {
            load = PluginTrustBundle.Open(bundleBytes, rootKeys);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException or InvalidDataException)
        {
            error = $"Failed to verify trust bundle root keys: {ex.Message}";
            return false;
        }

        if (load.Bundle is null)
        {
            error = load.Problem is { } loadProblem
                ? $"{loadProblem.Code}: {loadProblem.FormatMessage(HyperaLocalizer.Default)}"
                : "Failed to open trust bundle.";
            return false;
        }

        PluginTrustBundle resolved = load.Bundle;
        foreach (string authorKeyPath in authorKeyPaths)
        {
            if (!TryLoadKeyBytes(authorKeyPath, out byte[] authorKeyBytes, out error))
            {
                return false;
            }

            resolved = resolved.WithPublicKey(authorKeyBytes);
        }

        bundle = resolved;
        return true;
    }

    internal static bool TryLoadKeyBytes(string path, out byte[] bytes, out string? error)
    {
        bytes = [];
        error = null;
        if (!File.Exists(path))
        {
            error = $"Key file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(path);
            if (TryDecodePemBytes(raw, out byte[] pemDecoded))
            {
                bytes = pemDecoded;
                return true;
            }

            bytes = raw;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            error = $"Failed to read key file '{path}': {ex.Message}";
            return false;
        }
    }

    private static bool TryDecodePemBytes(byte[] raw, out byte[] decoded)
    {
        decoded = [];
        if (raw.Length < 32 || raw.Length > 64 * 1024)
        {
            return false;
        }

        ReadOnlySpan<byte> prefix = "-----BEGIN "u8;
        int start = raw.AsSpan().IndexOf(prefix);
        if (start < 0)
        {
            return false;
        }

        string text = Encoding.ASCII.GetString(raw);
        var sb = new StringBuilder();
        bool inBody = false;
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("-----BEGIN ", StringComparison.Ordinal))
            {
                inBody = true;
                continue;
            }

            if (trimmed.StartsWith("-----END ", StringComparison.Ordinal))
            {
                break;
            }

            if (inBody && trimmed.Length > 0)
            {
                sb.Append(trimmed);
            }
        }

        if (sb.Length == 0)
        {
            return false;
        }

        decoded = Convert.FromBase64String(sb.ToString());
        return true;
    }

    private static string? ResolveSettingsPath(
        string? explicitPath,
        string? defaultConfigDir,
        out bool isExplicit)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            isExplicit = true;
            return Path.GetFullPath(explicitPath);
        }

        isExplicit = false;
        if (!string.IsNullOrWhiteSpace(defaultConfigDir))
        {
            return Path.Combine(defaultConfigDir, "plugins.json");
        }

        return null;
    }

    private static void TryWriteSettingsAtomically(string path, PluginSettings settings, bool reportErrors)
    {
        string tmp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(tmp, settings.ToUtf8Json());
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            if (reportErrors)
            {
                Console.Error.WriteLine($"[hypera] warning: failed to save plugin settings '{path}': {ex.Message}");
            }
        }
    }

    private static string FormatTrustBadge(PluginTrust trust)
    {
        string baseText = trust.Author is { } author
            ? $"{trust.State}:{author.Name}"
            : trust.State.ToString();
        if (!trust.ForeignIds.IsDefaultOrEmpty)
        {
            baseText += $" foreign=[{string.Join(",", trust.ForeignIds)}]";
        }

        return baseText;
    }

    private static string FormatDiagnostic(Diagnostic d) =>
        $"{d.Code}: {d.FormatMessage(HyperaLocalizer.Default)}";

    private static bool TryReadValueOption(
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

    private static int ReportUnknownSubcommand(string sub)
    {
        Console.Error.WriteLine($"Unknown plugin subcommand: '{sub}'.");
        PrintPluginUsage();
        return 2;
    }

    private static void PrintPluginUsage()
    {
        Console.WriteLine("Hypera Plugin CLI (hypera plugin)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  hypera plugin check <dir-or-hpx>                           Validate a plugin folder or .hpx archive");
        Console.WriteLine("  hypera plugin pack <dir-or-hpx> [-o <out.hpx>] [--sign-key <priv>]  Compile/pack a plugin into deterministic .hpx (optionally ML-DSA-87 signed)");
        Console.WriteLine("  hypera plugin keygen -o <private.key> [--public-key <pub>] [--pkcs8] [--spki]  Generate an ML-DSA-87 author signing key pair");
        Console.WriteLine("  hypera plugin verify <file.hpx> [--public-key <pub>] [--trust-bundle <json> --trust-root-key <root>...] [--trust-url <url|off>] [--sync-trust] [--no-default-trust] [--author-key <pub>...] [--require-verified]");
        Console.WriteLine("  hypera plugin list <game-target> [--plugins-dir <dir>]... [--no-shipped] [--plugin-settings <plugins.json>] [--trust-bundle ...] [--trust-url <url|off>] [--sync-trust] [--require-verified]");
        Console.WriteLine("  hypera plugin trust-sync [--trust-url <url>] [--trust-root-key <pub>...] [--trust-cache <dir>] [--force]  Sync the signed DSSE plugin trust bundle from the trust center");
        Console.WriteLine("  hypera plugin submit <dir-or-hpx> [--trust-url <url>] [--token <bearer>] [--idempotency-key <key>] [-o <signed.hpx>] [--wait]  Submit a plugin package for signing");
        Console.WriteLine("  hypera plugin submission <submissionId> [--trust-url <url>] [--token <bearer>]  Query a plugin submission's review/signing state");
        Console.WriteLine("  hypera plugin download <packageDigest> -o <out.hpx> [--trust-url <url>]  Download and digest-verify a signed .hpx package");
    }
}
