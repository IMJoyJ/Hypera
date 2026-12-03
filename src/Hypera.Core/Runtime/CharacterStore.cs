using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;

namespace Hypera.Runtime;

/// <summary>
/// Instance-isolated character roster and dense per-character array store implementing <see cref="ICharacterStore"/>
/// plus full Emuera character management (<c>ADDCHARA</c>, <c>ADDSPCHARA</c>, <c>ADDDEFCHARA</c>, <c>ADDVOIDCHARA</c>,
/// <c>DELCHARA</c>, <c>DELALLCHARA</c>, <c>SWAPCHARA</c>, <c>SORTCHARA</c>, <c>COPYCHARA</c>, <c>ADDCOPYCHARA</c>,
/// <c>PICKUPCHARA</c>, <c>FINDCHARA</c>, <c>GETCHARA</c>).
/// </summary>
public sealed partial class CharacterStore : ICharacterStore
{
    internal sealed class CharacterRecord
    {
        // Each slot array is null until the first non-default / non-empty write, and grows on demand up to schema.TotalLength.
        public required long[]?[] IntSlots { get; init; }
        public required string?[]?[] StrSlots { get; init; }
        public required uint[] IntSlotEpochs { get; init; }
        public required uint[] StrSlotEpochs { get; init; }
        public bool IsSp { get; set; }
        public uint CowEpoch { get; set; }

        public CharacterRecord CloneShallow(uint cowEpoch)
        {
            var intCopy = new long[]?[IntSlots.Length];
            IntSlots.AsSpan().CopyTo(intCopy);
            var strCopy = new string?[]?[StrSlots.Length];
            StrSlots.AsSpan().CopyTo(strCopy);
            var intEpochsCopy = new uint[IntSlotEpochs.Length];
            IntSlotEpochs.AsSpan().CopyTo(intEpochsCopy);
            var strEpochsCopy = new uint[StrSlotEpochs.Length];
            StrSlotEpochs.AsSpan().CopyTo(strEpochsCopy);
            return new CharacterRecord
            {
                IntSlots = intCopy,
                StrSlots = strCopy,
                IntSlotEpochs = intEpochsCopy,
                StrSlotEpochs = strEpochsCopy,
                IsSp = IsSp,
                CowEpoch = cowEpoch,
            };
        }

        public CharacterRecord CloneDeep(uint cowEpoch = 0)
        {
            var rawIntCopy = new long[]?[IntSlots.Length];
            var intEpochsCopy = new uint[IntSlots.Length];
            for (int i = 0; i < IntSlots.Length; i++)
            {
                long[]? src = IntSlots[i];
                if (src is { Length: > 0 })
                {
                    var dst = new long[src.Length];
                    src.AsSpan().CopyTo(dst);
                    rawIntCopy[i] = dst;
                    intEpochsCopy[i] = cowEpoch;
                }
            }

            var strCopy = new string?[]?[StrSlots.Length];
            var strEpochsCopy = new uint[StrSlots.Length];
            for (int i = 0; i < StrSlots.Length; i++)
            {
                string?[]? src = StrSlots[i];
                if (src is { Length: > 0 })
                {
                    var dst = new string?[src.Length];
                    src.AsSpan().CopyTo(dst);
                    strCopy[i] = dst;
                    strEpochsCopy[i] = cowEpoch;
                }
            }

            return new CharacterRecord
            {
                IntSlots = rawIntCopy,
                StrSlots = strCopy,
                IntSlotEpochs = intEpochsCopy,
                StrSlotEpochs = strEpochsCopy,
                IsSp = IsSp,
                CowEpoch = cowEpoch,
            };
        }
    }

    internal sealed record CharacterStoreUndoSnapshot(
        CharacterRecord[] Characters,
        CharacterSlotSchema[] IntSchemas,
        CharacterSlotSchema[] StrSchemas);

    private readonly List<CharacterRecord> _characters = [];
    private uint _cowEpoch;
    private readonly Dictionary<int, CharacterTemplate> _templates = [];
    private readonly Dictionary<int, CharacterTemplate> _spTemplates = [];
    private readonly List<CharacterSlotSchema> _intSchemas = [];
    private readonly List<CharacterSlotSchema> _strSchemas = [];
    private readonly Dictionary<string, CharacterSlotSchema> _schemasByName;

    // Fast O(1) lookup table from global SlotId -> CharacterSlotSchema?
    private CharacterSlotSchema?[] _slotLookup = new CharacterSlotSchema?[256];

