using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hypera.Tests.Runtime;

/// <summary>
/// End-to-end compiler and runtime regression tests for the EE SQLite extension family (<c>SQL_*</c>)
/// and no-focus timed input instructions (<c>TINPUTNF</c>, <c>TINPUTSNF</c>, <c>TONEINPUTNF</c>, <c>TONEINPUTSNF</c>).
/// </summary>
public sealed class EeSqlAndTimedInputTests
{
    [Fact]
    public void LegacyDialect_ConnectionOpen_ReaderReuse_ZeroPolarity_NullAndOutOfRangeColumns_WorksEndToEnd()
    {
        string tempSaveDir = Path.Combine(Path.GetTempPath(), "hypera-test-sql-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempSaveDir);
        try
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("ERB/DB_LEGACY.ERH", """
                #DIMS SAVEDATA DB_NAME
                #DIM READERID
                #DIM CONST FALSE = 0
                #DIM CONST TRUE = 1
                """);
            vfs.AddFile("ERB/MAIN.ERB", """
                @MAIN
                #DIM COUNT_ROWS
                #DIM SUM_VAL
                DB_NAME '= "session_legacy"
                SQL_CONNECTION_OPEN DB_NAME
                SQL_EXECUTE_NONQUERY "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT, score INTEGER)"
                SQL_EXECUTE_NONQUERY "INSERT INTO items (id, name, score) VALUES (1, 'alpha', 100)"
                SQL_EXECUTE_NONQUERY "INSERT INTO items (id, name, score) VALUES (2, NULL, 250)"
                SQL_EXECUTE_NONQUERY "INSERT INTO items (id, name, score) VALUES (3, 'gamma', 50)"

                ; First reader query (legacy polarity: RESULT == 0 means has row, RESULT == 1 means EOF)
                SQL_EXECUTE_READER READERID, "SELECT id, name, score FROM items ORDER BY id"
                COUNT_ROWS = 0
                SUM_VAL = 0
                SQL_READER_READ READERID
                WHILE RESULT == 0
                    COUNT_ROWS += 1
                    SUM_VAL += SQL_READER_GET_LONG(READERID, 2)
                    IF COUNT_ROWS == 1
                        STR:0 '= SQL_READER_GET_STRING(READERID, 1)
                        A:3 = SQL_READER_IS_NULL(READERID, 1)
                        A:4 = SQL_READER_IS_NULL(READERID, 50)
                        STR:3 '= SQL_READER_GET_STRING(READERID, 0)
                    ELSEIF COUNT_ROWS == 2
                        A:5 = SQL_READER_IS_NULL(READERID, 1)
                        STR:1 '= SQL_READER_GET_STRING(READERID, 1)
                    ENDIF
                    SQL_READER_READ READERID
                WEND
                A:0 = COUNT_ROWS
                A:1 = SUM_VAL
                A:2 = RESULT

                ; Re-execute on same READERID without calling SQL_READER_CLOSE (must cleanly replace prior reader)
                SQL_EXECUTE_READER READERID, "SELECT score FROM items WHERE id = 999"
                SQL_READER_READ READERID
                A:6 = RESULT

                ; 1-arg default-connection scalar queries
                A:7 = SQL_EXECUTE_SCALAR_LONG("SELECT COUNT(*) FROM items")
                STR:2 '= SQL_EXECUTE_SCALAR_STRING("SELECT name FROM items WHERE id = 3")

                ; Close default connection
                A:8 = SQL_CLOSE()
                """);

            CompilationResult res = CompileErb(vfs);
            using var engine = CreateEngine(res, vfs);
            engine.ConfigureSaveDirectory(new WritableSaveDirectory(tempSaveDir, RuntimeOptions.Default.ValidExtensions));
            var vars = (VariableStore)engine.Variables!;

            EngineStepStatus status = RunToCompletion(engine, res);
            Assert.Equal(EngineStepStatus.Completed, status);

            Assert.Equal(3L, GetInt(vars, "A", 0));
            Assert.Equal(400L, GetInt(vars, "A", 1));
            Assert.Equal(1L, GetInt(vars, "A", 2));   // Legacy EOF returns 1
            Assert.Equal(0L, GetInt(vars, "A", 3));   // Non-null column -> IS_NULL == 0
            Assert.Equal(1L, GetInt(vars, "A", 4));   // Out-of-range column -> IS_NULL == 1
            Assert.Equal(1L, GetInt(vars, "A", 5));   // SQL NULL column -> IS_NULL == 1
            Assert.Equal(1L, GetInt(vars, "A", 6));   // Empty query on reused reader -> EOF == 1
            Assert.Equal(3L, GetInt(vars, "A", 7));   // Scalar long count
            Assert.Equal(1L, GetInt(vars, "A", 8));   // SQL_CLOSE succeeded

            Assert.Equal("alpha", GetStr(vars, "STR", 0));
            Assert.Equal(string.Empty, GetStr(vars, "STR", 1));
            Assert.Equal("gamma", GetStr(vars, "STR", 2));
            Assert.Equal("1", GetStr(vars, "STR", 3)); // Int column stringified safely

            Assert.True(File.Exists(Path.Combine(tempSaveDir, "session_legacy.db")));
        }
        finally
        {
            TryDeleteDirectory(tempSaveDir);
        }
    }

