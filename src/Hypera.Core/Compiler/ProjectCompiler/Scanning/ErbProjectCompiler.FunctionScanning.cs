using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private void ScanErbFileFunctions(
        string filePath,
        ImmutableArray<PreprocessedLine> lines,
        SymbolTable symbols,
        ErbLexer lexer,
        ExpressionParser exprParser,
        ErhCompiler erhCompiler,
        CompileTimeConstantFolder constantFolder,
        DiagnosticBag diagnostics,
        bool isDebugMode,
        List<ParsedFunctionUnit> outputUnits)
    {
        ParsedFunctionUnit? currentUnit = null;
        bool seenBodyStatementInCurrentFunc = false;
        int dataOrCallListDepth = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            PreprocessedLine line = lines[i];
            ReadOnlySpan<char> trimmed = TrimLeadingSpaces(line.Text.AsSpan());
            if (trimmed.IsEmpty)
            {
                continue;
            }

            int leadSkip = line.Text.Length - trimmed.Length;

            if (trimmed[0] == '@')
            {
                dataOrCallListDepth = 0;
                seenBodyStatementInCurrentFunc = false;
                int hdrDiagCount = diagnostics.Count;
                int hdrErrCount = diagnostics.ErrorCount;
                currentUnit = ParseFunctionHeaderLine(filePath, line, trimmed, leadSkip, symbols, lexer, diagnostics, isDebugMode);
                if (_options.CompatiErrorLine && diagnostics.ErrorCount > hdrErrCount)
                {
                    string? firstErr = diagnostics.DowngradeErrorsFrom(hdrDiagCount);
                    if (currentUnit is not null && !string.IsNullOrEmpty(firstErr))
                    {
                        currentUnit.EntryErrorTrapMessage ??= firstErr;
                    }
                }

                if (currentUnit is not null)
                {
                    outputUnits.Add(currentUnit);
                }

                continue;
            }

            if (currentUnit is null)
            {
                int preFnDiag = diagnostics.Count;
                int preFnErr = diagnostics.ErrorCount;
                if (trimmed[0] == '#')
                {
                    erhCompiler.ProcessHeaderLines([line], diagnostics);
                }
                else
                {
                    diagnostics.ReportError(
                        "ERA1501",
                        "Executable statement cannot appear before the first '@Function' declaration in an ERB file.",
                        line.CreateSpan(leadSkip, trimmed.Length),
                        filePath,
                        line.RawLineText);
                }

                if (_options.CompatiErrorLine && diagnostics.ErrorCount > preFnErr)
                {
                    diagnostics.DowngradeErrorsFrom(preFnDiag);
                }

                continue;
            }

            if (trimmed[0] == '#')
            {
                int dirDiag = diagnostics.Count;
                int dirErr = diagnostics.ErrorCount;
                if (seenBodyStatementInCurrentFunc)
                {
                    string dirText = trimmed.ToString();
                    diagnostics.ReportError(
                        "ERA1502",
                        $"Function directive '{dirText}' must appear immediately after '@{currentUnit.Symbol.Name}' before any statements.",
                        line.CreateSpan(leadSkip, trimmed.Length),
                        filePath,
                        line.RawLineText,
                        [dirText, currentUnit.Symbol.Name]);
                }
                else
                {
                    ParseFunctionDirectiveLine(currentUnit, line, trimmed, leadSkip, symbols, lexer, exprParser, erhCompiler, constantFolder, diagnostics);
                }

                if (_options.CompatiErrorLine && diagnostics.ErrorCount > dirErr)
                {
                    diagnostics.DowngradeErrorsFrom(dirDiag);
                }

                continue;
            }

            seenBodyStatementInCurrentFunc = true;
            currentUnit.BodyLines.Add(line);

            if (trimmed[0] == '$')
            {
                int lblDiag = diagnostics.Count;
                int lblErr = diagnostics.ErrorCount;
                ReadOnlySpan<char> labelSpan = trimmed[1..].Trim();
                if (labelSpan.IsEmpty)
                {
                    diagnostics.ReportError("ERA1600", "Empty '$' goto label name.", line.CreateSpan(leadSkip, 1), filePath, line.RawLineText);
                    if (_options.CompatiErrorLine && diagnostics.ErrorCount > lblErr)
                    {
                        diagnostics.DowngradeErrorsFrom(lblDiag);
                    }

                    continue;
                }

                int endId = 0;
                while (endId < labelSpan.Length
                    && !char.IsWhiteSpace(labelSpan[endId])
                    && !IsCommentStartAt(labelSpan, endId, _options.EnableSpecialCommentPrefixes, isDebugMode))
                {
                    endId++;
                }

                string labelName = labelSpan[..endId].ToString();
                SourceSpan lblSpan = line.CreateSpan(leadSkip, trimmed.Length);

                if (dataOrCallListDepth > 0)
                {
                    diagnostics.ReportError(
                        "ERA1603",
                        $"Goto label '${labelName}' cannot be declared inside PRINTDATA/STRDATA/TRYCALLLIST blocks.",
                        lblSpan,
                        filePath,
                        line.RawLineText,
                        [labelName]);
                }
                else if (!currentUnit.Symbol.DollarLabels.TryAdd(labelName, -1))
                {
                    diagnostics.ReportError(
                        "ERA1602",
                        $"Duplicate goto label '${labelName}' in function '@{currentUnit.Symbol.Name}'.",
                        lblSpan,
                        filePath,
                        line.RawLineText,
                        [labelName, currentUnit.Symbol.Name]);
                }
                else
                {
                    currentUnit.Symbol.DollarLabelSpans[labelName] = lblSpan;
                }

                if (_options.CompatiErrorLine && diagnostics.ErrorCount > lblErr)
                {
                    diagnostics.DowngradeErrorsFrom(lblDiag);
                }

                continue;
            }

            // Track PRINTDATA/STRDATA/TRYCALLLIST nesting for $label validation and pre-scan VARI/VARS
            ReadFirstKeyword(trimmed, out ReadOnlySpan<char> kw, out ReadOnlySpan<char> afterKw);
            if (!kw.IsEmpty
                && BuiltinInstructionCatalog.TryGet(kw.ToString(), _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? spec)
                && spec is not null)
            {
                if (spec.IsPrintData
                    || spec.Kind is BuiltinInstructionKind.STRDATA
                        or BuiltinInstructionKind.TRYCALLLIST
                        or BuiltinInstructionKind.TRYJUMPLIST
                        or BuiltinInstructionKind.TRYGOTOLIST)
                {
                    dataOrCallListDepth++;
                }
                else if (spec.Kind is BuiltinInstructionKind.ENDDATA or BuiltinInstructionKind.ENDFUNC)
                {
                    if (dataOrCallListDepth > 0) dataOrCallListDepth--;
                }
                else if (spec.Kind is BuiltinInstructionKind.VARI or BuiltinInstructionKind.VARS)
                {
                    int varDiag = diagnostics.Count;
                    int varErr = diagnostics.ErrorCount;
                    PreRegisterScopedVariable(currentUnit.Symbol, spec.Kind == BuiltinInstructionKind.VARS, afterKw, line, leadSkip, symbols, lexer, exprParser, constantFolder, diagnostics, isDebugMode);
                    if (_options.CompatiErrorLine && diagnostics.ErrorCount > varErr)
                    {
                        diagnostics.DowngradeErrorsFrom(varDiag);
                    }
                }
            }
        }
    }

    private ParsedFunctionUnit? ParseFunctionHeaderLine(
        string filePath,
        PreprocessedLine line,
        ReadOnlySpan<char> trimmed,
        int leadSkip,
        SymbolTable symbols,
        ErbLexer lexer,
        DiagnosticBag diagnostics,
        bool isDebugMode)
    {
        ReadOnlySpan<char> afterAt = trimmed[1..];
        int pos = 0;
        while (pos < afterAt.Length && (afterAt[pos] == ' ' || afterAt[pos] == '\t' || (_options.SystemAllowFullSpace && afterAt[pos] == '\u3000')))
        {
            pos++;
        }

        int nameStart = pos;
        while (pos < afterAt.Length
               && afterAt[pos] is not ('(' or ',' or ' ' or '\t' or '\u3000' or ';'))
        {
            pos++;
        }

        SourceSpan headerSpan = line.CreateSpan(leadSkip, trimmed.Length);
        if (pos == nameStart)
        {
            diagnostics.ReportError("ERA1503", "Missing function name after '@'.", headerSpan, filePath, line.RawLineText);
            return null;
        }

        string funcName = afterAt[nameStart..pos].ToString();
        string rawArgsTail = StripTrailingCommentOutsideQuotes(
            afterAt[pos..],
            _options.EnableSpecialCommentPrefixes,
            isDebugMode,
            _options.SystemAllowFullSpace).Trim().ToString();

        UserFunctionSymbol fn = symbols.RegisterFunction(funcName, headerSpan, filePath, [], diagnostics);
        return new ParsedFunctionUnit(fn, line, rawArgsTail);
    }

    private void ParseFunctionDirectiveLine(
        ParsedFunctionUnit unit,
        PreprocessedLine line,
        ReadOnlySpan<char> trimmed,
        int leadSkip,
        SymbolTable symbols,
        ErbLexer lexer,
        ExpressionParser exprParser,
        ErhCompiler erhCompiler,
        CompileTimeConstantFolder constantFolder,
        DiagnosticBag diagnostics)
    {
        UserFunctionSymbol fn = unit.Symbol;
        ReadOnlySpan<char> afterHash = trimmed[1..];
        ReadFirstKeyword(afterHash, out ReadOnlySpan<char> dirKw, out ReadOnlySpan<char> restSpan);
        string directive = dirKw.ToString();
        SourceSpan span = line.CreateSpan(leadSkip, trimmed.Length);

        StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (directive.Equals("SINGLE", cmp))
        {
            if (fn.IsMethod)
            {
                diagnostics.ReportError("ERA1510", $"Directive '#SINGLE' cannot be combined with '#FUNCTION(S)' on '@{fn.Name}'.", span, fn.FilePath, null, ["SINGLE", fn.Name]);
                return;
            }

            if ((fn.EventFlags & EventDirectiveFlags.Only) == 0)
            {
                fn.EventFlags |= EventDirectiveFlags.Single;
            }

            return;
        }

        if (directive.Equals("PRI", cmp))
        {
            if (fn.IsMethod)
            {
                diagnostics.ReportError("ERA1510", $"Directive '#PRI' cannot be combined with '#FUNCTION(S)' on '@{fn.Name}'.", span, fn.FilePath, null, ["PRI", fn.Name]);
                return;
            }

            if ((fn.EventFlags & EventDirectiveFlags.Only) == 0)
            {
                fn.EventFlags |= EventDirectiveFlags.Pri;
            }

            return;
        }

        if (directive.Equals("LATER", cmp))
        {
            if (fn.IsMethod)
            {
                diagnostics.ReportError("ERA1510", $"Directive '#LATER' cannot be combined with '#FUNCTION(S)' on '@{fn.Name}'.", span, fn.FilePath, null, ["LATER", fn.Name]);
                return;
            }

            if ((fn.EventFlags & EventDirectiveFlags.Only) == 0)
            {
                fn.EventFlags |= EventDirectiveFlags.Later;
            }

            return;
        }

        if (directive.Equals("ONLY", cmp))
        {
            if (fn.IsMethod)
            {
                diagnostics.ReportError("ERA1510", $"Directive '#ONLY' cannot be combined with '#FUNCTION(S)' on '@{fn.Name}'.", span, fn.FilePath, null, ["ONLY", fn.Name]);
                return;
            }

            fn.EventFlags = EventDirectiveFlags.Only;
            return;
        }

        if (directive.Equals("FUNCTION", cmp)
            || directive.Equals("FUNCTIONS", cmp)
            || (_options.SkiaRealNumericProfile && directive.Equals("FUNCTIONF", cmp)))
        {
            VariableValueKind retKind = directive.Equals("FUNCTIONS", cmp)
                ? VariableValueKind.Str
                : directive.Equals("FUNCTIONF", cmp)
                    ? VariableValueKind.Real
                    : VariableValueKind.Int;
            if (fn.IsEvent || fn.IsSystem)
            {
                diagnostics.ReportError(
                    "ERA1511",
                    $"Event/system function '@{fn.Name}' cannot be declared as '#{directive}'.",
                    span,
                    fn.FilePath,
                    null,
                    [fn.Name, directive]);
                return;
            }

            if (char.IsAsciiDigit(fn.Name[0]))
            {
                diagnostics.ReportError(
                    "ERA1512",
                    $"Expression function '@{fn.Name}' cannot start with a digit.",
                    span,
                    fn.FilePath,
                    null,
                    [fn.Name]);
                return;
            }

            if (fn.IsMethod)
            {
                diagnostics.ReportError(
                    "ERA1513",
                    $"Duplicate or conflicting '#FUNCTION'/'#FUNCTIONS' directive on '@{fn.Name}'.",
                    span,
                    fn.FilePath,
                    null,
                    [fn.Name]);
                return;
            }

            fn.IsMethod = true;
            fn.MethodReturnKind = retKind;
            fn.EventFlags = EventDirectiveFlags.None;
            return;
        }

        if (directive.Equals("LOCALSIZE", cmp)
            || directive.Equals("LOCALSSIZE", cmp)
            || (_options.SkiaRealNumericProfile && directive.Equals("LOCALFSIZE", cmp)))
        {
            bool isStr = directive.Equals("LOCALSSIZE", cmp);
            bool isReal = directive.Equals("LOCALFSIZE", cmp);
            ImmutableArray<ErbToken> sizeTokens = lexer.Tokenize(
                restSpan.Trim().ToString(),
                line.FileId,
                fn.FilePath,
                line.LineNo,
                line.StartColumn,
                diagnostics,
                LexModeFlags.None);
            var ts = new TokenStream(sizeTokens, span);
            if (ts.IsAtEnd)
            {
                diagnostics.ReportError("ERA1514", $"Missing integer constant after '#{directive}'.", span, fn.FilePath, null, [directive]);
                return;
            }

            ExprNode sizeExpr = exprParser.ParseIntExpression(ts, activeFunction: null, fn.FilePath, diagnostics);
            if (!constantFolder.TryFoldInt(sizeExpr, out long sizeVal, out _, out _, activeFunction: null, fn.FilePath, line.LineNo)
                || sizeVal <= 0
                || sizeVal > 1_000_000)
            {
                diagnostics.ReportError("ERA1515", $"Invalid size in '#{directive}': expected positive constant integer.", span, fn.FilePath, null, [directive]);
                return;
            }

            if (isStr)
            {
                fn.ExplicitLocalsSize = (int)sizeVal;
            }
            else if (isReal)
            {
                fn.ExplicitLocalfSize = (int)sizeVal;
            }
            else
            {
                fn.ExplicitLocalSize = (int)sizeVal;
            }

            return;
        }

        if (directive.Equals("DIM", cmp)
            || directive.Equals("DIMS", cmp)
            || (_options.SkiaRealNumericProfile && directive.Equals("DIMF", cmp)))
        {
            VariableValueKind dimKind = directive.Equals("DIMS", cmp)
                ? VariableValueKind.Str
                : directive.Equals("DIMF", cmp)
                    ? VariableValueKind.Real
                    : VariableValueKind.Int;
            int afterDirPos = leadSkip + 1 + directive.Length;
            erhCompiler.ParsePrivateDimDeclaration(line, afterDirPos, dimKind, fn, diagnostics);
            return;
        }

        diagnostics.ReportError("ERA1519", $"Unknown function directive '#{directive}'.", span, fn.FilePath, null, [directive]);
    }
}
