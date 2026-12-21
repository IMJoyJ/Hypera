using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Browser-local implementation of <see cref="IVersionResolutionService"/> matching Algorithm β
/// (<see cref="VersionResolutionStrategy.KnownLanguagePriority"/>, <see cref="VersionResolutionStrategy.VersionPriority"/>,
/// and <see cref="VersionResolutionStrategy.AlwaysLastRun"/>).
/// </summary>
public sealed class BrowserLocalVersionResolutionService(BrowserLocalStateStore stateStore) : IVersionResolutionService
{
    public Task<ResolvedLaunchTarget?> ResolveLaunchTargetAsync(
        Guid appId,
        Guid? userId,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<ResolvedLaunchTarget?>(doc =>
        {
            List<Candidate> candidates = CollectPublishedCandidates(doc, appId);
            if (candidates.Count == 0)
            {
                return null;
            }

            AppUser user = BrowserLocalStateStore.CloneUser(doc.LocalAdmin);
            IReadOnlyList<string> known = user.GetKnownLanguages();
            LaunchStateRecord? state = doc.LaunchStates.FirstOrDefault(s => s.AppId == appId);
            Candidate? lastRun = state?.LastRunVersionId is Guid lastVer && !string.IsNullOrWhiteSpace(state.LastRunLanguageCode)
                ? FindCandidate(candidates, lastVer, state.LastRunLanguageCode!)
                : null;

            if (user.VersionStrategy == VersionResolutionStrategy.AlwaysLastRun)
            {
                if (lastRun is not null)
                {
                    return ToTarget(appId, lastRun, isAutoDefault: false);
                }

                Candidate? fallback = ComputeAuto(candidates, user.VersionStrategy, known);
                return fallback is not null ? ToTarget(appId, fallback, isAutoDefault: true) : null;
            }

            Candidate? auto = ComputeAuto(candidates, user.VersionStrategy, known);
            if (auto is null)
            {
                return null;
            }

            if (state is not null && !state.WasFollowingAuto && lastRun is not null)
            {
                bool same = lastRun.VersionId == auto.VersionId &&
                            string.Equals(lastRun.LanguageCode, auto.LanguageCode, StringComparison.OrdinalIgnoreCase);
                return ToTarget(appId, same ? auto : lastRun, isAutoDefault: same);
            }

            return ToTarget(appId, auto, isAutoDefault: true);
        }, cancellationToken);

    public Task<ResolvedLaunchTarget?> ComputeAutoRecommendedTargetAsync(
        Guid appId,
        Guid? userId,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<ResolvedLaunchTarget?>(doc =>
        {
            List<Candidate> candidates = CollectPublishedCandidates(doc, appId);
            if (candidates.Count == 0)
            {
                return null;
            }

            AppUser user = BrowserLocalStateStore.CloneUser(doc.LocalAdmin);
            Candidate? auto = ComputeAuto(candidates, user.VersionStrategy, user.GetKnownLanguages());
            return auto is not null ? ToTarget(appId, auto, isAutoDefault: true) : null;
        }, cancellationToken);

    public Task<UserAppLaunchState> RecordLaunchAsync(
        Guid userId,
        Guid appId,
        Guid launchedVersionId,
        string launchedLanguageCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(launchedLanguageCode);
        return stateStore.MutateAsync(doc =>
        {
            List<Candidate> candidates = CollectPublishedCandidates(doc, appId);
            AppUser user = BrowserLocalStateStore.CloneUser(doc.LocalAdmin);
            Candidate? auto = ComputeAuto(candidates, user.VersionStrategy, user.GetKnownLanguages());
            string lang = launchedLanguageCode.Trim();
            bool following = auto is not null &&
                             auto.VersionId == launchedVersionId &&
                             string.Equals(auto.LanguageCode, lang, StringComparison.OrdinalIgnoreCase);

            LaunchStateRecord? rec = doc.LaunchStates.FirstOrDefault(s => s.AppId == appId);
            DateTime now = DateTime.UtcNow;
            if (rec is null)
            {
                rec = new LaunchStateRecord
                {
                    UserId = doc.LocalAdmin.Id,
                    AppId = appId,
                };
                doc.LaunchStates.Add(rec);
            }

            rec.LastRunVersionId = launchedVersionId;
            rec.LastRunLanguageCode = lang;
            rec.WasFollowingAuto = following;
            rec.UpdatedAtUtc = now;

            return new UserAppLaunchState
            {
                UserId = rec.UserId,
                AppId = rec.AppId,
                LastRunVersionId = rec.LastRunVersionId,
                LastRunLanguageCode = rec.LastRunLanguageCode,
                WasFollowingAuto = rec.WasFollowingAuto,
                UpdatedAtUtc = rec.UpdatedAtUtc,
            };
        }, cancellationToken);
    }

    private sealed record Candidate(
        Guid VersionId,
        string VersionLabel,
        int OrderIndex,
        Guid VariantId,
        Guid SubmissionId,
        string LanguageCode,
        string HepStoragePath);

    private static List<Candidate> CollectPublishedCandidates(BrowserStateDocument doc, Guid appId)
    {
        Dictionary<Guid, VersionRecord> versions = doc.Versions
            .Where(v => v.AppId == appId)
            .ToDictionary(v => v.Id);
        Dictionary<Guid, SubmissionRecord> subs = doc.Submissions.ToDictionary(s => s.Id);

        var list = new List<Candidate>();
        foreach (VariantRecord varRec in doc.Variants)
        {
            if (!versions.TryGetValue(varRec.VersionId, out VersionRecord? ver))
            {
                continue;
            }

            if (varRec.ActiveSubmissionId is Guid subId &&
                subs.TryGetValue(subId, out SubmissionRecord? sub) &&
                sub.Status == SubmissionStatus.Published &&
                !string.IsNullOrWhiteSpace(sub.HepStoragePath))
            {
                list.Add(new Candidate(
                    ver.Id,
                    ver.VersionLabel,
                    ver.OrderIndex,
                    varRec.Id,
                    sub.Id,
                    varRec.LanguageCode,
                    sub.HepStoragePath!));
            }
        }

        return list;
    }

    private static Candidate? FindCandidate(List<Candidate> candidates, Guid versionId, string lang) =>
        candidates.FirstOrDefault(c => c.VersionId == versionId && string.Equals(c.LanguageCode, lang, StringComparison.OrdinalIgnoreCase));

    private static Candidate? ComputeAuto(
        List<Candidate> candidates,
        VersionResolutionStrategy strategy,
        IReadOnlyList<string> knownLanguages)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        if (strategy == VersionResolutionStrategy.KnownLanguagePriority)
        {
            foreach (string lang in knownLanguages)
            {
                Candidate? match = candidates
                    .Where(c => LanguageMatches(c.LanguageCode, lang))
                    .OrderByDescending(c => c.OrderIndex)
                    .FirstOrDefault();
                if (match is not null)
                {
                    return match;
                }
            }
        }

        int maxOrder = candidates.Max(c => c.OrderIndex);
        List<Candidate> newest = candidates.Where(c => c.OrderIndex == maxOrder).ToList();
        foreach (string lang in knownLanguages)
        {
            Candidate? match = newest.FirstOrDefault(c => LanguageMatches(c.LanguageCode, lang));
            if (match is not null)
            {
                return match;
            }
        }

        return newest[0];
    }

    private static bool LanguageMatches(string candidateLang, string preferredLang)
    {
        if (string.Equals(candidateLang, preferredLang, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string cBase = candidateLang.Split('-', '_')[0];
        string pBase = preferredLang.Split('-', '_')[0];
        return cBase.Length > 0 && string.Equals(cBase, pBase, StringComparison.OrdinalIgnoreCase);
    }

    private static ResolvedLaunchTarget ToTarget(Guid appId, Candidate c, bool isAutoDefault) =>
        new(
            AppId: appId,
            VersionId: c.VersionId,
            VersionLabel: c.VersionLabel,
            VersionOrderIndex: c.OrderIndex,
            VariantId: c.VariantId,
            SubmissionId: c.SubmissionId,
            LanguageCode: c.LanguageCode,
            IsAutoDefault: isAutoDefault,
            HepStoragePath: c.HepStoragePath);
}
