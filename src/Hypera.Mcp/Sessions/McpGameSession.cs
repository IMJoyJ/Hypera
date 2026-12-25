using Hypera.Database.Sqlite;
using Hypera.Mcp.Storage;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;

namespace Hypera.Mcp.Sessions;

/// <summary>
/// Isolated, thread-guarded interactive MCP game session wrapping a live <see cref="HyperaGameHost"/>,
/// <see cref="CopyOnWriteUserStorage"/> (or leased direct storage), intelligent stepping/animation engine,
/// <see cref="McpDisplayFormatter"/>, two-tier <see cref="EngineSaveState"/> store, and JSONL transcript recorder.
/// </summary>
public sealed partial class McpGameSession : IDisposable
{
    private const int StepChunkBudget = 50_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _metaLock = new();
    private readonly SharedPackageLease _packageLease;
    private readonly DirectStorageLease? _directLease;
    private readonly HyperaGameHost _host;
    private readonly CopyOnWriteUserStorage? _cowStorage;
    private readonly IWritableUserStorage _activeStorage;
    private readonly McpDisplayFormatter _formatter = new();
    private readonly McpTranscriptRecorder _transcript = new();
    private readonly Dictionary<string, EngineSaveState> _memorySnapshots = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly string _screenshotTempDir;

    private readonly bool _defaultAutoAdvanceWait;
    private readonly bool _defaultAutoSkipAnimations;
    private readonly bool _defaultIncludeLoc;
    private readonly int _defaultMaxWaits;
    private readonly int _defaultMaxAnimationFrames;
    private readonly int _maxStepIterations;

    private DateTimeOffset _lastActivityUtc;
    private EngineStepStatus _cachedStatus;
    private string? _cachedLocation;
    private int _screenshotSeq;
    private int _inFlight;
    private int _disposed;
    private int _resourcesDisposed;

    private McpGameSession(
        string sessionId,
        string gamePath,
        McpStorageMode storageMode,
        int idleTimeoutSec,
        SharedPackageLease packageLease,
        DirectStorageLease? directLease,
        HyperaGameHost host,
        CopyOnWriteUserStorage? cowStorage,
        IWritableUserStorage activeStorage,
        McpLoadGameOptions options,
        TimeProvider timeProvider)
    {
        SessionId = sessionId;
        GamePath = gamePath;
        StorageMode = storageMode;
        IdleTimeoutSec = idleTimeoutSec;
        _packageLease = packageLease;
        _directLease = directLease;
        _host = host;
        _cowStorage = cowStorage;
        _activeStorage = activeStorage;
        _timeProvider = timeProvider;

        _defaultAutoAdvanceWait = options.AutoAdvanceWait;
        _defaultAutoSkipAnimations = options.AutoSkipAnimations;
        _defaultIncludeLoc = options.IncludeLoc;
        _defaultMaxWaits = Math.Max(0, options.MaxWaits);
        _defaultMaxAnimationFrames = Math.Max(0, options.MaxAnimationFrames);
        _maxStepIterations = Math.Max(1_000, options.MaxStepIterations);

        CreatedAtUtc = _timeProvider.GetUtcNow();
        _lastActivityUtc = CreatedAtUtc;
        _cachedStatus = host.Engine.Status;
        _cachedLocation = McpDisplayFormatter.ResolveCurrentLocation(host.Engine);
        _screenshotTempDir = Path.Combine(Path.GetTempPath(), "hypera-mcp", sessionId);

        GameTitle = host.Engine.FastVariables?.GameBase.Title ?? string.Empty;
        _transcript.RecordMeta(
            sessionId,
            gamePath,
            GameTitle,
            storageMode,
            options.SaveDir,
            options.Seed,
            options.LoadSaveSlot,
            CreatedAtUtc);
    }

