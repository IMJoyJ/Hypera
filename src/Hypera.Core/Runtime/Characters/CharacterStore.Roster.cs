using Hypera.Bytecode;
using Hypera.Data;

namespace Hypera.Runtime;

public sealed partial class CharacterStore
{
    // -------------------------------------------------------------------------
    // Character Roster Operations
    // -------------------------------------------------------------------------

    /// <summary>
    /// <c>ADDCHARA</c>: adds a character from CSV template <paramref name="templateCharacterNo"/>.
    /// If CSV templates have been registered, throws if the requested template does not exist;
    /// if no templates are registered (synthetic/unit-test mode), creates a character with <c>NO = templateCharacterNo</c>.
    /// </summary>
    public int AddCharacter(long templateCharacterNo)
    {
        int id = checked((int)templateCharacterNo);
        if (_templates.TryGetValue(id, out CharacterTemplate? tmpl))
        {
            return AddFromTemplate(tmpl, isSp: false);
        }

        if (_templates.Count > 0 || _spTemplates.Count > 0)
        {
            throw new InvalidOperationException($"Undefined character template NO={templateCharacterNo}.");
        }

        int idx = AddVoidCharacter();
        if (NoSlotId >= 0)
        {
            SetInt0D(idx, NoSlotId, templateCharacterNo);
        }

        return idx;
    }

    /// <summary>
    /// <c>ADDSPCHARA</c>: adds an SP character (requires <c>CompatiSPChara</c> when enforced; sets <c>CFLAG:0 = 1</c> when using standard template).
    /// </summary>
    public int AddSpCharacter(long templateCharacterNo, bool enforceCompatiSwitch = false)
    {
        if (enforceCompatiSwitch && !_compilerOptions.CompatiSPChara)
        {
            throw new InvalidOperationException("ADDSPCHARA is disabled unless CompatiSPChara is enabled.");
        }

        int id = checked((int)templateCharacterNo);
        if (_spTemplates.TryGetValue(id, out CharacterTemplate? spTmpl))
        {
            int spIdx = AddFromTemplate(spTmpl, isSp: true);
            if (CFlagSlotId >= 0 && !spTmpl.CFlag.ContainsKey(0))
            {
                SetInt1D(spIdx, CFlagSlotId, 0, 1L);
            }

            return spIdx;
        }

        if (_templates.TryGetValue(id, out CharacterTemplate? stdTmpl))
        {
            int idx = AddFromTemplate(stdTmpl, isSp: true);
            if (CFlagSlotId >= 0)
            {
                SetInt1D(idx, CFlagSlotId, 0, 1L);
            }

            return idx;
        }

        if (_templates.Count > 0 || _spTemplates.Count > 0)
        {
            throw new InvalidOperationException($"Undefined SP character template NO={templateCharacterNo}.");
        }

        int voidIdx = AddVoidCharacter();
        _characters[voidIdx].IsSp = true;
        if (NoSlotId >= 0)
        {
            SetInt0D(voidIdx, NoSlotId, templateCharacterNo);
        }

        if (CFlagSlotId >= 0)
        {
            SetInt1D(voidIdx, CFlagSlotId, 0, 1L);
        }

        return voidIdx;
    }

    /// <summary>
    /// <c>ADDDEFCHARA</c>: adds CSV character 0 (or void fallback) and optional <paramref name="defaultCharaNo"/> (&gt; 0).
    /// </summary>
    public void AddDefaultCharacters(long defaultCharaNo = -1)
    {
        AddCharacterOrVoid(0);
        if (defaultCharaNo > 0)
        {
            AddCharacterOrVoid(defaultCharaNo);
        }
    }

    public int AddCharacterOrVoid(long csvNo)
    {
        if (csvNo >= int.MinValue && csvNo <= int.MaxValue && _templates.TryGetValue((int)csvNo, out CharacterTemplate? tmpl))
        {
            return AddFromTemplate(tmpl, isSp: false);
        }

        int idx = AddVoidCharacter();
        if (NoSlotId >= 0)
        {
            SetInt0D(idx, NoSlotId, csvNo);
        }

        return idx;
    }

    /// <summary>
    /// <c>ADDVOIDCHARA</c>: creates a blank character with default <c>RELATION</c> and <c>STAIN</c> arrays.
    /// </summary>
    public int AddVoidCharacter()
    {
        CharacterRecord record = AllocateBlankRecord();
        ApplyDefaultStainAndRelation(record);
        int index = _characters.Count;
        _characters.Add(record);
        return index;
    }

