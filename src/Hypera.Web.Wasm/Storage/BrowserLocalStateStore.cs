using System.Text.Json;
using System.Text.Json.Serialization;
using Hypera.Platform.Domain;
using Hypera.VirtualFs;

namespace Hypera.Web.Wasm.Storage;

/// <summary>
/// In-memory browser workspace catalog, user profile, settings, and launch history hydrated once from
/// IndexedDB (<c>kv/state-v1</c>) and persisted atomically on mutations with zero EF Core / SQLite usage.
/// </summary>
public sealed class BrowserLocalStateStore
{
    private const string StateKey = "hypera.wasm.state.v1";

    private static readonly Guid DefaultLocalAdminId = new("11111111-1111-4111-8111-111111111111");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly BrowserStorageBridge _bridge;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private BrowserStateDocument _state = CreateDefaultState();
    private bool _initialized;

    public BrowserLocalStateStore(BrowserStorageBridge bridge)
    {
        _bridge = bridge;
    }

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            string? json = await _bridge.KvGetAsync(StateKey, cancellationToken);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    BrowserStateDocument? loaded = JsonSerializer.Deserialize<BrowserStateDocument>(json, JsonOptions);
                    if (loaded is not null)
                    {
                        _state = NormalizeState(loaded);
                        _initialized = true;
                        return;
                    }
                }
                catch (JsonException)
                {
                    // Fall back to fresh default state if corrupted.
                }
            }

            _state = CreateDefaultState();
            await SaveUnlockedAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TResult> ReadAsync<TResult>(Func<BrowserStateDocument, TResult> reader, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return reader(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TResult> MutateAsync<TResult>(Func<BrowserStateDocument, TResult> mutator, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            TResult result = mutator(_state);
            await SaveUnlockedAsync(cancellationToken);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MutateAsync(Action<BrowserStateDocument> mutator, CancellationToken cancellationToken = default)
    {
        await MutateAsync(doc =>
        {
            mutator(doc);
            return true;
        }, cancellationToken);
    }

    public BrowserStateDocument SnapshotForSyncRead() => _state;

    public void QueueBackgroundPersist()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync();
                try
                {
                    await SaveUnlockedAsync(CancellationToken.None);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch
            {
                // Best-effort persistence for sync callers such as ISoftLimitApprovalStore.
            }
        });
    }

    public static GameApp HydrateApp(BrowserStateDocument doc, AppRecord rec)
    {
        AppUser admin = CloneUser(doc.LocalAdmin);
        var app = new GameApp
        {
            Id = rec.Id,
            Title = rec.Title,
            Summary = rec.Summary,
            CreatedByUserId = rec.CreatedByUserId,
            CreatedByUser = admin,
            IsPublicPool = rec.IsPublicPool,
            IsUnlistedOrDeleted = rec.IsUnlistedOrDeleted,
            ForkedFromAppId = rec.ForkedFromAppId,
            ForkedFromVersionId = rec.ForkedFromVersionId,
            CreatedAtUtc = rec.CreatedAtUtc,
            UpdatedAtUtc = rec.UpdatedAtUtc,
        };

        List<VersionRecord> versions = doc.Versions
            .Where(v => v.AppId == rec.Id)
            .OrderBy(v => v.OrderIndex)
            .ToList();

        foreach (VersionRecord vr in versions)
        {
            var version = new GameVersion
            {
                Id = vr.Id,
                AppId = vr.AppId,
                App = app,
                VersionLabel = vr.VersionLabel,
                OrderIndex = vr.OrderIndex,
                Changelog = vr.Changelog,
                CreatedByUserId = vr.CreatedByUserId,
                CreatedByUser = admin,
                CreatedAtUtc = vr.CreatedAtUtc,
            };

            Dictionary<Guid, GameLanguageSubmission> subMap = [];
            foreach (SubmissionRecord sr in doc.Submissions.Where(s => s.VersionId == vr.Id).OrderByDescending(s => s.CreatedAtUtc))
            {
                var sub = HydrateSubmission(sr, admin, version);
                subMap[sub.Id] = sub;
                version.Submissions.Add(sub);
            }

            foreach (VariantRecord varRec in doc.Variants.Where(x => x.VersionId == vr.Id).OrderBy(x => x.LanguageCode, StringComparer.OrdinalIgnoreCase))
            {
                var variant = new GameLanguageVariant
                {
                    Id = varRec.Id,
                    VersionId = varRec.VersionId,
                    Version = version,
                    LanguageCode = varRec.LanguageCode,
                    ActiveSubmissionId = varRec.ActiveSubmissionId,
                    CreatedAtUtc = varRec.CreatedAtUtc,
                    UpdatedAtUtc = varRec.UpdatedAtUtc,
                };

                if (varRec.ActiveSubmissionId is Guid activeId && subMap.TryGetValue(activeId, out GameLanguageSubmission? activeSub))
                {
                    variant.ActiveSubmission = activeSub;
                }

                foreach (GameLanguageSubmission sub in version.Submissions.Where(s => s.VariantId == varRec.Id))
                {
                    sub.Variant = variant;
                    variant.Submissions.Add(sub);
                }

                version.Variants.Add(variant);
            }

            app.Versions.Add(version);
        }

        return app;
    }

    public static GameLanguageSubmission HydrateSubmission(SubmissionRecord sr, AppUser admin, GameVersion? version = null) =>
        new()
        {
            Id = sr.Id,
            VariantId = sr.VariantId,
            VersionId = sr.VersionId,
            Version = version,
            LanguageCode = sr.LanguageCode,
            UploadedByUserId = sr.UploadedByUserId,
            UploadedByUser = admin,
            AllowSourceDownload = sr.AllowSourceDownload,
            Status = sr.Status,
            IsActivePublished = sr.IsActivePublished,
            DiagnosticsJson = sr.DiagnosticsJson,
            CompilerOptionsJson = sr.CompilerOptionsJson,
            LocalSourcePath = sr.LocalSourcePath,
            HepStoragePath = sr.HepStoragePath,
            HepByteSize = sr.HepByteSize,
            SourceZipStoragePath = sr.SourceZipStoragePath,
            SourceZipByteSize = sr.SourceZipByteSize,
            RejectionReason = sr.RejectionReason,
            ReviewedByUserId = sr.ReviewedByUserId,
            CreatedAtUtc = sr.CreatedAtUtc,
            ReviewedAtUtc = sr.ReviewedAtUtc,
            PublishedAtUtc = sr.PublishedAtUtc,
        };

    public static AppUser CloneUser(UserRecord u) =>
        new()
        {
            Id = u.Id,
            Username = u.Username,
            PasswordHash = string.Empty,
            Role = u.Role,
            IsDisabled = u.IsDisabled,
            UiLanguage = u.UiLanguage,
            VersionStrategy = u.VersionStrategy,
            KnownLanguagesJson = u.KnownLanguagesJson,
            InputPreferencesJson = u.InputPreferencesJson,
            CreatedAtUtc = u.CreatedAtUtc,
        };

    public static PlatformSettings CloneSettings(PlatformSettingsRecord s) =>
        new()
        {
            Id = PlatformSettings.SingletonId,
            AllowOpenRegistration = s.AllowOpenRegistration,
            MaxUploadBytes = s.MaxUploadBytes,
            MaxStepInstructionsPerTurn = s.MaxStepInstructionsPerTurn,
            SessionIdleTimeoutMinutes = s.SessionIdleTimeoutMinutes,
            MaxSaveQuotaBytesPerApp = s.MaxSaveQuotaBytesPerApp,
            DefaultCompilerOptionsJson = s.DefaultCompilerOptionsJson,
            MaxUndoSteps = s.MaxUndoSteps,
            AutoRollbackOnError = s.AutoRollbackOnError,
            UpdatedAtUtc = s.UpdatedAtUtc,
        };

    private async Task SaveUnlockedAsync(CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(_state, JsonOptions);
        await _bridge.KvSetAsync(StateKey, json, cancellationToken);
    }

    private static BrowserStateDocument CreateDefaultState() =>
        new()
        {
            LocalAdmin = new UserRecord
            {
                Id = DefaultLocalAdminId,
                Username = "local",
                Role = UserRole.Admin,
                UiLanguage = AppUser.DefaultLanguageCode,
                VersionStrategy = VersionResolutionStrategy.KnownLanguagePriority,
                KnownLanguagesJson = AppUser.DefaultKnownLanguagesJson,
                CreatedAtUtc = DateTime.UtcNow,
            },
            Settings = new PlatformSettingsRecord(),
        };

    private static BrowserStateDocument NormalizeState(BrowserStateDocument doc)
    {
        doc.LocalAdmin ??= CreateDefaultState().LocalAdmin;
        if (doc.LocalAdmin.Id == Guid.Empty)
        {
            doc.LocalAdmin.Id = DefaultLocalAdminId;
        }

        doc.Settings ??= new PlatformSettingsRecord();
        doc.Apps ??= [];
        doc.Versions ??= [];
        doc.Variants ??= [];
        doc.Submissions ??= [];
        doc.LaunchStates ??= [];
        doc.Reputations ??= [];
        doc.ApprovedLimits ??= new Dictionary<string, Dictionary<ResourceLimitKind, long>>(StringComparer.Ordinal);
        return doc;
    }
}

