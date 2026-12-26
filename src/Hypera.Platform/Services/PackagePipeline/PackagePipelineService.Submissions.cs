using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.VirtualFs;
using Microsoft.EntityFrameworkCore;

namespace Hypera.Platform.Services;

public sealed partial class PackagePipelineService
{
    public async Task<GameLanguageSubmission> SubmitZipPackageAsync(
        PackageUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ZipArchiveStream);

        if (string.IsNullOrWhiteSpace(request.LanguageCode))
        {
            throw new ArgumentException("Language code cannot be empty.", nameof(request));
        }

        string requestedLang = request.LanguageCode.Trim();
        if (requestedLang.Length > 32)
        {
            throw new ArgumentException("Language code cannot exceed 32 characters.", nameof(request));
        }

        long maxUploadBytes;
        string? defaultCompilerOptionsJson;
        await using (HyperaDbContext preCheckDb = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            AppUser uploader = await AppCatalogService.EnsureActiveUserAsync(preCheckDb, request.UploadedByUserId, cancellationToken).ConfigureAwait(false);
            bool isAdmin = uploader.Role == UserRole.Admin || _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin;

            GameVersion version = await preCheckDb.GameVersions
                .AsNoTracking()
                .Include(v => v.App)
                .FirstOrDefaultAsync(v => v.Id == request.VersionId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Version '{request.VersionId}' was not found.");

            if (version.App is null)
            {
                throw new KeyNotFoundException($"Parent app for version '{request.VersionId}' was not found.");
            }

            if (version.App.IsUnlistedOrDeleted && !isAdmin)
            {
                throw new UnauthorizedAccessException("Cannot upload packages to an unlisted or deleted app.");
            }

            if (!version.App.IsPublicPool && !isAdmin && version.App.CreatedByUserId != uploader.Id)
            {
                throw new UnauthorizedAccessException("Cannot upload packages to another user's unapproved private app.");
            }

            PlatformSettings settings = await preCheckDb.PlatformSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == PlatformSettings.SingletonId, cancellationToken)
                .ConfigureAwait(false)
                ?? new PlatformSettings();
            maxUploadBytes = settings.MaxUploadBytes;
            defaultCompilerOptionsJson = settings.DefaultCompilerOptionsJson;
        }

        string? effectiveCompilerOptionsJson = request.CompilerOptions is not null
            ? request.CompilerOptions.ToJson()
            : CompilerOptionsOverride.FromJson(defaultCompilerOptionsJson)?.ToJson();

        if (request.DeclaredByteLength.HasValue && request.DeclaredByteLength.Value > maxUploadBytes)
        {
            throw new InvalidDataException(
                $"Declared archive size ({request.DeclaredByteLength.Value} bytes) exceeds MaxUploadBytes ({maxUploadBytes} bytes).");
        }

        Guid submissionId = Guid.NewGuid();
        string sourcesDir = _hostOptions.GetSourcesDirectory();
        Directory.CreateDirectory(sourcesDir);

        string sourceRelPath = $"sources/{submissionId:N}.zip";
        string sourceFullPath = ResolveStoragePath(sourceRelPath);
        bool scanBinaries = _hostOptions.HostMode == PlatformHostMode.MultiUserServer;

        long persistedBytes = 0;
        List<SubmissionBinaryEntry> scannedBinaries;
        try
        {
            persistedBytes = await PersistBoundedStreamAsync(
                request.ZipArchiveStream,
                sourceFullPath,
                maxUploadBytes,
                cancellationToken).ConfigureAwait(false);

            if (persistedBytes <= 0)
            {
                throw new InvalidDataException("Uploaded .zip archive cannot be empty.");
            }

            scannedBinaries = InspectZipAndScanBinaries(
                sourceFullPath,
                submissionId,
                scanBinaries,
                _softLimitApprovals.CreateHepReadOptions());
        }
        catch
        {
            TryDeleteFileQuietly(sourceFullPath);
            throw;
        }

        GameLanguageSubmission createdSubmission;
        await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            GameLanguageVariant variant = await GetOrCreateVariantInTransactionAsync(
                db,
                request.VersionId,
                requestedLang,
                cancellationToken).ConfigureAwait(false);

