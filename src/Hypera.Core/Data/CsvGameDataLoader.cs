using System.Collections.Frozen;
using System.Globalization;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.VirtualFs;

namespace Hypera.Data;

/// <summary>
/// Loads GameBase.csv, _Replace.csv, _Rename.csv, VariableSize.csv, all *Name.csv tables,
/// Chara*.csv templates, *.erd named indices, *.als aliases, VarExt*.csv, and resources/*.csv
/// from an <see cref="IVirtualFileSystem"/>.
/// </summary>
public sealed class CsvGameDataLoader
{
    private static readonly (string FileName, string TableKey, int DefaultSize)[] NameCsvSpecs =
    [
        ("Abl.csv", "ABLNAME", 100),
        ("Talent.csv", "TALENTNAME", 1000),
        ("Item.csv", "ITEMNAME", 1000),
        ("Train.csv", "TRAINNAME", 1000),
        ("Base.csv", "BASENAME", 100),
        ("Palam.csv", "PALAMNAME", 200),
        ("Mark.csv", "MARKNAME", 100),
        ("Exp.csv", "EXPNAME", 100),
        ("Source.csv", "SOURCENAME", 1000),
        ("Ex.csv", "EXNAME", 100),
        ("Equip.csv", "EQUIPNAME", 100),
        ("Tequip.csv", "TEQUIPNAME", 100),
        ("Cflag.csv", "CFLAGNAME", 1000),
        ("Flag.csv", "FLAGNAME", 10000),
        ("Tflag.csv", "TFLAGNAME", 1000),
        ("Str.csv", "STR", 20000),
        ("StrName.csv", "STRNAME", 20000),
        ("Cstr.csv", "CSTRNAME", 100),
        ("Tstr.csv", "TSTRNAME", 100),
        ("SaveStr.csv", "SAVESTRNAME", 100),
        ("Stain.csv", "STAINNAME", 1000),
        ("Tcvar.csv", "TCVARNAME", 100),
        ("Global.csv", "GLOBALNAME", 1000),
        ("Globals.csv", "GLOBALSNAME", 100),
        ("Day.csv", "DAYNAME", 1000),
        ("Time.csv", "TIMENAME", 1000),
        ("Money.csv", "MONEYNAME", 1000),
        ("Cdflag1.csv", "CDFLAGNAME1", 1),
        ("Cdflag2.csv", "CDFLAGNAME2", 1),
    ];

    private static readonly (string MainVar, string NameVar)[] PairedVariableSizeSpecs =
    [
        ("ABL", "ABLNAME"),
        ("TALENT", "TALENTNAME"),
        ("EXP", "EXPNAME"),
        ("MARK", "MARKNAME"),
        ("BASE", "BASENAME"),
        ("SOURCE", "SOURCENAME"),
        ("EX", "EXNAME"),
        ("EQUIP", "EQUIPNAME"),
        ("TEQUIP", "TEQUIPNAME"),
        ("FLAG", "FLAGNAME"),
        ("TFLAG", "TFLAGNAME"),
        ("CFLAG", "CFLAGNAME"),
        ("TCVAR", "TCVARNAME"),
        ("CSTR", "CSTRNAME"),
        ("STAIN", "STAINNAME"),
        ("STR", "STRNAME"),
        ("TSTR", "TSTRNAME"),
        ("SAVESTR", "SAVESTRNAME"),
        ("GLOBAL", "GLOBALNAME"),
        ("GLOBALS", "GLOBALSNAME"),
        ("DAY", "DAYNAME"),
        ("TIME", "TIMENAME"),
        ("MONEY", "MONEYNAME"),
    ];

