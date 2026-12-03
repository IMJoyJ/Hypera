using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

public sealed partial class SystemFlowController
{
    // -------------------------------------------------------------------------
    // Save / Load Dialog Handlers
    // -------------------------------------------------------------------------

    private void RenderSaveLoadMenu(bool isSave, bool fromOpening)
    {
        int saveCount = Math.Max(1, _engine.Options.SaveDataNos);
        if (_slotAvailableFlags.Length != saveCount + 1)
        {
            _slotAvailableFlags = new bool[saveCount + 1];
        }

        _engine.PrintTextLine(isSave ? "Save to which slot?" : "Load from which slot?");
        for (int i = 0; i < 20; i++)
        {
            int slotNo = (_saveDialogPage * 20) + i;
            if (slotNo >= saveCount)
            {
                break;
            }

            bool exists = _engine.CheckSaveSlotExists(slotNo, out string summary);
            _slotAvailableFlags[slotNo] = exists;
            _engine.PrintButtonLine($"[{slotNo,2}] {(exists ? summary : "----")}", slotNo);
        }

        if (!isSave)
        {
            bool autoExists = _engine.CheckSaveSlotExists(AutoSaveSlotIndex, out string autoSummary);
            _slotAvailableFlags[^1] = autoExists;
            _engine.PrintButtonLine($"[{AutoSaveSlotIndex,2}] {(autoExists ? autoSummary : "----")}", AutoSaveSlotIndex);
        }

        _engine.PrintButtonLine("[100] Cancel", 100);
        RequestSystemInput(InputRequestKind.IntValue);
        State = isSave
            ? SystemFlowState.SaveGameWaitInput
            : fromOpening
                ? SystemFlowState.LoadGameOpeningWaitInput
                : SystemFlowState.LoadGameWaitInput;
    }

    private void HandleSaveGameInput(long choice)
    {
        if (choice == 100L)
        {
            RestoreSuspendedModalState();
            return;
        }

        int maxSlots = _slotAvailableFlags.Length - 1;
        if (choice < 0 || choice >= maxSlots)
        {
            RequestSystemInput(InputRequestKind.IntValue);
            return;
        }

        int slot = (int)choice;
        if (slot / 20 != _saveDialogPage)
        {
            _saveDialogPage = slot / 20;
            State = SystemFlowState.SaveGameBegin;
            return;
        }

        _pendingSaveTargetSlot = slot;
        if (_slotAvailableFlags[slot])
        {
            _engine.PrintTextLine("Overwrite existing save data?");
            _engine.PrintButtonColumn("[0] Yes", 0, rightAlign: false);
            _engine.PrintButtonColumn("[1] No", 1, rightAlign: false);
            _engine.PrintNewLine();
            RequestSystemInput(InputRequestKind.IntValue);
            State = SystemFlowState.SaveGameWaitOverwrite;
            return;
        }

        BeginSaveInfoAndCommit();
    }

    private void HandleSaveOverwriteInput(long choice)
    {
        if (choice == 1L)
        {
            State = SystemFlowState.SaveGameBegin;
            return;
        }

        if (choice != 0L)
        {
            RequestSystemInput(InputRequestKind.IntValue);
            return;
        }

        BeginSaveInfoAndCommit();
    }

    private void BeginSaveInfoAndCommit()
    {
        VariableStore vars = _engine.RequireVariableStore();
        vars.SaveDataText = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss ", CultureInfo.InvariantCulture);
        State = SystemFlowState.SaveGameAfterSaveInfo;
        _engine.TryPushNamedFunction("SAVEINFO");
    }

