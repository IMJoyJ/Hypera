namespace Hypera.Runtime;

public sealed partial class CharacterStore
{
    // -------------------------------------------------------------------------
    // CVARSET / CMATCH / SUMCARRAY / MAXCARRAY / MINCARRAY / INRANGECARRAY
    // -------------------------------------------------------------------------

    public void CVarSetInt(int slotId, ReadOnlySpan<long> subIndices, long value, int startChara = 0, int endChara = -1)
    {
        if (_characters.Count == 0)
        {
            return;
        }

        int actualEnd = endChara < 0 ? _characters.Count : endChara;
        ValidateCharaRange(startChara, actualEnd);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, subIndices);
        for (int c = startChara; c < actualEnd; c++)
        {
            WriteIntAt(c, schema, flat, value);
        }
    }

    public void CVarSetStr(int slotId, ReadOnlySpan<long> subIndices, string value, int startChara = 0, int endChara = -1)
    {
        if (_characters.Count == 0)
        {
            return;
        }

        int actualEnd = endChara < 0 ? _characters.Count : endChara;
        ValidateCharaRange(startChara, actualEnd);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, subIndices);
        for (int c = startChara; c < actualEnd; c++)
        {
            WriteStrAt(c, schema, flat, value);
        }
    }

    public long CMatchInt(int slotId, ReadOnlySpan<long> subIndices, long target, int startChara = 0, int endChara = -1)
    {
        int actualEnd = endChara < 0 ? _characters.Count : endChara;
        ValidateCharaRange(startChara, actualEnd);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, subIndices);

        long matches = 0;
        for (int c = startChara; c < actualEnd; c++)
        {
            if (ReadRecordInt(_characters[c], schema, flat) == target)
            {
                matches++;
            }
        }

        return matches;
    }

    public long CMatchStr(int slotId, ReadOnlySpan<long> subIndices, string target, int startChara = 0, int endChara = -1)
    {
        int actualEnd = endChara < 0 ? _characters.Count : endChara;
        ValidateCharaRange(startChara, actualEnd);
        CharacterSlotSchema schema = GetStrSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, subIndices);
        string needle = target ?? string.Empty;

        long matches = 0;
        for (int c = startChara; c < actualEnd; c++)
        {
            if (string.Equals(GetResolvedCharaStr(c, schema, flat), needle, StringComparison.Ordinal))
            {
                matches++;
            }
        }

        return matches;
    }

    public long SumCArray(int slotId, ReadOnlySpan<long> subIndices, int startChara = 0, int endChara = -1)
    {
        int actualEnd = endChara < 0 ? _characters.Count : endChara;
        ValidateCharaRange(startChara, actualEnd);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, subIndices);

        long sum = 0;
        for (int c = startChara; c < actualEnd; c++)
        {
            unchecked
            {
                sum += ReadRecordInt(_characters[c], schema, flat);
            }
        }

        return sum;
    }

    public long MaxCArray(int slotId, ReadOnlySpan<long> subIndices, int startChara = 0, int endChara = -1, bool isMax = true)
    {
        int actualEnd = endChara < 0 ? _characters.Count : endChara;
        ValidateCharaRange(startChara, actualEnd);
        if (startChara >= actualEnd)
        {
            throw new ArgumentOutOfRangeException(nameof(startChara), "Character range for MAXCARRAY/MINCARRAY cannot be empty.");
        }

        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, subIndices);

        long best = ReadRecordInt(_characters[startChara], schema, flat);
        for (int c = startChara + 1; c < actualEnd; c++)
        {
            long v = ReadRecordInt(_characters[c], schema, flat);
            if (isMax ? v > best : v < best)
            {
                best = v;
            }
        }

        return best;
    }

    public long InRangeCArray(int slotId, ReadOnlySpan<long> subIndices, long min, long max, int startChara = 0, int endChara = -1)
    {
        int actualEnd = endChara < 0 ? _characters.Count : endChara;
        ValidateCharaRange(startChara, actualEnd);
        CharacterSlotSchema schema = GetIntSchemaOrThrow(slotId);
        int flat = ComputeSubFlatIndex(schema, subIndices);

        long count = 0;
        for (int c = startChara; c < actualEnd; c++)
        {
            long v = ReadRecordInt(_characters[c], schema, flat);
            if (v >= min && v < max)
            {
                count++;
            }
        }

        return count;
    }
}
