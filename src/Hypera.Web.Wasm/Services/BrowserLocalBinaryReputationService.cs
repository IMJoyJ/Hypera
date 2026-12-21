using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

public sealed class BrowserLocalBinaryReputationService(BrowserLocalStateStore stateStore) : IBinaryReputationService
{
    public Task<IReadOnlyList<BinaryInspectionItem>> EvaluateSubmissionBinariesAsync(
        Guid submissionId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BinaryInspectionItem>>([]);

    public Task<BinaryHashReputation> SetReputationAsync(
        Guid adminUserId,
        string sha256Hex,
        long byteSize,
        BinaryReputationStatus status,
        string sampleFileName,
        string reasonNote = "",
        CancellationToken cancellationToken = default)
    {
        string normalized = (sha256Hex ?? string.Empty).Trim().ToLowerInvariant();
        return stateStore.MutateAsync(doc =>
        {
            ReputationRecord? rec = doc.Reputations.FirstOrDefault(r =>
                string.Equals(r.Sha256Hex, normalized, StringComparison.OrdinalIgnoreCase) &&
                r.ByteSize == byteSize);
            if (rec is null)
            {
                rec = new ReputationRecord
                {
                    Id = Guid.NewGuid(),
                    Sha256Hex = normalized,
                    ByteSize = byteSize,
                };
                doc.Reputations.Add(rec);
            }

            rec.ReputationStatus = status;
            rec.SampleFileName = sampleFileName ?? string.Empty;
            rec.ReasonNote = reasonNote ?? string.Empty;
            rec.UpdatedByUserId = adminUserId;
            rec.UpdatedAtUtc = DateTime.UtcNow;
            return ToEntity(rec);
        }, cancellationToken);
    }

    public Task<bool> RemoveReputationAsync(
        Guid adminUserId,
        string sha256Hex,
        long byteSize,
        CancellationToken cancellationToken = default)
    {
        string normalized = (sha256Hex ?? string.Empty).Trim().ToLowerInvariant();
        return stateStore.MutateAsync(doc =>
            doc.Reputations.RemoveAll(r =>
                string.Equals(r.Sha256Hex, normalized, StringComparison.OrdinalIgnoreCase) &&
                r.ByteSize == byteSize) > 0,
            cancellationToken);
    }

    public Task<IReadOnlyList<BinaryHashReputation>> ListReputationsAsync(
        BinaryReputationStatus? filterStatus = null,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<IReadOnlyList<BinaryHashReputation>>(doc =>
            doc.Reputations
                .Where(r => !filterStatus.HasValue || r.ReputationStatus == filterStatus.Value)
                .OrderByDescending(r => r.UpdatedAtUtc)
                .Select(ToEntity)
                .ToList(),
            cancellationToken);

    private static BinaryHashReputation ToEntity(ReputationRecord r) =>
        new()
        {
            Id = r.Id,
            Sha256Hex = r.Sha256Hex,
            ByteSize = r.ByteSize,
            ReputationStatus = r.ReputationStatus,
            SampleFileName = r.SampleFileName,
            ReasonNote = r.ReasonNote,
            UpdatedByUserId = r.UpdatedByUserId,
            UpdatedAtUtc = r.UpdatedAtUtc,
        };
}
