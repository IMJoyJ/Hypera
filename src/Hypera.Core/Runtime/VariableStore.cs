using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;

namespace Hypera.Runtime;

/// <summary>
/// Zero-<c>GlobalStatic</c>, high-locality variable store implementing <see cref="IVariableStore"/>,
/// all 171 built-in Emuera variables, user <c>#DIM</c>/<c>#DIMS</c> (1D..3D), function-static <c>LOCAL@FUNC</c>,
/// CSV <c>*NAME</c> and ERD keyword indices, plus instance-isolated RNG, Regex, DataTable, XML, and Map stores.
/// </summary>
public sealed partial class VariableStore : IVariableStore
{
    private const int HotSlotCapacity = 4096;

    private readonly BytecodeModule? _module;
    private readonly VariableSlotStorage?[] _hotSlots = new VariableSlotStorage?[HotSlotCapacity];
    private readonly Dictionary<int, VariableSlotStorage> _coldSlots = [];
    private int _maxSlotId = -1;
    private long _dynamicSlotVersion;

    internal long DynamicSlotVersion => _dynamicSlotVersion;
    internal VariableSlotStorage?[] HotSlotsArray => _hotSlots;

    // Only stores slots NOT present in _module (built-in fallbacks & runtime dynamic LOCAL@FUNC slots).
    private readonly Dictionary<string, int> _localNameToSlot;
    private readonly Dictionary<(string VarName, int Dim), Dictionary<string, long>> _erdNameToIndex;
    private readonly Dictionary<(string VarName, int Dim), Dictionary<long, string>> _erdIndexToName = [];
    private readonly Dictionary<string, CsvNameTable> _csvNameTables;
    private readonly Dictionary<int, EngineSaveSlotSnapshot> _memorySaves = [];

    private CompilerOptions _compilerOptions;
    private ReplaceConfiguration _replaceConfig;
    private RuntimeOptions _runtimeOptions = RuntimeOptions.Default;
    private Func<string>? _drawLineStrBuilder;
    private string? _cachedDrawLineStr;
    private GameBaseData _gameBase = GameBaseData.Default;
    private readonly CharacterStore _characters;

    // Function-static auto-created slots for dynamic LOCAL@FUNC / ARG@FUNC / LOCALS@FUNC / ARGS@FUNC lookups
    private readonly StringComparer _identComparer;

    // Well-known hot built-in SlotIds
    public int ResultSlotId { get; private set; } = -1;
    public int ResultsSlotId { get; private set; } = -1;
    public int CountSlotId { get; private set; } = -1;
    public int TargetSlotId { get; private set; } = -1;
    public int MasterSlotId { get; private set; } = -1;
    public int AssiSlotId { get; private set; } = -1;
    public int PlayerSlotId { get; private set; } = -1;
    public int AssiPlaySlotId { get; private set; } = -1;
    public int SelectComSlotId { get; private set; } = -1;
    public int NextComSlotId { get; private set; } = -1;
    public int PrevComSlotId { get; private set; } = -1;
    public int BoughtSlotId { get; private set; } = -1;
    public int MoneySlotId { get; private set; } = -1;
    public int DaySlotId { get; private set; } = -1;
    public int TimeSlotId { get; private set; } = -1;
    public int FlagSlotId { get; private set; } = -1;
    public int TFlagSlotId { get; private set; } = -1;
    public int ItemSlotId { get; private set; } = -1;
    public int ItemSalesSlotId { get; private set; } = -1;
    public int ItemPriceSlotId { get; private set; } = -1;
    public int NoItemSlotId { get; private set; } = -1;
    public int UpSlotId { get; private set; } = -1;
    public int DownSlotId { get; private set; } = -1;
    public int LoseBaseSlotId { get; private set; } = -1;
    public int PalamLvSlotId { get; private set; } = -1;
    public int ExpLvSlotId { get; private set; } = -1;
    public int PbandSlotId { get; private set; } = -1;
    public int EjacSlotId { get; private set; } = -1;
    public int RandDataSlotId { get; private set; } = -1;
    public int GlobalSlotId { get; private set; } = -1;
    public int GlobalsSlotId { get; private set; } = -1;
    public int StrSlotId { get; private set; } = -1;
    public int SaveStrSlotId { get; private set; } = -1;
    public int TStrSlotId { get; private set; } = -1;
    public int SaveDataTextSlotId { get; private set; } = -1;
    public int TrainNameSlotId { get; private set; } = -1;
    public int ItemNameSlotId { get; private set; } = -1;
    public int AblNameSlotId { get; private set; } = -1;
    public int TalentNameSlotId { get; private set; } = -1;
    public int MarkNameSlotId { get; private set; } = -1;
    public int ExpNameSlotId { get; private set; } = -1;
    public int PalamNameSlotId { get; private set; } = -1;

    public VariableStore(
        BytecodeModule? module = null,
        CharacterStore? characterStore = null,
        long? randomSeed = null)
        : this(module, characterStore, randomSeed, slotProgressCallback: null, cancellationToken: default)
    {
    }

