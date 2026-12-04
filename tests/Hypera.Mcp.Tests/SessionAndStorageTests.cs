using System.Text.Json;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Mcp.Sessions;
using Hypera.Mcp.Storage;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Mcp.Tests;

internal sealed class TempTestDir : IDisposable
{
    public string Path { get; }

    public TempTestDir(string prefix = "hypera_mcp_test_")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }

    public string Combine(params string[] parts)
    {
        string[] all = new string[parts.Length + 1];
        all[0] = Path;
        Array.Copy(parts, 0, all, 1, parts.Length);
        return System.IO.Path.Combine(all);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
        }
    }
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public ManualTimeProvider(DateTimeOffset startUtc) => _utcNow = startUtc;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow += delta;
}

internal static class SyntheticGameBuilder
{
    public static string CreateGameDirectory(
        TempTestDir root,
        string subDirName,
        string erbContent,
        string? gameTitle = "MCP Test Game",
        bool useSaveFolder = true,
        Dictionary<string, byte[]>? extraFiles = null)
    {
        string dir = root.Combine(subDirName);
        Directory.CreateDirectory(Path.Combine(dir, "CSV"));
        Directory.CreateDirectory(Path.Combine(dir, "ERB"));

        File.WriteAllText(
            Path.Combine(dir, "CSV", "GameBase.csv"),
            $"コード,12345\r\nバージョン,100\r\nタイトル,{gameTitle}\r\n作者,Test\r\n");
        File.WriteAllText(
            Path.Combine(dir, "CSV", "Chara0.csv"),
            "番号,0\r\n名前,Master\r\n呼び名,Master\r\n");
        File.WriteAllText(
            Path.Combine(dir, "CSV", "Chara1.csv"),
            "番号,1\r\n名前,Alice\r\n呼び名,Alice\r\n");
        File.WriteAllText(
            Path.Combine(dir, "emuera.config"),
            $"セーブデータをsavフォルダ内に作成する:{(useSaveFolder ? "YES" : "NO")}\r\nウィンドウ幅:800\r\nウィンドウ高さ:600\r\n");
        File.WriteAllText(Path.Combine(dir, "ERB", "MAIN.ERB"), erbContent);

        if (extraFiles is not null)
        {
            foreach ((string rel, byte[] bytes) in extraFiles)
            {
                string full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                string? parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.WriteAllBytes(full, bytes);
            }
        }

        return dir;
    }

    public static string PackToHep(string gameDir, string outputHepPath)
    {
        using var vfs = new PhysicalDirectoryVfs(gameDir);
        SharedGamePackage shared = HyperaGameHost.LoadSharedPackage(vfs, usePrebuiltBytecode: false);
        byte[] hebBytes = BytecodeSerializer.Serialize(shared.Module);
        var writeOptions = new HepWriteOptions
        {
            Compress = true,
            CompiledOnly = false,
            CompiledBytecodeModule = shared.Module,
        };
        HepPackageWriter.PackDirectoryV2(
            gameDir,
            outputHepPath,
            options: writeOptions,
            prebuiltBytecode: hebBytes);
        return outputHepPath;
    }

    public static string WriteSeedSaveFile(string gameDir, string destSaveDir, int slotNo, long flag0Value, long dayValue = 5)
    {
        Directory.CreateDirectory(destSaveDir);
        using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
            gameDir,
            new HyperaGameLoadOptions
            {
                SaveDirectory = destSaveDir,
                AutoStartSystemFlow = false,
            });

        EmueraEngine engine = host.Engine;
        VariableStore vars = engine.FastVariables!;
        var saveSnap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(vars.GameBase.Code, vars.GameBase.Version, $"Slot {slotNo} FLAG={flag0Value}", EraSaveFileType.Normal, EraSaveSerializer.CurrentBinaryVersion, EraSaveFormat.Text),
        };
        saveSnap.Variables["FLAG"] = EraSaveValue.FromIntArray([flag0Value]);
        saveSnap.Variables["DAY"] = EraSaveValue.FromInt(dayValue);
        byte[] raw = EraSaveSerializer.Save(saveSnap, EraSaveFormat.Text);
        string savPath = Path.Combine(destSaveDir, $"save{slotNo:00}.sav");
        File.WriteAllBytes(savPath, raw);
        return savPath;
    }
}

