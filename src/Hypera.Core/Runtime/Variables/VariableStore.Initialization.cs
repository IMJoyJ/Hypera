using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    // -------------------------------------------------------------------------
    // Initialization & Internal Helpers
    // -------------------------------------------------------------------------

    private void InitializeSlots(
        BytecodeModule? module,
        Action<int, int>? slotProgressCallback,
        CancellationToken cancellationToken)
    {
        // 1. Scan module static descriptors without eagerly allocating FunctionStatic/GlobalDim arrays.
        //    Only character schemas (~29) and BuiltinStatic slots (~125) are materialized immediately (with lazy backing arrays).
        if (module is not null)
        {
            int totalStatic = module.StaticVariables.Length;
            _maxSlotId = Math.Max(_maxSlotId, module.MaxStaticSlotId);
            int reportStep = Math.Max(1, totalStatic / 16);
            for (int i = 0; i < totalStatic; i++)
            {
                if ((i & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                VariableSlotDescriptor desc = module.StaticVariables[i];
                bool isChara = desc.IsCharaData || desc.Scope == VariableScopeKind.CharacterDim;
                if (isChara || desc.Scope == VariableScopeKind.BuiltinStatic)
                {
                    MaterializeDescriptorSlot(desc);
                }

                if (slotProgressCallback is not null && ((i + 1) % reportStep == 0 || i + 1 == totalStatic))
                {
                    slotProgressCallback(i + 1, totalStatic);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 2. Ensure all 161 named built-in variables exist even when module is Empty or pruned
        int nextAutoSlotId = 0;
        foreach (BuiltinVariableSpec spec in BuiltinVariableCatalog.All)
        {
            if (spec.IsDynamicUserContainer)
            {
                continue;
            }

            if (TryResolveExistingSlot(spec.Name, out int existingId))
            {
                // Ensure built-in specs that came from module as Constant/CharaData still get hot-ID cached & schema registered
                if (TryGetMaterializedSlot(existingId) is null &&
                    (spec.IsCharaData || spec.Name.Equals("STR", StringComparison.OrdinalIgnoreCase) || spec.AssociatedCsvNameTable is not null))
                {
                    TryGetSlot(existingId);
                }

                CacheHotSlotId(spec.Name, existingId);
                continue;
            }

            while (IsSlotOccupied(nextAutoSlotId))
            {
                nextAutoSlotId++;
            }

            RegisterBuiltinSpecSlot(nextAutoSlotId++, spec);
        }

        if (_compilerOptions.SkiaRealNumericProfile)
        {
            foreach (BuiltinVariableSpec spec in BuiltinVariableCatalog.SkiaRealProfileVariables)
            {
                if (spec.IsDynamicUserContainer)
                {
                    continue;
                }

                if (TryResolveExistingSlot(spec.Name, out int existingId))
                {
                    CacheHotSlotId(spec.Name, existingId);
                    continue;
                }

                while (IsSlotOccupied(nextAutoSlotId))
                {
                    nextAutoSlotId++;
                }

                RegisterBuiltinSpecSlot(nextAutoSlotId++, spec);
            }
        }
    }

    private bool IsSlotOccupied(int slotId) =>
        TryGetMaterializedSlot(slotId) is not null ||
        (_module?.TryGetStaticDescriptor(slotId) is not null);

    private VariableSlotStorage MaterializeDescriptorSlot(VariableSlotDescriptor desc)
    {
        if (TryGetMaterializedSlot(desc.SlotId) is { } existing)
        {
            return existing;
        }

        BuiltinVariableCatalog.TryGet(desc.Name, _compilerOptions.IgnoreCase, _compilerOptions.SkiaRealNumericProfile, out BuiltinVariableSpec? builtinSpec);
        BuiltinCalcKind calcKind = ResolveCalcKind(desc.Name);

        int rank = desc.Dimensions.Length;
        int d0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
        int total = Math.Max(1, checked(d0 * d1 * d2));

        bool isChara = desc.IsCharaData || desc.Scope == VariableScopeKind.CharacterDim || (builtinSpec?.IsCharaData ?? false);
        bool isReadOnly = desc.IsConst || (builtinSpec?.IsReadOnly ?? false);

        long[]? initialInts = !isChara && calcKind == BuiltinCalcKind.None && desc.ValueKind is VariableValueKind.Int or VariableValueKind.Real && !desc.DefaultIntValues.IsDefaultOrEmpty
            ? [.. desc.DefaultIntValues]
            : null;
        string[]? initialStrs = !isChara && calcKind == BuiltinCalcKind.None && desc.ValueKind == VariableValueKind.Str && !desc.DefaultStrValues.IsDefaultOrEmpty
            ? [.. desc.DefaultStrValues]
            : null;

        var storage = new VariableSlotStorage
        {
            SlotId = desc.SlotId,
            Name = desc.Name,
            ValueKind = desc.ValueKind,
            Scope = desc.Scope,
            Rank = rank,
            Dim0 = d0,
            Dim1 = d1,
            Dim2 = d2,
            TotalLength = total,
            IsCharaData = isChara,
            IsSavedata = desc.IsSavedata || (builtinSpec?.IsSavedata ?? false),
            IsGlobal = desc.IsGlobal || (builtinSpec?.IsGlobal ?? false),
            IsConst = desc.IsConst || (builtinSpec?.IsConst ?? false),
            IsReadOnly = isReadOnly,
            AssociatedCsvNameTable = builtinSpec?.AssociatedCsvNameTable,
            CalcKind = calcKind,
            InitialIntValues = initialInts,
            InitialStrValues = initialStrs,
        };

        StoreSlotAt(desc.SlotId, storage, registerLocalName: false);

        if (isChara)
        {
            bool isUserChara = builtinSpec is null;
            _characters.RegisterSlotSchema(desc.SlotId, desc.Name, desc.ValueKind, desc.Dimensions, storage.IsSavedata, isUserChara);
        }

        return storage;
    }

    private void RegisterBuiltinSpecSlot(int slotId, BuiltinVariableSpec spec)
    {
        BuiltinCalcKind calcKind = ResolveCalcKind(spec.Name);
        int rank = spec.ArrayRank;
        int d0 = rank >= 1 && spec.DefaultDimensions.Length >= 1 ? Math.Max(1, spec.DefaultDimensions[0]) : 1;
        int d1 = rank >= 2 && spec.DefaultDimensions.Length >= 2 ? Math.Max(1, spec.DefaultDimensions[1]) : 1;
        int d2 = rank >= 3 && spec.DefaultDimensions.Length >= 3 ? Math.Max(1, spec.DefaultDimensions[2]) : 1;
        int total = Math.Max(1, checked(d0 * d1 * d2));

        var storage = new VariableSlotStorage
        {
            SlotId = slotId,
            Name = spec.Name,
            ValueKind = spec.ValueKind,
            Scope = spec.IsConst ? VariableScopeKind.Constant : spec.IsFunctionLocal ? VariableScopeKind.FunctionStatic : VariableScopeKind.BuiltinStatic,
            Rank = rank,
            Dim0 = d0,
            Dim1 = d1,
            Dim2 = d2,
            TotalLength = total,
            IsCharaData = spec.IsCharaData,
            IsSavedata = spec.IsSavedata,
            IsGlobal = spec.IsGlobal,
            IsConst = spec.IsConst,
            IsReadOnly = spec.IsReadOnly,
            AssociatedCsvNameTable = spec.AssociatedCsvNameTable,
            CalcKind = calcKind,
        };

        StoreSlotAt(slotId, storage, registerLocalName: true);

        if (spec.IsCharaData)
        {
            ImmutableArray<int> dims = rank == 0 ? [] : spec.DefaultDimensions;
            _characters.RegisterSlotSchema(slotId, spec.Name, spec.ValueKind, dims, spec.IsSavedata, isUserDefined: false);
        }
    }

    private int RegisterDynamicFunctionStaticSlot(string scopedName, VariableValueKind kind, int length)
    {
        int slotId = _maxSlotId + 1;
        var storage = new VariableSlotStorage
        {
            SlotId = slotId,
            Name = scopedName,
            ValueKind = kind,
            Scope = VariableScopeKind.FunctionStatic,
            Rank = 1,
            Dim0 = length,
            Dim1 = 1,
            Dim2 = 1,
            TotalLength = length,
        };

        StoreSlotAt(slotId, storage, registerLocalName: true);
        _dynamicSlotVersion++;
        return slotId;
    }

    private static void ResizeSlotStorage(VariableSlotStorage slot, ReadOnlySpan<int> dims) =>
        slot.ResizeAndClear(dims);

    private void StoreSlotAt(int slotId, VariableSlotStorage storage, bool registerLocalName)
    {
        if ((uint)slotId < HotSlotCapacity)
        {
            _hotSlots[slotId] = storage;
        }
        else
        {
            _coldSlots[slotId] = storage;
        }

        if (slotId > _maxSlotId)
        {
            _maxSlotId = slotId;
        }

        if (registerLocalName)
        {
            _localNameToSlot.TryAdd(storage.Name, slotId);
        }

        CacheHotSlotId(storage.Name, slotId);
    }

    private void ApplyDefaultSystemValues()
    {
        if (AssiSlotId >= 0) SetInt0D(AssiSlotId, -1L);
        if (TargetSlotId >= 0) SetInt0D(TargetSlotId, 1L);
        if (MasterSlotId >= 0) SetInt0D(MasterSlotId, 0L);
        if (PlayerSlotId >= 0) SetInt0D(PlayerSlotId, 0L);
        if (NextComSlotId >= 0) SetInt0D(NextComSlotId, -1L);
        if (PrevComSlotId >= 0) SetInt0D(PrevComSlotId, -1L);
        if (PbandSlotId >= 0) SetInt0D(PbandSlotId, _replaceConfig.PbandDef);
        if (EjacSlotId >= 0) SetInt0D(EjacSlotId, 10000L);

        if (PalamLvSlotId >= 0)
        {
            Span<long> dst = GetIntSpan(PalamLvSlotId);
            IReadOnlyList<long> defs = _replaceConfig.PalamLvDef;
            int n = Math.Min(dst.Length, defs.Count);
            for (int i = 0; i < n; i++)
            {
                dst[i] = defs[i];
            }
        }

        if (ExpLvSlotId >= 0)
        {
            Span<long> dst = GetIntSpan(ExpLvSlotId);
            IReadOnlyList<long> defs = _replaceConfig.ExpLvDef;
            int n = Math.Min(dst.Length, defs.Count);
            for (int i = 0; i < n; i++)
            {
                dst[i] = defs[i];
            }
        }

        LastLoadNo = -1L;
        LastLoadVersion = -1L;
        LastLoadText = string.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ResolveImplicitTargetIndex()
    {
        if (_compilerOptions.SystemNoTarget)
        {
            throw new InvalidOperationException("Implicit TARGET character variable indexing is disabled by SystemNoTarget.");
        }

        return checked((int)Target);
    }

    private void ResolveImplicitOrExplicitCharaIndices(
        VariableSlotStorage slot,
        ReadOnlySpan<long> indices,
        out int charaIndex,
        out ReadOnlySpan<long> subIndices)
    {
        if (indices.Length == slot.Rank + 1 || (slot.Rank == 0 && indices.Length >= 1))
        {
            charaIndex = checked((int)indices[0]);
            subIndices = indices[1..];
            return;
        }

        charaIndex = ResolveImplicitTargetIndex();
        subIndices = indices;
    }

    private long EvaluateCalcInt(BuiltinCalcKind kind, ReadOnlySpan<long> indices) =>
        kind switch
        {
            BuiltinCalcKind.Rand => _compilerOptions.CompatiRAND
                ? Random.NextCompatiRand(indices.IsEmpty ? 0L : indices[0])
                : Random.NextInt64(indices.IsEmpty ? 0L : indices[0]),
            BuiltinCalcKind.CharaNum => _characters.Count,
            BuiltinCalcKind.LineCount => ContextLineCount,
            BuiltinCalcKind.IsTimeout => LastInputWasTimeout ? 1L : 0L,
            BuiltinCalcKind.IntMax => long.MaxValue,
            BuiltinCalcKind.IntMin => long.MinValue,
            BuiltinCalcKind.Line => CurrentLineProvider?.Invoke() ?? 0L,
            BuiltinCalcKind.LastLoadNo => LastLoadNo,
            BuiltinCalcKind.LastLoadVersion => LastLoadVersion,
            BuiltinCalcKind.GameBaseGameCode => _gameBase.Code,
            BuiltinCalcKind.GameBaseVersion => _gameBase.Version,
            BuiltinCalcKind.GameBaseAllowVersion => _gameBase.AllowVersion,
            BuiltinCalcKind.GameBaseDefaultChara => _gameBase.DefaultChara,
            BuiltinCalcKind.GameBaseNoItem => _gameBase.NoItem,
            _ => 0L,
        };

    private string GetCachedDrawLineString()
    {
        string? cached = _cachedDrawLineStr;
        if (cached is not null)
        {
            return cached;
        }

        cached = _drawLineStrBuilder is not null
            ? _drawLineStrBuilder()
            : BuildDefaultDrawLineString(_runtimeOptions, _replaceConfig);
        _cachedDrawLineStr = cached;
        return cached;
    }

    internal static string BuildDefaultDrawLineString(RuntimeOptions rt, ReplaceConfiguration rep)
    {
        string unit = string.IsNullOrEmpty(rep.DrawLineString) ? "-" : rep.DrawLineString;
        int cols = Math.Max(1, rt.WindowX / Math.Max(1, rt.FontSize / 2));
        int unitWidth = Math.Max(1, EastAsianStringOps.GetStrlenS(unit, rt.LanguageCodePage));
        int repeatCount = Math.Max(1, cols / unitWidth);
        if (repeatCount == 1)
        {
            return unit;
        }

        var sb = new StringBuilder(repeatCount * unit.Length);
        for (int i = 0; i < repeatCount; i++)
        {
            sb.Append(unit);
        }

        return sb.ToString();
    }

    private string EvaluateCalcStr(BuiltinCalcKind kind) =>
        kind switch
        {
            BuiltinCalcKind.File => CurrentFileProvider?.Invoke() ?? string.Empty,
            BuiltinCalcKind.Function => CurrentFunctionProvider?.Invoke() ?? string.Empty,
            BuiltinCalcKind.EmueraVersion => "Hypera 1.0",
            BuiltinCalcKind.WindowTitle => WindowTitle,
            BuiltinCalcKind.MoneyLabel => _replaceConfig.MoneyLabel,
            BuiltinCalcKind.DrawLineStr => GetCachedDrawLineString(),
            BuiltinCalcKind.LastLoadText => LastLoadText,
            BuiltinCalcKind.GameBaseAuthor => _gameBase.Author,
            BuiltinCalcKind.GameBaseInfo => _gameBase.Info,
            BuiltinCalcKind.GameBaseYear => _gameBase.Year,
            BuiltinCalcKind.GameBaseTitle => _gameBase.Title,
            BuiltinCalcKind.GameBaseUrl => _gameBase.Url,
            BuiltinCalcKind.GameBaseVersionName => _gameBase.VersionName,
            _ => string.Empty,
        };

    private static BuiltinCalcKind ResolveCalcKind(string name) =>
        name.ToUpperInvariant() switch
        {
            "RAND" => BuiltinCalcKind.Rand,
            "CHARANUM" => BuiltinCalcKind.CharaNum,
            "LINECOUNT" => BuiltinCalcKind.LineCount,
            "ISTIMEOUT" => BuiltinCalcKind.IsTimeout,
            "__INT_MAX__" => BuiltinCalcKind.IntMax,
            "__INT_MIN__" => BuiltinCalcKind.IntMin,
            "__LINE__" => BuiltinCalcKind.Line,
            "__FILE__" => BuiltinCalcKind.File,
            "__FUNCTION__" => BuiltinCalcKind.Function,
            "EMUERA_VERSION" => BuiltinCalcKind.EmueraVersion,
            "WINDOW_TITLE" => BuiltinCalcKind.WindowTitle,
            "MONEYLABEL" => BuiltinCalcKind.MoneyLabel,
            "DRAWLINESTR" => BuiltinCalcKind.DrawLineStr,
            "LASTLOAD_NO" => BuiltinCalcKind.LastLoadNo,
            "LASTLOAD_VERSION" => BuiltinCalcKind.LastLoadVersion,
            "LASTLOAD_TEXT" => BuiltinCalcKind.LastLoadText,
            "GAMEBASE_AUTHER" or "GAMEBASE_AUTHOR" => BuiltinCalcKind.GameBaseAuthor,
            "GAMEBASE_INFO" => BuiltinCalcKind.GameBaseInfo,
            "GAMEBASE_YEAR" => BuiltinCalcKind.GameBaseYear,
            "GAMEBASE_TITLE" => BuiltinCalcKind.GameBaseTitle,
            "GAMEBASE_URL" => BuiltinCalcKind.GameBaseUrl,
            "GAMEBASE_VERSIONNAME" => BuiltinCalcKind.GameBaseVersionName,
            "GAMEBASE_GAMECODE" => BuiltinCalcKind.GameBaseGameCode,
            "GAMEBASE_VERSION" => BuiltinCalcKind.GameBaseVersion,
            "GAMEBASE_ALLOWVERSION" => BuiltinCalcKind.GameBaseAllowVersion,
            "GAMEBASE_DEFAULTCHARA" => BuiltinCalcKind.GameBaseDefaultChara,
            "GAMEBASE_NOITEM" => BuiltinCalcKind.GameBaseNoItem,
            _ => BuiltinCalcKind.None,
        };

    private void CacheHotSlotId(string name, int slotId)
    {
        switch (name.ToUpperInvariant())
        {
            case "RESULT": ResultSlotId = slotId; break;
            case "RESULTS": ResultsSlotId = slotId; break;
            case "COUNT": CountSlotId = slotId; break;
            case "TARGET": TargetSlotId = slotId; break;
            case "MASTER": MasterSlotId = slotId; break;
            case "ASSI": AssiSlotId = slotId; break;
            case "PLAYER": PlayerSlotId = slotId; break;
            case "ASSIPLAY": AssiPlaySlotId = slotId; break;
            case "SELECTCOM": SelectComSlotId = slotId; break;
            case "NEXTCOM": NextComSlotId = slotId; break;
            case "PREVCOM": PrevComSlotId = slotId; break;
            case "BOUGHT": BoughtSlotId = slotId; break;
            case "MONEY": MoneySlotId = slotId; break;
            case "DAY": DaySlotId = slotId; break;
            case "TIME": TimeSlotId = slotId; break;
            case "FLAG": FlagSlotId = slotId; break;
            case "TFLAG": TFlagSlotId = slotId; break;
            case "ITEM": ItemSlotId = slotId; break;
            case "ITEMSALES": ItemSalesSlotId = slotId; break;
            case "ITEMPRICE": ItemPriceSlotId = slotId; break;
            case "NOITEM": NoItemSlotId = slotId; break;
            case "UP": UpSlotId = slotId; break;
            case "DOWN": DownSlotId = slotId; break;
            case "LOSEBASE": LoseBaseSlotId = slotId; break;
            case "PALAMLV": PalamLvSlotId = slotId; break;
            case "EXPLV": ExpLvSlotId = slotId; break;
            case "PBAND": PbandSlotId = slotId; break;
            case "EJAC": EjacSlotId = slotId; break;
            case "RANDDATA": RandDataSlotId = slotId; break;
            case "GLOBAL": GlobalSlotId = slotId; break;
            case "GLOBALS": GlobalsSlotId = slotId; break;
            case "STR": StrSlotId = slotId; break;
            case "SAVESTR": SaveStrSlotId = slotId; break;
            case "TSTR": TStrSlotId = slotId; break;
            case "SAVEDATA_TEXT": SaveDataTextSlotId = slotId; break;
            case "TRAINNAME": TrainNameSlotId = slotId; break;
            case "ITEMNAME": ItemNameSlotId = slotId; break;
            case "ABLNAME": AblNameSlotId = slotId; break;
            case "TALENTNAME": TalentNameSlotId = slotId; break;
            case "MARKNAME": MarkNameSlotId = slotId; break;
            case "EXPNAME": ExpNameSlotId = slotId; break;
            case "PALAMNAME": PalamNameSlotId = slotId; break;
        }
    }

    private static void ThrowReadOnly(string name) =>
        throw new InvalidOperationException($"Cannot modify constant/read-only variable '{name}'.");
}
