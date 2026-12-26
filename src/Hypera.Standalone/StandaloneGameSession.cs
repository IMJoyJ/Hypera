using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Database.Sqlite;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Network;
using Hypera.Persistence;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using MinorShift.Emuera.Runtime.Utils.PluginSystem;
using SkiaSharp;

namespace Hypera.Standalone;

/// <summary>
/// Owns a complete running standalone game session: VFS (with optional external overlay),
/// <see cref="HyperaGameHost"/>, <see cref="CrossPlatformAudioMixer"/> + <see cref="WinMmAudioDriver"/>,
/// optional legacy <c>CALLSHARP</c> <see cref="PluginManager"/>, and Emuera window/icon configuration.
/// </summary>
public sealed class StandaloneGameSession : IDisposable
{
    private readonly List<IDisposable> _ownedResources = [];
    private bool _disposed;

    private StandaloneGameSession(
        StandaloneLaunchTarget target,
        HyperaGameHost host,
        CrossPlatformAudioMixer audioMixer,
        WinMmAudioDriver? audioDriver,
        PluginManager? pluginManager,
        StandalonePluginSnapshot pluginState,
        long loadElapsedMs)
    {
        Target = target;
        Host = host;
        AudioMixer = audioMixer;
        AudioDriver = audioDriver;
        PluginManager = pluginManager;
        PluginState = pluginState;
        LoadElapsedMs = loadElapsedMs;
        SaveStates = new StandaloneSaveStateController(host.Engine, target.SaveDirectory);
    }

    public StandaloneLaunchTarget Target { get; }
    public string SaveRoot => Target.SaveDirectory;
    public HyperaGameHost Host { get; }
    public EmueraEngine Engine => Host.Engine;
    public StandaloneSaveStateController SaveStates { get; }
    public CrossPlatformAudioMixer AudioMixer { get; }
    public WinMmAudioDriver? AudioDriver { get; }
    public PluginManager? PluginManager { get; }
    public StandalonePluginSnapshot PluginState { get; }
    public long LoadElapsedMs { get; }

    public static StandaloneGameSession Load(
        StandaloneLaunchTarget target,
        bool isDebugMode,
        bool enableHardwareAudio,
        IProgress<GameLoadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        HepReadOptions? hepReadOptions = null,
        BytecodeReadOptions? bytecodeReadOptions = null,
        ICompileCache? compileCache = null,
        StandalonePluginLaunchOverrides? pluginOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Kind == StandaloneTargetKind.None)
        {
            throw new InvalidOperationException("No game target was specified or discovered.");
        }

        HepReadOptions effectiveHepOptions = hepReadOptions ?? HepReadOptions.Default;
        BytecodeReadOptions effectiveBytecodeOptions = bytecodeReadOptions ?? BytecodeReadOptions.Default;

        cancellationToken.ThrowIfCancellationRequested();
        string targetName = Path.GetFileName(target.Path);
        progress?.Report(new GameLoadProgress(1, "Opening game package...", string.IsNullOrEmpty(targetName) ? target.Path : targetName));

        var sw = Stopwatch.StartNew();
        var owned = new List<IDisposable>();

