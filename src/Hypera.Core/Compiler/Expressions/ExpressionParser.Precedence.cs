using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ExpressionParser
{
    private ExprNode ParseTernary(ref ParseContext ctx)
    {
        if (ctx.InSubscript)
        {
            return ParseUnary(ref ctx);
        }

        ExprNode cond = ParseLogical(ref ctx);
        if (!ShouldStop(ref ctx) && ctx.Stream.MatchOperator(OperatorKind.TernaryQuestion))
        {
            EnsureValueExpression(cond, ref ctx);
            if (cond is UserMethodCallExpr { TargetFunctionId: < 0, ValueKind: not VariableValueKind.Int } deferredCond)
            {
                cond = deferredCond with { ValueKind = VariableValueKind.Int };
            }

            if (cond.ValueKind == VariableValueKind.Real && _symbols.Options.SkiaRealNumericProfile)
            {
                cond = BuildRealTruthy(cond);
            }
            else if (cond.ValueKind != VariableValueKind.Int)
            {
                ctx.Diagnostics.ReportError("ERA1412", "Ternary '?' condition must be an integer expression.", cond.Span, ctx.FilePath);
            }

            ExprNode trueBranch = ParseTernary(ref ctx);
            if (!ctx.Stream.MatchOperator(OperatorKind.TernaryHash))
            {
                ctx.Diagnostics.ReportError("ERA1413", "Missing '#' separator in ternary 'cond ? trueExpr # falseExpr' expression.", ctx.Stream.Current.Span, ctx.FilePath);
                return trueBranch;
            }

            VariableValueKind? falseExpected = ctx.ExpectedValueKind
                ?? (trueBranch is not UserMethodCallExpr { TargetFunctionId: < 0 } ? trueBranch.ValueKind : null);
            ParseContext falseCtx = falseExpected == ctx.ExpectedValueKind
                ? ctx
                : ctx with { ExpectedValueKind = falseExpected };
            ExprNode falseBranch = ParseTernary(ref falseCtx);
            EnsureValueExpression(trueBranch, ref ctx);
            EnsureValueExpression(falseBranch, ref ctx);

            if (trueBranch.ValueKind != falseBranch.ValueKind)
            {
                if (trueBranch is UserMethodCallExpr { TargetFunctionId: < 0 } deferredTrue
                    && falseBranch is not UserMethodCallExpr { TargetFunctionId: < 0 })
                {
                    trueBranch = deferredTrue with { ValueKind = falseBranch.ValueKind };
                }
                else if (falseBranch is UserMethodCallExpr { TargetFunctionId: < 0 } deferredFalse
                    && trueBranch is not UserMethodCallExpr { TargetFunctionId: < 0 })
                {
                    falseBranch = deferredFalse with { ValueKind = trueBranch.ValueKind };
                }
                else if (_symbols.Options.SkiaRealNumericProfile
                    && trueBranch.ValueKind is VariableValueKind.Int or VariableValueKind.Real
                    && falseBranch.ValueKind is VariableValueKind.Int or VariableValueKind.Real)
                {
                    trueBranch = PromoteToReal(trueBranch);
                    falseBranch = PromoteToReal(falseBranch);
                }
            }

            if (trueBranch.ValueKind != falseBranch.ValueKind)
            {
                ctx.Diagnostics.ReportError(
                    "ERA1414",
                    $"Ternary branches have mismatched types ({trueBranch.ValueKind} vs {falseBranch.ValueKind}).",
                    falseBranch.Span,
                    ctx.FilePath,
                    null,
                    [trueBranch.ValueKind.ToString(), falseBranch.ValueKind.ToString()]);
            }

            if (cond is IntLiteralExpr constCond)
            {
                return constCond.Value != 0 ? trueBranch : falseBranch;
            }

            return new TernaryExpr(cond, trueBranch, falseBranch, trueBranch.ValueKind, MergeSpan(cond.Span, falseBranch.Span));
        }

        return cond;
    }

    private ExprNode ParseLogical(ref ParseContext ctx)
    {
        ExprNode left = ParseBitwiseOr(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
               && ctx.Stream.Current.Operator is OperatorKind.LogicalAnd or OperatorKind.LogicalNand
                   or OperatorKind.LogicalOr or OperatorKind.LogicalNor or OperatorKind.LogicalXor)
        {
            OperatorKind op = ctx.Stream.Advance().Operator;
            var rhsCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };
            ExprNode right = ParseBitwiseOr(ref rhsCtx);
            left = BuildBinary(op, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseBitwiseOr(ref ParseContext ctx)
    {
        ExprNode left = ParseBitwiseXor(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.MatchOperator(OperatorKind.BitOr))
        {
            var rhsCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };
            ExprNode right = ParseBitwiseXor(ref rhsCtx);
            left = BuildBinary(OperatorKind.BitOr, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseBitwiseXor(ref ParseContext ctx)
    {
        ExprNode left = ParseBitwiseAnd(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.MatchOperator(OperatorKind.BitXor))
        {
            var rhsCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };
            ExprNode right = ParseBitwiseAnd(ref rhsCtx);
            left = BuildBinary(OperatorKind.BitXor, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseBitwiseAnd(ref ParseContext ctx)
    {
        ExprNode left = ParseEquality(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.MatchOperator(OperatorKind.BitAnd))
        {
            var rhsCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };
            ExprNode right = ParseEquality(ref rhsCtx);
            left = BuildBinary(OperatorKind.BitAnd, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseEquality(ref ParseContext ctx)
    {
        ExprNode left = ParseRelational(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
               && ctx.Stream.Current.Operator is OperatorKind.Equal or OperatorKind.NotEqual)
        {
            OperatorKind op = ctx.Stream.Advance().Operator;
            var rhsCtx = ctx with { ExpectedValueKind = left.ValueKind };
            ExprNode right = ParseRelational(ref rhsCtx);
            left = BuildBinary(op, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseRelational(ref ParseContext ctx)
    {
        ExprNode left = ParseShift(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
               && ctx.Stream.Current.Operator is OperatorKind.Less or OperatorKind.LessEqual or OperatorKind.Greater or OperatorKind.GreaterEqual)
        {
            OperatorKind op = ctx.Stream.Advance().Operator;
            var rhsCtx = ctx with { ExpectedValueKind = left.ValueKind };
            ExprNode right = ParseShift(ref rhsCtx);
            left = BuildBinary(op, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseShift(ref ParseContext ctx)
    {
        ExprNode left = ParseAdditive(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
               && ctx.Stream.Current.Operator is OperatorKind.ShiftLeft or OperatorKind.ShiftRight)
        {
            OperatorKind op = ctx.Stream.Advance().Operator;
            var rhsCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };
            ExprNode right = ParseAdditive(ref rhsCtx);
            left = BuildBinary(op, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseAdditive(ref ParseContext ctx)
    {
        ExprNode left = ParseMultiplicative(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
               && ctx.Stream.Current.Operator is OperatorKind.Plus or OperatorKind.Minus)
        {
            OperatorKind op = ctx.Stream.Advance().Operator;
            var rhsCtx = ctx with { ExpectedValueKind = op == OperatorKind.Plus ? left.ValueKind : VariableValueKind.Int };
            ExprNode right = ParseMultiplicative(ref rhsCtx);
            left = BuildBinary(op, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseMultiplicative(ref ParseContext ctx)
    {
        ExprNode left = ParseUnary(ref ctx);
        while (!ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
               && ctx.Stream.Current.Operator is OperatorKind.Multiply or OperatorKind.Divide or OperatorKind.Modulo)
        {
            OperatorKind op = ctx.Stream.Advance().Operator;
            var rhsCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };
            ExprNode right = ParseUnary(ref rhsCtx);
            left = BuildBinary(op, left, right, ref ctx);
        }

        return left;
    }

    private ExprNode ParseUnary(ref ParseContext ctx)
    {
        if (!ctx.InSubscript && ctx.Stream.Current.Kind == ErbTokenKind.Operator
            && ctx.Stream.Current.Operator is OperatorKind.Plus or OperatorKind.Minus
                or OperatorKind.BitNot or OperatorKind.LogicalNot
                or OperatorKind.Increment or OperatorKind.Decrement)
        {
            ErbToken opTok = ctx.Stream.Advance();
            OperatorKind op = opTok.Operator;
            var intCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };

            if (op is OperatorKind.Increment or OperatorKind.Decrement)
            {
                ExprNode target = ParsePostfix(ref intCtx, allowPostfixIncDec: false);
                return BuildIncDec(op, target, isPostfix: false, opTok.Span, ref ctx);
            }

            ExprNode operand = ParseUnary(ref intCtx);
            EnsureValueExpression(operand, ref ctx);

            if (operand.ValueKind == VariableValueKind.Real && _symbols.Options.SkiaRealNumericProfile)
            {
                if (op == OperatorKind.Plus)
                {
                    return operand;
                }

                if (op == OperatorKind.Minus)
                {
                    return operand is RealLiteralExpr rLit
                        ? new RealLiteralExpr(-rLit.Value, MergeSpan(opTok.Span, operand.Span))
                        : new UnaryExpr(OperatorKind.Minus, operand, VariableValueKind.Real, MergeSpan(opTok.Span, operand.Span));
                }

                if (op == OperatorKind.LogicalNot)
                {
                    return operand is RealLiteralExpr rLit
                        ? new IntLiteralExpr(rLit.Value == 0.0 ? 1L : 0L, MergeSpan(opTok.Span, operand.Span))
                        : new UnaryExpr(OperatorKind.LogicalNot, operand, VariableValueKind.Int, MergeSpan(opTok.Span, operand.Span));
                }

                ctx.Diagnostics.ReportError("ERA1415", $"Unary operator '{op}' requires an integer operand.", opTok.Span, ctx.FilePath, null, [op.ToString()]);
                return new IntLiteralExpr(0, opTok.Span);
            }

            if (operand.ValueKind != VariableValueKind.Int)
            {
                ctx.Diagnostics.ReportError("ERA1415", $"Unary operator '{op}' requires an integer operand.", opTok.Span, ctx.FilePath, null, [op.ToString()]);
                return new IntLiteralExpr(0, opTok.Span);
            }

            if (operand is IntLiteralExpr lit)
            {
                long folded = op switch
                {
                    OperatorKind.Plus => lit.Value,
                    OperatorKind.Minus => unchecked(-lit.Value),
                    OperatorKind.BitNot => ~lit.Value,
                    OperatorKind.LogicalNot => lit.Value == 0 ? 1L : 0L,
                    _ => lit.Value,
                };
                return new IntLiteralExpr(folded, MergeSpan(opTok.Span, operand.Span));
            }

            if (op == OperatorKind.Plus)
            {
                return operand;
            }

            return new UnaryExpr(op, operand, VariableValueKind.Int, MergeSpan(opTok.Span, operand.Span));
        }

        // Handle signed literal inside array subscript (e.g., ARR:-1 is an error at runtime/compile, or A:(-1))
        if (ctx.InSubscript && ctx.Stream.Current.Kind == ErbTokenKind.Operator
            && ctx.Stream.Current.Operator is OperatorKind.Plus or OperatorKind.Minus)
        {
            ErbToken opTok = ctx.Stream.Advance();
            ExprNode prim = ParsePrimary(ref ctx);
            if (prim.ValueKind != VariableValueKind.Int)
            {
                ctx.Diagnostics.ReportError("ERA1415", $"Unary '{opTok.Operator}' requires an integer.", opTok.Span, ctx.FilePath, null, [opTok.Operator.ToString()]);
                return new IntLiteralExpr(0, opTok.Span);
            }

            if (prim is IntLiteralExpr lit)
            {
                return new IntLiteralExpr(opTok.Operator == OperatorKind.Minus ? -lit.Value : lit.Value, MergeSpan(opTok.Span, prim.Span));
            }

            return opTok.Operator == OperatorKind.Plus
                ? prim
                : new UnaryExpr(OperatorKind.Minus, prim, VariableValueKind.Int, MergeSpan(opTok.Span, prim.Span));
        }

        return ParsePostfix(ref ctx, allowPostfixIncDec: !ctx.InSubscript);
    }

    private ExprNode ParsePostfix(ref ParseContext ctx, bool allowPostfixIncDec)
    {
        ExprNode expr = ParsePrimary(ref ctx);

        if (allowPostfixIncDec && !ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
            && ctx.Stream.Current.Operator is OperatorKind.Increment or OperatorKind.Decrement)
        {
            ErbToken opTok = ctx.Stream.Advance();
            if (ctx.Stream.Current.Kind == ErbTokenKind.Operator
                && ctx.Stream.Current.Operator is OperatorKind.Increment or OperatorKind.Decrement)
            {
                ctx.Diagnostics.ReportError("ERA1416", "Chained '++'/'--' operators on the same expression are invalid.", ctx.Stream.Current.Span, ctx.FilePath);
                ctx.Stream.Advance();
            }

            return BuildIncDec(opTok.Operator, expr, isPostfix: true, MergeSpan(expr.Span, opTok.Span), ref ctx);
        }

        return expr;
    }

    private ExprNode ParsePrimary(ref ParseContext ctx)
    {
        ErbToken cur = ctx.Stream.Current;

        switch (cur.Kind)
        {
            case ErbTokenKind.IntegerLiteral:
                ctx.Stream.Advance();
                return new IntLiteralExpr(cur.IntValue, cur.Span);

            case ErbTokenKind.RealLiteral:
                ctx.Stream.Advance();
                return new RealLiteralExpr(BitConverter.Int64BitsToDouble(cur.IntValue), cur.Span);

            case ErbTokenKind.StringLiteral:
                ctx.Stream.Advance();
                return new StrLiteralExpr(cur.Text ?? string.Empty, cur.Span);

            case ErbTokenKind.FormStringLiteral:
            case ErbTokenKind.InlineYenAtForm:
                ctx.Stream.Advance();
                return _strFormParser.ParsePartsToExpression(
                    cur.FormParts,
                    cur.Span,
                    ctx.ActiveFunction,
                    ctx.FilePath,
                    ctx.Diagnostics,
                    ctx.OnUserFunctionReferenced,
                    ctx.OnMissingFunction);

            case ErbTokenKind.OpenParen:
                {
                    ErbToken open = ctx.Stream.Advance();
                    var innerCtx = ctx with
                    {
                        StopAtComma = false,
                        StopAtAssign = false,
                        AllowToKeyword = false,
                        StopAtPxSuffix = false,
                        InSubscript = false,
                        SubscriptVar = null,
                        SubscriptDimension = 0,
                    };
                    if (innerCtx.Stream.Match(ErbTokenKind.CloseParen))
                    {
                        ctx.Diagnostics.ReportError("ERA1417", "Empty parentheses '()' are not a valid expression.", open.Span, ctx.FilePath);
                        return new IntLiteralExpr(0, open.Span);
                    }

                    ExprNode inner = ParseTernary(ref innerCtx);
                    if (!ctx.Stream.Match(ErbTokenKind.CloseParen))
                    {
                        ctx.Diagnostics.ReportError("ERA1418", "Missing closing parenthesis ')'.", ctx.Stream.Current.Span, ctx.FilePath);
                    }

                    return inner;
                }

            case ErbTokenKind.Identifier:
                return ParseIdentifierPrimary(ref ctx);

            default:
                string curTokText = cur.Text ?? cur.Kind.ToString();
                ctx.Diagnostics.ReportError(
                    "ERA1419",
                    $"Expected an expression, but found '{curTokText}'.",
                    cur.Span,
                    ctx.FilePath,
                    null,
                    [curTokText]);
                if (!ctx.Stream.IsAtEnd && !ShouldStop(ref ctx))
                {
                    ctx.Stream.Advance();
                }

                return new IntLiteralExpr(0, cur.Span);
        }
    }

    private ExprNode ParseIdentifierPrimary(ref ParseContext ctx)
    {
        ErbToken idTok = ctx.Stream.Advance();
        string name = idTok.Text ?? string.Empty;
        StringComparison cmp = _symbols.Options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (name.Equals("IS", cmp))
        {
            ctx.Diagnostics.ReportError("ERA1420", "Reserved keyword 'IS' is only valid immediately after 'CASE'.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        if (name.Equals("TO", cmp))
        {
            ctx.Diagnostics.ReportError("ERA1421", "Unexpected reserved keyword 'TO' in expression.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        if (ctx.Stream.Match(ErbTokenKind.Dot))
        {
            ctx.Diagnostics.ReportError("ERA1422", "Namespace member access '.' is not supported.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        if (ctx.Stream.Match(ErbTokenKind.OpenBracket))
        {
            ctx.Diagnostics.ReportError("ERA1423", "Bracketed function call 'FUNC[...]' is not supported in expressions.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        // Method or #FUNCTION/#FUNCTIONS invocation: IDENT(...)
        if (ctx.Stream.Match(ErbTokenKind.OpenParen))
        {
            if (ctx.InSubscript)
            {
                // Function calls without parentheses cannot appear in subscripts, EXCEPT IDENT(...) IS valid in Emuera!
                // Note: In upstream ReduceIdentifier, '(' comes BEFORE varCode check, so ABL:MAX(0, 1) IS valid!
            }

            ImmutableArray<ExprNode?> rawArgs = ParseArgumentList(
                ctx.Stream,
                ErbTokenKind.CloseParen,
                ctx.ActiveFunction,
                ctx.FilePath,
                ctx.Diagnostics,
                ctx.OnUserFunctionReferenced,
                expectedValueKind: null,
                onMissingFunction: ctx.OnMissingFunction);
            SourceSpan callSpan = MergeSpan(idTok.Span, ctx.Stream.Position > 0 ? ctx.Stream.Peek(-1).Span : idTok.Span);
            return BindFunctionOrMethodCall(name, rawArgs, callSpan, ref ctx);
        }

        // Check for scoped variable qualifier: LOCAL@OTHER_FUNC
        string? explicitSubFunc = null;
        SourceSpan endSpan = idTok.Span;
        if (ctx.Stream.Match(ErbTokenKind.At))
        {
            if (ctx.Stream.Current.Kind != ErbTokenKind.Identifier || string.IsNullOrEmpty(ctx.Stream.Current.Text))
            {
                ctx.Diagnostics.ReportError("ERA1424", $"Expected function name after '{name}@'.", ctx.Stream.Current.Span, ctx.FilePath, null, [name]);
                return new IntLiteralExpr(0, idTok.Span);
            }

            ErbToken subTok = ctx.Stream.Advance();
            explicitSubFunc = subTok.Text;
            endSpan = subTok.Span;
        }

        if (_symbols.TryResolveVariable(name, explicitSubFunc, ctx.ActiveFunction, out ResolvedVariable? variable)
            && variable is not null)
        {
            return ParseVariableSubscriptsAndFold(variable, idTok.Span, endSpan, ref ctx);
        }

        if (explicitSubFunc is not null)
        {
            ctx.Diagnostics.ReportError(
                "ERA1425",
                $"Cannot resolve scoped variable '{name}@{explicitSubFunc}' (target function or static variable not found).",
                MergeSpan(idTok.Span, endSpan),
                ctx.FilePath,
                null,
                [name, explicitSubFunc]);
            SourceSpan errEnd = ConsumeUnknownSubscripts(endSpan, ref ctx);
            return new IntLiteralExpr(0, MergeSpan(idTok.Span, errEnd));
        }

        // Inside an array subscript (e.g. TALENT:小悪魔, ABL:TARGET:技巧, MY_ARR:HP), defer CSV / ERD keyword
        // resolution until ParseVariableSubscriptsAndFold has determined the final dimension index
        // (e.g. 1-arg 1D character variable 'TALENT:小悪魔' prepends implicit TARGET -> final dimIndex = 1).
        if (ctx.InSubscript)
        {
            if (ctx.SubscriptVar is not null)
            {
                return new StrLiteralExpr(name, idTok.Span)
                {
                    IsBareSubscriptIdentifier = true,
                };
            }

            // Inside a recovered subscript of an already-unknown variable: consume bare keyword silently.
            return new IntLiteralExpr(0, idTok.Span);
        }

        ctx.Diagnostics.ReportError("ERA1426", $"Unknown variable or identifier '{name}'.", idTok.Span, ctx.FilePath, null, [name]);
        SourceSpan recoveryEnd = ConsumeUnknownSubscripts(idTok.Span, ref ctx);
        return new IntLiteralExpr(0, MergeSpan(idTok.Span, recoveryEnd));
    }
}