public sealed class SessionAndStorageTests
{
    private const string SaveAndStateScript = """
        @SYSTEM_TITLE
        PRINTL === TITLE ===
        PRINTL [0] Start
        PRINTL [1] Load Slot 1
        INPUT
        IF RESULT == 1
            LOADDATA 1
            RETURN
        ENDIF
        ADDCHARA 0
        ADDCHARA 1
        DAY = 1
        FLAG:0 = 10
        BEGIN SHOP

        @EVENTLOAD
        PRINTFORML LOADED_EVENT DAY={DAY} FLAG0={FLAG:0}

        @SHOW_SHOP
        PRINTFORML SHOP_STATE DAY={DAY} FLAG0={FLAG:0}
        PRINTL [110] Set FLAG 111 and Save
        PRINTL [120] Set FLAG 222 and Save
        PRINTL [130] Write Text File
        PRINTL [140] Branch A
        PRINTL [150] Branch B
        PRINTL [999] Quit

        @USERSHOP
        IF RESULT == 110
            FLAG:0 = 111
            SAVEDATA 1, "Saved 111"
            PRINTL SAVED_111
        ELSEIF RESULT == 120
            FLAG:0 = 222
            SAVEDATA 1, "Saved 222"
            PRINTL SAVED_222
        ELSEIF RESULT == 130
            SAVETEXT "hello-" + TOSTR(FLAG:0), "note.txt"
            PRINTFORML READBACK=%LOADTEXT("note.txt")%
        ELSEIF RESULT == 140
            FLAG:0 = 404
            DAY = 40
            PRINTL TOOK_BRANCH_A
        ELSEIF RESULT == 150
            FLAG:0 = 505
            DAY = 50
            PRINTL TOOK_BRANCH_B
        ELSEIF RESULT == 999
            QUIT
        ENDIF

        @HELPER_MUTATE
        #FUNCTION
        FLAG:0 = 999
        RETURNF 1
        """;

