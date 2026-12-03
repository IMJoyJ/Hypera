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
public sealed partial class CsvGameDataLoader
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

    private static IEnumerable<string> EnumerateDistinctFiles(IVirtualFileSystem vfs, string pattern, bool sort)
    {
        IEnumerable<string> files = vfs.EnumerateFiles(string.Empty, pattern, recursive: true);
        return sort ? files.OrderBy(static p => p, VfsPathNormalizer.Comparer) : files;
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
