using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

/// <summary>
/// Runtime dynamic expression, <c>StrForm</c>, <c>GETVAR</c>/<c>SETVAR</c>, and <c>@debug</c> console compiler/evaluator
/// bound against an active <see cref="BytecodeModule"/>, <see cref="FunctionDescriptor"/>, and <see cref="CallFrame"/>.
/// Implements <see cref="IDynamicEvaluator"/> so <see cref="EmueraEngine"/> can route all <c>Dynamic*</c> opcodes through
/// the full static compiler lexer/parser and built-in method catalog.
/// </summary>
public sealed partial class RuntimeDynamicCompiler : IDynamicEvaluator
{
    private readonly BytecodeModule _module;
    private readonly CompilerOptions _options;
    private readonly SymbolTable _symbols;
    private readonly ErbLexer _lexer;
    private readonly ExpressionParser _exprParser;
    private readonly Dictionary<int, UserFunctionSymbol> _funcSymbolsById = [];
    private readonly Dictionary<DynamicVarCacheKey, CachedDynamicVarAccess> _dynamicVarCache = new(256);
    private const int MaxDynamicVarCacheEntries = 8192;

    private readonly record struct DynamicVarCacheKey(int FunctionId, string Expression);

    private enum DynamicVarFastKind : byte
    {
        GeneralAst = 0,
        GlobalScalarInt,
        GlobalScalarStr,
        Global1DConstInt,
        Global1DConstStr,
        Global1DLocalIntSub,
        Global1DLocalStrSub,
        Global1DStaticIntSub,
        Global1DStaticStrSub,
    }

    private sealed class CachedDynamicVarAccess
    {
        public required VariableAccessExpr Ast { get; init; }
        public required DynamicVarFastKind FastKind { get; init; }
        public required VariableValueKind ValueKind { get; init; }
        public required bool IsReadOnly { get; init; }
        public int SlotId { get; init; }
        public long ConstIndex0 { get; init; }
        public int SubscriptSlotIndex { get; init; }
    }

    public RuntimeDynamicCompiler(BytecodeModule module, SymbolTable? symbols = null, CompilerExternalContext? externalContext = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        _module = module;
        _options = module.CompilerOptions;
        _symbols = symbols ?? CreateSharedSymbolTable(module, externalContext);
        _lexer = new ErbLexer(_options, isDebugMode: true, _symbols.TryGetMacroTokens);
        _exprParser = new ExpressionParser(_symbols) { AllowDeferredMissingFunctions = true };

        if (symbols is not null && symbols.LazyFunctionHydrator is null)
        {
            foreach (UserFunctionSymbol fn in symbols.AllFunctions)
            {
                _funcSymbolsById[fn.FunctionId] = fn;
            }
        }
    }

    /// <summary>
    /// Builds a lightweight, shareable <see cref="SymbolTable"/> containing global variables and an
    /// on-demand function hydrator backed by <paramref name="module"/> (avoiding eager allocation of 100k+ function symbols).
    /// </summary>
    public static SymbolTable CreateSharedSymbolTable(BytecodeModule module, CompilerExternalContext? externalContext = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        return RebuildSymbolTableFromModule(module, externalContext);
    }

    public BytecodeModule Module => _module;
    public SymbolTable Symbols => _symbols;

    /// <summary>
    /// Attaches this <see cref="RuntimeDynamicCompiler"/> to <paramref name="engine"/> as its active <see cref="IDynamicEvaluator"/>.
    /// </summary>
    public RuntimeDynamicCompiler AttachTo(EmueraEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.DynamicEvaluator = this;
        return this;
    }

    // =========================================================================
    // IDynamicEvaluator Implementation
    // =========================================================================