    private VariableStore? _variableStore;
    private CompilerOptions _compilerOptions;
    private ReplaceConfiguration _replaceConfig;

    // Cached global SlotIds for hot character built-ins
    public int NoSlotId { get; private set; } = -1;
    public int IsAssiSlotId { get; private set; } = -1;
    public int NameSlotId { get; private set; } = -1;
    public int CallNameSlotId { get; private set; } = -1;
    public int NickNameSlotId { get; private set; } = -1;
    public int MasterNameSlotId { get; private set; } = -1;
    public int BaseSlotId { get; private set; } = -1;
    public int MaxBaseSlotId { get; private set; } = -1;
    public int AblSlotId { get; private set; } = -1;
    public int TalentSlotId { get; private set; } = -1;
    public int ExpSlotId { get; private set; } = -1;
    public int MarkSlotId { get; private set; } = -1;
    public int PalamSlotId { get; private set; } = -1;
    public int SourceSlotId { get; private set; } = -1;
    public int ExSlotId { get; private set; } = -1;
    public int CFlagSlotId { get; private set; } = -1;
    public int JuelSlotId { get; private set; } = -1;
    public int RelationSlotId { get; private set; } = -1;
    public int EquipSlotId { get; private set; } = -1;
    public int TequipSlotId { get; private set; } = -1;
    public int StainSlotId { get; private set; } = -1;
    public int GotJuelSlotId { get; private set; } = -1;
    public int NowExSlotId { get; private set; } = -1;
    public int DownBaseSlotId { get; private set; } = -1;
    public int CupSlotId { get; private set; } = -1;
    public int CdownSlotId { get; private set; } = -1;
    public int TcvarSlotId { get; private set; } = -1;
    public int CStrSlotId { get; private set; } = -1;
    public int CdFlagSlotId { get; private set; } = -1;

