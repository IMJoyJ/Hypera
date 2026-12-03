using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private void ParseFunctionParameters(
        ParsedFunctionUnit unit,
        SymbolTable symbols,
        ErbLexer lexer,
        ExpressionParser exprParser,
        CompileTimeConstantFolder constantFolder,
        DiagnosticBag diagnostics)
    {
        UserFunctionSymbol fn = unit.Symbol;
        string rawTail = unit.RawArgsTail;
        if (string.IsNullOrWhiteSpace(rawTail))
        {
            return;
        }

        SourceSpan span = unit.HeaderLine.CreateSpan(0, unit.HeaderLine.Text.Length);
        if (fn.IsEvent)
        {
            diagnostics.ReportError(
                "ERA1530",
                $"Event function '@{fn.Name}' cannot declare formal parameters.",
                span,
                fn.FilePath,
                null,
                [fn.Name]);
            return;
        }

        ImmutableArray<ErbToken> tokens = lexer.Tokenize(
            rawTail,
            unit.HeaderLine.FileId,
            fn.FilePath,
            unit.HeaderLine.LineNo,
            unit.HeaderLine.StartColumn,
            diagnostics,
            LexModeFlags.AllowAssignment);

        var stream = new TokenStream(tokens, span);
        if (stream.IsAtEnd)
        {
            return;
        }

        bool parenthesized = false;
        if (stream.Match(ErbTokenKind.OpenParen))
        {
            parenthesized = true;
            if (stream.Match(ErbTokenKind.CloseParen))
            {
                if (!stream.IsAtEnd)
                {
                    diagnostics.ReportError("ERA1531", $"Unexpected tokens after ')' in '@{fn.Name}'.", stream.Current.Span, fn.FilePath, null, [fn.Name]);
                }

                return;
            }
        }
        else if (!stream.Match(ErbTokenKind.Comma))
        {
            diagnostics.ReportError(
                "ERA1532",
                $"Invalid parameter list syntax in '@{fn.Name}': expected '(' or ','.",
                stream.Current.Span,
                fn.FilePath,
                null,
                [fn.Name]);
            return;
        }

        int autoArgIdx = 0;
        int autoArgsIdx = 0;
        int autoArgfIdx = 0;
        StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        while (!stream.IsAtEnd)
        {
            if (parenthesized && stream.Match(ErbTokenKind.CloseParen))
            {
                break;
            }

            // Support inline REF and Skia-profile FLOAT/INT/STR parameter modifiers
            // (e.g. @FOO(REF ARR), @FOO(FLOAT X = 1.5), @FOO(FLOAT REF ARR)).
            bool inlineRef = false;
            VariableValueKind? inlineTypeMod = null;
            while (stream.Current.Kind == ErbTokenKind.Identifier && stream.Current.Text is { } modTok)
            {
                if (modTok.Equals("REF", cmp))
                {
                    inlineRef = true;
                    stream.Advance();
                    continue;
                }

                if (_options.SkiaRealNumericProfile && stream.Peek(1).Kind == ErbTokenKind.Identifier)
                {
                    if (modTok.Equals("FLOAT", cmp))
                    {
                        inlineTypeMod = VariableValueKind.Real;
                        stream.Advance();
                        continue;
                    }

                    if (modTok.Equals("INT", cmp))
                    {
                        inlineTypeMod = VariableValueKind.Int;
                        stream.Advance();
                        continue;
                    }

                    if (modTok.Equals("STR", cmp))
                    {
                        inlineTypeMod = VariableValueKind.Str;
                        stream.Advance();
                        continue;
                    }
                }

                break;
            }

            if ((inlineRef || inlineTypeMod.HasValue)
                && stream.Current.Kind == ErbTokenKind.Identifier
                && stream.Current.Text is { } modVarName
                && !fn.PrivateVariables.ContainsKey(modVarName)
                && !symbols.IsReservedKeyword(modVarName)
                && !symbols.IsFunctionLocalBuiltinName(modVarName))
            {
                VariableValueKind modKind = inlineTypeMod ?? VariableValueKind.Int;
                fn.PrivateVariables[modVarName] = new ResolvedVariable
                {
                    SlotId = -1,
                    Name = modVarName,
                    ValueKind = modKind,
                    Scope = inlineRef ? VariableScopeKind.Reference : VariableScopeKind.FunctionDynamic,
                    ArrayRank = 1,
                    Dimensions = inlineRef ? [0] : [1],
                    IsByRef = inlineRef,
                    OwnerFunctionName = fn.Name,
                };
            }

            bool wasBareArg = false;
            if (stream.Current.Kind == ErbTokenKind.Identifier
                && stream.Current.Text is { } pTokName
                && (pTokName.Equals("ARG", cmp)
                    || pTokName.Equals("ARGS", cmp)
                    || (_options.SkiaRealNumericProfile && pTokName.Equals("ARGF", cmp)))
                && stream.Peek(1).Kind != ErbTokenKind.Colon)
            {
                wasBareArg = true;
            }

            VariableAccessExpr? paramVar = exprParser.ParseVariableLValue(
                stream,
                fn,
                fn.FilePath,
                diagnostics,
                requireWritable: false);

            if (paramVar is null)
            {
                // Recover to the next top-level ',' or ')' so subsequent parameters still parse cleanly.
                int parenDepth = 0;
                while (!stream.IsAtEnd)
                {
                    if (stream.Current.Kind == ErbTokenKind.OpenParen)
                    {
                        parenDepth++;
                        stream.Advance();
                    }
                    else if (stream.Current.Kind == ErbTokenKind.CloseParen)
                    {
                        if (parenDepth == 0)
                        {
                            if (parenthesized)
                            {
                                stream.Advance();
                            }

                            break;
                        }

                        parenDepth--;
                        stream.Advance();
                    }
                    else if (parenDepth == 0 && stream.Current.Kind == ErbTokenKind.Comma)
                    {
                        stream.Advance();
                        break;
                    }
                    else
                    {
                        stream.Advance();
                    }
                }

                if (stream.IsAtEnd)
                {
                    break;
                }

                continue;
            }

            ResolvedVariable v = paramVar.Variable;
            if (!v.IsByRef && (v.IsConst || v.IsReadOnly || v.IsCalc || v.IsCharaData))
            {
                diagnostics.ReportError(
                    "ERA1533",
                    $"Variable '{v.Name}' cannot be used as a formal parameter in '@{fn.Name}'.",
                    paramVar.Span,
                    fn.FilePath,
                    null,
                    [v.Name, fn.Name]);
            }

            // Fold any compile-time constant expression subscripts on a formal parameter (e.g. ARG:MY_CONST, GRID:ROW:COL).
            if (!v.IsByRef && !wasBareArg && paramVar.Subscripts.Length > 0)
            {
                ImmutableArray<ExprNode>.Builder? foldedSubs = null;
                for (int sIdx = 0; sIdx < paramVar.Subscripts.Length; sIdx++)
                {
                    ExprNode subExpr = paramVar.Subscripts[sIdx];
                    if (subExpr is not IntLiteralExpr
                        && constantFolder.TryFoldInt(subExpr, out long foldedSub, out _, out _, fn, fn.FilePath, unit.HeaderLine.LineNo))
                    {
                        foldedSubs ??= paramVar.Subscripts.ToBuilder();
                        foldedSubs[sIdx] = new IntLiteralExpr(foldedSub, subExpr.Span);
                    }
                }

                if (foldedSubs is not null)
                {
                    paramVar = new VariableAccessExpr(
                        v,
                        foldedSubs.MoveToImmutable(),
                        paramVar.IsBareArrayReference,
                        paramVar.Span);
                }
            }

            bool isArg = ReferenceEquals(v, fn.ArgArray);
            bool isArgs = ReferenceEquals(v, fn.ArgsArray);
            bool isArgf = fn.ArgfArray is not null && ReferenceEquals(v, fn.ArgfArray);

            if (!v.IsByRef && (isArg || isArgs || isArgf))
            {
                if (wasBareArg)
                {
                    int subIdx = isArgs ? autoArgsIdx++ : isArgf ? autoArgfIdx++ : autoArgIdx++;
                    if (isArgs)
                    {
                        fn.MaxArgsIndexPlusOne = Math.Max(fn.MaxArgsIndexPlusOne, subIdx + 1);
                    }
                    else if (isArgf)
                    {
                        fn.MaxArgfIndexPlusOne = Math.Max(fn.MaxArgfIndexPlusOne, subIdx + 1);
                    }
                    else
                    {
                        fn.MaxArgIndexPlusOne = Math.Max(fn.MaxArgIndexPlusOne, subIdx + 1);
                    }

                    symbols.ResizeFunctionArgArrays(fn);
                    paramVar = new VariableAccessExpr(v, [new IntLiteralExpr(subIdx, paramVar.Span)], IsBareArrayReference: false, paramVar.Span);
                }
                else if (paramVar.Subscripts is [IntLiteralExpr subLit])
                {
                    int needed = (int)subLit.Value + 1;
                    if (isArgs)
                    {
                        fn.MaxArgsIndexPlusOne = Math.Max(fn.MaxArgsIndexPlusOne, needed);
                        autoArgsIdx = Math.Max(autoArgsIdx, needed);
                    }
                    else if (isArgf)
                    {
                        fn.MaxArgfIndexPlusOne = Math.Max(fn.MaxArgfIndexPlusOne, needed);
                        autoArgfIdx = Math.Max(autoArgfIdx, needed);
                    }
                    else
                    {
                        fn.MaxArgIndexPlusOne = Math.Max(fn.MaxArgIndexPlusOne, needed);
                        autoArgIdx = Math.Max(autoArgIdx, needed);
                    }

                    symbols.ResizeFunctionArgArrays(fn);
                }
                else
                {
                    diagnostics.ReportError(
                        "ERA1534",
                        $"Formal parameter '{v.Name}' in '@{fn.Name}' must have a constant subscript.",
                        paramVar.Span,
                        fn.FilePath,
                        null,
                        [v.Name, fn.Name]);
                }
            }
            else if (!v.IsByRef && paramVar.Subscripts.Length > 0)
            {
                for (int sIdx = 0; sIdx < paramVar.Subscripts.Length; sIdx++)
                {
                    if (paramVar.Subscripts[sIdx] is not IntLiteralExpr)
                    {
                        diagnostics.ReportError(
                            "ERA1534",
                            $"Formal parameter '{v.Name}' in '@{fn.Name}' must have a constant subscript.",
                            paramVar.Subscripts[sIdx].Span,
                            fn.FilePath,
                            null,
                            [v.Name, fn.Name]);
                        break;
                    }
                }
            }

            bool hasDefault = false;
            long defInt = 0;
            string defStr = string.Empty;

            if (stream.Current.Kind == ErbTokenKind.Operator
                && stream.Current.Operator is OperatorKind.Assign or OperatorKind.AssignStr)
            {
                ErbToken opTok = stream.Advance();
                if (v.IsByRef)
                {
                    diagnostics.ReportError(
                        "ERA1535",
                        $"By-reference parameter '{v.Name}' in '@{fn.Name}' cannot specify a default value.",
                        opTok.Span,
                        fn.FilePath,
                        null,
                        [v.Name, fn.Name]);
                }

                hasDefault = true;
                if (v.ValueKind == VariableValueKind.Str)
                {
                    ExprNode defExpr = exprParser.ParseExpression(stream, fn, fn.FilePath, diagnostics, stopAtComma: true);
                    if (constantFolder.TryFoldStr(defExpr, out string foldedStr, out SourceSpan failSpan, out string? failReason, fn, fn.FilePath, unit.HeaderLine.LineNo))
                    {
                        defStr = foldedStr;
                    }
                    else
                    {
                        string detail = string.IsNullOrEmpty(failReason) ? string.Empty : $" ({failReason})";
                        diagnostics.ReportError(
                            "ERA1536",
                            $"Default value for string parameter '{v.Name}' in '@{fn.Name}' must be a compile-time string constant{detail}.",
                            failSpan == default ? defExpr.Span : failSpan,
                            fn.FilePath,
                            null,
                            [v.Name, fn.Name],
                            "diag.ERA1536.str");
                    }
                }
                else if (v.ValueKind == VariableValueKind.Real)
                {
                    ExprNode defExpr = exprParser.ParseExpression(stream, fn, fn.FilePath, diagnostics, stopAtComma: true, expectedValueKind: VariableValueKind.Real);
                    if (constantFolder.TryFoldReal(defExpr, out double foldedReal, out SourceSpan failSpan, out string? failReason, fn, fn.FilePath, unit.HeaderLine.LineNo))
                    {
                        defInt = BitConverter.DoubleToInt64Bits(foldedReal);
                    }
                    else
                    {
                        string detail = string.IsNullOrEmpty(failReason) ? string.Empty : $" ({failReason})";
                        diagnostics.ReportError(
                            "ERA1536",
                            $"Default value for real parameter '{v.Name}' in '@{fn.Name}' must be a compile-time numeric constant{detail}.",
                            failSpan == default ? defExpr.Span : failSpan,
                            fn.FilePath,
                            null,
                            [v.Name, fn.Name],
                            "diag.ERA1536.int");
                    }
                }
                else
                {
                    ExprNode defExpr = exprParser.ParseExpression(stream, fn, fn.FilePath, diagnostics, stopAtComma: true);
                    if (constantFolder.TryFoldInt(defExpr, out long foldedInt, out SourceSpan failSpan, out string? failReason, fn, fn.FilePath, unit.HeaderLine.LineNo))
                    {
                        defInt = foldedInt;
                    }
                    else
                    {
                        string detail = string.IsNullOrEmpty(failReason) ? string.Empty : $" ({failReason})";
                        diagnostics.ReportError(
                            "ERA1536",
                            $"Default value for integer parameter '{v.Name}' in '@{fn.Name}' must be a compile-time integer constant{detail}.",
                            failSpan == default ? defExpr.Span : failSpan,
                            fn.FilePath,
                            null,
                            [v.Name, fn.Name],
                            "diag.ERA1536.int");
                    }
                }
            }

            // Upstream ErbLoader.cs:581-591: ARG, ARGS, and non-REF function-private #DIM/#DIMS
            // (both static and dynamic) implicitly default to 0 / "" even when CompatiFuncArgOptional=NO.
            // Global variables and LOCAL/LOCALS do NOT have an implicit default and require
            // CompatiFuncArgOptional=YES (leaving the target unmodified when omitted).
            bool isOwnPrivateDim = !v.IsByRef
                && fn.PrivateVariables.TryGetValue(v.Name, out ResolvedVariable? ownPriv)
                && ReferenceEquals(ownPriv, v)
                && v.Scope is VariableScopeKind.FunctionStatic or VariableScopeKind.FunctionDynamic;
            bool canHaveImplicitDefault = !v.IsByRef && (isArg || isArgs || isArgf || isOwnPrivateDim);
            if (!hasDefault && canHaveImplicitDefault)
            {
                hasDefault = true;
            }

            fn.Parameters.Add(new ParsedFunctionParameter(paramVar, hasDefault, defInt, defStr, paramVar.Span));

            if (parenthesized && stream.Match(ErbTokenKind.CloseParen))
            {
                break;
            }

            if (!stream.Match(ErbTokenKind.Comma))
            {
                if (!stream.IsAtEnd)
                {
                    string foundTok = stream.Current.Text ?? stream.Current.Kind.ToString();
                    diagnostics.ReportError(
                        "ERA1537",
                        $"Expected ',' or ')' after parameter '{v.Name}' in '@{fn.Name}', found '{foundTok}'.",
                        stream.Current.Span,
                        fn.FilePath,
                        null,
                        [v.Name, fn.Name, foundTok]);
                }

                break;
            }
        }
    }
}