    internal VariableStore(
        BytecodeModule? module,
        CharacterStore? characterStore,
        long? randomSeed,
        Action<int, int>? slotProgressCallback,
        CancellationToken cancellationToken)
    {
        _module = module;
        _compilerOptions = module?.CompilerOptions ?? CompilerOptions.Default;
        _replaceConfig = module?.ReplaceConfig ?? ReplaceConfiguration.Default;
        _identComparer = _compilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        _localNameToSlot = new Dictionary<string, int>(_identComparer);
        _erdNameToIndex = new Dictionary<(string, int), Dictionary<string, long>>();
        _csvNameTables = new Dictionary<string, CsvNameTable>(StringComparer.OrdinalIgnoreCase);

        _characters = characterStore ?? new CharacterStore(_compilerOptions, _replaceConfig);
        _characters.BindVariableStore(this, _compilerOptions, _replaceConfig);

        Random = randomSeed.HasValue ? new SfmtRandom(randomSeed.Value) : new SfmtRandom();
        Random.UseNewRandom = _compilerOptions.UseNewRandom;
        Regexes = new RegexCache();
        DataTables = new DataTableStore();
        Xmls = new XmlStore();
        Maps = new MapStore();

        InitializeSlots(module, slotProgressCallback, cancellationToken);
        ApplyDefaultSystemValues();
    }

    public CharacterStore Characters => _characters;
    public SfmtRandom Random { get; }
    public RegexCache Regexes { get; }
    public DataTableStore DataTables { get; }
    public XmlStore Xmls { get; }
    public MapStore Maps { get; }

    public CompilerOptions CompilerOptions => _compilerOptions;
    public ReplaceConfiguration ReplaceConfig => _replaceConfig;
    public GameBaseData GameBase => _gameBase;
    public int SlotCount => _maxSlotId + 1;
    public int MaterializedSlotCount
    {
        get
        {
            int count = _coldSlots.Count;
            for (int i = 0; i < _hotSlots.Length; i++)
            {
                if (_hotSlots[i] is not null) count++;
            }

            return count;
        }
    }

    public IEnumerable<string> VariableNames =>
        _module is null
            ? _localNameToSlot.Keys
            : _module.StaticVariableNames.Concat(_localNameToSlot.Keys);

    // Runtime calculated state hooks
    public long ContextLineCount { get; set; }
    public bool LastInputWasTimeout { get; set; }
    public string WindowTitle { get; set; } = string.Empty;
    public long LastLoadNo { get; set; } = -1;
    public long LastLoadVersion { get; set; } = -1;
    public string LastLoadText { get; set; } = string.Empty;

    public Func<string>? CurrentFileProvider { get; set; }
    public Func<long>? CurrentLineProvider { get; set; }
    public Func<string>? CurrentFunctionProvider { get; set; }

    /// <summary>
    /// Configures runtime viewport/font options (and optional engine line builder) used to compute
    /// and cache <c>DRAWLINESTR</c> at runtime. Invalidates any previously cached value.
    /// </summary>
    public void ConfigureDrawLineOptions(RuntimeOptions runtimeOptions, Func<string>? drawLineStrBuilder = null)
    {
        _runtimeOptions = runtimeOptions ?? RuntimeOptions.Default;
        _drawLineStrBuilder = drawLineStrBuilder;
        _cachedDrawLineStr = null;
    }

    // Fast scalar conveniences for RESULT / RESULTS / COUNT / TARGET / MASTER / ASSI / PLAYER / SELECTCOM / NEXTCOM
    public long Result
    {
        get => GetInt0D(ResultSlotId);
        set => SetInt0D(ResultSlotId, value);
    }

    public string Results
    {
        get => GetStr0D(ResultsSlotId);
        set => SetStr0D(ResultsSlotId, value);
    }

    public long Count
    {
        get => GetInt0D(CountSlotId);
        set => SetInt0D(CountSlotId, value);
    }

    public long Target
    {
        get => GetInt0D(TargetSlotId);
        set => SetInt0D(TargetSlotId, value);
    }

    public long Master
    {
        get => GetInt0D(MasterSlotId);
        set => SetInt0D(MasterSlotId, value);
    }

    public long Assi
    {
        get => GetInt0D(AssiSlotId);
        set => SetInt0D(AssiSlotId, value);
    }

    public long Player
    {
        get => GetInt0D(PlayerSlotId);
        set => SetInt0D(PlayerSlotId, value);
    }

    public long SelectCom
    {
        get => GetInt0D(SelectComSlotId);
        set => SetInt0D(SelectComSlotId, value);
    }

    public long NextCom
    {
        get => GetInt0D(NextComSlotId);
        set => SetInt0D(NextComSlotId, value);
    }

    public long PrevCom
    {
        get => GetInt0D(PrevComSlotId);
        set => SetInt0D(PrevComSlotId, value);
    }

    public string SaveDataText
    {
        get => GetStr0D(SaveDataTextSlotId);
        set => SetStr0D(SaveDataTextSlotId, value);
    }

    public Span<long> ResultSpan => GetIntSpan(ResultSlotId);
    public Span<string> ResultsSpan => GetStrSpan(ResultsSlotId);
    public Span<long> RandDataSpan => GetIntSpan(RandDataSlotId);
}
