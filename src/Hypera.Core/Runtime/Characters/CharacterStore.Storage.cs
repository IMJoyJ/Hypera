using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Data;

namespace Hypera.Runtime;

public sealed partial class CharacterStore
{
    // -------------------------------------------------------------------------
    // Private Helpers
    // -------------------------------------------------------------------------

    private int AddFromTemplate(CharacterTemplate tmpl, bool isSp)
    {
        CharacterRecord record = AllocateBlankRecord();
        record.IsSp = isSp || tmpl.IsSpChara;
        ApplyDefaultStainAndRelation(record);

        int idx = _characters.Count;
        _characters.Add(record);

        if (NoSlotId >= 0) SetInt0D(idx, NoSlotId, tmpl.Id);
        if (NameSlotId >= 0) SetStr0D(idx, NameSlotId, tmpl.Name);
        if (CallNameSlotId >= 0) SetStr0D(idx, CallNameSlotId, tmpl.CallName);
        if (NickNameSlotId >= 0) SetStr0D(idx, NickNameSlotId, tmpl.NickName);
        if (MasterNameSlotId >= 0) SetStr0D(idx, MasterNameSlotId, tmpl.MasterName);

        CopySparseIntDict(idx, MaxBaseSlotId, tmpl.MaxBase);
        CopySparseIntDict(idx, BaseSlotId, tmpl.MaxBase);
        CopySparseIntDict(idx, BaseSlotId, tmpl.Base);
        CopySparseIntDict(idx, AblSlotId, tmpl.Abl);
        CopySparseIntDict(idx, TalentSlotId, tmpl.Talent);
        CopySparseIntDict(idx, ExpSlotId, tmpl.Exp);
        CopySparseIntDict(idx, MarkSlotId, tmpl.Mark);
        CopySparseIntDict(idx, RelationSlotId, tmpl.Relation);
        CopySparseIntDict(idx, EquipSlotId, tmpl.Equip);
        CopySparseIntDict(idx, CFlagSlotId, tmpl.CFlag);
        CopySparseIntDict(idx, JuelSlotId, tmpl.Juel);
        CopySparseIntDict(idx, StainSlotId, tmpl.Stain);

        if (CStrSlotId >= 0 && tmpl.CStr.Count > 0 && TryGetSchema(CStrSlotId, out CharacterSlotSchema? cstrSchema) && cstrSchema is not null)
        {
            foreach ((int k, string v) in tmpl.CStr)
            {
                if ((uint)k < (uint)cstrSchema.TotalLength && !string.IsNullOrEmpty(v))
                {
                    WriteRecordStr(record, cstrSchema, k, v);
                }
            }
        }

        return idx;
    }

    private void CopySparseIntDict(int charaIndex, int slotId, IReadOnlyDictionary<int, long> values)
    {
        if (slotId < 0 || values.Count == 0 || !TryGetSchema(slotId, out CharacterSlotSchema? schema) || schema is null)
        {
            return;
        }

        CharacterRecord record = _characters[charaIndex];
        foreach ((int k, long v) in values)
        {
            if ((uint)k < (uint)schema.TotalLength)
            {
                WriteRecordInt(record, schema, k, v);
            }
        }
    }

    private CharacterRecord AllocateBlankRecord() =>
        new()
        {
            IntSlots = new long[]?[_intSchemas.Count],
            StrSlots = new string?[]?[_strSchemas.Count],
            IntSlotEpochs = new uint[_intSchemas.Count],
            StrSlotEpochs = new uint[_strSchemas.Count],
            CowEpoch = _cowEpoch,
        };

