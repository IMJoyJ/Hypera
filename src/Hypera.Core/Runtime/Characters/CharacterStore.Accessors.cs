using System.Runtime.CompilerServices;

namespace Hypera.Runtime;

public sealed partial class CharacterStore
{
    // -------------------------------------------------------------------------
    // Fast Direct Typed Accessors & ICharacterStore Implementation
    // -------------------------------------------------------------------------

    public long GetCharacterNo(int characterIndex)
    {
        ValidateCharacterIndex(characterIndex);
        return NoSlotId >= 0 ? GetInt0D(characterIndex, NoSlotId) : 0L;
    }

    public long GetInt(int characterIndex, int slotId, ReadOnlySpan<long> indices = default)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, indices);
        return ReadRecordInt(_characters[characterIndex], schema, flat);
    }

    public void SetInt(int characterIndex, int slotId, long value, ReadOnlySpan<long> indices = default)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, indices);
        WriteIntAt(characterIndex, schema, flat, value);
    }

    public string GetStr(int characterIndex, int slotId, ReadOnlySpan<long> indices = default)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, indices);
        return GetResolvedCharaStr(characterIndex, schema, flat);
    }

    public void SetStr(int characterIndex, int slotId, string value, ReadOnlySpan<long> indices = default)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, indices);
        WriteStrAt(characterIndex, schema, flat, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt0D(int characterIndex, int slotId)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        return ReadRecordInt(_characters[characterIndex], schema, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt0D(int characterIndex, int slotId, long value)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        WriteIntAt(characterIndex, schema, 0, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt1D(int characterIndex, int slotId, long idx0)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        if (schema.SubRank == 0)
        {
            if (idx0 != 0)
            {
                ThrowSubIndexOutOfRange(schema, idx0);
            }

            return ReadRecordInt(_characters[characterIndex], schema, 0);
        }

        if ((ulong)idx0 >= (ulong)schema.Dim0)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        return ReadRecordInt(_characters[characterIndex], schema, (int)idx0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt1D(int characterIndex, int slotId, long idx0, long value)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        if (schema.SubRank == 0)
        {
            if (idx0 != 0)
            {
                ThrowSubIndexOutOfRange(schema, idx0);
            }

            WriteIntAt(characterIndex, schema, 0, value);
            return;
        }

        if ((ulong)idx0 >= (ulong)schema.Dim0)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        WriteIntAt(characterIndex, schema, (int)idx0, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long GetInt1DOrScalar(int characterIndex, int slotId, long idx0)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        if (schema.SubRank == 0)
        {
            return ReadRecordInt(_characters[characterIndex], schema, 0);
        }

        if ((ulong)idx0 >= (ulong)schema.Dim0)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        return ReadRecordInt(_characters[characterIndex], schema, (int)idx0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetInt1DOrScalar(int characterIndex, int slotId, long idx0, long value)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        if (schema.SubRank == 0)
        {
            WriteIntAt(characterIndex, schema, 0, value);
            return;
        }

        if ((ulong)idx0 >= (ulong)schema.Dim0)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        WriteIntAt(characterIndex, schema, (int)idx0, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt2D(int characterIndex, int slotId, long idx0, long idx1)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        if ((ulong)idx0 >= (ulong)schema.Dim0 || (ulong)idx1 >= (ulong)schema.Dim1)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        return ReadRecordInt(_characters[characterIndex], schema, ((int)idx0 * schema.Dim1) + (int)idx1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt2D(int characterIndex, int slotId, long idx0, long idx1, long value)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        if ((ulong)idx0 >= (ulong)schema.Dim0 || (ulong)idx1 >= (ulong)schema.Dim1)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        WriteIntAt(characterIndex, schema, ((int)idx0 * schema.Dim1) + (int)idx1, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetStr0D(int characterIndex, int slotId)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        return GetResolvedCharaStr(characterIndex, schema, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStr0D(int characterIndex, int slotId, string value)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        WriteStrAt(characterIndex, schema, 0, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetStr1D(int characterIndex, int slotId, long idx0)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        if (schema.SubRank == 0)
        {
            if (idx0 != 0)
            {
                ThrowSubIndexOutOfRange(schema, idx0);
            }

            return GetResolvedCharaStr(characterIndex, schema, 0);
        }

        if ((ulong)idx0 >= (ulong)schema.Dim0)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        return GetResolvedCharaStr(characterIndex, schema, (int)idx0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStr1D(int characterIndex, int slotId, long idx0, string value)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        if (schema.SubRank == 0)
        {
            if (idx0 != 0)
            {
                ThrowSubIndexOutOfRange(schema, idx0);
            }

            WriteStrAt(characterIndex, schema, 0, value);
            return;
        }

        if ((ulong)idx0 >= (ulong)schema.Dim0)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        WriteStrAt(characterIndex, schema, (int)idx0, value);
    }

    public string GetStr2D(int characterIndex, int slotId, long idx0, long idx1)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        if ((ulong)idx0 >= (ulong)schema.Dim0 || (ulong)idx1 >= (ulong)schema.Dim1)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        return ReadRecordStr(_characters[characterIndex], schema, ((int)idx0 * schema.Dim1) + (int)idx1);
    }

    public void SetStr2D(int characterIndex, int slotId, long idx0, long idx1, string value)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        if ((ulong)idx0 >= (ulong)schema.Dim0 || (ulong)idx1 >= (ulong)schema.Dim1)
        {
            ThrowSubIndexOutOfRange(schema, idx0);
        }

        WriteStrAt(characterIndex, schema, ((int)idx0 * schema.Dim1) + (int)idx1, value);
    }

    public long[] GetRawIntArray(int characterIndex, int slotId)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        CharacterRecord rec = EnsureMutableRecordShallow(characterIndex);
        EnsureMutableIntSlot(rec, schema.DenseCharaVarIndex);
        return EnsureFullIntArray(rec, schema);
    }

    public string[] GetRawStrArray(int characterIndex, int slotId)
    {
        ValidateCharacterIndex(characterIndex);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        CharacterRecord rec = EnsureMutableRecordShallow(characterIndex);
        EnsureMutableStrSlot(rec, schema.DenseCharaVarIndex);
        return EnsureFullStrArray(rec, schema);
    }

    public Span<long> GetIntSpan(int characterIndex, int slotId) => GetRawIntArray(characterIndex, slotId).AsSpan();

    public Span<string> GetStrSpan(int characterIndex, int slotId) => GetRawStrArray(characterIndex, slotId).AsSpan();

    internal bool HasNonDefaultIntData(int characterIndex, CharacterSlotSchema schema)
    {
        CharacterRecord rec = _characters[characterIndex];
        long[]? arr = rec.IntSlots[schema.DenseCharaVarIndex];
        if (arr is null)
        {
            if (schema.GlobalSlotId == RelationSlotId && _replaceConfig.RelationDef != 0) return true;
            if (schema.GlobalSlotId == StainSlotId && HasNonZeroStainDefault()) return true;
            return false;
        }

        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i] != 0L) return true;
        }

        return false;
    }

    internal bool HasNonDefaultStrData(int characterIndex, CharacterSlotSchema schema)
    {
        string?[]? arr = _characters[characterIndex].StrSlots[schema.DenseCharaVarIndex];
        if (arr is null)
        {
            return false;
        }

        for (int i = 0; i < arr.Length; i++)
        {
            if (!string.IsNullOrEmpty(arr[i])) return true;
        }

        return false;
    }

    internal long[] ExportTrimmedIntArray(int characterIndex, CharacterSlotSchema schema)
    {
        CharacterRecord rec = _characters[characterIndex];
        long[]? arr = rec.IntSlots[schema.DenseCharaVarIndex];
        if (arr is null)
        {
            if (schema.GlobalSlotId == RelationSlotId && _replaceConfig.RelationDef != 0)
            {
                var rel = new long[schema.TotalLength];
                rel.AsSpan().Fill(_replaceConfig.RelationDef);
                return rel;
            }

            if (schema.GlobalSlotId == StainSlotId)
            {
                IReadOnlyList<long> defs = _replaceConfig.StainDefault;
                int lastDef = -1;
                for (int i = Math.Min(schema.TotalLength, defs.Count) - 1; i >= 0; i--)
                {
                    if (defs[i] != 0L) { lastDef = i; break; }
                }

                if (lastDef < 0) return [];
                var stain = new long[lastDef + 1];
                for (int i = 0; i <= lastDef; i++) stain[i] = defs[i];
                return stain;
            }

            return [];
        }

        int last = -1;
        for (int i = Math.Min(schema.TotalLength, arr.Length) - 1; i >= 0; i--)
        {
            if (arr[i] != 0L) { last = i; break; }
        }

        if (last < 0)
        {
            return [];
        }

        var trimmed = new long[last + 1];
        arr.AsSpan(0, last + 1).CopyTo(trimmed);
        return trimmed;
    }

    internal string[] ExportTrimmedStrArray(int characterIndex, CharacterSlotSchema schema)
    {
        string?[]? arr = _characters[characterIndex].StrSlots[schema.DenseCharaVarIndex];
        if (arr is null)
        {
            return [];
        }

        int last = -1;
        for (int i = Math.Min(schema.TotalLength, arr.Length) - 1; i >= 0; i--)
        {
            if (!string.IsNullOrEmpty(arr[i])) { last = i; break; }
        }

        if (last < 0)
        {
            return [];
        }

        var trimmed = new string[last + 1];
        for (int i = 0; i <= last; i++)
        {
            trimmed[i] = arr[i] ?? string.Empty;
        }

        return trimmed;
    }

    internal long ReadFlatInt(int characterIndex, CharacterSlotSchema schema, int flat) =>
        ReadRecordInt(_characters[characterIndex], schema, flat);

    internal string ReadFlatStr(int characterIndex, CharacterSlotSchema schema, int flat) =>
        ReadRecordStr(_characters[characterIndex], schema, flat);

    internal void WriteFlatInt(int characterIndex, CharacterSlotSchema schema, int flat, long value) =>
        WriteIntAt(characterIndex, schema, flat, value);

    internal void WriteFlatStr(int characterIndex, CharacterSlotSchema schema, int flat, string? value) =>
        WriteStrAt(characterIndex, schema, flat, value);
}