    [Fact]
    public void ModernDialect_NamedConnect_Parameterized14Args_Scalars_ReaderAndClose_WorksEndToEnd()
    {
        string tempSaveDir = Path.Combine(Path.GetTempPath(), "hypera-test-sql-modern-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempSaveDir);
        try
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("ERB/MAIN.ERB", """
                @MAIN
                #DIM R1
                #DIM R2
                #DIM ROWS
                SQL_CONNECT "MEM_DB"
                SQL_CONNECT "FILE_DB", "Data Source=plugins/app_cache.db"
                SQL_EXECUTE_NONQUERY "FILE_DB", "CREATE TABLE IF NOT EXISTS records (c0 INTEGER PRIMARY KEY, c1 TEXT, c2 INTEGER, c3 INTEGER, c4 INTEGER, c5 INTEGER, c6 TEXT, c7 INTEGER, c8 INTEGER, c9 INTEGER, c10 INTEGER, c11 TEXT, c12 INTEGER, c13 TEXT)"
                SQL_EXECUTE_NONQUERY "FILE_DB", "BEGIN TRANSACTION"

                ; Parameterized insert with 14 parameters (@0..@13 -> 16 total arguments, testing spilled call window)
                SQL_P_EXECUTE_NONQUERY "FILE_DB", "INSERT OR REPLACE INTO records VALUES (@0, @1, @2, @3, @4, @5, @6, @7, @8, @9, @10, @11, @12, @13)", 101, "entry_one", 10, 20, 30, 40, "tagA", 1, 2, 3, 4, "note_one", 99, "tail_one"
                SQL_P_EXECUTE_NONQUERY "FILE_DB", "INSERT OR REPLACE INTO records VALUES (@0, @1, @2, @3, @4, @5, @6, @7, @8, @9, @10, @11, @12, @13)", "102", "entry_two", "11", "21", "31", "41", "tagB", "5", "6", "7", "8", "", "0", "tail_two"
                ; 0-parameter SQL_P_EXECUTE_NONQUERY
                SQL_P_EXECUTE_NONQUERY "FILE_DB", "INSERT OR REPLACE INTO records (c0, c1, c2, c13) VALUES (103, NULL, 77, 'tail_three')"
                SQL_EXECUTE_NONQUERY "FILE_DB", "COMMIT"
                SQL_EXECUTE_NONQUERY "FILE_DB", "VACUUM"

                ; Idempotent reconnect must preserve existing connection and tables
                SQL_CONNECT "FILE_DB", "Data Source=plugins/app_cache.db"

                ; Scalar queries (parameterized and non-parameterized, plus missing row defaults)
                A:0 = SQL_EXECUTE_SCALAR_LONG("FILE_DB", "SELECT COUNT(*) FROM records")
                A:1 = SQL_P_EXECUTE_SCALAR_LONG("FILE_DB", "SELECT c12 FROM records WHERE c0 = @0 AND c1 = @1", TOSTR(101), "entry_one")
                A:2 = SQL_P_EXECUTE_SCALAR_LONG("FILE_DB", "SELECT c12 FROM records WHERE c0 = @0", 9999)
                STR:0 '= SQL_P_EXECUTE_SCALAR_STRING("FILE_DB", "SELECT c13 FROM records WHERE c0 = @0", "102")
                STR:1 '= SQL_P_EXECUTE_SCALAR_STRING("FILE_DB", "SELECT c12 FROM records WHERE c0 = @0", 101)
                STR:2 '= SQL_EXECUTE_SCALAR_STRING("FILE_DB", "SELECT c1 FROM records WHERE c0 = 9999")

                ; Modern reader polarity: 1 = has row, 0 = EOF
                R1 = SQL_EXECUTE_READER("FILE_DB", "SELECT c0, c1, c2 FROM records ORDER BY c0")
                ROWS = 0
                WHILE SQL_READER_READ(R1)
                    ROWS += 1
                    IF SQL_READER_GET_LONG(R1, 0) == 103
                        A:3 = SQL_READER_ISNULL(R1, 1)
                        A:4 = SQL_READER_ISNULL(R1, 2)
                        A:5 = SQL_READER_GET_LONG(R1, 2)
                    ENDIF
                WEND
                A:6 = SQL_READER_CLOSE(R1)
                A:7 = ROWS

                ; Parameterized reader
                R2 = SQL_P_EXECUTE_READER("FILE_DB", "SELECT c1, c13 FROM records WHERE c2 >= @0 ORDER BY c0", 11)
                WHILE SQL_READER_READ(R2)
                    IF A:8 == 0
                        STR:3 '= SQL_READER_GET_STRING(R2, 0)
                        STR:4 '= SQL_READER_GET_STRING(R2, 1)
                    ENDIF
                    A:8 += 1
                WEND
                SQL_READER_CLOSE R2

                A:9 = SQL_DISCONNECT("FILE_DB")
                A:10 = SQL_DISCONNECT("MEM_DB")
                """);

            CompilationResult res = CompileErb(vfs);
            using var engine = CreateEngine(res, vfs);
            engine.ConfigureSaveDirectory(new WritableSaveDirectory(tempSaveDir, RuntimeOptions.Default.ValidExtensions));
            var vars = (VariableStore)engine.Variables!;

            EngineStepStatus status = RunToCompletion(engine, res);
            Assert.Equal(EngineStepStatus.Completed, status);

            Assert.Equal(3L, GetInt(vars, "A", 0));
            Assert.Equal(99L, GetInt(vars, "A", 1));
            Assert.Equal(0L, GetInt(vars, "A", 2));
            Assert.Equal(1L, GetInt(vars, "A", 3));   // Row 103 c1 is NULL
            Assert.Equal(0L, GetInt(vars, "A", 4));   // Row 103 c2 is non-null
            Assert.Equal(77L, GetInt(vars, "A", 5));
            Assert.Equal(1L, GetInt(vars, "A", 6));   // Close returned 1
            Assert.Equal(3L, GetInt(vars, "A", 7));   // 3 rows iterated
            Assert.Equal(2L, GetInt(vars, "A", 8));   // 2 rows with c2 >= 11
            Assert.Equal(1L, GetInt(vars, "A", 9));
            Assert.Equal(1L, GetInt(vars, "A", 10));

            Assert.Equal("tail_two", GetStr(vars, "STR", 0));
            Assert.Equal("99", GetStr(vars, "STR", 1));
            Assert.Equal(string.Empty, GetStr(vars, "STR", 2));
            Assert.Equal("entry_two", GetStr(vars, "STR", 3));
            Assert.Equal("tail_two", GetStr(vars, "STR", 4));

            Assert.True(File.Exists(Path.Combine(tempSaveDir, "plugins", "app_cache.db")));
            Assert.Equal(0, engine.Sqlite!.ConnectionCount);
            Assert.Equal(0, engine.Sqlite.ActiveReaderCount);
        }
        finally
        {
            TryDeleteDirectory(tempSaveDir);
        }
    }

