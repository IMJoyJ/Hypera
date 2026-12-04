using System.Globalization;
using System.Text;
using Hypera.Persistence;
using Hypera.Runtime;

namespace Hypera.Standalone;

public enum StandaloneSaveStateActionStatus : byte
{
    Saved = 0,
    Loaded = 1,
    SlotSwitched = 2,
    SlotEmpty = 3,
    ModuleFingerprintMismatch = 4,
    CorruptSlot = 5,
    Failed = 6,
}

public sealed record StandaloneSaveStateActionResult(
    bool Succeeded,
    StandaloneSaveStateActionStatus Status,
    int SlotIndex,
    string Message,
    SaveStateMetadata? Metadata = null,
    long StoredBytes = 0,
    SaveStateRestoreFailureReason FailureReason = SaveStateRestoreFailureReason.None);

/// <summary>
/// Headless, UI-independent RetroArch-style 10-slot Save State orchestrator for <c>Hypera.Standalone</c>.
/// Isolates slots per game under <c>&lt;saveRoot&gt;/savestates/&lt;gameKey&gt;/slot_{0..9}.hss</c>,
/// persists per-game active slot selection in <c>active_slot.txt</c>, and exposes deterministic
/// save/load/slot-cycle operations for both <c>MainForm</c> and headless tests.
/// </summary>
public sealed class StandaloneSaveStateController
{
    public const int SlotCount = ISaveStateSlotStore.DefaultSlotCount;
    public const string ActiveSlotFileName = "active_slot.txt";

