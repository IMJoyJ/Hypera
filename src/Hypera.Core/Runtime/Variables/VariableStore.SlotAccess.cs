using System.Runtime.CompilerServices;
using Hypera.Bytecode;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    // -------------------------------------------------------------------------
    // IVariableStore Implementation
    // -------------------------------------------------------------------------

    public bool TryResolveExistingSlot(string name, out int slotId)
    {
        if (string.IsNullOrEmpty(name))
        {
            slotId = -1;
            return false;
        }

        if (_localNameToSlot.TryGetValue(name, out slotId))
        {
            return true;
        }

        if (_module is not null && _module.TryResolveStaticSlotId(name, out slotId))
        {
            return true;
        }

        slotId = -1;
        return false;
    }

    public bool TryResolveSlot(string name, out int slotId)
    {
        if (string.IsNullOrEmpty(name))
        {
            slotId = -1;
            return false;
        }

        if (TryResolveExistingSlot(name, out slotId))
        {
            return true;
        }

        // Dynamic LOCAL@FUNC / LOCALS@FUNC / ARG@FUNC / ARGS@FUNC auto-provisioning
        int atIdx = name.IndexOf('@');
        if (atIdx > 0)
        {
            string prefix = name[..atIdx];
            if (prefix.Equals("LOCAL", StringComparison.OrdinalIgnoreCase) ||
                prefix.Equals("ARG", StringComparison.OrdinalIgnoreCase))
            {
                slotId = RegisterDynamicFunctionStaticSlot(name, VariableValueKind.Int, 1000);
                return true;
            }

            if (prefix.Equals("LOCALS", StringComparison.OrdinalIgnoreCase) ||
                prefix.Equals("ARGS", StringComparison.OrdinalIgnoreCase))
            {
                slotId = RegisterDynamicFunctionStaticSlot(name, VariableValueKind.Str, 100);
                return true;
            }

            if (_compilerOptions.SkiaRealNumericProfile
                && (prefix.Equals("LOCALF", StringComparison.OrdinalIgnoreCase)
                    || prefix.Equals("ARGF", StringComparison.OrdinalIgnoreCase)))
            {
                slotId = RegisterDynamicFunctionStaticSlot(name, VariableValueKind.Real, 1000);
                return true;
            }
        }

        slotId = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public VariableSlotStorage? TryGetMaterializedSlot(int slotId)
    {
        if ((uint)slotId < HotSlotCapacity)
        {
            return _hotSlots[slotId];
        }

        return _coldSlots.TryGetValue(slotId, out VariableSlotStorage? slot) ? slot : null;
    }

    public VariableSlotStorage? TryGetSlot(int slotId)
    {
        if (TryGetMaterializedSlot(slotId) is { } existing)
        {
            return existing;
        }

        if (_module?.TryGetStaticDescriptor(slotId) is { } desc)
        {
            return MaterializeDescriptorSlot(desc);
        }

        return null;
    }

    public VariableSlotStorage GetSlotOrThrow(int slotId) =>
        TryGetSlot(slotId)
        ?? throw new KeyNotFoundException($"Unknown variable slot ID {slotId}.");

    internal int GetSlotDimension0(int slotId)
    {
        if (TryGetMaterializedSlot(slotId) is { } existing)
        {
            return existing.Dim0;
        }

        if (_module?.TryGetStaticDescriptor(slotId) is { } desc)
        {
            return desc.Dimensions.Length >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        }

        return 0;
    }

    internal void ClearSlot(int slotId)
    {
        if (slotId >= 0 && TryGetMaterializedSlot(slotId) is { } slot)
        {
            slot.ClearToZeroOrEmpty();
        }
    }

    internal void TryClearMaterializedSlotByName(string name)
    {
        if (TryResolveExistingSlot(name, out int slotId) && TryGetMaterializedSlot(slotId) is { } slot)
        {
            slot.ClearToZeroOrEmpty();
        }
    }

    internal IEnumerable<VariableSlotStorage> EnumerateMaterializedSlots()
    {
        for (int i = 0; i < _hotSlots.Length; i++)
        {
            if (_hotSlots[i] is { } slot)
            {
                yield return slot;
            }
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            yield return slot;
        }
    }

    internal IEnumerable<VariableSlotStorage> EnumerateSaveableSlots(bool wantGlobal)
    {
        foreach (VariableSlotStorage slot in EnumerateMaterializedSlots())
        {
            if (slot.IsConst || slot.IsCharaData || slot.CalcKind != BuiltinCalcKind.None)
            {
                continue;
            }

            bool include = wantGlobal ? slot.IsGlobal : (!slot.IsGlobal && slot.IsSavedata);
            if (!include)
            {
                continue;
            }

            // Always persist slots that have non-zero data OR non-zero system/initial defaults
            // (e.g. TARGET=1, ASSI=-1, PBAND, EJAC) so explicitly zeroed values survive save/load.
            if (slot.FindLastNonDefaultIndex() >= 0 ||
                slot.InitialIntValues is { Length: > 0 } ||
                slot.InitialStrValues is { Length: > 0 } ||
                slot.SlotId == TargetSlotId ||
                slot.SlotId == AssiSlotId ||
                slot.SlotId == MasterSlotId ||
                slot.SlotId == PlayerSlotId ||
                slot.SlotId == NextComSlotId ||
                slot.SlotId == PrevComSlotId ||
                slot.SlotId == PbandSlotId ||
                slot.SlotId == EjacSlotId)
            {
                yield return slot;
            }
        }
    }

    public long GetInt(int slotId, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedInt(slotId, indices);
        }

        if (slot.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{slot.Name}' is not a numeric variable.");
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return EvaluateCalcInt(slot.CalcKind, indices);
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            return _characters.GetInt(charaIdx, slotId, subIndices);
        }

        int flat = slot.ComputeFlatIndex(indices);
        return slot.ReadIntFlat(flat);
    }

    public void SetInt(int slotId, long value, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedInt(slotId, value, indices);
            return;
        }

        if (slot.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{slot.Name}' is not a numeric variable.");
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            throw new InvalidOperationException($"Cannot assign to read-only/constant variable '{slot.Name}'.");
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return;
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            _characters.SetInt(charaIdx, slotId, value, subIndices);
            return;
        }

        int flat = slot.ComputeFlatIndex(indices);
        slot.WriteIntFlat(flat, value);
    }

    public string GetStr(int slotId, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedStr(slotId, indices);
        }

        if (slot.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{slot.Name}' is not a string variable.");
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return EvaluateCalcStr(slot.CalcKind);
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            return _characters.GetStr(charaIdx, slotId, subIndices);
        }

        int flat = slot.ComputeFlatIndex(indices);
        return slot.ReadStrFlat(flat);
    }

    public void SetStr(int slotId, string value, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedStr(slotId, value, indices);
            return;
        }

        if (slot.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{slot.Name}' is not a string variable.");
        }

        if (slot.CalcKind == BuiltinCalcKind.WindowTitle)
        {
            WindowTitle = value ?? string.Empty;
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            throw new InvalidOperationException($"Cannot assign to read-only/constant variable '{slot.Name}'.");
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return;
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            _characters.SetStr(charaIdx, slotId, value ?? string.Empty, subIndices);
            return;
        }

        int flat = slot.ComputeFlatIndex(indices);
        slot.WriteStrFlat(flat, value);
    }

    public long GetInt(string name, params ReadOnlySpan<long> indices) =>
        TryResolveSlot(name, out int slotId)
            ? GetInt(slotId, indices)
            : throw new KeyNotFoundException($"Unknown variable '{name}'.");

    public void SetInt(string name, long value, params ReadOnlySpan<long> indices)
    {
        if (!TryResolveSlot(name, out int slotId))
        {
            throw new KeyNotFoundException($"Unknown variable '{name}'.");
        }

        SetInt(slotId, value, indices);
    }

    public string GetStr(string name, params ReadOnlySpan<long> indices) =>
        TryResolveSlot(name, out int slotId)
            ? GetStr(slotId, indices)
            : throw new KeyNotFoundException($"Unknown variable '{name}'.");

    public void SetStr(string name, string value, params ReadOnlySpan<long> indices)
    {
        if (!TryResolveSlot(name, out int slotId))
        {
            throw new KeyNotFoundException($"Unknown variable '{name}'.");
        }

        SetStr(slotId, value, indices);
    }
}