    private static readonly FrozenDictionary<string, string> AlsStemToTableKey =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ABL"] = "ABLNAME",
            ["ABLNAME"] = "ABLNAME",
            ["TALENT"] = "TALENTNAME",
            ["TALENTNAME"] = "TALENTNAME",
            ["ITEM"] = "ITEMNAME",
            ["ITEMNAME"] = "ITEMNAME",
            ["ITEMPRICE"] = "ITEMNAME",
            ["ITEMSALES"] = "ITEMNAME",
            ["PBAND"] = "ITEMNAME",
            ["BOUGHT"] = "ITEMNAME",
            ["TRAIN"] = "TRAINNAME",
            ["TRAINNAME"] = "TRAINNAME",
            ["SELECTCOM"] = "TRAINNAME",
            ["PREVCOM"] = "TRAINNAME",
            ["NEXTCOM"] = "TRAINNAME",
            ["BASE"] = "BASENAME",
            ["BASENAME"] = "BASENAME",
            ["MAXBASE"] = "BASENAME",
            ["DOWNBASE"] = "BASENAME",
            ["LOSEBASE"] = "BASENAME",
            ["PALAM"] = "PALAMNAME",
            ["PALAMNAME"] = "PALAMNAME",
            ["JUEL"] = "PALAMNAME",
            ["GOTJUEL"] = "PALAMNAME",
            ["UP"] = "PALAMNAME",
            ["DOWN"] = "PALAMNAME",
            ["CUP"] = "PALAMNAME",
            ["CDOWN"] = "PALAMNAME",
            ["PALAMLV"] = "PALAMNAME",
            ["MARK"] = "MARKNAME",
            ["MARKNAME"] = "MARKNAME",
            ["EXP"] = "EXPNAME",
            ["EXPNAME"] = "EXPNAME",
            ["EXPLV"] = "EXPNAME",
            ["SOURCE"] = "SOURCENAME",
            ["SOURCENAME"] = "SOURCENAME",
            ["EX"] = "EXNAME",
            ["EXNAME"] = "EXNAME",
            ["NOWEX"] = "EXNAME",
            ["EQUIP"] = "EQUIPNAME",
            ["EQUIPNAME"] = "EQUIPNAME",
            ["TEQUIP"] = "TEQUIPNAME",
            ["TEQUIPNAME"] = "TEQUIPNAME",
            ["CFLAG"] = "CFLAGNAME",
            ["CFLAGNAME"] = "CFLAGNAME",
            ["FLAG"] = "FLAGNAME",
            ["FLAGNAME"] = "FLAGNAME",
            ["TFLAG"] = "TFLAGNAME",
            ["TFLAGNAME"] = "TFLAGNAME",
            ["STR"] = "STRNAME",
            ["STRNAME"] = "STRNAME",
            ["CSTR"] = "CSTRNAME",
            ["CSTRNAME"] = "CSTRNAME",
            ["TSTR"] = "TSTRNAME",
            ["TSTRNAME"] = "TSTRNAME",
            ["SAVESTR"] = "SAVESTRNAME",
            ["SAVESTRNAME"] = "SAVESTRNAME",
            ["STAIN"] = "STAINNAME",
            ["STAINNAME"] = "STAINNAME",
            ["TCVAR"] = "TCVARNAME",
            ["TCVARNAME"] = "TCVARNAME",
            ["GLOBAL"] = "GLOBALNAME",
            ["GLOBALNAME"] = "GLOBALNAME",
            ["GLOBALS"] = "GLOBALSNAME",
            ["GLOBALSNAME"] = "GLOBALSNAME",
            ["DAY"] = "DAYNAME",
            ["DAYNAME"] = "DAYNAME",
            ["TIME"] = "TIMENAME",
            ["TIMENAME"] = "TIMENAME",
            ["MONEY"] = "MONEYNAME",
            ["MONEYNAME"] = "MONEYNAME",
            ["CDFLAG1"] = "CDFLAGNAME1",
            ["CDFLAGNAME1"] = "CDFLAGNAME1",
            ["CDFLAG2"] = "CDFLAGNAME2",
            ["CDFLAGNAME2"] = "CDFLAGNAME2",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ReservedCsvStems =
        NameCsvSpecs.Select(static s => Path.GetFileNameWithoutExtension(s.FileName))
            .Concat(["GameBase", "VariableSize", "_Replace", "_Rename", "Juel", "CDFLAG"])
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static CsvGameDataLoader Default { get; } = new();

    public GameData Load(IVirtualFileSystem vfs, CompilerOptions? compilerOptions = null) =>
        Load(vfs, compilerOptions, diagnostics: null);

    public GameData Load(IVirtualFileSystem vfs, CompilerOptions? compilerOptions, DiagnosticBag? diagnostics)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        CompilerOptions options = compilerOptions ?? CompilerOptions.Default;
        StringComparer comparer = options.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        DiagnosticBag diagBag = diagnostics ?? new DiagnosticBag();