    private void HandleLoadGameInput(long choice, bool fromOpening)
    {
        if (choice == 100L)
        {
            if (fromOpening)
            {
                State = SystemFlowState.TitleBegin;
            }
            else
            {
                RestoreSuspendedModalState();
            }

            return;
        }

        int maxSlots = _slotAvailableFlags.Length - 1;
        bool available = false;
        if (choice == AutoSaveSlotIndex)
        {
            available = _slotAvailableFlags[^1];
        }
        else if (choice >= 0 && choice < maxSlots)
        {
            int slot = (int)choice;
            if (slot / 20 != _saveDialogPage)
            {
                _saveDialogPage = slot / 20;
                State = fromOpening ? SystemFlowState.LoadGameOpeningBegin : SystemFlowState.LoadGameBegin;
                return;
            }

            available = _slotAvailableFlags[slot];
        }
        else
        {
            RequestSystemInput(InputRequestKind.IntValue);
            return;
        }

        if (!available)
        {
            State = fromOpening ? SystemFlowState.LoadGameOpeningBegin : SystemFlowState.LoadGameBegin;
            return;
        }

        ExecuteLoadData((int)choice);
    }

    private void RestoreSuspendedModalState()
    {
        if (_suspendedModalState is SuspendedSystemSnapshot snap)
        {
            _suspendedModalState = null;
            State = snap.FlowState;
            CurrentPhase = snap.CurrentPhase;
            _engine.RestoreSuspendedSystemSnapshot(snap);
        }
        else
        {
            State = SystemFlowState.ShopAfterShowShop;
        }
    }

    private void RequestSystemInput(InputRequestKind kind)
    {
        IsAwaitingSystemInput = true;
        _engine.IssueSystemInputRequest(kind);
    }

    // -------------------------------------------------------------------------
    // Era Built-in Parameter Reset Routines During Train
    // -------------------------------------------------------------------------

    private void ResetVariablesOnTrainStart()
    {
        VariableStore vars = _engine.RequireVariableStore();
        vars.SetInt0D(vars.AssiPlaySlotId, 0L);
        vars.PrevCom = -1L;
        vars.NextCom = -1L;
        vars.ClearSlot(vars.TFlagSlotId);
        vars.ClearSlot(vars.TStrSlotId);

        CharacterStore chars = vars.Characters;
        for (int c = 0; c < chars.Count; c++)
        {
            if (chars.GotJuelSlotId >= 0) chars.ClearCharacterSlot(c, chars.GotJuelSlotId);
            if (chars.TequipSlotId >= 0) chars.ClearCharacterSlot(c, chars.TequipSlotId);
            if (chars.ExSlotId >= 0) chars.ClearCharacterSlot(c, chars.ExSlotId);
            if (chars.PalamSlotId >= 0) chars.ClearCharacterSlot(c, chars.PalamSlotId);
            if (chars.SourceSlotId >= 0) chars.ClearCharacterSlot(c, chars.SourceSlotId);
            if (chars.TcvarSlotId >= 0) chars.ClearCharacterSlot(c, chars.TcvarSlotId);
            chars.ResetStain(c);
        }
    }

    private void ResetVariablesAfterShowUserCom()
    {
        VariableStore vars = _engine.RequireVariableStore();
        vars.ClearSlot(vars.UpSlotId);
        vars.ClearSlot(vars.DownSlotId);
        vars.ClearSlot(vars.LoseBaseSlotId);

        CharacterStore chars = vars.Characters;
        for (int c = 0; c < chars.Count; c++)
        {
            if (chars.DownBaseSlotId >= 0) chars.ClearCharacterSlot(c, chars.DownBaseSlotId);
            if (chars.CupSlotId >= 0) chars.ClearCharacterSlot(c, chars.CupSlotId);
            if (chars.CdownSlotId >= 0) chars.ClearCharacterSlot(c, chars.CdownSlotId);
        }
    }

    private void ResetNowExBeforeCom()
    {
        VariableStore vars = _engine.RequireVariableStore();
        CharacterStore chars = vars.Characters;
        for (int c = 0; c < chars.Count; c++)
        {
            if (chars.NowExSlotId >= 0) chars.ClearCharacterSlot(c, chars.NowExSlotId);
        }
    }