        try
        {
            IVirtualFileSystem vfs;
            IVirtualFileSystem basePackageVfs;
            BytecodeModule? preloadedModule = null;

            switch (target.Kind)
            {
                case StandaloneTargetKind.EmbeddedBundle:
                {
                    BundleTrailer trailer = target.EmbeddedTrailer
                        ?? throw new InvalidOperationException("Missing HYPRBNDL trailer metadata.");
                    if (trailer.PayloadKind == BundlePayloadKind.Hep)
                    {
                        Stream subStream = SingleFileBundleCodec.OpenPayloadStream(target.Path, trailer);
                        owned.Add(subStream);
                        var hepVfs = new HepArchiveVfs(subStream, target.Path, leaveOpen: false, options: effectiveHepOptions);
                        basePackageVfs = hepVfs;
                        vfs = WrapWithOptionalOverlay(hepVfs, target.OverlayDirectory);
                    }
                    else if (trailer.PayloadKind == BundlePayloadKind.Heb)
                    {
                        progress?.Report(new GameLoadProgress(10, "Loading embedded bytecode...", targetName));
                        using Stream subStream = SingleFileBundleCodec.OpenPayloadStream(target.Path, trailer);
                        preloadedModule = BytecodeSerializer.Deserialize(
                            subStream,
                            effectiveBytecodeOptions,
                            verify: effectiveBytecodeOptions.VerifyBytecode,
                            byteProgress: progress is null
                                ? null
                                : (read, total) =>
                                {
                                    double frac = total > 0 ? Math.Clamp((double)read / total, 0.0, 1.0) : 1.0;
                                    int pct = 10 + (int)Math.Round(78.0 * frac);
                                    string detail = total >= 1024 * 1024
                                        ? string.Create(CultureInfo.InvariantCulture, $"{targetName} ({read / 1048576.0:0.0} / {total / 1048576.0:0.0} MB)")
                                        : string.Create(CultureInfo.InvariantCulture, $"{targetName} ({read:N0} / {total:N0} B)");
                                    progress.Report(new GameLoadProgress(pct, "Loading embedded bytecode...", detail, read, total));
                                },
                            cancellationToken: cancellationToken);
                        string dir = Path.GetDirectoryName(target.Path) ?? target.SaveDirectory;
                        basePackageVfs = vfs = new PhysicalDirectoryVfs(dir);
                    }
                    else
                    {
                        throw new InvalidDataException($"Unsupported HYPRBNDL payload kind: {trailer.PayloadKind}.");
                    }

                    break;
                }

                case StandaloneTargetKind.HepArchive:
                {
                    var hepVfs = new HepArchiveVfs(target.Path, options: effectiveHepOptions);
                    basePackageVfs = hepVfs;
                    vfs = WrapWithOptionalOverlay(hepVfs, target.OverlayDirectory);
                    break;
                }

                case StandaloneTargetKind.ZipArchive:
                {
                    var zipVfs = new ZipArchiveVfs(target.Path, options: effectiveHepOptions);
                    basePackageVfs = zipVfs;
                    vfs = WrapWithOptionalOverlay(zipVfs, target.OverlayDirectory);
                    break;
                }

                case StandaloneTargetKind.HebBytecode:
                {
                    progress?.Report(new GameLoadProgress(10, "Loading precompiled bytecode...", targetName));
                    using (var fs = new FileStream(target.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        preloadedModule = BytecodeSerializer.Deserialize(
                            fs,
                            effectiveBytecodeOptions,
                            verify: effectiveBytecodeOptions.VerifyBytecode,
                            byteProgress: progress is null
                                ? null
                                : (read, total) =>
                                {
                                    double frac = total > 0 ? Math.Clamp((double)read / total, 0.0, 1.0) : 1.0;
                                    int pct = 10 + (int)Math.Round(78.0 * frac);
                                    string detail = total >= 1024 * 1024
                                        ? string.Create(CultureInfo.InvariantCulture, $"{targetName} ({read / 1048576.0:0.0} / {total / 1048576.0:0.0} MB)")
                                        : string.Create(CultureInfo.InvariantCulture, $"{targetName} ({read:N0} / {total:N0} B)");
                                    progress.Report(new GameLoadProgress(pct, "Loading precompiled bytecode...", detail, read, total));
                                },
                            cancellationToken: cancellationToken);
                    }

                    string dir = Path.GetDirectoryName(target.Path) ?? target.SaveDirectory;
                    basePackageVfs = vfs = new PhysicalDirectoryVfs(dir);
                    break;
                }

                case StandaloneTargetKind.Directory:
                {
                    basePackageVfs = vfs = new PhysicalDirectoryVfs(target.Path);
                    break;
                }

                default:
                    throw new NotSupportedException($"Unsupported target kind: {target.Kind}.");
            }

            owned.Add(vfs);
            cancellationToken.ThrowIfCancellationRequested();

            StandalonePluginSnapshot pluginState = StandalonePluginManager.Resolve(
                target,
                basePackageVfs,
                pluginOverrides,
                persistDiscoveredSettings: true);

            var audioMixer = new CrossPlatformAudioMixer(vfs, sampleRate: 48_000);
            owned.Add(audioMixer);

            var writableStorage = new WritableSaveDirectory(target.SaveDirectory);
            PluginNetwork? pluginNetwork = null;
            if (pluginState.Preferences.AllowPluginNetwork)
            {
                pluginNetwork = new PluginNetwork(new PluginNetworkOptions { Guard = NetworkGuard.Desktop });
                owned.Add(pluginNetwork);
            }

            PluginSecretStore? secretStore = pluginState.SecretStore;
            var capabilities = new PluginCapabilities
            {
                Network = pluginNetwork?.For((pluginId, key) => secretStore?.GetSecret(pluginId, key)),
                Storage = pluginState.Preferences.AllowPluginStorage ? new PluginFileStorage(writableStorage) : null,
                MayUseNetwork = pkg =>
                    pluginState.Preferences.AllowPluginNetwork
                    && (secretStore?.IsNetworkAllowed(pkg.Id) ?? false),
            };

            ICompileCache? effectiveCompileCache = compileCache
                ?? (target.Kind is StandaloneTargetKind.Directory or StandaloneTargetKind.ZipArchive
                    ? ResolveDefaultCompileCache()
                    : null);

            var loadOptions = new HyperaGameLoadOptions
            {
                SaveDirectory = target.SaveDirectory,
                WritableStorage = writableStorage,
                AudioBackend = audioMixer,
                DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                UsePrebuiltBytecode = true,
                CompileCache = effectiveCompileCache,
                AutoStartSystemFlow = true,
                IsDebugMode = isDebugMode,
                Progress = progress,
                CancellationToken = cancellationToken,
                HepReadOptions = effectiveHepOptions,
                BytecodeReadOptions = effectiveBytecodeOptions,
                Plugins = pluginState.Resolution.Packages,
                PluginPolicy = pluginState.Policy,
                PluginConfig = pluginState.ConfigValues,
                Capabilities = capabilities,
                DeclarePluginInstructions = pluginState.Preferences.DeclarePluginInstructions,
                HostEnvironment = new HyperaEnvironment(
                    "desktop",
                    PluginsAllowed: pluginState.Policy.AllowPlugins,
                    NetworkAllowed: pluginNetwork is not null),
            };

            HyperaGameHost host = HyperaGameHost.LoadFromVfs(
                vfs,
                ownsVfs: false,
                options: loadOptions,
                preloadedModule: preloadedModule);
            owned.Add(host);
            cancellationToken.ThrowIfCancellationRequested();

            // Always capture DEBUGPRINT* entries for the standalone Debug Console even when emuera.config sets UseDebugCommand=NO
            host.Engine.AlwaysCaptureDebugPrint = true;
            host.Engine.RecordDiagnostic(
                "INIT",
                $"Session mounted: kind={target.Kind}, prebuilt={host.LoadedFromPrebuiltBytecode}, compileCache={host.LoadedFromCompileCache}, nativePlugins={host.Plugins.Length}, target='{target.Path}', overlay='{target.OverlayDirectory ?? "(none)"}', saveDir='{target.SaveDirectory}'",
                includeCallerLocation: false);
            RecordPluginDiagnostics(host, pluginState);

            PluginManager? pluginManager = null;
            string pluginsDir = Path.Combine(target.SaveDirectory, "Plugins");
            if (Directory.Exists(pluginsDir))
            {
                pluginManager = new PluginManager(host.Engine)
                {
                    PluginsDirectory = pluginsDir,
                };
                pluginManager.LoadPluginsFromDirectory(pluginsDir);
                host.Engine.SharpPluginHost = pluginManager;
                owned.Add(pluginManager);
            }

            WinMmAudioDriver? audioDriver = enableHardwareAudio ? new WinMmAudioDriver(audioMixer) : null;
            if (audioDriver is not null)
            {
                owned.Add(audioDriver);
            }

            sw.Stop();
            var session = new StandaloneGameSession(target, host, audioMixer, audioDriver, pluginManager, pluginState, sw.ElapsedMilliseconds);
            session._ownedResources.AddRange(owned);
            return session;
        }
        catch
        {
            for (int i = owned.Count - 1; i >= 0; i--)
            {
                try { owned[i].Dispose(); } catch { }
            }

            throw;
        }
    }

