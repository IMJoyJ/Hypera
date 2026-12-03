using System.Runtime.CompilerServices;

namespace Hypera.Runtime;

public sealed partial class CharacterStore
{
    internal List<CharacterRecord> CloneRosterSnapshot()
    {
        var list = new List<CharacterRecord>(_characters.Count);
        for (int i = 0; i < _characters.Count; i++)
        {
            list.Add(_characters[i].CloneDeep());
        }

        return list;
    }

    internal void RestoreRosterSnapshot(List<CharacterRecord> snapshot)
    {
        _characters.Clear();
        for (int i = 0; i < snapshot.Count; i++)
        {
            _characters.Add(snapshot[i].CloneDeep(_cowEpoch));
        }
    }

    internal CharacterStoreUndoSnapshot CaptureCowSnapshot()
    {
        AdvanceCowEpoch();
        return new CharacterStoreUndoSnapshot(
            _characters.ToArray(),
            _intSchemas.ToArray(),
            _strSchemas.ToArray());
    }

    internal void RestoreCowSnapshot(CharacterStoreUndoSnapshot snapshot)
    {
        _characters.Clear();
        _characters.AddRange(snapshot.Characters);

        bool schemaChanged = snapshot.IntSchemas.Length != _intSchemas.Count || snapshot.StrSchemas.Length != _strSchemas.Count;
        if (!schemaChanged)
        {
            for (int i = 0; i < snapshot.IntSchemas.Length; i++)
            {
                if (!ReferenceEquals(snapshot.IntSchemas[i], _intSchemas[i]))
                {
                    schemaChanged = true;
                    break;
                }
            }
        }

        if (!schemaChanged)
        {
            for (int i = 0; i < snapshot.StrSchemas.Length; i++)
            {
                if (!ReferenceEquals(snapshot.StrSchemas[i], _strSchemas[i]))
                {
                    schemaChanged = true;
                    break;
                }
            }
        }

        if (schemaChanged)
        {
            _intSchemas.Clear();
            _intSchemas.AddRange(snapshot.IntSchemas);
            _strSchemas.Clear();
            _strSchemas.AddRange(snapshot.StrSchemas);
            _schemasByName.Clear();
            Array.Clear(_slotLookup);
            foreach (CharacterSlotSchema s in _intSchemas)
            {
                _schemasByName[s.Name] = s;
                EnsureSlotLookupCapacity(s.GlobalSlotId);
                _slotLookup[s.GlobalSlotId] = s;
            }

            foreach (CharacterSlotSchema s in _strSchemas)
            {
                _schemasByName[s.Name] = s;
                EnsureSlotLookupCapacity(s.GlobalSlotId);
                _slotLookup[s.GlobalSlotId] = s;
            }
        }

        AdvanceCowEpoch();
    }

    internal bool TrySplitLiveCharacterForRef(object arrayRef, out object? newLiveArray)
    {
        for (int c = 0; c < _characters.Count; c++)
        {
            CharacterRecord rec = _characters[c];
            for (int i = 0; i < rec.IntSlots.Length; i++)
            {
                if (ReferenceEquals(rec.IntSlots[i], arrayRef))
                {
                    CharacterRecord mutable = EnsureMutableRecordShallow(c);
                    EnsureMutableIntSlot(mutable, i);
                    newLiveArray = mutable.IntSlots[i];
                    return newLiveArray is not null;
                }
            }

            for (int i = 0; i < rec.StrSlots.Length; i++)
            {
                if (ReferenceEquals(rec.StrSlots[i], arrayRef))
                {
                    CharacterRecord mutable = EnsureMutableRecordShallow(c);
                    EnsureMutableStrSlot(mutable, i);
                    newLiveArray = mutable.StrSlots[i];
                    return newLiveArray is not null;
                }
            }
        }

        newLiveArray = null;
        return false;
    }

    private void AdvanceCowEpoch()
    {
        if (_cowEpoch == uint.MaxValue)
        {
            for (int i = 0; i < _characters.Count; i++)
            {
                CharacterRecord rec = _characters[i];
                rec.CowEpoch = 0;
                Array.Clear(rec.IntSlotEpochs);
                Array.Clear(rec.StrSlotEpochs);
            }

            _cowEpoch = 1;
            return;
        }

        _cowEpoch++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private CharacterRecord EnsureMutableRecordShallow(int characterIndex)
    {
        CharacterRecord rec = _characters[characterIndex];
        if (rec.CowEpoch != _cowEpoch)
        {
            rec = rec.CloneShallow(_cowEpoch);
            _characters[characterIndex] = rec;
        }

        return rec;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureMutableIntSlot(CharacterRecord rec, int denseIndex)
    {
        long[]? arr = rec.IntSlots[denseIndex];
        if (arr is not null && rec.IntSlotEpochs[denseIndex] != _cowEpoch)
        {
            var copy = new long[arr.Length];
            arr.AsSpan().CopyTo(copy);
            rec.IntSlots[denseIndex] = copy;
            rec.IntSlotEpochs[denseIndex] = _cowEpoch;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureMutableStrSlot(CharacterRecord rec, int denseIndex)
    {
        string?[]? arr = rec.StrSlots[denseIndex];
        if (arr is not null && rec.StrSlotEpochs[denseIndex] != _cowEpoch)
        {
            var copy = new string?[arr.Length];
            arr.AsSpan().CopyTo(copy);
            rec.StrSlots[denseIndex] = copy;
            rec.StrSlotEpochs[denseIndex] = _cowEpoch;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteIntAt(int characterIndex, CharacterSlotSchema schema, int flat, long value)
    {
        CharacterRecord rec = _characters[characterIndex];
        // No-op write guard: skip shallow & per-slot CoW cloning entirely when value is unchanged!
        if (ReadRecordInt(rec, schema, flat) == value)
        {
            return;
        }

        rec = EnsureMutableRecordShallow(characterIndex);
        EnsureMutableIntSlot(rec, schema.DenseCharaVarIndex);
        WriteRecordInt(rec, schema, flat, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteStrAt(int characterIndex, CharacterSlotSchema schema, int flat, string? value)
    {
        string norm = value ?? string.Empty;
        CharacterRecord rec = _characters[characterIndex];
        if (string.Equals(ReadRecordStr(rec, schema, flat), norm, StringComparison.Ordinal))
        {
            return;
        }

        rec = EnsureMutableRecordShallow(characterIndex);
        EnsureMutableStrSlot(rec, schema.DenseCharaVarIndex);
        WriteRecordStr(rec, schema, flat, norm);
    }
}
