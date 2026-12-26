using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Microsoft.EntityFrameworkCore;

namespace Hypera.Platform.Services;

public sealed partial class PackagePipelineService
{
    public async Task<GameLanguageSubmission?> GetSubmissionAsync(
        Guid submissionId,
        CancellationToken cancellationToken = default)
    {
        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.GameLanguageSubmissions
            .AsNoTracking()
            .Include(s => s.BinaryEntries)
            .Include(s => s.UploadedByUser)
            .Include(s => s.ReviewedByUser)
            .Include(s => s.Version)
                .ThenInclude(v => v!.App)
            .FirstOrDefaultAsync(s => s.Id == submissionId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameLanguageSubmission>> ListSubmissionsForAppAsync(
        Guid appId,
        Guid? viewerUserId = null,
        CancellationToken cancellationToken = default)
    {
        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        AppUser? viewer = null;
        if (viewerUserId.HasValue && viewerUserId.Value != Guid.Empty)
        {
            viewer = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == viewerUserId.Value, cancellationToken).ConfigureAwait(false);
        }

        bool isAdmin = _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin
            || (viewer is { IsDisabled: false, Role: UserRole.Admin });

        IQueryable<GameLanguageSubmission> query = db.GameLanguageSubmissions
            .AsNoTracking()
            .Include(s => s.BinaryEntries)
            .Include(s => s.UploadedByUser)
            .Include(s => s.Version)
            .Where(s => s.Version != null && s.Version.AppId == appId);

        if (!isAdmin)
        {
            if (viewer is { IsDisabled: false })
            {
                Guid uid = viewer.Id;
                query = query.Where(s => s.Status == SubmissionStatus.Published || s.UploadedByUserId == uid);
            }
            else
            {
                query = query.Where(s => s.Status == SubmissionStatus.Published);
            }
        }

        return await query
            .OrderByDescending(s => s.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameLanguageSubmission>> ListPendingReviewsAsync(
        CancellationToken cancellationToken = default)
    {
        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.GameLanguageSubmissions
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.BinaryEntries)
            .Include(s => s.UploadedByUser)
            .Include(s => s.Version)
                .ThenInclude(v => v!.App)
            .Where(s => s.Status == SubmissionStatus.PendingReview)
            .OrderBy(s => s.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<GameLanguageSubmission> ApproveSubmissionAsync(
        Guid adminUserId,
        Guid submissionId,
        bool markBinariesTrusted = true,
        CancellationToken cancellationToken = default)
    {
        await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            Guid? reviewerId = await EnsureReviewerIdAsync(db, adminUserId, cancellationToken).ConfigureAwait(false);

            GameLanguageSubmission submission = await db.GameLanguageSubmissions
                .Include(s => s.BinaryEntries)
                .FirstOrDefaultAsync(s => s.Id == submissionId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");

            if (submission.Status is SubmissionStatus.Compiling or SubmissionStatus.CompileFailed)
            {
                throw new InvalidOperationException($"Cannot approve submission in '{submission.Status}' state.");
            }

            if (string.IsNullOrWhiteSpace(submission.HepStoragePath))
            {
                throw new InvalidOperationException("Submission does not have a compiled .hep package.");
            }

            await ActivateSubmissionInTransactionAsync(
                db,
                submission,
                reviewerId,
                markBinariesTrusted,
                cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _publishGate.Release();
        }

        return (await GetSubmissionAsync(submissionId, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<GameLanguageSubmission> RejectSubmissionAsync(
        Guid adminUserId,
        Guid submissionId,
        string rejectionReason,
        IReadOnlyCollection<Guid>? highRiskBinaryEntryIds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rejectionReason))
        {
            throw new ArgumentException("A rejection reason is required.", nameof(rejectionReason));
        }

        string trimmedReason = rejectionReason.Trim();
        if (trimmedReason.Length > 2000)
        {
            trimmedReason = trimmedReason[..2000];
        }

        await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            Guid? reviewerId = await EnsureReviewerIdAsync(db, adminUserId, cancellationToken).ConfigureAwait(false);

            GameLanguageSubmission submission = await db.GameLanguageSubmissions
                .Include(s => s.BinaryEntries)
                .FirstOrDefaultAsync(s => s.Id == submissionId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");

            if (submission.Status != SubmissionStatus.PendingReview)
            {
                throw new InvalidOperationException(
                    $"Only PendingReview submissions can be rejected (current status: '{submission.Status}').");
            }

            DateTime now = DateTime.UtcNow;
            submission.Status = SubmissionStatus.Rejected;
            submission.IsActivePublished = false;
            submission.RejectionReason = trimmedReason;
            submission.ReviewedByUserId = reviewerId;
            submission.ReviewedAtUtc = now;

            // Default unchecked: ONLY mark binary entries whose EntryId is explicitly included in highRiskBinaryEntryIds!
            if (highRiskBinaryEntryIds is { Count: > 0 })
            {
                var flaggedIds = new HashSet<Guid>(highRiskBinaryEntryIds);
                foreach (SubmissionBinaryEntry entry in submission.BinaryEntries)
                {
                    if (!flaggedIds.Contains(entry.Id))
                    {
                        continue;
                    }

                    await UpsertBinaryReputationInDbAsync(
                        db,
                        entry.Sha256Hex,
                        entry.ByteSize,
                        BinaryReputationStatus.HighRisk,
                        Path.GetFileName(entry.RelativePath),
                        trimmedReason,
                        reviewerId,
                        now,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _publishGate.Release();
        }

        return (await GetSubmissionAsync(submissionId, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<Stream> OpenSourceZipStreamAsync(
        Guid requesterUserId,
        Guid submissionId,
        CancellationToken cancellationToken = default)
    {
        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        GameLanguageSubmission submission = await db.GameLanguageSubmissions
            .AsNoTracking()
            .Include(s => s.Version)
                .ThenInclude(v => v!.App)
            .FirstOrDefaultAsync(s => s.Id == submissionId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");

        AppUser? requester = requesterUserId != Guid.Empty
            ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == requesterUserId, cancellationToken).ConfigureAwait(false)
            : null;

        bool isAdmin = _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin
            || (requester is { IsDisabled: false, Role: UserRole.Admin });

        if (!isAdmin)
        {
            GameApp? app = submission.Version?.App;
            if (app is null || app.IsUnlistedOrDeleted)
            {
                throw new UnauthorizedAccessException("Source archive download is not permitted for this app.");
            }

            bool isUploader = requester is { IsDisabled: false } && submission.UploadedByUserId == requester.Id;
            bool isAppCreator = requester is { IsDisabled: false } && app.CreatedByUserId == requester.Id;

            if (!app.IsPublicPool && !isUploader && !isAppCreator)
            {
                throw new UnauthorizedAccessException("Source archive download is not permitted for this app.");
            }

            if (!isUploader && (submission.Status != SubmissionStatus.Published || !submission.AllowSourceDownload))
            {
                throw new UnauthorizedAccessException("Source archive download is disabled for this submission.");
            }
        }

        if (string.IsNullOrWhiteSpace(submission.SourceZipStoragePath))
        {
            throw new FileNotFoundException("Source archive is not stored for this submission.");
        }

        string fullPath = ResolveStoragePath(submission.SourceZipStoragePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Source archive file was not found on disk.", fullPath);
        }

        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static async Task ActivateSubmissionInTransactionAsync(
        HyperaDbContext db,
        GameLanguageSubmission submission,
        Guid? reviewerId,
        bool markBinariesTrusted,
        CancellationToken cancellationToken)
    {
        DateTime now = DateTime.UtcNow;

        // Step 1: Demote any previously active submission on (VersionId, LanguageCode) and flush inside the transaction
        // so SQLite's filtered unique index WHERE "IsActivePublished" = 1 never hits Guid-ordering conflicts!
        List<GameLanguageSubmission> previousActives = await db.GameLanguageSubmissions
            .Where(s => s.VersionId == submission.VersionId && s.LanguageCode == submission.LanguageCode && s.IsActivePublished && s.Id != submission.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (previousActives.Count > 0)
        {
            foreach (GameLanguageSubmission prev in previousActives)
            {
                prev.IsActivePublished = false;
                prev.Status = SubmissionStatus.Superseded;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        // Step 2: Activate the newly approved submission, update the Variant pointer, and promote App into public pool.
        submission.Status = SubmissionStatus.Published;
        submission.IsActivePublished = true;
        submission.ReviewedByUserId = reviewerId;
        submission.ReviewedAtUtc = reviewerId.HasValue ? now : null;
        submission.PublishedAtUtc = now;
        submission.RejectionReason = null;

        GameLanguageVariant variant = await db.GameLanguageVariants
            .FirstAsync(lv => lv.Id == submission.VariantId, cancellationToken)
            .ConfigureAwait(false);
        variant.ActiveSubmissionId = submission.Id;
        variant.UpdatedAtUtc = now;

        GameVersion version = await db.GameVersions
            .Include(v => v.App)
            .FirstAsync(v => v.Id == submission.VersionId, cancellationToken)
            .ConfigureAwait(false);

        if (version.App is not null)
        {
            version.App.IsPublicPool = true;
            version.App.UpdatedAtUtc = now;
        }

        if (markBinariesTrusted && submission.BinaryEntries.Count > 0)
        {
            var seen = new HashSet<(string, long)>();
            foreach (SubmissionBinaryEntry bin in submission.BinaryEntries)
            {
                string lowerSha = bin.Sha256Hex.ToLowerInvariant();
                if (!seen.Add((lowerSha, bin.ByteSize)))
                {
                    continue;
                }

                await UpsertBinaryReputationInDbAsync(
                    db,
                    lowerSha,
                    bin.ByteSize,
                    BinaryReputationStatus.Trusted,
                    Path.GetFileName(bin.RelativePath),
                    "Approved during submission publication",
                    reviewerId,
                    now,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertBinaryReputationInDbAsync(
        HyperaDbContext db,
        string sha256Hex,
        long byteSize,
        BinaryReputationStatus status,
        string sampleFileName,
        string reasonNote,
        Guid? actorUserId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        string lowerSha = sha256Hex.ToLowerInvariant();
        string safeSample = string.IsNullOrWhiteSpace(sampleFileName) ? "binary.dll" : sampleFileName.Trim();
        if (safeSample.Length > 260)
        {
            safeSample = safeSample[..260];
        }

        BinaryHashReputation? existing = await db.BinaryHashReputations
            .FirstOrDefaultAsync(r => r.Sha256Hex == lowerSha && r.ByteSize == byteSize, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            db.BinaryHashReputations.Add(new BinaryHashReputation
            {
                Id = Guid.NewGuid(),
                Sha256Hex = lowerSha,
                ByteSize = byteSize,
                ReputationStatus = status,
                SampleFileName = safeSample,
                ReasonNote = reasonNote,
                UpdatedByUserId = actorUserId,
                UpdatedAtUtc = now,
            });
        }
        else
        {
            existing.ReputationStatus = status;
            existing.SampleFileName = safeSample;
            existing.ReasonNote = reasonNote;
            existing.UpdatedByUserId = actorUserId;
            existing.UpdatedAtUtc = now;
        }
    }

    private async Task<Guid?> EnsureReviewerIdAsync(
        HyperaDbContext db,
        Guid adminUserId,
        CancellationToken cancellationToken)
    {
        if (_hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin)
        {
            if (adminUserId == Guid.Empty)
            {
                return null;
            }

            bool exists = await db.Users.AnyAsync(u => u.Id == adminUserId, cancellationToken).ConfigureAwait(false);
            return exists ? adminUserId : null;
        }

        AppUser admin = await AuthService.EnsureActiveAdminAsync(db, adminUserId, cancellationToken).ConfigureAwait(false);
        return admin.Id;
    }
}
