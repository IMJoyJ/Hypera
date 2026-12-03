using System.Runtime.CompilerServices;
using Hypera.Bytecode;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    // -------------------------------------------------------------------------
    // Ultra-Fast Inline VM Direct Slot Accessors (Lazy Zero-Allocation on Unwritten Slots)
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt0D(int slotId)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedInt0D(slotId);
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return EvaluateCalcInt(slot.CalcKind, default);
        }

        if (slot.IsCharaData)
        {
            return _characters.GetInt0D(ResolveImplicitTargetIndex(), slotId);
        }

        return slot.ReadIntFlat(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt0D(int slotId, long value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedInt0D(slotId, value);
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            _characters.SetInt0D(ResolveImplicitTargetIndex(), slotId, value);
            return;
        }

        slot.WriteIntFlat(0, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt1D(int slotId, long idx0)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedInt1D(slotId, idx0);
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            ReadOnlySpan<long> one = new(in idx0);
            return EvaluateCalcInt(slot.CalcKind, one);
        }

        if (slot.IsCharaData)
        {
            if (slot.Rank == 0)
            {
                return _characters.GetInt0D(checked((int)idx0), slotId);
            }

            return _characters.GetInt1D(ResolveImplicitTargetIndex(), slotId, idx0);
        }

        return slot.ReadIntFlat(slot.ComputeFlatIndex1D(idx0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt1D(int slotId, long idx0, long value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedInt1D(slotId, idx0, value);
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            if (slot.Rank == 0)
            {
                _characters.SetInt0D(checked((int)idx0), slotId, value);
                return;
            }

            _characters.SetInt1D(ResolveImplicitTargetIndex(), slotId, idx0, value);
            return;
        }

        slot.WriteIntFlat(slot.ComputeFlatIndex1D(idx0), value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt2D(int slotId, long idx0, long idx1)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedInt2D(slotId, idx0, idx1);
        }

        if (slot.IsCharaData)
        {
            return _characters.GetInt1D(checked((int)idx0), slotId, idx1);
        }

        return slot.ReadIntFlat(slot.ComputeFlatIndex2D(idx0, idx1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt2D(int slotId, long idx0, long idx1, long value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedInt2D(slotId, idx0, idx1, value);
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            _characters.SetInt1D(checked((int)idx0), slotId, idx1, value);
            return;
        }

        slot.WriteIntFlat(slot.ComputeFlatIndex2D(idx0, idx1), value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt3D(int slotId, long idx0, long idx1, long idx2)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedInt3D(slotId, idx0, idx1, idx2);
        }

        if (slot.IsCharaData)
        {
            return _characters.GetInt2D(checked((int)idx0), slotId, idx1, idx2);
        }

        return slot.ReadIntFlat(slot.ComputeFlatIndex3D(idx0, idx1, idx2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt3D(int slotId, long idx0, long idx1, long idx2, long value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedInt3D(slotId, idx0, idx1, idx2, value);
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            _characters.SetInt2D(checked((int)idx0), slotId, idx1, idx2, value);
            return;
        }

        slot.WriteIntFlat(slot.ComputeFlatIndex3D(idx0, idx1, idx2), value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetStr0D(int slotId)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedStr0D(slotId);
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return EvaluateCalcStr(slot.CalcKind);
        }

        if (slot.IsCharaData)
        {
            return _characters.GetStr0D(ResolveImplicitTargetIndex(), slotId);
        }

        return slot.ReadStrFlat(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStr0D(int slotId, string value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedStr0D(slotId, value);
            return;
        }

        if (slot.CalcKind == BuiltinCalcKind.WindowTitle)
        {
            WindowTitle = value ?? string.Empty;
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            _characters.SetStr0D(ResolveImplicitTargetIndex(), slotId, value);
            return;
        }

        slot.WriteStrFlat(0, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetStr1D(int slotId, long idx0)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedStr1D(slotId, idx0);
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return EvaluateCalcStr(slot.CalcKind);
        }

        if (slot.IsCharaData)
        {
            if (slot.Rank == 0)
            {
                return _characters.GetStr0D(checked((int)idx0), slotId);
            }

            return _characters.GetStr1D(ResolveImplicitTargetIndex(), slotId, idx0);
        }

        return slot.ReadStrFlat(slot.ComputeFlatIndex1D(idx0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStr1D(int slotId, long idx0, string value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedStr1D(slotId, idx0, value);
            return;
        }

        if (slot.CalcKind == BuiltinCalcKind.WindowTitle)
        {
            WindowTitle = value ?? string.Empty;
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            if (slot.Rank == 0)
            {
                _characters.SetStr0D(checked((int)idx0), slotId, value);
                return;
            }

            _characters.SetStr1D(ResolveImplicitTargetIndex(), slotId, idx0, value);
            return;
        }

        slot.WriteStrFlat(slot.ComputeFlatIndex1D(idx0), value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetStr2D(int slotId, long idx0, long idx1)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedStr2D(slotId, idx0, idx1);
        }

        if (slot.IsCharaData)
        {
            return _characters.GetStr1D(checked((int)idx0), slotId, idx1);
        }

        return slot.ReadStrFlat(slot.ComputeFlatIndex2D(idx0, idx1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStr2D(int slotId, long idx0, long idx1, string value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedStr2D(slotId, idx0, idx1, value);
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            _characters.SetStr1D(checked((int)idx0), slotId, idx1, value);
            return;
        }

        slot.WriteStrFlat(slot.ComputeFlatIndex2D(idx0, idx1), value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetStr3D(int slotId, long idx0, long idx1, long idx2)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedStr3D(slotId, idx0, idx1, idx2);
        }

        if (slot.IsCharaData)
        {
            return _characters.GetStr2D(checked((int)idx0), slotId, idx1, idx2);
        }

        return slot.ReadStrFlat(slot.ComputeFlatIndex3D(idx0, idx1, idx2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStr3D(int slotId, long idx0, long idx1, long idx2, string value)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedStr3D(slotId, idx0, idx1, idx2, value);
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            ThrowReadOnly(slot.Name);
        }

        if (slot.IsCharaData)
        {
            _characters.SetStr2D(checked((int)idx0), slotId, idx1, idx2, value);
            return;
        }

        slot.WriteStrFlat(slot.ComputeFlatIndex3D(idx0, idx1, idx2), value);
    }

    public Span<long> GetIntSpan(int slotId)
    {
        VariableSlotStorage slot = GetSlotOrThrow(slotId);
        if (slot.ValueKind == VariableValueKind.Str || slot.IsCharaData || slot.CalcKind != BuiltinCalcKind.None)
        {
            throw new InvalidOperationException($"Slot '{slot.Name}' does not have a contiguous global numeric backing array.");
        }

        return slot.EnsureContiguousIntArray().AsSpan();
    }

    public Span<string> GetStrSpan(int slotId)
    {
        VariableSlotStorage slot = GetSlotOrThrow(slotId);
        if (slot.ValueKind != VariableValueKind.Str || slot.IsCharaData || slot.CalcKind != BuiltinCalcKind.None)
        {
            throw new InvalidOperationException($"Slot '{slot.Name}' does not have a contiguous global String backing array.");
        }

        return slot.EnsureContiguousStrArray().AsSpan();
    }
}
