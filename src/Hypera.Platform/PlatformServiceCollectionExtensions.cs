using Hypera.Input.Osk;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Hypera.Platform;

/// <summary>
/// Runtime storage and host-mode configuration for <c>Hypera.Platform</c>.
/// </summary>
public sealed class PlatformHostOptions
{
    public const string LocalAdminDefaultUsername = "local-admin";

    public PlatformHostMode HostMode { get; set; } = PlatformHostMode.MultiUserServer;

    public string DataRootDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "data");

    /// <summary>
    /// Optional explicit SQLite connection string override (e.g. in-memory SQLite in automated tests).
    /// When null or whitespace, defaults to <c>{DataRootDirectory}/hypera.db</c> with foreign keys enabled.
    /// </summary>
    public string? SqliteConnectionStringOverride { get; set; }

    /// <summary>
    /// When false (default in <see cref="PlatformHostMode.MultiUserServer"/>), blocks <c>CALLSHARP</c> plugin execution.
    /// When true on server, allows <c>CALLSHARP</c> only if every binary in the submission is <see cref="BinaryReputationStatus.Trusted"/>.
    /// In <see cref="PlatformHostMode.SingleUserLocalAdmin"/>, plugins are always permitted.
    /// </summary>
    public bool AllowTrustedSharpPluginsOnServer { get; set; }

    /// <summary>
    /// Per-turn wall-clock timeout guard protecting the runtime host against pathological slow/infinite loops.
    /// </summary>
    public TimeSpan StepWallClockTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum number of <c>INPUT*</c> undo checkpoints retained per active session (default: 1; 0 disables undo).
    /// </summary>
    public int MaxUndoSteps { get; set; } = 1;

    /// <summary>
    /// When true (default), runtime faults or turn timeouts automatically roll back to the latest <c>INPUT*</c>
    /// checkpoint while preserving the diagnostic message for user display.
    /// </summary>
    public bool AutoRollbackOnError { get; set; } = true;

    /// <summary>
    /// Maximum pure-CPU bytecode decode parallelism (<c>0</c> = auto bounded by CPU,
    /// <c>1</c> = strictly single-threaded for high-concurrency multi-user Web servers;
    /// negative values are clamped to <c>1</c>).
    /// </summary>
    public int MaxDecodeParallelism { get; set; } = 0;

    /// <summary>
    /// Optional soft cap override for a single <c>.hep</c> entry's uncompressed byte size
    /// (<see langword="null"/> uses the core default of 256 MiB).
    /// </summary>
    public long? MaxHepSingleEntryUncompressedBytes { get; set; }

    /// <summary>
    /// Optional soft cap override for deserialized <c>.heb</c> instruction count
    /// (<see langword="null"/> uses the core default of 20,000,000).
    /// </summary>
    public int? MaxBytecodeInstructionCount { get; set; }

    /// <summary>
    /// Optional soft cap override for deserialized <c>.heb</c> static variable slot count
    /// (<see langword="null"/> uses the core default of 500,000).
    /// </summary>
    public int? MaxBytecodeStaticVariableCount { get; set; }

    /// <summary>
    /// When <see langword="false"/> (default, fail-safe deny), exceeding a configurable soft resource cap
    /// fails closed on multi-user servers and requires interactive confirmation in
    /// <see cref="PlatformHostMode.SingleUserLocalAdmin"/> mode. Never bypasses hard structural/CLR ceilings.
    /// </summary>
    public bool AllowSoftLimitOverride { get; set; } = false;

    public string GetResolvedDataRoot() => Path.GetFullPath(DataRootDirectory);

    public string GetDatabaseFilePath() => Path.Combine(GetResolvedDataRoot(), "hypera.db");

    public string GetApprovedResourceLimitsFilePath() => Path.Combine(GetResolvedDataRoot(), "approved-resource-limits.json");

    public string GetPackagesDirectory() => Path.Combine(GetResolvedDataRoot(), "packages");

    public string GetSourcesDirectory() => Path.Combine(GetResolvedDataRoot(), "sources");

    public string GetLocalesDirectory() => Path.Combine(GetResolvedDataRoot(), "locales");

    public string GetImeDirectory() => Path.Combine(GetResolvedDataRoot(), "ime");

    public string GetUserAppSaveDirectory(Guid userId, Guid appId) =>
        Path.Combine(GetResolvedDataRoot(), "saves", userId.ToString("N"), appId.ToString("N"));

    public string BuildSqliteConnectionString()
    {
        if (!string.IsNullOrWhiteSpace(SqliteConnectionStringOverride))
        {
            return SqliteConnectionStringOverride;
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = GetDatabaseFilePath(),
            ForeignKeys = true,
            Mode = SqliteOpenMode.ReadWriteCreate,
        };
        return builder.ToString();
    }
}

