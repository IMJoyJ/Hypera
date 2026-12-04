using System.Globalization;
using Hypera.Persistence;
using Hypera.Web.UI.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    private const string SaveStateJsModulePath = "./_content/Hypera.Web.UI/hyperaSaveStates.js";

    private IJSObjectReference? _saveStateJsModule;
    private bool _saveStateHotkeysRegistered;
    private bool _saveStateLoading;
    private bool _saveSlotMenuOpen;
    private Guid _saveStateInitializedAppId;
    private Guid _saveStateInitializedUserId;
    private int _activeSaveSlot;
    private PlayStageSaveStateSlot[] _saveStateSlots = CreateEmptySaveStateSlots();

    private PlayStageSaveStateSlot CurrentSaveStateSlot =>
        _saveStateSlots[IPlayStageSaveStateClient.NormalizeSlotIndex(_activeSaveSlot)];

    private bool HasActiveSaveStateSession => _renderState is not null && _activeSessionId != Guid.Empty;

    private bool CanLoadCurrentSaveSlot => !_busy && HasActiveSaveStateSession && CurrentSaveStateSlot.Exists;

    private string SaveHotkeyLabel => SaveStateClient.UseDesktopHotkeys ? "F2" : "Alt+Shift+S";

    private string LoadHotkeyLabel => SaveStateClient.UseDesktopHotkeys ? "F4" : "Alt+Shift+L";

    private string PrevSlotHotkeyLabel => SaveStateClient.UseDesktopHotkeys ? "F6" : "Alt+Shift+[";

    private string NextSlotHotkeyLabel => SaveStateClient.UseDesktopHotkeys ? "F7" : "Alt+Shift+]";

    private string SlotButtonLabel =>
        CurrentSaveStateSlot.Exists
            ? $"Slot {_activeSaveSlot} •"
            : $"Slot {_activeSaveSlot}";

    private string PrevSlotTooltip =>
        L(
            ja: $"前のステートスロット ({PrevSlotHotkeyLabel})",
            zh: $"上一个即时存档槽位 ({PrevSlotHotkeyLabel})",
            en: $"Previous Save State Slot ({PrevSlotHotkeyLabel})");

    private string NextSlotTooltip =>
        L(
            ja: $"次のステートスロット ({NextSlotHotkeyLabel})",
            zh: $"下一个即时存档槽位 ({NextSlotHotkeyLabel})",
            en: $"Next Save State Slot ({NextSlotHotkeyLabel})");

    private string SlotSelectorTooltip =>
        L(
            ja: $"ステートスロット選択 (現在: Slot {_activeSaveSlot})",
            zh: $"选择即时存档槽位 (当前: Slot {_activeSaveSlot})",
            en: $"Select Save State Slot (Current: Slot {_activeSaveSlot})");

    private string SaveStateTooltip =>
        L(
            ja: $"ステートセーブ: Slot {_activeSaveSlot} ({SaveHotkeyLabel})",
            zh: $"即时存档至 Slot {_activeSaveSlot} ({SaveHotkeyLabel})",
            en: $"Save State to Slot {_activeSaveSlot} ({SaveHotkeyLabel})");

    private string LoadStateTooltip =>
        CurrentSaveStateSlot.Exists
            ? L(
                ja: $"ステートロード: Slot {_activeSaveSlot} ({LoadHotkeyLabel})",
                zh: $"读取即时存档 Slot {_activeSaveSlot} ({LoadHotkeyLabel})",
                en: $"Load State from Slot {_activeSaveSlot} ({LoadHotkeyLabel})")
            : L(
                ja: $"ステートロード: Slot {_activeSaveSlot} は空き ({LoadHotkeyLabel})",
                zh: $"读取即时存档: Slot {_activeSaveSlot} 为空 ({LoadHotkeyLabel})",
                en: $"Load State: Slot {_activeSaveSlot} is empty ({LoadHotkeyLabel})");

    private static PlayStageSaveStateSlot[] CreateEmptySaveStateSlots()
    {
        var slots = new PlayStageSaveStateSlot[IPlayStageSaveStateClient.SlotCount];
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i] = new PlayStageSaveStateSlot(i, Exists: false);
        }

        return slots;
    }

    private async Task EnsureSaveStatesInitializedAfterRenderAsync()
    {
        if (_disposed || !Ui.IsAuthenticated || _selfRef is null)
        {
            return;
        }

        if (!_saveStateHotkeysRegistered)
        {
            _saveStateHotkeysRegistered = true;
            try
            {
                _saveStateJsModule ??= await Js.InvokeAsync<IJSObjectReference>("import", SaveStateJsModulePath);
                await _saveStateJsModule.InvokeVoidAsync("registerHotkeys", _selfRef, SaveStateClient.UseDesktopHotkeys);
            }
            catch
            {
                // Ignore if JS runtime or module is temporarily unavailable
                _saveStateHotkeysRegistered = false;
            }
        }

        Guid userId = Ui.CurrentUser!.Id;
        if (_saveStateInitializedAppId == AppId && _saveStateInitializedUserId == userId)
        {
            return;
        }

        _saveStateInitializedAppId = AppId;
        _saveStateInitializedUserId = userId;

        try
        {
            int storedSlot = await SaveStateClient.GetActiveSlotAsync(userId, AppId);
            _activeSaveSlot = IPlayStageSaveStateClient.NormalizeSlotIndex(storedSlot);
        }
        catch
        {
            _activeSaveSlot = 0;
        }

        await RefreshSaveStateSlotsAsync();
        if (!_disposed)
        {
            StateHasChanged();
        }
    }

    private async Task RefreshSaveStateSlotsAsync()
    {
        if (_disposed || !Ui.IsAuthenticated || _saveStateLoading)
        {
            return;
        }

        _saveStateLoading = true;
        try
        {
            IReadOnlyList<PlayStageSaveStateSlot> listed = await SaveStateClient.ListSlotsAsync(Ui.CurrentUser!.Id, AppId);
            PlayStageSaveStateSlot[] next = CreateEmptySaveStateSlots();
            foreach (PlayStageSaveStateSlot slot in listed)
            {
                if (slot.SlotIndex >= 0 && slot.SlotIndex < next.Length)
                {
                    next[slot.SlotIndex] = slot;
                }
            }

            _saveStateSlots = next;
        }
        catch
        {
            // Keep existing cached slot metadata when listing transiently fails
        }
        finally
        {
            _saveStateLoading = false;
        }
    }

    private async Task OnSaveSlotMenuOpenChangedAsync(bool opened)
    {
        _saveSlotMenuOpen = opened;
        if (opened)
        {
            await RefreshSaveStateSlotsAsync();
            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    }

    [JSInvokable]
    public Task OnSaveStateShortcutAsync() => SaveCurrentStateSlotAsync();

    [JSInvokable]
    public Task OnLoadStateShortcutAsync() => LoadCurrentStateSlotAsync();

    [JSInvokable]
    public Task OnPrevSaveSlotShortcutAsync() => PreviousSaveSlotAsync();

    [JSInvokable]
    public Task OnNextSaveSlotShortcutAsync() => NextSaveSlotAsync();

    private Task PreviousSaveSlotAsync() =>
        SelectSaveSlotAsync(IPlayStageSaveStateClient.NormalizeSlotIndex(_activeSaveSlot - 1));

    private Task NextSaveSlotAsync() =>
        SelectSaveSlotAsync(IPlayStageSaveStateClient.NormalizeSlotIndex(_activeSaveSlot + 1));

    private async Task SelectSaveSlotAsync(int slotIndex)
    {
        if (_disposed || !Ui.IsAuthenticated || _busy)
        {
            return;
        }

        int normalized = IPlayStageSaveStateClient.NormalizeSlotIndex(slotIndex);
        _activeSaveSlot = normalized;

        try
        {
            await SaveStateClient.SetActiveSlotAsync(Ui.CurrentUser!.Id, AppId, normalized);
        }
        catch
        {
            // Best-effort persistence of active slot selection
        }

        PlayStageSaveStateSlot info = CurrentSaveStateSlot;
        string detail = FormatSlotSubtitle(info);
        Snackbar.Add(
            L(
                ja: $"ステートスロット {normalized} を選択 ({detail})",
                zh: $"已切换到即时存档槽位 {normalized} ({detail})",
                en: $"Save State Slot {normalized} ({detail})"),
            Severity.Info);

        StateHasChanged();
    }

    private async Task SaveCurrentStateSlotAsync()
    {
        if (_disposed || !Ui.IsAuthenticated || _activeSessionId == Guid.Empty || _busy)
        {
            return;
        }

        int slot = IPlayStageSaveStateClient.NormalizeSlotIndex(_activeSaveSlot);
        _busy = true;
        _error = null;
        StateHasChanged();

        try
        {
            PlayStageSaveStateSaveResult result = await SaveStateClient.SaveSlotAsync(
                _activeSessionId,
                Ui.CurrentUser!.Id,
                AppId,
                slot,
                summary: null);

            if (result.Succeeded)
            {
                if (result.SlotInfo is not null && result.SlotInfo.SlotIndex >= 0 && result.SlotInfo.SlotIndex < _saveStateSlots.Length)
                {
                    _saveStateSlots[result.SlotInfo.SlotIndex] = result.SlotInfo;
                }
                else
                {
                    await RefreshSaveStateSlotsAsync();
                }

                Snackbar.Add(
                    L(
                        ja: $"Slot {slot} にステートセーブしました。",
                        zh: $"已保存即时存档到 Slot {slot}。",
                        en: $"Saved state to Slot {slot}."),
                    Severity.Success);
            }
            else
            {
                string detail = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? L(ja: "不明なエラー", zh: "未知错误", en: "Unknown error")
                    : result.ErrorMessage;
                Snackbar.Add(
                    L(
                        ja: $"Slot {slot} のセーブに失敗しました: {detail}",
                        zh: $"Slot {slot} 存档失败: {detail}",
                        en: $"Failed to save state to Slot {slot}: {detail}"),
                    Severity.Error);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add(
                L(
                    ja: $"Slot {slot} のセーブに失敗しました: {ex.Message}",
                    zh: $"Slot {slot} 存档失败: {ex.Message}",
                    en: $"Failed to save state to Slot {slot}: {ex.Message}"),
                Severity.Error);
        }
        finally
        {
            _busy = false;
            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    }

    private async Task LoadCurrentStateSlotAsync()
    {
        if (_disposed || !Ui.IsAuthenticated || _activeSessionId == Guid.Empty || _busy)
        {
            return;
        }

        int slot = IPlayStageSaveStateClient.NormalizeSlotIndex(_activeSaveSlot);
        _busy = true;
        _error = null;
        _faultBannerDismissed = false;
        CancelTimeout();
        StateHasChanged();

        try
        {
            PlayStageSaveStateLoadResult result = await SaveStateClient.LoadSlotAsync(
                _activeSessionId,
                Ui.CurrentUser!.Id,
                AppId,
                slot,
                pushUndo: true);

            if (result.Succeeded)
            {
                InvalidateDynamicSpriteAndGraphicsCache();
                long minFrameSeq = result.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq)
                    ? result.FrameSequence
                    : 0;
                await RefreshRenderStateAsync(_activeSessionId, minFrameSequence: minFrameSeq);
                EnsureFrameSubscription(_activeSessionId);

                bool canUndo = _renderState is { Summary.CanUndo: true };
                Snackbar.Add(
                    canUndo
                        ? L(
                            ja: $"Slot {slot} をロードしました (Undo で直前状態に戻せます)。",
                            zh: $"已读取 Slot {slot} 即时存档 (可通过撤销恢复)。",
                            en: $"Loaded state from Slot {slot} (Undo available).")
                        : L(
                            ja: $"Slot {slot} をロードしました。",
                            zh: $"已读取 Slot {slot} 即时存档。",
                            en: $"Loaded state from Slot {slot}."),
                    Severity.Success);
            }
            else if (result.WasEmpty)
            {
                _saveStateSlots[slot] = new PlayStageSaveStateSlot(slot, Exists: false);
                ConfigurePendingTimeout(_renderState?.PendingInput);
                Snackbar.Add(
                    L(
                        ja: $"Slot {slot} は空です。",
                        zh: $"Slot {slot} 为空。",
                        en: $"Slot {slot} is empty."),
                    Severity.Warning);
            }
            else if (result.IsFingerprintMismatch || result.FailureReason == SaveStateRestoreFailureReason.ModuleFingerprintMismatch)
            {
                ConfigurePendingTimeout(_renderState?.PendingInput);
                string detail = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? string.Empty
                    : $" ({result.ErrorMessage})";
                Snackbar.Add(
                    L(
                        ja: $"Slot {slot} は別バージョン/ビルドのステートのためロードできません{detail}。",
                        zh: $"Slot {slot} 与当前游戏版本/构建不匹配，无法读取{detail}。",
                        en: $"Slot {slot} belongs to a different game build and cannot be loaded{detail}."),
                    Severity.Error);
            }
            else
            {
                ConfigurePendingTimeout(_renderState?.PendingInput);
                string detail = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? L(ja: "不明なエラー", zh: "未知错误", en: "Unknown error")
                    : result.ErrorMessage;
                Snackbar.Add(
                    L(
                        ja: $"Slot {slot} のロードに失敗しました: {detail}",
                        zh: $"读取 Slot {slot} 失败: {detail}",
                        en: $"Failed to load Slot {slot}: {detail}"),
                    Severity.Error);
            }
        }
        catch (Exception ex)
        {
            ConfigurePendingTimeout(_renderState?.PendingInput);
            Snackbar.Add(
                L(
                    ja: $"Slot {slot} のロードに失敗しました: {ex.Message}",
                    zh: $"读取 Slot {slot} 失败: {ex.Message}",
                    en: $"Failed to load Slot {slot}: {ex.Message}"),
                Severity.Error);
        }
        finally
        {
            _busy = false;
            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    }

    private bool IsSaveStateShortcutKey(KeyboardEventArgs e)
    {
        if (SaveStateClient.UseDesktopHotkeys)
        {
            if (!e.CtrlKey && !e.AltKey && !e.MetaKey && !e.ShiftKey)
            {
                return e.Code is "F2" or "F4" or "F6" or "F7"
                    || e.Key is "F2" or "F4" or "F6" or "F7";
            }

            return false;
        }

        if (e.AltKey && e.ShiftKey && !e.CtrlKey && !e.MetaKey)
        {
            return e.Code is "KeyS" or "KeyL" or "BracketLeft" or "BracketRight";
        }

        return false;
    }

    private string FormatSlotHeader(PlayStageSaveStateSlot slot)
    {
        string baseLabel = $"Slot {slot.SlotIndex}";
        if (!slot.Exists || slot.IsCorrupt || string.IsNullOrWhiteSpace(slot.Summary))
        {
            return baseLabel;
        }

        string trimmed = slot.Summary.Trim();
        if (trimmed.Length > 34)
        {
            trimmed = $"{trimmed[..31]}...";
        }

        return $"{baseLabel} — {trimmed}";
    }

    private string FormatSlotSubtitle(PlayStageSaveStateSlot slot)
    {
        if (!slot.Exists)
        {
            return L(ja: "空き", zh: "空", en: "Empty");
        }

        if (slot.IsCorrupt)
        {
            return L(ja: "破損データ", zh: "数据损坏", en: "Corrupt");
        }

        string timeText = slot.SavedAtUtc.HasValue
            ? FormatHelpers.FormatUtc(slot.SavedAtUtc.Value.UtcDateTime)
            : L(ja: "保存済み", zh: "已保存", en: "Saved");

        return slot.StoredBytes > 0
            ? $"{timeText} · {FormatHelpers.FormatBytes(slot.StoredBytes)}"
            : timeText;
    }

    private string L(string ja, string zh, string en)
    {
        string lang = Ui.UiLanguage;
        if (lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            return ja;
        }

        if (lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return zh;
        }

        return en;
    }

    private async Task DisposeSaveStatesAsync()
    {
        if (_saveStateJsModule is not null)
        {
            try
            {
                if (_saveStateHotkeysRegistered)
                {
                    await _saveStateJsModule.InvokeVoidAsync("unregisterHotkeys");
                }
            }
            catch
            {
                // Ignore JS disconnection errors during circuit teardown
            }

            try
            {
                await _saveStateJsModule.DisposeAsync();
            }
            catch
            {
                // Ignore JS module dispose errors during circuit teardown
            }

            _saveStateJsModule = null;
        }

        _saveStateHotkeysRegistered = false;
    }
}