    internal sealed record SystemFlowUndoSnapshot(
        SystemFlowState State,
        SystemPhaseKind CurrentPhase,
        bool IsAwaitingSystemInput,
        int[] ComAbleMap,
        int LastCheckedComCode,
        int LastAddedDisplayCom,
        int PrintedComColumns,
        long DoTrainCom,
        bool NeedWaitAfterEventComEnd,
        long[] CallTrainCommands,
        bool IsCallTrainActive,
        SuspendedSystemSnapshot? SuspendedModalState,
        int SaveDialogPage,
        int PendingSaveTargetSlot,
        bool[] SlotAvailableFlags);

    internal SystemFlowUndoSnapshot CaptureUndoSnapshot()
    {
        SuspendedSystemSnapshot? modalCopy = null;
        if (_suspendedModalState is { } m)
        {
            var frames = new List<CallFrame>(m.SavedCallStack.Count);
            for (int i = 0; i < m.SavedCallStack.Count; i++)
            {
                frames.Add(m.SavedCallStack[i].CloneSnapshot());
            }

            var events = new List<EventDispatchCursor>(m.SavedEventStack.Count);
            for (int i = 0; i < m.SavedEventStack.Count; i++)
            {
                events.Add(m.SavedEventStack[i].CloneSnapshot());
            }

            modalCopy = new SuspendedSystemSnapshot(m.FlowState, m.CurrentPhase, frames, events);
        }

        return new SystemFlowUndoSnapshot(
            State: State,
            CurrentPhase: CurrentPhase,
            IsAwaitingSystemInput: IsAwaitingSystemInput,
            ComAbleMap: _comAbleMap.Length > 0 ? [.. _comAbleMap] : [],
            LastCheckedComCode: _lastCheckedComCode,
            LastAddedDisplayCom: _lastAddedDisplayCom,
            PrintedComColumns: _printedComColumns,
            DoTrainCom: _doTrainCom,
            NeedWaitAfterEventComEnd: _needWaitAfterEventComEnd,
            CallTrainCommands: _callTrainCommands.Count > 0 ? _callTrainCommands.ToArray() : [],
            IsCallTrainActive: _isCallTrainActive,
            SuspendedModalState: modalCopy,
            SaveDialogPage: _saveDialogPage,
            PendingSaveTargetSlot: _pendingSaveTargetSlot,
            SlotAvailableFlags: [.. _slotAvailableFlags]);
    }

    internal void RestoreUndoSnapshot(SystemFlowUndoSnapshot snapshot)
    {
        State = snapshot.State;
        CurrentPhase = snapshot.CurrentPhase;
        IsAwaitingSystemInput = snapshot.IsAwaitingSystemInput;
        _comAbleMap = snapshot.ComAbleMap.Length > 0 ? [.. snapshot.ComAbleMap] : [];
        _lastCheckedComCode = snapshot.LastCheckedComCode;
        _lastAddedDisplayCom = snapshot.LastAddedDisplayCom;
        _printedComColumns = snapshot.PrintedComColumns;
        _doTrainCom = snapshot.DoTrainCom;
        _needWaitAfterEventComEnd = snapshot.NeedWaitAfterEventComEnd;
        _callTrainCommands.Clear();
        for (int i = 0; i < snapshot.CallTrainCommands.Length; i++)
        {
            _callTrainCommands.Enqueue(snapshot.CallTrainCommands[i]);
        }

        _isCallTrainActive = snapshot.IsCallTrainActive;
        _suspendedModalState = snapshot.SuspendedModalState;
        _saveDialogPage = snapshot.SaveDialogPage;
        _pendingSaveTargetSlot = snapshot.PendingSaveTargetSlot;
        _slotAvailableFlags = [.. snapshot.SlotAvailableFlags];
    }

    private void ClearSourceArraysAfterCheck()
    {
        VariableStore vars = _engine.RequireVariableStore();
        CharacterStore chars = vars.Characters;
        for (int c = 0; c < chars.Count; c++)
        {
            if (chars.SourceSlotId >= 0) chars.ClearCharacterSlot(c, chars.SourceSlotId);
        }
    }
}
