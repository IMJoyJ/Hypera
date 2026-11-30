using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Compiles <c>.ERH</c> header files (<c>#DEFINE</c>, <c>#DIM</c>, <c>#DIMS</c>, <c>#FUNCTION</c>, <c>#FUNCTIONS</c>)
/// and function-scoped <c>#DIM</c>/<c>#DIMS</c> declarations into <see cref="SymbolTable"/>,
/// supporting multi-pass constant dimension sizing and initializers.
/// </summary>
public sealed class ErhCompiler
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

    private ResolvedVariable? TryParseDimTokens(
        ImmutableArray<ErbToken> tokens,
        VariableValueKind valueKind,
        bool isPrivate,
        UserFunctionSymbol? ownerFunction,
        PreprocessedLine line,
        DiagnosticBag diagnostics)
    {
        bool isString = valueKind == VariableValueKind.Str;
        bool isReal = valueKind == VariableValueKind.Real;
        SourceSpan lineSpan = line.CreateSpan(0, line.Text.Length);
        var ts = new TokenStream(tokens, lineSpan);
        StringComparison cmp = _symbols.Options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        bool isConst = false;
        bool isRef = false;
        bool isDynamic = false;
        bool staticExplicit = false;
        bool isGlobal = false;
        bool isSavedata = false;
        bool isCharaData = false;
        string? varName = null;

        while (!ts.IsAtEnd && ts.Current.Kind == ErbTokenKind.Identifier && ts.Current.Text is { } kw)
        {
            ErbToken kwTok = ts.Advance();
            if (kw.Equals("CONST", cmp))
            {
                if (isConst) { ReportDup(kw, kwTok.Span); return null; }
                if (isCharaData || isGlobal || isSavedata || isRef || isDynamic)
                {
                    diagnostics.ReportError("ERA1508", "'CONST' cannot be combined with CHARADATA, GLOBAL, SAVEDATA, REF, or DYNAMIC.", kwTok.Span, line.FilePath, line.RawLineText, ["CONST", "CHARADATA, GLOBAL, SAVEDATA, REF, DYNAMIC"], "diag.erh.ERA1508");
                    return null;
                }

                isConst = true;
            }
            else if (kw.Equals("REF", cmp))
            {
                if (isRef) { ReportDup(kw, kwTok.Span); return null; }
                if ((staticExplicit && !isDynamic) || isCharaData || isGlobal || isSavedata || isConst)
                {
                    diagnostics.ReportError("ERA1508", "'REF' cannot be combined with STATIC, CHARADATA, GLOBAL, SAVEDATA, or CONST.", kwTok.Span, line.FilePath, line.RawLineText, ["REF", "STATIC, CHARADATA, GLOBAL, SAVEDATA, CONST"], "diag.erh.ERA1508");
                    return null;
                }

                isRef = true;
                isDynamic = true;
            }
            else if (kw.Equals("DYNAMIC", cmp))
            {
                if (!isPrivate)
                {
                    diagnostics.ReportError("ERA1509", "'DYNAMIC' is only valid on function-private #DIM/#DIMS variables.", kwTok.Span, line.FilePath, line.RawLineText, ["DYNAMIC"], "diag.erh.ERA1509");
                    return null;
                }

                if (staticExplicit || isConst || isCharaData)
                {
                    diagnostics.ReportError("ERA1508", "'DYNAMIC' conflicts with STATIC, CONST, or CHARADATA.", kwTok.Span, line.FilePath, line.RawLineText, ["DYNAMIC", "STATIC, CONST, CHARADATA"], "diag.erh.ERA1508");
                    return null;
                }

                staticExplicit = true;
                isDynamic = true;
            }
            else if (kw.Equals("STATIC", cmp))
            {
                if (!isPrivate)
                {
                    diagnostics.ReportError("ERA1509", "'STATIC' is only valid on function-private #DIM/#DIMS variables.", kwTok.Span, line.FilePath, line.RawLineText, ["STATIC"], "diag.erh.ERA1509");
                    return null;
                }

                if (staticExplicit || isRef || isCharaData)
                {
                    diagnostics.ReportError("ERA1508", "'STATIC' conflicts with DYNAMIC, REF, or CHARADATA.", kwTok.Span, line.FilePath, line.RawLineText, ["STATIC", "DYNAMIC, REF, CHARADATA"], "diag.erh.ERA1508");
                    return null;
                }

                staticExplicit = true;
                isDynamic = false;
            }
            else if (kw.Equals("GLOBAL", cmp))
            {
                if (isPrivate)
                {
                    diagnostics.ReportError("ERA1510", "'GLOBAL' is only valid on global .ERH #DIM/#DIMS declarations.", kwTok.Span, line.FilePath, line.RawLineText, ["GLOBAL"], "diag.erh.ERA1510");
                    return null;
                }

                if (isGlobal) { ReportDup(kw, kwTok.Span); return null; }
                if (isCharaData || isRef || isConst || staticExplicit)
                {
                    diagnostics.ReportError("ERA1508", "'GLOBAL' conflicts with CHARADATA, REF, CONST, or STATIC/DYNAMIC.", kwTok.Span, line.FilePath, line.RawLineText, ["GLOBAL", "CHARADATA, REF, CONST, STATIC/DYNAMIC"], "diag.erh.ERA1508");
                    return null;
                }

                isGlobal = true;
            }
            else if (kw.Equals("SAVEDATA", cmp))
            {
                if (isPrivate)
                {
                    diagnostics.ReportError("ERA1510", "'SAVEDATA' is only valid on global .ERH #DIM/#DIMS declarations.", kwTok.Span, line.FilePath, line.RawLineText, ["SAVEDATA"], "diag.erh.ERA1510");
                    return null;
                }

                if (isSavedata) { ReportDup(kw, kwTok.Span); return null; }
                if (isRef || isConst || staticExplicit)
                {
                    diagnostics.ReportError("ERA1508", "'SAVEDATA' conflicts with REF, CONST, or STATIC/DYNAMIC.", kwTok.Span, line.FilePath, line.RawLineText, ["SAVEDATA", "REF, CONST, STATIC/DYNAMIC"], "diag.erh.ERA1508");
                    return null;
                }

                isSavedata = true;
            }
            else if (kw.Equals("CHARADATA", cmp))
            {
                if (isPrivate)
                {
                    diagnostics.ReportError("ERA1510", "'CHARADATA' is only valid on global .ERH #DIM/#DIMS declarations.", kwTok.Span, line.FilePath, line.RawLineText, ["CHARADATA"], "diag.erh.ERA1510");
                    return null;
                }

                if (isCharaData) { ReportDup(kw, kwTok.Span); return null; }
                if (isRef || isConst || isGlobal || staticExplicit)
                {
                    diagnostics.ReportError("ERA1508", "'CHARADATA' conflicts with REF, CONST, GLOBAL, or STATIC/DYNAMIC.", kwTok.Span, line.FilePath, line.RawLineText, ["CHARADATA", "REF, CONST, GLOBAL, STATIC/DYNAMIC"], "diag.erh.ERA1508");
                    return null;
                }

                isCharaData = true;
            }
            else
            {
                varName = kw;
                break;
            }
        }

        if (string.IsNullOrEmpty(varName))
        {
            diagnostics.ReportError("ERA1511", "Expected variable name in #DIM/#DIMS declaration.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1511");
            return null;
        }

        var dimensions = new List<int>(3);
        bool explicitDimsSpecified = false;

        if (ts.Current.Kind == ErbTokenKind.Comma)
        {
            explicitDimsSpecified = true;
            while (ts.Match(ErbTokenKind.Comma))
            {
                if (isRef)
                {
                    // Each comma introduces one REF dimension slot (empty slot is equivalent to ', 0'):
                    // REF X -> 1D (default), REF X, -> 1D, REF X, , -> 2D, REF X,, -> 2D, REF X, , , -> 3D.
                    if (ts.IsAtEnd
                        || ts.Current.Kind == ErbTokenKind.Comma
                        || (ts.Current.Kind == ErbTokenKind.Operator && ts.Current.Operator == OperatorKind.Assign))
                    {
                        dimensions.Add(0);
                        continue;
                    }

                    ExprNode refDimExpr = _expressionParser.ParseExpression(
                        ts, ownerFunction, line.FilePath, diagnostics, stopAtComma: true, stopAtAssign: true);
                    if (!_constantFolder.TryFoldInt(refDimExpr, out long refDimVal, out _, out _, ownerFunction, line.FilePath, line.LineNo)
                        || refDimVal != 0L)
                    {
                        diagnostics.ReportError("ERA1512", "REF array dimensions cannot specify non-zero element counts (use ', 0' or ',').", refDimExpr.Span, line.FilePath, line.RawLineText, [], "diag.erh.ERA1512");
                        return null;
                    }

                    dimensions.Add(0);
                    continue;
                }

                if (ts.IsAtEnd)
                {
                    diagnostics.ReportError("ERA1513", "Expected constant dimension expression after ',' in #DIM/#DIMS.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1513");
                    return null;
                }

                ExprNode dimExpr = _expressionParser.ParseExpression(
                    ts, ownerFunction, line.FilePath, diagnostics, stopAtComma: true, stopAtAssign: true);
                if (!_constantFolder.TryFoldInt(dimExpr, out long constDimValue, out SourceSpan dimFailSpan, out string? dimFailReason, ownerFunction, line.FilePath, line.LineNo))
                {
                    string dimDetail = string.IsNullOrEmpty(dimFailReason) ? string.Empty : $" ({dimFailReason})";
                    diagnostics.ReportError(
                        "ERA1514",
                        $"#DIM/#DIMS array dimension must be a compile-time integer constant{dimDetail}.",
                        dimFailSpan == default ? dimExpr.Span : dimFailSpan,
                        line.FilePath,
                        line.RawLineText,
                        [],
                        "diag.erh.ERA1514");
                    return null;
                }

                if (constDimValue <= 0 || constDimValue > MaxTotalVariableElements)
                {
                    diagnostics.ReportError("ERA1515", $"#DIM/#DIMS dimension '{constDimValue}' is out of valid range (1..{MaxTotalVariableElements}).", dimExpr.Span, line.FilePath, line.RawLineText, [constDimValue.ToString(), MaxTotalVariableElements.ToString()], "diag.erh.ERA1515.dim");
                    return null;
                }

                dimensions.Add((int)constDimValue);
            }
        }

        bool allowRuntimeInit = isPrivate && isDynamic && !isConst && !isRef;
        var defaultInts = new List<long>();
        var defaultStrs = new List<string>();
        List<ExprNode?>? runtimeInitExprs = null;
        List<DeferredRuntimeInitTokens?>? deferredRuntimeInits = null;

        if (ts.MatchOperator(OperatorKind.Assign))
        {
            if (isRef)
            {
                diagnostics.ReportError("ERA1516", "REF variables cannot specify initial values.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1516.ref");
                return null;
            }

            if (dimensions.Count >= 2)
            {
                diagnostics.ReportError("ERA1516", "Multi-dimensional #DIM/#DIMS arrays cannot specify inline initializers.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1516.multidim");
                return null;
            }

            if (isCharaData)
            {
                diagnostics.ReportError("ERA1516", "CHARADATA #DIM/#DIMS variables cannot specify inline initializers.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1516.charadata");
                return null;
            }

            if (allowRuntimeInit)
            {
                List<ImmutableArray<ErbToken>?> tokenSlices = SplitInitializerTokenSlices(ts);
                if (tokenSlices.Count == 0)
                {
                    diagnostics.ReportError("ERA1517", "Expected at least one constant initializer after '=' in #DIM/#DIMS.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1517");
                    return null;
                }

                if (explicitDimsSpecified && dimensions.Count == 1 && tokenSlices.Count > dimensions[0])
                {
                    diagnostics.ReportError("ERA1518", $"Too many initializers ({tokenSlices.Count}) for #DIM array of size {dimensions[0]}.", lineSpan, line.FilePath, line.RawLineText, [tokenSlices.Count.ToString(), dimensions[0].ToString()], "diag.erh.ERA1518");
                    return null;
                }

                VariableValueKind expectedKind = valueKind;
                for (int initIdx = 0; initIdx < tokenSlices.Count; initIdx++)
                {
                    ImmutableArray<ErbToken>? maybeSlice = tokenSlices[initIdx];
                    if (maybeSlice is not { } elemTokens || elemTokens.Length == 0)
                    {
                        diagnostics.ReportError("ERA1520", "Cannot omit elements in #DIM/#DIMS initializer list.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1520");
                        return null;
                    }

                    var probeDiag = new DiagnosticBag();
                    var elemStream = new TokenStream(elemTokens, lineSpan);
                    ExprNode item = _expressionParser.ParseExpression(
                        elemStream, ownerFunction, line.FilePath, probeDiag, stopAtComma: true, expectedValueKind: expectedKind);

                    if (!probeDiag.HasErrors && elemStream.IsAtEnd)
                    {
                        if (isString)
                        {
                            if (_constantFolder.TryFoldStr(item, out string strVal, out _, out _, ownerFunction, line.FilePath, line.LineNo))
                            {
                                defaultStrs.Add(strVal);
                                runtimeInitExprs?.Add(null);
                                deferredRuntimeInits?.Add(null);
                            }
                            else if (item.ValueKind == expectedKind)
                            {
                                EnsurePaddedList(ref runtimeInitExprs, initIdx, tokenSlices.Count);
                                runtimeInitExprs!.Add(item);
                                deferredRuntimeInits?.Add(null);
                                defaultStrs.Add(string.Empty);
                            }
                            else
                            {
                                diagnostics.ReportError(
                                    "ERA1521",
                                    $"#DIMS initializer must be a string expression (got {item.ValueKind}).",
                                    item.Span == default ? lineSpan : item.Span,
                                    line.FilePath,
                                    line.RawLineText,
                                    [],
                                    "diag.erh.ERA1521.str");
                                defaultStrs.Add(string.Empty);
                                runtimeInitExprs?.Add(null);
                                deferredRuntimeInits?.Add(null);
                            }
                        }
                        else if (isReal)
                        {
                            if (_constantFolder.TryFoldReal(item, out double realVal, out _, out _, ownerFunction, line.FilePath, line.LineNo))
                            {
                                defaultInts.Add(BitConverter.DoubleToInt64Bits(realVal));
                                runtimeInitExprs?.Add(null);
                                deferredRuntimeInits?.Add(null);
                            }
                            else if (item.ValueKind is VariableValueKind.Real or VariableValueKind.Int)
                            {
                                ExprNode promoted = item.ValueKind == VariableValueKind.Int
                                    ? ExpressionParser.PromoteToReal(item)
                                    : item;
                                EnsurePaddedList(ref runtimeInitExprs, initIdx, tokenSlices.Count);
                                runtimeInitExprs!.Add(promoted);
                                deferredRuntimeInits?.Add(null);
                                defaultInts.Add(0L);
                            }
                            else
                            {
                                diagnostics.ReportError(
                                    "ERA1521",
                                    $"#DIMF initializer must be a numeric expression (got {item.ValueKind}).",
                                    item.Span == default ? lineSpan : item.Span,
                                    line.FilePath,
                                    line.RawLineText,
                                    [],
                                    "diag.erh.ERA1521.int");
                                defaultInts.Add(0L);
                                runtimeInitExprs?.Add(null);
                                deferredRuntimeInits?.Add(null);
                            }
                        }
                        else
                        {
                            if (_constantFolder.TryFoldInt(item, out long intVal, out _, out _, ownerFunction, line.FilePath, line.LineNo))
                            {
                                defaultInts.Add(intVal);
                                runtimeInitExprs?.Add(null);
                                deferredRuntimeInits?.Add(null);
                            }
                            else if (item.ValueKind == expectedKind)
                            {
                                EnsurePaddedList(ref runtimeInitExprs, initIdx, tokenSlices.Count);
                                runtimeInitExprs!.Add(item);
                                deferredRuntimeInits?.Add(null);
                                defaultInts.Add(0L);
                            }
                            else if (_symbols.Options.SkiaRealNumericProfile && item.ValueKind == VariableValueKind.Real)
                            {
                                EnsurePaddedList(ref runtimeInitExprs, initIdx, tokenSlices.Count);
                                runtimeInitExprs!.Add(ExpressionParser.TruncateToInt(item));
                                deferredRuntimeInits?.Add(null);
                                defaultInts.Add(0L);
                            }
                            else
                            {
                                diagnostics.ReportError(
                                    "ERA1521",
                                    $"#DIM initializer must be an integer expression (got {item.ValueKind}).",
                                    item.Span == default ? lineSpan : item.Span,
                                    line.FilePath,
                                    line.RawLineText,
                                    [],
                                    "diag.erh.ERA1521.int");
                                defaultInts.Add(0L);
                                runtimeInitExprs?.Add(null);
                                deferredRuntimeInits?.Add(null);
                            }
                        }
                    }
                    else
                    {
                        // Symbols such as ARG/ARGS/LOCAL/LOCALS and forward #FUNCTIONs are bound in Phase 3;
                        // defer parsing/type-checking of this element until Phase 4 prologue emission.
                        EnsurePaddedList(ref deferredRuntimeInits, initIdx, tokenSlices.Count);
                        deferredRuntimeInits!.Add(new DeferredRuntimeInitTokens(elemTokens, lineSpan, line.FilePath, line.RawLineText));
                        runtimeInitExprs?.Add(null);
                        if (isString)
                        {
                            defaultStrs.Add(string.Empty);
                        }
                        else
                        {
                            defaultInts.Add(0L);
                        }
                    }
                }

                if (!explicitDimsSpecified)
                {
                    dimensions.Add(tokenSlices.Count);
                }
            }
            else
            {
                ImmutableArray<ExprNode?> initTerms = _expressionParser.ParseArgumentList(
                    ts, closingDelimiter: null, ownerFunction, line.FilePath, diagnostics);

                if (initTerms.Length == 0)
                {
                    diagnostics.ReportError("ERA1517", "Expected at least one constant initializer after '=' in #DIM/#DIMS.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1517");
                    return null;
                }

                if (explicitDimsSpecified && dimensions.Count == 1)
                {
                    if (initTerms.Length > dimensions[0])
                    {
                        diagnostics.ReportError("ERA1518", $"Too many initializers ({initTerms.Length}) for #DIM array of size {dimensions[0]}.", lineSpan, line.FilePath, line.RawLineText, [initTerms.Length.ToString(), dimensions[0].ToString()], "diag.erh.ERA1518");
                        return null;
                    }

                    if (isConst && initTerms.Length != dimensions[0])
                    {
                        diagnostics.ReportError("ERA1519", $"#DIM CONST array size ({dimensions[0]}) must match initializer count ({initTerms.Length}).", lineSpan, line.FilePath, line.RawLineText, [dimensions[0].ToString(), initTerms.Length.ToString()], "diag.erh.ERA1519");
                        return null;
                    }
                }

                foreach (ExprNode? item in initTerms)
                {
                    if (item is null)
                    {
                        diagnostics.ReportError("ERA1520", "Cannot omit elements in #DIM/#DIMS initializer list.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1520");
                        return null;
                    }

                    if (isString)
                    {
                        if (_constantFolder.TryFoldStr(item, out string strVal, out SourceSpan failSpan, out string? failReason, ownerFunction, line.FilePath, line.LineNo))
                        {
                            defaultStrs.Add(strVal);
                        }
                        else
                        {
                            string detail = string.IsNullOrEmpty(failReason) ? string.Empty : $" ({failReason})";
                            diagnostics.ReportError(
                                "ERA1521",
                                $"#DIMS initializer must be a compile-time string constant{detail}.",
                                failSpan == default ? item.Span : failSpan,
                                line.FilePath,
                                line.RawLineText,
                                [],
                                "diag.erh.ERA1521.str");
                            // Keep a typed placeholder element so downstream references do not cascade ERA1426/ERA1444/ERA1410.
                            defaultStrs.Add(string.Empty);
                        }
                    }
                    else if (isReal)
                    {
                        if (_constantFolder.TryFoldReal(item, out double realVal, out SourceSpan failSpan, out string? failReason, ownerFunction, line.FilePath, line.LineNo))
                        {
                            defaultInts.Add(BitConverter.DoubleToInt64Bits(realVal));
                        }
                        else
                        {
                            string detail = string.IsNullOrEmpty(failReason) ? string.Empty : $" ({failReason})";
                            diagnostics.ReportError(
                                "ERA1521",
                                $"#DIMF initializer must be a compile-time numeric constant{detail}.",
                                failSpan == default ? item.Span : failSpan,
                                line.FilePath,
                                line.RawLineText,
                                [],
                                "diag.erh.ERA1521.int");
                            defaultInts.Add(0L);
                        }
                    }
                    else
                    {
                        if (_constantFolder.TryFoldInt(item, out long intVal, out SourceSpan failSpan, out string? failReason, ownerFunction, line.FilePath, line.LineNo))
                        {
                            defaultInts.Add(intVal);
                        }
                        else
                        {
                            string detail = string.IsNullOrEmpty(failReason) ? string.Empty : $" ({failReason})";
                            diagnostics.ReportError(
                                "ERA1521",
                                $"#DIM initializer must be a compile-time integer constant{detail}.",
                                failSpan == default ? item.Span : failSpan,
                                line.FilePath,
                                line.RawLineText,
                                [],
                                "diag.erh.ERA1521.int");
                            // Keep a typed placeholder element so downstream references do not cascade ERA1426/ERA1444/ERA1410.
                            defaultInts.Add(0L);
                        }
                    }
                }

                if (!explicitDimsSpecified)
                {
                    dimensions.Add(initTerms.Length);
                }
            }
        }
        else if (isConst)
        {
            string dimKw = valueKind switch
            {
                VariableValueKind.Str => "DIMS",
                VariableValueKind.Real => "DIMF",
                _ => "DIM",
            };
            diagnostics.ReportError("ERA1522", $"#{dimKw} CONST '{varName}' requires an '= initialValue' clause.", lineSpan, line.FilePath, line.RawLineText, [dimKw, varName], "diag.erh.ERA1522");
            return null;
        }

        if (!ts.IsAtEnd)
        {
            string tokText = ts.Current.Text ?? ts.Current.Kind.ToString();
            diagnostics.ReportError("ERA1523", $"Unexpected token '{tokText}' in #DIM/#DIMS declaration.", ts.Current.Span, line.FilePath, line.RawLineText, [tokText], "diag.erh.ERA1523");
            return null;
        }

        if (dimensions.Count == 0)
        {
            dimensions.Add(isRef ? 0 : 1);
        }

        int rank = dimensions.Count;
        if (isConst && rank > 1)
        {
            diagnostics.ReportError("ERA1524", "Multi-dimensional CONST arrays are not supported.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1524");
            return null;
        }

        if (isCharaData && rank > 2)
        {
            diagnostics.ReportError("ERA1525", "CHARADATA user variables support at most 2 per-character dimensions.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1525");
            return null;
        }

        if (rank > 3)
        {
            diagnostics.ReportError("ERA1526", "#DIM/#DIMS arrays support at most 3 dimensions.", lineSpan, line.FilePath, line.RawLineText, [], "diag.erh.ERA1526");
            return null;
        }

        if (!isRef)
        {
            long total = 1;
            foreach (int d in dimensions) total *= d;
            if (total <= 0 || total > MaxTotalVariableElements)
            {
                diagnostics.ReportError("ERA1515", $"Total #DIM/#DIMS array element count ({total}) exceeds limit ({MaxTotalVariableElements}).", lineSpan, line.FilePath, line.RawLineText, [total.ToString(), MaxTotalVariableElements.ToString()], "diag.erh.ERA1515.total");
                return null;
            }
        }

        VariableScopeKind scope = isRef
            ? VariableScopeKind.Reference
            : isConst
                ? VariableScopeKind.Constant
                : isPrivate
                    ? (isDynamic ? VariableScopeKind.FunctionDynamic : VariableScopeKind.FunctionStatic)
                    : isCharaData
                        ? VariableScopeKind.CharacterDim
                        : isSavedata
                            ? VariableScopeKind.GlobalDimSavedata
                            : VariableScopeKind.GlobalDim;

        return new ResolvedVariable
        {
            Name = varName,
            OwnerFunctionName = isPrivate ? ownerFunction?.Name : null,
            SlotId = -1,
            ValueKind = valueKind,
            Scope = scope,
            ArrayRank = rank,
            Dimensions = [.. dimensions],
            IsCharaData = isCharaData,
            IsSavedata = isSavedata,
            IsGlobal = isGlobal,
            IsConst = isConst,
            IsReadOnly = isConst,
            IsByRef = isRef,
            IsRegisterPromoted = false,
            DefaultIntValues = [.. defaultInts],
            DefaultStrValues = [.. defaultStrs],
            RuntimeInitExprs = runtimeInitExprs is not null ? [.. runtimeInitExprs] : [],
            DeferredRuntimeInits = deferredRuntimeInits is not null ? [.. deferredRuntimeInits] : [],
        };

        void ReportDup(string kw, SourceSpan span) =>
            diagnostics.ReportError("ERA1527", $"Duplicate modifier '{kw}' in #DIM/#DIMS declaration.", span, line.FilePath, line.RawLineText, [kw], "diag.erh.ERA1527");
    }

    private static List<ImmutableArray<ErbToken>?> SplitInitializerTokenSlices(TokenStream ts)
    {
        var slices = new List<ImmutableArray<ErbToken>?>();
        if (ts.IsAtEnd)
        {
            return slices;
        }

        var current = new List<ErbToken>();
        int parenDepth = 0;
        int bracketDepth = 0;

        while (!ts.IsAtEnd)
        {
            ErbToken tok = ts.Advance();
            if (tok.Kind == ErbTokenKind.OpenParen)
            {
                parenDepth++;
                current.Add(tok);
            }
            else if (tok.Kind == ErbTokenKind.CloseParen)
            {
                if (parenDepth > 0) parenDepth--;
                current.Add(tok);
            }
            else if (tok.Kind == ErbTokenKind.OpenBracket)
            {
                bracketDepth++;
                current.Add(tok);
            }
            else if (tok.Kind == ErbTokenKind.CloseBracket)
            {
                if (bracketDepth > 0) bracketDepth--;
                current.Add(tok);
            }
            else if (tok.Kind == ErbTokenKind.Comma && parenDepth == 0 && bracketDepth == 0)
            {
                slices.Add(current.Count == 0 ? null : [.. current]);
                current.Clear();
            }
            else
            {
                current.Add(tok);
            }
        }

        if (current.Count > 0)
        {
            slices.Add([.. current]);
        }

        return slices;
    }

    private static void EnsurePaddedList<T>(ref List<T?>? list, int index, int capacity) where T : class
    {
        if (list is null)
        {
            list = new List<T?>(capacity);
            for (int pad = 0; pad < index; pad++)
            {
                list.Add(null);
            }
        }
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
