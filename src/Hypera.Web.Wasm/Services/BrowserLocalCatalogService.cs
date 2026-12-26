using Hypera.Configuration;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

public sealed class BrowserLocalCatalogService(
    BrowserLocalStateStore stateStore,
    BrowserStorageBridge bridge,
    IPackagePipelineService pipelineService) : IAppCatalogService
{
    public Task<IReadOnlyList<GameApp>> ListVisibleAppsAsync(
        Guid? viewerUserId,
        bool includeUnlisted = false,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<IReadOnlyList<GameApp>>(doc =>
            doc.Apps
                .Where(a => includeUnlisted || !a.IsUnlistedOrDeleted)
                .OrderByDescending(a => a.UpdatedAtUtc)
                .Select(a => BrowserLocalStateStore.HydrateApp(doc, a))
                .ToList(),
            cancellationToken);

    public Task<GameApp?> GetAppDetailAsync(
        Guid appId,
        Guid? viewerUserId,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<GameApp?>(doc =>
        {
            AppRecord? rec = doc.Apps.FirstOrDefault(a => a.Id == appId);
            return rec is null ? null : BrowserLocalStateStore.HydrateApp(doc, rec);
        }, cancellationToken);

    public Task<bool> CanAccessAppAsync(
        Guid appId,
        Guid? viewerUserId,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync(doc => doc.Apps.Any(a => a.Id == appId), cancellationToken);

    public Task<GameApp> CreateAppAsync(
        Guid creatorUserId,
        string title,
        string summary = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return stateStore.MutateAsync(doc =>
        {
            DateTime now = DateTime.UtcNow;
            var rec = new AppRecord
            {
                Id = Guid.NewGuid(),
                Title = title.Trim(),
                Summary = summary?.Trim() ?? string.Empty,
                CreatedByUserId = creatorUserId == Guid.Empty ? doc.LocalAdmin.Id : creatorUserId,
                IsPublicPool = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };
            doc.Apps.Add(rec);
            return BrowserLocalStateStore.HydrateApp(doc, rec);
        }, cancellationToken);
    }

    public Task<GameApp> ForkAppAsync(
        Guid userId,
        Guid sourceAppId,
        Guid sourceVersionId,
        string sourceLanguageCode,
        string newTitle,
        string summary = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newTitle);
        return stateStore.MutateAsync(doc =>
        {
            DateTime now = DateTime.UtcNow;
            var rec = new AppRecord
            {
                Id = Guid.NewGuid(),
                Title = newTitle.Trim(),
                Summary = summary?.Trim() ?? string.Empty,
                CreatedByUserId = userId == Guid.Empty ? doc.LocalAdmin.Id : userId,
                IsPublicPool = true,
                ForkedFromAppId = sourceAppId,
                ForkedFromVersionId = sourceVersionId,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };
            doc.Apps.Add(rec);
            return BrowserLocalStateStore.HydrateApp(doc, rec);
        }, cancellationToken);
    }

    public async Task<ForkAppResult> ForkAppWithPackageAsync(
        Guid userId,
        Guid sourceAppId,
        Guid sourceVersionId,
        string newTitle,
        string summary,
        string initialVersionLabel,
        string initialLanguageCode,
        bool allowSourceDownload,
        Stream zipArchiveStream,
        string initialChangelog = "",
        long? declaredByteLength = null,
        CompilerOptionsOverride? compilerOptions = null,
        CancellationToken cancellationToken = default)
    {
        GameApp app = await ForkAppAsync(userId, sourceAppId, sourceVersionId, initialLanguageCode, newTitle, summary, cancellationToken);
        GameVersion version = await InsertVersionAsync(userId, app.Id, initialVersionLabel, initialChangelog, VersionInsertPosition.NewestHead, null, cancellationToken);
        GameLanguageSubmission sub = await pipelineService.SubmitZipPackageAsync(
            new PackageUploadRequest(
                VersionId: version.Id,
                LanguageCode: initialLanguageCode,
                UploadedByUserId: userId,
                AllowSourceDownload: allowSourceDownload,
                ZipArchiveStream: zipArchiveStream,
                DeclaredByteLength: declaredByteLength,
                CompilerOptions: compilerOptions),
            cancellationToken);
        return new ForkAppResult(app, version, sub);
    }

    public Task<GameApp> UpdateAppMetadataAsync(
        Guid actorUserId,
        Guid appId,
        string title,
        string summary,
        bool isUnlistedOrDeleted = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return stateStore.MutateAsync(doc =>
        {
            AppRecord rec = doc.Apps.FirstOrDefault(a => a.Id == appId)
                ?? throw new KeyNotFoundException($"App '{appId}' was not found.");
            rec.Title = title.Trim();
            rec.Summary = summary?.Trim() ?? string.Empty;
            rec.IsUnlistedOrDeleted = isUnlistedOrDeleted;
            rec.UpdatedAtUtc = DateTime.UtcNow;
            return BrowserLocalStateStore.HydrateApp(doc, rec);
        }, cancellationToken);
    }

    public Task<GameVersion> InsertVersionAsync(
        Guid creatorUserId,
        Guid appId,
        string versionLabel,
        string changelog = "",
        VersionInsertPosition position = VersionInsertPosition.NewestHead,
        Guid? targetVersionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionLabel);
        return stateStore.MutateAsync(doc =>
        {
            AppRecord app = doc.Apps.FirstOrDefault(a => a.Id == appId)
                ?? throw new KeyNotFoundException($"App '{appId}' was not found.");

            List<VersionRecord> ordered = doc.Versions
                .Where(v => v.AppId == appId)
                .OrderBy(v => v.OrderIndex)
                .ToList();

            var created = new VersionRecord
            {
                Id = Guid.NewGuid(),
                AppId = appId,
                VersionLabel = versionLabel.Trim(),
                Changelog = changelog?.Trim() ?? string.Empty,
                CreatedByUserId = creatorUserId == Guid.Empty ? doc.LocalAdmin.Id : creatorUserId,
                CreatedAtUtc = DateTime.UtcNow,
            };

            int insertIdx = ordered.Count;
            if (position == VersionInsertPosition.BeforeTarget && targetVersionId.HasValue)
            {
                int targetIdx = ordered.FindIndex(v => v.Id == targetVersionId.Value);
                if (targetIdx >= 0) insertIdx = targetIdx;
            }
            else if (position == VersionInsertPosition.AfterTarget && targetVersionId.HasValue)
            {
                int targetIdx = ordered.FindIndex(v => v.Id == targetVersionId.Value);
                if (targetIdx >= 0) insertIdx = targetIdx + 1;
            }

            ordered.Insert(insertIdx, created);
            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].OrderIndex = i;
            }

            doc.Versions.Add(created);
            app.UpdatedAtUtc = DateTime.UtcNow;

            GameApp hydrated = BrowserLocalStateStore.HydrateApp(doc, app);
            return hydrated.Versions.First(v => v.Id == created.Id);
        }, cancellationToken);
    }

    public Task ReorderVersionsAsync(
        Guid actorUserId,
        Guid appId,
        IReadOnlyList<Guid> versionIdsOldestToNewest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(versionIdsOldestToNewest);
        return stateStore.MutateAsync(doc =>
        {
            Dictionary<Guid, VersionRecord> map = doc.Versions
                .Where(v => v.AppId == appId)
                .ToDictionary(v => v.Id);
            int idx = 0;
            foreach (Guid id in versionIdsOldestToNewest)
            {
                if (map.TryGetValue(id, out VersionRecord? vr))
                {
                    vr.OrderIndex = idx++;
                }
            }

            foreach (VersionRecord remaining in map.Values.Where(v => !versionIdsOldestToNewest.Contains(v.Id)).OrderBy(v => v.OrderIndex))
            {
                remaining.OrderIndex = idx++;
            }

            AppRecord? app = doc.Apps.FirstOrDefault(a => a.Id == appId);
            if (app is not null)
            {
                app.UpdatedAtUtc = DateTime.UtcNow;
            }
        }, cancellationToken);
    }

    public async Task DeleteAppAsync(Guid actorUserId, Guid appId, CancellationToken cancellationToken = default)
    {
        List<string> packageKeys = await stateStore.MutateAsync(doc =>
        {
            HashSet<Guid> verIds = doc.Versions.Where(v => v.AppId == appId).Select(v => v.Id).ToHashSet();
            List<string> keys = [];
            foreach (SubmissionRecord s in doc.Submissions.Where(s => verIds.Contains(s.VersionId)))
            {
                if (!string.IsNullOrWhiteSpace(s.HepStoragePath)) keys.Add(s.HepStoragePath);
                if (!string.IsNullOrWhiteSpace(s.SourceZipStoragePath)) keys.Add(s.SourceZipStoragePath);
            }

            doc.Submissions.RemoveAll(s => verIds.Contains(s.VersionId));
            doc.Variants.RemoveAll(v => verIds.Contains(v.VersionId));
            doc.Versions.RemoveAll(v => v.AppId == appId);
            doc.LaunchStates.RemoveAll(l => l.AppId == appId);
            doc.Apps.RemoveAll(a => a.Id == appId);
            return keys;
        }, cancellationToken);

        foreach (string key in packageKeys.Distinct(StringComparer.Ordinal))
        {
            await bridge.DeletePackageBytesAsync(key, cancellationToken);
        }

        await bridge.ClearAppSavesAsync(appId, cancellationToken);
    }

    public async Task DeleteVersionAsync(Guid actorUserId, Guid versionId, CancellationToken cancellationToken = default)
    {
        List<string> packageKeys = await stateStore.MutateAsync(doc =>
        {
            VersionRecord? target = doc.Versions.FirstOrDefault(v => v.Id == versionId);
            if (target is null)
            {
                return [];
            }

            List<string> keys = [];
            foreach (SubmissionRecord s in doc.Submissions.Where(s => s.VersionId == versionId))
            {
                if (!string.IsNullOrWhiteSpace(s.HepStoragePath)) keys.Add(s.HepStoragePath);
                if (!string.IsNullOrWhiteSpace(s.SourceZipStoragePath)) keys.Add(s.SourceZipStoragePath);
            }

            doc.Submissions.RemoveAll(s => s.VersionId == versionId);
            doc.Variants.RemoveAll(v => v.VersionId == versionId);
            doc.Versions.Remove(target);

            List<VersionRecord> remaining = doc.Versions
                .Where(v => v.AppId == target.AppId)
                .OrderBy(v => v.OrderIndex)
                .ToList();
            for (int i = 0; i < remaining.Count; i++)
            {
                remaining[i].OrderIndex = i;
            }

            return keys;
        }, cancellationToken);

        foreach (string key in packageKeys.Distinct(StringComparer.Ordinal))
        {
            await bridge.DeletePackageBytesAsync(key, cancellationToken);
        }
    }
}
