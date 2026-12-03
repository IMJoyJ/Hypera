using System.Globalization;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Data;

public sealed partial class CsvGameDataLoader
{
    public static GameBaseData ParseGameBase(string csvText)
    {
        long code = 0;
        long version = 0;
        string versionName = string.Empty;
        long allowVersion = -1;
        string title = string.Empty;
        string author = string.Empty;
        string year = string.Empty;
        string info = string.Empty;
        long defaultChara = -1;
        long noItem = 0;
        string url = string.Empty;

        foreach (string[] cols in ReadCsvRows(csvText))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            string key = cols[0].Trim();
            string val = cols[1].Trim();

            switch (key)
            {
                case "コード":
                case "CODE":
                    TryParseLong(val, out code);
                    break;
                case "バージョン":
                case "VERSION":
                    TryParseLong(val, out version);
                    break;
                case "バージョン名":
                case "VERSIONNAME":
                    versionName = val;
                    break;
                case "バージョン違い認める":
                case "ALLOWVERSION":
                    TryParseLong(val, out allowVersion);
                    break;
                case "タイトル":
                case "TITLE":
                    title = val;
                    break;
                case "作者":
                case "AUTHOR":
                    author = val;
                    break;
                case "製作年":
                case "YEAR":
                    year = val;
                    break;
                case "追加情報":
                case "INFO":
                    info = val;
                    break;
                case "最初からいるキャラ":
                case "DEFAULTCHARA":
                    TryParseLong(val, out defaultChara);
                    break;
                case "アイテムなし":
                case "NOITEM":
                    TryParseLong(val, out noItem);
                    break;
                case "URL":
                    url = val;
                    break;
            }
        }

