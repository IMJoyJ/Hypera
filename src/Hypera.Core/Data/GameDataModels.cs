using System.Collections;
using System.Collections.Immutable;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Data;

/// <summary>
/// Metadata parsed from CSV/GameBase.csv.
/// </summary>
public sealed record GameBaseData
{
    public static GameBaseData Default { get; } = new();

    public long Code { get; init; }
    public long Version { get; init; }
    public string VersionName { get; init; } = string.Empty;
    public long AllowVersion { get; init; } = -1;
    public string Title { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string Year { get; init; } = string.Empty;
    public string Info { get; init; } = string.Empty;
    public long DefaultChara { get; init; } = -1;
    public long NoItem { get; init; }
    public string Url { get; init; } = string.Empty;
}

/// <summary>
/// Immutable character template parsed from CSV/Chara*.csv.
/// </summary>
public sealed record CharacterTemplate
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string CallName { get; init; } = string.Empty;
    public string NickName { get; init; } = string.Empty;
    public string MasterName { get; init; } = string.Empty;
    public bool IsSpChara { get; init; }

    public IReadOnlyDictionary<int, long> Base { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> MaxBase { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> Abl { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> Talent { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> Exp { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> Mark { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> Relation { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> Equip { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> CFlag { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, string> CStr { get; init; } = ImmutableDictionary<int, string>.Empty;
    public IReadOnlyDictionary<int, long> Juel { get; init; } = ImmutableDictionary<int, long>.Empty;
    public IReadOnlyDictionary<int, long> Stain { get; init; } = ImmutableDictionary<int, long>.Empty;
}

/// <summary>
/// Indexed name table parsed from *Name.csv (e.g. Abl.csv, Talent.csv, Item.csv) plus optional *.als aliases.
/// Primary CSV names are stored trimmed up to the highest populated index to avoid allocating large empty arrays.
/// </summary>
public sealed class CsvNameTable
{
    private readonly int _length;
    private readonly string[] _trimmedNames;
    private readonly Dictionary<string, int> _nameToIndex;
    private IReadOnlyList<string>? _namesView;

    public CsvNameTable(int length, IReadOnlyDictionary<int, string> entries, bool ignoreCase = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _length = length;
        _nameToIndex = new Dictionary<string, int>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        int maxIdx = -1;
        foreach ((int idx, string name) in entries)
        {
            if ((uint)idx < (uint)length && !string.IsNullOrEmpty(name) && idx > maxIdx)
            {
                maxIdx = idx;
            }
        }

        if (maxIdx >= 0)
        {
            _trimmedNames = new string[maxIdx + 1];
            Array.Fill(_trimmedNames, string.Empty);

            foreach ((int idx, string name) in entries)
            {
                if ((uint)idx < (uint)length)
                {
                    if ((uint)idx < (uint)_trimmedNames.Length)
                    {
                        _trimmedNames[idx] = name;
                    }

                    if (!string.IsNullOrEmpty(name))
                    {
                        _nameToIndex.TryAdd(name, idx);
                    }
                }
            }
        }
        else
        {
            _trimmedNames = [];
        }
    }

    public int Length => _length;

    public string this[int index] => (uint)index < (uint)_trimmedNames.Length ? _trimmedNames[index] : string.Empty;

    public IReadOnlyList<string> Names => _namesView ??= new NameListView(this);

    internal ReadOnlySpan<string> TrimmedNames => _trimmedNames;

    public bool TryGetIndex(string name, out int index) => _nameToIndex.TryGetValue(name, out index);

    /// <summary>
    /// Registers an additional keyword alias for <paramref name="index"/> without overwriting the primary CSV name.
    /// Returns <see langword="false"/> if <paramref name="alias"/> is already bound to a different index.
    /// </summary>
    internal bool TryRegisterAlias(string alias, int index, out int existingIndex)
    {
        if (string.IsNullOrEmpty(alias) || (uint)index >= (uint)_length)
        {
            existingIndex = -1;
            return false;
        }

        if (_nameToIndex.TryGetValue(alias, out existingIndex))
        {
            return existingIndex == index;
        }

        _nameToIndex[alias] = index;
        existingIndex = index;
        return true;
    }

    private sealed class NameListView(CsvNameTable owner) : IReadOnlyList<string>
    {
        public string this[int index]
        {
            get
            {
                if ((uint)index >= (uint)owner._length)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                return owner[index];
            }
        }

        public int Count => owner._length;

        public IEnumerator<string> GetEnumerator()
        {
            for (int i = 0; i < owner._length; i++)
            {
                yield return owner[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

/// <summary>
/// Named dimension indices parsed from *.erd files (and optional companion *.als aliases).
/// </summary>
public sealed class ErdDefinition
{
    private readonly Dictionary<string, int> _nameToIndex;
    private readonly Dictionary<int, string> _indexToName;

    public ErdDefinition(
        string variableName,
        int dimensionIndex,
        IReadOnlyDictionary<string, int> nameToIndex,
        IReadOnlyDictionary<int, string> indexToName,
        bool ignoreCase = true)
    {
        VariableName = variableName;
        DimensionIndex = dimensionIndex;
        _nameToIndex = new Dictionary<string, int>(nameToIndex, ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _indexToName = new Dictionary<int, string>(indexToName);
    }

    public string VariableName { get; }
    public int DimensionIndex { get; }
    public IReadOnlyDictionary<string, int> NameToIndex => _nameToIndex;
    public IReadOnlyDictionary<int, string> IndexToName => _indexToName;

    public bool TryGetIndex(string name, out int index) => _nameToIndex.TryGetValue(name, out index);
    public bool TryGetName(int index, out string? name) => _indexToName.TryGetValue(index, out name);

    internal bool TryRegisterAlias(string alias, int index, out int existingIndex)
    {
        if (string.IsNullOrEmpty(alias) || index < 0)
        {
            existingIndex = -1;
            return false;
        }

        if (_nameToIndex.TryGetValue(alias, out existingIndex))
        {
            return existingIndex == index;
        }

        _nameToIndex[alias] = index;
        existingIndex = index;
        return true;
    }
}

public enum VarExtKind : byte
{
    Map = 0,
    Xml = 1,
    DataTable = 2,
}

/// <summary>
/// Extended variable declaration parsed from CSV/VarExt*.csv.
/// </summary>
public sealed record VarExtDefinition(
    string Name,
    VarExtKind Kind,
    bool IsSavedata,
    bool IsGlobal,
    string? InitialValue = null,
    bool IsStatic = false);

/// <summary>
/// Static sprite descriptor parsed from resources/*.csv.
/// </summary>
public sealed record SpriteDescriptor(
    string Name,
    string SourceImagePath,
    int X,
    int Y,
    int Width,
    int Height,
    int OffsetX = 0,
    int OffsetY = 0);

/// <summary>
/// Single frame of an animated sprite parsed from resources/*.csv (ANIME).
/// </summary>
public sealed record AnimeFrameDescriptor(
    string SourceImagePath,
    int X,
    int Y,
    int Width,
    int Height,
    int OffsetX,
    int OffsetY,
    int DelayMs);

/// <summary>
/// Multi-frame animated sprite descriptor parsed from resources/*.csv (ANIME).
/// </summary>
public sealed record AnimeSpriteDescriptor(
    string Name,
    int Width,
    int Height,
    IReadOnlyList<AnimeFrameDescriptor> Frames);

/// <summary>
/// Aggregate catalog of sprite and animation descriptors loaded from resources/*.csv.
/// </summary>
public sealed class ResourceCatalog
{
    public static ResourceCatalog Empty { get; } = new(
        new Dictionary<string, SpriteDescriptor>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, AnimeSpriteDescriptor>(StringComparer.OrdinalIgnoreCase));

    public ResourceCatalog(
        IReadOnlyDictionary<string, SpriteDescriptor> sprites,
        IReadOnlyDictionary<string, AnimeSpriteDescriptor> animeSprites)
    {
        Sprites = sprites;
        AnimeSprites = animeSprites;
    }

    public IReadOnlyDictionary<string, SpriteDescriptor> Sprites { get; }
    public IReadOnlyDictionary<string, AnimeSpriteDescriptor> AnimeSprites { get; }
}

/// <summary>
/// Complete immutable game CSV/ERD/ALS/Resource dataset loaded from an <see cref="VirtualFs.IVirtualFileSystem"/>.
/// </summary>
public sealed class GameData
{
    public required GameBaseData GameBase { get; init; }
    public required ReplaceConfiguration ReplaceConfig { get; init; }
    public required IReadOnlyDictionary<string, string> RenameDictionary { get; init; }
    public required IReadOnlyDictionary<string, int[]> VariableSizes { get; init; }
    public required IReadOnlyDictionary<string, CsvNameTable> NameTables { get; init; }
    public required IReadOnlyList<long> ItemPrices { get; init; }
    public required IReadOnlyDictionary<int, CharacterTemplate> Characters { get; init; }
    public required IReadOnlyDictionary<int, CharacterTemplate> SpCharacters { get; init; }
    public required IReadOnlyList<ErdDefinition> ErdDefinitions { get; init; }
    public required IReadOnlyList<VarExtDefinition> VarExtDefinitions { get; init; }
    public required ResourceCatalog Resources { get; init; }
    public ImmutableArray<Diagnostic> Diagnostics { get; init; } = ImmutableArray<Diagnostic>.Empty;

    public int GetVariableSize(string variableName, int dimension = 0, int fallback = 1000)
    {
        if (VariableSizes.TryGetValue(variableName, out int[]? dims) && (uint)dimension < (uint)dims.Length)
        {
            return dims[dimension];
        }

        return fallback;
    }
}