    [Fact]
    public void SqlImportMapXml_ReadsStrictlyViaVfs_PreservesWhitespaceAndBulkUpserts()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("plugins/sample_map.xml", """
            <map>
            <p><k>hello</k><v>world</v></p>
            <p><k>dup_key</k><v>old_val</v></p>
            <p><k>dup_key</k><v>new_val</v></p>
            <p><k> </k><v> </v></p>
            <p><k></k><v>empty_key_val</v></p>
            <p><k>escaped &amp; &lt;tag&gt;</k><v>ok &gt; 0</v></p>
            <p><k>self_closed</k><v/></p>
            </map>
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            SQL_CONNECT "DICT_DB"
            A:0 = SQL_IMPORT_MAP_XML("DICT_DB", "CSV_MAP", "plugins/sample_map.xml")
            A:1 = SQL_EXECUTE_SCALAR_LONG("DICT_DB", "SELECT COUNT(*) FROM CSV_MAP")
            STR:0 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "hello")
            STR:1 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "dup_key")
            STR:2 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", " ")
            STR:3 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "")
            STR:4 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "escaped & <tag>")
            STR:5 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "self_closed")
            """);

        CompilationResult res = CompileErb(vfs);
        using var engine = CreateEngine(res, vfs);
        var vars = (VariableStore)engine.Variables!;

        Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res));
        Assert.Equal(7L, GetInt(vars, "A", 0)); // 7 pairs processed
        Assert.Equal(6L, GetInt(vars, "A", 1)); // 6 unique keys after upsert
        Assert.Equal("world", GetStr(vars, "STR", 0));
        Assert.Equal("new_val", GetStr(vars, "STR", 1));
        Assert.Equal(" ", GetStr(vars, "STR", 2));
        Assert.Equal("empty_key_val", GetStr(vars, "STR", 3));
        Assert.Equal("ok > 0", GetStr(vars, "STR", 4));
        Assert.Equal(string.Empty, GetStr(vars, "STR", 5));
    }

    [Fact]
    public void PreShippedVfsDatabase_SeedsIntoEphemeralStorage_AndRejectsPathTraversal()
    {
        // Build a real SQLite binary blob in a temp file, load bytes into VFS, then remove the temp file.
        byte[] dbBytes;
        string seedFile = Path.Combine(Path.GetTempPath(), "hypera-seed-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            SQLitePCL.Batteries_V2.Init();
            using (var conn = new SqliteConnection($"Data Source={seedFile};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE preloaded (id INTEGER PRIMARY KEY, label TEXT); INSERT INTO preloaded VALUES (42, 'from_vfs');";
                cmd.ExecuteNonQuery();
            }

            dbBytes = File.ReadAllBytes(seedFile);
        }
        finally
        {
            if (File.Exists(seedFile))
            {
                File.Delete(seedFile);
            }
        }

        var baseVfs = new CompilerMemoryVfs();
        baseVfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            SQL_CONNECT "RO_SEED", "Data Source=plugins/preloaded.db"
            STR:0 '= SQL_P_EXECUTE_SCALAR_STRING("RO_SEED", "SELECT label FROM preloaded WHERE id = @0", 42)
            """);
        var vfs = new BinaryAssetOverlayVfs(baseVfs, "plugins/preloaded.db", dbBytes);

        CompilationResult res = CompileErb(baseVfs);
        using (var engine = CreateEngine(res, vfs))
        {
            var vars = (VariableStore)engine.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res));
            Assert.Equal("from_vfs", GetStr(vars, "STR", 0));
        }

        // Verify path traversal & absolute path rejection
        var traversalVfs = new CompilerMemoryVfs();
        traversalVfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            SQL_CONNECT "BAD", "Data Source=../escape.db"
            """);
        CompilationResult badRes = CompileErb(traversalVfs);
        using (var badEngine = CreateEngine(badRes, traversalVfs))
        {
            EngineStepStatus st = RunToCompletion(badEngine, badRes);
            Assert.Equal(EngineStepStatus.Faulted, st);
            Assert.IsType<UnauthorizedAccessException>(badEngine.FaultException);
        }

        // Verify absolute path rejection
        var absVfs = new CompilerMemoryVfs();
        absVfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            SQL_CONNECT "BAD2", "Data Source=/tmp/escape.db"
            """);
        CompilationResult absRes = CompileErb(absVfs);
        using (var absEngine = CreateEngine(absRes, absVfs))
        {
            EngineStepStatus st = RunToCompletion(absEngine, absRes);
            Assert.Equal(EngineStepStatus.Faulted, st);
            Assert.IsType<UnauthorizedAccessException>(absEngine.FaultException);
        }
    }

    [Fact]
    public async Task MultiInstanceIsolation_ConcurrentEnginesWithSameAliasAndDbName_DoNotCollide()
    {
        var vfsIso = new CompilerMemoryVfs();
        vfsIso.AddFile("ERB/MAIN.ERB", """
            @MAIN_A
            CALL WORKER(111, "instance_alpha")

            @MAIN_B
            CALL WORKER(222, "instance_beta")

            @WORKER(VAL_ID, TAG_STR)
            #DIM VAL_ID
            #DIMS TAG_STR
            SQL_CONNECT "SHARED_MEM"
            SQL_EXECUTE_NONQUERY "SHARED_MEM", "CREATE TABLE kv (k TEXT PRIMARY KEY, v TEXT, n INTEGER)"
            SQL_P_EXECUTE_NONQUERY "SHARED_MEM", "INSERT INTO kv VALUES ('only', @0, @1)", TAG_STR, VAL_ID

            SQL_CONNECT "SHARED_FILE", "Data Source=plugins/isolated.db"
            SQL_EXECUTE_NONQUERY "SHARED_FILE", "CREATE TABLE kv (k TEXT PRIMARY KEY, v TEXT, n INTEGER)"
            SQL_P_EXECUTE_NONQUERY "SHARED_FILE", "INSERT INTO kv VALUES ('only', @0, @1)", TAG_STR, VAL_ID

            STR:0 '= SQL_EXECUTE_SCALAR_STRING("SHARED_MEM", "SELECT v FROM kv WHERE k = 'only'")
            A:0 = SQL_EXECUTE_SCALAR_LONG("SHARED_MEM", "SELECT n FROM kv WHERE k = 'only'")
            STR:1 '= SQL_EXECUTE_SCALAR_STRING("SHARED_FILE", "SELECT v FROM kv WHERE k = 'only'")
            A:1 = SQL_EXECUTE_SCALAR_LONG("SHARED_FILE", "SELECT n FROM kv WHERE k = 'only'")
            """);

        CompilationResult isoRes = CompileErb(vfsIso);

        Task<(string MemStr, long MemInt, string FileStr, long FileInt)> RunEntry(string entryName) => Task.Run(() =>
        {
            using var engine = CreateEngine(isoRes, vfsIso);
            var vars = (VariableStore)engine.Variables!;
            engine.PushEntryFrame(isoRes.Module.Functions.First(f => f.Name.Equals(entryName, StringComparison.OrdinalIgnoreCase)));
            EngineStepStatus status = engine.Step(100_000);
            Assert.Equal(EngineStepStatus.Completed, status);
            return (GetStr(vars, "STR", 0), GetInt(vars, "A", 0), GetStr(vars, "STR", 1), GetInt(vars, "A", 1));
        });

        var tA = RunEntry("MAIN_A");
        var tB = RunEntry("MAIN_B");
        var resA = await tA;
        var resB = await tB;

        Assert.Equal(("instance_alpha", 111L, "instance_alpha", 111L), resA);
        Assert.Equal(("instance_beta", 222L, "instance_beta", 222L), resB);
    }

    [Fact]
    public void LazyInitialization_EngineWithoutSqlCalls_KeepsSqliteStoreNull()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @NO_SQL
            A:0 = 12 + 30
            DT_CREATE "PLAIN_DT"
            A:1 = DT_EXIST("PLAIN_DT")

            @WITH_SQL
            SQL_CONNECT "LAZY_DB"
            A:2 = SQL_EXECUTE_SCALAR_LONG("LAZY_DB", "SELECT 7 * 6")
            """);

        CompilationResult res = CompileErb(vfs);
        using var engine = CreateEngine(res, vfs);
        var vars = (VariableStore)engine.Variables!;

        Assert.Null(engine.Sqlite);

        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("NO_SQL", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        Assert.Equal(42L, GetInt(vars, "A", 0));
        Assert.Equal(1L, GetInt(vars, "A", 1));
        Assert.Null(engine.Sqlite); // Zero allocation / zero init when unused!

        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("WITH_SQL", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        Assert.Equal(42L, GetInt(vars, "A", 2));
        Assert.NotNull(engine.Sqlite);
        Assert.Equal(1, engine.Sqlite!.ConnectionCount);
    }

    [Fact]
    public void TimedInputNoFocusFamily_CompilesAndHandlesTimeoutSubmitAndOptionalArgs()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            TINPUT 1000, 9, 0, "std_timeout"
            A:0 = RESULT
            TINPUTNF 20000, 2, 0, "nf_int_timeout"
            A:1 = RESULT
            TINPUTSNF 2000, "UPDATE", 0, "", 1
            STR:0 '= RESULTS
            TONEINPUTNF 1500, 7, 1, "nf_one_int"
            A:2 = RESULT
            TONEINPUTSNF 3000, "Z", 0, "nf_one_str", 1, 0
            STR:1 '= RESULTS
            """);

        CompilationResult res = CompileErb(vfs);

        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TINPUTNF);
        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TINPUTSNF);
        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TONEINPUTNF);
        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TONEINPUTSNF);

        using var engine = CreateEngine(res, vfs);
        var vars = (VariableStore)engine.Variables!;
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));

        // 1. Standard TINPUT -> NoFocus == false, submit user value 42
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req0 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.IntValue, req0.Kind);
        Assert.False(req0.NoFocus);
        engine.SubmitInput(new InputResponse(req0.GenerationId, IntValue: 42));

        // 2. TINPUTNF -> NoFocus == true, trigger timeout -> default 2
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req1 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.IntValue, req1.Kind);
        Assert.True(req1.NoFocus);
        Assert.Equal(20000L, req1.TimeoutMilliseconds);
        Assert.Equal("nf_int_timeout", req1.TimeoutMessage);
        Assert.False(req1.DisplayTime);
        engine.SubmitInput(new InputResponse(req1.GenerationId, IsTimeout: true));

        // 3. TINPUTSNF (5 args) -> NoFocus == true, trigger timeout -> default "UPDATE"
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req2 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.StringValue, req2.Kind);
        Assert.True(req2.NoFocus);
        Assert.Equal(2000L, req2.TimeoutMilliseconds);
        engine.SubmitInput(new InputResponse(req2.GenerationId, IsTimeout: true));

        // 4. TONEINPUTNF -> NoFocus == true, DisplayTime == true, submit user value 5
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req3 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.OneInt, req3.Kind);
        Assert.True(req3.NoFocus);
        Assert.True(req3.DisplayTime);
        engine.SubmitInput(new InputResponse(req3.GenerationId, IntValue: 5));

        // 5. TONEINPUTSNF (6 args) -> NoFocus == true, submit user string "K"
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req4 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.OneString, req4.Kind);
        Assert.True(req4.NoFocus);
        Assert.Equal(3000L, req4.TimeoutMilliseconds);
        Assert.Equal("nf_one_str", req4.TimeoutMessage);
        engine.SubmitInput(new InputResponse(req4.GenerationId, StringValue: "K"));

        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        Assert.Equal(42L, GetInt(vars, "A", 0));
        Assert.Equal(2L, GetInt(vars, "A", 1));
        Assert.Equal("UPDATE", GetStr(vars, "STR", 0));
        Assert.Equal(5L, GetInt(vars, "A", 2));
        Assert.Equal("K", GetStr(vars, "STR", 1));
    }

    private static CompilationResult CompileErb(CompilerMemoryVfs vfs)
    {
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        var ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);
        return CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            ext,
            throwOnError: true);
    }

    private static EmueraEngine CreateEngine(CompilationResult res, IVirtualFileSystem vfs)
    {
        var engine = new EmueraEngine(res.Module, vfs, RuntimeOptions.Default);
        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);
        new RuntimeDynamicCompiler(res.Module, res.Symbols).AttachTo(engine);
        return engine;
    }

    private static EngineStepStatus RunToCompletion(EmueraEngine engine, CompilationResult res, string entryName = "MAIN")
    {
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals(entryName, StringComparison.OrdinalIgnoreCase)));
        return engine.Step(200_000);
    }

    private static long GetInt(VariableStore vars, string name, int index) =>
        vars.TryResolveSlot(name, out int slot)
            ? vars.GetInt(slot, [index])
            : throw new KeyNotFoundException($"Slot '{name}' not found.");

    private static string GetStr(VariableStore vars, string name, int index) =>
        vars.TryResolveSlot(name, out int slot)
            ? vars.GetStr(slot, [index])
            : throw new KeyNotFoundException($"Slot '{name}' not found.");

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class BinaryAssetOverlayVfs : IVirtualFileSystem
    {
        private readonly IVirtualFileSystem _inner;
        private readonly string _assetPath;
        private readonly byte[] _assetBytes;

        public BinaryAssetOverlayVfs(IVirtualFileSystem inner, string assetPath, byte[] assetBytes)
        {
            _inner = inner;
            _assetPath = VfsPathNormalizer.Normalize(assetPath);
            _assetBytes = assetBytes;
        }

        public string RootDescription => _inner.RootDescription;

        public bool FileExists(string virtualPath) =>
            VfsPathNormalizer.EqualsIgnoreCase(virtualPath, _assetPath) || _inner.FileExists(virtualPath);

        public bool DirectoryExists(string virtualPath) => _inner.DirectoryExists(virtualPath);

        public Stream OpenRead(string virtualPath) =>
            VfsPathNormalizer.EqualsIgnoreCase(virtualPath, _assetPath)
                ? new MemoryStream(_assetBytes, writable: false)
                : _inner.OpenRead(virtualPath);

        public byte[] ReadAllBytes(string virtualPath) =>
            VfsPathNormalizer.EqualsIgnoreCase(virtualPath, _assetPath)
                ? _assetBytes.ToArray()
                : _inner.ReadAllBytes(virtualPath);

        public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null) =>
            _inner.ReadAllText(virtualPath, overrideEncoding);

        public IEnumerable<string> EnumerateFiles(string directoryVirtualPath = "", string searchPattern = "*", bool recursive = true) =>
            _inner.EnumerateFiles(directoryVirtualPath, searchPattern, recursive);

        public void Dispose() => _inner.Dispose();
    }
}