        GameBaseData gameBase = vfs.FileExists("csv/GameBase.csv")
            ? ParseGameBase(vfs.ReadAllText("csv/GameBase.csv"))
            : GameBaseData.Default;

        ReplaceConfiguration replaceConfig = options.UseReplaceFile && vfs.FileExists("csv/_Replace.csv")
            ? ParseReplaceConfig(vfs.ReadAllText("csv/_Replace.csv"))
            : ReplaceConfiguration.Default;

        Dictionary<string, string> renameDict = options.UseRenameFile && vfs.FileExists("csv/_Rename.csv")
            ? ParseRenameCsv(vfs.ReadAllText("csv/_Rename.csv"), comparer)
            : new Dictionary<string, string>(comparer);

        Dictionary<string, int[]> variableSizes = CreateDefaultVariableSizes();
        if (vfs.FileExists("csv/VariableSize.csv"))
        {
            ApplyVariableSizeCsv(vfs.ReadAllText("csv/VariableSize.csv"), variableSizes, "csv/VariableSize.csv", diagBag);
        }

        // Load all *Name.csv tables & ITEMPRICE
        var nameTables = new Dictionary<string, CsvNameTable>(StringComparer.OrdinalIgnoreCase);
        long[] itemPrices = new long[GetDimSize(variableSizes, "ITEMPRICE", 0, 1000)];

        foreach ((string fileName, string tableKey, int defaultSize) in NameCsvSpecs)
        {
            int tableLength = GetDimSize(variableSizes, tableKey, 0, defaultSize);
            if (tableKey == "ITEMNAME" && itemPrices.Length != tableLength)
            {
                itemPrices = new long[tableLength];
            }

            string path = $"csv/{fileName}";
            if (vfs.FileExists(path))
            {
                nameTables[tableKey] = ParseNameTable(
                    vfs.ReadAllText(path),
                    tableLength,
                    tableKey == "ITEMNAME" ? itemPrices : null,
                    options.IgnoreCase,
                    tableKey,
                    path,
                    diagBag);
            }
            else
            {
                nameTables[tableKey] = new CsvNameTable(tableLength, new Dictionary<int, string>(), options.IgnoreCase);
            }
        }

        // Load *.erd named indices (and custom ERD csv/*.csv tables when UseERD is enabled)
        var erdList = new List<ErdDefinition>();
        var erdByKey = new Dictionary<(string Var, int Dim), ErdDefinition>();
        if (options.UseERD)
        {
            foreach (string erdPath in EnumerateDistinctFiles(vfs, "*.erd", options.SortWithFilename))
            {
                ErdDefinition? erd = ParseErdFile(erdPath, vfs.ReadAllText(erdPath), options.IgnoreCase);
                if (erd is not null)
                {
                    erdList.Add(erd);
                    string normVar = erd.VariableName.ToUpperInvariant();
                    int normDim = erd.DimensionIndex <= 0 ? 1 : erd.DimensionIndex;
                    erdByKey[(normVar, normDim)] = erd;
                }
            }

            if (vfs.DirectoryExists("csv"))
            {
                IEnumerable<string> customCsvFiles = vfs.EnumerateFiles("csv", "*.csv", recursive: false);
                if (options.SortWithFilename)
                {
                    customCsvFiles = customCsvFiles.OrderBy(static p => p, VfsPathNormalizer.Comparer);
                }

                foreach (string csvPath in customCsvFiles)
                {
                    string stem = Path.GetFileNameWithoutExtension(VfsPathNormalizer.GetFileName(csvPath));
                    if (string.IsNullOrWhiteSpace(stem)
                        || ReservedCsvStems.Contains(stem)
                        || stem.StartsWith("Chara", StringComparison.OrdinalIgnoreCase)
                        || stem.StartsWith("VarExt", StringComparison.OrdinalIgnoreCase)
                        || stem.StartsWith('_'))
                    {
                        continue;
                    }

                    (string varName, int dimIndex) = SplitErdStem(stem);
                    if (BuiltinVariableCatalog.TryGet(varName, ignoreCase: true, out _))
                    {
                        continue;
                    }

                    string normVar = varName.ToUpperInvariant();
                    int normDim = dimIndex <= 0 ? 1 : dimIndex;
                    if (erdByKey.ContainsKey((normVar, normDim)))
                    {
                        continue;
                    }

                    ErdDefinition? erd = ParseErdFile(csvPath, vfs.ReadAllText(csvPath), options.IgnoreCase);
                    if (erd is { NameToIndex.Count: > 0 })
                    {
                        erdList.Add(erd);
                        erdByKey[(normVar, normDim)] = erd;
                    }
                }
            }
        }