    public string GetEffectiveWindowTitle()
    {
        string? scriptTitle = Engine.FastVariables?.WindowTitle;
        if (!string.IsNullOrWhiteSpace(scriptTitle))
        {
            return scriptTitle;
        }

        GameBaseData gb = Host.GameData.GameBase;
        if (!string.IsNullOrWhiteSpace(gb.Title))
        {
            string ver = !string.IsNullOrWhiteSpace(gb.VersionName)
                ? $" {gb.VersionName.Trim()}"
                : gb.Version > 0
                    ? $" {gb.Version / 1000}.{gb.Version % 1000:000}"
                    : string.Empty;
            return gb.Title.Trim() + ver;
        }

        return "Hypera Standalone";
    }

    public bool GetConfigBool(ConfigCode code, bool fallback) =>
        Host.Config.RawValues.TryGetValue(code, out object? raw) && raw is bool b ? b : fallback;

    public int GetConfigInt(ConfigCode code, int fallback) =>
        Host.Config.RawValues.TryGetValue(code, out object? raw)
            ? raw switch
            {
                int i => i,
                long l => (int)l,
                _ => fallback,
            }
            : fallback;

    public string GetConfigString(ConfigCode code, string fallback = "") =>
        Host.Config.RawValues.TryGetValue(code, out object? raw) && raw is string s ? s : fallback;

