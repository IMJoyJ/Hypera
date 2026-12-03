using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private ExprNode ParseSingleIntArg(string instrName, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan fallbackSpan)
        {
            if (argSpan.IsEmpty)
            {
                _diagnostics.ReportError("ERA1595", $"Missing integer expression after '{instrName}'.", fallbackSpan, _fn.FilePath, null, [instrName]);
                return new IntLiteralExpr(0, fallbackSpan);
            }

            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, fallbackSpan);
            ExprNode expr = _exprParser.ParseIntExpression(ts, _fn, _fn.FilePath, _diagnostics);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1596", $"Unexpected token '{tok}' after '{instrName}' expression.", ts.Current.Span, _fn.FilePath, null, [instrName, tok]);
            }

            return expr;
        }

        private ExprNode ParseSingleConditionArg(string instrName, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan fallbackSpan)
        {
            if (argSpan.IsEmpty)
            {
                _diagnostics.ReportError("ERA1595", $"Missing integer expression after '{instrName}'.", fallbackSpan, _fn.FilePath, null, [instrName]);
                return new IntLiteralExpr(0, fallbackSpan);
            }

            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, fallbackSpan);
            ExprNode expr = _exprParser.ParseConditionExpression(ts, _fn, _fn.FilePath, _diagnostics);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1596", $"Unexpected token '{tok}' after '{instrName}' expression.", ts.Current.Span, _fn.FilePath, null, [instrName, tok]);
            }

            return expr;
        }

        private ExprNode ParseSingleStrArg(string instrName, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan fallbackSpan)
        {
            if (argSpan.IsEmpty)
            {
                _diagnostics.ReportError("ERA1597", $"Missing string expression after '{instrName}'.", fallbackSpan, _fn.FilePath, null, [instrName]);
                return new StrLiteralExpr(string.Empty, fallbackSpan);
            }

            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, fallbackSpan);
            ExprNode expr = _exprParser.ParseStrExpression(ts, _fn, _fn.FilePath, _diagnostics);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1598", $"Unexpected token '{tok}' after '{instrName}' string expression.", ts.Current.Span, _fn.FilePath, null, [instrName, tok]);
            }

            return expr;
        }

        private List<ExprNode?> CompileStringInputArgs(
            PreprocessedLine line,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan lineSpan)
        {
            var args = new List<ExprNode?>(3);
            ReadOnlySpan<char> cleanSpan = StripTrailingFormComment(
                argSpan,
                _options.EnableSpecialCommentPrefixes,
                _isDebugMode,
                _options.SystemAllowFullSpace);
            if (cleanSpan.IsEmpty)
            {
                return args;
            }

            string rawText = cleanSpan.ToString();
            int pos = 0;
            if (rawText[0] == ',')
            {
                args.Add(null);
            }
            else
            {
                ImmutableArray<RawFormPart> parts = _lexer.ScanFormattedString(
                    rawText,
                    ref pos,
                    FormTerminator.Comma,
                    trimOuterSpaces: true,
                    line.FileId,
                    _fn.FilePath,
                    line.LineNo,
                    argCol,
                    _diagnostics);

                SourceSpan arg0Span = pos > 0
                    ? line.CreateSpan(argCol - line.StartColumn, pos)
                    : lineSpan;
                ExprNode defaultExpr = _exprParser.StrFormParser.ParsePartsToExpression(
                    parts,
                    arg0Span,
                    _fn,
                    _fn.FilePath,
                    _diagnostics);
                args.Add(defaultExpr);
            }

            if (pos < rawText.Length && rawText[pos] == ',')
            {
                pos++;
                ReadOnlySpan<char> rest = rawText.AsSpan(pos);
                if (!TrimSpaces(rest).IsEmpty)
                {
                    List<ExprNode?> extraArgs = ParseCommaExprList(
                        line,
                        rest,
                        argCol + pos,
                        lineSpan,
                        minCount: 0,
                        maxCount: 2,
                        static _ => VariableValueKind.Int);
                    args.AddRange(extraArgs);
                }
            }

            return args;
        }

        private void ValidateTimedInputArgs(BuiltinInstructionSpec spec, List<ExprNode?> args)
        {
            if (args.Count >= 4 && args[3] is not null && args[2] is null)
            {
                _diagnostics.ReportError(
                    "ERA1599",
                    $"In '{spec.Name}', argument 3 (display remaining time) cannot be omitted when argument 4 (timeout text) is specified.",
                    args[3]!.Span,
                    _fn.FilePath,
                    null,
                    [spec.Name]);
            }
        }

        private List<ExprNode?> ParseCommaExprList(
            PreprocessedLine line,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan fallbackSpan,
            int minCount,
            int maxCount,
            Func<int, VariableValueKind> expectedKindAt)
        {
            var result = new List<ExprNode?>();
            if (argSpan.IsEmpty)
            {
                if (minCount > 0)
                {
                    _diagnostics.ReportError("ERA1599", $"Expected at least {minCount} argument(s).", fallbackSpan, _fn.FilePath, null, [minCount.ToString()], "diag.ERA1599.min");
                }

                return result;
            }

            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, fallbackSpan);
            int idx = 0;
            while (!ts.IsAtEnd)
            {
                if (ts.Current.Kind == ErbTokenKind.Comma)
                {
                    result.Add(null);
                    ts.Advance();
                    idx++;
                    continue;
                }

                VariableValueKind kind = expectedKindAt(idx);
                ExprNode expr = kind == VariableValueKind.Str
                    ? ParseCommaItemStr(ts)
                    : ParseCommaItemInt(ts);
                result.Add(expr);
                idx++;

                if (!ts.Match(ErbTokenKind.Comma))
                {
                    break;
                }
            }

            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1596", $"Unexpected token '{tok}' in argument list.", ts.Current.Span, _fn.FilePath, null, ["argument list", tok]);
            }

            if (result.Count < minCount || result.Count > maxCount)
            {
                _diagnostics.ReportError("ERA1599", $"Invalid argument count ({result.Count}); expected {minCount}..{maxCount}.", fallbackSpan, _fn.FilePath, null, [result.Count.ToString(), minCount.ToString(), maxCount.ToString()], "diag.ERA1599.range");
            }

            return result;
        }

        private ImmutableArray<ExprNode?> ParseCallRawArgsList(
            PreprocessedLine line,
            string rawArgs,
            int argCol,
            UserFunctionSymbol? targetFn,
            SourceSpan callSpan)
        {
            if (string.IsNullOrWhiteSpace(rawArgs))
            {
                return ValidateStaticCallArguments([], targetFn, callSpan);
            }

            TokenStream ts = MakeStream(rawArgs, line, argCol, callSpan);
            bool hasParens = ts.Match(ErbTokenKind.OpenParen);
            if (!hasParens)
            {
                ts.Match(ErbTokenKind.Comma);
            }

            var args = ImmutableArray.CreateBuilder<ExprNode?>();
            int idx = 0;
            while (!ts.IsAtEnd)
            {
                if (hasParens && ts.Match(ErbTokenKind.CloseParen))
                {
                    break;
                }

                if (ts.Current.Kind == ErbTokenKind.Comma)
                {
                    args.Add(null);
                    ts.Advance();
                    idx++;
                    continue;
                }

                bool expectsRef = targetFn is not null
                    && idx < targetFn.Parameters.Count
                    && targetFn.Parameters[idx].TargetVariable.Variable.IsByRef;

                if (expectsRef)
                {
                    VariableAccessExpr? refArg = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                    args.Add(refArg);
                }
                else
                {
                    VariableValueKind? expectedParamKind = targetFn is not null && idx < targetFn.Parameters.Count
                        ? targetFn.Parameters[idx].TargetVariable.Variable.ValueKind
                        : null;
                    args.Add(_exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics, stopAtComma: true, expectedValueKind: expectedParamKind));
                }

                idx++;
                if (hasParens && ts.Match(ErbTokenKind.CloseParen))
                {
                    break;
                }

                if (!ts.Match(ErbTokenKind.Comma))
                {
                    break;
                }
            }

            return ValidateStaticCallArguments(args.ToImmutable(), targetFn, callSpan);
        }

        private ImmutableArray<ExprNode?> ValidateStaticCallArguments(
            ImmutableArray<ExprNode?> args,
            UserFunctionSymbol? targetFn,
            SourceSpan callSpan)
        {
            if (targetFn is null || targetFn.Parameters.Count == 0)
            {
                return args;
            }

            if (args.Length > targetFn.Parameters.Count)
            {
                _diagnostics.ReportError(
                    "ERA1621",
                    $"Too many arguments ({args.Length}) passed to '@{targetFn.Name}' (expects at most {targetFn.Parameters.Count}).",
                    callSpan,
                    _fn.FilePath,
                    null,
                    [targetFn.Name, args.Length.ToString(), targetFn.Parameters.Count.ToString()]);
                return args;
            }

            ImmutableArray<ExprNode?>.Builder? rewritten = null;

            for (int i = 0; i < targetFn.Parameters.Count; i++)
            {
                ParsedFunctionParameter formal = targetFn.Parameters[i];
                ResolvedVariable fv = formal.TargetVariable.Variable;
                ExprNode? actual = i < args.Length ? args[i] : null;

                if (actual is null)
                {
                    if (fv.IsByRef)
                    {
                        _diagnostics.ReportError(
                            "ERA1622",
                            $"By-reference argument #{i + 1} ('{fv.Name}') to '@{targetFn.Name}' cannot be omitted.",
                            callSpan,
                            _fn.FilePath,
                            null,
                            [targetFn.Name, (i + 1).ToString(), fv.Name]);
                    }
                    else if (!formal.HasExplicitDefault && !_options.CompatiFuncArgOptional)
                    {
                        _diagnostics.ReportError(
                            "ERA1623",
                            $"Argument #{i + 1} ('{fv.Name}') to '@{targetFn.Name}' cannot be omitted without a default value.",
                            callSpan,
                            _fn.FilePath,
                            null,
                            [targetFn.Name, (i + 1).ToString(), fv.Name]);
                    }

                    continue;
                }

                if (fv.IsByRef)
                {
                    if (actual is not VariableAccessExpr va || va.ValueKind != fv.ValueKind)
                    {
                        _diagnostics.ReportError(
                            "ERA1624",
                            $"By-reference argument #{i + 1} to '@{targetFn.Name}' must be a writable {fv.ValueKind} array variable.",
                            actual.Span,
                            _fn.FilePath,
                            null,
                            [targetFn.Name, (i + 1).ToString(), fv.ValueKind.ToString()]);
                    }
                    else if (va.Variable.ArrayRank != fv.ArrayRank)
                    {
                        _diagnostics.ReportError(
                            "ERA1440",
                            $"By-reference argument {i + 1} type/dimension ({va.Variable.ValueKind} {va.Variable.ArrayRank}D) does not match parameter '{fv.Name}' ({fv.ValueKind} {fv.ArrayRank}D).",
                            actual.Span,
                            _fn.FilePath,
                            null,
                            [(i + 1).ToString(), va.Variable.ValueKind.ToString(), va.Variable.ArrayRank.ToString(), fv.Name, fv.ValueKind.ToString(), fv.ArrayRank.ToString()]);
                    }

                    continue;
                }

                if (actual.ValueKind != fv.ValueKind)
                {
                    if (_options.SkiaRealNumericProfile && fv.ValueKind == VariableValueKind.Real && actual.ValueKind == VariableValueKind.Int)
                    {
                        rewritten ??= args.ToBuilder();
                        rewritten[i] = ExpressionParser.PromoteToReal(actual);
                        continue;
                    }

                    if (_options.SkiaRealNumericProfile && fv.ValueKind == VariableValueKind.Int && actual.ValueKind == VariableValueKind.Real)
                    {
                        rewritten ??= args.ToBuilder();
                        rewritten[i] = ExpressionParser.TruncateToInt(actual);
                        continue;
                    }

                    if (fv.ValueKind == VariableValueKind.Str
                        && (actual.ValueKind == VariableValueKind.Int
                            || (actual.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile))
                        && _options.CompatiFuncArgAutoConvert)
                    {
                        ExprNode convertedArg;
                        if (actual is IntLiteralExpr constInt)
                        {
                            convertedArg = new StrLiteralExpr(constInt.Value.ToString(CultureInfo.InvariantCulture), actual.Span);
                        }
                        else if (actual is RealLiteralExpr constReal)
                        {
                            convertedArg = new StrLiteralExpr(constReal.Value.ToString(CultureInfo.InvariantCulture), actual.Span);
                        }
                        else
                        {
                            BuiltinMethodCatalog.TryGet("TOSTR", ignoreCase: true, out BuiltinMethodSpec? toStrSpec);
                            convertedArg = new BuiltinMethodCallExpr(toStrSpec!, [actual], actual.Span);
                        }

                        rewritten ??= args.ToBuilder();
                        rewritten[i] = convertedArg;
                        continue;
                    }

                    _diagnostics.ReportError(
                        "ERA1625",
                        $"Argument #{i + 1} to '@{targetFn.Name}' has type {actual.ValueKind}, expected {fv.ValueKind}.",
                        actual.Span,
                        _fn.FilePath,
                        null,
                        [targetFn.Name, (i + 1).ToString(), actual.ValueKind.ToString(), fv.ValueKind.ToString()]);
                }
            }

            return rewritten is not null ? rewritten.MoveToImmutable() : args;
        }

        private void StoreIntoResult0(ushort srcIntReg)
        {
            if (_symbols.TryResolveVariable("RESULT", null, null, out ResolvedVariable? resVar) && resVar is not null)
            {
                ushort zero = _emitter.AllocateIntReg();
                _emitter.EmitLoadIntLiteral(zero, 0L);
                _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, srcIntReg, zero, resVar.SlotId));
            }
        }

        private void StoreIntoResultF0(ushort srcRealReg)
        {
            if (_symbols.TryResolveVariable("RESULTF", null, null, out ResolvedVariable? resVar) && resVar is not null)
            {
                ushort zero = _emitter.AllocateIntReg();
                _emitter.EmitLoadIntLiteral(zero, 0L);
                _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, srcRealReg, zero, resVar.SlotId));
            }
        }

        private void StoreIntoResults0(ushort srcStrReg)
        {
            if (_symbols.TryResolveVariable("RESULTS", null, null, out ResolvedVariable? resVar) && resVar is not null)
            {
                ushort zero = _emitter.AllocateIntReg();
                _emitter.EmitLoadIntLiteral(zero, 0L);
                _module.Emit(Instruction.Reg2(OpCode.StoreStaticStr1D, srcStrReg, zero, resVar.SlotId));
            }
        }

        private ReadOnlySpan<char> StripComment(ReadOnlySpan<char> span) =>
            StripTrailingCommentOutsideQuotes(
                span,
                _options.EnableSpecialCommentPrefixes,
                _isDebugMode,
                _options.SystemAllowFullSpace);

        private static bool TrySplitCallTargetAndArgs(
            ReadOnlySpan<char> span,
            bool isForm,
            bool enableSpecialPrefixes,
            bool isDebugMode,
            bool allowFullSpace,
            out string rawTarget,
            out string rawArgs,
            out int argsOffset)
        {
            rawTarget = string.Empty;
            rawArgs = string.Empty;
            argsOffset = 0;

            if (!isForm)
            {
                span = StripTrailingCommentOutsideQuotes(span, enableSpecialPrefixes, isDebugMode, allowFullSpace);
            }

            ReadOnlySpan<char> trimmed = span.Trim();
            if (trimmed.IsEmpty)
            {
                return false;
            }

            int start = (!isForm && trimmed[0] == '@') ? 1 : 0;
            int i = start;
            int braceDepth = 0;
            bool inPercent = false;
            bool hitComment = false;

            while (i < trimmed.Length)
            {
                char c = trimmed[i];
                if (isForm)
                {
                    if (c == '\\' && i + 1 < trimmed.Length)
                    {
                        i += 2;
                        continue;
                    }

                    if ((braceDepth > 0 || inPercent) && TrySkipStringLiteral(trimmed, ref i))
                    {
                        continue;
                    }

                    if (c == '{') braceDepth++;
                    else if (c == '}' && braceDepth > 0) braceDepth--;
                    else if (c == '%') inPercent = !inPercent;

                    if (braceDepth > 0 || inPercent)
                    {
                        i++;
                        continue;
                    }

                    if (c == ';')
                    {
                        if (IsCommentStartAt(trimmed, i, enableSpecialPrefixes, isDebugMode))
                        {
                            hitComment = true;
                            break;
                        }

                        i += 3;
                        continue;
                    }
                }
                else if (TrySkipStringLiteral(trimmed, ref i))
                {
                    continue;
                }

                if (c is '(' or ',')
                {
                    break;
                }

                i++;
            }

            rawTarget = trimmed[start..i].Trim().ToString();
            if (rawTarget.StartsWith('@'))
            {
                rawTarget = rawTarget[1..].Trim();
            }

            rawArgs = !hitComment && i < trimmed.Length ? trimmed[i..].ToString() : string.Empty;
            argsOffset = i;
            return rawTarget.Length > 0;
        }

        private static string ExtractTargetIdentifier(ReadOnlySpan<char> span, char stripDollarOrAt)
        {
            ReadOnlySpan<char> s = span.Trim();
            if (!s.IsEmpty && s[0] == stripDollarOrAt)
            {
                s = s[1..].TrimStart();
            }

            int i = 0;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != ',' && s[i] != '(' && s[i] != ';')
            {
                i++;
            }

            return s[..i].ToString();
        }
    }
}