        // Load *.als alias files into their bound CSV name tables (or matching ERD definitions) BEFORE Chara*.csv
        foreach (string alsPath in EnumerateDistinctFiles(vfs, "*.als", options.SortWithFilename))
        {
            string stem = Path.GetFileNameWithoutExtension(VfsPathNormalizer.GetFileName(alsPath));
            if (string.IsNullOrWhiteSpace(stem))
            {
                continue;
            }

            if (AlsStemToTableKey.TryGetValue(stem, out string? tableKey)
                && nameTables.TryGetValue(tableKey, out CsvNameTable? targetTable))
            {
                ParseAlsIntoTable(vfs.ReadAllText(alsPath), targetTable, tableKey, alsPath, diagBag);
            }
            else if (options.UseERD)
            {
                (string erdVar, int erdDim) = SplitErdStem(stem);
                string normVar = erdVar.ToUpperInvariant();
                int normDim = erdDim <= 0 ? 1 : erdDim;
                if (erdByKey.TryGetValue((normVar, normDim), out ErdDefinition? targetErd))
                {
                    ParseAlsIntoErd(vfs.ReadAllText(alsPath), targetErd, alsPath, diagBag);
                }
            }
        }

        // Load Chara*.csv templates (can now resolve both CSV primary names and *.als aliases)
        var characters = new Dictionary<int, CharacterTemplate>();
        var spCharacters = new Dictionary<int, CharacterTemplate>();
        if (vfs.DirectoryExists("csv"))
        {
            IEnumerable<string> charaFiles = vfs.EnumerateFiles("csv", "Chara*.csv", recursive: options.SearchSubdirectory);
            if (options.SortWithFilename)
            {
                charaFiles = charaFiles.OrderBy(static p => p, VfsPathNormalizer.Comparer);
            }

            foreach (string charaPath in charaFiles)
            {
                CharacterTemplate? template = ParseCharacterCsv(vfs.ReadAllText(charaPath), nameTables, options);
                if (template is null)
                {
                    continue;
                }

                if (template.IsSpChara)
                {
                    if (options.CompatiSPChara)
                    {
                        spCharacters[template.Id] = template;
                    }
                }
                else
                {
                    characters[template.Id] = template;
                }
            }
        }

        // Load VarExt*.csv
        var varExtList = new List<VarExtDefinition>();
        if (vfs.DirectoryExists("csv"))
        {
            foreach (string varExtPath in vfs.EnumerateFiles("csv", "VarExt*.csv", recursive: options.SearchSubdirectory))
            {
                ParseVarExtInto(vfs.ReadAllText(varExtPath), varExtList);
            }
        }

        // Load resources/*.csv sprites and ANIME descriptors
        ResourceCatalog resources = LoadResources(vfs, options.SortWithFilename);