    /// <summary>
    /// Decodes the game's configured <c>EMUERAのアイコンのパス</c> (supports WebP, PNG, BMP, GIF, ICO)
    /// from the active VFS into a native WinForms <see cref="Icon"/>.
    /// </summary>
    public Icon? TryLoadWindowIcon()
    {
        string iconPath = GetConfigString(ConfigCode.EmueraIcon).Trim();
        if (string.IsNullOrEmpty(iconPath))
        {
            return null;
        }

        string normalized = VfsPathNormalizer.Normalize(iconPath);
        if (!Host.FileSystem.FileExists(normalized))
        {
            return null;
        }

        try
        {
            if (VfsPathNormalizer.GetExtension(normalized).Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                using Stream icoStream = Host.FileSystem.OpenRead(normalized);
                if (icoStream.CanSeek)
                {
                    return new Icon(icoStream);
                }

                // HepArchiveVfs.OpenRead returns a forward-only BoundedCrcDecompressionStream;
                // System.Drawing.Icon may seek/rewind while inspecting icon directory entries.
                using var icoBuffer = new MemoryStream();
                icoStream.CopyTo(icoBuffer);
                icoBuffer.Position = 0;
                return new Icon(icoBuffer);
            }

            using Stream imgStream = Host.FileSystem.OpenRead(normalized);
            IReadOnlyList<DecodedImageFrame> frames = ImageCodecDecoder.DecodeFrames(imgStream);
            if (frames.Count == 0)
            {
                return null;
            }

            try
            {
                return CreateIconFromSkBitmap(frames[0].Bitmap, size: 32);
            }
            finally
            {
                foreach (DecodedImageFrame frame in frames)
                {
                    frame.Bitmap.Dispose();
                }
            }
        }
        catch
        {
            return null;
        }
    }

