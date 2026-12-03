using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Compiles <c>.ERH</c> header files (<c>#DEFINE</c>, <c>#DIM</c>, <c>#DIMS</c>, <c>#FUNCTION</c>, <c>#FUNCTIONS</c>)
/// and function-scoped <c>#DIM</c>/<c>#DIMS</c> declarations into <see cref="SymbolTable"/>,
/// supporting multi-pass constant dimension sizing and initializers.
/// </summary>
public sealed partial class ErhCompiler
{
    public const int MaxTotalVariableElements = 1_000_000;

    private readonly SymbolTable _symbols;
    private readonly ErbLexer _lexer;
    private readonly ExpressionParser _expressionParser;
    private readonly CompileTimeConstantFolder _constantFolder;

    private readonly List<PendingDimDeclaration> _pendingGlobalDims = [];

    public ErhCompiler(
        SymbolTable symbols,
        ErbLexer lexer,
        ExpressionParser expressionParser,
        CompileTimeConstantFolder? constantFolder = null)
    {
        _symbols = symbols;
        _lexer = lexer;
        _expressionParser = expressionParser;
        _constantFolder = constantFolder ?? new CompileTimeConstantFolder(symbols, lexer: lexer, expressionParser: expressionParser);
    }

    public void ProcessHeaderLines(ImmutableArray<PreprocessedLine> lines, DiagnosticBag diagnostics)
    {
        StringComparison cmp = (_symbols.Options.IgnoreCase && !_symbols.Options.CompatiFunctionNoIgnoreCase)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (PreprocessedLine line in lines)
        {
            int pos = 0;
            _lexer.SkipWhitespaceAndSpecialPrefixes(line.Text, ref pos);
            if (pos >= line.Text.Length)
            {
                continue;
            }

            if (line.Text[pos] != '#')
            {
                diagnostics.ReportError(
                    "ERA1501",
                    "Every active line in an .ERH header file must begin with '#'.",
                    line.CreateSpan(pos, 1),
                    line.FilePath,
                    line.RawLineText,
                    [],
                    "diag.erh.ERA1501");
                continue;
            }

            pos++; // skip '#'
            string directive = ErbLexer.ReadIdentifierSlice(line.Text, ref pos);
            if (string.IsNullOrEmpty(directive))
            {
                diagnostics.ReportError(
                    "ERA1502",
                    "Missing directive name after '#' in .ERH file.",
                    line.CreateSpan(pos - 1, 1),
                    line.FilePath,
                    line.RawLineText,
                    [],
                    "diag.erh.ERA1502");
                continue;
            }

            _lexer.SkipWhitespaceAndSpecialPrefixes(line.Text, ref pos);

            if (directive.Equals("DEFINE", cmp))
            {
                ParseSharpDefine(line, pos, diagnostics);
            }
            else if (directive.Equals("DIM", cmp)
                || directive.Equals("DIMS", cmp)
                || (_symbols.Options.SkiaRealNumericProfile && directive.Equals("DIMF", cmp)))
            {
                VariableValueKind dimKind = directive.Equals("DIMS", cmp)
                    ? VariableValueKind.Str
                    : directive.Equals("DIMF", cmp)
                        ? VariableValueKind.Real
                        : VariableValueKind.Int;
                ImmutableArray<ErbToken> rawTokens = _lexer.TokenizeSlice(
                    line.Text,
                    ref pos,
                    line.FileId,
                    line.FilePath,
                    line.LineNo,
                    line.StartColumn,
                    diagnostics,
                    LexModeFlags.AllowAssignment | LexModeFlags.DisableMacroExpansion,
                    stopChar: '\0');
                _pendingGlobalDims.Add(new PendingDimDeclaration(dimKind, rawTokens, line));
            }
            else if (directive.Equals("FUNCTION", cmp)
                || directive.Equals("FUNCTIONS", cmp)
                || (_symbols.Options.SkiaRealNumericProfile && directive.Equals("FUNCTIONF", cmp)))
            {
                VariableValueKind retKind = directive.Equals("FUNCTIONS", cmp)
                    ? VariableValueKind.Str
                    : directive.Equals("FUNCTIONF", cmp)
                        ? VariableValueKind.Real
                        : VariableValueKind.Int;
                ParseSharpFunctionRef(line, pos, retKind, diagnostics);
            }
            else
            {
                diagnostics.ReportError(
                    "ERA1503",
                    $"Unrecognized .ERH header directive '#{directive}'.",
                    line.CreateSpan(0, directive.Length + 1),
                    line.FilePath,
                    line.RawLineText,
                    [directive],
                    "diag.erh.ERA1503");
            }
        }
    }

    /// <summary>
    /// Resolves all queued global <c>#DIM</c>/<c>#DIMS</c> declarations in multi-pass order
    /// so forward references between <c>#DIM CONST</c> constants succeed cleanly.
    /// </summary>
    public void FinalizeGlobalDimDeclarations(DiagnosticBag diagnostics)
    {
        if (_pendingGlobalDims.Count == 0)
        {
            return;
        }

        var remaining = new Queue<PendingDimDeclaration>(_pendingGlobalDims);
        _pendingGlobalDims.Clear();

        while (remaining.Count > 0)
        {
            int passCount = remaining.Count;
            bool madeProgress = false;

            for (int i = 0; i < passCount; i++)
            {
                PendingDimDeclaration item = remaining.Dequeue();
                var probeDiag = new DiagnosticBag();
                ImmutableArray<ErbToken> expanded = ExpandTokensNow(item.UnexpandedTokens, item.Line, probeDiag);

                if (probeDiag.HasErrors)
                {
                    foreach (Diagnostic d in probeDiag.ToImmutableArray()) diagnostics.Add(d);
                    continue;
                }

                ResolvedVariable? resolved = TryParseDimTokens(
                    expanded,
                    item.ValueKind,
                    isPrivate: false,
                    ownerFunction: null,
                    item.Line,
                    probeDiag);

                if (resolved is not null && !probeDiag.HasErrors)
                {
                    _symbols.TryAddGlobalUserVariable(resolved, item.Line.CreateSpan(0, item.Line.Text.Length), item.Line.FilePath, diagnostics);
                    madeProgress = true;
                }
                else if (IsUnresolvedIdentifierError(probeDiag))
                {
                    // Defer for a later pass in case a later #DIM CONST defines the referenced constant!
                    remaining.Enqueue(item);
                }
                else
                {
                    foreach (Diagnostic d in probeDiag.ToImmutableArray()) diagnostics.Add(d);
                    if (resolved is not null)
                    {
                        _symbols.TryAddGlobalUserVariable(resolved, item.Line.CreateSpan(0, item.Line.Text.Length), item.Line.FilePath, diagnostics);
                    }

                    madeProgress = true;
                }
            }

            if (!madeProgress)
            {
                // Remaining declarations reference genuinely undefined identifiers or form a cycle; emit all diagnostics
                // and still register placeholder symbols when a typed declaration could be parsed to suppress cascades.
                while (remaining.Count > 0)
                {
                    PendingDimDeclaration stuck = remaining.Dequeue();
                    ImmutableArray<ErbToken> expanded = ExpandTokensNow(stuck.UnexpandedTokens, stuck.Line, diagnostics);
                    ResolvedVariable? fallback = TryParseDimTokens(expanded, stuck.ValueKind, isPrivate: false, ownerFunction: null, stuck.Line, diagnostics);
                    if (fallback is not null)
                    {
                        _symbols.TryAddGlobalUserVariable(fallback, stuck.Line.CreateSpan(0, stuck.Line.Text.Length), stuck.Line.FilePath, diagnostics);
                    }
                }

                break;
            }
        }
    }

    public ResolvedVariable? ParsePrivateDimDeclaration(
        PreprocessedLine line,
        int afterDirectivePos,
        bool isString,
        UserFunctionSymbol ownerFunction,
        DiagnosticBag diagnostics) =>
        ParsePrivateDimDeclaration(
            line,
            afterDirectivePos,
            isString ? VariableValueKind.Str : VariableValueKind.Int,
            ownerFunction,
            diagnostics);

    public ResolvedVariable? ParsePrivateDimDeclaration(
        PreprocessedLine line,
        int afterDirectivePos,
        VariableValueKind valueKind,
        UserFunctionSymbol ownerFunction,
        DiagnosticBag diagnostics)
    {
        int pos = afterDirectivePos;
        ImmutableArray<ErbToken> tokens = _lexer.TokenizeSlice(
            line.Text,
            ref pos,
            line.FileId,
            line.FilePath,
            line.LineNo,
            line.StartColumn,
            diagnostics,
            LexModeFlags.AllowAssignment,
            stopChar: '\0');

        ResolvedVariable? resolved = TryParseDimTokens(tokens, valueKind, isPrivate: true, ownerFunction, line, diagnostics);
        if (resolved is null)
        {
            return null;
        }

        if (_symbols.IsReservedKeyword(resolved.Name)
            || _symbols.IsFunctionLocalBuiltinName(resolved.Name)
            || ownerFunction.PrivateVariables.ContainsKey(resolved.Name))
        {
            diagnostics.ReportError(
                "ERA1504",
                $"Private variable '{resolved.Name}' in '@{ownerFunction.Name}' is duplicate or conflicts with a reserved/local name.",
                line.CreateSpan(0, line.Text.Length),
                line.FilePath,
                line.RawLineText,
                [resolved.Name, ownerFunction.Name],
                "diag.erh.ERA1504");
            return null;
        }

        ownerFunction.PrivateVariables[resolved.Name] = resolved;
        return resolved;
    }

    private void ParseSharpDefine(PreprocessedLine line, int pos, DiagnosticBag diagnostics)
    {
        int idStart = pos;
        string macroName = ErbLexer.ReadIdentifierSlice(line.Text, ref pos);
        if (string.IsNullOrEmpty(macroName))
        {
            diagnostics.ReportError(
                "ERA1505",
                "Missing identifier name after '#DEFINE'.",
                line.CreateSpan(idStart, 1),
                line.FilePath,
                line.RawLineText,
                [],
                "diag.erh.ERA1505");
            return;
        }

        SourceSpan macroSpan = line.CreateSpan(idStart, pos - idStart);

        // Upstream rule (ErhLoader.cs line 184 & 258): parameterized #DEFINE FOO(x) (no space before '(') is forbidden!
        if (pos < line.Text.Length && line.Text[pos] == '(')
        {
            diagnostics.ReportError(
                "ERA1506",
                $"Function-like parameterized #DEFINE macro '{macroName}(...)' is not supported; declare a #FUNCTION / #FUNCTIONS method instead.",
                macroSpan,
                line.FilePath,
                line.RawLineText,
                [macroName],
                "diag.erh.ERA1506");
            return;
        }

        _lexer.SkipWhitespaceAndSpecialPrefixes(line.Text, ref pos);
        if (pos >= line.Text.Length)
        {
            // Empty macro (allowed in Emuera 1808a3+, e.g. #DEFINE ENABLE_FEATURE for [IF ENABLE_FEATURE])
            _symbols.TryAddMacro(new DefineMacroSymbol(macroName, [], macroSpan), line.FilePath, diagnostics);
            return;
        }

        // Tokenize macro body WITHOUT expanding nested macros yet (expansion happens recursively with guard at use site!)
        ImmutableArray<ErbToken> bodyTokens = _lexer.TokenizeSlice(
            line.Text,
            ref pos,
            line.FileId,
            line.FilePath,
            line.LineNo,
            line.StartColumn,
            diagnostics,
            LexModeFlags.AllowAssignment | LexModeFlags.DisableMacroExpansion,
            stopChar: '\0');

        _symbols.TryAddMacro(new DefineMacroSymbol(macroName, bodyTokens, macroSpan), line.FilePath, diagnostics);
    }

    private void ParseSharpFunctionRef(PreprocessedLine line, int pos, VariableValueKind returnKind, DiagnosticBag diagnostics)
    {
        int idStart = pos;
        string name = ErbLexer.ReadIdentifierSlice(line.Text, ref pos);
        if (string.IsNullOrEmpty(name))
        {
            string kind = returnKind switch
            {
                VariableValueKind.Str => "FUNCTIONS",
                VariableValueKind.Real => "FUNCTIONF",
                _ => "FUNCTION",
            };
            diagnostics.ReportError(
                "ERA1507",
                $"Missing identifier after '#{kind}' in .ERH file.",
                line.CreateSpan(idStart, 1),
                line.FilePath,
                line.RawLineText,
                [kind],
                "diag.erh.ERA1507");
            return;
        }

        var span = line.CreateSpan(idStart, pos - idStart);
        _symbols.TryAddFunctionReference(
            new FunctionReferenceSymbol(name, returnKind, span),
            line.FilePath,
            diagnostics);
    }

    private ImmutableArray<ErbToken> ExpandTokensNow(
        ImmutableArray<ErbToken> unexpanded,
        PreprocessedLine line,
        DiagnosticBag diagnostics)
    {
        var list = new List<ErbToken>(unexpanded);
        int expansions = 0;
        int i = 0;
        while (i < list.Count)
        {
            ErbToken tok = list[i];
            if (tok.Kind != ErbTokenKind.Identifier || string.IsNullOrEmpty(tok.Text))
            {
                i++;
                continue;
            }

            ImmutableArray<ErbToken>? rep = _symbols.TryGetMacroTokens(tok.Text);
            if (rep is null)
            {
                i++;
                continue;
            }

            if (++expansions > ErbLexer.MaxMacroExpansions)
            {
                diagnostics.ReportError("ERA1118", $"Circular #DEFINE macro '{tok.Text}' exceeded expansion limit.", tok.Span, line.FilePath, line.RawLineText, [ErbLexer.MaxMacroExpansions.ToString(), tok.Text ?? string.Empty]);
                break;
            }

            list.RemoveAt(i);
            ImmutableArray<ErbToken> r = rep.Value;
            for (int k = 0; k < r.Length; k++)
            {
                list.Insert(i + k, r[k] with { Span = tok.Span });
            }
        }

        return [.. list];
    }

    private static bool IsUnresolvedIdentifierError(DiagnosticBag probeDiag) =>
        probeDiag.ToImmutableArray().Any(static d => d.Code is "ERA1426" or "ERA1514" or "ERA1521");

    private sealed record PendingDimDeclaration(
        VariableValueKind ValueKind,
        ImmutableArray<ErbToken> UnexpandedTokens,
        PreprocessedLine Line);
}