        return new GameData
        {
            GameBase = gameBase,
            ReplaceConfig = replaceConfig,
            RenameDictionary = renameDict,
            VariableSizes = variableSizes,
            NameTables = nameTables,
            ItemPrices = itemPrices,
            Characters = characters,
            SpCharacters = spCharacters,
            ErdDefinitions = erdList,
            VarExtDefinitions = varExtList,
            Resources = resources,
            Diagnostics = diagBag.ToImmutableArray(),
        };
    }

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

    public static ErdDefinition? ParseErdFile(string virtualPath, string content, bool ignoreCase = true)
    {
        string fileName = Path.GetFileNameWithoutExtension(VfsPathNormalizer.GetFileName(virtualPath));
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        (string varName, int dimIndex) = SplitErdStem(fileName);

        var nameToIndex = new Dictionary<string, int>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var indexToName = new Dictionary<int, string>();

        foreach (string[] cols in ReadCsvRows(content))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            if (!int.TryParse(cols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            {
                continue;
            }

            string label = cols[1].Trim();
            if (label.Length == 0)
            {
                continue;
            }

            nameToIndex[label] = index;
            indexToName[index] = label;
        }

        return new ErdDefinition(varName, dimIndex, nameToIndex, indexToName, ignoreCase);
    }

    public static void ParseAlsIntoTable(
        string content,
        CsvNameTable targetTable,
        string tableKey,
        string? filePath = null,
        DiagnosticBag? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(targetTable);

        foreach ((int lineNo, string rawLine, string[] cols) in ReadCsvRowsWithLineNumbers(content))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            if (!int.TryParse(cols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            {
                continue;
            }

            if ((uint)index >= (uint)targetTable.Length)
            {
                diagnostics?.ReportWarning(
                    "ERA1803",
                    $"Alias index {index} is out of bounds for '{tableKey}' (length {targetTable.Length}); entry ignored.",
                    new SourceSpan(0, lineNo, 1, lineNo, rawLine.Length + 1),
                    filePath,
                    rawLine);
                continue;
            }

            bool isItemTable = string.Equals(tableKey, "ITEMNAME", StringComparison.OrdinalIgnoreCase);
            for (int i = 1; i < cols.Length; i++)
            {
                string alias = cols[i].Trim();
                if (alias.Length == 0)
                {
                    continue;
                }

                // Item.csv carries an optional numeric price in column 2 (id,name,price);
                // skip pure-integer trailing columns in Item.als so copied Item.csv price columns
                // are not misregistered as item keyword aliases while still allowing textual multi-aliases.
                if (isItemTable && i >= 2 && TryParseLong(alias, out _))
                {
                    continue;
                }

                if (!targetTable.TryRegisterAlias(alias, index, out int existingIndex))
                {
                    diagnostics?.ReportWarning(
                        "ERA1804",
                        $"Alias '{alias}' (index {index}) conflicts with existing index {existingIndex} in '{tableKey}'; keeping existing mapping.",
                        new SourceSpan(0, lineNo, 1, lineNo, rawLine.Length + 1),
                        filePath,
                        rawLine);
                }
            }
        }
    }

    private static void ParseAlsIntoErd(
        string content,
        ErdDefinition targetErd,
        string? filePath,
        DiagnosticBag? diagnostics)
    {
        foreach ((int lineNo, string rawLine, string[] cols) in ReadCsvRowsWithLineNumbers(content))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            if (!int.TryParse(cols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            {
                continue;
            }

            if (index < 0)
            {
                diagnostics?.ReportWarning(
                    "ERA1803",
                    $"Alias index {index} is negative for ERD '{targetErd.VariableName}'; entry ignored.",
                    new SourceSpan(0, lineNo, 1, lineNo, rawLine.Length + 1),
                    filePath,
                    rawLine);
                continue;
            }

            for (int i = 1; i < cols.Length; i++)
            {
                string alias = cols[i].Trim();
                if (alias.Length == 0)
                {
                    continue;
                }

                if (!targetErd.TryRegisterAlias(alias, index, out int existingIndex))
                {
                    diagnostics?.ReportWarning(
                        "ERA1804",
                        $"Alias '{alias}' (index {index}) conflicts with existing index {existingIndex} in ERD '{targetErd.VariableName}'; keeping existing mapping.",
                        new SourceSpan(0, lineNo, 1, lineNo, rawLine.Length + 1),
                        filePath,
                        rawLine);
                }
            }
        }
    }

    private static (string VariableName, int DimensionIndex) SplitErdStem(string stem)
    {
        int atIndex = stem.LastIndexOf('@');
        if (atIndex > 0 && int.TryParse(stem[(atIndex + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedDim))
        {
            return (stem[..atIndex], parsedDim);
        }

        return (stem, 0);
    }

    public static void ParseVarExtInto(string content, List<VarExtDefinition> definitions)
    {
        foreach (string[] cols in ReadCsvRows(content))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            string col0 = cols[0].Trim();
            if (col0.Length == 0)
            {
                continue;
            }

            // Standard EM+EE VarExt*.csv schema:
            //   SAVE_MAPS / GLOBAL_MAPS / STATIC_MAPS, <id1>[, <id2>...]
            //   SAVE_XMLS / GLOBAL_XMLS / STATIC_XMLS, <id1>[, <id2>...]
            //   SAVE_DTS  / GLOBAL_DTS  / STATIC_DTS,  <id1>[, <id2>...]
            if (TryParseVarExtHeaderKeyword(col0, out VarExtKind headerKind, out bool headerSaved, out bool headerGlobal, out bool headerStatic))
            {
                for (int i = 1; i < cols.Length; i++)
                {
                    string entryName = cols[i].Trim();
                    if (entryName.Length > 0)
                    {
                        definitions.Add(new VarExtDefinition(entryName, headerKind, headerSaved, headerGlobal, InitialValue: null, IsStatic: headerStatic));
                    }
                }

                continue;
            }

            // Legacy schema fallback: <name>, MAP|XML|DT|DATATABLE, SAVEDATA|GLOBAL|STATIC[, <initialValue>]
            string kindStr = cols[1].Trim().ToUpperInvariant();
            VarExtKind kind;
            switch (kindStr)
            {
                case "MAP":
                    kind = VarExtKind.Map;
                    break;
                case "XML":
                    kind = VarExtKind.Xml;
                    break;
                case "DT":
                case "DATATABLE":
                    kind = VarExtKind.DataTable;
                    break;
                default:
                    continue;
            }

            bool isSavedata = false;
            bool isGlobal = false;
            bool isStatic = false;
            string? initialValue = null;

            for (int i = 2; i < cols.Length; i++)
            {
                string flag = cols[i].Trim();
                if (flag.Equals("SAVEDATA", StringComparison.OrdinalIgnoreCase))
                {
                    isSavedata = true;
                }
                else if (flag.Equals("GLOBAL", StringComparison.OrdinalIgnoreCase))
                {
                    isGlobal = true;
                }
                else if (flag.Equals("STATIC", StringComparison.OrdinalIgnoreCase))
                {
                    isStatic = true;
                }
                else if (flag.Length > 0 && initialValue is null)
                {
                    initialValue = flag;
                }
            }

            definitions.Add(new VarExtDefinition(col0, kind, isSavedata, isGlobal, initialValue, isStatic));
        }
    }

    private static bool TryParseVarExtHeaderKeyword(
        string keyword,
        out VarExtKind kind,
        out bool isSavedata,
        out bool isGlobal,
        out bool isStatic)
    {
        switch (keyword.ToUpperInvariant())
        {
            case "SAVE_MAPS":
                kind = VarExtKind.Map; isSavedata = true; isGlobal = false; isStatic = false; return true;
            case "GLOBAL_MAPS":
                kind = VarExtKind.Map; isSavedata = false; isGlobal = true; isStatic = false; return true;
            case "STATIC_MAPS":
                kind = VarExtKind.Map; isSavedata = false; isGlobal = false; isStatic = true; return true;
            case "SAVE_XMLS":
                kind = VarExtKind.Xml; isSavedata = true; isGlobal = false; isStatic = false; return true;
            case "GLOBAL_XMLS":
                kind = VarExtKind.Xml; isSavedata = false; isGlobal = true; isStatic = false; return true;
            case "STATIC_XMLS":
                kind = VarExtKind.Xml; isSavedata = false; isGlobal = false; isStatic = true; return true;
            case "SAVE_DTS":
                kind = VarExtKind.DataTable; isSavedata = true; isGlobal = false; isStatic = false; return true;
            case "GLOBAL_DTS":
                kind = VarExtKind.DataTable; isSavedata = false; isGlobal = true; isStatic = false; return true;
            case "STATIC_DTS":
                kind = VarExtKind.DataTable; isSavedata = false; isGlobal = false; isStatic = true; return true;
            default:
                kind = default; isSavedata = false; isGlobal = false; isStatic = false; return false;
        }
    }

    public static ResourceCatalog LoadResources(IVirtualFileSystem vfs, bool sortWithFilename = false)
    {
        if (!vfs.DirectoryExists("resources"))
        {
            return ResourceCatalog.Empty;
        }

        var sprites = new Dictionary<string, SpriteDescriptor>(StringComparer.OrdinalIgnoreCase);
        var animeHeaders = new Dictionary<string, (int Width, int Height, List<AnimeFrameDescriptor> Frames)>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> csvFiles = vfs.EnumerateFiles("resources", "*.csv", recursive: true);
        if (sortWithFilename)
        {
            csvFiles = csvFiles.OrderBy(static p => p, VfsPathNormalizer.Comparer);
        }

        foreach (string csvPath in csvFiles)
        {
            string csvDir = VfsPathNormalizer.GetDirectoryName(csvPath);
            ParseResourceCsv(vfs.ReadAllText(csvPath), csvDir, sprites, animeHeaders);
        }

        var animeSprites = new Dictionary<string, AnimeSpriteDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, (int width, int height, List<AnimeFrameDescriptor> frames)) in animeHeaders)
        {
            animeSprites[name] = new AnimeSpriteDescriptor(name, width, height, frames);
        }

        return new ResourceCatalog(sprites, animeSprites);
    }

    public static void ParseResourceCsv(
        string csvText,
        string baseDirectory,
        Dictionary<string, SpriteDescriptor> sprites,
        Dictionary<string, (int Width, int Height, List<AnimeFrameDescriptor> Frames)> animeHeaders)
    {
        foreach (string[] cols in ReadCsvRows(csvText))
        {
            if (cols.Length < 2)
            {
                continue;
            }

            string name = cols[0].Trim();
            string second = cols[1].Trim();
            if (name.Length == 0 || second.Length == 0)
            {
                continue;
            }

            // ANIME header: name,ANIME,width,height
            if (second.Equals("ANIME", StringComparison.OrdinalIgnoreCase))
            {
                int w = cols.Length >= 3 ? ParseIntOrDefault(cols[2], 0) : 0;
                int h = cols.Length >= 4 ? ParseIntOrDefault(cols[3], 0) : 0;
                animeHeaders[name] = (w, h, []);
                continue;
            }

            string imagePath = VfsPathNormalizer.Combine(baseDirectory, second);
            int x = cols.Length >= 3 ? ParseIntOrDefault(cols[2], 0) : 0;
            int y = cols.Length >= 4 ? ParseIntOrDefault(cols[3], 0) : 0;
            int width = cols.Length >= 5 ? ParseIntOrDefault(cols[4], 0) : 0;
            int height = cols.Length >= 6 ? ParseIntOrDefault(cols[5], 0) : 0;
            int ox = cols.Length >= 7 ? ParseIntOrDefault(cols[6], 0) : 0;
            int oy = cols.Length >= 8 ? ParseIntOrDefault(cols[7], 0) : 0;

            if (animeHeaders.TryGetValue(name, out var animeEntry))
            {
                int delayMs = cols.Length >= 9 ? ParseIntOrDefault(cols[8], 100) : 100;
                animeEntry.Frames.Add(new AnimeFrameDescriptor(imagePath, x, y, width, height, ox, oy, delayMs));
            }
            else
            {
                sprites[name] = new SpriteDescriptor(name, imagePath, x, y, width, height, ox, oy);
            }
        }
    }

    private static IEnumerable<string> EnumerateDistinctFiles(IVirtualFileSystem vfs, string pattern, bool sort)
    {
        IEnumerable<string> files = vfs.EnumerateFiles(string.Empty, pattern, recursive: true);
        return sort ? files.OrderBy(static p => p, VfsPathNormalizer.Comparer) : files;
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

    private static IEnumerable<string[]> ReadCsvRows(string text)
    {
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string cleaned = StripInlineComment(line).Trim();
            if (cleaned.Length == 0)
            {
                continue;
            }

            yield return cleaned.Split(',');
        }
    }

    private static IEnumerable<(int LineNumber, string RawLine, string[] Columns)> ReadCsvRowsWithLineNumbers(string text)
    {
        using var reader = new StringReader(text);
        string? line;
        int lineNo = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNo++;
            string cleaned = StripInlineComment(line).Trim();
            if (cleaned.Length == 0)
            {
                continue;
            }

            yield return (lineNo, line, cleaned.Split(','));
        }
    }

    private static string StripInlineComment(string line)
    {
        int semi = line.IndexOf(';');
        return semi >= 0 ? line[..semi] : line;
    }

    private static bool TryParseLong(string text, out long value) =>
        long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static int ParseIntOrDefault(string text, int fallback) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) ? val : fallback;

    private static bool TryParseLongList(string raw, out long[] values)
    {
        string[] parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        var list = new List<long>(parts.Length);
        foreach (string p in parts)
        {
            if (!TryParseLong(p, out long v))
            {
                values = [];
                return false;
            }

            list.Add(v);
        }

        values = list.ToArray();
        return values.Length > 0;
    }
}
