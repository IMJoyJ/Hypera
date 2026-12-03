using Hypera.Bytecode;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    private VariableSlotDescriptor GetStaticDescriptorOrThrow(int slotId) =>
        _module?.TryGetStaticDescriptor(slotId)
        ?? throw new KeyNotFoundException($"Unknown variable slot ID {slotId}.");

    private static int ComputeDescriptorFlatIndex(VariableSlotDescriptor desc, ReadOnlySpan<long> indices)
    {
        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;

        return indices.Length switch
        {
            0 => 0,
            1 => ComputeDescriptorFlat1D(desc.Name, rank, d0, d1, d2, indices[0]),
            2 => ComputeDescriptorFlat2D(desc.Name, d0, d1, d2, indices[0], indices[1]),
            3 => ComputeDescriptorFlat3D(desc.Name, d0, d1, d2, indices[0], indices[1], indices[2]),
            _ => throw new ArgumentOutOfRangeException(nameof(indices), $"Too many indices for variable '{desc.Name}'."),
        };
    }

    private static int ComputeDescriptorFlat1D(string name, int rank, int d0, int d1, int d2, long idx0)
    {
        if (rank == 0)
        {
            if (idx0 == 0) return 0;
            throw new IndexOutOfRangeException($"Index {idx0} is out of bounds [0..{d0}) for variable '{name}'.");
        }

        if ((ulong)idx0 >= (ulong)d0)
        {
            throw new IndexOutOfRangeException($"Index {idx0} is out of bounds [0..{d0}) for variable '{name}'.");
        }

        return (int)idx0 * d1 * d2;
    }

    private static int ComputeDescriptorFlat2D(string name, int d0, int d1, int d2, long idx0, long idx1)
    {
        if ((ulong)idx0 >= (ulong)d0 || (ulong)idx1 >= (ulong)d1)
        {
            throw new IndexOutOfRangeException($"Index ({idx0}, {idx1}) is out of bounds ({d0}, {d1}) for variable '{name}'.");
        }

        return (((int)idx0 * d1) + (int)idx1) * d2;
    }

    private static int ComputeDescriptorFlat3D(string name, int d0, int d1, int d2, long idx0, long idx1, long idx2)
    {
        if ((ulong)idx0 >= (ulong)d0 || (ulong)idx1 >= (ulong)d1 || (ulong)idx2 >= (ulong)d2)
        {
            throw new IndexOutOfRangeException($"Index ({idx0}, {idx1}, {idx2}) is out of bounds ({d0}, {d1}, {d2}) for variable '{name}'.");
        }

        return ((((int)idx0 * d1) + (int)idx1) * d2) + (int)idx2;
    }

    private long ReadUnmaterializedInt(int slotId, ReadOnlySpan<long> indices)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{desc.Name}' is not a numeric variable.");
        }

        int flat = ComputeDescriptorFlatIndex(desc, indices);
        return !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
    }

    private long ReadUnmaterializedInt0D(int slotId)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        return !desc.DefaultIntValues.IsDefaultOrEmpty ? desc.DefaultIntValues[0] : 0L;
    }

    private long ReadUnmaterializedInt1D(int slotId, long idx0)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat1D(desc.Name, rank, d0, d1, d2, idx0);
        return !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
    }

    private long ReadUnmaterializedInt2D(int slotId, long idx0, long idx1)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat2D(desc.Name, d0, d1, d2, idx0, idx1);
        return !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
    }

    private long ReadUnmaterializedInt3D(int slotId, long idx0, long idx1, long idx2)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat3D(desc.Name, d0, d1, d2, idx0, idx1, idx2);
        return !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
    }

    private void WriteUnmaterializedInt(int slotId, long value, ReadOnlySpan<long> indices)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{desc.Name}' is not a numeric variable.");
        }

        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int flat = ComputeDescriptorFlatIndex(desc, indices);
        long def = !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
        if (value == def)
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteIntFlat(flat, value);
    }

    private void WriteUnmaterializedInt0D(int slotId, long value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        long def = !desc.DefaultIntValues.IsDefaultOrEmpty ? desc.DefaultIntValues[0] : 0L;
        if (value == def)
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteIntFlat(0, value);
    }

    private void WriteUnmaterializedInt1D(int slotId, long idx0, long value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat1D(desc.Name, rank, d0, d1, d2, idx0);
        long def = !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
        if (value == def)
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteIntFlat(flat, value);
    }

    private void WriteUnmaterializedInt2D(int slotId, long idx0, long idx1, long value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat2D(desc.Name, d0, d1, d2, idx0, idx1);
        long def = !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
        if (value == def)
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteIntFlat(flat, value);
    }

    private void WriteUnmaterializedInt3D(int slotId, long idx0, long idx1, long idx2, long value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat3D(desc.Name, d0, d1, d2, idx0, idx1, idx2);
        long def = !desc.DefaultIntValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultIntValues.Length
            ? desc.DefaultIntValues[flat]
            : 0L;
        if (value == def)
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteIntFlat(flat, value);
    }

    private string ReadUnmaterializedStr(int slotId, ReadOnlySpan<long> indices)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{desc.Name}' is not a string variable.");
        }

        int flat = ComputeDescriptorFlatIndex(desc, indices);
        return !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
    }

    private string ReadUnmaterializedStr0D(int slotId)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        return !desc.DefaultStrValues.IsDefaultOrEmpty ? (desc.DefaultStrValues[0] ?? string.Empty) : string.Empty;
    }

    private string ReadUnmaterializedStr1D(int slotId, long idx0)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat1D(desc.Name, rank, d0, d1, d2, idx0);
        return !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
    }

    private string ReadUnmaterializedStr2D(int slotId, long idx0, long idx1)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat2D(desc.Name, d0, d1, d2, idx0, idx1);
        return !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
    }

    private string ReadUnmaterializedStr3D(int slotId, long idx0, long idx1, long idx2)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat3D(desc.Name, d0, d1, d2, idx0, idx1, idx2);
        return !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
    }

    private void WriteUnmaterializedStr(int slotId, string? value, ReadOnlySpan<long> indices)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{desc.Name}' is not a string variable.");
        }

        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int flat = ComputeDescriptorFlatIndex(desc, indices);
        string norm = value ?? string.Empty;
        string def = !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
        if (string.Equals(norm, def, StringComparison.Ordinal))
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteStrFlat(flat, norm);
    }

    private void WriteUnmaterializedStr0D(int slotId, string? value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        string norm = value ?? string.Empty;
        string def = !desc.DefaultStrValues.IsDefaultOrEmpty ? (desc.DefaultStrValues[0] ?? string.Empty) : string.Empty;
        if (string.Equals(norm, def, StringComparison.Ordinal))
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteStrFlat(0, norm);
    }

    private void WriteUnmaterializedStr1D(int slotId, long idx0, string? value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat1D(desc.Name, rank, d0, d1, d2, idx0);
        string norm = value ?? string.Empty;
        string def = !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
        if (string.Equals(norm, def, StringComparison.Ordinal))
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteStrFlat(flat, norm);
    }

    private void WriteUnmaterializedStr2D(int slotId, long idx0, long idx1, string? value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat2D(desc.Name, d0, d1, d2, idx0, idx1);
        string norm = value ?? string.Empty;
        string def = !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
        if (string.Equals(norm, def, StringComparison.Ordinal))
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteStrFlat(flat, norm);
    }

    private void WriteUnmaterializedStr3D(int slotId, long idx0, long idx1, long idx2, string? value)
    {
        VariableSlotDescriptor desc = GetStaticDescriptorOrThrow(slotId);
        if (desc.IsConst)
        {
            ThrowReadOnly(desc.Name);
        }

        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int flat = ComputeDescriptorFlat3D(desc.Name, d0, d1, d2, idx0, idx1, idx2);
        string norm = value ?? string.Empty;
        string def = !desc.DefaultStrValues.IsDefaultOrEmpty && (uint)flat < (uint)desc.DefaultStrValues.Length
            ? (desc.DefaultStrValues[flat] ?? string.Empty)
            : string.Empty;
        if (string.Equals(norm, def, StringComparison.Ordinal))
        {
            return;
        }

        VariableSlotStorage slot = MaterializeDescriptorSlot(desc);
        slot.WriteStrFlat(flat, norm);
    }
}