    public string SessionId { get; }
    public string GamePath { get; }
    public string GameTitle { get; }
    public McpStorageMode StorageMode { get; }
    public int IdleTimeoutSec { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public CopyOnWriteUserStorage? CowStorage => _cowStorage;
    internal EmueraEngine Engine => _host.Engine;

    internal IDisposable AcquireBusyLockForTest()
    {
        lock (_metaLock)
        {
            if (_disposed != 0)
            {
                throw new ObjectDisposedException(nameof(McpGameSession));
            }

            if (!_gate.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out acquiring session gate for test.");
            }

            _inFlight = 1;
        }

        return new GateReleaser(this);
    }

    private sealed class GateReleaser(McpGameSession owner) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseInFlightGate();
            }
        }
    }

    public DateTimeOffset LastActivityUtc
    {
        get
        {
            lock (_metaLock)
            {
                return _lastActivityUtc;
            }
        }
    }

    public static (McpGameSession Session, McpTurnResult InitialTurn) CreateAndBoot(
        string sessionId,
        McpLoadGameOptions options,
        SharedPackageCache packageCache,
        DirectStorageLeaseRegistry leaseRegistry,
        TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(packageCache);
        ArgumentNullException.ThrowIfNull(leaseRegistry);

        int idleTimeoutSec = options.IdleTimeoutSec <= 0
            ? McpSessionDefaults.DefaultIdleTimeoutSec
            : Math.Clamp(options.IdleTimeoutSec, 1, McpSessionDefaults.MaxIdleTimeoutSec);

        bool effectiveAllowLarge = packageCache.DefaultAllowLargePackage || options.AllowLargePackage;
        SharedPackageLease packageLease = packageCache.Acquire(options.Path, allowLargePackage: effectiveAllowLarge);
        DirectStorageLease? directLease = null;
        HyperaGameHost? host = null;

        try
        {
            IReadOnlyCollection<string> validExtensions = packageLease.Package.Config.RuntimeOptions.ValidExtensions;
            CopyOnWriteUserStorage? cowStorage = null;
            IWritableUserStorage activeStorage;

            if (options.StorageMode == McpStorageMode.Direct)
            {
                string directDir = ResolveDirectSaveDirectory(options.SaveDir, packageLease);
                Directory.CreateDirectory(directDir);
                directLease = leaseRegistry.Acquire(directDir, sessionId);
                activeStorage = new WritableSaveDirectory(directDir, validExtensions);
            }
            else
            {
                long cowQuota = options.MaxCowBytes > 0 ? options.MaxCowBytes : McpSessionDefaults.DefaultMaxCowBytes;
                cowStorage = new CopyOnWriteUserStorage(options.SaveDir, validExtensions, cowQuota);
                activeStorage = cowStorage;
            }

            PluginResolution pluginResolution = ResolveSessionPlugins(packageLease, options.SaveDir);

            var loadOptions = new HyperaGameLoadOptions
            {
                SharedPackage = packageLease.Package,
                WritableStorage = activeStorage,
                DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                RandomSeed = options.Seed,
                AutoStartSystemFlow = true,
                HepReadOptions = packageCache.CreateHepReadOptions(effectiveAllowLarge),
                BytecodeReadOptions = packageCache.CreateBytecodeReadOptions(effectiveAllowLarge),
                Plugins = pluginResolution.Packages,
                PluginPolicy = PluginPolicy.Default,
                Capabilities = new PluginCapabilities
                {
                    Storage = new PluginFileStorage(activeStorage),
                },
                HostEnvironment = new HyperaEnvironment("tool", PluginsAllowed: true, NetworkAllowed: false),
            };

            host = HyperaGameHost.LoadFromVfs(
                packageLease.FileSystem,
                ownsVfs: false,
                options: loadOptions);

            if (options.LoadSaveSlot is int saveSlot)
            {
                try
                {
                    host.Engine.SystemFlow.ExecuteLoadData(saveSlot);
                }
                catch (Exception ex)
                {
                    throw new McpSessionException(
                        McpErrorCodes.PackageLoadFailed,
                        $"Failed to load initial save slot {saveSlot}: {ex.Message}",
                        ex);
                }
            }

            var session = new McpGameSession(
                sessionId,
                packageLease.CanonicalPath,
                options.StorageMode,
                idleTimeoutSec,
                packageLease,
                directLease,
                host,
                cowStorage,
                activeStorage,
                options,
                timeProvider);

            McpTurnResult initialTurn = session.BootStepInitial();
            return (session, initialTurn);
        }
        catch (ResourceLimitExceededException limitEx)
        {
            host?.Dispose();
            directLease?.Dispose();
            packageLease.Dispose();
            throw new McpSessionException(
                McpErrorCodes.ResourceLimitExceeded,
                SharedPackageCache.FormatResourceLimitMessage(limitEx.Context, packageLease.CanonicalPath),
                limitEx);
        }
        catch (InvalidDataException dataEx) when (SharedPackageCache.IsLegacyBytecodeVersionException(dataEx, out string? detectedVersion))
        {
            host?.Dispose();
            directLease?.Dispose();
            packageLease.Dispose();
            throw new McpSessionException(
                McpErrorCodes.LegacyBytecodeVersion,
                SharedPackageCache.FormatLegacyBytecodeMessage(dataEx, packageLease.CanonicalPath, detectedVersion),
                dataEx);
        }
        catch
        {
            host?.Dispose();
            directLease?.Dispose();
            packageLease.Dispose();
            throw;
        }
    }

    public McpSessionSummary GetSummary()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset lastActive = LastActivityUtc;
        double idleSec = Math.Max(0.0, (now - lastActive).TotalSeconds);

        List<string> snapshotNames;
        EngineStepStatus status;
        string? loc;
        lock (_metaLock)
        {
            snapshotNames = [.. _memorySnapshots.Keys.OrderBy(static k => k, StringComparer.Ordinal)];
            status = _disposed != 0 ? EngineStepStatus.Completed : _cachedStatus;
            loc = _disposed != 0 ? null : _cachedLocation;
        }

        return new McpSessionSummary
        {
            SessionId = SessionId,
            GamePath = GamePath,
            GameTitle = GameTitle,
            Status = status,
            StorageMode = StorageMode,
            CreatedAtUtc = CreatedAtUtc,
            LastActivityUtc = lastActive,
            IdleSeconds = Math.Round(idleSec, 2),
            IdleTimeoutSec = IdleTimeoutSec,
            Location = loc,
            MemorySnapshots = snapshotNames,
            TranscriptEntryCount = _transcript.EntryCount,
        };
    }

    public bool IsIdleExpired(DateTimeOffset nowUtc)
    {
        lock (_metaLock)
        {
            if (_disposed != 0)
            {
                return true;
            }

            if (_inFlight != 0)
            {
                return false;
            }

            return (nowUtc - _lastActivityUtc).TotalSeconds >= IdleTimeoutSec;
        }
    }

    public McpTurnResult SendInput(McpInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ExecuteExclusive(() => SendInputCore(options));
    }

    public McpScreenResult GetScreen(int? maxLines = null, bool includeAllButtons = true) =>
        ExecuteExclusive(() =>
        {
            string? loc = McpDisplayFormatter.ResolveCurrentLocation(_host.Engine);
            return _formatter.FormatFullScreen(SessionId, _host.Engine, maxLines, includeAllButtons, _defaultIncludeLoc, loc);
        });

    public McpScreenshotResult TakeScreenshot(string? outputPath = null) =>
        ExecuteExclusive(() => TakeScreenshotCore(outputPath));

    public McpInspectVarsResult InspectVars(IReadOnlyList<string> expressions, bool includeCallstack = true)
    {
        ArgumentNullException.ThrowIfNull(expressions);
        return ExecuteExclusive(() => McpVarInspector.Inspect(SessionId, _host, expressions, includeCallstack));
    }

    public McpSnapshotResult SaveMemorySnapshot(string name, string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "Snapshot name cannot be empty.");
        }

        string trimmedName = name.Trim();
        return ExecuteExclusive(() =>
        {
            EngineSaveState captured = _host.Engine.CaptureSaveState(new SaveStateCaptureOptions
            {
                Summary = summary,
                SavedAtUtc = _timeProvider.GetUtcNow(),
            });

            bool replaced = false;
            int count;
            lock (_metaLock)
            {
                if (_memorySnapshots.TryGetValue(trimmedName, out EngineSaveState? old))
                {
                    old.Dispose();
                    replaced = true;
                }

                _memorySnapshots[trimmedName] = captured;
                count = _memorySnapshots.Count;
            }

            SaveStateMetadata m = captured.Metadata;
            string? loc = McpDisplayFormatter.ResolveCurrentLocation(_host.Engine);
            _transcript.RecordSnapshot(trimmedName, m.Summary, loc, outputPath: null, _timeProvider.GetUtcNow());

            return new McpSnapshotResult(
                SessionId,
                trimmedName,
                replaced,
                count,
                new McpMemorySnapshotInfo(trimmedName, m.Summary, m.FunctionName, m.LineNumber, m.DayValue, m.SavedAtUtc));
        });
    }

    public McpRestoreResult RestoreMemorySnapshot(string name, bool pushUndo = true)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "Snapshot name cannot be empty.");
        }

        string trimmedName = name.Trim();
        return ExecuteExclusive(() =>
        {
            EngineSaveState? state;
            lock (_metaLock)
            {
                _memorySnapshots.TryGetValue(trimmedName, out state);
            }

            if (state is null)
            {
                throw new McpSessionException(
                    McpErrorCodes.SnapshotNotFound,
                    $"Memory snapshot '{trimmedName}' was not found in session '{SessionId}'.");
            }

            SaveStateRestoreResult restore = _host.Engine.RestoreSaveState(
                state,
                new SaveStateRestoreOptions { PushUndoCheckpoint = pushUndo });

            return FinalizeRestoreResult(trimmedName, restore);
        });
    }

    public IReadOnlyList<McpMemorySnapshotInfo> ListMemorySnapshots() =>
        ExecuteExclusive(() =>
        {
            lock (_metaLock)
            {
                var list = new List<McpMemorySnapshotInfo>(_memorySnapshots.Count);
                foreach (KeyValuePair<string, EngineSaveState> kv in _memorySnapshots.OrderBy(static k => k.Key, StringComparer.Ordinal))
                {
                    SaveStateMetadata m = kv.Value.Metadata;
                    list.Add(new McpMemorySnapshotInfo(kv.Key, m.Summary, m.FunctionName, m.LineNumber, m.DayValue, m.SavedAtUtc));
                }

                return list;
            }
        });

    public McpExportSnapshotResult ExportSnapshotFile(string outputPath, string? name = null, string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "Output path cannot be empty.");
        }

        return ExecuteExclusive(() =>
        {
            string fullPath = Path.GetFullPath(outputPath.Trim());
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] hssBytes;
            SaveStateMetadata metadata;
            string sourceLabel;

            if (!string.IsNullOrWhiteSpace(name))
            {
                string trimmedName = name.Trim();
                EngineSaveState? named;
                lock (_metaLock)
                {
                    _memorySnapshots.TryGetValue(trimmedName, out named);
                }

                if (named is null)
                {
                    throw new McpSessionException(
                        McpErrorCodes.SnapshotNotFound,
                        $"Memory snapshot '{trimmedName}' was not found in session '{SessionId}'.");
                }

                hssBytes = SaveStateCodec.Serialize(named);
                metadata = SaveStateCodec.PeekMetadata(hssBytes);
                sourceLabel = trimmedName;
            }
            else
            {
                using EngineSaveState live = _host.Engine.CaptureSaveState(new SaveStateCaptureOptions
                {
                    Summary = summary,
                    SavedAtUtc = _timeProvider.GetUtcNow(),
                });
                hssBytes = SaveStateCodec.Serialize(live);
                metadata = SaveStateCodec.PeekMetadata(hssBytes);
                sourceLabel = "live";
            }

            File.WriteAllBytes(fullPath, hssBytes);
            string? loc = McpDisplayFormatter.ResolveCurrentLocation(_host.Engine);
            _transcript.RecordSnapshot(sourceLabel, metadata.Summary, loc, fullPath, _timeProvider.GetUtcNow());

            return new McpExportSnapshotResult(SessionId, fullPath, hssBytes.LongLength, sourceLabel, metadata);
        });
    }

    public McpRestoreResult ImportSnapshotFile(string inputPath, bool pushUndo = true)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "Input snapshot path cannot be empty.");
        }

        return ExecuteExclusive(() =>
        {
            string fullPath = Path.GetFullPath(inputPath.Trim());
            if (!File.Exists(fullPath))
            {
                throw new McpSessionException(
                    McpErrorCodes.FileNotFound,
                    $"Snapshot file not found: '{fullPath}'.");
            }

            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            SaveStateRestoreResult restore = _host.Engine.ImportSaveState(
                fs,
                new SaveStateRestoreOptions { PushUndoCheckpoint = pushUndo });

            return FinalizeRestoreResult(fullPath, restore);
        });
    }

    public McpExportTranscriptResult ExportTranscriptJsonl(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "Transcript output path cannot be empty.");
        }

        return ExecuteExclusive(() =>
        {
            (string fullPath, int entryCount, long bytes) = _transcript.ExportJsonl(outputPath);
            return new McpExportTranscriptResult(SessionId, fullPath, entryCount, bytes);
        });
    }

    public McpSessionFilesResult ListSessionFiles() =>
        ExecuteExclusive(() =>
        {
            if (_cowStorage is not null)
            {
                IReadOnlyList<McpSessionFileEntry> entries = _cowStorage.ListWrittenFileEntries();
                return new McpSessionFilesResult(SessionId, StorageMode, entries, _cowStorage.UpperTotalBytes);
            }

            var directFiles = new List<McpSessionFileEntry>();
            long total = 0L;
            foreach (string rel in _activeStorage.EnumerateFiles(recursive: true))
            {
                long len = _activeStorage.ReadAllBytes(rel).LongLength;
                total += len;
                directFiles.Add(new McpSessionFileEntry(rel, len));
            }

            return new McpSessionFilesResult(SessionId, StorageMode, directFiles, total);
        });

    public McpExportFileResult ExportSessionFile(string virtualPath, string outputPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "virtual_path cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "output_path cannot be empty.");
        }

        return ExecuteExclusive(() =>
        {
            byte[] data;
            if (_cowStorage is not null)
            {
                if (!_cowStorage.TryReadWrittenFile(virtualPath, out data))
                {
                    if (_cowStorage.FileExists(virtualPath))
                    {
                        data = _cowStorage.ReadAllBytes(virtualPath);
                    }
                    else
                    {
                        throw new McpSessionException(
                            McpErrorCodes.FileNotFound,
                            $"Virtual file '{virtualPath}' was not found in session '{SessionId}' CoW storage.");
                    }
                }
            }
            else
            {
                if (!_activeStorage.FileExists(virtualPath))
                {
                    throw new McpSessionException(
                        McpErrorCodes.FileNotFound,
                        $"Virtual file '{virtualPath}' was not found in session '{SessionId}' storage.");
                }

                data = _activeStorage.ReadAllBytes(virtualPath);
            }

            string normalizedVirtual = VfsPathNormalizer.Normalize(virtualPath);
            string fullOut = Path.GetFullPath(outputPath.Trim());
            string? dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(fullOut, data);
            return new McpExportFileResult(SessionId, normalizedVirtual, fullOut, data.LongLength);
        });
    }

    public void Dispose()
    {
        bool shouldTeardown = false;
        lock (_metaLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            if (_inFlight == 0 && _resourcesDisposed == 0)
            {
                _resourcesDisposed = 1;
                shouldTeardown = true;
            }
        }

        if (shouldTeardown)
        {
            TeardownResourcesCore();
        }
    }

    private void TeardownResourcesCore()
    {
        List<EngineSaveState> snapshotsToDispose;
        lock (_metaLock)
        {
            snapshotsToDispose = [.. _memorySnapshots.Values];
            _memorySnapshots.Clear();
        }

        foreach (EngineSaveState snap in snapshotsToDispose)
        {
            snap.Dispose();
        }

        _host.Dispose();
        _directLease?.Dispose();
        _packageLease.Dispose();
        _gate.Dispose();
    }

    private void ReleaseInFlightGate()
    {
        bool shouldTeardown = false;
        lock (_metaLock)
        {
            _inFlight = 0;
            _gate.Release();
            if (_disposed != 0 && _resourcesDisposed == 0)
            {
                _resourcesDisposed = 1;
                shouldTeardown = true;
            }
        }

        if (shouldTeardown)
        {
            TeardownResourcesCore();
        }
    }

    private T ExecuteExclusive<T>(Func<T> action)
    {
        lock (_metaLock)
        {
            if (_disposed != 0)
            {
                throw new McpSessionException(McpErrorCodes.SessionDisposed, $"Session '{SessionId}' has already been closed.");
            }

            if (!_gate.Wait(0))
            {
                throw new McpSessionException(
                    McpErrorCodes.SessionBusy,
                    $"Session '{SessionId}' is currently executing another operation. Wait for it to finish or use a separate session.");
            }

            _inFlight = 1;
        }

        try
        {
            TouchActivity();
            T result = action();
            TouchActivity();
            return result;
        }
        finally
        {
            ReleaseInFlightGate();
        }
    }

    private void UpdateCachedState(EngineStepStatus status, string? location)
    {
        lock (_metaLock)
        {
            _cachedStatus = status;
            _cachedLocation = location;
        }
    }

    private void TouchActivity()
    {
        lock (_metaLock)
        {
            _lastActivityUtc = _timeProvider.GetUtcNow();
        }
    }

    private static string ResolveDirectSaveDirectory(string? requestedSaveDir, SharedPackageLease packageLease)
    {
        if (!string.IsNullOrWhiteSpace(requestedSaveDir))
        {
            return Path.GetFullPath(requestedSaveDir.Trim());
        }

        if (packageLease.SourceKind == PackageSourceKind.PhysicalDirectory)
        {
            return packageLease.CanonicalPath;
        }

        throw new McpSessionException(
            McpErrorCodes.InvalidArgument,
            "storage_mode='direct' requires an explicit save_dir when loading from a .hep/.zip/.heb package.");
    }

    private static PluginResolution ResolveSessionPlugins(SharedPackageLease lease, string? saveDir)
    {
        var sources = new List<PluginSource>();
        string? settingsDir = null;

        if (!string.IsNullOrWhiteSpace(saveDir))
        {
            string fullSaveDir = Path.GetFullPath(saveDir);
            settingsDir = fullSaveDir;
            bool isSameAsGameDir = Directory.Exists(lease.CanonicalPath) &&
                string.Equals(
                    fullSaveDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(lease.CanonicalPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            if (!isSameAsGameDir)
            {
                sources.Add(PluginSource.FromDirectory(Path.Combine(fullSaveDir, "plugins")));
            }
        }
        else if (Directory.Exists(lease.CanonicalPath))
        {
            settingsDir = Path.GetFullPath(lease.CanonicalPath);
        }

        sources.Add(PluginSource.FromPackage(lease.FileSystem, "plugins"));

        PluginSettings settings = PluginSettings.Empty;
        if (!string.IsNullOrWhiteSpace(settingsDir))
        {
            string settingsPath = Path.Combine(settingsDir, "plugins.json");
            if (File.Exists(settingsPath))
            {
                try
                {
                    if (PluginSettings.TryParse(File.ReadAllBytes(settingsPath), settingsPath, out PluginSettings parsed, out _))
                    {
                        settings = parsed;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        PluginCatalog catalog = PluginCatalog.Scan(sources);
        return PluginSelection.Resolve(catalog.Plugins, settings, PluginPolicy.Default);
    }
}