    public long EvaluateIntExpression(EmueraEngine engine, CallFrame? activeFrame, string expression)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(expression))
        {
            return 0L;
        }

        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        var diagnostics = new DiagnosticBag();
        var span = new SourceSpan(0, 1, 1, 1, expression.Length);
        ImmutableArray<ErbToken> tokens = _lexer.Tokenize(expression, 0, "<dynamic>", 1, 1, diagnostics, LexModeFlags.None);
        var stream = new TokenStream(tokens, span);

        if (stream.IsAtEnd)
        {
            diagnostics.ThrowIfErrors();
            return 0L;
        }

        ExprNode first = _exprParser.ParseExpression(stream, fnSym, "<dynamic>", diagnostics, stopAtComma: true);
        if (first.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
        {
            first = ExpressionParser.TruncateToInt(first);
        }

        if (first.ValueKind != VariableValueKind.Int)
        {
            diagnostics.ReportError("ERA1900", "Expected an integer expression.", first.Span, "<dynamic>");
        }

        List<ExprNode>? extraResults = null;
        while (stream.Match(ErbTokenKind.Comma) && !stream.IsAtEnd)
        {
            extraResults ??= [];
            ExprNode next = _exprParser.ParseExpression(stream, fnSym, "<dynamic>", diagnostics, stopAtComma: true);
            if (next.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
            {
                next = ExpressionParser.TruncateToInt(next);
            }

            if (next.ValueKind != VariableValueKind.Int)
            {
                diagnostics.ReportError("ERA1900", "Expected an integer expression.", next.Span, "<dynamic>");
            }

            extraResults.Add(next);
        }

        if (!stream.IsAtEnd)
        {
            string tok = stream.Current.Text ?? stream.Current.Kind.ToString();
            diagnostics.ReportError("ERA1901", $"Unexpected token '{tok}' in dynamic integer expression.", stream.Current.Span, "<dynamic>", null, [tok]);
        }

        diagnostics.ThrowIfErrors();

        long firstVal = EvalIntNode(first, engine, activeFrame);
        if (extraResults is not null && engine.Variables is IVariableStore vars && vars.TryResolveSlot("RESULT", out int resSlot))
        {
            for (int i = 0; i < extraResults.Count; i++)
            {
                long v = EvalIntNode(extraResults[i], engine, activeFrame);
                vars.SetInt(resSlot, v, [i + 1]);
            }
        }

        return firstVal;
    }

    public string EvaluateStrExpression(EmueraEngine engine, CallFrame? activeFrame, string expression)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(expression))
        {
            return string.Empty;
        }

        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        var diagnostics = new DiagnosticBag();
        var span = new SourceSpan(0, 1, 1, 1, expression.Length);
        ImmutableArray<ErbToken> tokens = _lexer.Tokenize(expression, 0, "<dynamic>", 1, 1, diagnostics, LexModeFlags.None);
        var stream = new TokenStream(tokens, span);

        if (stream.IsAtEnd)
        {
            diagnostics.ThrowIfErrors();
            return string.Empty;
        }

        ExprNode node = _exprParser.ParseStrExpression(stream, fnSym, "<dynamic>", diagnostics);
        if (!stream.IsAtEnd)
        {
            string tok = stream.Current.Text ?? stream.Current.Kind.ToString();
            diagnostics.ReportError("ERA1902", $"Unexpected token '{tok}' in dynamic string expression.", stream.Current.Span, "<dynamic>", null, [tok]);
        }

        diagnostics.ThrowIfErrors();
        return EvalStrNode(node, engine, activeFrame);
    }

    public string EvaluateStrForm(EmueraEngine engine, CallFrame? activeFrame, string formTemplate) =>
        EvaluateStrFormCore(engine, activeFrame, formTemplate, trimOuterSpaces: false);

    private string EvaluateStrFormCore(EmueraEngine engine, CallFrame? activeFrame, string formTemplate, bool trimOuterSpaces)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrEmpty(formTemplate))
        {
            return string.Empty;
        }

        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        var diagnostics = new DiagnosticBag();
        var wholeSpan = new SourceSpan(0, 1, 1, 1, formTemplate.Length);
        int pos = 0;
        ImmutableArray<RawFormPart> parts = _lexer.ScanFormattedString(
            formTemplate,
            ref pos,
            FormTerminator.EndOfLine,
            trimOuterSpaces: trimOuterSpaces,
            fileId: 0,
            filePath: "<dynamic>",
            lineNo: 1,
            baseColumn: 1,
            diagnostics);

        StrFormExpr form = _exprParser.StrFormParser.CompileParts(parts, wholeSpan, fnSym, "<dynamic>", diagnostics);
        diagnostics.ThrowIfErrors();
        return EvalStrFormNode(form, engine, activeFrame);
    }
}