    private readonly DiskSaveStateSlotStore _slotStore;
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    public StandaloneSaveStateController(EmueraEngine engine, string saveRoot)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveRoot);

        Engine = engine;
        SaveRoot = Path.GetFullPath(saveRoot);
        GameKey = engine.ComputeGameKey();
        _slotStore = new DiskSaveStateSlotStore(SaveRoot);

        string slot0Path = _slotStore.GetSlotFilePath(GameKey, 0);
        GameSaveStateDirectory = Path.GetDirectoryName(slot0Path)
            ?? throw new InvalidOperationException("Failed to resolve per-game save state directory.");
        ActiveSlotFilePath = Path.Combine(GameSaveStateDirectory, ActiveSlotFileName);
        ActiveSlot = ReadPersistedActiveSlot(ActiveSlotFilePath);
    }

    public EmueraEngine Engine { get; }
    public string SaveRoot { get; }
    public string GameKey { get; }
    public string GameSaveStateDirectory { get; }
    public string ActiveSlotFilePath { get; }
    public DiskSaveStateSlotStore SlotStore => _slotStore;
    public int ActiveSlot { get; private set; }

    public StandaloneSaveStateActionResult SelectPreviousSlot()
    {
        int next = (ActiveSlot + SlotCount - 1) % SlotCount;
        return SelectSlot(next);
    }

    public StandaloneSaveStateActionResult SelectNextSlot()
    {
        int next = (ActiveSlot + 1) % SlotCount;
        return SelectSlot(next);
    }

    public StandaloneSaveStateActionResult SelectSlot(int slot)
    {
        ValidateSlotIndex(slot);
        ActiveSlot = slot;
        TryPersistActiveSlot(ActiveSlotFilePath, GameSaveStateDirectory, slot);
        return new StandaloneSaveStateActionResult(
            Succeeded: true,
            Status: StandaloneSaveStateActionStatus.SlotSwitched,
            SlotIndex: slot,
            Message: $"Save state slot {slot} selected.");
    }

    public Task<IReadOnlyList<SaveStateSlotInfo>> ListSlotsAsync(CancellationToken cancellationToken = default) =>
        _slotStore.ListSlotsAsync(GameKey, SlotCount, cancellationToken);

    public Task<StandaloneSaveStateActionResult> SaveActiveSlotAsync(
        string? summary = null,
        CancellationToken cancellationToken = default) =>
        SaveSlotAsync(ActiveSlot, summary, cancellationToken);

    public async Task<StandaloneSaveStateActionResult> SaveSlotAsync(
        int slot,
        string? summary = null,
        CancellationToken cancellationToken = default)
    {
        ValidateSlotIndex(slot);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            byte[] hssBytes;
            try
            {
                hssBytes = Engine.ExportSaveState(new SaveStateCaptureOptions
                {
                    Summary = summary,
                });
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                return new StandaloneSaveStateActionResult(
                    Succeeded: false,
                    Status: StandaloneSaveStateActionStatus.Failed,
                    SlotIndex: slot,
                    Message: $"Failed to capture Slot {slot}: {ex.Message}");
            }

            SaveStateCodec.TryPeekMetadata(hssBytes, out SaveStateMetadata? metadata, out _, out _);

            try
            {
                await _slotStore.SaveSlotAsync(GameKey, slot, hssBytes, cancellationToken);
                TryPersistActiveSlot(ActiveSlotFilePath, GameSaveStateDirectory, ActiveSlot);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new StandaloneSaveStateActionResult(
                    Succeeded: false,
                    Status: StandaloneSaveStateActionStatus.Failed,
                    SlotIndex: slot,
                    Message: $"Failed to write Slot {slot}: {ex.Message}",
                    Metadata: metadata);
            }

            return new StandaloneSaveStateActionResult(
                Succeeded: true,
                Status: StandaloneSaveStateActionStatus.Saved,
                SlotIndex: slot,
                Message: BuildSavedMessage(slot, hssBytes.Length, metadata),
                Metadata: metadata,
                StoredBytes: hssBytes.Length);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public Task<StandaloneSaveStateActionResult> LoadActiveSlotAsync(
        bool pushUndoCheckpoint = true,
        CancellationToken cancellationToken = default) =>
        LoadSlotAsync(ActiveSlot, pushUndoCheckpoint, cancellationToken);

    public async Task<StandaloneSaveStateActionResult> LoadSlotAsync(
        int slot,
        bool pushUndoCheckpoint = true,
        CancellationToken cancellationToken = default)
    {
        ValidateSlotIndex(slot);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            byte[]? hssBytes;
            try
            {
                hssBytes = await _slotStore.LoadSlotAsync(GameKey, slot, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new StandaloneSaveStateActionResult(
                    Succeeded: false,
                    Status: StandaloneSaveStateActionStatus.Failed,
                    SlotIndex: slot,
                    Message: $"Failed to read Slot {slot}: {ex.Message}");
            }

            if (hssBytes is null)
            {
                return new StandaloneSaveStateActionResult(
                    Succeeded: false,
                    Status: StandaloneSaveStateActionStatus.SlotEmpty,
                    SlotIndex: slot,
                    Message: $"Slot {slot} is empty.");
            }

            SaveStateRestoreResult restore;
            try
            {
                restore = Engine.ImportSaveState(
                    hssBytes,
                    new SaveStateRestoreOptions
                    {
                        PushUndoCheckpoint = pushUndoCheckpoint,
                        RestoreAudio = true,
                    });
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                return new StandaloneSaveStateActionResult(
                    Succeeded: false,
                    Status: StandaloneSaveStateActionStatus.Failed,
                    SlotIndex: slot,
                    Message: $"Failed to restore Slot {slot}: {ex.Message}");
            }

            if (restore.Succeeded)
            {
                return new StandaloneSaveStateActionResult(
                    Succeeded: true,
                    Status: StandaloneSaveStateActionStatus.Loaded,
                    SlotIndex: slot,
                    Message: BuildLoadedMessage(slot, restore.Metadata, Engine.CanUndo && pushUndoCheckpoint),
                    Metadata: restore.Metadata,
                    StoredBytes: hssBytes.Length);
            }

            return MapRestoreFailure(slot, hssBytes.Length, restore);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public Task<bool> DeleteSlotAsync(int slot, CancellationToken cancellationToken = default)
    {
        ValidateSlotIndex(slot);
        return _slotStore.DeleteSlotAsync(GameKey, slot, cancellationToken);
    }

    public string GetSlotFilePath(int slot)
    {
        ValidateSlotIndex(slot);
        return _slotStore.GetSlotFilePath(GameKey, slot);
    }

    public static string FormatSlotBadge(int slot) =>
        string.Create(CultureInfo.InvariantCulture, $"Slot {slot}");

    public static string FormatSlotMenuText(SaveStateSlotInfo info, TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(info);

        if (!info.Exists)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Slot {info.SlotIndex} \u2014 (Empty)");
        }

        if (info.IsCorrupt || info.Metadata is null)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Slot {info.SlotIndex} \u2014 (Corrupt)");
        }

        TimeZoneInfo tz = timeZone ?? TimeZoneInfo.Local;
        DateTimeOffset localTime = TimeZoneInfo.ConvertTime(info.Metadata.SavedAtUtc, tz);
        string stamp = localTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string summary = TruncateSummary(info.Metadata.Summary, maxLength: 42);

        return string.IsNullOrEmpty(summary)
            ? string.Create(CultureInfo.InvariantCulture, $"Slot {info.SlotIndex} \u2014 {stamp}")
            : string.Create(CultureInfo.InvariantCulture, $"Slot {info.SlotIndex} \u2014 {stamp} | {summary}");
    }

    private static StandaloneSaveStateActionResult MapRestoreFailure(
        int slot,
        long storedBytes,
        SaveStateRestoreResult restore)
    {
        return restore.FailureReason switch
        {
            SaveStateRestoreFailureReason.ModuleFingerprintMismatch => new StandaloneSaveStateActionResult(
                Succeeded: false,
                Status: StandaloneSaveStateActionStatus.ModuleFingerprintMismatch,
                SlotIndex: slot,
                Message: $"Slot {slot} rejected: game scripts changed since this save state was created (module fingerprint mismatch).",
                Metadata: restore.Metadata,
                StoredBytes: storedBytes,
                FailureReason: restore.FailureReason),

            SaveStateRestoreFailureReason.InvalidFormat or
            SaveStateRestoreFailureReason.UnsupportedFormatVersion or
            SaveStateRestoreFailureReason.CorruptPayload or
            SaveStateRestoreFailureReason.InvalidState => new StandaloneSaveStateActionResult(
                Succeeded: false,
                Status: StandaloneSaveStateActionStatus.CorruptSlot,
                SlotIndex: slot,
                Message: $"Slot {slot} could not be loaded (corrupt or incompatible .hss): {restore.ErrorMessage ?? restore.FailureReason.ToString()}",
                Metadata: restore.Metadata,
                StoredBytes: storedBytes,
                FailureReason: restore.FailureReason),

            _ => new StandaloneSaveStateActionResult(
                Succeeded: false,
                Status: StandaloneSaveStateActionStatus.Failed,
                SlotIndex: slot,
                Message: $"Slot {slot} load failed: {restore.ErrorMessage ?? restore.FailureReason.ToString()}",
                Metadata: restore.Metadata,
                StoredBytes: storedBytes,
                FailureReason: restore.FailureReason),
        };
    }

    private static string BuildSavedMessage(int slot, long storedBytes, SaveStateMetadata? metadata)
    {
        string sizeText = FormatByteSize(storedBytes);
        string summary = TruncateSummary(metadata?.Summary, maxLength: 36);
        return string.IsNullOrEmpty(summary)
            ? string.Create(CultureInfo.InvariantCulture, $"Saved Slot {slot} ({sizeText})")
            : string.Create(CultureInfo.InvariantCulture, $"Saved Slot {slot} ({sizeText}) \u2014 {summary}");
    }

    private static string BuildLoadedMessage(int slot, SaveStateMetadata? metadata, bool undoAvailable)
    {
        string summary = TruncateSummary(metadata?.Summary, maxLength: 36);
        string undoHint = undoAvailable ? " [Ctrl+Z to Undo]" : string.Empty;
        return string.IsNullOrEmpty(summary)
            ? string.Create(CultureInfo.InvariantCulture, $"Loaded Slot {slot}{undoHint}")
            : string.Create(CultureInfo.InvariantCulture, $"Loaded Slot {slot} \u2014 {summary}{undoHint}");
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:0.0} MB");
        }

        if (bytes >= 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.0} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    private static string TruncateSummary(string? summary, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return string.Empty;
        }

        string singleLine = summary.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= maxLength
            ? singleLine
            : string.Concat(singleLine.AsSpan(0, Math.Max(1, maxLength - 1)).TrimEnd(), "\u2026");
    }

    private static void ValidateSlotIndex(int slot)
    {
        if ((uint)slot >= (uint)SlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, $"Save state slot must be between 0 and {SlotCount - 1}.");
        }
    }

    private static int ReadPersistedActiveSlot(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return 0;
            }

            string text = File.ReadAllText(filePath, Encoding.UTF8).Trim();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                (uint)parsed < (uint)SlotCount)
            {
                return parsed;
            }
        }
        catch
        {
            // Ignore unreadable or corrupt active_slot.txt and default to slot 0.
        }

        return 0;
    }

    private static void TryPersistActiveSlot(string filePath, string gameDir, int slot)
    {
        try
        {
            Directory.CreateDirectory(gameDir);
            string tempPath = Path.Combine(gameDir, $"{ActiveSlotFileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tempPath, slot.ToString(CultureInfo.InvariantCulture), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
            // Best-effort persistence: never disrupt gameplay if the save directory is temporarily read-only.
        }
    }
}
