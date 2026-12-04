using System.Globalization;
using Hypera.Persistence;
using Microsoft.JSInterop;

namespace Hypera.Web.UI.Services;

/// <summary>
/// Browser-backed 10-slot Save State client storing raw <c>.hss</c> binary blobs in IndexedDB
/// (<c>hypera_savestates</c> / store <c>slots</c> keyed by <c>[userId, appId, slot]</c>) and
/// transferring payloads directly via HTTP <c>fetch</c> against <c>/api/sessions/{sessionId}/savestate</c>
/// so multi-megabyte snapshots never traverse SignalR JSInterop.
/// </summary>
public sealed class WebIndexedDbSaveStateClient : IPlayStageSaveStateClient, IAsyncDisposable
{
    private const string ModulePath = "./_content/Hypera.Web.UI/hyperaSaveStates.js";

    private readonly IJSRuntime _js;
    private readonly SemaphoreSlim _moduleGate = new(1, 1);
    private IJSObjectReference? _module;
    private bool _disposed;

    public WebIndexedDbSaveStateClient(IJSRuntime js)
    {
        _js = js;
    }

    public bool UseDesktopHotkeys => false;

    public async Task<int> GetActiveSlotAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        IJSObjectReference module = await GetModuleAsync(cancellationToken);
        int raw = await module.InvokeAsync<int>(
            "getActiveSlot",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D"),
            IPlayStageSaveStateClient.SlotCount);
        return IPlayStageSaveStateClient.NormalizeSlotIndex(raw);
    }

    public async Task SetActiveSlotAsync(
        Guid userId,
        Guid appId,
        int slotIndex,
        CancellationToken cancellationToken = default)
    {
        IJSObjectReference module = await GetModuleAsync(cancellationToken);
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        _ = await module.InvokeAsync<int>(
            "setActiveSlot",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D"),
            normalized,
            IPlayStageSaveStateClient.SlotCount);
    }

    public async Task<IReadOnlyList<PlayStageSaveStateSlot>> ListSlotsAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        IJSObjectReference module = await GetModuleAsync(cancellationToken);
        JsSlotDto[]? raw = await module.InvokeAsync<JsSlotDto[]>(
            "listSlots",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D"),
            IPlayStageSaveStateClient.SlotCount);

        var result = new PlayStageSaveStateSlot[IPlayStageSaveStateClient.SlotCount];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new PlayStageSaveStateSlot(i, Exists: false);
        }

        if (raw is not null)
        {
            foreach (JsSlotDto dto in raw)
            {
                if (dto.SlotIndex >= 0 && dto.SlotIndex < result.Length)
                {
                    result[dto.SlotIndex] = ToSlot(dto);
                }
            }
        }

        return result;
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
        IJSObjectReference module = await GetModuleAsync(cancellationToken);
        JsSaveResultDto raw = await module.InvokeAsync<JsSaveResultDto>(
            "saveFromSession",
            cancellationToken,
            sessionId.ToString("D"),
            userId.ToString("D"),
            appId.ToString("D"),
            normalized,
            summary);

        return new PlayStageSaveStateSaveResult(
            Succeeded: raw.Succeeded,
            SlotIndex: normalized,
            SlotInfo: raw.SlotInfo is not null ? ToSlot(raw.SlotInfo) : null,
            ErrorMessage: raw.ErrorMessage);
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
        IJSObjectReference module = await GetModuleAsync(cancellationToken);
        JsLoadResultDto raw = await module.InvokeAsync<JsLoadResultDto>(
            "loadToSession",
            cancellationToken,
            sessionId.ToString("D"),
            userId.ToString("D"),
            appId.ToString("D"),
            normalized,
            pushUndo);

        SaveStateRestoreFailureReason reason = ParseFailureReason(raw.FailureKind, raw.IsFingerprintMismatch);
        bool isMismatch = raw.IsFingerprintMismatch || reason == SaveStateRestoreFailureReason.ModuleFingerprintMismatch;

        return new PlayStageSaveStateLoadResult(
            Succeeded: raw.Succeeded,
            SlotIndex: normalized,
            WasEmpty: raw.WasEmpty,
            IsFingerprintMismatch: isMismatch,
            FailureReason: reason,
            FrameSequence: raw.FrameSequence,
            ErrorMessage: raw.ErrorMessage);
    }

    public async Task<bool> DeleteSlotAsync(
        Guid userId,
        Guid appId,
        int slotIndex,
        CancellationToken cancellationToken = default)
    {
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        IJSObjectReference module = await GetModuleAsync(cancellationToken);
        return await module.InvokeAsync<bool>(
            "deleteSlot",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D"),
            normalized);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IJSObjectReference? module = _module;
        _module = null;
        if (module is not null)
        {
            try
            {
                await module.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // Circuit already disconnected
            }
            catch (TaskCanceledException)
            {
                // Circuit shutting down
            }
            catch (ObjectDisposedException)
            {
                // Already disposed
            }
        }

        _moduleGate.Dispose();
    }

    private async Task<IJSObjectReference> GetModuleAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_module is not null)
        {
            return _module;
        }

        await _moduleGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _module ??= await _js.InvokeAsync<IJSObjectReference>("import", cancellationToken, ModulePath);
            return _module;
        }
        finally
        {
            _moduleGate.Release();
        }
    }

    private static PlayStageSaveStateSlot ToSlot(JsSlotDto dto)
    {
        DateTimeOffset? savedAt = null;
        if (!string.IsNullOrWhiteSpace(dto.SavedAtUtc) &&
            DateTimeOffset.TryParse(
                dto.SavedAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsed))
        {
            savedAt = parsed;
        }

        return new PlayStageSaveStateSlot(
            SlotIndex: dto.SlotIndex,
            Exists: dto.Exists,
            SavedAtUtc: savedAt,
            Summary: dto.Summary,
            StoredBytes: dto.StoredBytes,
            GameKey: dto.GameKey,
            ModuleFingerprint: dto.ModuleFingerprint,
            IsCorrupt: dto.IsCorrupt,
            ErrorMessage: dto.ErrorMessage);
    }

    private static SaveStateRestoreFailureReason ParseFailureReason(string? failureKind, bool isFingerprintMismatch)
    {
        if (isFingerprintMismatch)
        {
            return SaveStateRestoreFailureReason.ModuleFingerprintMismatch;
        }

        if (!string.IsNullOrWhiteSpace(failureKind) &&
            Enum.TryParse<SaveStateRestoreFailureReason>(failureKind, ignoreCase: true, out SaveStateRestoreFailureReason parsed))
        {
            return parsed;
        }

        return SaveStateRestoreFailureReason.None;
    }

    private sealed class JsSlotDto
    {
        public int SlotIndex { get; set; }
        public bool Exists { get; set; }
        public string? SavedAtUtc { get; set; }
        public string? Summary { get; set; }
        public long StoredBytes { get; set; }
        public string? GameKey { get; set; }
        public string? ModuleFingerprint { get; set; }
        public bool IsCorrupt { get; set; }
        public string? ErrorMessage { get; set; }
    }

    private sealed class JsSaveResultDto
    {
        public bool Succeeded { get; set; }
        public int SlotIndex { get; set; }
        public JsSlotDto? SlotInfo { get; set; }
        public string? ErrorMessage { get; set; }
    }

    private sealed class JsLoadResultDto
    {
        public bool Succeeded { get; set; }
        public int SlotIndex { get; set; }
        public bool WasEmpty { get; set; }
        public bool IsFingerprintMismatch { get; set; }
        public string? FailureKind { get; set; }
        public long FrameSequence { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
