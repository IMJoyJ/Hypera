using System.Globalization;
using System.Text;
using System.Xml;
using Hypera.VirtualFs;
using Microsoft.Data.Sqlite;

namespace Hypera.Runtime;

/// <summary>
/// Instance-isolated, lazily initialized SQLite runtime store for EE <c>SQL_*</c> extension methods.
/// Zero native SQLite initialization or memory allocation occurs until a script invokes a <c>SQL_*</c> method.
/// Supports both the legacy default-connection dialect (<c>SQL_CONNECTION_OPEN</c>, caller-managed reader IDs
/// where <c>SQL_READER_READ</c> returns <c>0</c> for has-row / <c>1</c> for EOF) and the modern named-connection
/// dialect (<c>SQL_CONNECT</c>, parameterized <c>SQL_P_EXECUTE_*</c>, engine-allocated reader IDs where
/// <c>SQL_READER_READ</c> returns <c>1</c> for has-row / <c>0</c> for EOF).
/// </summary>
public sealed class SqliteStore : IDisposable
{
    private const string DefaultConnectionAlias = "";
    private const string InMemoryKey = ":memory:";

    private static readonly Lock s_nativeInitLock = new();
    private static volatile bool s_nativeInitialized;

    private readonly EmueraEngine _engine;
    private readonly Dictionary<string, ManagedConnection> _connections;
    private readonly Dictionary<long, ManagedReader> _readers = new();
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    private long _nextReaderId = 1;
    private string? _ephemeralTempDir;
    private bool _disposed;

    internal SqliteStore(EmueraEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        EnsureNativeInitialized();
        _engine = engine;
        StringComparer comparer = engine.Module.CompilerOptions.IgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        _connections = new Dictionary<string, ManagedConnection>(comparer);
    }

    /// <summary>Number of currently open SQLite connections owned by this engine instance.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>Number of currently active SQLite data readers owned by this engine instance.</summary>
    public int ActiveReaderCount => _readers.Count;

    private static void EnsureNativeInitialized()
    {
        if (s_nativeInitialized)
        {
            return;
        }

        lock (s_nativeInitLock)
        {
            if (!s_nativeInitialized)
            {
                SQLitePCL.Batteries_V2.Init();
                s_nativeInitialized = true;
            }
        }
    }

