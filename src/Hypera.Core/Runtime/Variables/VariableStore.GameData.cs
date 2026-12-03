using Hypera.Data;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    // -------------------------------------------------------------------------
    // GameData CSV / ERD / VarExt Population
    // -------------------------------------------------------------------------

    public void ApplyGameData(GameData gameData)
    {
        ArgumentNullException.ThrowIfNull(gameData);
        _gameBase = gameData.GameBase;
        _replaceConfig = gameData.ReplaceConfig;
        _cachedDrawLineStr = null;
        _characters.UpdateReplaceConfiguration(_replaceConfig);

        if (string.IsNullOrEmpty(WindowTitle) && !string.IsNullOrWhiteSpace(_gameBase.Title))
        {
            string verSuffix = !string.IsNullOrWhiteSpace(_gameBase.VersionName)
                ? $" {_gameBase.VersionName.Trim()}"
                : _gameBase.Version > 0
                    ? $" {_gameBase.Version / 1000}.{_gameBase.Version % 1000:000}"
                    : string.Empty;
            WindowTitle = _gameBase.Title.Trim() + verSuffix;
        }

        // Apply VariableSize.csv overrides to built-in non-const/const slots and character schemas
        foreach ((string varName, int[] dims) in gameData.VariableSizes)
        {
            if (dims.Length == 0 || string.Equals(varName, "RANDDATA", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TryResolveSlot(varName, out int slotId))
            {
                VariableSlotStorage slot = GetSlotOrThrow(slotId);
                if (slot.IsCharaData)
                {
                    _characters.ResizeCharacterSlot(slotId, dims);
                }
                else if (slot.CalcKind == BuiltinCalcKind.None)
                {
                    ResizeSlotStorage(slot, dims);
                }
            }
        }

        // Populate *NAME CSV constant tables + initial STR values
        foreach ((string tableKey, CsvNameTable table) in gameData.NameTables)
        {
            SetCsvNameTable(tableKey, table);
        }

        // Populate ITEMPRICE (store compactly in InitialIntValues without forcing full 1M dense allocation)
        if (ItemPriceSlotId >= 0 && gameData.ItemPrices.Count > 0)
        {
            VariableSlotStorage priceSlot = GetSlotOrThrow(ItemPriceSlotId);
            if (priceSlot.TotalLength < gameData.ItemPrices.Count)
            {
                ResizeSlotStorage(priceSlot, [gameData.ItemPrices.Count]);
            }

            long[] prices = new long[gameData.ItemPrices.Count];
            for (int i = 0; i < prices.Length; i++)
            {
                prices[i] = gameData.ItemPrices[i];
            }

            priceSlot.ApplyInitialIntValues(prices);
        }

        // Populate ERD definitions
        foreach (ErdDefinition erd in gameData.ErdDefinitions)
        {
            RegisterErdDefinition(erd);
        }

        // Populate character templates
        foreach (CharacterTemplate tmpl in gameData.Characters.Values)
        {
            _characters.RegisterTemplate(tmpl);
        }

        foreach (CharacterTemplate spTmpl in gameData.SpCharacters.Values)
        {
            _characters.RegisterTemplate(spTmpl);
        }

        // Populate VarExt containers (registers persistence/lifetime policies; does not eagerly instantiate empty containers)
        foreach (VarExtDefinition ext in gameData.VarExtDefinitions)
        {
            switch (ext.Kind)
            {
                case VarExtKind.Map:
                    Maps.RegisterVarExt(ext.Name, ext.IsSavedata, ext.IsGlobal, ext.IsStatic);
                    break;
                case VarExtKind.Xml:
                    Xmls.RegisterVarExt(ext.Name, ext.IsSavedata, ext.IsGlobal, ext.InitialValue, ext.IsStatic);
                    break;
                case VarExtKind.DataTable:
                    DataTables.RegisterVarExt(ext.Name, ext.IsSavedata, ext.IsGlobal, ext.IsStatic);
                    break;
            }
        }

        ApplyDefaultSystemValues();
        if (NoItemSlotId >= 0)
        {
            SetInt0D(NoItemSlotId, _gameBase.NoItem);
        }
    }

    public void SetCsvNameTable(string baseTableName, CsvNameTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        string upperKey = baseTableName.ToUpperInvariant();
        _csvNameTables[upperKey] = table;

        string[]? BuildCompactNames()
        {
            ReadOnlySpan<string> trimmed = table.TrimmedNames;
            if (trimmed.IsEmpty)
            {
                return null;
            }

            string[] compact = new string[trimmed.Length];
            for (int i = 0; i < trimmed.Length; i++)
            {
                compact[i] = trimmed[i] ?? string.Empty;
            }

            return compact;
        }

        // Str.csv initializes writable STR:0..N ONLY (never overwrites STRNAME from StrName.csv!).
        if (string.Equals(upperKey, "STR", StringComparison.Ordinal))
        {
            if (StrSlotId >= 0)
            {
                VariableSlotStorage strSlot = GetSlotOrThrow(StrSlotId);
                if (strSlot.TotalLength < table.Length)
                {
                    ResizeSlotStorage(strSlot, [table.Length]);
                }

                strSlot.ApplyInitialStrValues(BuildCompactNames());
            }

            return;
        }

        string targetVarName = upperKey.EndsWith("NAME1", StringComparison.Ordinal) ||
                               upperKey.EndsWith("NAME2", StringComparison.Ordinal) ||
                               upperKey.EndsWith("NAME", StringComparison.Ordinal)
            ? upperKey
            : upperKey + "NAME";

        if (TryResolveSlot(targetVarName, out int nameSlotId))
        {
            VariableSlotStorage slot = GetSlotOrThrow(nameSlotId);
            if (slot.TotalLength < table.Length)
            {
                ResizeSlotStorage(slot, [table.Length]);
            }

            slot.ApplyInitialStrValues(BuildCompactNames());
        }
    }

    public void RegisterErdDefinition(ErdDefinition erd)
    {
        ArgumentNullException.ThrowIfNull(erd);
        string normVar = erd.VariableName.ToUpperInvariant();
        int dim1Based = erd.DimensionIndex <= 0 ? 1 : erd.DimensionIndex;
        var key = (normVar, dim1Based);

        if (!_erdNameToIndex.TryGetValue(key, out Dictionary<string, long>? nameMap))
        {
            nameMap = new Dictionary<string, long>(_identComparer);
            _erdNameToIndex[key] = nameMap;
        }

        if (!_erdIndexToName.TryGetValue(key, out Dictionary<long, string>? idxMap))
        {
            idxMap = [];
            _erdIndexToName[key] = idxMap;
        }

        foreach ((string k, int idx) in erd.NameToIndex)
        {
            nameMap[k] = idx;
        }

        foreach ((int idx, string primaryName) in erd.IndexToName)
        {
            idxMap[idx] = primaryName;
        }
    }
}