    public string BuildRuntimeInfoText()
    {
        var sb = new StringBuilder();
        string overlay = Target.OverlayDirectory ?? StandaloneInputLocalization.Get("standalone.runtimeInfo.overlayDisabled");
        string loadMode = Host.LoadedFromPrebuiltBytecode
            ? StandaloneInputLocalization.Get("standalone.runtimeInfo.loadModePrebuilt")
            : StandaloneInputLocalization.Get("standalone.runtimeInfo.loadModeCompiled");
        string audio = AudioDriver?.IsHardwareAttached == true
            ? StandaloneInputLocalization.Get("standalone.runtimeInfo.audioAttached")
            : StandaloneInputLocalization.Get("standalone.runtimeInfo.audioSilent");

        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.title", GetEffectiveWindowTitle()));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.targetKind", Target.Kind.ToString()));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.targetPath", Target.Path));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.overlayDir", overlay));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.saveDir", Target.SaveDirectory));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.gameKey", SaveStates.GameKey));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.saveStatesDir", SaveStates.GameSaveStateDirectory));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.loadMode", loadMode));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.loadTime", LoadElapsedMs.ToString(CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.functions", Host.Module.Functions.Length.ToString("N0", CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.instructions", Host.Module.Instructions.Length.ToString("N0", CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.staticVars", Host.Module.StaticVariables.Length.ToString("N0", CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.definedMacros", Host.Module.DefinedMacros.Length.ToString("N0", CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format(
            "standalone.runtimeInfo.logicalViewport",
            Engine.Viewport.LogicalWidth.ToString(CultureInfo.InvariantCulture),
            Engine.Viewport.LogicalHeight.ToString(CultureInfo.InvariantCulture),
            Engine.Options.FontName,
            Engine.Options.FontSize.ToString(CultureInfo.InvariantCulture),
            Engine.Options.LineHeight.ToString(CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format(
            "standalone.runtimeInfo.customFonts",
            Engine.Fonts.CustomFontCount.ToString(CultureInfo.InvariantCulture),
            string.Join(", ", Engine.Fonts.CustomFamilyNames)));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.loadedSprites", Engine.Sprites.Count.ToString("N0", CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.audioHardware", audio));
        sb.AppendLine(StandaloneInputLocalization.Format(
            "standalone.runtimeInfo.nativePlugins",
            Host.Plugins.Length.ToString(CultureInfo.InvariantCulture),
            PluginState.Catalog.Broken.Length.ToString(CultureInfo.InvariantCulture),
            PluginState.Resolution.LeftOut.Length.ToString(CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format("standalone.runtimeInfo.plugins", (PluginManager?.LoadedAssemblyCount ?? 0).ToString(CultureInfo.InvariantCulture)));
        sb.AppendLine(StandaloneInputLocalization.Format(
            "standalone.runtimeInfo.consoleLines",
            Engine.ConsoleBuffer.LineCount.ToString(CultureInfo.InvariantCulture),
            Engine.ConsoleBuffer.PhysicalLineCount.ToString(CultureInfo.InvariantCulture),
            Engine.Options.MaxLog.ToString(CultureInfo.InvariantCulture)));
        if (!Host.Plugins.IsEmpty || !Host.Binding.Instructions.IsEmpty || !Host.Binding.Wraps.IsEmpty)
        {
            sb.AppendLine();
            sb.AppendLine(Host.Binding.ToText(HyperaLocalizer.Default, StandaloneInputLocalization.EffectiveCultureCode));
        }
        return sb.ToString();
    }

    private static void RecordPluginDiagnostics(HyperaGameHost host, StandalonePluginSnapshot pluginState)
    {
        if (!string.IsNullOrWhiteSpace(pluginState.SettingsLoadWarning))
        {
            host.Engine.RecordDiagnostic("PLUGIN", $"plugins.json warning: {pluginState.SettingsLoadWarning}", includeCallerLocation: false);
        }

        if (!string.IsNullOrWhiteSpace(pluginState.TrustBundleError))
        {
            host.Engine.RecordDiagnostic("PLUGIN", $"trust bundle error: {pluginState.TrustBundleError}", includeCallerLocation: false);
        }

        foreach (PluginLoadResult broken in pluginState.Catalog.Broken)
        {
            foreach (Diagnostic problem in broken.Problems)
            {
                host.Engine.RecordDiagnostic("PLUGIN", $"broken {broken.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}", includeCallerLocation: false);
            }
        }

        foreach (LeftOutPlugin leftOut in pluginState.Resolution.LeftOut)
        {
            host.Engine.RecordDiagnostic("PLUGIN", $"left-out {leftOut.Candidate.Package.Id}: {leftOut.Reason.Code}: {leftOut.Reason.FormatMessage(HyperaLocalizer.Default)}", includeCallerLocation: false);
        }

        foreach (CrossStateAccess access in host.Binding.CrossStateAccess)
        {
            host.Engine.RecordDiagnostic("PLUGIN", $"cross-state: {access.PluginId} -> {access.State} ({string.Join(", ", access.Variables)})", includeCallerLocation: false);
        }

        foreach (KeyValuePair<string, PluginTrust> kv in pluginState.Resolution.Trust)
        {
            if (!kv.Value.ForeignIds.IsDefaultOrEmpty)
            {
                host.Engine.RecordDiagnostic("PLUGIN", $"foreign-ids: {kv.Key} touches [{string.Join(", ", kv.Value.ForeignIds)}]", includeCallerLocation: false);
            }
        }
    }

    public static string FormatCompileDiagnostics(EmueraCompileException ex, bool localize = false)
    {
        IReadOnlyList<Diagnostic> diagnostics = ex.Diagnostics;
        var ordered = diagnostics
            .OrderByDescending(static d => (int)d.Severity)
            .ThenBy(static d => d.FilePath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static d => d.Span.StartLine)
            .ThenBy(static d => d.Span.StartColumn)
            .ToList();

        int errorCount = diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Error);
        int warningCount = diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);
        int fileCount = diagnostics
            .Select(static d => !string.IsNullOrEmpty(d.FilePath) ? d.FilePath : $"#{d.Span.FileId}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var sb = new StringBuilder();
        sb.AppendLine(localize
            ? StandaloneInputLocalization.Format(
                "standalone.runtimeInfo.compileSummary",
                errorCount.ToString(CultureInfo.InvariantCulture),
                warningCount.ToString(CultureInfo.InvariantCulture),
                fileCount.ToString(CultureInfo.InvariantCulture))
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Compilation failed: {errorCount} error(s), {warningCount} warning(s) across {fileCount} file(s)."));
        sb.AppendLine(new string('-', 72));
        foreach (Diagnostic d in ordered)
        {
            sb.AppendLine(d.ToString());
        }

        return sb.ToString();
    }

    public static string FormatRuntimeFault(Exception ex, EmueraEngine engine, bool localize = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine(localize
            ? StandaloneInputLocalization.Format("standalone.fault.header", ex.GetType().Name)
            : $"Runtime Fault: {ex.GetType().Name}");
        sb.AppendLine(ex.Message);

        IReadOnlyList<SourceLocation> trace = engine.GetSourceStackTrace();
        if (trace.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(localize
                ? StandaloneInputLocalization.Get("standalone.fault.erbStack")
                : "ERB Call Stack:");
            foreach (SourceLocation loc in trace)
            {
                sb.AppendLine($"  at {loc.DisplayName}:{loc.LineNo}");
            }
        }

        sb.AppendLine();
        sb.AppendLine(localize
            ? StandaloneInputLocalization.Get("standalone.fault.clrStack")
            : "CLR Stack Trace:");
        sb.AppendLine(ex.ToString());
        return sb.ToString();
    }

    public static bool IsLegacyBytecodeVersionException(InvalidDataException ex, out string? detectedVersion)
    {
        ArgumentNullException.ThrowIfNull(ex);
        const string prefix = "Unsupported .heb bytecode format version ";
        string message = ex.Message ?? string.Empty;
        int idx = message.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            detectedVersion = null;
            return false;
        }

        int start = idx + prefix.Length;
        int end = start;
        while (end < message.Length && char.IsDigit(message[end]))
        {
            end++;
        }

        detectedVersion = end > start ? message[start..end] : null;
        return true;
    }

    public static string FormatLegacyBytecodeError(InvalidDataException ex, string? targetPath, bool localize = false)
    {
        ArgumentNullException.ThrowIfNull(ex);
        _ = IsLegacyBytecodeVersionException(ex, out string? detectedVersion);
        string foundVer = string.IsNullOrWhiteSpace(detectedVersion) ? "?" : detectedVersion;
        string expectedVer = BytecodeModuleHeader.CurrentVersion.ToString(CultureInfo.InvariantCulture);
        string targetDisplay = string.IsNullOrWhiteSpace(targetPath) ? "(unknown)" : targetPath;

        if (localize)
        {
            return StandaloneInputLocalization.Format(
                "standalone.dialog.legacyBytecode.body",
                targetDisplay,
                foundVer,
                expectedVer,
                ex.Message);
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Legacy .heb bytecode detected in '{targetDisplay}' (found v{foundVer}, expected HEB v{expectedVer}). " +
            $"Please recompile or repackage the game for HEB v{expectedVer}.\nDetail: {ex.Message}");
    }

    public static string FormatSoftLimitSummary(
        ResourceLimitPromptContext context,
        string? fallbackTargetPath = null,
        bool localize = false,
        bool includeDeniedHint = false)
    {
        ArgumentNullException.ThrowIfNull(context);

        string packageDisplay = !string.IsNullOrWhiteSpace(context.PackagePath)
            ? context.PackagePath
            : !string.IsNullOrWhiteSpace(fallbackTargetPath)
                ? fallbackTargetPath
                : "(unknown)";
        string entryDisplay = !string.IsNullOrWhiteSpace(context.EntryPath)
            ? context.EntryPath
            : localize
                ? StandaloneInputLocalization.Get("standalone.dialog.softLimit.field.entryArchiveTotal")
                : "(archive total)";
        string compressedDisplay = FormatByteSize(context.CompressedBytes);
        string uncompressedDisplay = FormatByteSize(context.UncompressedBytes);
        string ratioDisplay = FormatCompressionRatio(context.CompressionRatio, context.CompressedBytes, context.UncompressedBytes, localize);
        string limitDisplay = FormatLimitValue(context.LimitBytesOrCount, context.UnitLabel);
        string actualDisplay = FormatLimitValue(context.ActualBytesOrCount, context.UnitLabel);

        var sb = new StringBuilder();
        if (localize)
        {
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.limitKind", context.Kind.ToString()));
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.package", packageDisplay));
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.entry", entryDisplay));
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.compressedSize", compressedDisplay));
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.uncompressedSize", uncompressedDisplay));
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.compressionRatio", ratioDisplay));
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.limit", limitDisplay));
            sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.actual", actualDisplay));
            if (!string.IsNullOrWhiteSpace(context.PackageFingerprint))
            {
                sb.AppendLine(StandaloneInputLocalization.Format("standalone.dialog.softLimit.field.fingerprint", context.PackageFingerprint));
            }

            if (includeDeniedHint)
            {
                sb.AppendLine();
                sb.AppendLine(StandaloneInputLocalization.Get("standalone.dialog.softLimit.deniedHint"));
            }
        }
        else
        {
            sb.AppendLine($"Limit Kind:        {context.Kind}");
            sb.AppendLine($"Package:           {packageDisplay}");
            sb.AppendLine($"Entry:             {entryDisplay}");
            sb.AppendLine($"Compressed Size:   {compressedDisplay}");
            sb.AppendLine($"Uncompressed Size: {uncompressedDisplay}");
            sb.AppendLine($"Compression Ratio: {ratioDisplay}");
            sb.AppendLine($"Soft Limit:        {limitDisplay}");
            sb.AppendLine($"Actual Value:      {actualDisplay}");
            if (!string.IsNullOrWhiteSpace(context.PackageFingerprint))
            {
                sb.AppendLine($"Fingerprint:       {context.PackageFingerprint}");
            }

            if (includeDeniedHint)
            {
                sb.AppendLine("Pass --allow-large-package to explicitly override soft resource limits in non-interactive mode.");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes:N0} B");
        }

        const double KiB = 1024.0;
        const double MiB = KiB * 1024.0;
        const double GiB = MiB * 1024.0;

        if (bytes >= GiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / GiB:0.00} GiB ({bytes:N0} B)");
        }

        if (bytes >= MiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / MiB:0.00} MiB ({bytes:N0} B)");
        }

        if (bytes >= KiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / KiB:0.00} KiB ({bytes:N0} B)");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes:N0} B");
    }

    public static string FormatCompressionRatio(double ratio, long compressedBytes, long uncompressedBytes, bool localize = false)
    {
        if (double.IsPositiveInfinity(ratio) || (uncompressedBytes > 0 && compressedBytes <= 0))
        {
            return "∞ (0 B compressed)";
        }

        if (double.IsNaN(ratio) || (uncompressedBytes <= 0 && compressedBytes <= 0))
        {
            return localize
                ? StandaloneInputLocalization.Get("standalone.dialog.softLimit.field.ratioUnknown")
                : "N/A";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{ratio:0.00}x");
    }

    private static string FormatLimitValue(long value, string unitLabel)
    {
        if (string.Equals(unitLabel, "bytes", StringComparison.OrdinalIgnoreCase))
        {
            return FormatByteSize(value);
        }

        return string.IsNullOrWhiteSpace(unitLabel)
            ? string.Create(CultureInfo.InvariantCulture, $"{value:N0}")
            : string.Create(CultureInfo.InvariantCulture, $"{value:N0} {unitLabel}");
    }

    private static IVirtualFileSystem WrapWithOptionalOverlay(IVirtualFileSystem lowerVfs, string? overlayDirectory)
    {
        if (string.IsNullOrWhiteSpace(overlayDirectory) || !Directory.Exists(overlayDirectory))
        {
            return lowerVfs;
        }

        try
        {
            var upper = new PhysicalDirectoryVfs(overlayDirectory);
            return new OverlayVirtualFileSystem(upper, lowerVfs, ownsUpper: true, ownsLower: true);
        }
        catch
        {
            return lowerVfs;
        }
    }

    private static Icon? CreateIconFromSkBitmap(SKBitmap source, int size)
    {
        var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var resized = new SKBitmap(info);
        using (var canvas = new SKCanvas(resized))
        {
            canvas.Clear(SKColors.Transparent);
            using SKImage img = SKImage.FromBitmap(source);
            float scale = MathF.Min((float)size / Math.Max(1, source.Width), (float)size / Math.Max(1, source.Height));
            float drawW = source.Width * scale;
            float drawH = source.Height * scale;
            var dst = new SKRect((size - drawW) * 0.5f, (size - drawH) * 0.5f, (size + drawW) * 0.5f, (size + drawH) * 0.5f);
            canvas.DrawImage(img, dst, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        BitmapData data = bmp.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int byteCount = size * size * 4;
            byte[] pixels = new byte[byteCount];
            Marshal.Copy(resized.GetPixels(), pixels, 0, byteCount);
            Marshal.Copy(pixels, 0, data.Scan0, byteCount);
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static ICompileCache? ResolveDefaultCompileCache()
    {
        try
        {
            string? envOverride = Environment.GetEnvironmentVariable("HYPERA_COMPILE_CACHE_DIR");
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                string trimmed = envOverride.Trim();
                if (trimmed.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                    trimmed == "0")
                {
                    return null;
                }

                return new DirectoryCompileCache(trimmed);
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return null;
            }

            return new DirectoryCompileCache(Path.Combine(localAppData, "Hypera", "compile-cache"));
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (int i = _ownedResources.Count - 1; i >= 0; i--)
        {
            try
            {
                _ownedResources[i].Dispose();
            }
            catch
            {
                // Ensure every resource gets a chance to clean up.
            }
        }

        _ownedResources.Clear();
    }
}