        return new GameBaseData
        {
            Code = code,
            Version = version,
            VersionName = versionName,
            AllowVersion = allowVersion,
            Title = title,
            Author = author,
            Year = year,
            Info = info,
            DefaultChara = defaultChara,
            NoItem = noItem,
            Url = url,
        };
    }

    public static ReplaceConfiguration ParseReplaceConfig(string csvText)
    {
        ReplaceConfiguration cfg = ReplaceConfiguration.Default;
        using var reader = new StringReader(csvText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = StripInlineComment(line).Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            int sep = trimmed.IndexOfAny([',', ':', '：']);
            if (sep <= 0)
            {
                continue;
            }

            string key = trimmed[..sep].Trim();
            string val = trimmed[(sep + 1)..].Trim();

            switch (key)
            {
                case "お金の単位":
                case "金钱单位":
                case "MoneyLabel":
                    cfg = cfg with { MoneyLabel = val };
                    break;
                case "単位の位置":
                case "单位位置":
                case "MoneyFirst":
                    if (ConfigLoader.TryParseBool(val, out bool moneyFirst))
                    {
                        cfg = cfg with { MoneyFirst = moneyFirst };
                    }
                    break;
                case "起動時簡略表示":
                case "启动时显示文字":
                case "LoadLabel":
                    cfg = cfg with { LoadLabel = val };
                    break;
                case "販売アイテム数":
                case "出售物品数":
                case "MaxShopItem":
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxShop))
                    {
                        cfg = cfg with { MaxShopItem = maxShop };
                    }
                    break;
                case "DRAWLINE文字":
                case "DrawLineString":
                    if (val.Length > 0)
                    {
                        cfg = cfg with { DrawLineString = val };
                    }
                    break;
                case "BAR文字1":
                case "BarChar1":
                    if (val.Length > 0)
                    {
                        cfg = cfg with { BarChar1 = val[0] };
                    }
                    break;
                case "BAR文字2":
                case "BarChar2":
                    if (val.Length > 0)
                    {
                        cfg = cfg with { BarChar2 = val[0] };
                    }
                    break;
                case "システムメニュー0":
                case "系统菜单0":
                case "TitleMenuString0":
                    cfg = cfg with { TitleMenuString0 = val };
                    break;
                case "システムメニュー1":
                case "系统菜单1":
                case "TitleMenuString1":
                    cfg = cfg with { TitleMenuString1 = val };
                    break;
                case "COM_ABLE初期値":
                case "COM_ABLE初始值":
                case "ComAbleDefault":
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int comAble))
                    {
                        cfg = cfg with { ComAbleDefault = comAble };
                    }
                    break;
                case "汚れの初期値":
                case "StainDefault":
                    if (TryParseLongList(val, out long[] stains))
                    {
                        cfg = cfg with { StainDefault = stains };
                    }
                    break;
                case "時間切れ表示":
                case "超时显示":
                case "TimeupLabel":
                    cfg = cfg with { TimeupLabel = val };
                    break;
                case "EXPLVの初期値":
                case "ExpLvDef":
                    if (TryParseLongList(val, out long[] expLv))
                    {
                        cfg = cfg with { ExpLvDef = expLv };
                    }
                    break;
                case "PALAMLVの初期値":
                case "PalamLvDef":
                    if (TryParseLongList(val, out long[] palamLv))
                    {
                        cfg = cfg with { PalamLvDef = palamLv };
                    }
                    break;
                case "PBANDの初期値":
                case "PBAND初始值":
                case "pbandDef":
                    if (TryParseLong(val, out long pband))
                    {
                        cfg = cfg with { PbandDef = pband };
                    }
                    break;
                case "RELATIONの初期値":
                case "RELATION初始值":
                case "RelationDef":
                    if (TryParseLong(val, out long relation))
                    {
                        cfg = cfg with { RelationDef = relation };
                    }
                    break;
            }
        }

        return cfg;
    }

    /// <summary>
    /// Parses _Rename.csv. Standard Emuera format: "ReplacementText,[[MacroKey]]" (key in column 1, value in column 0).
    /// </summary>
    public static Dictionary<string, string> ParseRenameCsv(string csvText, StringComparer? comparer = null)
    {
        var dict = new Dictionary<string, string>(comparer ?? StringComparer.Ordinal);
        foreach (string[] cols in ReadCsvRows(csvText))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            string value = cols[0].Trim();
            string key = cols[1].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            // Normalize [[key]] -> store both with and without brackets if brackets present,
            // keeping the exact bracketed token as primary key for [[...]] replacement.
            dict[key] = value;
        }

        return dict;
    }

    public static void ApplyVariableSizeCsv(string csvText, Dictionary<string, int[]> sizes) =>
        ApplyVariableSizeCsv(csvText, sizes, filePath: null, diagnostics: null);

    public static void ApplyVariableSizeCsv(
        string csvText,
        Dictionary<string, int[]> sizes,
        string? filePath,
        DiagnosticBag? diagnostics)
    {
        var changedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastLines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string diagFilePath = filePath ?? "csv/VariableSize.csv";

        foreach ((int lineNo, _, string[] cols) in ReadCsvRowsWithLineNumbers(csvText))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            string varName = cols[0].Trim().ToUpperInvariant();
            if (varName.Length == 0)
            {
                continue;
            }

            var dims = new List<int>(cols.Length - 1);
            for (int i = 1; i < cols.Length; i++)
            {
                string part = cols[i].Trim();
                if (part.Length == 0)
                {
                    break;
                }

                if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dim) && dim >= 0)
                {
                    dims.Add(dim);
                }
                else
                {
                    break;
                }
            }

            if (dims.Count > 0)
            {
                sizes[varName] = dims.ToArray();
                changedVars.Add(varName);
                lastLines[varName] = lineNo;
            }
        }

        DecideActualArraySize(sizes, changedVars, lastLines, diagFilePath, diagnostics);
    }

    private static void DecideActualArraySize(
        Dictionary<string, int[]> sizes,
        HashSet<string> changedVars,
        Dictionary<string, int> lastLines,
        string filePath,
        DiagnosticBag? diagnostics)
    {
        int ResolveLine(params string[] names)
        {
            int maxLine = 1;
            foreach (string name in names)
            {
                if (lastLines.TryGetValue(name, out int ln) && ln > maxLine)
                {
                    maxLine = ln;
                }
            }

            return maxLine;
        }

        // 1. Standard paired (VAR, VARNAME) linkage — only couples when VariableSize.csv explicitly sets one or both
        foreach ((string mainVar, string nameVar) in PairedVariableSizeSpecs)
        {
            bool mainChanged = changedVars.Contains(mainVar);
            bool nameChanged = changedVars.Contains(nameVar);
            if (mainChanged && nameChanged)
            {
                int mainLen = GetDimSize(sizes, mainVar, 0, 100);
                int nameLen = GetDimSize(sizes, nameVar, 0, 100);
                if (mainLen != nameLen)
                {
                    int target = Math.Max(mainLen, nameLen);
                    sizes[mainVar] = [target];
                    sizes[nameVar] = [target];
                    int ln = ResolveLine(mainVar, nameVar);
                    diagnostics?.ReportWarning(
                        "ERA1802",
                        $"VariableSize.csv specifies different sizes for '{mainVar}' ({mainLen}) and '{nameVar}' ({nameLen}); aligned both to {target}.",
                        new SourceSpan(0, ln, 1, ln, 1),
                        filePath);
                }
            }
            else if (nameChanged)
            {
                sizes[mainVar] = [GetDimSize(sizes, nameVar, 0, 100)];
            }
            else if (mainChanged)
            {
                sizes[nameVar] = [GetDimSize(sizes, mainVar, 0, 100)];
            }
        }

        // 2. ITEMNAME / ITEMPRICE linkage (upstream syncs ITEMNAME <-> ITEMPRICE; if neither is set but ITEM is, align to ITEM)
        bool itemNameChanged = changedVars.Contains("ITEMNAME");
        bool itemPriceChanged = changedVars.Contains("ITEMPRICE");
        bool itemChanged = changedVars.Contains("ITEM");
        if (itemNameChanged && itemPriceChanged)
        {
            int nameLen = GetDimSize(sizes, "ITEMNAME", 0, 1000);
            int priceLen = GetDimSize(sizes, "ITEMPRICE", 0, 1000);
            if (nameLen != priceLen)
            {
                int target = Math.Max(nameLen, priceLen);
                sizes["ITEMNAME"] = [target];
                sizes["ITEMPRICE"] = [target];
                int ln = ResolveLine("ITEMNAME", "ITEMPRICE");
                diagnostics?.ReportWarning(
                    "ERA1802",
                    $"VariableSize.csv specifies different sizes for 'ITEMNAME' ({nameLen}) and 'ITEMPRICE' ({priceLen}); aligned both to {target}.",
                    new SourceSpan(0, ln, 1, ln, 1),
                    filePath);
            }
        }
        else if (itemNameChanged)
        {
            sizes["ITEMPRICE"] = [GetDimSize(sizes, "ITEMNAME", 0, 1000)];
        }
        else if (itemPriceChanged)
        {
            sizes["ITEMNAME"] = [GetDimSize(sizes, "ITEMPRICE", 0, 1000)];
        }
        else if (itemChanged)
        {
            int itemLen = GetDimSize(sizes, "ITEM", 0, 1000);
            sizes["ITEMNAME"] = [itemLen];
            sizes["ITEMPRICE"] = [itemLen];
        }

        // 3. PALAM / JUEL / PALAMNAME linkage (matches upstream ConstantData.decideActualArraySize)
        //    Defaults: PALAM=100, JUEL=200, GOTJUEL=200, PALAMNAME=200 (decoupled unless explicitly overridden).
        bool palamChanged = changedVars.Contains("PALAM");
        bool juelChanged = changedVars.Contains("JUEL");
        bool palamNameChanged = changedVars.Contains("PALAMNAME");
        int palamLen = GetDimSize(sizes, "PALAM", 0, 100);
        int juelLen = GetDimSize(sizes, "JUEL", 0, 200);
        int palamNameLen = GetDimSize(sizes, "PALAMNAME", 0, 200);

        if (palamChanged || juelChanged)
        {
            int palamJuelMax = Math.Max(palamLen, juelLen);
            if (palamNameChanged)
            {
                if (palamNameLen != palamJuelMax)
                {
                    int target = Math.Max(palamNameLen, palamJuelMax);
                    sizes["PALAMNAME"] = [target];
                    if (palamLen == palamJuelMax)
                    {
                        sizes["PALAM"] = [target];
                    }

                    if (juelLen == palamJuelMax)
                    {
                        sizes["JUEL"] = [target];
                    }

                    int ln = ResolveLine("PALAM", "JUEL", "PALAMNAME");
                    diagnostics?.ReportWarning(
                        "ERA1802",
                        $"VariableSize.csv specifies inconsistent sizes for PALAM ({palamLen}), JUEL ({juelLen}), and PALAMNAME ({palamNameLen}); aligned maximum to {target}.",
                        new SourceSpan(0, ln, 1, ln, 1),
                        filePath);
                }
            }
            else
            {
                sizes["PALAMNAME"] = [palamJuelMax];
            }
        }
        else if (palamNameChanged)
        {
            sizes["PALAM"] = [palamNameLen];
            if (palamNameLen < juelLen)
            {
                int ln = ResolveLine("PALAMNAME");
                diagnostics?.ReportWarning(
                    "ERA1802",
                    $"VariableSize.csv specifies PALAMNAME ({palamNameLen}) smaller than JUEL ({juelLen}); raised PALAMNAME to {juelLen}.",
                    new SourceSpan(0, ln, 1, ln, 1),
                    filePath);
                sizes["PALAMNAME"] = [juelLen];
            }
        }

        // 4. CDFLAG / CDFLAGNAME1 / CDFLAGNAME2 linkage
        bool cdflagChanged = changedVars.Contains("CDFLAG");
        bool cdName1Changed = changedVars.Contains("CDFLAGNAME1");
        bool cdName2Changed = changedVars.Contains("CDFLAGNAME2");
        bool cdNameChanged = cdName1Changed || cdName2Changed;
        int cd0 = GetDimSize(sizes, "CDFLAG", 0, 1);
        int cd1 = GetDimSize(sizes, "CDFLAG", 1, 1);
        int cdn1 = GetDimSize(sizes, "CDFLAGNAME1", 0, 1);
        int cdn2 = GetDimSize(sizes, "CDFLAGNAME2", 0, 1);

        if (cdflagChanged && cdNameChanged)
        {
            if (cd0 != cdn1 || cd1 != cdn2)
            {
                int m0 = Math.Max(cd0, cdn1);
                int m1 = Math.Max(cd1, cdn2);
                sizes["CDFLAG"] = [m0, m1];
                sizes["CDFLAGNAME1"] = [m0];
                sizes["CDFLAGNAME2"] = [m1];
                int ln = ResolveLine("CDFLAG", "CDFLAGNAME1", "CDFLAGNAME2");
                diagnostics?.ReportWarning(
                    "ERA1802",
                    $"VariableSize.csv specifies mismatched CDFLAG ({cd0}x{cd1}) and CDFLAGNAME1/2 ({cdn1}x{cdn2}); aligned to {m0}x{m1}.",
                    new SourceSpan(0, ln, 1, ln, 1),
                    filePath);
            }
        }
        else if (cdNameChanged)
        {
            sizes["CDFLAG"] = [cdn1, cdn2];
        }
        else if (cdflagChanged)
        {
            sizes["CDFLAGNAME1"] = [cd0];
            sizes["CDFLAGNAME2"] = [cd1];
        }
    }

    private static Dictionary<string, int[]> CreateDefaultVariableSizes() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["DAY"] = [1000],
        ["TIME"] = [1000],
        ["MONEY"] = [1000],
        ["ITEM"] = [1000],
        ["ITEMSALES"] = [1000],
        ["ITEMPRICE"] = [1000],
        ["FLAG"] = [10000],
        ["TFLAG"] = [1000],
        ["UP"] = [1000],
        ["DOWN"] = [1000],
        ["PALAMLV"] = [1000],
        ["EXPLV"] = [1000],
        ["STR"] = [20000],
        ["SAVESTR"] = [100],
        ["TSTR"] = [100],
        ["GLOBAL"] = [1000],
        ["GLOBALS"] = [100],
        ["RANDDATA"] = [625],
        ["BASE"] = [100],
        ["MAXBASE"] = [100],
        ["DOWNBASE"] = [100],
        ["ABL"] = [100],
        ["TALENT"] = [1000],
        ["EXP"] = [100],
        ["MARK"] = [100],
        ["PALAM"] = [100],
        ["SOURCE"] = [100],
        ["EX"] = [100],
        ["NOWEX"] = [100],
        ["CFLAG"] = [1000],
        ["JUEL"] = [200],
        ["GOTJUEL"] = [200],
        ["RELATION"] = [1000],
        ["EQUIP"] = [100],
        ["TEQUIP"] = [100],
        ["STAIN"] = [100],
        ["TCVAR"] = [100],
        ["CUP"] = [100],
        ["CDOWN"] = [100],
        ["CSTR"] = [100],
        ["CDFLAG"] = [1, 1],
        ["DA"] = [100, 100],
        ["DB"] = [100, 100],
        ["DC"] = [100, 100],
        ["DD"] = [100, 100],
        ["DE"] = [100, 100],
        ["DITEMTYPE"] = [100, 100],
        ["TA"] = [100, 100, 100],
        ["TB"] = [100, 100, 100],
        // CSV *NAME constant arrays (independent upstream defaults, linked on explicit VariableSize.csv overrides)
        ["ABLNAME"] = [100],
        ["TALENTNAME"] = [1000],
        ["ITEMNAME"] = [1000],
        ["TRAINNAME"] = [1000],
        ["BASENAME"] = [100],
        ["PALAMNAME"] = [200],
        ["MARKNAME"] = [100],
        ["EXPNAME"] = [100],
        ["SOURCENAME"] = [1000],
        ["EXNAME"] = [100],
        ["EQUIPNAME"] = [100],
        ["TEQUIPNAME"] = [100],
        ["CFLAGNAME"] = [1000],
        ["FLAGNAME"] = [10000],
        ["TFLAGNAME"] = [1000],
        ["STRNAME"] = [20000],
        ["CSTRNAME"] = [100],
        ["TSTRNAME"] = [100],
        ["SAVESTRNAME"] = [100],
        ["STAINNAME"] = [1000],
        ["TCVARNAME"] = [100],
        ["GLOBALNAME"] = [1000],
        ["GLOBALSNAME"] = [100],
        ["DAYNAME"] = [1000],
        ["TIMENAME"] = [1000],
        ["MONEYNAME"] = [1000],
        ["CDFLAGNAME1"] = [1],
        ["CDFLAGNAME2"] = [1],
    };

    private static int GetDimSize(Dictionary<string, int[]> sizes, string varName, int dimIndex, int fallback)
    {
        if (sizes.TryGetValue(varName, out int[]? dims) && (uint)dimIndex < (uint)dims.Length && dims[dimIndex] > 0)
        {
            return dims[dimIndex];
        }

        return fallback;
    }
}