            DateTime now = DateTime.UtcNow;
            createdSubmission = new GameLanguageSubmission
            {
                Id = submissionId,
                VariantId = variant.Id,
                VersionId = request.VersionId,
                LanguageCode = variant.LanguageCode,
                UploadedByUserId = request.UploadedByUserId,
                AllowSourceDownload = request.AllowSourceDownload,
                Status = SubmissionStatus.Compiling,
                IsActivePublished = false,
                CompilerOptionsJson = effectiveCompilerOptionsJson,
                SourceZipStoragePath = sourceRelPath,
                SourceZipByteSize = persistedBytes,
                CreatedAtUtc = now,
                BinaryEntries = scannedBinaries,
            };

            db.GameLanguageSubmissions.Add(createdSubmission);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteFileQuietly(sourceFullPath);
            throw;
        }
        finally
        {
            _publishGate.Release();
        }

        await EnqueueCompilationAsync(submissionId, cancellationToken).ConfigureAwait(false);
        return createdSubmission;
    }

    public async Task<GameLanguageSubmission> SubmitLocalFileAsync(
        LocalPackageFileImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        string requestedLang = ValidateLanguageCode(request.LanguageCode);
        if (string.IsNullOrWhiteSpace(request.FilePath))
        {
            throw new ArgumentException("File path cannot be empty.", nameof(request));
        }

        string fullFilePath = Path.GetFullPath(request.FilePath.Trim());
        if (!File.Exists(fullFilePath))
        {
            throw new FileNotFoundException($"Local package file was not found: '{fullFilePath}'.", fullFilePath);
        }

        string? defaultCompilerOptionsJson = await ValidateLocalImportAccessAsync(
            request.UploadedByUserId,
            request.VersionId,
            cancellationToken).ConfigureAwait(false);

        CompilerOptionsOverride? effectiveOverride = request.CompilerOptions
            ?? CompilerOptionsOverride.FromJson(defaultCompilerOptionsJson);
        string? effectiveCompilerOptionsJson = effectiveOverride?.ToJson();

        string ext = Path.GetExtension(fullFilePath);
        if (ext.Equals(".hep", StringComparison.OrdinalIgnoreCase))
        {
            bool hasPrebuilt;
            bool hasErb;
            bool wantsDirectPublish = !request.ForceRecompile && !(effectiveOverride?.HasAnyOverride ?? false);
            HepReadOptions hepReadOptions = _softLimitApprovals.CreateHepReadOptions();
            try
            {
                using var hepVfs = new HepArchiveVfs(fullFilePath, options: hepReadOptions);
                if (hepVfs.FormatVersion == HepHeaderV2.CurrentVersion && !hepVfs.VerifyIntegrityDigest())
                {
                    throw new InvalidDataException("Selected .hep v2 package failed integrity digest verification.");
                }

                hasPrebuilt = hepVfs.FileExists(HepPackageWriter.DefaultPrebuiltBytecodePath);
                hasErb = hepVfs.EnumerateFiles(string.Empty, "*.erb", recursive: true).Any();

                if (hasPrebuilt && wantsDirectPublish)
                {
                    ResourceLimitMessageFormatter.ValidatePrebuiltBytecodeHeader(
                        hepVfs,
                        HepPackageWriter.DefaultPrebuiltBytecodePath);
                }
            }
            catch (ResourceLimitExceededException limitEx)
            {
                throw new ResourceLimitExceededException(
                    limitEx.Context,
                    ResourceLimitMessageFormatter.FormatExceptionSummary(limitEx),
                    limitEx);
            }
            catch (InvalidDataException dataEx)
            {
                string formatted = ResourceLimitMessageFormatter.FormatInvalidDataMessage(dataEx);
                if (!string.Equals(formatted, dataEx.Message, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(formatted, dataEx);
                }

                throw;
            }

            if (!hasPrebuilt && !hasErb)
            {
                throw new InvalidDataException("Selected .hep package contains neither prebuilt bytecode nor .ERB script files.");
            }

            Guid submissionId = Guid.NewGuid();
            bool directPublish = hasPrebuilt && wantsDirectPublish;
            if (directPublish)
            {
                Directory.CreateDirectory(_hostOptions.GetPackagesDirectory());
                string hepRelPath = $"packages/{submissionId:N}.hep";
                string hepFullPath = ResolveStoragePath(hepRelPath);
                File.Copy(fullFilePath, hepFullPath, overwrite: true);
                long hepByteSize = new FileInfo(hepFullPath).Length;

                await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                    await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                    GameLanguageVariant variant = await GetOrCreateVariantInTransactionAsync(
                        db,
                        request.VersionId,
                        requestedLang,
                        cancellationToken).ConfigureAwait(false);

                    DateTime now = DateTime.UtcNow;
                    var directSub = new GameLanguageSubmission
                    {
                        Id = submissionId,
                        VariantId = variant.Id,
                        VersionId = request.VersionId,
                        LanguageCode = variant.LanguageCode,
                        UploadedByUserId = request.UploadedByUserId,
                        AllowSourceDownload = false,
                        Status = SubmissionStatus.Compiling,
                        IsActivePublished = false,
                        CompilerOptionsJson = effectiveCompilerOptionsJson,
                        LocalSourcePath = fullFilePath,
                        HepStoragePath = hepRelPath,
                        HepByteSize = hepByteSize,
                        CreatedAtUtc = now,
                    };

                    db.GameLanguageSubmissions.Add(directSub);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                    bool isSingleUserLocal = _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin;
                    await ActivateSubmissionInTransactionAsync(
                        db,
                        directSub,
                        reviewerId: isSingleUserLocal ? null : request.UploadedByUserId,
                        markBinariesTrusted: false,
                        cancellationToken).ConfigureAwait(false);

                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    TryDeleteFileQuietly(hepFullPath);
                    throw;
                }
                finally
                {
                    _publishGate.Release();
                }

                return (await GetSubmissionAsync(submissionId, cancellationToken).ConfigureAwait(false))!;
            }

            if (!hasErb)
            {
                throw new InvalidDataException("This .hep package is compiled-only (no .ERB sources included) and cannot be recompiled with new compiler options.");
            }

            return await CreateAndEnqueueLocalSubmissionAsync(
                request.VersionId,
                requestedLang,
                request.UploadedByUserId,
                effectiveCompilerOptionsJson,
                sourceZipRelPath: null,
                sourceZipByteSize: 0,
                localSourcePath: fullFilePath,
                cancellationToken).ConfigureAwait(false);
        }

        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Guid submissionId = Guid.NewGuid();
            string sourcesDir = _hostOptions.GetSourcesDirectory();
            Directory.CreateDirectory(sourcesDir);
            string sourceRelPath = $"sources/{submissionId:N}.zip";
            string sourceFullPath = ResolveStoragePath(sourceRelPath);
            bool scanBinaries = _hostOptions.HostMode == PlatformHostMode.MultiUserServer;

            List<SubmissionBinaryEntry> scannedBinaries;
            long persistedBytes;
            try
            {
                File.Copy(fullFilePath, sourceFullPath, overwrite: true);
                persistedBytes = new FileInfo(sourceFullPath).Length;
                if (persistedBytes <= 0)
                {
                    throw new InvalidDataException("Selected .zip archive cannot be empty.");
                }

                scannedBinaries = InspectZipAndScanBinaries(
                    sourceFullPath,
                    submissionId,
                    scanBinaries,
                    _softLimitApprovals.CreateHepReadOptions(),
                    packagePath: fullFilePath);
            }
            catch
            {
                TryDeleteFileQuietly(sourceFullPath);
                throw;
            }

            return await CreateAndEnqueueLocalSubmissionAsync(
                request.VersionId,
                requestedLang,
                request.UploadedByUserId,
                effectiveCompilerOptionsJson,
                sourceZipRelPath: sourceRelPath,
                sourceZipByteSize: persistedBytes,
                localSourcePath: fullFilePath,
                cancellationToken,
                explicitSubmissionId: submissionId,
                binaryEntries: scannedBinaries).ConfigureAwait(false);
        }

        throw new InvalidDataException($"Unsupported local package extension '{ext}'. Select a .zip or .hep file.");
    }

    public async Task<GameLanguageSubmission> SubmitLocalDirectoryAsync(
        LocalDirectoryImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        string requestedLang = ValidateLanguageCode(request.LanguageCode);
        if (string.IsNullOrWhiteSpace(request.DirectoryPath))
        {
            throw new ArgumentException("Directory path cannot be empty.", nameof(request));
        }

        string fullDirPath = Path.GetFullPath(request.DirectoryPath.Trim());
        if (!Directory.Exists(fullDirPath))
        {
            throw new DirectoryNotFoundException($"Game directory was not found: '{fullDirPath}'.");
        }

        string? defaultCompilerOptionsJson = await ValidateLocalImportAccessAsync(
            request.UploadedByUserId,
            request.VersionId,
            cancellationToken).ConfigureAwait(false);

        CompilerOptionsOverride? effectiveOverride = request.CompilerOptions
            ?? CompilerOptionsOverride.FromJson(defaultCompilerOptionsJson);

        return await CreateAndEnqueueLocalSubmissionAsync(
            request.VersionId,
            requestedLang,
            request.UploadedByUserId,
            effectiveOverride?.ToJson(),
            sourceZipRelPath: null,
            sourceZipByteSize: 0,
            localSourcePath: fullDirPath,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameLanguageSubmission> RecompileSubmissionAsync(
        Guid actorUserId,
        Guid submissionId,
        CompilerOptionsOverride? compilerOptions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        GameLanguageSubmission? original = await GetSubmissionAsync(submissionId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");

        await using (HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            AppUser actor = await AppCatalogService.EnsureActiveUserAsync(db, actorUserId, cancellationToken).ConfigureAwait(false);
            bool isAdmin = actor.Role == UserRole.Admin || _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin;
            if (!isAdmin && original.UploadedByUserId != actor.Id)
            {
                throw new UnauthorizedAccessException("Only the uploader or an administrator can recompile this build.");
            }
        }

        string? sourceZipRel = null;
        long sourceZipBytes = 0;
        string? localSourcePath = null;

        if (!string.IsNullOrWhiteSpace(original.SourceZipStoragePath))
        {
            string fullZip = ResolveStoragePath(original.SourceZipStoragePath);
            if (File.Exists(fullZip))
            {
                sourceZipRel = original.SourceZipStoragePath;
                sourceZipBytes = original.SourceZipByteSize;
            }
        }

        if (sourceZipRel is null &&
            _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin &&
            !string.IsNullOrWhiteSpace(original.LocalSourcePath) &&
            (Directory.Exists(original.LocalSourcePath) || File.Exists(original.LocalSourcePath)))
        {
            localSourcePath = original.LocalSourcePath;
        }

        if (sourceZipRel is null && localSourcePath is null && !string.IsNullOrWhiteSpace(original.HepStoragePath))
        {
            string fullHep = ResolveStoragePath(original.HepStoragePath);
            if (File.Exists(fullHep))
            {
                using var testHep = new HepArchiveVfs(fullHep, options: _softLimitApprovals.CreateHepReadOptions());
                if (testHep.EnumerateFiles(string.Empty, "*.erb", recursive: true).Any())
                {
                    localSourcePath = fullHep;
                }
            }
        }

        if (sourceZipRel is null && localSourcePath is null)
        {
            throw new InvalidOperationException(
                "No modifiable source files (.zip, unpacked folder, or source-bearing .hep) are available to recompile this build.");
        }

        Guid newSubmissionId = Guid.NewGuid();
        List<SubmissionBinaryEntry> clonedBinaries = [];
        if (_hostOptions.HostMode == PlatformHostMode.MultiUserServer && original.BinaryEntries.Count > 0)
        {
            foreach (SubmissionBinaryEntry b in original.BinaryEntries)
            {
                clonedBinaries.Add(new SubmissionBinaryEntry
                {
                    Id = Guid.NewGuid(),
                    SubmissionId = newSubmissionId,
                    RelativePath = b.RelativePath,
                    Sha256Hex = b.Sha256Hex,
                    ByteSize = b.ByteSize,
                });
            }
        }

        return await CreateAndEnqueueLocalSubmissionAsync(
            original.VersionId,
            original.LanguageCode,
            actorUserId,
            compilerOptions?.ToJson(),
            sourceZipRelPath: sourceZipRel,
            sourceZipByteSize: sourceZipBytes,
            localSourcePath: localSourcePath,
            cancellationToken,
            allowSourceDownload: original.AllowSourceDownload,
            explicitSubmissionId: newSubmissionId,
            binaryEntries: clonedBinaries).ConfigureAwait(false);
    }

    private static string ValidateLanguageCode(string languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            throw new ArgumentException("Language code cannot be empty.", nameof(languageCode));
        }

        string trimmed = languageCode.Trim();
        if (trimmed.Length > 32)
        {
            throw new ArgumentException("Language code cannot exceed 32 characters.", nameof(languageCode));
        }

        return trimmed;
    }

    private async Task<string?> ValidateLocalImportAccessAsync(
        Guid actorUserId,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        AppUser actor = await AppCatalogService.EnsureActiveUserAsync(db, actorUserId, cancellationToken).ConfigureAwait(false);
        bool isAllowed = _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin || actor.Role == UserRole.Admin;
        if (!isAllowed)
        {
            throw new UnauthorizedAccessException("Local filesystem import is only available in single-user local mode or for administrators.");
        }

        bool versionExists = await db.GameVersions
            .AsNoTracking()
            .AnyAsync(v => v.Id == versionId, cancellationToken)
            .ConfigureAwait(false);
        if (!versionExists)
        {
            throw new KeyNotFoundException($"Version '{versionId}' was not found.");
        }

        PlatformSettings? settings = await db.PlatformSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == PlatformSettings.SingletonId, cancellationToken)
            .ConfigureAwait(false);
        return settings?.DefaultCompilerOptionsJson;
    }

    private static async Task<GameLanguageVariant> GetOrCreateVariantInTransactionAsync(
        HyperaDbContext db,
        Guid versionId,
        string requestedLang,
        CancellationToken cancellationToken)
    {
        GameLanguageVariant? variant = await db.GameLanguageVariants
            .FirstOrDefaultAsync(
                lv => lv.VersionId == versionId && lv.LanguageCode == requestedLang,
                cancellationToken)
            .ConfigureAwait(false);

        if (variant is not null)
        {
            return variant;
        }

        DateTime now = DateTime.UtcNow;
        variant = new GameLanguageVariant
        {
            Id = Guid.NewGuid(),
            VersionId = versionId,
            LanguageCode = requestedLang,
            ActiveSubmissionId = null,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.GameLanguageVariants.Add(variant);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return variant;
    }

    private async Task<GameLanguageSubmission> CreateAndEnqueueLocalSubmissionAsync(
        Guid versionId,
        string requestedLang,
        Guid uploaderUserId,
        string? compilerOptionsJson,
        string? sourceZipRelPath,
        long sourceZipByteSize,
        string? localSourcePath,
        CancellationToken cancellationToken,
        bool allowSourceDownload = false,
        Guid? explicitSubmissionId = null,
        List<SubmissionBinaryEntry>? binaryEntries = null)
    {
        Guid submissionId = explicitSubmissionId ?? Guid.NewGuid();
        GameLanguageSubmission created;
        await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            GameLanguageVariant variant = await GetOrCreateVariantInTransactionAsync(
                db,
                versionId,
                requestedLang,
                cancellationToken).ConfigureAwait(false);

            DateTime now = DateTime.UtcNow;
            created = new GameLanguageSubmission
            {
                Id = submissionId,
                VariantId = variant.Id,
                VersionId = versionId,
                LanguageCode = variant.LanguageCode,
                UploadedByUserId = uploaderUserId,
                AllowSourceDownload = allowSourceDownload,
                Status = SubmissionStatus.Compiling,
                IsActivePublished = false,
                CompilerOptionsJson = compilerOptionsJson,
                SourceZipStoragePath = sourceZipRelPath,
                SourceZipByteSize = sourceZipByteSize,
                LocalSourcePath = localSourcePath,
                CreatedAtUtc = now,
                BinaryEntries = binaryEntries ?? [],
            };

            db.GameLanguageSubmissions.Add(created);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _publishGate.Release();
        }

        await EnqueueCompilationAsync(submissionId, cancellationToken).ConfigureAwait(false);
        return created;
    }

    private async Task EnqueueCompilationAsync(Guid submissionId, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<GameLanguageSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        _completionWaiters[submissionId] = tcs;
        await _compileChannel.Writer.WriteAsync(submissionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameLanguageSubmission> WaitForCompilationAsync(
        Guid submissionId,
        CancellationToken cancellationToken = default)
    {
        if (_completionWaiters.TryGetValue(submissionId, out TaskCompletionSource<GameLanguageSubmission>? waiter))
        {
            return await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GameLanguageSubmission? sub = await GetSubmissionAsync(submissionId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");

            if (sub.Status != SubmissionStatus.Compiling)
            {
                return sub;
            }

            await Task.Delay(35, cancellationToken).ConfigureAwait(false);
        }
    }
}