    public void RemoveCharacterAt(int characterIndex)
    {
        ValidateCharacterIndex(characterIndex);
        _characters.RemoveAt(characterIndex);
    }

    public void DeleteCharacters(ReadOnlySpan<long> indices)
    {
        if (indices.IsEmpty)
        {
            return;
        }

        if (indices.Length == 1)
        {
            RemoveCharacterAt(checked((int)indices[0]));
            return;
        }

        int[] sorted = new int[indices.Length];
        var seen = new HashSet<int>(indices.Length);
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = checked((int)indices[i]);
            ValidateCharacterIndex(idx);
            if (!seen.Add(idx))
            {
                throw new InvalidOperationException($"Duplicate character index {idx} in DELCHARA.");
            }

            sorted[i] = idx;
        }

        Array.Sort(sorted);
        for (int i = sorted.Length - 1; i >= 0; i--)
        {
            _characters.RemoveAt(sorted[i]);
        }
    }

    public void ClearCharacters() => _characters.Clear();

    public void SwapCharacters(int indexA, int indexB)
    {
        ValidateCharacterIndex(indexA);
        ValidateCharacterIndex(indexB);
        if (indexA != indexB)
        {
            (_characters[indexA], _characters[indexB]) = (_characters[indexB], _characters[indexA]);
        }
    }

    public void CopyCharacter(int sourceIndex, int destIndex)
    {
        ValidateCharacterIndex(sourceIndex);
        ValidateCharacterIndex(destIndex);
        if (sourceIndex == destIndex)
        {
            return;
        }

        _characters[destIndex] = _characters[sourceIndex].CloneDeep(_cowEpoch);
    }

    public int AddCopyCharacter(int sourceIndex)
    {
        ValidateCharacterIndex(sourceIndex);
        int newIdx = _characters.Count;
        _characters.Add(_characters[sourceIndex].CloneDeep(_cowEpoch));
        return newIdx;
    }

    /// <summary>
    /// <c>PICKUPCHARA</c>: retains only characters in <paramref name="keepIndices"/> in the specified order,
    /// remapping <c>MASTER</c>, <c>TARGET</c>, and <c>ASSI</c> on the bound <see cref="VariableStore"/>.
    /// </summary>
    public void PickUpCharacters(ReadOnlySpan<long> keepIndices)
    {
        long oldTarget = _variableStore?.Target ?? -1L;
        long oldAssi = _variableStore?.Assi ?? -1L;
        long oldMaster = _variableStore?.Master ?? -1L;

        long newTarget = -1L;
        long newAssi = -1L;
        long newMaster = -1L;

        var picked = new List<CharacterRecord>(keepIndices.Length);
        var seen = new HashSet<int>();

        for (int i = 0; i < keepIndices.Length; i++)
        {
            long rawIdx = keepIndices[i];
            if (rawIdx < 0)
            {
                continue;
            }

            int idx = checked((int)rawIdx);
            ValidateCharacterIndex(idx);
            if (!seen.Add(idx))
            {
                continue;
            }

            int newPos = picked.Count;
            picked.Add(_characters[idx]);

            if (newTarget < 0 && idx == oldTarget)
            {
                newTarget = newPos;
            }

            if (newAssi < 0 && idx == oldAssi)
            {
                newAssi = newPos;
            }

            if (newMaster < 0 && idx == oldMaster)
            {
                newMaster = newPos;
            }
        }

        _characters.Clear();
        _characters.AddRange(picked);

        if (_variableStore is not null)
        {
            _variableStore.Target = newTarget;
            _variableStore.Assi = newAssi;
            _variableStore.Master = newMaster;
        }
    }

    /// <summary>
    /// <c>SORTCHARA</c>: stably sorts characters by any built-in or user-defined character variable,
    /// optionally keeping <c>MASTER</c> fixed at its current index and updating <c>MASTER</c>/<c>TARGET</c>/<c>ASSI</c>.
    /// </summary>
    public void SortCharacters(
        int sortGlobalSlotId = -1,
        ReadOnlySpan<long> subIndices = default,
        bool ascending = true,
        bool fixMaster = true)
    {
        if (_characters.Count <= 1)
        {
            return;
        }

        int slotId = sortGlobalSlotId >= 0 ? sortGlobalSlotId : NoSlotId;
        CharacterSlotSchema schema = GetSchemaOrThrow(slotId);
        int flatSubIndex = ComputeSubFlatIndex(schema, subIndices);

        long masterIdx = _variableStore?.Master ?? -1L;
        long targetIdx = _variableStore?.Target ?? -1L;
        long assiIdx = _variableStore?.Assi ?? -1L;

        CharacterRecord? masterRec = (ulong)masterIdx < (ulong)_characters.Count ? _characters[(int)masterIdx] : null;
        CharacterRecord? targetRec = (ulong)targetIdx < (ulong)_characters.Count ? _characters[(int)targetIdx] : null;
        CharacterRecord? assiRec = (ulong)assiIdx < (ulong)_characters.Count ? _characters[(int)assiIdx] : null;

        if (fixMaster && masterRec is not null && _characters.Count <= 2)
        {
            return;
        }

        int totalCount = _characters.Count;
        var entries = new List<(CharacterRecord Rec, int OriginalOrder)>(totalCount);
        for (int i = 0; i < totalCount; i++)
        {
            if (fixMaster && ReferenceEquals(_characters[i], masterRec))
            {
                continue;
            }

            entries.Add((_characters[i], i));
        }

        if (schema.ValueKind == VariableValueKind.Int)
        {
            entries.Sort((a, b) =>
            {
                long ka = ReadRecordInt(a.Rec, schema, flatSubIndex);
                long kb = ReadRecordInt(b.Rec, schema, flatSubIndex);
                int cmp = ascending ? ka.CompareTo(kb) : kb.CompareTo(ka);
                return cmp != 0 ? cmp : a.OriginalOrder.CompareTo(b.OriginalOrder);
            });
        }
        else if (schema.ValueKind == VariableValueKind.Real)
        {
            entries.Sort((a, b) =>
            {
                double ka = BitConverter.Int64BitsToDouble(ReadRecordInt(a.Rec, schema, flatSubIndex));
                double kb = BitConverter.Int64BitsToDouble(ReadRecordInt(b.Rec, schema, flatSubIndex));
                int cmp = ascending ? ka.CompareTo(kb) : kb.CompareTo(ka);
                return cmp != 0 ? cmp : a.OriginalOrder.CompareTo(b.OriginalOrder);
            });
        }
        else
        {
            entries.Sort((a, b) =>
            {
                string ka = ReadRecordStr(a.Rec, schema, flatSubIndex);
                string kb = ReadRecordStr(b.Rec, schema, flatSubIndex);
                int cmp = ascending ? string.CompareOrdinal(ka, kb) : string.CompareOrdinal(kb, ka);
                return cmp != 0 ? cmp : a.OriginalOrder.CompareTo(b.OriginalOrder);
            });
        }

        _characters.Clear();
        for (int i = 0; i < entries.Count; i++)
        {
            _characters.Add(entries[i].Rec);
        }

        if (fixMaster && masterRec is not null)
        {
            int insertAt = Math.Clamp((int)masterIdx, 0, _characters.Count);
            _characters.Insert(insertAt, masterRec);
        }

        if (_variableStore is not null)
        {
            if (masterRec is not null && !fixMaster)
            {
                _variableStore.Master = _characters.IndexOf(masterRec);
            }

            if (targetRec is not null)
            {
                _variableStore.Target = _characters.IndexOf(targetRec);
            }

            if (assiRec is not null)
            {
                _variableStore.Assi = _characters.IndexOf(assiRec);
            }
        }
    }

    public int GetChara(long charaNo, long spFlag = 0)
    {
        if (NoSlotId < 0)
        {
            return -1;
        }

        bool checkSp = _compilerOptions.CompatiSPChara && spFlag != 0;
        for (int i = 0; i < _characters.Count; i++)
        {
            if (GetCharacterNo(i) != charaNo)
            {
                continue;
            }

            if (_compilerOptions.CompatiSPChara)
            {
                bool isSp = IsSpCharacter(i);
                if (isSp != checkSp)
                {
                    continue;
                }
            }

            return i;
        }

        return -1;
    }

    public int GetSpChara(long charaNo)
    {
        if (!_compilerOptions.CompatiSPChara || NoSlotId < 0)
        {
            return -1;
        }

        for (int i = 0; i < _characters.Count; i++)
        {
            if (GetCharacterNo(i) == charaNo && IsSpCharacter(i))
            {
                return i;
            }
        }

        return -1;
    }

    public bool IsSpCharacter(int characterIndex)
    {
        ValidateCharacterIndex(characterIndex);
        if (_characters[characterIndex].IsSp)
        {
            return true;
        }

        return CFlagSlotId >= 0 && GetInt1D(characterIndex, CFlagSlotId, 0) != 0;
    }

    public long FindCharaInt(
        int globalSlotId,
        ReadOnlySpan<long> subIndices,
        long targetValue,
        int start = 0,
        int end = -1,
        bool last = false)
    {
        int actualEnd = end < 0 ? _characters.Count : end;
        ValidateCharaRange(start, actualEnd);
        if (start >= actualEnd)
        {
            return -1L;
        }

        CharacterSlotSchema schema = GetSchemaOrThrow(globalSlotId);
        int flatIdx = ComputeSubFlatIndex(schema, subIndices);

        if (last)
        {
            for (int c = actualEnd - 1; c >= start; c--)
            {
                if (ReadRecordInt(_characters[c], schema, flatIdx) == targetValue)
                {
                    return c;
                }
            }
        }
        else
        {
            for (int c = start; c < actualEnd; c++)
            {
                if (ReadRecordInt(_characters[c], schema, flatIdx) == targetValue)
                {
                    return c;
                }
            }
        }

        return -1L;
    }

    public long FindCharaStr(
        int globalSlotId,
        ReadOnlySpan<long> subIndices,
        string targetValue,
        int start = 0,
        int end = -1,
        bool last = false)
    {
        int actualEnd = end < 0 ? _characters.Count : end;
        ValidateCharaRange(start, actualEnd);
        if (start >= actualEnd)
        {
            return -1L;
        }

        CharacterSlotSchema schema = GetSchemaOrThrow(globalSlotId);
        int flatIdx = ComputeSubFlatIndex(schema, subIndices);
        int dense = schema.DenseCharaVarIndex;
        string needle = targetValue ?? string.Empty;

        if (last)
        {
            for (int c = actualEnd - 1; c >= start; c--)
            {
                string val = GetResolvedCharaStr(c, schema, flatIdx);
                if (string.Equals(val, needle, StringComparison.Ordinal))
                {
                    return c;
                }
            }
        }
        else
        {
            for (int c = start; c < actualEnd; c++)
            {
                string val = GetResolvedCharaStr(c, schema, flatIdx);
                if (string.Equals(val, needle, StringComparison.Ordinal))
                {
                    return c;
                }
            }
        }

        return -1L;
    }

    public void ResetStain(int characterIndex)
    {
        ValidateCharacterIndex(characterIndex);
        if (StainSlotId < 0 || !TryGetSchema(StainSlotId, out CharacterSlotSchema? stainSchema) || stainSchema is null)
        {
            return;
        }

        // Virtual StainDefault handles null arrays with zero allocation
        int stainDense = stainSchema.DenseCharaVarIndex;
        if (_characters[characterIndex].IntSlots[stainDense] is null)
        {
            return;
        }

        CharacterRecord stainRec = EnsureMutableRecordShallow(characterIndex);
        stainRec.IntSlots[stainDense] = null;
        stainRec.IntSlotEpochs[stainDense] = _cowEpoch;
    }

    public void ClearCharacterSlot(int characterIndex, int slotId)
    {
        ValidateCharacterIndex(characterIndex);
        if (!TryGetSchema(slotId, out CharacterSlotSchema? schema) || schema is null)
        {
            return;
        }

        int dense = schema.DenseCharaVarIndex;
        if (schema.ValueKind != VariableValueKind.Str)
        {
            if (slotId == RelationSlotId && _replaceConfig.RelationDef != 0)
            {
                GetRawIntArray(characterIndex, slotId).AsSpan().Clear();
            }
            else if (slotId == StainSlotId && HasNonZeroStainDefault())
            {
                GetRawIntArray(characterIndex, slotId).AsSpan().Clear();
            }
            else
            {
                if (_characters[characterIndex].IntSlots[dense] is null)
                {
                    return;
                }

                CharacterRecord rec = EnsureMutableRecordShallow(characterIndex);
                rec.IntSlots[dense] = null;
                rec.IntSlotEpochs[dense] = _cowEpoch;
            }
        }
        else
        {
            if (_characters[characterIndex].StrSlots[dense] is null)
            {
                return;
            }

            CharacterRecord rec = EnsureMutableRecordShallow(characterIndex);
            rec.StrSlots[dense] = null;
            rec.StrSlotEpochs[dense] = _cowEpoch;
        }
    }

    public int AllocatedSlotArrayCount
    {
        get
        {
            int count = 0;
            for (int c = 0; c < _characters.Count; c++)
            {
                CharacterRecord rec = _characters[c];
                for (int i = 0; i < rec.IntSlots.Length; i++) if (rec.IntSlots[i] is not null) count++;
                for (int i = 0; i < rec.StrSlots.Length; i++) if (rec.StrSlots[i] is not null) count++;
            }

            return count;
        }
    }
}
