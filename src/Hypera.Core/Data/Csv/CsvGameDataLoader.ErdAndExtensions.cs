using System.Globalization;
using Hypera.Diagnostics;
using Hypera.VirtualFs;

namespace Hypera.Data;

public sealed partial class CsvGameDataLoader
{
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
}
