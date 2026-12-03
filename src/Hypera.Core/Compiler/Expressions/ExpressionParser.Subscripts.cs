using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ExpressionParser
{
    private SourceSpan ConsumeUnknownSubscripts(SourceSpan startSpan, ref ParseContext ctx)
    {
        SourceSpan endSpan = startSpan;
        if (ctx.InSubscript)
        {
            return endSpan;
        }

        // Recover by consuming any trailing ':subscript' chain on an unknown variable
        // so ':' does not leak into enclosing parenthesized subscripts or outer statements.
        while (ctx.Stream.Match(ErbTokenKind.Colon))
        {
            var subCtx = ctx with
            {
                InSubscript = true,
                SubscriptVar = null,
                SubscriptDimension = 0,
                ExpectedValueKind = VariableValueKind.Int,
            };
            ExprNode discardedSub = ParseUnary(ref subCtx);
            endSpan = discardedSub.Span;
        }

        return endSpan;
    }

    private ExprNode ParseVariableSubscriptsAndFold(
        ResolvedVariable variable,
        SourceSpan startSpan,
        SourceSpan currentEndSpan,
        ref ParseContext ctx)
    {
        var rawSubs = new List<ExprNode>(3);

        // In Emuera, a bare variable inside another variable's ':subscript' (without parentheses) does NOT consume following ':'!
        if (!ctx.InSubscript)
        {
            int dim = 0;
            while (ctx.Stream.Match(ErbTokenKind.Colon))
            {
                if (dim >= 3)
                {
                    ctx.Diagnostics.ReportError(
                        "ERA1427",
                        $"Too many subscripts on variable '{variable.Name}' (maximum 3).",
                        ctx.Stream.Current.Span,
                        ctx.FilePath,
                        null,
                        [variable.Name]);
                    break;
                }

                var subCtx = ctx with
                {
                    InSubscript = true,
                    SubscriptVar = variable,
                    SubscriptDimension = dim,
                    ExpectedValueKind = VariableValueKind.Int,
                };
                ExprNode subExpr = ParseUnary(ref subCtx);
                currentEndSpan = subExpr.Span;
                rawSubs.Add(subExpr);
                dim++;
            }
        }

        SourceSpan fullSpan = MergeSpan(startSpan, currentEndSpan);
        bool hasNoExplicitSubs = rawSubs.Count == 0;
        var finalSubs = new List<ExprNode>(3);

        if (variable.IsCharaData)
        {
            if (variable.ArrayRank == 2)
            {
                if (hasNoExplicitSubs)
                {
                    return new VariableAccessExpr(variable, [], IsBareArrayReference: true, fullSpan);
                }

                if (rawSubs.Count != 3)
                {
                    ctx.Diagnostics.ReportError("ERA1428", $"2D character variable '{variable.Name}' requires all 3 subscripts (chara:dim1:dim2).", fullSpan, ctx.FilePath, null, [variable.Name], "diag.ERA1428.2d");
                    while (rawSubs.Count < 3) rawSubs.Add(new IntLiteralExpr(0, fullSpan));
                }

                for (int i = 0; i < 3; i++)
                {
                    finalSubs.Add(ConvertSubscriptExpr(variable, i, rawSubs[i], ref ctx));
                }
            }
            else if (variable.ArrayRank == 1)
            {
                if (rawSubs.Count > 2)
                {
                    ctx.Diagnostics.ReportError("ERA1428", $"1D character variable '{variable.Name}' accepts at most 2 subscripts (chara:index).", fullSpan, ctx.FilePath, null, [variable.Name], "diag.ERA1428.1d");
                }

                if (hasNoExplicitSubs && _symbols.Options.SystemNoTarget)
                {
                    return new VariableAccessExpr(variable, [], IsBareArrayReference: true, fullSpan);
                }

                if (rawSubs.Count <= 1)
                {
                    if (_symbols.Options.SystemNoTarget)
                    {
                        ctx.Diagnostics.ReportError("ERA1429", $"Character variable '{variable.Name}' requires an explicit character index when SystemNoTarget is enabled.", fullSpan, ctx.FilePath, null, [variable.Name]);
                    }

                    ExprNode targetZero = BuildImplicitTargetExpr(fullSpan);
                    ExprNode elemSub = rawSubs.Count == 1
                        ? ConvertSubscriptExpr(variable, 1, rawSubs[0], ref ctx)
                        : new IntLiteralExpr(0, fullSpan);
                    finalSubs.Add(targetZero);
                    finalSubs.Add(elemSub);
                }
                else
                {
                    finalSubs.Add(ConvertSubscriptExpr(variable, 0, rawSubs[0], ref ctx));
                    finalSubs.Add(ConvertSubscriptExpr(variable, 1, rawSubs[1], ref ctx));
                }
            }
            else // Chara 0D (NAME, CALLNAME, NO, ISASSI)
            {
                if (rawSubs.Count > 1)
                {
                    ctx.Diagnostics.ReportError("ERA1428", $"Character variable '{variable.Name}' accepts at most 1 subscript (charaIndex).", fullSpan, ctx.FilePath, null, [variable.Name], "diag.ERA1428.0d");
                }

                if (hasNoExplicitSubs && _symbols.Options.SystemNoTarget)
                {
                    return new VariableAccessExpr(variable, [], IsBareArrayReference: true, fullSpan);
                }

                ExprNode charaSub = rawSubs.Count == 1
                    ? ConvertSubscriptExpr(variable, 0, rawSubs[0], ref ctx)
                    : BuildImplicitTargetExpr(fullSpan);
                finalSubs.Add(charaSub);
            }
        }
        else if (variable.ArrayRank == 3)
        {
            if (hasNoExplicitSubs)
            {
                return new VariableAccessExpr(variable, [], IsBareArrayReference: true, fullSpan);
            }

            if (rawSubs.Count != 3)
            {
                ctx.Diagnostics.ReportError("ERA1430", $"3D array variable '{variable.Name}' requires 3 subscripts.", fullSpan, ctx.FilePath, null, [variable.Name], "diag.ERA1430.3d");
                while (rawSubs.Count < 3) rawSubs.Add(new IntLiteralExpr(0, fullSpan));
            }

            for (int i = 0; i < 3; i++) finalSubs.Add(ConvertSubscriptExpr(variable, i, rawSubs[i], ref ctx));
        }
        else if (variable.ArrayRank == 2)
        {
            if (hasNoExplicitSubs)
            {
                return new VariableAccessExpr(variable, [], IsBareArrayReference: true, fullSpan);
            }

            if (rawSubs.Count != 2)
            {
                ctx.Diagnostics.ReportError("ERA1430", $"2D array variable '{variable.Name}' requires 2 subscripts.", fullSpan, ctx.FilePath, null, [variable.Name], "diag.ERA1430.2d");
                while (rawSubs.Count < 2) rawSubs.Add(new IntLiteralExpr(0, fullSpan));
            }

            for (int i = 0; i < 2; i++) finalSubs.Add(ConvertSubscriptExpr(variable, i, rawSubs[i], ref ctx));
        }
        else if (variable.ArrayRank == 1)
        {
            if (rawSubs.Count > 1)
            {
                ctx.Diagnostics.ReportError("ERA1430", $"1D variable '{variable.Name}' accepts at most 1 subscript.", fullSpan, ctx.FilePath, null, [variable.Name], "diag.ERA1430.1d");
            }

            bool isRand = variable.IsCalc && variable.Name.Equals("RAND", StringComparison.OrdinalIgnoreCase);
            if (hasNoExplicitSubs)
            {
                if (isRand && !_symbols.Options.CompatiRAND)
                {
                    ctx.Diagnostics.ReportError("ERA1431", "RAND requires a positive upper-bound argument (RAND:X).", fullSpan, ctx.FilePath);
                }

                finalSubs.Add(new IntLiteralExpr(0, fullSpan));
            }
            else
            {
                ExprNode s0 = ConvertSubscriptExpr(variable, 0, rawSubs[0], ref ctx);
                if (isRand && !_symbols.Options.CompatiRAND && s0 is IntLiteralExpr { Value: <= 0 })
                {
                    ctx.Diagnostics.ReportError("ERA1432", "RAND argument must be greater than 0 when CompatiRAND is disabled.", s0.Span, ctx.FilePath);
                }

                finalSubs.Add(s0);
            }
        }
        else // Scalar 0D
        {
            if (rawSubs.Count > 0)
            {
                ctx.Diagnostics.ReportError("ERA1433", $"0D variable '{variable.Name}' does not accept subscripts.", fullSpan, ctx.FilePath, null, [variable.Name]);
            }
        }

        // Compile-time constant folding for #DIM CONST / __INT_MAX__ / __INT_MIN__ when NOT bare-array ref
        if (variable.IsCalc && finalSubs.Count == 0)
        {
            if (variable.Name.Equals("__INT_MAX__", StringComparison.OrdinalIgnoreCase))
            {
                return new IntLiteralExpr(long.MaxValue, fullSpan);
            }

            if (variable.Name.Equals("__INT_MIN__", StringComparison.OrdinalIgnoreCase))
            {
                return new IntLiteralExpr(long.MinValue, fullSpan);
            }
        }

        if (variable.Scope == VariableScopeKind.Constant && variable.IsConst && !variable.IsCalc)
        {
            // Fold scalar / single-element #DIM(S) CONST (Dimensions[0] == 1) to a literal for value positions,
            // while retaining ConstArraySource when bare so read-only array methods (e.g. FINDELEMENT / MATCH)
            // still receive a VariableAccessExpr reference.
            int constLen = variable.Dimensions.Length > 0 ? variable.Dimensions[0] : 1;
            if (constLen == 1 && (!hasNoExplicitSubs || finalSubs.Count <= 1))
            {
                var constSource = new VariableAccessExpr(variable, [.. finalSubs], IsBareArrayReference: hasNoExplicitSubs, fullSpan);

                if (variable.ValueKind == VariableValueKind.Int && variable.DefaultIntValues.Length == 1)
                {
                    return new IntLiteralExpr(variable.DefaultIntValues[0], fullSpan)
                    {
                        ConstArraySource = constSource,
                    };
                }

                if (variable.ValueKind == VariableValueKind.Real && variable.DefaultIntValues.Length == 1)
                {
                    return new RealLiteralExpr(BitConverter.Int64BitsToDouble(variable.DefaultIntValues[0]), fullSpan)
                    {
                        ConstArraySource = constSource,
                    };
                }

                if (variable.ValueKind == VariableValueKind.Str && variable.DefaultStrValues.Length == 1)
                {
                    return new StrLiteralExpr(variable.DefaultStrValues[0], fullSpan)
                    {
                        ConstArraySource = constSource,
                    };
                }
            }
            else if (!hasNoExplicitSubs && finalSubs is [IntLiteralExpr constIdx])
            {
                var constSource = new VariableAccessExpr(variable, [.. finalSubs], IsBareArrayReference: false, fullSpan);

                if (variable.ValueKind == VariableValueKind.Int && (ulong)constIdx.Value < (ulong)variable.DefaultIntValues.Length)
                {
                    return new IntLiteralExpr(variable.DefaultIntValues[(int)constIdx.Value], fullSpan)
                    {
                        ConstArraySource = constSource,
                    };
                }

                if (variable.ValueKind == VariableValueKind.Real && (ulong)constIdx.Value < (ulong)variable.DefaultIntValues.Length)
                {
                    return new RealLiteralExpr(BitConverter.Int64BitsToDouble(variable.DefaultIntValues[(int)constIdx.Value]), fullSpan)
                    {
                        ConstArraySource = constSource,
                    };
                }

                if (variable.ValueKind == VariableValueKind.Str && (ulong)constIdx.Value < (ulong)variable.DefaultStrValues.Length)
                {
                    return new StrLiteralExpr(variable.DefaultStrValues[(int)constIdx.Value], fullSpan)
                    {
                        ConstArraySource = constSource,
                    };
                }
            }
        }

        return new VariableAccessExpr(variable, [.. finalSubs], IsBareArrayReference: hasNoExplicitSubs, fullSpan);
    }

    private ExprNode ConvertSubscriptExpr(ResolvedVariable variable, int dimIndex, ExprNode sub, ref ParseContext ctx)
    {
        EnsureValueExpression(sub, ref ctx);
        if (sub.ValueKind == VariableValueKind.Int)
        {
            return sub;
        }

        if (sub.ValueKind == VariableValueKind.Real && _symbols.Options.SkiaRealNumericProfile)
        {
            return TruncateToInt(sub);
        }

        // String / bare-identifier subscript: resolve at compile time via KeywordResolver using the final dimIndex,
        // else runtime KeywordSubscriptExpr for dynamic string expressions.
        if (sub is StrLiteralExpr constKey)
        {
            // Dimension 0 of a character variable is always the runtime character index (0..CHARANUM-1),
            // never a CSV *Name / ERD / Chara*.csv keyword.
            bool allowKeywordLookup = !(variable.IsCharaData && dimIndex == 0);
            if (allowKeywordLookup
                && _symbols.External.KeywordResolver is not null
                && _symbols.External.KeywordResolver(variable.Name, dimIndex, constKey.Value, out long idx))
            {
                return new IntLiteralExpr(idx, sub.Span);
            }

            if (constKey.IsBareSubscriptIdentifier)
            {
                ctx.Diagnostics.ReportError(
                    "ERA1426",
                    $"Unknown variable or identifier '{constKey.Value}'.",
                    sub.Span,
                    ctx.FilePath,
                    null,
                    [constKey.Value]);
            }
            else
            {
                ctx.Diagnostics.ReportError(
                    "ERA1434",
                    $"Keyword '{constKey.Value}' is not defined for variable '{variable.Name}' dimension {dimIndex}.",
                    sub.Span,
                    ctx.FilePath,
                    null,
                    [constKey.Value, variable.Name, dimIndex.ToString()]);
            }

            return new IntLiteralExpr(0, sub.Span);
        }

        return new KeywordSubscriptExpr(variable.Name, dimIndex, sub, sub.Span);
    }
}
