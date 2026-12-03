using System.Data;
using Hypera.Bytecode;
using Hypera.Data;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    // -------------------------------------------------------------------------
    // Keyword / ERD / GETNUM / ERDNAME Resolution
    // -------------------------------------------------------------------------

    public bool TryResolveKeywordIndex(string variableName, int dimension, string keyword, out long index)
    {
        index = -1L;
        if (string.IsNullOrEmpty(variableName) || string.IsNullOrEmpty(keyword))
        {
            return false;
        }

        string upperVar = variableName.ToUpperInvariant();
        int dim1Based = dimension <= 0 ? 1 : dimension;

        // 1. Check ERD dictionary if enabled
        if (_compilerOptions.UseERD &&
            _erdNameToIndex.TryGetValue((upperVar, dim1Based), out Dictionary<string, long>? erdDict) &&
            erdDict.TryGetValue(keyword, out index))
        {
            return true;
        }

        // 2. Check CSV *NAME tables (e.g. ABL -> ABLNAME, CDFLAG dim1/2 -> CDFLAGNAME1/2, RELATION -> Chara template Name/CallName!)
        if (string.Equals(upperVar, "CDFLAG", StringComparison.Ordinal))
        {
            string cdTable = dim1Based == 2 ? "CDFLAGNAME2" : "CDFLAGNAME1";
            if (_csvNameTables.TryGetValue(cdTable, out CsvNameTable? cd) && cd.TryGetIndex(keyword, out int cdIdx))
            {
                index = cdIdx;
                return true;
            }
        }

        if (TryResolveSlot(variableName, out int slotId))
        {
            VariableSlotStorage slot = GetSlotOrThrow(slotId);
            int lookupDim = slot.IsCharaData ? dim1Based - 1 : dim1Based;
            if (lookupDim <= 1 && !string.IsNullOrEmpty(slot.AssociatedCsvNameTable))
            {
                string nameVar = slot.AssociatedCsvNameTable.EndsWith("NAME", StringComparison.OrdinalIgnoreCase) ||
                                 slot.AssociatedCsvNameTable.EndsWith("NAME1", StringComparison.OrdinalIgnoreCase) ||
                                 slot.AssociatedCsvNameTable.EndsWith("NAME2", StringComparison.OrdinalIgnoreCase)
                    ? slot.AssociatedCsvNameTable
                    : slot.AssociatedCsvNameTable + "NAME";

                // O(1) lookup against the *NAME table (includes both *.csv primary names and *.als aliases).
                if (_csvNameTables.TryGetValue(nameVar, out CsvNameTable? namedTable) &&
                    namedTable.TryGetIndex(keyword, out int namedIdx))
                {
                    index = namedIdx;
                    return true;
                }

                // Direct fallback for callers that registered via SetCsvNameTable("ABL", table) (never hit Str.csv values!).
                if (!string.Equals(slot.AssociatedCsvNameTable, "STR", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(slot.AssociatedCsvNameTable, nameVar, StringComparison.OrdinalIgnoreCase) &&
                    _csvNameTables.TryGetValue(slot.AssociatedCsvNameTable, out CsvNameTable? directTable) &&
                    directTable.TryGetIndex(keyword, out int directIdx))
                {
                    index = directIdx;
                    return true;
                }

                // Fallback: search actual *NAME array slot directly (handles runtime/custom name tables)
                if (TryResolveSlot(nameVar, out int nameSlotId))
                {
                    ReadOnlySpan<string> names = GetStrSpan(nameSlotId);
                    StringComparison cmp = _compilerOptions.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (string.Equals(names[i], keyword, cmp))
                        {
                            index = i;
                            return true;
                        }
                    }
                }
            }
        }

        // RELATION:(キャラ名) resolves against Chara*.csv template Name/CallName
        if (string.Equals(upperVar, "RELATION", StringComparison.Ordinal) ||
            string.Equals(upperVar, "NO", StringComparison.Ordinal))
        {
            StringComparison cmp = _compilerOptions.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach ((int charaId, CharacterTemplate tmpl) in _characters.Templates)
            {
                if (string.Equals(tmpl.Name, keyword, cmp) || string.Equals(tmpl.CallName, keyword, cmp))
                {
                    index = charaId;
                    return true;
                }
            }
        }

        return false;
    }

    public string ResolveErdName(string variableName, long index, int dimension = 1)
    {
        string upperVar = (variableName ?? string.Empty).ToUpperInvariant();
        int dim1Based = dimension <= 0 ? 1 : dimension;
        if (_erdIndexToName.TryGetValue((upperVar, dim1Based), out Dictionary<long, string>? rev) &&
            rev.TryGetValue(index, out string? erdName))
        {
            return erdName;
        }

        if (TryResolveSlot(variableName ?? string.Empty, out int slotId))
        {
            VariableSlotStorage slot = GetSlotOrThrow(slotId);
            if (!string.IsNullOrEmpty(slot.AssociatedCsvNameTable))
            {
                string nameVar = slot.AssociatedCsvNameTable + "NAME";
                if (TryResolveSlot(nameVar, out int nameSlotId))
                {
                    ReadOnlySpan<string> names = GetStrSpan(nameSlotId);
                    if ((ulong)index < (ulong)names.Length)
                    {
                        return names[(int)index];
                    }
                }
            }
        }

        return string.Empty;
    }

    public DataTable? TryGetDataTable(string tableName) => DataTables.TryGetTable(tableName);

    // -------------------------------------------------------------------------
    // Reset, Level Queries & In-Memory Save/Load Snapshots
    // -------------------------------------------------------------------------

    public void ResetNonGlobalVariables()
    {
        List<int>? coldNonGlobalToDrop = null;

        for (int i = 0; i < _hotSlots.Length; i++)
        {
            VariableSlotStorage? slot = _hotSlots[i];
            if (slot is null || slot.IsGlobal || slot.IsCharaData || slot.CalcKind != BuiltinCalcKind.None)
            {
                continue;
            }

            if ((slot.IsConst || slot.IsReadOnly) && !string.Equals(slot.Name, "STR", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            slot.ResetToInitialValues();
        }

        foreach ((int slotId, VariableSlotStorage slot) in _coldSlots)
        {
            if (slot.IsGlobal || slot.IsCharaData || slot.CalcKind != BuiltinCalcKind.None)
            {
                continue;
            }

            if ((slot.IsConst || slot.IsReadOnly) && !string.Equals(slot.Name, "STR", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            slot.ResetToInitialValues();
            if (_module?.TryGetStaticDescriptor(slotId) is not null && slot.Scope == VariableScopeKind.FunctionStatic)
            {
                coldNonGlobalToDrop ??= [];
                coldNonGlobalToDrop.Add(slotId);
            }
        }

        if (coldNonGlobalToDrop is not null)
        {
            for (int i = 0; i < coldNonGlobalToDrop.Count; i++)
            {
                _coldSlots.Remove(coldNonGlobalToDrop[i]);
            }
        }

        _characters.ClearCharacters();
        DataTables.ResetNonGlobal();
        Xmls.ResetNonGlobal();
        Maps.ResetNonGlobal();
        ApplyDefaultSystemValues();
    }

    public void ResetGlobalVariables()
    {
        foreach (VariableSlotStorage slot in EnumerateMaterializedSlots())
        {
            if (!slot.IsGlobal)
            {
                continue;
            }

            slot.ClearToZeroOrEmpty();
        }

        DataTables.ResetGlobalAndStatic();
        Xmls.ResetGlobalAndStatic();
        Maps.ResetGlobalAndStatic();
    }

    public long GetPalamLv(long value, long maxLv)
    {
        if (PalamLvSlotId < 0 || maxLv <= 0)
        {
            return 0L;
        }

        ReadOnlySpan<long> thresholds = GetIntSpan(PalamLvSlotId);
        int limit = (int)Math.Min(maxLv, thresholds.Length - 1);
        for (int i = 0; i < limit; i++)
        {
            if (value < thresholds[i + 1])
            {
                return i;
            }
        }

        return maxLv;
    }

    public long GetExpLv(long value, long maxLv)
    {
        if (ExpLvSlotId < 0 || maxLv <= 0)
        {
            return 0L;
        }

        ReadOnlySpan<long> thresholds = GetIntSpan(ExpLvSlotId);
        int limit = (int)Math.Min(maxLv, thresholds.Length - 1);
        for (int i = 0; i < limit; i++)
        {
            if (value < thresholds[i + 1])
            {
                return i;
            }
        }

        return maxLv;
    }

    public void DumpRandToSlot()
    {
        if (RandDataSlotId >= 0)
        {
            Random.DumpRand(GetIntSpan(RandDataSlotId));
        }
    }

    public void InitRandFromSlot()
    {
        if (RandDataSlotId >= 0)
        {
            Random.InitRand(GetIntSpan(RandDataSlotId));
        }
    }

    public EngineSaveSlotSnapshot SaveToMemorySlot(int saveSlot, string? description = null)
    {
        string text = description ?? SaveDataText;
        var savedInts = new Dictionary<int, long[]>();
        var savedStrs = new Dictionary<int, string[]>();

        foreach (VariableSlotStorage slot in EnumerateSaveableSlots(wantGlobal: false))
        {
            if (slot.ValueKind != VariableValueKind.Str)
            {
                long[] trimmed = slot.ExportTrimmedIntArray();
                if (trimmed.Length > 0)
                {
                    savedInts[slot.SlotId] = trimmed;
                }
            }
            else
            {
                string[] trimmed = slot.ExportTrimmedStrArray();
                if (trimmed.Length > 0)
                {
                    savedStrs[slot.SlotId] = trimmed;
                }
            }
        }

        var snapshot = new EngineSaveSlotSnapshot
        {
            SaveSlotNumber = saveSlot,
            SaveText = text,
            GameCode = _gameBase.Code,
            GameVersion = _gameBase.Version,
            SavedIntArrays = savedInts,
            SavedStrArrays = savedStrs,
            Characters = _characters.CloneRosterSnapshot(),
            DataTables = DataTables.CloneSnapshot(),
            Xmls = Xmls.CloneSnapshot(),
            Maps = Maps.CloneSnapshot(),
        };

        _memorySaves[saveSlot] = snapshot;
        return snapshot;
    }

    public bool TryLoadFromMemorySlot(int saveSlot)
    {
        if (!_memorySaves.TryGetValue(saveSlot, out EngineSaveSlotSnapshot? snapshot))
        {
            return false;
        }

        ResetNonGlobalVariables();

        foreach ((int slotId, long[] src) in snapshot.SavedIntArrays)
        {
            if (TryGetSlot(slotId) is { ValueKind: VariableValueKind.Int or VariableValueKind.Real } slot)
            {
                slot.ClearToZeroOrEmpty();
                int n = Math.Min(src.Length, slot.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    long v = src[i];
                    if (v != 0L)
                    {
                        slot.WriteIntFlat(i, v);
                    }
                }
            }
        }

        foreach ((int slotId, string[] src) in snapshot.SavedStrArrays)
        {
            if (TryGetSlot(slotId) is { ValueKind: VariableValueKind.Str } slot)
            {
                slot.ClearToZeroOrEmpty();
                int n = Math.Min(src.Length, slot.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    string s = src[i];
                    if (!string.IsNullOrEmpty(s))
                    {
                        slot.WriteStrFlat(i, s);
                    }
                }
            }
        }

        _characters.RestoreRosterSnapshot(snapshot.Characters);
        DataTables.RestoreFrom(snapshot.DataTables);
        Xmls.RestoreFrom(snapshot.Xmls);
        Maps.RestoreFrom(snapshot.Maps);

        LastLoadNo = saveSlot;
        LastLoadVersion = snapshot.GameVersion;
        LastLoadText = snapshot.SaveText;
        return true;
    }

    public bool HasMemorySaveSlot(int saveSlot, out EngineSaveSlotSnapshot? snapshot) =>
        _memorySaves.TryGetValue(saveSlot, out snapshot);

    public bool DeleteMemorySaveSlot(int saveSlot) => _memorySaves.Remove(saveSlot);
}
