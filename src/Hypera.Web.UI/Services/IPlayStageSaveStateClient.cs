using Hypera.Persistence;

namespace Hypera.Web.UI.Services;

/// <summary>
/// Lightweight slot metadata returned by <see cref="IPlayStageSaveStateClient.ListSlotsAsync"/>
/// for rendering the 10-slot Save State selector without loading multi-megabyte <c>.hss</c> payloads.
/// </summary>
public sealed record PlayStageSaveStateSlot(
    int SlotIndex,
    bool Exists,
    DateTimeOffset? SavedAtUtc = null,
    string? Summary = null,
    long StoredBytes = 0,
    string? GameKey = null,
    string? ModuleFingerprint = null,
    bool IsCorrupt = false,
    string? ErrorMessage = null);

/// <summary>
/// Result of exporting a live session snapshot into a specific save-state slot.
/// </summary>
public sealed record PlayStageSaveStateSaveResult(
    bool Succeeded,
    int SlotIndex,
    PlayStageSaveStateSlot? SlotInfo = null,
    string? ErrorMessage = null);

/// <summary>
/// Result of loading a save-state slot into a live session.
/// </summary>
public sealed record PlayStageSaveStateLoadResult(
    bool Succeeded,
    int SlotIndex,
    bool WasEmpty = false,
    bool IsFingerprintMismatch = false,
    SaveStateRestoreFailureReason FailureReason = SaveStateRestoreFailureReason.None,
    long FrameSequence = 0,
    string? ErrorMessage = null);

/// <summary>
/// Host-specific 10-slot (<c>0..9</c>) per-game Save State client used by <c>PlayStage</c>.
/// Web hosts store <c>.hss</c> blobs in browser IndexedDB transferred directly via HTTP <c>fetch</c>;
/// MAUI hosts store <c>.hss</c> files on local disk via <see cref="DiskSaveStateSlotStore"/> and in-process session calls.
/// </summary>
public interface IPlayStageSaveStateClient
{
    public const int SlotCount = ISaveStateSlotStore.DefaultSlotCount;

    /// <summary>
    /// When <see langword="true"/> (native MAUI host), uses RetroArch desktop shortcuts
    /// (<c>F2</c>/<c>F4</c>/<c>F6</c>/<c>F7</c>).
    /// When <see langword="false"/> (browser host), uses zero-browser-conflict shortcuts
    /// (<c>Alt+Shift+S</c>/<c>Alt+Shift+L</c>/<c>Alt+Shift+[</c>/<c>Alt+Shift+]</c>).
    /// </summary>
    bool UseDesktopHotkeys { get; }

    Task<int> GetActiveSlotAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default);

    Task SetActiveSlotAsync(
        Guid userId,
        Guid appId,
        int slotIndex,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlayStageSaveStateSlot>> ListSlotsAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default);

    Task<PlayStageSaveStateSaveResult> SaveSlotAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        int slotIndex,
        string? summary = null,
        CancellationToken cancellationToken = default);

    Task<PlayStageSaveStateLoadResult> LoadSlotAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        int slotIndex,
        bool pushUndo = true,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteSlotAsync(
        Guid userId,
        Guid appId,
        int slotIndex,
        CancellationToken cancellationToken = default);

    public static int NormalizeSlotIndex(int slotIndex)
    {
        int normalized = slotIndex % SlotCount;
        return normalized < 0 ? normalized + SlotCount : normalized;
    }
}