    /// <summary>
    /// Legacy dialect <c>SQL_CONNECTION_OPEN(dbName)</c>: opens the single default connection mapped to
    /// <c>&lt;saveDir&gt;/&lt;dbName&gt;.db</c> (or <c>:memory:</c> when no writable save directory is configured).
    /// </summary>
    public long OpenDefaultConnection(string dbName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string trimmed = (dbName ?? string.Empty).Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, InMemoryKey, StringComparison.OrdinalIgnoreCase))
        {
            OpenOrReuseConnection(DefaultConnectionAlias, InMemoryKey, SqliteOpenMode.Memory, isInMemory: true);
            return 1L;
        }

        string relativePath = EnsureDbExtension(trimmed);
        string normalizedRel = ValidateConfinedRelativePath(relativePath);

        if (_engine.SaveDirectory is null)
        {
            // No physical writable save directory configured: seed pre-shipped VFS asset into an isolated
            // temp file if present; otherwise run in-memory so zero disk state leaks across instances.
            if (_engine.FileSystem.FileExists(normalizedRel) ||
                (_engine.WritableStorage is { } ws && ws.FileExists(normalizedRel)))
            {
                string ephemeralPath = ResolvePhysicalPath(normalizedRel);
                OpenOrReuseConnection(DefaultConnectionAlias, ephemeralPath, SqliteOpenMode.ReadWriteCreate, isInMemory: false);
                return 1L;
            }

            OpenOrReuseConnection(DefaultConnectionAlias, InMemoryKey, SqliteOpenMode.Memory, isInMemory: true);
            return 1L;
        }

        string fullPath = ResolvePhysicalPath(normalizedRel);
        OpenOrReuseConnection(DefaultConnectionAlias, fullPath, SqliteOpenMode.ReadWriteCreate, isInMemory: false);
        return 1L;
    }

    /// <summary>
    /// Modern dialect <c>SQL_CONNECT(dbName [, connectionString])</c>: opens or reuses a named SQLite connection.
    /// Omitted or <c>:memory:</c> connection string creates an engine-private in-memory database.
    /// Relative file paths are strictly confined to the save sandbox (or instance-private temp storage)
    /// and automatically seeded from <see cref="IVirtualFileSystem"/> if pre-shipped in game assets.
    /// </summary>
    public long Connect(string dbName, string? connectionString)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string alias = dbName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            OpenOrReuseConnection(alias, InMemoryKey, SqliteOpenMode.Memory, isInMemory: true);
            return 1L;
        }

        ParseConnectionString(connectionString, out string dataSource, out SqliteOpenMode openMode);
        if (dataSource.Length == 0 ||
            string.Equals(dataSource, InMemoryKey, StringComparison.OrdinalIgnoreCase) ||
            openMode == SqliteOpenMode.Memory)
        {
            OpenOrReuseConnection(alias, InMemoryKey, SqliteOpenMode.Memory, isInMemory: true);
            return 1L;
        }

        string normalizedRel = ValidateConfinedRelativePath(dataSource);
        string fullPath = ResolvePhysicalPath(normalizedRel);
        OpenOrReuseConnection(alias, fullPath, openMode, isInMemory: false);
        return 1L;
    }

    /// <summary>
    /// Closes a named connection (or the default connection when <paramref name="dbName"/> is null/empty)
    /// along with all readers associated with that connection.
    /// </summary>
    public long CloseConnection(string? dbName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string alias = dbName ?? DefaultConnectionAlias;
        if (!_connections.Remove(alias, out ManagedConnection? managed))
        {
            return 0L;
        }

        CloseReadersForConnection(managed.Alias);
        managed.Connection.Dispose();
        return 1L;
    }

    /// <summary>Executes a non-query SQL statement on the default connection (<c>SQL_EXECUTE_NONQUERY sql</c>).</summary>
    public long ExecuteNonQueryDefault(string sql) =>
        ExecuteNonQuery(DefaultConnectionAlias, sql, ReadOnlySpan<object?>.Empty);

    /// <summary>Executes a non-query SQL statement with optional positional parameters <c>@0, @1, ...</c>.</summary>
    public long ExecuteNonQuery(string dbName, string sql, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SqliteConnection conn = RequireConnection(dbName);

        using SqliteCommand cmd = CreateCommand(conn, sql, parameters);
        int affected = cmd.ExecuteNonQuery();
        return affected < 0 ? 0L : affected;
    }

    /// <summary>Executes a scalar SQL query returning an integer on the default connection.</summary>
    public long ExecuteScalarLongDefault(string sql) =>
        ExecuteScalarLong(DefaultConnectionAlias, sql, ReadOnlySpan<object?>.Empty);

    /// <summary>Executes a scalar SQL query returning an integer (<c>0</c> if null or empty).</summary>
    public long ExecuteScalarLong(string dbName, string sql, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SqliteConnection conn = RequireConnection(dbName);

        using SqliteCommand cmd = CreateCommand(conn, sql, parameters);
        object? value = cmd.ExecuteScalar();
        return ConvertToInt64(value);
    }

    /// <summary>Executes a scalar SQL query returning a string on the default connection.</summary>
    public string ExecuteScalarStringDefault(string sql) =>
        ExecuteScalarString(DefaultConnectionAlias, sql, ReadOnlySpan<object?>.Empty);

    /// <summary>Executes a scalar SQL query returning a string (<c>""</c> if null or empty).</summary>
    public string ExecuteScalarString(string dbName, string sql, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SqliteConnection conn = RequireConnection(dbName);

        using SqliteCommand cmd = CreateCommand(conn, sql, parameters);
        object? value = cmd.ExecuteScalar();
        return ConvertToString(value);
    }

    /// <summary>
    /// Legacy dialect <c>SQL_EXECUTE_READER(readerId, sql)</c>: executes a query on the default connection,
    /// replacing any previous reader stored under <paramref name="readerId"/>. Readers opened through this
    /// overload use legacy return polarity in <see cref="ReaderRead"/> (<c>0</c> = has row, <c>1</c> = EOF).
    /// </summary>
    public long ExecuteReaderLegacy(long readerId, string sql)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SqliteConnection conn = RequireConnection(DefaultConnectionAlias);

        if (_readers.Remove(readerId, out ManagedReader? existing))
        {
            existing.Dispose();
        }

        SqliteCommand cmd = CreateCommand(conn, sql, ReadOnlySpan<object?>.Empty);
        try
        {
            SqliteDataReader reader = cmd.ExecuteReader();
            _readers[readerId] = new ManagedReader(DefaultConnectionAlias, cmd, reader, legacyZeroMeansHasRow: true);
            return 0L;
        }
        catch
        {
            cmd.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Modern dialect <c>SQL_EXECUTE_READER(dbName, sql)</c> / <c>SQL_P_EXECUTE_READER(dbName, sql, params...)</c>:
    /// allocates and returns a positive reader handle whose <see cref="ReaderRead"/> returns <c>1</c> for has-row
    /// and <c>0</c> for EOF.
    /// </summary>
    public long ExecuteReader(string dbName, string sql, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedConnection managed = RequireManagedConnection(dbName);

        SqliteCommand cmd = CreateCommand(managed.Connection, sql, parameters);
        try
        {
            SqliteDataReader reader = cmd.ExecuteReader();
            while (_readers.ContainsKey(_nextReaderId))
            {
                _nextReaderId++;
            }

            long id = _nextReaderId++;
            _readers[id] = new ManagedReader(managed.Alias, cmd, reader, legacyZeroMeansHasRow: false);
            return id;
        }
        catch
        {
            cmd.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Advances the specified reader by one row.
    /// Legacy readers return <c>0</c> on row available and <c>1</c> on EOF;
    /// modern named-connection readers return <c>1</c> on row available and <c>0</c> on EOF.
    /// </summary>
    public long ReaderRead(long readerId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr))
        {
            return 0L;
        }

        if (mr.IsEof)
        {
            return mr.LegacyZeroMeansHasRow ? 1L : 0L;
        }

        bool hasRow = mr.Reader.Read();
        mr.HasCurrentRow = hasRow;
        if (!hasRow)
        {
            mr.IsEof = true;
        }

        return mr.LegacyZeroMeansHasRow
            ? (hasRow ? 0L : 1L)
            : (hasRow ? 1L : 0L);
    }

    /// <summary>Reads an integer column from the reader's current row (<c>0</c> if null, EOF, or out of range).</summary>
    public long ReaderGetLong(long readerId, long columnIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr) || !mr.HasCurrentRow)
        {
            return 0L;
        }

        if (columnIndex < 0 || columnIndex >= mr.Reader.FieldCount)
        {
            return 0L;
        }

        int ordinal = (int)columnIndex;
        if (mr.Reader.IsDBNull(ordinal))
        {
            return 0L;
        }

        return ConvertToInt64(mr.Reader.GetValue(ordinal));
    }

    /// <summary>Reads a string column from the reader's current row (<c>""</c> if null, EOF, or out of range).</summary>
    public string ReaderGetString(long readerId, long columnIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr) || !mr.HasCurrentRow)
        {
            return string.Empty;
        }

        if (columnIndex < 0 || columnIndex >= mr.Reader.FieldCount)
        {
            return string.Empty;
        }

        int ordinal = (int)columnIndex;
        if (mr.Reader.IsDBNull(ordinal))
        {
            return string.Empty;
        }

        return ConvertToString(mr.Reader.GetValue(ordinal));
    }

    /// <summary>
    /// Returns <c>1</c> if the column is NULL, out of range, or the reader has no active row; otherwise <c>0</c>.
    /// </summary>
    public long ReaderIsNull(long readerId, long columnIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr) || !mr.HasCurrentRow)
        {
            return 1L;
        }

        if (columnIndex < 0 || columnIndex >= mr.Reader.FieldCount)
        {
            return 1L;
        }

        return mr.Reader.IsDBNull((int)columnIndex) ? 1L : 0L;
    }

    /// <summary>Closes and disposes the specified reader handle.</summary>
    public long ReaderClose(long readerId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_readers.Remove(readerId, out ManagedReader? mr))
        {
            mr.Dispose();
            return 1L;
        }

        return 0L;
    }

    /// <summary>
    /// <c>SQL_IMPORT_MAP_XML(dbName, tableName, xmlPath)</c>: streams <c>&lt;map&gt;&lt;p&gt;&lt;k&gt;...&lt;/k&gt;&lt;v&gt;...&lt;/v&gt;&lt;/p&gt;&lt;/map&gt;</c>
    /// from <see cref="IVirtualFileSystem"/> (never direct un-sandboxed host disk I/O), creates
    /// <c>(k TEXT PRIMARY KEY, v TEXT)</c>, and bulk-upserts all pairs in a single SQLite transaction.
    /// </summary>
    public long ImportMapXml(string dbName, string tableName, string xmlPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(tableName) || tableName.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("SQL table name cannot be empty or contain null characters.", nameof(tableName));
        }

        SqliteConnection conn = RequireConnection(dbName);
        string normalizedXmlPath = ValidateConfinedRelativePath(xmlPath);

        using Stream xmlStream = OpenXmlStreamFromVfs(normalizedXmlPath, xmlPath);
        string quotedTable = "\"" + tableName.Trim().Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

        using SqliteTransaction tx = conn.BeginTransaction();
        using (var createCmd = conn.CreateCommand())
        {
            createCmd.Transaction = tx;
            createCmd.CommandText = $"CREATE TABLE IF NOT EXISTS {quotedTable} (k TEXT PRIMARY KEY, v TEXT)";
            createCmd.ExecuteNonQuery();
        }

        long imported = 0;
        using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = $"INSERT OR REPLACE INTO {quotedTable} (k, v) VALUES (@k, @v)";
            SqliteParameter pKey = insertCmd.Parameters.Add("@k", SqliteType.Text);
            SqliteParameter pVal = insertCmd.Parameters.Add("@v", SqliteType.Text);
            insertCmd.Prepare();

            var xmlSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = false,
            };

            using var xmlReader = XmlReader.Create(xmlStream, xmlSettings);
            while (xmlReader.Read())
            {
                if (xmlReader.NodeType != XmlNodeType.Element ||
                    xmlReader.IsEmptyElement ||
                    !xmlReader.Name.Equals("p", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int pairDepth = xmlReader.Depth;
                string key = string.Empty;
                string val = string.Empty;
                bool hasKey = false;

                bool hasMore = xmlReader.Read();
                while (hasMore && !(xmlReader.NodeType == XmlNodeType.EndElement && xmlReader.Depth == pairDepth))
                {
                    if (xmlReader.NodeType == XmlNodeType.Element && xmlReader.Depth == pairDepth + 1)
                    {
                        if (xmlReader.Name.Equals("k", StringComparison.OrdinalIgnoreCase))
                        {
                            key = xmlReader.ReadElementContentAsString();
                            hasKey = true;
                            continue;
                        }

                        if (xmlReader.Name.Equals("v", StringComparison.OrdinalIgnoreCase))
                        {
                            val = xmlReader.ReadElementContentAsString();
                            continue;
                        }
                    }

                    hasMore = xmlReader.Read();
                }

                if (hasKey)
                {
                    pKey.Value = key;
                    pVal.Value = val;
                    insertCmd.ExecuteNonQuery();
                    imported++;
                }
            }
        }

        tx.Commit();
        return imported;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (ManagedReader mr in _readers.Values)
        {
            mr.Dispose();
        }

        _readers.Clear();

        foreach (ManagedConnection mc in _connections.Values)
        {
            mc.Connection.Dispose();
        }

        _connections.Clear();

        if (_ephemeralTempDir is not null)
        {
            try
            {
                if (Directory.Exists(_ephemeralTempDir))
                {
                    Directory.Delete(_ephemeralTempDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of instance-private temp files.
            }

            _ephemeralTempDir = null;
        }
    }

    private void OpenOrReuseConnection(string alias, string resolvedDataSource, SqliteOpenMode mode, bool isInMemory)
    {
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (_connections.TryGetValue(alias, out ManagedConnection? existing))
        {
            bool sameTarget = existing.IsInMemory && isInMemory
                || (!existing.IsInMemory && !isInMemory && string.Equals(existing.TargetKey, resolvedDataSource, pathComparison));
            if (sameTarget && existing.Connection.State == System.Data.ConnectionState.Open)
            {
                return;
            }

            CloseReadersForConnection(existing.Alias);
            existing.Connection.Dispose();
            _connections.Remove(alias);
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = resolvedDataSource,
            Mode = mode,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        };

        var conn = new SqliteConnection(csb.ToString());
        try
        {
            conn.Open();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                pragma.ExecuteNonQuery();
            }

            _connections[alias] = new ManagedConnection(alias, conn, resolvedDataSource, isInMemory);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private ManagedConnection RequireManagedConnection(string dbName)
    {
        string alias = dbName ?? DefaultConnectionAlias;
        if (_connections.TryGetValue(alias, out ManagedConnection? managed))
        {
            return managed;
        }

        string label = alias.Length == 0 ? "<default>" : alias;
        throw new InvalidOperationException($"SQLite connection '{label}' is not open.");
    }

    private SqliteConnection RequireConnection(string dbName) => RequireManagedConnection(dbName).Connection;

    private void CloseReadersForConnection(string alias)
    {
        StringComparer comparer = _engine.Module.CompilerOptions.IgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        List<long>? toClose = null;
        foreach (KeyValuePair<long, ManagedReader> kv in _readers)
        {
            if (comparer.Equals(kv.Value.ConnectionAlias, alias))
            {
                (toClose ??= []).Add(kv.Key);
            }
        }

        if (toClose is not null)
        {
            foreach (long id in toClose)
            {
                if (_readers.Remove(id, out ManagedReader? mr))
                {
                    mr.Dispose();
                }
            }
        }
    }

    private Stream OpenXmlStreamFromVfs(string normalizedPath, string rawPath)
    {
        if (_engine.FileSystem.FileExists(normalizedPath))
        {
            return _engine.FileSystem.OpenRead(normalizedPath);
        }

        if (_engine.WritableStorage is { } ws && ws.FileExists(normalizedPath))
        {
            return new MemoryStream(ws.ReadAllBytes(normalizedPath), writable: false);
        }

        throw new FileNotFoundException($"XML map file not found in virtual file system: '{rawPath}'.", rawPath);
    }

    private string ResolvePhysicalPath(string normalizedRelPath)
    {
        if (_engine.SaveDirectory is WritableSaveDirectory saveDir)
        {
            string confined = saveDir.ResolveConfinedPath(normalizedRelPath);
            string? dir = Path.GetDirectoryName(confined);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (!File.Exists(confined))
            {
                SeedFromVfsIfPresent(normalizedRelPath, confined);
            }

            return confined;
        }

        _ephemeralTempDir ??= Path.Combine(Path.GetTempPath(), "hypera-sqlite", _instanceId);
        string fullRoot = Path.GetFullPath(_ephemeralTempDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(fullRoot, normalizedRelPath.Replace('/', Path.DirectorySeparatorChar)));

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, pathComparison))
        {
            throw new UnauthorizedAccessException($"SQLite path '{normalizedRelPath}' escapes the instance storage root.");
        }

        string? parent = Path.GetDirectoryName(combined);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (!File.Exists(combined))
        {
            if (_engine.WritableStorage is { } ws && ws.FileExists(normalizedRelPath))
            {
                File.WriteAllBytes(combined, ws.ReadAllBytes(normalizedRelPath));
            }
            else
            {
                SeedFromVfsIfPresent(normalizedRelPath, combined);
            }
        }

        return combined;
    }

    private void SeedFromVfsIfPresent(string normalizedRelPath, string targetFilePath)
    {
        if (!_engine.FileSystem.FileExists(normalizedRelPath))
        {
            return;
        }

        using Stream src = _engine.FileSystem.OpenRead(normalizedRelPath);
        using var dst = new FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    private static string EnsureDbExtension(string rawName)
    {
        if (rawName.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
            rawName.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
            rawName.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase))
        {
            return rawName;
        }

        return rawName + ".db";
    }

    private static string ValidateConfinedRelativePath(string rawPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPath);
        string trimmed = rawPath.Trim();

        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') || Path.IsPathRooted(trimmed) ||
            (trimmed.Length >= 2 && trimmed[1] == ':'))
        {
            throw new UnauthorizedAccessException($"Absolute paths are forbidden in sandboxed SQLite storage: '{rawPath}'.");
        }

        // Reject any explicit '..' traversal segment before normalization so subtle escapes never slip through.
        string[] rawSegments = trimmed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in rawSegments)
        {
            if (seg == "..")
            {
                throw new UnauthorizedAccessException($"Path traversal is forbidden in sandboxed SQLite storage: '{rawPath}'.");
            }
        }

        string normalized = VfsPathNormalizer.Normalize(trimmed);
        if (normalized.Length == 0)
        {
            throw new ArgumentException($"Invalid relative SQLite path: '{rawPath}'.", nameof(rawPath));
        }

        return normalized;
    }

    private static void ParseConnectionString(string connectionString, out string dataSource, out SqliteOpenMode mode)
    {
        dataSource = string.Empty;
        mode = SqliteOpenMode.ReadWriteCreate;

        string trimmed = connectionString.Trim();
        if (!trimmed.Contains('=', StringComparison.Ordinal))
        {
            dataSource = Unquote(trimmed);
            return;
        }

        string[] parts = trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string key = part[..eq].Trim();
            string val = Unquote(part[(eq + 1)..].Trim());

            if (key.Equals("Data Source", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("DataSource", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Filename", StringComparison.OrdinalIgnoreCase))
            {
                dataSource = val;
            }
            else if (key.Equals("Mode", StringComparison.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<SqliteOpenMode>(val, ignoreCase: true, out SqliteOpenMode parsedMode))
                {
                    mode = parsedMode;
                }
            }
            else if (key.Equals("Read Only", StringComparison.OrdinalIgnoreCase) &&
                     (val.Equals("True", StringComparison.OrdinalIgnoreCase) || val == "1"))
            {
                mode = SqliteOpenMode.ReadOnly;
            }
        }
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }

    private static SqliteCommand CreateCommand(SqliteConnection conn, string sql, ReadOnlySpan<object?> parameters)
    {
        SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql ?? string.Empty;
        for (int i = 0; i < parameters.Length; i++)
        {
            cmd.Parameters.AddWithValue($"@{i}", parameters[i] ?? DBNull.Value);
        }

        return cmd;
    }

    private static long ConvertToInt64(object? value) => value switch
    {
        null or DBNull => 0L,
        long l => l,
        int i => i,
        short s => s,
        sbyte sb => sb,
        byte b => b,
        uint ui => ui,
        ushort us => us,
        ulong ul => unchecked((long)ul),
        bool flag => flag ? 1L : 0L,
        double d => (long)d,
        float f => (long)f,
        decimal dec => (long)dec,
        string str => TryParseLong(str),
        _ => TryParseLong(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty),
    };

    private static long TryParseLong(string text)
    {
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
        {
            return l;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            return (long)d;
        }

        return 0L;
    }

    private static string ConvertToString(object? value) => value switch
    {
        null or DBNull => string.Empty,
        string s => s,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private sealed record ManagedConnection(
        string Alias,
        SqliteConnection Connection,
        string TargetKey,
        bool IsInMemory);

    private sealed class ManagedReader : IDisposable
    {
        public ManagedReader(string connectionAlias, SqliteCommand command, SqliteDataReader reader, bool legacyZeroMeansHasRow)
        {
            ConnectionAlias = connectionAlias;
            Command = command;
            Reader = reader;
            LegacyZeroMeansHasRow = legacyZeroMeansHasRow;
        }

        public string ConnectionAlias { get; }
        public SqliteCommand Command { get; }
        public SqliteDataReader Reader { get; }
        public bool LegacyZeroMeansHasRow { get; }
        public bool HasCurrentRow { get; set; }
        public bool IsEof { get; set; }

        public void Dispose()
        {
            Reader.Dispose();
            Command.Dispose();
        }
    }
}
