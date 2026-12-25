using Hypera.Input.Osk;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Platform.Plugins;
using Hypera.Platform.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Hypera.Platform;

public static class PlatformServiceCollectionExtensions
{
    public static string BuildSqliteConnectionString(this PlatformHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.SqliteConnectionStringOverride))
        {
            return options.SqliteConnectionStringOverride;
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = options.GetDatabaseFilePath(),
            ForeignKeys = true,
            Mode = SqliteOpenMode.ReadWriteCreate,
        };
        return builder.ToString();
    }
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

        services.TryAddSingleton<PluginTrustClient>(sp =>
        {
            PlatformHostOptions options = sp.GetRequiredService<PlatformHostOptions>();
            var authorKeys = new List<ReadOnlyMemory<byte>>();
            foreach (string authorPath in options.PluginAuthorKeyPaths)
            {
                if (!string.IsNullOrWhiteSpace(authorPath) && File.Exists(authorPath))
                {
                    try
                    {
                        authorKeys.Add(File.ReadAllBytes(authorPath));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            IReadOnlyList<ReadOnlyMemory<byte>> rootKeys = OfficialPluginTrustDefaults.GetPinnedRootPublicKeys();
            if (options.PluginTrustRootKeyPaths is { Count: > 0 })
            {
                var customRoots = new List<ReadOnlyMemory<byte>>();
                foreach (string rootPath in options.PluginTrustRootKeyPaths)
                {
                    if (!string.IsNullOrWhiteSpace(rootPath) && File.Exists(rootPath))
                    {
                        try
                        {
                            customRoots.Add(File.ReadAllBytes(rootPath));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }
                    }
                }

                if (customRoots.Count > 0)
                {
                    rootKeys = customRoots;
                }
            }

            return new PluginTrustClient(new PluginTrustClientOptions
            {
                ServiceBaseUrl = OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl(options.PluginTrustServiceUrl),
                CacheDirectory = options.GetTrustCacheDirectory(),
                RootPublicKeys = rootKeys,
                FloorTrustDocument = options.PluginTrustRootKeyPaths is { Count: > 0 }
                    ? null
                    : OfficialPluginTrustDefaults.GetBundledFloorTrustDocument(),
                AdditionalAuthorPublicKeys = authorKeys,
            });
        });

        services.TryAddSingleton<PlatformPluginService>();
        services.TryAddSingleton<IPluginManagementService>(sp => sp.GetRequiredService<PlatformPluginService>());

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
            Directory.CreateDirectory(options.GetPluginsDirectory());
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
