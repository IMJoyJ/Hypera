using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;
using Hypera.VirtualFs;

namespace Hypera.Compiler;

/// <summary>
/// Full result of compiling an ERH/ERB project, including the immutable <see cref="BytecodeModule"/>,
/// resolved <see cref="SymbolTable"/>, and any warnings/errors collected during compilation.
/// </summary>
public sealed record CompilationResult(
    BytecodeModule Module,
    SymbolTable Symbols,
    ImmutableArray<Diagnostic> Diagnostics)
{
    /// <summary>
    /// Seeds compile-time <c>#DIM</c>/<c>#DIMS</c> default initializers into <paramref name="store"/>.
    /// </summary>
    public void ApplyStaticInitializers(VariableStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        foreach (ResolvedVariable rv in Symbols.StaticVariables)
        {
            if (rv.IsCharaData || rv.SlotId < 0)
            {
                continue;
            }

            if (rv.ValueKind is VariableValueKind.Int or VariableValueKind.Real && !rv.DefaultIntValues.IsEmpty)
            {
                VariableSlotStorage slot = store.GetSlotOrThrow(rv.SlotId);
                slot.ApplyInitialIntValues([.. rv.DefaultIntValues]);
            }
            else if (rv.ValueKind == VariableValueKind.Str && !rv.DefaultStrValues.IsEmpty)
            {
                VariableSlotStorage slot = store.GetSlotOrThrow(rv.SlotId);
                slot.ApplyInitialStrValues([.. rv.DefaultStrValues]);
            }
        }
    }
}

/// <summary>
/// Complete multi-pass ERH/ERB static compiler frontend, variable slot binder, and flat 16-byte register bytecode emitter.
/// Compiles all 304 Emuera / EM+EE / Emuera.NET instructions into an AOT/JIT-ready <see cref="BytecodeModule"/>.
/// </summary>
public sealed partial class ErbProjectCompiler
{
    private readonly CompilerOptions _options;
    private readonly CompilerExternalContext? _externalOverride;
    private readonly ConfigLoadResult? _configOverride;
    private readonly GameData? _gameDataOverride;

    public ErbProjectCompiler(
        CompilerOptions? options = null,
        CompilerExternalContext? external = null,
        ConfigLoadResult? config = null,
        GameData? gameData = null)
    {
        _options = options ?? CompilerOptions.Default;
        _externalOverride = external;
        _configOverride = config;
        _gameDataOverride = gameData;
    }

    /// <summary>
    /// Compiles an entire Emuera game directory or VFS into a <see cref="BytecodeModule"/>.
    /// Throws <see cref="EmueraCompileException"/> if any syntax, binding, or type errors exist.
    /// </summary>
    public static BytecodeModule Compile(
        IVirtualFileSystem vfs,
        CompilerOptions? options = null,
        CompilerExternalContext? external = null)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ConfigLoadResult? loadedConfig = options is null ? ConfigLoader.Default.Load(vfs) : null;
        CompilerOptions resolvedOptions = options ?? loadedConfig!.CompilerOptions;
        GameData? loadedGameData = external is null ? CsvGameDataLoader.Default.Load(vfs, resolvedOptions) : null;
        CompilerExternalContext resolvedExternal = external
            ?? CompilerExternalContext.FromGameData(loadedGameData!, resolvedOptions.IgnoreCase);