public sealed class BrowserStateDocument
{
    public UserRecord LocalAdmin { get; set; } = new();
    public PlatformSettingsRecord Settings { get; set; } = new();
    public List<AppRecord> Apps { get; set; } = [];
    public List<VersionRecord> Versions { get; set; } = [];
    public List<VariantRecord> Variants { get; set; } = [];
    public List<SubmissionRecord> Submissions { get; set; } = [];
    public List<LaunchStateRecord> LaunchStates { get; set; } = [];
    public List<ReputationRecord> Reputations { get; set; } = [];
    public Dictionary<string, Dictionary<ResourceLimitKind, long>> ApprovedLimits { get; set; } = new(StringComparer.Ordinal);
}

public sealed class UserRecord
{
    public Guid Id { get; set; }
    public string Username { get; set; } = "local";
    public UserRole Role { get; set; } = UserRole.Admin;
    public bool IsDisabled { get; set; }
    public string UiLanguage { get; set; } = AppUser.DefaultLanguageCode;
    public VersionResolutionStrategy VersionStrategy { get; set; } = VersionResolutionStrategy.KnownLanguagePriority;
    public string KnownLanguagesJson { get; set; } = AppUser.DefaultKnownLanguagesJson;
    public string? InputPreferencesJson { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PlatformSettingsRecord
{
    public bool AllowOpenRegistration { get; set; }
    public long MaxUploadBytes { get; set; } = PlatformSettings.DefaultMaxUploadBytes;
    public int MaxStepInstructionsPerTurn { get; set; } = PlatformSettings.DefaultMaxStepInstructionsPerTurn;
    public int SessionIdleTimeoutMinutes { get; set; } = PlatformSettings.DefaultSessionIdleTimeoutMinutes;
    public long MaxSaveQuotaBytesPerApp { get; set; } = PlatformSettings.DefaultMaxSaveQuotaBytesPerApp;
    public string? DefaultCompilerOptionsJson { get; set; }
    public int? MaxUndoSteps { get; set; }
    public bool? AutoRollbackOnError { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AppRecord
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public Guid CreatedByUserId { get; set; }
    public bool IsPublicPool { get; set; } = true;
    public bool IsUnlistedOrDeleted { get; set; }
    public Guid? ForkedFromAppId { get; set; }
    public Guid? ForkedFromVersionId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class VersionRecord
{
    public Guid Id { get; set; }
    public Guid AppId { get; set; }
    public string VersionLabel { get; set; } = string.Empty;
    public int OrderIndex { get; set; }
    public string Changelog { get; set; } = string.Empty;
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class VariantRecord
{
    public Guid Id { get; set; }
    public Guid VersionId { get; set; }
    public string LanguageCode { get; set; } = AppUser.DefaultLanguageCode;
    public Guid? ActiveSubmissionId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SubmissionRecord
{
    public Guid Id { get; set; }
    public Guid VariantId { get; set; }
    public Guid VersionId { get; set; }
    public string LanguageCode { get; set; } = AppUser.DefaultLanguageCode;
    public Guid UploadedByUserId { get; set; }
    public bool AllowSourceDownload { get; set; } = true;
    public SubmissionStatus Status { get; set; } = SubmissionStatus.Compiling;
    public bool IsActivePublished { get; set; }
    public string? DiagnosticsJson { get; set; }
    public string? CompilerOptionsJson { get; set; }
    public string? LocalSourcePath { get; set; }
    public string? HepStoragePath { get; set; }
    public long HepByteSize { get; set; }
    public string? SourceZipStoragePath { get; set; }
    public long SourceZipByteSize { get; set; }
    public string? RejectionReason { get; set; }
    public Guid? ReviewedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ReviewedAtUtc { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
}

public sealed class LaunchStateRecord
{
    public Guid UserId { get; set; }
    public Guid AppId { get; set; }
    public Guid? LastRunVersionId { get; set; }
    public string? LastRunLanguageCode { get; set; }
    public bool WasFollowingAuto { get; set; } = true;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ReputationRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Sha256Hex { get; set; } = string.Empty;
    public long ByteSize { get; set; }
    public BinaryReputationStatus ReputationStatus { get; set; } = BinaryReputationStatus.Trusted;
    public string SampleFileName { get; set; } = string.Empty;
    public string ReasonNote { get; set; } = string.Empty;
    public Guid? UpdatedByUserId { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