    private static void ApplyDefaultStainAndRelation(CharacterRecord record)
    {
        // RELATION (RelationDef) and STAIN (StainDefault) are served virtually when their slot arrays are null,
        // avoiding allocating 29 dense arrays for every character at ADDCHARA time.
        _ = record;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetVirtualDefaultInt(CharacterSlotSchema schema, int flat)
    {
        if (schema.GlobalSlotId == RelationSlotId)
        {
            return _replaceConfig.RelationDef;
        }

        if (schema.GlobalSlotId == StainSlotId)
        {
            IReadOnlyList<long> defs = _replaceConfig.StainDefault;
            return (uint)flat < (uint)defs.Count ? defs[flat] : 0L;
        }

        return 0L;
    }

    private bool HasNonZeroStainDefault()
    {
        IReadOnlyList<long> defs = _replaceConfig.StainDefault;
        for (int i = 0; i < defs.Count; i++)
        {
            if (defs[i] != 0L) return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long ReadRecordInt(CharacterRecord rec, CharacterSlotSchema schema, int flat)
    {
        long[]? arr = rec.IntSlots[schema.DenseCharaVarIndex];
        if (arr is not null)
        {
            if ((uint)flat < (uint)arr.Length)
            {
                return arr[flat];
            }

            return schema.GlobalSlotId == RelationSlotId ? _replaceConfig.RelationDef : 0L;
        }

        return GetVirtualDefaultInt(schema, flat);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteRecordInt(CharacterRecord rec, CharacterSlotSchema schema, int flat, long value)
    {
        int dense = schema.DenseCharaVarIndex;
        long[]? arr = rec.IntSlots[dense];
        if (arr is not null && (uint)flat < (uint)arr.Length)
        {
            arr[flat] = value;
            return;
        }

        WriteRecordIntSlow(rec, schema, dense, flat, value);
    }

    private void WriteRecordIntSlow(CharacterRecord rec, CharacterSlotSchema schema, int dense, int flat, long value)
    {
        long[]? arr = rec.IntSlots[dense];
        if (arr is null)
        {
            long defVal = GetVirtualDefaultInt(schema, flat);
            if (value == defVal)
            {
                return;
            }

            if (schema.GlobalSlotId == RelationSlotId && _replaceConfig.RelationDef != 0)
            {
                arr = new long[schema.TotalLength];
                arr.AsSpan().Fill(_replaceConfig.RelationDef);
            }
            else if (schema.GlobalSlotId == StainSlotId && HasNonZeroStainDefault())
            {
                IReadOnlyList<long> defs = _replaceConfig.StainDefault;
                int minNeed = Math.Max(flat, Math.Min(schema.TotalLength, defs.Count) - 1);
                arr = new long[ComputeGrowCapacity(0, minNeed, schema.TotalLength)];
                int copyN = Math.Min(arr.Length, defs.Count);
                for (int i = 0; i < copyN; i++) arr[i] = defs[i];
            }
            else
            {
                arr = new long[ComputeGrowCapacity(0, flat, schema.TotalLength)];
            }

            rec.IntSlots[dense] = arr;
            rec.IntSlotEpochs[dense] = _cowEpoch;
            arr[flat] = value;
            return;
        }

        long outOfRangeDef = schema.GlobalSlotId == RelationSlotId ? _replaceConfig.RelationDef : 0L;
        if (value == outOfRangeDef)
        {
            return;
        }

        int oldLen = arr.Length;
        int nextCap = ComputeGrowCapacity(oldLen, flat, schema.TotalLength);
        Array.Resize(ref arr, nextCap);
        if (outOfRangeDef != 0L)
        {
            arr.AsSpan(oldLen).Fill(outOfRangeDef);
        }

        rec.IntSlots[dense] = arr;
        rec.IntSlotEpochs[dense] = _cowEpoch;
        arr[flat] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string ReadRecordStr(CharacterRecord rec, CharacterSlotSchema schema, int flat)
    {
        string?[]? arr = rec.StrSlots[schema.DenseCharaVarIndex];
        return arr is not null && (uint)flat < (uint)arr.Length ? (arr[flat] ?? string.Empty) : string.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteRecordStr(CharacterRecord rec, CharacterSlotSchema schema, int flat, string? value)
    {
        string norm = value ?? string.Empty;
        int dense = schema.DenseCharaVarIndex;
        string?[]? arr = rec.StrSlots[dense];
        if (arr is not null && (uint)flat < (uint)arr.Length)
        {
            arr[flat] = norm.Length == 0 ? null : norm;
            return;
        }

        if (norm.Length == 0)
        {
            return;
        }

        int nextCap = ComputeGrowCapacity(arr?.Length ?? 0, flat, schema.TotalLength);
        if (arr is null)
        {
            arr = new string?[nextCap];
        }
        else
        {
            Array.Resize(ref arr, nextCap);
        }

        rec.StrSlots[dense] = arr;
        rec.StrSlotEpochs[dense] = _cowEpoch;
        arr[flat] = norm;
    }

    private long[] EnsureFullIntArray(CharacterRecord rec, CharacterSlotSchema schema)
    {
        int dense = schema.DenseCharaVarIndex;
        long[]? arr = rec.IntSlots[dense];
        if (arr is not null && arr.Length == schema.TotalLength)
        {
            return arr;
        }

        var full = new long[schema.TotalLength];
        if (arr is null)
        {
            if (schema.GlobalSlotId == RelationSlotId && _replaceConfig.RelationDef != 0)
            {
                full.AsSpan().Fill(_replaceConfig.RelationDef);
            }
            else if (schema.GlobalSlotId == StainSlotId)
            {
                IReadOnlyList<long> defs = _replaceConfig.StainDefault;
                int n = Math.Min(full.Length, defs.Count);
                for (int i = 0; i < n; i++) full[i] = defs[i];
            }
        }
        else
        {
            int copyN = Math.Min(arr.Length, full.Length);
            arr.AsSpan(0, copyN).CopyTo(full);
            if (schema.GlobalSlotId == RelationSlotId && _replaceConfig.RelationDef != 0 && copyN < full.Length)
            {
                full.AsSpan(copyN).Fill(_replaceConfig.RelationDef);
            }
        }

        rec.IntSlots[dense] = full;
        rec.IntSlotEpochs[dense] = _cowEpoch;
        return full;
    }

    private string[] EnsureFullStrArray(CharacterRecord rec, CharacterSlotSchema schema)
    {
        int dense = schema.DenseCharaVarIndex;
        string?[]? arr = rec.StrSlots[dense];
        if (arr is not null && arr.Length == schema.TotalLength)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                arr[i] ??= string.Empty;
            }

            return arr!;
        }

        var full = new string[schema.TotalLength];
        Array.Fill(full, string.Empty);
        if (arr is not null)
        {
            int n = Math.Min(arr.Length, full.Length);
            for (int i = 0; i < n; i++)
            {
                full[i] = arr[i] ?? string.Empty;
            }
        }

        rec.StrSlots[dense] = full;
        rec.StrSlotEpochs[dense] = _cowEpoch;
        return full;
    }

    private static int ComputeGrowCapacity(int currentLength, int requiredIndex, int totalLength)
    {
        if (totalLength <= 16)
        {
            return totalLength;
        }

        int cap = Math.Max(16, currentLength);
        int target = requiredIndex + 1;
        while (cap < target && cap < totalLength)
        {
            cap <<= 1;
        }

        return Math.Min(cap, totalLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string GetResolvedCharaStr(int charaIndex, CharacterSlotSchema schema, int flatIndex)
    {
        CharacterRecord rec = _characters[charaIndex];
        string val = ReadRecordStr(rec, schema, flatIndex);
        if (val.Length == 0 && _compilerOptions.CompatiCALLNAME && schema.GlobalSlotId == CallNameSlotId && NameSlotId >= 0)
        {
            CharacterSlotSchema nameSchema = GetStrSchemaOrThrow(NameSlotId);
            return ReadRecordStr(rec, nameSchema, 0);
        }

        return val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeSubFlatIndex(CharacterSlotSchema schema, ReadOnlySpan<long> subIndices)
    {
        if (schema.SubRank == 0)
        {
            if (subIndices.IsEmpty || (subIndices.Length == 1 && subIndices[0] == 0))
            {
                return 0;
            }

            ThrowSubIndexOutOfRange(schema, subIndices[0]);
        }

        if (subIndices.IsEmpty)
        {
            return 0;
        }

        long i0 = subIndices[0];
        if ((ulong)i0 >= (ulong)schema.Dim0)
        {
            ThrowSubIndexOutOfRange(schema, i0);
        }

        if (schema.SubRank == 1)
        {
            return (int)i0;
        }

        long i1 = subIndices.Length >= 2 ? subIndices[1] : 0;
        if ((ulong)i1 >= (ulong)schema.Dim1)
        {
            ThrowSubIndexOutOfRange(schema, i1);
        }

        if (schema.SubRank == 2)
        {
            return ((int)i0 * schema.Dim1) + (int)i1;
        }

        long i2 = subIndices.Length >= 3 ? subIndices[2] : 0;
        if ((ulong)i2 >= (ulong)schema.Dim2)
        {
            ThrowSubIndexOutOfRange(schema, i2);
        }

        return ((((int)i0 * schema.Dim1) + (int)i1) * schema.Dim2) + (int)i2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private CharacterSlotSchema GetSchemaOrThrow(int slotId)
    {
        if ((uint)slotId < (uint)_slotLookup.Length && _slotLookup[slotId] is CharacterSlotSchema s)
        {
            return s;
        }

        throw new KeyNotFoundException($"Slot ID {slotId} is not a registered character variable.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private CharacterSlotSchema GetIntSchemaOrThrow(int slotId)
    {
        CharacterSlotSchema s = GetSchemaOrThrow(slotId);
        if (s.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Character variable '{s.Name}' is not a numeric variable.");
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private CharacterSlotSchema GetStrSchemaOrThrow(int slotId)
    {
        CharacterSlotSchema s = GetSchemaOrThrow(slotId);
        if (s.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Character variable '{s.Name}' is not a string variable.");
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateCharacterIndex(int characterIndex)
    {
        if ((uint)characterIndex >= (uint)_characters.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(characterIndex),
                characterIndex,
                $"Character index {characterIndex} is out of bounds [0..{_characters.Count}).");
        }
    }

    private void ValidateCharaRange(int start, int end)
    {
        if (start < 0 || end < 0 || start > _characters.Count || end > _characters.Count || (start >= _characters.Count && _characters.Count > 0 && start != end))
        {
            throw new ArgumentOutOfRangeException(nameof(start), $"Character range [{start}..{end}) is outside [0..{_characters.Count}).");
        }
    }

    private static void ThrowSubIndexOutOfRange(CharacterSlotSchema schema, long badIndex) =>
        throw new IndexOutOfRangeException($"Sub-index {badIndex} is out of bounds for character variable '{schema.Name}'.");

    private void EnsureSlotLookupCapacity(int slotId)
    {
        if (slotId >= _slotLookup.Length)
        {
            int nextSize = Math.Max(_slotLookup.Length * 2, slotId + 64);
            Array.Resize(ref _slotLookup, nextSize);
        }
    }

    private void CacheBuiltinSlotId(string name, int slotId)
    {
        switch (name.ToUpperInvariant())
        {
            case "NO": NoSlotId = slotId; break;
            case "ISASSI": IsAssiSlotId = slotId; break;
            case "NAME": NameSlotId = slotId; break;
            case "CALLNAME": CallNameSlotId = slotId; break;
            case "NICKNAME": NickNameSlotId = slotId; break;
            case "MASTERNAME": MasterNameSlotId = slotId; break;
            case "BASE": BaseSlotId = slotId; break;
            case "MAXBASE": MaxBaseSlotId = slotId; break;
            case "ABL": AblSlotId = slotId; break;
            case "TALENT": TalentSlotId = slotId; break;
            case "EXP": ExpSlotId = slotId; break;
            case "MARK": MarkSlotId = slotId; break;
            case "PALAM": PalamSlotId = slotId; break;
            case "SOURCE": SourceSlotId = slotId; break;
            case "EX": ExSlotId = slotId; break;
            case "CFLAG": CFlagSlotId = slotId; break;
            case "JUEL": JuelSlotId = slotId; break;
            case "RELATION": RelationSlotId = slotId; break;
            case "EQUIP": EquipSlotId = slotId; break;
            case "TEQUIP": TequipSlotId = slotId; break;
            case "STAIN": StainSlotId = slotId; break;
            case "GOTJUEL": GotJuelSlotId = slotId; break;
            case "NOWEX": NowExSlotId = slotId; break;
            case "DOWNBASE": DownBaseSlotId = slotId; break;
            case "CUP": CupSlotId = slotId; break;
            case "CDOWN": CdownSlotId = slotId; break;
            case "TCVAR": TcvarSlotId = slotId; break;
            case "CSTR": CStrSlotId = slotId; break;
            case "CDFLAG": CdFlagSlotId = slotId; break;
        }
    }
}