    [Fact]
    public void CopyOnWriteUserStorage_BridgesFlatSavAndGameRoot_TombstonesAndEnforcesQuota()
    {
        using var tmp = new TempTestDir();
        string flatSavDir = tmp.Combine("dist", "sav");
        Directory.CreateDirectory(flatSavDir);
        string seedFile = Path.Combine(flatSavDir, "save01.sav");
        byte[] seedBytes = "SEED_CONTENT_V1"u8.ToArray();
        File.WriteAllBytes(seedFile, seedBytes);

        // 1. Flat sav/ pointer (like dist/sav)
        var cowFlat = new CopyOnWriteUserStorage(flatSavDir, ["txt"], maxUpperBytes: 1024);
        Assert.True(cowFlat.SeedIsFlatSavDirectory);
        Assert.True(cowFlat.DirectoryExists("sav"));
        Assert.True(cowFlat.FileExists("sav/save01.sav"));
        Assert.True(cowFlat.FileExists("save01.sav"));
        Assert.Equal(seedBytes, cowFlat.ReadAllBytes("sav/save01.sav"));
        Assert.Contains("sav/save01.sav", cowFlat.EnumerateFiles("sav", "*.sav"));
        Assert.Empty(cowFlat.ListWrittenFiles());

        // Write upper override -> seed on disk untouched
        byte[] overrideBytes = "UPPER_OVERRIDE"u8.ToArray();
        cowFlat.WriteAllBytes("sav/save01.sav", overrideBytes);
        Assert.Equal(overrideBytes, cowFlat.ReadAllBytes("sav/save01.sav"));
        Assert.Equal(seedBytes, File.ReadAllBytes(seedFile));
        Assert.Contains("sav/save01.sav", cowFlat.ListWrittenFiles());
        Assert.True(cowFlat.TryReadWrittenFile("sav/save01.sav", out byte[] exported));
        Assert.Equal(overrideBytes, exported);

        // Delete tombstones both upper and lower without deleting disk file
        cowFlat.DeleteFile("sav/save01.sav");
        Assert.False(cowFlat.FileExists("sav/save01.sav"));
        Assert.False(cowFlat.FileExists("save01.sav"));
        Assert.Throws<FileNotFoundException>(() => cowFlat.ReadAllBytes("sav/save01.sav"));
        Assert.DoesNotContain("sav/save01.sav", cowFlat.EnumerateFiles("sav", "*.sav"));
        Assert.True(File.Exists(seedFile));

        // Re-write clears tombstone
        cowFlat.SaveText("notes.txt", "hello world");
        Assert.Equal("hello world", cowFlat.LoadText("notes.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => cowFlat.SaveText("bad.exe", "nope"));
        Assert.Throws<InvalidOperationException>(() => cowFlat.WriteAllBytes("../escape.sav", [1, 2, 3]));
        Assert.Throws<UnauthorizedAccessException>(() => cowFlat.WriteAllBytes(Path.GetFullPath(seedFile), [1, 2, 3]));
        Assert.Throws<InvalidOperationException>(() => cowFlat.WriteAllBytes("big.bin", new byte[2048]));

        // 2. Game-root directory containing sav/ subfolder
        string rootDir = tmp.Combine("dist");
        var cowRoot = new CopyOnWriteUserStorage(rootDir, ["txt"]);
        Assert.False(cowRoot.SeedIsFlatSavDirectory);
        Assert.True(cowRoot.FileExists("sav/save01.sav"));
        Assert.True(cowRoot.FileExists("save01.sav"));
        Assert.Equal(seedBytes, cowRoot.ReadAllBytes("save01.sav"));
    }

    [Fact]
    public void DirectStorageLeaseRegistry_ExclusiveLease_BlocksConcurrentAndReleasesCleanly()
    {
        using var tmp = new TempTestDir();
        string dir = tmp.Combine("saves");
        Directory.CreateDirectory(dir);
        var registry = new DirectStorageLeaseRegistry();

        using (DirectStorageLease lease1 = registry.Acquire(dir, "s_one"))
        {
            Assert.True(registry.IsLeased(dir, out string? owner));
            Assert.Equal("s_one", owner);

            McpSessionException ex = Assert.Throws<McpSessionException>(() =>
                registry.Acquire(dir + Path.DirectorySeparatorChar, "s_two"));
            Assert.Equal(McpErrorCodes.DirectStorageConflict, ex.ErrorCode);
            Assert.Contains("s_one", ex.Message);
        }

        Assert.False(registry.IsLeased(dir, out _));
        using DirectStorageLease lease2 = registry.Acquire(dir, "s_two");
        Assert.Equal("s_two", lease2.SessionId);
    }

    [Fact]
    public void SharedPackageCache_NonLockingOverwrite_RefCountingAndReload()
    {
        using var tmp = new TempTestDir();
        string dirV1 = SyntheticGameBuilder.CreateGameDirectory(tmp, "game_v1", SaveAndStateScript, "Title V1");
        string dirV2 = SyntheticGameBuilder.CreateGameDirectory(tmp, "game_v2", SaveAndStateScript + "\r\n; extra v2 padding\r\n", "Title V2");
        string hepPath = tmp.Combine("game.hep");
        SyntheticGameBuilder.PackToHep(dirV1, hepPath);

        using var cache = new SharedPackageCache(maxIdleEntries: 2);

        using SharedPackageLease lease1 = cache.Acquire(hepPath);
        using SharedPackageLease lease2 = cache.Acquire(hepPath);
        Assert.Same(lease1.Package, lease2.Package);
        Assert.Equal(2, cache.GetActiveRefCount(hepPath));
        Assert.Equal("Title V1", lease1.Package.GameData.GameBase.Title);

        // External build overwrites the live .hep on disk while 2 sessions hold active leases!
        SyntheticGameBuilder.PackToHep(dirV2, hepPath);
        File.SetLastWriteTimeUtc(hepPath, DateTime.UtcNow.AddSeconds(5));

        using SharedPackageLease lease3 = cache.Acquire(hepPath);
        Assert.NotSame(lease1.Package, lease3.Package);
        Assert.Equal("Title V2", lease3.Package.GameData.GameBase.Title);

        // Old leases still read cleanly from their immutable in-memory buffer
        Assert.True(lease1.FileSystem.FileExists("CSV/GameBase.csv"));

        lease1.Dispose();
        lease2.Dispose();
        Assert.Equal(1, cache.GetActiveRefCount(hepPath));

        lease3.Dispose();
        Assert.Equal(0, cache.GetActiveRefCount(hepPath));
        Assert.Equal(1, cache.EvictUnused());
        Assert.Equal(0, cache.CachedEntryCount);

        // Verify .zip and .heb non-locking loads too
        string zipPath = tmp.Combine("game.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(dirV1, zipPath);
        using (SharedPackageLease zipLease = cache.Acquire(zipPath))
        {
            Assert.Equal(PackageSourceKind.ZipArchive, zipLease.SourceKind);
            Assert.Equal("Title V1", zipLease.Package.GameData.GameBase.Title);
            // Overwrite zip on disk while lease is live -> zero OS lock
            File.WriteAllBytes(zipPath, File.ReadAllBytes(zipPath));
        }

        string hebPath = Path.Combine(dirV1, "game.heb");
        using (var vfs = new PhysicalDirectoryVfs(dirV1))
        {
            SharedGamePackage pkg = HyperaGameHost.LoadSharedPackage(vfs, usePrebuiltBytecode: false);
            File.WriteAllBytes(hebPath, BytecodeSerializer.Serialize(pkg.Module));
        }

        using (SharedPackageLease hebLease = cache.Acquire(hebPath))
        {
            Assert.Equal(PackageSourceKind.HebModule, hebLease.SourceKind);
            Assert.Equal("Title V1", hebLease.Package.GameData.GameBase.Title);
            File.WriteAllBytes(hebPath, File.ReadAllBytes(hebPath));
        }

        // Physical directory paths with/without trailing separator share one cache entry & ref-count
        using SharedPackageLease dirLease1 = cache.Acquire(dirV1);
        using SharedPackageLease dirLease2 = cache.Acquire(dirV1 + Path.DirectorySeparatorChar);
        Assert.Same(dirLease1.Package, dirLease2.Package);
        Assert.Equal(2, cache.GetActiveRefCount(dirV1));
        Assert.Equal(2, cache.GetActiveRefCount(dirV1 + Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task SessionManager_ParallelCowSessions_IsolateWritesAndNeverTouchSeedDir()
    {
        using var tmp = new TempTestDir();
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "game", SaveAndStateScript);
        string hepPath = SyntheticGameBuilder.PackToHep(gameDir, tmp.Combine("test.hep"));
        string seedSavDir = tmp.Combine("seed_sav");
        string seedSavePath = SyntheticGameBuilder.WriteSeedSaveFile(gameDir, seedSavDir, slotNo: 1, flag0Value: 77, dayValue: 3);
        byte[] originalSeedBytes = File.ReadAllBytes(seedSavePath);
        string[] originalFiles = Directory.GetFiles(seedSavDir);

        await using var manager = new McpSessionManager();

        Task<McpTurnResult> load1 = manager.LoadGameAsync(new McpLoadGameOptions { Path = hepPath, SaveDir = seedSavDir });
        Task<McpTurnResult> load2 = manager.LoadGameAsync(new McpLoadGameOptions { Path = hepPath, SaveDir = seedSavDir });
        McpTurnResult[] loads = await Task.WhenAll(load1, load2);

        string s1 = loads[0].SessionId;
        string s2 = loads[1].SessionId;
        Assert.NotEqual(s1, s2);

        // Drive both sessions in parallel down divergent save/file paths
        Task<McpTurnResult> t1 = manager.SendInputAsync(s1, new McpInputOptions { Inputs = ["0", "110", "130"] });
        Task<McpTurnResult> t2 = manager.SendInputAsync(s2, new McpInputOptions { Inputs = ["0", "120", "130"] });
        McpTurnResult[] results = await Task.WhenAll(t1, t2);

        Assert.Contains("SAVED_111", results[0].FormattedOutput);
        Assert.Contains("READBACK=hello-111", results[0].FormattedOutput);
        Assert.Contains("SAVED_222", results[1].FormattedOutput);
        Assert.Contains("READBACK=hello-222", results[1].FormattedOutput);

        McpSessionFilesResult files1 = await manager.ListSessionFilesAsync(s1);
        McpSessionFilesResult files2 = await manager.ListSessionFilesAsync(s2);
        Assert.Contains(files1.Files, f => f.VirtualPath.Equals("note.txt", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(files2.Files, f => f.VirtualPath.Equals("note.txt", StringComparison.OrdinalIgnoreCase));

        string exported1 = tmp.Combine("out1", "note.txt");
        string exported2 = tmp.Combine("out2", "note.txt");
        await manager.ExportSessionFileAsync(s1, "note.txt", exported1);
        await manager.ExportSessionFileAsync(s2, "note.txt", exported2);
        Assert.Contains("hello-111", File.ReadAllText(exported1));
        Assert.Contains("hello-222", File.ReadAllText(exported2));

        // Seed save directory MUST be 100% untouched!
        Assert.Equal(originalFiles, Directory.GetFiles(seedSavDir));
        Assert.Equal(originalSeedBytes, File.ReadAllBytes(seedSavePath));
    }

    [Fact]
    public async Task SessionManager_DirectConflict_MaxSessions_IdleEviction_AndSessionBusy()
    {
        using var tmp = new TempTestDir();
        string busyScript = """
            @SYSTEM_TITLE
            PRINTL [0] Loop
            INPUT
            LOCAL = 0
            WHILE LOCAL < 80000
                LOCAL += 1
            WEND
            PRINTFORML DONE {LOCAL}
            INPUT
            """;
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "game", busyScript);
        string hepPath = SyntheticGameBuilder.PackToHep(gameDir, tmp.Combine("busy.hep"));
        string directDir = tmp.Combine("direct_sav");
        Directory.CreateDirectory(directDir);

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
        var leaseRegistry = new DirectStorageLeaseRegistry();
        await using var manager = new McpSessionManager(
            maxSessions: 2,
            evictionSweepInterval: TimeSpan.FromMinutes(10),
            timeProvider: clock,
            leaseRegistry: leaseRegistry);

        McpTurnResult first = await manager.LoadGameAsync(new McpLoadGameOptions
        {
            Path = hepPath,
            SaveDir = directDir,
            StorageMode = McpStorageMode.Direct,
            IdleTimeoutSec = 60,
        });

        // Second direct session on same dir must fail with direct_storage_conflict
        McpSessionException conflictEx = await Assert.ThrowsAsync<McpSessionException>(() =>
            manager.LoadGameAsync(new McpLoadGameOptions
            {
                Path = hepPath,
                SaveDir = directDir,
                StorageMode = McpStorageMode.Direct,
            }));
        Assert.Equal(McpErrorCodes.DirectStorageConflict, conflictEx.ErrorCode);

        // CoW session fills slot 2
        McpTurnResult second = await manager.LoadGameAsync(new McpLoadGameOptions
        {
            Path = hepPath,
            SaveDir = directDir,
            StorageMode = McpStorageMode.Cow,
            IdleTimeoutSec = 300,
        });

        // 3rd session exceeds maxSessions=2
        McpSessionException capEx = await Assert.ThrowsAsync<McpSessionException>(() =>
            manager.LoadGameAsync(new McpLoadGameOptions { Path = hepPath }));
        Assert.Equal(McpErrorCodes.MaxSessionsReached, capEx.ErrorCode);

        // Deterministic overlapping-call contention + in-flight idle-eviction protection on SAME session_id
        McpGameSession internalSession = manager.RequireSession(second.SessionId);
        using (internalSession.AcquireBusyLockForTest())
        {
            McpSessionException busyEx = await Assert.ThrowsAsync<McpSessionException>(() =>
                manager.GetScreenAsync(second.SessionId));
            Assert.Equal(McpErrorCodes.SessionBusy, busyEx.ErrorCode);

            McpSessionException busyInputEx = await Assert.ThrowsAsync<McpSessionException>(() =>
                manager.SendInputAsync(second.SessionId, new McpInputOptions { Value = "0" }));
            Assert.Equal(McpErrorCodes.SessionBusy, busyInputEx.ErrorCode);

            // Different session_id STILL executes cleanly in parallel while `second` is busy!
            McpScreenResult firstScreen = await manager.GetScreenAsync(first.SessionId);
            Assert.Equal(first.SessionId, firstScreen.SessionId);

            // ListSessions reads cached summary cleanly without touching engine unlocked
            IReadOnlyList<McpSessionSummary> summaries = manager.ListSessions();
            Assert.Equal(2, summaries.Count);

            // Advance clock past BOTH timeouts (400s > 60s and > 300s):
            // idle `first` IS evicted, while in-flight `second` MUST NOT be evicted mid-execution!
            clock.Advance(TimeSpan.FromSeconds(400));
            int evictedWhileBusy = manager.EvictIdleSessionsNow();
            Assert.Equal(1, evictedWhileBusy);
            Assert.Equal(1, manager.ActiveSessionCount);
            Assert.False(leaseRegistry.IsLeased(directDir, out _));
            Assert.False(internalSession.IsDisposed);
        }

        // After lock releases, `second` runs cleanly with uncorrupted VM (touching activity resets idle clock)
        McpTurnResult afterBusy = await manager.SendInputAsync(second.SessionId, new McpInputOptions { Value = "0" });
        Assert.Contains("DONE 80000", afterBusy.FormattedOutput);

        // Evicted `first` session returns session_not_found
        McpSessionException notFoundEx = await Assert.ThrowsAsync<McpSessionException>(() =>
            manager.GetScreenAsync(first.SessionId));
        Assert.Equal(McpErrorCodes.SessionNotFound, notFoundEx.ErrorCode);

        // Verify deferred Dispose while in-flight does NOT tear down live engine/package until work exits
        using (IDisposable hold = internalSession.AcquireBusyLockForTest())
        {
            Assert.True(manager.EndSession(second.SessionId));
            Assert.True(internalSession.IsDisposed);
            // Package ref-count remains held until the in-flight operation exits
            Assert.Equal(1, manager.PackageCache.GetActiveRefCount(hepPath));
            hold.Dispose();
        }

        Assert.Equal(0, manager.PackageCache.GetActiveRefCount(hepPath));
    }

    [Fact]
    public async Task Session_LoadSaveSlot_InspectVarsReadOnly_TwoTierSaveState_AndTranscript()
    {
        using var tmp = new TempTestDir();
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "game", SaveAndStateScript);
        string hepPath = SyntheticGameBuilder.PackToHep(gameDir, tmp.Combine("state.hep"));
        string seedSavDir = tmp.Combine("sav");
        SyntheticGameBuilder.WriteSeedSaveFile(gameDir, seedSavDir, slotNo: 1, flag0Value: 77, dayValue: 5);

        await using var manager = new McpSessionManager();

        // Boot directly from save01.sav via LoadSaveSlot
        McpTurnResult loaded = await manager.LoadGameAsync(new McpLoadGameOptions
        {
            Path = hepPath,
            SaveDir = seedSavDir,
            LoadSaveSlot = 1,
        });
        string sid = loaded.SessionId;
        Assert.Contains("LOADED_EVENT DAY=5 FLAG0=77", loaded.FormattedOutput);
        Assert.Contains("SHOP_STATE DAY=5 FLAG0=77", loaded.FormattedOutput);

        // Read-only inspect_vars: reads vars + rejects mutating & dynamic-eval expressions without side effects
        McpInspectVarsResult inspect = await manager.InspectVarsAsync(
            sid,
            [
                "DAY",
                "FLAG:0",
                "FLAG:0 + 23",
                "EXISTVAR(\"FLAG\")",
                "FLAG:0 = 999",
                "FLAG:0++",
                "RAND(10)",
                "HELPER_MUTATE()",
                "STRFORM(\"{HELPER_MUTATE()}\")",
                "GETVAR(\"FLAG:(HELPER_MUTATE())\")",
                "GETVARS(\"SAVESTR:(HELPER_MUTATE())\")",
                "EXISTVAR(\"FLAG:(HELPER_MUTATE())\", 1)",
            ],
            includeCallstack: true);

        Assert.Equal("5", inspect.Variables[0].Value);
        Assert.Equal("77", inspect.Variables[1].Value);
        Assert.Equal("100", inspect.Variables[2].Value);
        Assert.True(inspect.Variables[3].Succeeded);
        Assert.Equal("1", inspect.Variables[3].Value);
        for (int idx = 4; idx < inspect.Variables.Count; idx++)
        {
            Assert.False(inspect.Variables[idx].Succeeded, $"Expected '{inspect.Variables[idx].Expression}' to be rejected.");
        }

        // Verify FLAG:0 was NOT mutated by rejected expressions
        McpInspectVarsResult verifyUnmutated = await manager.InspectVarsAsync(sid, ["FLAG:0"]);
        Assert.Equal("77", verifyUnmutated.Variables[0].Value);

        // Tier 1 (in-memory snapshot) -> Branch A -> restore -> Branch B
        McpSnapshotResult snap = await manager.SaveMemorySnapshotAsync(sid, "fork_point", "Before branching");
        Assert.Equal("fork_point", snap.Name);
        Assert.Equal(1, snap.SnapshotCount);

        McpTurnResult branchA = await manager.SendInputAsync(sid, new McpInputOptions { Value = "140" });
        Assert.Contains("TOOK_BRANCH_A", branchA.FormattedOutput);
        Assert.Contains("DAY=40 FLAG0=404", branchA.FormattedOutput);

        McpRestoreResult restored = await manager.RestoreMemorySnapshotAsync(sid, "fork_point");
        Assert.True(restored.Succeeded);

        McpInspectVarsResult afterRestore = await manager.InspectVarsAsync(sid, ["DAY", "FLAG:0"]);
        Assert.Equal("5", afterRestore.Variables[0].Value);
        Assert.Equal("77", afterRestore.Variables[1].Value);

        // Tier 2 (.hss disk export/import)
        string hssPath = tmp.Combine("snapshots", "fork.hss");
        McpExportSnapshotResult exported = await manager.ExportSnapshotFileAsync(sid, hssPath, name: "fork_point");
        Assert.True(File.Exists(exported.OutputPath));
        Assert.True(exported.Bytes > 32);

        McpTurnResult branchB = await manager.SendInputAsync(sid, new McpInputOptions { Value = "150" });
        Assert.Contains("TOOK_BRANCH_B", branchB.FormattedOutput);
        Assert.Contains("DAY=50 FLAG0=505", branchB.FormattedOutput);

        McpRestoreResult imported = await manager.ImportSnapshotFileAsync(sid, hssPath);
        Assert.True(imported.Succeeded);
        McpInspectVarsResult afterImport = await manager.InspectVarsAsync(sid, ["DAY", "FLAG:0"]);
        Assert.Equal("5", afterImport.Variables[0].Value);
        Assert.Equal("77", afterImport.Variables[1].Value);

        // Export JSONL transcript and verify structure
        string jsonlPath = tmp.Combine("transcript.jsonl");
        McpExportTranscriptResult transcript = await manager.ExportTranscriptJsonlAsync(sid, jsonlPath);
        string[] lines = File.ReadAllLines(transcript.OutputPath);
        Assert.Equal(transcript.EntryCount, lines.Length);
        Assert.True(lines.Length >= 6);

        using JsonDocument firstDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal("meta", firstDoc.RootElement.GetProperty("type").GetString());

        var roles = new List<string>();
        foreach (string line in lines)
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            roles.Add(doc.RootElement.GetProperty("role").GetString()!);
        }

        Assert.Contains("game", roles);
        Assert.Contains("assistant", roles);
        Assert.Contains("event", roles);

        string[] alternating = roles.Where(static r => r is "game" or "assistant").ToArray();
        Assert.True(alternating.Length >= 4);
        Assert.Equal("game", alternating[0]);
        for (int i = 1; i < alternating.Length; i++)
        {
            Assert.NotEqual(alternating[i - 1], alternating[i]);
        }
    }
}