    public CharacterStore(
        CompilerOptions? compilerOptions = null,
        ReplaceConfiguration? replaceConfig = null)
    {
        _compilerOptions = compilerOptions ?? CompilerOptions.Default;
        _replaceConfig = replaceConfig ?? ReplaceConfiguration.Default;
        _schemasByName = new Dictionary<string, CharacterSlotSchema>(
            _compilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    public int Count => _characters.Count;

    public IReadOnlyDictionary<int, CharacterTemplate> Templates => _templates;
    public IReadOnlyDictionary<int, CharacterTemplate> SpTemplates => _spTemplates;
    public IReadOnlyList<CharacterSlotSchema> IntSlotSchemas => _intSchemas;
    public IReadOnlyList<CharacterSlotSchema> StrSlotSchemas => _strSchemas;

    internal void BindVariableStore(VariableStore store, CompilerOptions compilerOptions, ReplaceConfiguration replaceConfig)
    {
        _variableStore = store;
        _compilerOptions = compilerOptions;
        _replaceConfig = replaceConfig;
    }

    public void UpdateReplaceConfiguration(ReplaceConfiguration replaceConfig) =>
        _replaceConfig = replaceConfig ?? ReplaceConfiguration.Default;

    internal CharacterSlotSchema RegisterSlotSchema(
        int globalSlotId,
        string name,
        VariableValueKind valueKind,
        ImmutableArray<int> dimensions,
        bool isSavedata,
        bool isUserDefined)
    {
        if ((uint)globalSlotId < (uint)_slotLookup.Length && _slotLookup[globalSlotId] is CharacterSlotSchema existing)
        {
            return existing;
        }

        int subRank = dimensions.Length;
        int d0 = subRank >= 1 ? Math.Max(1, dimensions[0]) : 1;
        int d1 = subRank >= 2 ? Math.Max(1, dimensions[1]) : 1;
        int d2 = subRank >= 3 ? Math.Max(1, dimensions[2]) : 1;

        List<CharacterSlotSchema> list = valueKind != VariableValueKind.Str ? _intSchemas : _strSchemas;
        int denseIdx = list.Count;
        var schema = new CharacterSlotSchema(
            globalSlotId,
            denseIdx,
            name,
            valueKind,
            subRank,
            d0,
            d1,
            d2,
            isSavedata,
            isUserDefined);

        list.Add(schema);
        _schemasByName[name] = schema;
        EnsureSlotLookupCapacity(globalSlotId);
        _slotLookup[globalSlotId] = schema;
        CacheBuiltinSlotId(name, globalSlotId);

        // Expand any already-created characters if schema registered dynamically (leave new slots null/lazy)
        for (int c = 0; c < _characters.Count; c++)
        {
            CharacterRecord rec = _characters[c];
            if (valueKind != VariableValueKind.Str && rec.IntSlots.Length <= denseIdx)
            {
                var expanded = new long[]?[_intSchemas.Count];
                rec.IntSlots.CopyTo(expanded, 0);
                var expandedEpochs = new uint[_intSchemas.Count];
                rec.IntSlotEpochs.CopyTo(expandedEpochs, 0);
                _characters[c] = new CharacterRecord
                {
                    IntSlots = expanded,
                    StrSlots = rec.StrSlots,
                    IntSlotEpochs = expandedEpochs,
                    StrSlotEpochs = rec.StrSlotEpochs,
                    IsSp = rec.IsSp,
                    CowEpoch = rec.CowEpoch,
                };
            }
            else if (valueKind == VariableValueKind.Str && rec.StrSlots.Length <= denseIdx)
            {
                var expanded = new string?[]?[_strSchemas.Count];
                rec.StrSlots.CopyTo(expanded, 0);
                var expandedEpochs = new uint[_strSchemas.Count];
                rec.StrSlotEpochs.CopyTo(expandedEpochs, 0);
                _characters[c] = new CharacterRecord
                {
                    IntSlots = rec.IntSlots,
                    StrSlots = expanded,
                    IntSlotEpochs = rec.IntSlotEpochs,
                    StrSlotEpochs = expandedEpochs,
                    IsSp = rec.IsSp,
                    CowEpoch = rec.CowEpoch,
                };
            }
        }

        return schema;
    }

    public void ResizeCharacterSlot(int globalSlotId, ReadOnlySpan<int> newDimensions)
    {
        CharacterSlotSchema schema = GetSchemaOrThrow(globalSlotId);
        int rank = newDimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, newDimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, newDimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, newDimensions[2]) : 1;

        var updated = schema with { SubRank = rank, Dim0 = d0, Dim1 = d1, Dim2 = d2 };
        _slotLookup[globalSlotId] = updated;
        _schemasByName[schema.Name] = updated;
        if (schema.ValueKind != VariableValueKind.Str)
        {
            _intSchemas[schema.DenseCharaVarIndex] = updated;
        }
        else
        {
            _strSchemas[schema.DenseCharaVarIndex] = updated;
        }

        int dense = updated.DenseCharaVarIndex;
        for (int c = 0; c < _characters.Count; c++)
        {
            CharacterRecord cur = _characters[c];
            if (updated.ValueKind != VariableValueKind.Str)
            {
                if (cur.IntSlots[dense] is null) continue;
                CharacterRecord rec = EnsureMutableRecordShallow(c);
                rec.IntSlots[dense] = null;
                rec.IntSlotEpochs[dense] = _cowEpoch;
            }
            else
            {
                if (cur.StrSlots[dense] is null) continue;
                CharacterRecord rec = EnsureMutableRecordShallow(c);
                rec.StrSlots[dense] = null;
                rec.StrSlotEpochs[dense] = _cowEpoch;
            }
        }
    }

    public void RegisterTemplate(CharacterTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.IsSpChara)
        {
            _spTemplates[template.Id] = template;
        }
        else
        {
            _templates[template.Id] = template;
        }
    }

    public bool HasTemplate(long charaNo, bool sp = false)
    {
        if (charaNo < int.MinValue || charaNo > int.MaxValue)
        {
            return false;
        }

        int id = (int)charaNo;
        if (sp)
        {
            return _spTemplates.ContainsKey(id);
        }

        return _templates.ContainsKey(id);
    }

    public CharacterTemplate? TryGetTemplate(long charaNo, bool sp = false)
    {
        if (charaNo < int.MinValue || charaNo > int.MaxValue)
        {
            return null;
        }

        int id = (int)charaNo;
        if (sp && _spTemplates.TryGetValue(id, out CharacterTemplate? spTmpl))
        {
            return spTmpl;
        }

        return _templates.TryGetValue(id, out CharacterTemplate? tmpl) ? tmpl : null;
    }

    public bool TryGetSchema(int globalSlotId, out CharacterSlotSchema? schema)
    {
        if ((uint)globalSlotId < (uint)_slotLookup.Length)
        {
            schema = _slotLookup[globalSlotId];
            return schema is not null;
        }

        schema = null;
        return false;
    }

    public bool TryGetSchemaByName(string name, out CharacterSlotSchema? schema) =>
        _schemasByName.TryGetValue(name, out schema);
}