public static class PlatformServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="PlatformHostOptions"/>, <see cref="IDbContextFactory{TContext}"/>, and scoped
    /// <see cref="HyperaDbContext"/> backed by SQLite.
    /// </summary>
    public static IServiceCollection AddHyperaPlatformCore(
        this IServiceCollection services,
        Action<PlatformHostOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddHyperaPlatformCore((_, opts) => configure?.Invoke(opts));
    }

    /// <summary>
    /// Registers <see cref="PlatformHostOptions"/> resolved lazily from <see cref="IServiceProvider"/>
    /// (allowing <c>WebApplicationFactory</c> configuration overrides to take effect cleanly).
    /// </summary>
    public static IServiceCollection AddHyperaPlatformCore(
        this IServiceCollection services,
        Action<IServiceProvider, PlatformHostOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddSingleton(sp =>
        {
            var options = new PlatformHostOptions();
            configure(sp, options);
            return options;
        });

        services.AddDbContextFactory<HyperaDbContext>((sp, db) =>
        {
            PlatformHostOptions options = sp.GetRequiredService<PlatformHostOptions>();
            if (string.IsNullOrWhiteSpace(options.SqliteConnectionStringOverride))
            {
                Directory.CreateDirectory(options.GetResolvedDataRoot());
            }

            db.UseSqlite(options.BuildSqliteConnectionString());
        });

        services.AddScoped<HyperaDbContext>(sp =>
            sp.GetRequiredService<IDbContextFactory<HyperaDbContext>>().CreateDbContext());

        services.TryAddSingleton<ApprovedResourceLimitStore>();
        services.TryAddSingleton<ISoftLimitApprovalStore>(sp => sp.GetRequiredService<ApprovedResourceLimitStore>());

        services.TryAddSingleton<AuthService>();
        services.TryAddSingleton<IAuthService>(sp => sp.GetRequiredService<AuthService>());

        services.TryAddSingleton<BinaryReputationService>();
        services.TryAddSingleton<IBinaryReputationService>(sp => sp.GetRequiredService<BinaryReputationService>());

        services.TryAddSingleton<PackagePipelineService>();
        services.TryAddSingleton<IPackagePipelineService>(sp => sp.GetRequiredService<PackagePipelineService>());

        services.TryAddSingleton<AppCatalogService>();
        services.TryAddSingleton<IAppCatalogService>(sp => sp.GetRequiredService<AppCatalogService>());

        services.TryAddSingleton<VersionResolutionService>();
        services.TryAddSingleton<IVersionResolutionService>(sp => sp.GetRequiredService<VersionResolutionService>());

        services.TryAddSingleton<UserSaveService>();
        services.TryAddSingleton<IUserSaveService>(sp => sp.GetRequiredService<UserSaveService>());

        services.TryAddSingleton<RuntimeSessionManager>();
        services.TryAddSingleton<IRuntimeSessionManager>(sp => sp.GetRequiredService<RuntimeSessionManager>());

        services.TryAddSingleton<IOskCandidateEngine>(sp =>
        {
            PlatformHostOptions options = sp.GetRequiredService<PlatformHostOptions>();
            return new EmbeddedOskCandidateEngine(overrideDirectories: [options.GetImeDirectory()]);
        });

        services.TryAddSingleton<PlaySessionActiveTracker>();
        services.TryAddSingleton<IPlaySessionActiveTracker>(sp => sp.GetRequiredService<PlaySessionActiveTracker>());

        return services;
    }

    /// <summary>
    /// Ensures runtime storage directories and the SQLite schema exist, enabling WAL mode for file-backed databases.
    /// </summary>
    public static async Task InitializeHyperaPlatformDatabaseAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        PlatformHostOptions options = services.GetRequiredService<PlatformHostOptions>();
        if (string.IsNullOrWhiteSpace(options.SqliteConnectionStringOverride))
        {
            Directory.CreateDirectory(options.GetResolvedDataRoot());
            Directory.CreateDirectory(options.GetPackagesDirectory());
            Directory.CreateDirectory(options.GetSourcesDirectory());
            Directory.CreateDirectory(options.GetLocalesDirectory());
        }

        IDbContextFactory<HyperaDbContext> factory = services.GetRequiredService<IDbContextFactory<HyperaDbContext>>();
        await using HyperaDbContext db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSqliteSchemaColumnsAsync(db, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(options.SqliteConnectionStringOverride))
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        }

        // Eagerly activate the singleton parallel compilation worker pool in both Hypera.Server and Hypera.Maui,
        // and resume any submissions that were still compiling before an unexpected shutdown.
        PackagePipelineService? pipeline = services.GetService<PackagePipelineService>();
        if (pipeline is not null)
        {
            await pipeline.ResumePendingCompilationsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EnsureSqliteSchemaColumnsAsync(HyperaDbContext db, CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != System.Data.ConnectionState.Open;
        if (openedHere)
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await EnsureTableColumnsAsync(
                conn,
                "Users",
                [
                    ("InputPreferencesJson", "TEXT NULL"),
                ],
                cancellationToken).ConfigureAwait(false);

            await EnsureTableColumnsAsync(
                conn,
                "PlatformSettings",
                [
                    ("DefaultCompilerOptionsJson", "TEXT NULL"),
                    ("MaxUndoSteps", "INTEGER NULL"),
                    ("AutoRollbackOnError", "INTEGER NULL"),
                ],
                cancellationToken).ConfigureAwait(false);

            await EnsureTableColumnsAsync(
                conn,
                "GameLanguageSubmissions",
                [
                    ("CompilerOptionsJson", "TEXT NULL"),
                    ("LocalSourcePath", "TEXT NULL"),
                ],
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (openedHere)
            {
                await conn.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task EnsureTableColumnsAsync(
        System.Data.Common.DbConnection conn,
        string tableName,
        (string ColumnName, string SqlType)[] requiredColumns,
        CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = $"PRAGMA table_info(\"{tableName}\");";
            await using var reader = await pragma.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(1))
                {
                    existing.Add(reader.GetString(1));
                }
            }
        }

        if (existing.Count == 0)
        {
            return;
        }

        foreach ((string col, string sqlType) in requiredColumns)
        {
            if (existing.Contains(col))
            {
                continue;
            }

            await using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{col}\" {sqlType};";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
