using System.Globalization;
using Hypera.Persistence;
using Hypera.Platform.Services;
using Hypera.Web.UI.Services;

namespace Hypera.Maui.Services;

/// <summary>
/// Local-disk 10-slot Save State client for <c>Hypera.Maui</c> backed by <see cref="DiskSaveStateSlotStore"/>
/// and direct in-process <see cref="IRuntimeSessionManager"/> export/import calls (zero HTTP overhead).
/// Stores slots under <c>&lt;AppData&gt;/savestates/app_&lt;id&gt;/slot_{0..9}.hss</c> and remembers the
/// active slot per game in <c>&lt;AppData&gt;/savestates/app_&lt;id&gt;/active_slot.txt</c>.
/// </summary>
public sealed class MauiDiskSaveStateClient : IPlayStageSaveStateClient
{
    private const string ActiveSlotFileName = "active_slot.txt";

    private readonly IRuntimeSessionManager _sessionManager;
    private readonly DiskSaveStateSlotStore _store;
    private readonly SemaphoreSlim _activeSlotGate = new(1, 1);

    public MauiDiskSaveStateClient(IRuntimeSessionManager sessionManager)
    {
        ArgumentNullException.ThrowIfNull(sessionManager);
        _sessionManager = sessionManager;

        // DiskSaveStateSlotStore internally appends "savestates" to its rootDirectory,
        // so passing FileSystem.AppDataDirectory roots slot files at <AppData>/savestates/app_<id>/.
        _store = new DiskSaveStateSlotStore(FileSystem.AppDataDirectory, IPlayStageSaveStateClient.SlotCount);
    }

    public bool UseDesktopHotkeys => true;

    public async Task<int> GetActiveSlotAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        string path = ResolveActiveSlotPath(appId);
        await _activeSlotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return 0;
            }

            string text = (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).Trim();
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot)
                ? IPlayStageSaveStateClient.NormalizeSlotIndex(slot)
                : 0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
        finally
        {
            _activeSlotGate.Release();
        }
    }

    public async Task SetActiveSlotAsync(
        Guid userId,
        Guid appId,
        int slotIndex,
        CancellationToken cancellationToken = default)
    {
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        string gameDir = ResolveGameDirectory(appId);
        string targetPath = Path.Combine(gameDir, ActiveSlotFileName);

        await _activeSlotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(gameDir);
            string tempPath = Path.Combine(gameDir, $"{ActiveSlotFileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(
                    tempPath,
                    normalized.ToString(CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                TryDeleteQuietly(tempPath);
                throw;
            }
        }
        finally
        {
            _activeSlotGate.Release();
        }
    }

    public async Task<IReadOnlyList<PlayStageSaveStateSlot>> ListSlotsAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        string gameKey = FormatGameKey(appId);
        IReadOnlyList<SaveStateSlotInfo> rawSlots = await _store.ListSlotsAsync(
            gameKey,
            IPlayStageSaveStateClient.SlotCount,
            cancellationToken).ConfigureAwait(false);

        var results = new PlayStageSaveStateSlot[rawSlots.Count];
        for (int i = 0; i < rawSlots.Count; i++)
        {
            SaveStateSlotInfo info = rawSlots[i];
            results[i] = new PlayStageSaveStateSlot(
                SlotIndex: info.SlotIndex,
                Exists: info.Exists,
                SavedAtUtc: info.Metadata?.SavedAtUtc,
                Summary: info.Metadata?.Summary,
                StoredBytes: info.StoredBytes,
                GameKey: info.Metadata?.GameKey,
                ModuleFingerprint: info.Metadata?.ModuleFingerprint,
                IsCorrupt: info.IsCorrupt,
                ErrorMessage: info.ErrorMessage);
        }

        return results;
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
        string gameKey = FormatGameKey(appId);
        try
        {
            RuntimeSaveStateExport exported = await _sessionManager.ExportSaveStateAsync(
                sessionId,
                userId,
                summary,
                cancellationToken).ConfigureAwait(false);

            await _store.SaveSlotAsync(
                gameKey,
                normalized,
                exported.HssBytes,
                cancellationToken).ConfigureAwait(false);

            var slotInfo = new PlayStageSaveStateSlot(
                SlotIndex: normalized,
                Exists: true,
                SavedAtUtc: exported.Metadata.SavedAtUtc,
                Summary: exported.Metadata.Summary,
                StoredBytes: exported.HssBytes.Length,
                GameKey: exported.GameKey,
                ModuleFingerprint: exported.Metadata.ModuleFingerprint,
                IsCorrupt: false,
                ErrorMessage: null);

            return new PlayStageSaveStateSaveResult(
                Succeeded: true,
                SlotIndex: normalized,
                SlotInfo: slotInfo);
        }
        catch (Exception ex)
        {
            return new PlayStageSaveStateSaveResult(
                Succeeded: false,
                SlotIndex: normalized,
                ErrorMessage: ex.Message);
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
        string gameKey = FormatGameKey(appId);
        try
        {
            byte[]? hssBytes = await _store.LoadSlotAsync(gameKey, normalized, cancellationToken).ConfigureAwait(false);
            if (hssBytes is null || hssBytes.Length == 0)
            {
                return new PlayStageSaveStateLoadResult(
                    Succeeded: false,
                    SlotIndex: normalized,
                    WasEmpty: true,
                    ErrorMessage: $"Slot {normalized} is empty.");
            }

            RuntimeSaveStateImportResult imported = await _sessionManager.ImportSaveStateAsync(
                sessionId,
                userId,
                hssBytes,
                pushUndo,
                cancellationToken).ConfigureAwait(false);

            if (imported.Succeeded)
            {
                return new PlayStageSaveStateLoadResult(
                    Succeeded: true,
                    SlotIndex: normalized,
                    FrameSequence: imported.Snapshot?.Display.FrameSequence ?? 0);
            }

            bool isMismatch = imported.FailureReason == SaveStateRestoreFailureReason.ModuleFingerprintMismatch;
            return new PlayStageSaveStateLoadResult(
                Succeeded: false,
                SlotIndex: normalized,
                WasEmpty: false,
                IsFingerprintMismatch: isMismatch,
                FailureReason: imported.FailureReason,
                ErrorMessage: imported.ErrorMessage);
        }
        catch (Exception ex)
        {
            return new PlayStageSaveStateLoadResult(
                Succeeded: false,
                SlotIndex: normalized,
                WasEmpty: false,
                ErrorMessage: ex.Message);
        }
    }

    public Task<bool> DeleteSlotAsync(
        Guid userId,
        Guid appId,
        int slotIndex,
        CancellationToken cancellationToken = default)
    {
        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        return _store.DeleteSlotAsync(FormatGameKey(appId), normalized, cancellationToken);
    }

    private static string FormatGameKey(Guid appId) => $"app_{appId:N}";

    private string ResolveGameDirectory(Guid appId) =>
        Path.Combine(_store.SaveStatesRootDirectory, FormatGameKey(appId));

    private string ResolveActiveSlotPath(Guid appId) =>
        Path.Combine(ResolveGameDirectory(appId), ActiveSlotFileName);

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temp-file cleanup failures
        }
    }
}
