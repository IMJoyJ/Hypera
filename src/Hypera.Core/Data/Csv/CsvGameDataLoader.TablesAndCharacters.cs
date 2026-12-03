using System.Globalization;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Data;

public sealed partial class CsvGameDataLoader
{
    public static CsvNameTable ParseNameTable(string csvText, int length, long[]? itemPrices = null, bool ignoreCase = true) =>
        ParseNameTable(csvText, length, itemPrices, ignoreCase, tableKey: null, filePath: null, diagnostics: null);

    public static CsvNameTable ParseNameTable(
        string csvText,
        int length,
        long[]? itemPrices,
        bool ignoreCase,
        string? tableKey,
        string? filePath,
        DiagnosticBag? diagnostics)
    {
        var entries = new Dictionary<int, string>();
        foreach ((int lineNo, string rawLine, string[] cols) in ReadCsvRowsWithLineNumbers(csvText))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            if (!int.TryParse(cols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            {
                continue;
            }

            if ((uint)index >= (uint)length)
            {
                string label = tableKey ?? filePath ?? "CSV";
                diagnostics?.ReportWarning(
                    "ERA1801",
                    $"Index {index} is out of bounds for '{label}' (length {length}); entry ignored.",
                    new SourceSpan(0, lineNo, 1, lineNo, rawLine.Length + 1),
                    filePath,
                    rawLine);
                continue;
            }

            entries[index] = cols[1].Trim();

            if (itemPrices is not null && cols.Length >= 3 &&
                TryParseLong(cols[2].Trim(), out long price) &&
                (uint)index < (uint)itemPrices.Length)
            {
                itemPrices[index] = price;
            }
        }

        return new CsvNameTable(length, entries, ignoreCase);
    }

    public static CharacterTemplate? ParseCharacterCsv(
        string csvText,
        IReadOnlyDictionary<string, CsvNameTable> nameTables,
        CompilerOptions options)
    {
        int? id = null;
        string name = string.Empty;
        string callName = string.Empty;
        string nickName = string.Empty;
        string masterName = string.Empty;
        bool isSpChara = false;

        var baseDict = new Dictionary<int, long>();
        var maxBaseDict = new Dictionary<int, long>();
        var ablDict = new Dictionary<int, long>();
        var talentDict = new Dictionary<int, long>();
        var expDict = new Dictionary<int, long>();
        var markDict = new Dictionary<int, long>();
        var relationDict = new Dictionary<int, long>();
        var equipDict = new Dictionary<int, long>();
        var cflagDict = new Dictionary<int, long>();
        var cstrDict = new Dictionary<int, string>();
        var juelDict = new Dictionary<int, long>();
        var stainDict = new Dictionary<int, long>();

        foreach (string[] cols in ReadCsvRows(csvText))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            string key = cols[0].Trim();
            string arg1 = cols[1].Trim();
            string arg2 = cols.Length >= 3 ? cols[2].Trim() : string.Empty;

            switch (key.ToUpperInvariant())
            {
                case "番号":
                case "NO":
                    if (int.TryParse(arg1, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedId))
                    {
                        id = parsedId;
                    }
                    break;
                case "名前":
                case "NAME":
                    name = arg1;
                    break;
                case "呼び名":
                case "CALLNAME":
                    callName = arg1;
                    break;
                case "あだ名":
                case "NICKNAME":
                    nickName = arg1;
                    break;
                case "主人の呼び方":
                case "MASTERNAME":
                    masterName = arg1;
                    break;
                case "基礎":
                case "BASE":
                    if (TryResolveIndex(arg1, nameTables, "BASENAME", out int baseIdx) && TryParseLong(arg2, out long baseVal))
                    {
                        baseDict[baseIdx] = baseVal;
                        maxBaseDict[baseIdx] = baseVal;
                    }
                    break;
                case "MAXBASE":
                    if (TryResolveIndex(arg1, nameTables, "BASENAME", out int maxBaseIdx) && TryParseLong(arg2, out long maxBaseVal))
                    {
                        maxBaseDict[maxBaseIdx] = maxBaseVal;
                    }
                    break;
                case "能力":
                case "ABL":
                    if (TryResolveIndex(arg1, nameTables, "ABLNAME", out int ablIdx))
                    {
                        ablDict[ablIdx] = TryParseLong(arg2, out long ablVal) ? ablVal : 1L;
                    }
                    break;
                case "素質":
                case "TALENT":
                    if (TryResolveIndex(arg1, nameTables, "TALENTNAME", out int talIdx))
                    {
                        talentDict[talIdx] = arg2.Length > 0 && TryParseLong(arg2, out long talVal) ? talVal : 1L;
                    }
                    break;
                case "経験":
                case "EXP":
                    if (TryResolveIndex(arg1, nameTables, "EXPNAME", out int expIdx) && TryParseLong(arg2, out long expVal))
                    {
                        expDict[expIdx] = expVal;
                    }
                    break;
                case "刻印":
                case "MARK":
                    if (TryResolveIndex(arg1, nameTables, "MARKNAME", out int markIdx) && TryParseLong(arg2, out long markVal))
                    {
                        markDict[markIdx] = markVal;
                    }
                    break;
                case "相性":
                case "RELATION":
                    if (int.TryParse(arg1, NumberStyles.Integer, CultureInfo.InvariantCulture, out int relIdx) &&
                        TryParseLong(arg2, out long relVal))
                    {
                        relationDict[relIdx] = relVal;
                    }
                    break;
                case "装着物":
                case "EQUIP":
                    if (TryResolveIndex(arg1, nameTables, "EQUIPNAME", out int eqIdx) && TryParseLong(arg2, out long eqVal))
                    {
                        equipDict[eqIdx] = eqVal;
                    }
                    break;
                case "フラグ":
                case "CFLAG":
                    if (TryResolveIndex(arg1, nameTables, "CFLAGNAME", out int cfIdx) && TryParseLong(arg2, out long cfVal))
                    {
                        cflagDict[cfIdx] = cfVal;
                    }
                    break;
                case "CSTR":
                    if (TryResolveIndex(arg1, nameTables, "CSTRNAME", out int csIdx))
                    {
                        cstrDict[csIdx] = arg2;
                    }
                    break;
                case "珠":
                case "JUEL":
                    if (TryResolveIndex(arg1, nameTables, "PALAMNAME", out int jIdx) && TryParseLong(arg2, out long jVal))
                    {
                        juelDict[jIdx] = jVal;
                    }
                    break;
                case "汚れ":
                case "STAIN":
                    if (TryResolveIndex(arg1, nameTables, "STAINNAME", out int stIdx) && TryParseLong(arg2, out long stVal))
                    {
                        stainDict[stIdx] = stVal;
                    }
                    break;
                case "SP":
                case "SPキャラ":
                case "SPCHARA":
                    isSpChara = arg1.Length == 0 || (TryParseLong(arg1, out long spFlag) && spFlag != 0);
                    break;
            }
        }

        if (id is null)
        {
            return null;
        }

        if (options.CompatiCALLNAME && string.IsNullOrEmpty(callName))
        {
            callName = name;
        }

        return new CharacterTemplate
        {
            Id = id.Value,
            Name = name,
            CallName = callName,
            NickName = nickName,
            MasterName = masterName,
            IsSpChara = isSpChara,
            Base = baseDict,
            MaxBase = maxBaseDict,
            Abl = ablDict,
            Talent = talentDict,
            Exp = expDict,
            Mark = markDict,
            Relation = relationDict,
            Equip = equipDict,
            CFlag = cflagDict,
            CStr = cstrDict,
            Juel = juelDict,
            Stain = stainDict,
        };
    }

    private static bool TryResolveIndex(
        string rawIndex,
        IReadOnlyDictionary<string, CsvNameTable> nameTables,
        string tableKey,
        out int index)
    {
        if (int.TryParse(rawIndex, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
        {
            return true;
        }

        if (nameTables.TryGetValue(tableKey, out CsvNameTable? table) && table.TryGetIndex(rawIndex, out index))
        {
            return true;
        }

        index = -1;
        return false;
    }
}
