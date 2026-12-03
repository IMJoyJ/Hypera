namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    private static readonly DataTableStore s_emptyDataTables = new();
    private static readonly XmlStore s_emptyXmls = new();
    private static readonly MapStore s_emptyMaps = new();

    internal sealed record VariableStoreUndoSnapshot(
        List<VariableSlotStorage.SlotUndoSnapshot> AllocatedSlots,
        HashSet<int> AllocatedSlotIds,
        CharacterStore.CharacterStoreUndoSnapshot Characters,
        SfmtRandomSnapshot SfmtRandom,
        DataTableStore? DataTables,
        XmlStore? Xmls,
        MapStore? Maps,
        long ContextLineCount,
        bool LastInputWasTimeout,
        string WindowTitle,
        long LastLoadNo,
        long LastLoadVersion,
        string LastLoadText);

    internal VariableStoreUndoSnapshot CaptureUndoSnapshot(Dictionary<object, object>? liveToClonedArrayMap)
    {
        var allocatedSlots = new List<VariableSlotStorage.SlotUndoSnapshot>(128);
        var allocatedIds = new HashSet<int>(128);

        for (int i = 0; i < _hotSlots.Length; i++)
        {
            VariableSlotStorage? slot = _hotSlots[i];
            if (slot is not null &&
                !slot.IsCharaData &&
                slot.CalcKind == BuiltinCalcKind.None &&
                !slot.IsConst &&
                slot.HasAllocatedStorage)
            {
                allocatedSlots.Add(slot.CaptureUndoSnapshot(liveToClonedArrayMap));
                allocatedIds.Add(slot.SlotId);
            }
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            if (!slot.IsCharaData &&
                slot.CalcKind == BuiltinCalcKind.None &&
                !slot.IsConst &&
                slot.HasAllocatedStorage)
            {
                allocatedSlots.Add(slot.CaptureUndoSnapshot(liveToClonedArrayMap));
                allocatedIds.Add(slot.SlotId);
            }
        }

        return new VariableStoreUndoSnapshot(
            AllocatedSlots: allocatedSlots,
            AllocatedSlotIds: allocatedIds,
            Characters: _characters.CaptureCowSnapshot(),
            SfmtRandom: Random.CaptureSfmtSnapshot(),
            DataTables: DataTables.Count > 0 ? DataTables.CloneSnapshot() : null,
            Xmls: Xmls.Count > 0 ? Xmls.CloneSnapshot() : null,
            Maps: Maps.Count > 0 ? Maps.CloneSnapshot() : null,
            ContextLineCount: ContextLineCount,
            LastInputWasTimeout: LastInputWasTimeout,
            WindowTitle: WindowTitle,
            LastLoadNo: LastLoadNo,
            LastLoadVersion: LastLoadVersion,
            LastLoadText: LastLoadText);
    }

    internal void RestoreUndoSnapshot(VariableStoreUndoSnapshot snapshot)
    {
        // Reset any mutable non-chara slots that were newly allocated after the checkpoint.
        for (int i = 0; i < _hotSlots.Length; i++)
        {
            VariableSlotStorage? slot = _hotSlots[i];
            if (slot is not null &&
                !slot.IsCharaData &&
                slot.CalcKind == BuiltinCalcKind.None &&
                !slot.IsConst &&
                slot.HasAllocatedStorage &&
                !snapshot.AllocatedSlotIds.Contains(slot.SlotId))
            {
                slot.ResetToUnallocated();
            }
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            if (!slot.IsCharaData &&
                slot.CalcKind == BuiltinCalcKind.None &&
                !slot.IsConst &&
                slot.HasAllocatedStorage &&
                !snapshot.AllocatedSlotIds.Contains(slot.SlotId))
            {
                slot.ResetToUnallocated();
            }
        }

        // Restore all captured slots.
        for (int i = 0; i < snapshot.AllocatedSlots.Count; i++)
        {
            VariableSlotStorage.SlotUndoSnapshot slotSnap = snapshot.AllocatedSlots[i];
            if (TryGetSlot(slotSnap.SlotId) is { } targetSlot)
            {
                targetSlot.RestoreUndoSnapshot(slotSnap);
            }
        }

        _characters.RestoreCowSnapshot(snapshot.Characters);

        // Restore SFMT-19937 deterministic RNG state ONLY; intentionally leaves System.Random (UseNewRandom / RandNew) untouched.
        Random.RestoreSfmtSnapshot(snapshot.SfmtRandom);

        if (snapshot.DataTables is not null)
        {
            DataTables.RestoreFrom(snapshot.DataTables);
        }
        else if (DataTables.Count > 0)
        {
            DataTables.RestoreFrom(s_emptyDataTables);
        }

        if (snapshot.Xmls is not null)
        {
            Xmls.RestoreFrom(snapshot.Xmls);
        }
        else if (Xmls.Count > 0)
        {
            Xmls.RestoreFrom(s_emptyXmls);
        }

        if (snapshot.Maps is not null)
        {
            Maps.RestoreFrom(snapshot.Maps);
        }
        else if (Maps.Count > 0)
        {
            Maps.RestoreFrom(s_emptyMaps);
        }

        ContextLineCount = snapshot.ContextLineCount;
        LastInputWasTimeout = snapshot.LastInputWasTimeout;
        WindowTitle = snapshot.WindowTitle;
        LastLoadNo = snapshot.LastLoadNo;
        LastLoadVersion = snapshot.LastLoadVersion;
        LastLoadText = snapshot.LastLoadText;
    }
}