        var compiler = new ErbProjectCompiler(resolvedOptions, resolvedExternal, loadedConfig, loadedGameData);
        return compiler.CompileProject(vfs, throwOnError: true).Module;
    }

    /// <summary>
    /// Runs the 4-pass static compilation pipeline on <paramref name="vfs"/>.
    /// </summary>
    public CompilationResult CompileProject(IVirtualFileSystem vfs, bool throwOnError = true)
    {
        ArgumentNullException.ThrowIfNull(vfs);

        var diagnostics = new DiagnosticBag();
        GameData? loadedGameData = _gameDataOverride;
        CompilerExternalContext external;
        if (_externalOverride is not null)
        {
            external = _externalOverride;
        }
        else
        {
            loadedGameData ??= CsvGameDataLoader.Default.Load(vfs, _options);
            external = CompilerExternalContext.FromGameData(loadedGameData, _options.IgnoreCase);
        }

        ConfigLoadResult config = _configOverride ?? ConfigLoader.Default.Load(vfs);
        GameBaseData gameBase = loadedGameData?.GameBase
            ?? (vfs.FileExists("csv/GameBase.csv")
                ? CsvGameDataLoader.ParseGameBase(vfs.ReadAllText("csv/GameBase.csv"))
                : GameBaseData.Default);

        var symbols = new SymbolTable(_options, external);
        var preprocessor = new ErbPreprocessor(_options, external.IsDebugMode, external.RenameDictionary);
        var lexer = new ErbLexer(_options, external.IsDebugMode, symbols.TryGetMacroTokens);
        var exprParser = new ExpressionParser(symbols);
        var constantFolder = new CompileTimeConstantFolder(
            symbols,
            config,
            gameBase,
            lexer,
            exprParser,
            lazyGameDataProvider: loadedGameData is null ? () => CsvGameDataLoader.Default.Load(vfs, _options) : null,
            preloadedGameData: loadedGameData);
        var erhCompiler = new ErhCompiler(symbols, lexer, exprParser, constantFolder);
        var moduleBuilder = new ModuleEmitBuilder(symbols);

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---------------------------------------------------------------------
        // Phase 1: Discover & Compile .ERH Headers
        // ---------------------------------------------------------------------
        List<string> erhPaths = DiscoverErhFiles(vfs, preprocessor, seenFiles);
        var erhPreprocessed = new List<ImmutableArray<PreprocessedLine>>(erhPaths.Count);
        foreach (string erhPath in erhPaths)
        {
            int fileId = moduleBuilder.SourceMap.GetOrAddFile(erhPath);
            string text = vfs.ReadAllText(erhPath);
            ImmutableArray<PreprocessedLine> lines = preprocessor.PreprocessFile(
                fileId,
                erhPath,
                text,
                diagnostics,
                symbols.IsMacroDefined,
                isErhFile: true);
            erhPreprocessed.Add(lines);
        }

        foreach (ImmutableArray<PreprocessedLine> lines in erhPreprocessed)
        {
            erhCompiler.ProcessHeaderLines(lines, diagnostics);
        }

        erhCompiler.FinalizeGlobalDimDeclarations(diagnostics);
        if (_options.CompatiErrorLine && diagnostics.HasErrors)
        {
            diagnostics.DowngradeErrorsFrom(0);
        }

        // ---------------------------------------------------------------------
        // Phase 2: Discover .ERB Files & Scan Function Headers, Directives, Labels
        // ---------------------------------------------------------------------
        List<string> erbPaths = DiscoverErbFiles(vfs, preprocessor, seenFiles);
        var parsedUnits = new List<ParsedFunctionUnit>();

        foreach (string erbPath in erbPaths)
        {
            int fileId = moduleBuilder.SourceMap.GetOrAddFile(erbPath);
            string text = vfs.ReadAllText(erbPath);
            int preDiagCount = diagnostics.Count;
            int preErrCount = diagnostics.ErrorCount;
            ImmutableArray<PreprocessedLine> lines = preprocessor.PreprocessFile(
                fileId,
                erbPath,
                text,
                diagnostics,
                symbols.IsMacroDefined,
                isErhFile: false);
            if (_options.CompatiErrorLine && diagnostics.ErrorCount > preErrCount)
            {
                diagnostics.DowngradeErrorsFrom(preDiagCount);
            }

            ScanErbFileFunctions(erbPath, lines, symbols, lexer, exprParser, erhCompiler, constantFolder, diagnostics, external.IsDebugMode, parsedUnits);
        }

        erhCompiler.FinalizeGlobalDimDeclarations(diagnostics);
        if (_options.CompatiErrorLine && diagnostics.HasErrors)
        {
            diagnostics.DowngradeErrorsFrom(0);
        }

        // ---------------------------------------------------------------------
        // Phase 3: Bind Function-Static Slots & Parse @Function Parameter Lists
        // ---------------------------------------------------------------------
        symbols.BindFunctionStaticVariables();

        foreach (ParsedFunctionUnit unit in parsedUnits)
        {
            int paramDiagCount = diagnostics.Count;
            int paramErrCount = diagnostics.ErrorCount;
            ParseFunctionParameters(unit, symbols, lexer, exprParser, constantFolder, diagnostics);
            if (_options.CompatiErrorLine && diagnostics.ErrorCount > paramErrCount)
            {
                string? firstErr = diagnostics.DowngradeErrorsFrom(paramDiagCount);
                if (!string.IsNullOrEmpty(firstErr))
                {
                    unit.EntryErrorTrapMessage ??= firstErr;
                }
            }
        }

        // ---------------------------------------------------------------------
        // Phase 4: Reachability Analysis & Flat Register Bytecode Emission
        // ---------------------------------------------------------------------
        HashSet<UserFunctionSymbol>? reachableSet = ComputeReachableFunctions(parsedUnits, symbols);

        var descriptorsById = new FunctionDescriptor[symbols.AllFunctions.Count];
        var missingFuncWarnedFiles = _options.FunctionNotFoundWarning == DisplayWarningFlag.ONCE
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : null;
        var deferredMissingFuncWarnings = _options.FunctionNotFoundWarning == DisplayWarningFlag.LATER
            ? new List<Diagnostic>()
            : null;

        foreach (ParsedFunctionUnit unit in parsedUnits)
        {
            UserFunctionSymbol fn = unit.Symbol;
            bool skipBody = reachableSet is not null && !reachableSet.Contains(fn);
            descriptorsById[fn.FunctionId] = CompileFunctionUnit(
                unit,
                skipBody,
                external.IsDebugMode,
                moduleBuilder,
                symbols,
                lexer,
                exprParser,
                diagnostics,
                missingFuncWarnedFiles,
                deferredMissingFuncWarnings);
        }

        if (deferredMissingFuncWarnings is not null)
        {
            foreach (Diagnostic w in deferredMissingFuncWarnings)
            {
                diagnostics.Add(w);
            }
        }

        if (_options.CompatiErrorLine && diagnostics.HasErrors)
        {
            diagnostics.DowngradeErrorsFrom(0);
        }

        if (throwOnError)
        {
            diagnostics.ThrowIfErrors();
        }

        ImmutableArray<Instruction> instructions = moduleBuilder.ToInstructionArray();
        ImmutableArray<long> intConsts = moduleBuilder.ToIntConstantArray();
        ImmutableArray<string> strConsts = moduleBuilder.ToStringConstantArray();
        ImmutableArray<FunctionDescriptor> functions = [.. descriptorsById];
        ImmutableArray<EventFunctionGroup> eventGroups = symbols.BuildEventGroups();
        ImmutableArray<VariableSlotDescriptor> staticVars = [.. symbols.StaticVariables.Select(static v => v.ToDescriptor())];
        ImmutableArray<string> definedMacros = [.. symbols.Macros.Keys];

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(
                (uint)instructions.Length,
                (uint)functions.Length,
                (uint)intConsts.Length,
                (uint)strConsts.Length,
                (uint)staticVars.Length),
            CompilerOptions = _options,
            ReplaceConfig = external.ReplaceConfig,
            Instructions = instructions,
            IntConstants = intConsts,
            StringConstants = strConsts,
            Functions = functions,
            EventGroups = eventGroups,
            StaticVariables = staticVars,
            DefinedMacros = definedMacros,
            SourceMap = moduleBuilder.SourceMap.Build(),
        };

        return new CompilationResult(module, symbols, diagnostics.ToImmutableArray());
    }

    private sealed class ParsedFunctionUnit(
        UserFunctionSymbol symbol,
        PreprocessedLine headerLine,
        string rawArgsTail)
    {
        public UserFunctionSymbol Symbol { get; } = symbol;
        public PreprocessedLine HeaderLine { get; } = headerLine;
        public string RawArgsTail { get; } = rawArgsTail;
        public List<PreprocessedLine> BodyLines { get; } = [];
        public string? EntryErrorTrapMessage { get; set; }
    }
}
