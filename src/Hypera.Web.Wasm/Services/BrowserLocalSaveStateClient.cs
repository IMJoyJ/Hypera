using System.Globalization;
using Hypera.Persistence;
using Hypera.Platform.Services;
using Hypera.Web.UI.Services;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Fully offline 10-slot <see cref="IPlayStageSaveStateClient"/> for Blazor WebAssembly.
/// Calls <see cref="IRuntimeSessionManager.ExportSaveStateAsync"/> and <see cref="IRuntimeSessionManager.ImportSaveStateAsync"/>
/// directly in-process and stores <c>.hss</c> binary blobs in browser IndexedDB without any HTTP <c>/api/</c> requests.
/// </summary>
public sealed class BrowserLocalSaveStateClient(
    IRuntimeSessionManager sessionManager,
    BrowserStorageBridge bridge) : IPlayStageSaveStateClient
{
    public bool UseDesktopHotkeys => false;

    public async Task<int> GetActiveSlotAsync(Guid userId, Guid appId, CancellationToken cancellationToken = default)
    {
        string? raw = await bridge.KvGetAsync(BuildActiveSlotKey(userId, appId), cancellationToken);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot)
            ? IPlayStageSaveStateClient.NormalizeSlotIndex(slot)
            : 0;
    }

    public Task SetActiveSlotAsync(Guid userId, Guid appId, int slotIndex, CancellationToken cancellationToken = default)
    {
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        return bridge.KvSetAsync(BuildActiveSlotKey(userId, appId), normalized.ToString(CultureInfo.InvariantCulture), cancellationToken);
    }

    public async Task<IReadOnlyList<PlayStageSaveStateSlot>> ListSlotsAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        JsSaveStateSlotDto[] raw = await bridge.ListSaveStateSlotsAsync(userId, appId, cancellationToken);
        var slots = new PlayStageSaveStateSlot[IPlayStageSaveStateClient.SlotCount];
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i] = new PlayStageSaveStateSlot(i, Exists: false);
        }

        foreach (JsSaveStateSlotDto dto in raw)
        {
            if (dto.SlotIndex >= 0 && dto.SlotIndex < slots.Length)
            {
                DateTimeOffset? savedAt = null;
                if (!string.IsNullOrWhiteSpace(dto.SavedAtUtc) &&
                    DateTimeOffset.TryParse(dto.SavedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
                {
                    savedAt = parsed;
                }

                slots[dto.SlotIndex] = new PlayStageSaveStateSlot(
                    SlotIndex: dto.SlotIndex,
                    Exists: dto.Exists,
                    SavedAtUtc: savedAt,
                    Summary: dto.Summary,
                    StoredBytes: dto.StoredBytes,
                    GameKey: dto.GameKey,
                    ModuleFingerprint: dto.ModuleFingerprint);
            }
        }

        return slots;
    }

    public async Task<PlayStageSaveStateSaveResult> SaveSlotAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        int slotIndex,
        string? summary = null,
        CancellationToken cancellationToken = default)
    {
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        try
        {
            RuntimeSaveStateExport exported = await sessionManager.ExportSaveStateAsync(sessionId, userId, summary, cancellationToken);
            SaveStateMetadata md = exported.Metadata;
            await bridge.PutSaveStateSlotAsync(
                userId,
                appId,
                normalized,
                exported.HssBytes,
                new JsSaveStateSlotMetaDto
                {
                    SavedAtUtc = md.SavedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                    Summary = md.Summary,
                    GameKey = exported.GameKey,
                    ModuleFingerprint = md.ModuleFingerprint,
                },
                cancellationToken);

            var slotInfo = new PlayStageSaveStateSlot(
                SlotIndex: normalized,
                Exists: true,
                SavedAtUtc: md.SavedAtUtc,
                Summary: md.Summary,
                StoredBytes: exported.HssBytes.LongLength,
                GameKey: exported.GameKey,
                ModuleFingerprint: md.ModuleFingerprint);
            return new PlayStageSaveStateSaveResult(true, normalized, slotInfo);
        }
        catch (Exception ex)
        {
            return new PlayStageSaveStateSaveResult(false, normalized, ErrorMessage: ex.Message);
        }
    }

    public async Task<PlayStageSaveStateLoadResult> LoadSlotAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        int slotIndex,
        bool pushUndo = true,
        CancellationToken cancellationToken = default)
    {
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        byte[]? hssBytes = await bridge.GetSaveStateSlotBytesAsync(userId, appId, normalized, cancellationToken);
        if (hssBytes is null || hssBytes.Length == 0)
        {
            return new PlayStageSaveStateLoadResult(false, normalized, WasEmpty: true);
        }

        RuntimeSaveStateImportResult res = await sessionManager.ImportSaveStateAsync(
            sessionId,
            userId,
            hssBytes,
            pushUndo,
            cancellationToken);

        return new PlayStageSaveStateLoadResult(
            Succeeded: res.Succeeded,
            SlotIndex: normalized,
            WasEmpty: false,
            IsFingerprintMismatch: res.FailureReason == SaveStateRestoreFailureReason.ModuleFingerprintMismatch,
            FailureReason: res.FailureReason,
            FrameSequence: res.Snapshot?.Display.FrameSequence ?? 0L,
            ErrorMessage: res.ErrorMessage);
    }

    public Task<bool> DeleteSlotAsync(Guid userId, Guid appId, int slotIndex, CancellationToken cancellationToken = default)
    {
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        return bridge.DeleteSaveStateSlotAsync(userId, appId, normalized, cancellationToken);
    }

    private static string BuildActiveSlotKey(Guid userId, Guid appId) =>
        $"hypera.wasm.activeSlot.{userId:N}.{appId:N}";
}
