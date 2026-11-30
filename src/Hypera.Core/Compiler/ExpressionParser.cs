using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

/// <summary>
/// Full Emuera expression parser with exact operator precedence, constant folding,
/// variable subscript &amp; keyword resolution, <c>AllowFunctionOverloading</c> method binding,
/// <c>ref</c> array argument validation, and <c>SELECTCASE</c> clause parsing.
/// </summary>
public sealed class ExpressionParser
{
    private readonly SymbolTable _symbols;
    private readonly StrFormParser _strFormParser;

    public ExpressionParser(SymbolTable symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        _symbols = symbols;
        _strFormParser = new StrFormParser(symbols, this);
    }

    public StrFormParser StrFormParser => _strFormParser;

    internal Action<string, string, SourceSpan, ImmutableArray<string>>? MissingFunctionHandler { get; set; }

    internal bool AllowDeferredMissingFunctions { get; set; }

    internal static ExprNode PromoteToReal(ExprNode expr, SourceSpan? spanOverride = null)
    {
        SourceSpan span = spanOverride ?? expr.Span;
        if (expr.ValueKind == VariableValueKind.Real)
        {
            return expr;
        }

        if (expr is IntLiteralExpr il)
        {
            return new RealLiteralExpr((double)il.Value, span);
        }

        return new CastExpr(CastKind.IntToReal, expr, VariableValueKind.Real, span);
    }

    internal static ExprNode TruncateToInt(ExprNode expr, SourceSpan? spanOverride = null)
    {
        SourceSpan span = spanOverride ?? expr.Span;
        if (expr.ValueKind == VariableValueKind.Int)
        {
            return expr;
        }

        if (expr is RealLiteralExpr rl)
        {
            return new IntLiteralExpr(TruncateDoubleToInt64(rl.Value), span);
        }

        return new CastExpr(CastKind.RealToInt, expr, VariableValueKind.Int, span);
    }

    internal static ExprNode BuildRealTruthy(ExprNode expr, SourceSpan? spanOverride = null)
    {
        SourceSpan span = spanOverride ?? expr.Span;
        if (expr is RealLiteralExpr rl)
        {
            return new IntLiteralExpr(rl.Value != 0.0 ? 1L : 0L, span);
        }

        return new BinaryExpr(OperatorKind.NotEqual, expr, new RealLiteralExpr(0.0, span), VariableValueKind.Int, span);
    }

    internal static long TruncateDoubleToInt64(double value) =>
        double.IsNaN(value) ? 0L : unchecked((long)value);

    public ExprNode ParseIntExpression(
        TokenStream stream,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        DiagnosticBag diagnostics,
        Action<UserFunctionSymbol>? onUserFunctionReferenced = null,
        Action<string, string, SourceSpan, ImmutableArray<string>>? onMissingFunction = null)
    {
        ExprNode expr = ParseExpression(
            stream,
            activeFunction,
            filePath,
            diagnostics,
            onUserFunctionReferenced: onUserFunctionReferenced,
            expectedValueKind: VariableValueKind.Int,
            onMissingFunction: onMissingFunction);
        EnsureValueExpression(expr, filePath, diagnostics);
        if (expr.ValueKind == VariableValueKind.Real && _symbols.Options.SkiaRealNumericProfile)
        {
            return TruncateToInt(expr);
        }

        if (expr.ValueKind != VariableValueKind.Int)
        {
            diagnostics.ReportError("ERA1401", "Expected an integer expression, but got a string expression.", expr.Span, filePath);
            return new IntLiteralExpr(0, expr.Span);
        }

        return expr;
    }

    public ExprNode ParseConditionExpression(
        TokenStream stream,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        DiagnosticBag diagnostics,
        Action<UserFunctionSymbol>? onUserFunctionReferenced = null,
        Action<string, string, SourceSpan, ImmutableArray<string>>? onMissingFunction = null)
    {
        ExprNode expr = ParseExpression(
            stream,
            activeFunction,
            filePath,
            diagnostics,
            onUserFunctionReferenced: onUserFunctionReferenced,
            expectedValueKind: VariableValueKind.Int,
            onMissingFunction: onMissingFunction);
        EnsureValueExpression(expr, filePath, diagnostics);
        if (expr.ValueKind == VariableValueKind.Real && _symbols.Options.SkiaRealNumericProfile)
        {
            return BuildRealTruthy(expr);
        }

        if (expr.ValueKind != VariableValueKind.Int)
        {
            diagnostics.ReportError("ERA1401", "Expected an integer expression, but got a string expression.", expr.Span, filePath);
            return new IntLiteralExpr(0, expr.Span);
        }

        return expr;
    }

    public ExprNode ParseStrExpression(
        TokenStream stream,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        DiagnosticBag diagnostics,
        Action<UserFunctionSymbol>? onUserFunctionReferenced = null,
        Action<string, string, SourceSpan, ImmutableArray<string>>? onMissingFunction = null)
    {
        ExprNode expr = ParseExpression(
            stream,
            activeFunction,
            filePath,
            diagnostics,
            onUserFunctionReferenced: onUserFunctionReferenced,
            expectedValueKind: VariableValueKind.Str,
            onMissingFunction: onMissingFunction);
        EnsureValueExpression(expr, filePath, diagnostics);
        if (expr.ValueKind != VariableValueKind.Str)
        {
            diagnostics.ReportError("ERA1402", "Expected a string expression, but got an integer expression.", expr.Span, filePath);
            return new StrLiteralExpr(string.Empty, expr.Span);
        }

        return expr;
    }

    public ExprNode ParseExpression(
        TokenStream stream,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        DiagnosticBag diagnostics,
        bool stopAtComma = false,
        bool stopAtAssign = false,
        bool allowToKeyword = false,
        bool stopAtPxSuffix = false,
        Action<UserFunctionSymbol>? onUserFunctionReferenced = null,
        VariableValueKind? expectedValueKind = null,
        Action<string, string, SourceSpan, ImmutableArray<string>>? onMissingFunction = null)
    {
        var ctx = new ParseContext(
            stream,
            activeFunction,
            filePath,
            diagnostics,
            stopAtComma,
            stopAtAssign,
            allowToKeyword,
            stopAtPxSuffix,
            InSubscript: false,
            SubscriptVar: null,
            SubscriptDimension: 0,
            onUserFunctionReferenced,
            expectedValueKind,
            onMissingFunction ?? MissingFunctionHandler);
        return ParseTernary(ref ctx);
    }

    public ImmutableArray<ExprNode?> ParseArgumentList(
        TokenStream stream,
        ErbTokenKind? closingDelimiter,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        DiagnosticBag diagnostics,
        Action<UserFunctionSymbol>? onUserFunctionReferenced = null,
        VariableValueKind? expectedValueKind = null,
        Action<string, string, SourceSpan, ImmutableArray<string>>? onMissingFunction = null)
    {
        var args = new List<ExprNode?>();

        while (true)
        {
            if (stream.IsAtEnd)
            {
                if (closingDelimiter is not null)
                {
                    diagnostics.ReportError("ERA1403", $"Missing closing '{closingDelimiter}' in argument list.", stream.Current.Span, filePath, null, [closingDelimiter.Value.ToString()]);
                }

                break;
            }

            if (closingDelimiter is { } close && stream.Match(close))
            {
                break;
            }

            if (stream.Current.Kind == ErbTokenKind.Comma)
            {
                args.Add(null);
                stream.Advance();
                continue;
            }

            ExprNode arg = ParseExpression(
                stream,
                activeFunction,
                filePath,
                diagnostics,
                stopAtComma: true,
                onUserFunctionReferenced: onUserFunctionReferenced,
                expectedValueKind: expectedValueKind,
                onMissingFunction: onMissingFunction);
            args.Add(arg);

            if (stream.Match(ErbTokenKind.Comma))
            {
                continue;
            }

            if (closingDelimiter is { } closeKind)
            {
                if (!stream.Match(closeKind))
                {
                    diagnostics.ReportError("ERA1404", $"Expected ',' or '{closeKind}' in argument list.", stream.Current.Span, filePath, null, [closeKind.ToString()]);
                }

                break;
            }

            if (!stream.IsAtEnd)
            {
                string tokText = stream.Current.Text ?? stream.Current.Kind.ToString();
                diagnostics.ReportError("ERA1405", $"Unexpected token '{tokText}' after argument.", stream.Current.Span, filePath, null, [tokText]);
            }

            break;
        }

        return [.. args];
    }

    public ImmutableArray<CaseClauseCondition> ParseCaseClauseConditions(
        TokenStream stream,
        VariableValueKind selectorKind,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        DiagnosticBag diagnostics,
        Action<UserFunctionSymbol>? onUserFunctionReferenced = null)
    {
        var list = new List<CaseClauseCondition>();
        StringComparison cmp = _symbols.Options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        while (!stream.IsAtEnd)
        {
            ErbToken cur = stream.Current;
            if (cur.Kind == ErbTokenKind.Identifier && cur.Text is not null && cur.Text.Equals("IS", cmp))
            {
                stream.Advance();
                if (stream.Current.Kind != ErbTokenKind.Operator || !IsBinaryCaseOperator(stream.Current.Operator))
                {
                    diagnostics.ReportError("ERA1406", "Expected a binary relational/comparison operator after 'CASE IS'.", stream.Current.Span, filePath);
                    break;
                }

                OperatorKind relOp = stream.Advance().Operator;
                ExprNode rhs = ParseExpression(
                    stream, activeFunction, filePath, diagnostics, stopAtComma: true, onUserFunctionReferenced: onUserFunctionReferenced, expectedValueKind: selectorKind);
                rhs = ValidateAndCoerceCaseOperandType(rhs, selectorKind, filePath, diagnostics);
                list.Add(new CaseClauseCondition(CaseMatchKind.IsRelational, rhs, RelationalOperator: relOp));
            }
            else
            {
                ExprNode first = ParseExpression(
                    stream, activeFunction, filePath, diagnostics, stopAtComma: true, allowToKeyword: true, onUserFunctionReferenced: onUserFunctionReferenced, expectedValueKind: selectorKind);
                first = ValidateAndCoerceCaseOperandType(first, selectorKind, filePath, diagnostics);

                if (stream.Current.Kind == ErbTokenKind.Identifier && stream.Current.Text is not null && stream.Current.Text.Equals("TO", cmp))
                {
                    stream.Advance();
                    ExprNode second = ParseExpression(
                        stream, activeFunction, filePath, diagnostics, stopAtComma: true, allowToKeyword: true, onUserFunctionReferenced: onUserFunctionReferenced, expectedValueKind: selectorKind);
                    second = ValidateAndCoerceCaseOperandType(second, selectorKind, filePath, diagnostics);

                    if (stream.Current.Kind == ErbTokenKind.Identifier && stream.Current.Text is not null && stream.Current.Text.Equals("TO", cmp))
                    {
                        diagnostics.ReportError("ERA1407", "Duplicate 'TO' in CASE range expression.", stream.Current.Span, filePath);
                    }

                    list.Add(new CaseClauseCondition(CaseMatchKind.RangeTo, first, second));
                }
                else
                {
                    list.Add(new CaseClauseCondition(CaseMatchKind.Exact, first));
                }
            }

            if (!stream.Match(ErbTokenKind.Comma))
            {
                if (!stream.IsAtEnd)
                {
                    diagnostics.ReportError("ERA1408", "Expected ',' between CASE conditions.", stream.Current.Span, filePath);
                }

                break;
            }
        }

        if (list.Count == 0)
        {
            diagnostics.ReportError("ERA1409", "CASE statement requires at least one condition.", stream.Current.Span, filePath);
        }

        return [.. list];
    }

    public VariableAccessExpr? ParseVariableLValue(
        TokenStream stream,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        DiagnosticBag diagnostics,
        bool requireWritable = true,
        Action<UserFunctionSymbol>? onUserFunctionReferenced = null)
    {
        ExprNode expr = ParseExpression(
            stream, activeFunction, filePath, diagnostics, stopAtComma: true, stopAtAssign: true, onUserFunctionReferenced: onUserFunctionReferenced);
        VariableAccessExpr? varExpr = expr switch
        {
            VariableAccessExpr va => va,
            IntLiteralExpr { ConstArraySource: { } constIntRef } => constIntRef,
            RealLiteralExpr { ConstArraySource: { } constRealRef } => constRealRef,
            StrLiteralExpr { ConstArraySource: { } constStrRef } => constStrRef,
            _ => null,
        };
        if (varExpr is null)
        {
            diagnostics.ReportError("ERA1410", "Expected a variable reference.", expr.Span, filePath);
            return null;
        }

        if (requireWritable && (varExpr.Variable.IsConst || varExpr.Variable.IsReadOnly))
        {
            diagnostics.ReportError("ERA1411", $"Variable '{varExpr.Variable.Name}' is read-only/constant and cannot be modified.", varExpr.Span, filePath, null, [varExpr.Variable.Name]);
            return null;
        }

        return varExpr;
    }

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

    private ExprNode BindFunctionOrMethodCall(
        string name,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        ref ParseContext ctx)
    {
        bool ignoreFuncCase = _symbols.Options.IgnoreCase && !_symbols.Options.CompatiFunctionNoIgnoreCase;

        UserFunctionSymbol? userFn = _symbols.TryResolveCallableFunction(name, allowEventIfCompati: false);
        BuiltinMethodCatalog.TryGet(name, ignoreFuncCase, _symbols.Options.SkiaRealNumericProfile, out BuiltinMethodSpec? builtinSpec);

        // Priority: when AllowFunctionOverloading is true, user #FUNCTION/#FUNCTIONS overrides built-in method!
        if (_symbols.Options.AllowFunctionOverloading && userFn is { IsMethod: true })
        {
            return BindUserMethodCall(userFn, rawArgs, callSpan, ref ctx);
        }

        if (builtinSpec is not null)
        {
            return BindBuiltinMethodCall(builtinSpec, rawArgs, callSpan, ref ctx);
        }

        if (userFn is not null)
        {
            if (!userFn.IsMethod)
            {
                ctx.Diagnostics.ReportError(
                    "ERA1435",
                    $"Function '@{userFn.Name}' is not declared with #FUNCTION or #FUNCTIONS and cannot be called inside an expression.",
                    callSpan,
                    ctx.FilePath,
                    null,
                    [userFn.Name]);
                return new IntLiteralExpr(0, callSpan);
            }

            return BindUserMethodCall(userFn, rawArgs, callSpan, ref ctx);
        }

        if (ctx.OnMissingFunction is null && !AllowDeferredMissingFunctions)
        {
            ctx.Diagnostics.ReportError("ERA1436", $"Unknown expression function or method '{name}'.", callSpan, ctx.FilePath, null, [name]);
            return new IntLiteralExpr(0, callSpan);
        }

        // Deferred binding for unknown expression-position functions (respects FunctionNotFoundWarning;
        // CompileTimeConstantFolder still rejects UserMethodCallExpr so #DIM CONST typos fail at compile time).
        if (ctx.OnMissingFunction is not null)
        {
            ctx.OnMissingFunction(
                "ERA1436",
                $"Unknown expression function or method '{name}'.",
                callSpan,
                [name]);
        }
        else if (_symbols.Options.FunctionNotFoundWarning != DisplayWarningFlag.IGNORE)
        {
            ctx.Diagnostics.ReportWarning(
                "ERA1436",
                $"Unknown expression function or method '{name}'.",
                callSpan,
                ctx.FilePath,
                null,
                [name]);
        }

        return new UserMethodCallExpr(
            name,
            TargetFunctionId: -1,
            ctx.ExpectedValueKind ?? VariableValueKind.Int,
            rawArgs,
            callSpan);
    }

    private ExprNode BindUserMethodCall(
        UserFunctionSymbol userFn,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        ref ParseContext ctx)
    {
        ctx.OnUserFunctionReferenced?.Invoke(userFn);

        ImmutableArray<ExprNode?> converted = ValidateAndConvertUserCallArguments(
            userFn,
            rawArgs,
            callSpan,
            ctx.FilePath,
            ctx.Diagnostics);

        return new UserMethodCallExpr(
            userFn.Name,
            userFn.FunctionId,
            userFn.MethodReturnKind ?? VariableValueKind.Int,
            converted,
            callSpan);
    }

    public ImmutableArray<ExprNode?> ValidateAndConvertUserCallArguments(
        UserFunctionSymbol targetFn,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        string? filePath,
        DiagnosticBag diagnostics)
    {
        // Trim trailing single omitted null when caller wrote FOO() with 0 args
        int effectiveCount = rawArgs.Length;
        if (effectiveCount > targetFn.Parameters.Count)
        {
            diagnostics.ReportError(
                "ERA1437",
                $"Too many arguments in call to '@{targetFn.Name}': expected at most {targetFn.Parameters.Count}, got {effectiveCount}.",
                callSpan,
                filePath,
                null,
                [targetFn.Name, targetFn.Parameters.Count.ToString(), effectiveCount.ToString()]);
            effectiveCount = targetFn.Parameters.Count;
        }

        var converted = new ExprNode?[targetFn.Parameters.Count];
        for (int i = 0; i < targetFn.Parameters.Count; i++)
        {
            ParsedFunctionParameter param = targetFn.Parameters[i];
            ExprNode? arg = i < effectiveCount ? rawArgs[i] : null;
            ResolvedVariable destVar = param.TargetVariable.Variable;

            if (destVar.IsByRef)
            {
                if (arg is null)
                {
                    diagnostics.ReportError("ERA1438", $"By-reference parameter {i + 1} of '@{targetFn.Name}' cannot be omitted.", callSpan, filePath, null, [targetFn.Name, (i + 1).ToString()]);
                    continue;
                }

                if (arg is not VariableAccessExpr refArg || refArg.Variable.ArrayRank == 0)
                {
                    diagnostics.ReportError("ERA1439", $"By-reference parameter {i + 1} of '@{targetFn.Name}' requires an array variable.", arg.Span, filePath, null, [targetFn.Name, (i + 1).ToString()]);
                    continue;
                }

                if (refArg.Variable.ValueKind != destVar.ValueKind || refArg.Variable.ArrayRank != destVar.ArrayRank)
                {
                    diagnostics.ReportError(
                        "ERA1440",
                        $"By-reference argument {i + 1} type/dimension ({refArg.Variable.ValueKind} {refArg.Variable.ArrayRank}D) does not match parameter '{destVar.Name}' ({destVar.ValueKind} {destVar.ArrayRank}D).",
                        arg.Span,
                        filePath,
                        null,
                        [(i + 1).ToString(), refArg.Variable.ValueKind.ToString(), refArg.Variable.ArrayRank.ToString(), destVar.Name, destVar.ValueKind.ToString(), destVar.ArrayRank.ToString()]);
                    continue;
                }

                if (refArg.Variable.Scope == VariableScopeKind.FunctionDynamic)
                {
                    refArg.Variable.IsRegisterPromoted = false;
                }

                converted[i] = refArg;
                continue;
            }

            if (arg is null)
            {
                if (!param.HasExplicitDefault && !_symbols.Options.CompatiFuncArgOptional)
                {
                    diagnostics.ReportError(
                        "ERA1441",
                        $"Argument {i + 1} of '@{targetFn.Name}' cannot be omitted unless a default value is declared or CompatiFuncArgOptional is enabled.",
                        callSpan,
                        filePath,
                        null,
                        [targetFn.Name, (i + 1).ToString()]);
                    continue;
                }

                converted[i] = param.HasExplicitDefault
                    ? destVar.ValueKind switch
                    {
                        VariableValueKind.Str => new StrLiteralExpr(param.DefaultStrValue, callSpan),
                        VariableValueKind.Real => new RealLiteralExpr(BitConverter.Int64BitsToDouble(param.DefaultIntValue), callSpan),
                        _ => new IntLiteralExpr(param.DefaultIntValue, callSpan),
                    }
                    : null;
                continue;
            }

            if (IsDisallowedBareMultiDim(arg) && arg is VariableAccessExpr bare)
            {
                if (bare.Variable.ArrayRank >= 2)
                {
                    diagnostics.ReportError("ERA1442", $"Multi-dimensional variable '{bare.Variable.Name}' requires subscripts when passed by value.", bare.Span, filePath, null, [bare.Variable.Name]);
                }
                else
                {
                    diagnostics.ReportError("ERA1450", $"Variable '{bare.Variable.Name}' requires explicit subscripts when evaluated as a scalar value.", bare.Span, filePath, null, [bare.Variable.Name]);
                }

                continue;
            }

            if (arg.ValueKind != destVar.ValueKind)
            {
                if (_symbols.Options.SkiaRealNumericProfile)
                {
                    if (arg.ValueKind == VariableValueKind.Int && destVar.ValueKind == VariableValueKind.Real)
                    {
                        converted[i] = PromoteToReal(arg);
                        continue;
                    }

                    if (arg.ValueKind == VariableValueKind.Real && destVar.ValueKind == VariableValueKind.Int)
                    {
                        converted[i] = TruncateToInt(arg);
                        continue;
                    }
                }

                if (arg.ValueKind is VariableValueKind.Int or VariableValueKind.Real && destVar.ValueKind == VariableValueKind.Str && _symbols.Options.CompatiFuncArgAutoConvert)
                {
                    BuiltinMethodCatalog.TryGet("TOSTR", ignoreCase: true, out BuiltinMethodSpec? toStrSpec);
                    converted[i] = arg switch
                    {
                        IntLiteralExpr constI => new StrLiteralExpr(constI.Value.ToString(CultureInfo.InvariantCulture), arg.Span),
                        RealLiteralExpr constR => new StrLiteralExpr(constR.Value.ToString(CultureInfo.InvariantCulture), arg.Span),
                        _ => new BuiltinMethodCallExpr(toStrSpec!, [arg], arg.Span),
                    };
                    continue;
                }

                diagnostics.ReportError(
                    "ERA1443",
                    $"Argument {i + 1} of '@{targetFn.Name}' expects {destVar.ValueKind}, but got {arg.ValueKind}.",
                    arg.Span,
                    filePath,
                    null,
                    [targetFn.Name, (i + 1).ToString(), destVar.ValueKind.ToString(), arg.ValueKind.ToString()]);
                continue;
            }

            converted[i] = arg;
        }

        return [.. converted];
    }

    public ExprNode BindBuiltinMethodCall(
        BuiltinMethodSpec spec,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        string? filePath,
        DiagnosticBag diagnostics)
    {
        var dummyCtx = new ParseContext(
            null!, null, filePath, diagnostics, false, false, false, false, false, null, 0, null, null, null);
        return BindBuiltinMethodCall(spec, rawArgs, callSpan, ref dummyCtx);
    }

    private ExprNode BindBuiltinMethodCall(
        BuiltinMethodSpec spec,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        ref ParseContext ctx)
    {
        if (_symbols.Options.SkiaRealNumericProfile
            && TryBindSkiaRealBuiltinOverload(spec, rawArgs, callSpan, out ExprNode? skiaBound))
        {
            return skiaBound!;
        }

        string? lastMismatchReason = null;
        foreach (MethodOverloadSpec ov in spec.Overloads)
        {
            if (TryMatchOverload(spec, ov, rawArgs, _symbols.Options.SkiaRealNumericProfile, out ImmutableArray<ExprNode?> resolvedArgs, out string? mismatch))
            {
                // Mark any local dynamic array passed by ref so it is not scalar-register-promoted!
                for (int i = 0; i < resolvedArgs.Length; i++)
                {
                    MethodParamKind pk = GetParamKindAt(ov, i);
                    if (IsRefParamKind(pk) && resolvedArgs[i] is VariableAccessExpr va && va.Variable.Scope == VariableScopeKind.FunctionDynamic)
                    {
                        va.Variable.IsRegisterPromoted = false;
                    }
                }

                if (spec.CanConstantFold && TryFoldBuiltinMethod(spec.Kind, resolvedArgs, callSpan, ctx.ActiveFunction, out ExprNode? folded))
                {
                    return folded!;
                }

                return new BuiltinMethodCallExpr(spec, resolvedArgs, callSpan);
            }

            lastMismatchReason = mismatch;
        }

        string reason = lastMismatchReason ?? "no matching overload";
        ctx.Diagnostics.ReportError(
            "ERA1444",
            $"Invalid arguments to built-in method '{spec.Name}': {reason}.",
            callSpan,
            ctx.FilePath,
            null,
            [spec.Name, reason]);
        return spec.ReturnKind switch
        {
            VariableValueKind.Str => new StrLiteralExpr(string.Empty, callSpan),
            VariableValueKind.Real => new RealLiteralExpr(0.0, callSpan),
            _ => new IntLiteralExpr(0, callSpan),
        };
    }

    private bool TryBindSkiaRealBuiltinOverload(
        BuiltinMethodSpec spec,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        out ExprNode? result)
    {
        result = null;

        switch (spec.Kind)
        {
            case BuiltinMethodKind.TOINT when rawArgs is [ExprNode a0] && !IsDisallowedBareMultiDim(a0):
                if (a0.ValueKind == VariableValueKind.Real)
                {
                    result = TruncateToInt(a0, callSpan);
                    return true;
                }

                if (a0.ValueKind == VariableValueKind.Int)
                {
                    result = a0;
                    return true;
                }

                return false;

            case BuiltinMethodKind.TOSTR when rawArgs.Length is 1 or 2
                && rawArgs[0] is { ValueKind: VariableValueKind.Real } rArg
                && !IsDisallowedBareMultiDim(rArg)
                && (rawArgs.Length == 1 || rawArgs[1] is null || (rawArgs[1]!.ValueKind == VariableValueKind.Str && !IsDisallowedBareMultiDim(rawArgs[1]!))):
                if (rArg is RealLiteralExpr rLit
                    && (rawArgs.Length == 1 || rawArgs[1] is null or StrLiteralExpr))
                {
                    string fmt = rawArgs.Length == 2 && rawArgs[1] is StrLiteralExpr fs ? fs.Value : string.Empty;
                    string formatted = string.IsNullOrEmpty(fmt)
                        ? rLit.Value.ToString(CultureInfo.InvariantCulture)
                        : rLit.Value.ToString(fmt, CultureInfo.InvariantCulture);
                    result = new StrLiteralExpr(formatted, callSpan);
                    return true;
                }

                ImmutableArray<ExprNode?> normalizedArgs = rawArgs.Length == 2 && rawArgs[1] is null
                    ? [rArg]
                    : rawArgs;
                result = new BuiltinMethodCallExpr(spec, normalizedArgs, callSpan);
                return true;

            case BuiltinMethodKind.POWER when rawArgs is [ExprNode bArg, ExprNode eArg]
                && !IsDisallowedBareMultiDim(bArg)
                && !IsDisallowedBareMultiDim(eArg)
                && bArg.ValueKind != VariableValueKind.Str
                && eArg.ValueKind != VariableValueKind.Str
                && (bArg.ValueKind == VariableValueKind.Real || eArg.ValueKind == VariableValueKind.Real):
            {
                ExprNode pb = PromoteToReal(bArg);
                ExprNode pe = PromoteToReal(eArg);
                if (pb is RealLiteralExpr lb && pe is RealLiteralExpr le)
                {
                    result = new RealLiteralExpr(Math.Pow(lb.Value, le.Value), callSpan);
                    return true;
                }

                result = new BuiltinMethodCallExpr(spec, [pb, pe], callSpan, ReturnKindOverride: VariableValueKind.Real);
                return true;
            }

            case BuiltinMethodKind.EXISTVAR when rawArgs is [ExprNode sArg, ExprNode flagArg]
                && !IsDisallowedBareMultiDim(sArg)
                && !IsDisallowedBareMultiDim(flagArg)
                && sArg.ValueKind == VariableValueKind.Str
                && flagArg.ValueKind is VariableValueKind.Int or VariableValueKind.Real:
            {
                ExprNode flagInt = flagArg.ValueKind == VariableValueKind.Real ? TruncateToInt(flagArg) : flagArg;
                result = new BuiltinMethodCallExpr(spec, [sArg, flagInt], callSpan);
                return true;
            }

            case BuiltinMethodKind.ABS when rawArgs is [ExprNode a0] && a0.ValueKind == VariableValueKind.Real && !IsDisallowedBareMultiDim(a0):
                result = a0 is RealLiteralExpr absLit
                    ? new RealLiteralExpr(Math.Abs(absLit.Value), callSpan)
                    : new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(BuiltinMethodKind.AbsReal), [a0], callSpan);
                return true;

            case BuiltinMethodKind.SQRT when rawArgs is [ExprNode a0] && a0.ValueKind == VariableValueKind.Real && !IsDisallowedBareMultiDim(a0):
                result = a0 is RealLiteralExpr sqrtLit && sqrtLit.Value >= 0.0
                    ? new RealLiteralExpr(Math.Sqrt(sqrtLit.Value), callSpan)
                    : new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(BuiltinMethodKind.SqrtReal), [a0], callSpan);
                return true;

            case BuiltinMethodKind.CBRT when rawArgs is [ExprNode a0] && a0.ValueKind == VariableValueKind.Real && !IsDisallowedBareMultiDim(a0):
                result = a0 is RealLiteralExpr cbrtLit
                    ? new RealLiteralExpr(Math.Cbrt(cbrtLit.Value), callSpan)
                    : new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(BuiltinMethodKind.CbrtReal), [a0], callSpan);
                return true;

            case BuiltinMethodKind.LOG when rawArgs is [ExprNode a0] && a0.ValueKind == VariableValueKind.Real && !IsDisallowedBareMultiDim(a0):
                result = a0 is RealLiteralExpr logLit && logLit.Value > 0.0
                    ? new RealLiteralExpr(Math.Log(logLit.Value), callSpan)
                    : new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(BuiltinMethodKind.LogReal), [a0], callSpan);
                return true;

            case BuiltinMethodKind.LOG10 when rawArgs is [ExprNode a0] && a0.ValueKind == VariableValueKind.Real && !IsDisallowedBareMultiDim(a0):
                result = a0 is RealLiteralExpr log10Lit && log10Lit.Value > 0.0
                    ? new RealLiteralExpr(Math.Log10(log10Lit.Value), callSpan)
                    : new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(BuiltinMethodKind.Log10Real), [a0], callSpan);
                return true;

            case BuiltinMethodKind.EXPONENT when rawArgs is [ExprNode a0] && a0.ValueKind == VariableValueKind.Real && !IsDisallowedBareMultiDim(a0):
                result = a0 is RealLiteralExpr expLit
                    ? new RealLiteralExpr(Math.Exp(expLit.Value), callSpan)
                    : new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(BuiltinMethodKind.ExponentReal), [a0], callSpan);
                return true;

            case BuiltinMethodKind.MIN or BuiltinMethodKind.MAX when rawArgs.Length >= 1:
            {
                bool hasReal = false;
                for (int i = 0; i < rawArgs.Length; i++)
                {
                    if (rawArgs[i] is not { } a || a.ValueKind == VariableValueKind.Str || IsDisallowedBareMultiDim(a))
                    {
                        return false;
                    }

                    if (a.ValueKind == VariableValueKind.Real)
                    {
                        hasReal = true;
                    }
                }

                if (!hasReal)
                {
                    return false;
                }

                var promoted = ImmutableArray.CreateBuilder<ExprNode?>(rawArgs.Length);
                bool allConst = true;
                for (int i = 0; i < rawArgs.Length; i++)
                {
                    ExprNode p = PromoteToReal(rawArgs[i]!);
                    promoted.Add(p);
                    if (p is not RealLiteralExpr)
                    {
                        allConst = false;
                    }
                }

                if (allConst)
                {
                    double best = ((RealLiteralExpr)promoted[0]!).Value;
                    for (int i = 1; i < promoted.Count; i++)
                    {
                        double v = ((RealLiteralExpr)promoted[i]!).Value;
                        best = spec.Kind == BuiltinMethodKind.MIN ? Math.Min(best, v) : Math.Max(best, v);
                    }

                    result = new RealLiteralExpr(best, callSpan);
                    return true;
                }

                BuiltinMethodKind targetKind = spec.Kind == BuiltinMethodKind.MIN ? BuiltinMethodKind.MinReal : BuiltinMethodKind.MaxReal;
                result = new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(targetKind), promoted.MoveToImmutable(), callSpan);
                return true;
            }

            case BuiltinMethodKind.LIMIT when rawArgs is [ExprNode vArg, ExprNode loArg, ExprNode hiArg]
                && !IsDisallowedBareMultiDim(vArg)
                && !IsDisallowedBareMultiDim(loArg)
                && !IsDisallowedBareMultiDim(hiArg)
                && vArg.ValueKind != VariableValueKind.Str
                && loArg.ValueKind != VariableValueKind.Str
                && hiArg.ValueKind != VariableValueKind.Str
                && (vArg.ValueKind == VariableValueKind.Real || loArg.ValueKind == VariableValueKind.Real || hiArg.ValueKind == VariableValueKind.Real):
            {
                ExprNode pv = PromoteToReal(vArg);
                ExprNode plo = PromoteToReal(loArg);
                ExprNode phi = PromoteToReal(hiArg);
                if (pv is RealLiteralExpr lv && plo is RealLiteralExpr llo && phi is RealLiteralExpr lhi && llo.Value <= lhi.Value)
                {
                    result = new RealLiteralExpr(Math.Clamp(lv.Value, llo.Value, lhi.Value), callSpan);
                    return true;
                }

                result = new BuiltinMethodCallExpr(BuiltinMethodCatalog.GetSkiaInternalRealSpec(BuiltinMethodKind.LimitReal), [pv, plo, phi], callSpan);
                return true;
            }
        }

        return false;
    }

    private static MethodParamKind GetParamKindAt(MethodOverloadSpec ov, int index)
    {
        if (index < ov.ParameterKinds.Length)
        {
            return ov.ParameterKinds[index];
        }

        if (ov.VariadicPairsKeyAndValue && ov.ParameterKinds.Length >= 2)
        {
            int pairOffset = (index - (ov.ParameterKinds.Length - 2)) % 2;
            return ov.ParameterKinds[ov.ParameterKinds.Length - 2 + pairOffset];
        }

        return ov.ParameterKinds[^1];
    }

    private static bool IsRefParamKind(MethodParamKind kind) =>
        kind is MethodParamKind.CharaVar
            or MethodParamKind.RefInt1D or MethodParamKind.RefInt2D or MethodParamKind.RefInt3D or MethodParamKind.RefIntAny
            or MethodParamKind.RefStr or MethodParamKind.RefStr1D
            or MethodParamKind.RefAny1D or MethodParamKind.RefAnyArray
            or MethodParamKind.RefIntScalar;

    private static bool TryMatchOverload(
        BuiltinMethodSpec spec,
        MethodOverloadSpec ov,
        ImmutableArray<ExprNode?> args,
        bool skiaRealProfile,
        out ImmutableArray<ExprNode?> resolvedArgs,
        out string? error)
    {
        resolvedArgs = args;
        ExprNode?[]? rewritten = null;
        error = null;
        if (args.Length < ov.MinArgs)
        {
            error = $"expected at least {ov.MinArgs} argument(s), got {args.Length}";
            return false;
        }

        if (!ov.IsVariadic && args.Length > ov.ParameterKinds.Length)
        {
            error = $"expected at most {ov.ParameterKinds.Length} argument(s), got {args.Length}";
            return false;
        }

        if (ov.VariadicPairsKeyAndValue && args.Length > ov.MinArgs)
        {
            int pairStart = ov.ParameterKinds.Length - 2;
            if (((args.Length - pairStart) & 1) != 0)
            {
                error = $"'{spec.Name}' requires (columnName, value) argument pairs";
                return false;
            }
        }

        VariableValueKind? firstKind = null;
        for (int i = 0; i < args.Length; i++)
        {
            ExprNode? arg = args[i];
            MethodParamKind pk = GetParamKindAt(ov, i);

            if (arg is null)
            {
                if (i < ov.OptionalFromIndex)
                {
                    error = $"argument {i + 1} cannot be omitted";
                    return false;
                }

                continue;
            }

            if (i == 0)
            {
                firstKind = arg.ValueKind;
            }

            switch (pk)
            {
                case MethodParamKind.Int:
                    if (IsDisallowedBareMultiDim(arg))
                    {
                        error = $"argument {i + 1} must be Int";
                        return false;
                    }

                    if (arg.ValueKind == VariableValueKind.Real && skiaRealProfile)
                    {
                        rewritten ??= [.. args];
                        rewritten[i] = TruncateToInt(arg);
                    }
                    else if (arg.ValueKind != VariableValueKind.Int)
                    {
                        error = $"argument {i + 1} must be Int";
                        return false;
                    }
                    break;

                case MethodParamKind.Real:
                    if (arg.ValueKind != VariableValueKind.Real || IsDisallowedBareMultiDim(arg))
                    {
                        error = $"argument {i + 1} must be Real";
                        return false;
                    }
                    break;

                case MethodParamKind.Numeric:
                    if (IsDisallowedBareMultiDim(arg) || arg.ValueKind == VariableValueKind.Str)
                    {
                        error = $"argument {i + 1} must be numeric";
                        return false;
                    }

                    if (arg.ValueKind == VariableValueKind.Int)
                    {
                        rewritten ??= [.. args];
                        rewritten[i] = PromoteToReal(arg);
                    }
                    break;

                case MethodParamKind.Str:
                    if (arg.ValueKind != VariableValueKind.Str || IsDisallowedBareMultiDim(arg))
                    {
                        error = $"argument {i + 1} must be Str";
                        return false;
                    }
                    break;

                case MethodParamKind.Any:
                    if (IsDisallowedBareMultiDim(arg))
                    {
                        error = $"argument {i + 1} requires subscripts";
                        return false;
                    }
                    break;

                case MethodParamKind.SameAsFirst:
                    if (firstKind is { } fk && arg.ValueKind != fk)
                    {
                        error = $"argument {i + 1} must match first argument type ({fk})";
                        return false;
                    }
                    break;

                case MethodParamKind.CharaVar:
                    if (arg is not VariableAccessExpr { Variable.IsCharaData: true })
                    {
                        error = $"argument {i + 1} must be a character variable";
                        return false;
                    }
                    break;

                case MethodParamKind.RefIntScalar:
                    if (arg is not VariableAccessExpr { ValueKind: VariableValueKind.Int } ris
                        || (!ov.AllowConstRef && (ris.Variable.IsConst || ris.Variable.IsReadOnly)))
                    {
                        error = $"argument {i + 1} must be a writable integer variable";
                        return false;
                    }
                    break;

                case MethodParamKind.RefStr:
                    if (arg is not VariableAccessExpr { ValueKind: VariableValueKind.Str } rs
                        || (!ov.AllowConstRef && (rs.Variable.IsConst || rs.Variable.IsReadOnly)))
                    {
                        error = $"argument {i + 1} must be a writable string variable";
                        return false;
                    }
                    break;

                case MethodParamKind.RefInt1D:
                case MethodParamKind.RefInt2D:
                case MethodParamKind.RefInt3D:
                case MethodParamKind.RefIntAny:
                case MethodParamKind.RefStr1D:
                case MethodParamKind.RefAny1D:
                case MethodParamKind.RefAnyArray:
                {
                    ExprNode candidate = arg;
                    if (ov.AllowConstRef)
                    {
                        if (arg is IntLiteralExpr { ConstArraySource: { } constIntVa })
                        {
                            candidate = constIntVa;
                        }
                        else if (arg is RealLiteralExpr { ConstArraySource: { } constRealVa })
                        {
                            candidate = constRealVa;
                        }
                        else if (arg is StrLiteralExpr { ConstArraySource: { } constStrVa })
                        {
                            candidate = constStrVa;
                        }
                    }

                    if (!ValidateRefArrayArg(candidate, pk, ov.AllowConstRef, i + 1, out error))
                    {
                        return false;
                    }

                    if (!ReferenceEquals(candidate, arg))
                    {
                        rewritten ??= [.. args];
                        rewritten[i] = candidate;
                    }

                    break;
                }
            }
        }

        if (rewritten is not null)
        {
            resolvedArgs = [.. rewritten];
        }

        return true;
    }

    private static bool ValidateRefArrayArg(ExprNode arg, MethodParamKind pk, bool allowConst, int pos1Based, out string? error)
    {
        error = null;
        if (arg is not VariableAccessExpr va)
        {
            error = $"argument {pos1Based} must be an array variable";
            return false;
        }

        ResolvedVariable v = va.Variable;
        if (!allowConst && (v.IsConst || v.IsReadOnly))
        {
            error = $"argument {pos1Based} ('{v.Name}') cannot be constant/read-only";
            return false;
        }

        bool needInt = pk is MethodParamKind.RefInt1D or MethodParamKind.RefInt2D or MethodParamKind.RefInt3D or MethodParamKind.RefIntAny;
        bool needStr = pk is MethodParamKind.RefStr1D;
        if (needInt && v.ValueKind != VariableValueKind.Int)
        {
            error = $"argument {pos1Based} must be an integer array";
            return false;
        }

        if (needStr && v.ValueKind != VariableValueKind.Str)
        {
            error = $"argument {pos1Based} must be a string array";
            return false;
        }

        int effectiveRank = v.ArrayRank;
        // Note: Chara 0D (NO, NAME, CALLNAME) acts as 1D across characters in CMATCH / SUMCARRAY / GETNUM!
        if (v.IsCharaData && effectiveRank == 0)
        {
            effectiveRank = 1;
        }

        bool rankOk = pk switch
        {
            MethodParamKind.RefInt1D or MethodParamKind.RefStr1D or MethodParamKind.RefAny1D => effectiveRank == 1,
            MethodParamKind.RefInt2D => effectiveRank == 2,
            MethodParamKind.RefInt3D => effectiveRank == 3,
            MethodParamKind.RefIntAny or MethodParamKind.RefAnyArray => effectiveRank >= 1 || v.IsCharaData,
            _ => true,
        };

        if (!rankOk)
        {
            error = $"argument {pos1Based} ('{v.Name}') has incompatible array dimension ({v.ArrayRank}D)";
            return false;
        }

        return true;
    }

    private ExprNode BuildIncDec(OperatorKind op, ExprNode operand, bool isPostfix, SourceSpan span, ref ParseContext ctx)
    {
        if (operand is not VariableAccessExpr varExpr)
        {
            ctx.Diagnostics.ReportError("ERA1445", $"Operator '{op}' can only be applied to a variable.", span, ctx.FilePath, null, [op.ToString()]);
            return new IntLiteralExpr(0, span);
        }

        if (varExpr.ValueKind == VariableValueKind.Str
            || (varExpr.ValueKind == VariableValueKind.Real && !_symbols.Options.SkiaRealNumericProfile))
        {
            ctx.Diagnostics.ReportError("ERA1446", $"Operator '{op}' cannot be applied to string variable '{varExpr.Variable.Name}'.", span, ctx.FilePath, null, [op.ToString(), varExpr.Variable.Name]);
            return new IntLiteralExpr(0, span);
        }

        if (varExpr.Variable.IsConst || varExpr.Variable.IsReadOnly)
        {
            ctx.Diagnostics.ReportError("ERA1447", $"Cannot modify constant/read-only variable '{varExpr.Variable.Name}'.", span, ctx.FilePath, null, [varExpr.Variable.Name]);
            return new IntLiteralExpr(0, span);
        }

        EnsureValueExpression(varExpr, ref ctx);
        return new IncDecExpr(op, varExpr, isPostfix, span);
    }

    private ExprNode BuildBinary(OperatorKind op, ExprNode left, ExprNode right, ref ParseContext ctx)
    {
        EnsureValueExpression(left, ref ctx);
        EnsureValueExpression(right, ref ctx);
        SourceSpan span = MergeSpan(left.Span, right.Span);

        if (left is UserMethodCallExpr { TargetFunctionId: < 0 } deferredLeft)
        {
            if (op is OperatorKind.Equal or OperatorKind.NotEqual
                    or OperatorKind.Less or OperatorKind.LessEqual
                    or OperatorKind.Greater or OperatorKind.GreaterEqual
                    or OperatorKind.Plus)
            {
                if (deferredLeft.ValueKind != right.ValueKind && right is not UserMethodCallExpr { TargetFunctionId: < 0 })
                {
                    left = deferredLeft with { ValueKind = right.ValueKind };
                }
            }
            else if (op != OperatorKind.Multiply && deferredLeft.ValueKind != VariableValueKind.Int)
            {
                left = deferredLeft with { ValueKind = VariableValueKind.Int };
            }
        }

        // String concatenation: Str + Str -> Str
        if (op == OperatorKind.Plus && left.ValueKind == VariableValueKind.Str && right.ValueKind == VariableValueKind.Str)
        {
            if (left is StrLiteralExpr ls && right is StrLiteralExpr rs)
            {
                return new StrLiteralExpr(ls.Value + rs.Value, span);
            }

            return new BinaryExpr(op, left, right, VariableValueKind.Str, span);
        }

        // String repetition: Str * Int -> Str, Int * Str -> Str (canonicalized to Str * Int)
        if (op == OperatorKind.Multiply
            && ((left.ValueKind == VariableValueKind.Str && right.ValueKind == VariableValueKind.Int)
                || (left.ValueKind == VariableValueKind.Int && right.ValueKind == VariableValueKind.Str)))
        {
            ExprNode strOperand = left.ValueKind == VariableValueKind.Str ? left : right;
            ExprNode countOperand = left.ValueKind == VariableValueKind.Str ? right : left;

            if (strOperand is StrLiteralExpr ls && countOperand is IntLiteralExpr rc)
            {
                if (rc.Value <= 0 || ls.Value.Length == 0)
                {
                    return new StrLiteralExpr(string.Empty, span);
                }

                if (rc.Value <= 4096)
                {
                    var sb = new StringBuilder(ls.Value.Length * (int)rc.Value);
                    for (int i = 0; i < rc.Value; i++) sb.Append(ls.Value);
                    return new StrLiteralExpr(sb.ToString(), span);
                }
            }

            return new BinaryExpr(op, strOperand, countOperand, VariableValueKind.Str, span);
        }

        // String relational/equality comparisons (Ordinal in Emuera!): Str op Str -> Int
        if (op is OperatorKind.Equal or OperatorKind.NotEqual
                or OperatorKind.Less or OperatorKind.LessEqual
                or OperatorKind.Greater or OperatorKind.GreaterEqual
            && left.ValueKind == VariableValueKind.Str && right.ValueKind == VariableValueKind.Str)
        {
            if (left is StrLiteralExpr ls && right is StrLiteralExpr rs)
            {
                int cmp = string.CompareOrdinal(ls.Value, rs.Value);
                bool res = op switch
                {
                    OperatorKind.Equal => cmp == 0,
                    OperatorKind.NotEqual => cmp != 0,
                    OperatorKind.Less => cmp < 0,
                    OperatorKind.LessEqual => cmp <= 0,
                    OperatorKind.Greater => cmp > 0,
                    OperatorKind.GreaterEqual => cmp >= 0,
                    _ => false,
                };
                return new IntLiteralExpr(res ? 1L : 0L, span);
            }

            return new BinaryExpr(op, left, right, VariableValueKind.Int, span);
        }

        // Skia Real Numeric Profile: Int op Real / Real op Int / Real op Real
        if (_symbols.Options.SkiaRealNumericProfile
            && left.ValueKind != VariableValueKind.Str
            && right.ValueKind != VariableValueKind.Str
            && (left.ValueKind == VariableValueKind.Real || right.ValueKind == VariableValueKind.Real))
        {
            if (op is OperatorKind.LogicalAnd or OperatorKind.LogicalNand
                or OperatorKind.LogicalOr or OperatorKind.LogicalNor or OperatorKind.LogicalXor)
            {
                ExprNode lBool = left.ValueKind == VariableValueKind.Real ? BuildRealTruthy(left) : left;
                ExprNode rBool = right.ValueKind == VariableValueKind.Real ? BuildRealTruthy(right) : right;
                if (lBool is IntLiteralExpr lbi && rBool is IntLiteralExpr rbi)
                {
                    return new IntLiteralExpr(FoldIntBinary(op, lbi.Value, rbi.Value), span);
                }

                return new BinaryExpr(op, lBool, rBool, VariableValueKind.Int, span);
            }

            if (op is OperatorKind.Plus or OperatorKind.Minus or OperatorKind.Multiply or OperatorKind.Divide or OperatorKind.Modulo)
            {
                ExprNode rl = PromoteToReal(left);
                ExprNode rr = PromoteToReal(right);
                if (rl is RealLiteralExpr lr && rr is RealLiteralExpr rrv)
                {
                    if (op is OperatorKind.Divide or OperatorKind.Modulo && rrv.Value == 0.0)
                    {
                        ctx.Diagnostics.ReportError("ERA1449", "Division or modulo by constant zero.", right.Span, ctx.FilePath);
                        return new RealLiteralExpr(0.0, span);
                    }

                    double folded = op switch
                    {
                        OperatorKind.Plus => lr.Value + rrv.Value,
                        OperatorKind.Minus => lr.Value - rrv.Value,
                        OperatorKind.Multiply => lr.Value * rrv.Value,
                        OperatorKind.Divide => lr.Value / rrv.Value,
                        OperatorKind.Modulo => lr.Value % rrv.Value,
                        _ => 0.0,
                    };
                    return new RealLiteralExpr(folded, span);
                }

                return new BinaryExpr(op, rl, rr, VariableValueKind.Real, span);
            }

            if (op is OperatorKind.Equal or OperatorKind.NotEqual
                or OperatorKind.Less or OperatorKind.LessEqual
                or OperatorKind.Greater or OperatorKind.GreaterEqual)
            {
                ExprNode rl = PromoteToReal(left);
                ExprNode rr = PromoteToReal(right);
                if (rl is RealLiteralExpr lr && rr is RealLiteralExpr rrv)
                {
                    bool res = op switch
                    {
                        OperatorKind.Equal => lr.Value == rrv.Value,
                        OperatorKind.NotEqual => lr.Value != rrv.Value,
                        OperatorKind.Less => lr.Value < rrv.Value,
                        OperatorKind.LessEqual => lr.Value <= rrv.Value,
                        OperatorKind.Greater => lr.Value > rrv.Value,
                        OperatorKind.GreaterEqual => lr.Value >= rrv.Value,
                        _ => false,
                    };
                    return new IntLiteralExpr(res ? 1L : 0L, span);
                }

                return new BinaryExpr(op, rl, rr, VariableValueKind.Int, span);
            }

            ctx.Diagnostics.ReportError(
                "ERA1448",
                $"Operator '{op}' cannot be applied to operands of type '{left.ValueKind}' and '{right.ValueKind}'.",
                span,
                ctx.FilePath,
                null,
                [op.ToString(), left.ValueKind.ToString(), right.ValueKind.ToString()]);
            return new IntLiteralExpr(0, span);
        }

        // All remaining binary operators require Int operands -> Int
        if (left.ValueKind != VariableValueKind.Int || right.ValueKind != VariableValueKind.Int)
        {
            ctx.Diagnostics.ReportError(
                "ERA1448",
                $"Operator '{op}' cannot be applied to operands of type '{left.ValueKind}' and '{right.ValueKind}'.",
                span,
                ctx.FilePath,
                null,
                [op.ToString(), left.ValueKind.ToString(), right.ValueKind.ToString()]);
            return new IntLiteralExpr(0, span);
        }

        if (left is IntLiteralExpr li && right is IntLiteralExpr ri)
        {
            if (op is OperatorKind.Divide or OperatorKind.Modulo && ri.Value == 0)
            {
                ctx.Diagnostics.ReportError("ERA1449", "Division or modulo by constant zero.", right.Span, ctx.FilePath);
                return new IntLiteralExpr(0, span);
            }

            long folded = FoldIntBinary(op, li.Value, ri.Value);
            return new IntLiteralExpr(folded, span);
        }

        return new BinaryExpr(op, left, right, VariableValueKind.Int, span);
    }

    private static long FoldIntBinary(OperatorKind op, long a, long b)
    {
        unchecked
        {
            return op switch
            {
                OperatorKind.Plus => a + b,
                OperatorKind.Minus => a - b,
                OperatorKind.Multiply => a * b,
                OperatorKind.Divide => b == -1 && a == long.MinValue ? long.MinValue : a / b,
                OperatorKind.Modulo => b == -1 && a == long.MinValue ? 0L : a % b,
                OperatorKind.ShiftLeft => (b < 0 || b >= 64) ? 0L : (a << (int)b),
                OperatorKind.ShiftRight => (b < 0 || b >= 64) ? (a < 0 ? -1L : 0L) : (a >> (int)b),
                OperatorKind.Less => a < b ? 1L : 0L,
                OperatorKind.LessEqual => a <= b ? 1L : 0L,
                OperatorKind.Greater => a > b ? 1L : 0L,
                OperatorKind.GreaterEqual => a >= b ? 1L : 0L,
                OperatorKind.Equal => a == b ? 1L : 0L,
                OperatorKind.NotEqual => a != b ? 1L : 0L,
                OperatorKind.BitAnd => a & b,
                OperatorKind.BitXor => a ^ b,
                OperatorKind.BitOr => a | b,
                OperatorKind.LogicalAnd => (a != 0 && b != 0) ? 1L : 0L,
                OperatorKind.LogicalNand => !(a != 0 && b != 0) ? 1L : 0L,
                OperatorKind.LogicalOr => (a != 0 || b != 0) ? 1L : 0L,
                OperatorKind.LogicalNor => !(a != 0 || b != 0) ? 1L : 0L,
                OperatorKind.LogicalXor => ((a != 0) != (b != 0)) ? 1L : 0L,
                _ => 0L,
            };
        }
    }

    private bool TryFoldBuiltinMethod(
        BuiltinMethodKind kind,
        ImmutableArray<ExprNode?> args,
        SourceSpan span,
        UserFunctionSymbol? activeFunction,
        out ExprNode? folded)
    {
        folded = null;
        if (args.Any(static a => a is not (null or IntLiteralExpr or RealLiteralExpr or StrLiteralExpr)))
        {
            return false;
        }

        switch (kind)
        {
            case BuiltinMethodKind.ROUND when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Round(r.Value), span);
                return true;

            case BuiltinMethodKind.FLOOR when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Floor(r.Value), span);
                return true;

            case BuiltinMethodKind.CEIL when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Ceiling(r.Value), span);
                return true;

            case BuiltinMethodKind.SIN when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Sin(r.Value), span);
                return true;

            case BuiltinMethodKind.COS when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Cos(r.Value), span);
                return true;

            case BuiltinMethodKind.TAN when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Tan(r.Value), span);
                return true;

            case BuiltinMethodKind.ASIN when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Asin(r.Value), span);
                return true;

            case BuiltinMethodKind.ACOS when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Acos(r.Value), span);
                return true;

            case BuiltinMethodKind.ATAN when args is [RealLiteralExpr r]:
                folded = new RealLiteralExpr(Math.Atan(r.Value), span);
                return true;

            case BuiltinMethodKind.ABS when args is [IntLiteralExpr x]:
                folded = new IntLiteralExpr(x.Value == long.MinValue ? long.MinValue : Math.Abs(x.Value), span);
                return true;

            case BuiltinMethodKind.SIGN when args is [IntLiteralExpr x]:
                folded = new IntLiteralExpr(Math.Sign(x.Value), span);
                return true;

            case BuiltinMethodKind.LIMIT when args is [IntLiteralExpr v, IntLiteralExpr lo, IntLiteralExpr hi] && lo.Value <= hi.Value:
                folded = new IntLiteralExpr(Math.Clamp(v.Value, lo.Value, hi.Value), span);
                return true;

            case BuiltinMethodKind.INRANGE when args is [IntLiteralExpr v, IntLiteralExpr lo, IntLiteralExpr hi]:
                folded = new IntLiteralExpr(v.Value >= lo.Value && v.Value <= hi.Value ? 1L : 0L, span);
                return true;

            case BuiltinMethodKind.GETBIT when args is [IntLiteralExpr v, IntLiteralExpr b] && b.Value is >= 0 and < 64:
                folded = new IntLiteralExpr((v.Value >> (int)b.Value) & 1L, span);
                return true;

            case BuiltinMethodKind.POWER when args is [IntLiteralExpr b, IntLiteralExpr e] && e.Value is >= 0 and <= 62:
                {
                    double p = Math.Pow(b.Value, e.Value);
                    if (!double.IsNaN(p) && !double.IsInfinity(p) && p >= long.MinValue && p <= long.MaxValue)
                    {
                        folded = new IntLiteralExpr((long)p, span);
                        return true;
                    }

                    return false;
                }

            case BuiltinMethodKind.TOUPPER when args is [StrLiteralExpr s]:
                folded = new StrLiteralExpr(s.Value.ToUpperInvariant(), span);
                return true;

            case BuiltinMethodKind.TOLOWER when args is [StrLiteralExpr s]:
                folded = new StrLiteralExpr(s.Value.ToLowerInvariant(), span);
                return true;

            case BuiltinMethodKind.STRLENSU when args is [StrLiteralExpr s]:
                folded = new IntLiteralExpr(new StringInfo(s.Value).LengthInTextElements, span);
                return true;

            case BuiltinMethodKind.TOSTR when args is [IntLiteralExpr n]:
                folded = new StrLiteralExpr(n.Value.ToString(CultureInfo.InvariantCulture), span);
                return true;

            case BuiltinMethodKind.UNICODE when args is [IntLiteralExpr cp]:
                if (cp.Value > 0 && cp.Value <= 0x10FFFF && cp.Value is not (>= 0xD800 and <= 0xDFFF))
                {
                    folded = new StrLiteralExpr(EastAsianStringOps.Unicode(cp.Value), span);
                    return true;
                }

                return false;

            case BuiltinMethodKind.VARSIZE when args.Length is 1 or 2
                && args[0] is StrLiteralExpr varNameExpr
                && (args.Length == 1 || args[1] is null or IntLiteralExpr):
                return TryFoldVarSize(
                    varNameExpr.Value,
                    args.Length == 2 && args[1] is IntLiteralExpr dimLit ? dimLit.Value : 0L,
                    span,
                    activeFunction,
                    out folded);
        }

        return false;
    }

    private bool TryFoldVarSize(
        string rawVarName,
        long rawDim,
        SourceSpan span,
        UserFunctionSymbol? activeFunction,
        out ExprNode? folded)
    {
        folded = null;
        string targetName = rawVarName.Trim();
        string? explicitSubFunc = null;
        int atIdx = targetName.IndexOf('@');
        if (atIdx > 0)
        {
            explicitSubFunc = targetName[(atIdx + 1)..].Trim();
            targetName = targetName[..atIdx].Trim();
        }

        if (string.IsNullOrEmpty(targetName)
            || !_symbols.TryResolveVariable(targetName, explicitSubFunc, activeFunction, out ResolvedVariable? rv)
            || rv is null
            || rv.IsByRef
            || rv.Scope == VariableScopeKind.Reference)
        {
            return false;
        }

        int dim = rawDim is >= 0 and <= 2 ? (int)rawDim : -1;
        long size;
        if (rv.IsCharaData)
        {
            int d0 = rv.ArrayRank >= 1 && rv.Dimensions.Length >= 1 ? Math.Max(1, rv.Dimensions[0]) : 1;
            int d1 = rv.ArrayRank >= 2 && rv.Dimensions.Length >= 2 ? Math.Max(1, rv.Dimensions[1]) : 1;
            int d2 = rv.ArrayRank >= 3 && rv.Dimensions.Length >= 3 ? Math.Max(1, rv.Dimensions[2]) : 1;
            size = dim switch
            {
                0 => d0,
                1 => d1,
                2 => d2,
                _ => 0L,
            };
        }
        else
        {
            int rank = rv.Dimensions.Length;
            int d0 = rank >= 1 ? Math.Max(1, rv.Dimensions[0]) : 1;
            int d1 = rank >= 2 ? Math.Max(1, rv.Dimensions[1]) : 1;
            int d2 = rank >= 3 ? Math.Max(1, rv.Dimensions[2]) : 1;
            size = dim switch
            {
                0 => d0,
                1 => rank >= 2 ? d1 : 0L,
                2 => rank >= 3 ? d2 : 0L,
                _ => 0L,
            };
        }

        folded = new IntLiteralExpr(size, span);
        return true;
    }

    private ExprNode BuildImplicitTargetExpr(SourceSpan span)
    {
        _symbols.TryResolveVariable("TARGET", null, null, out ResolvedVariable? targetSym);
        return new VariableAccessExpr(targetSym!, [new IntLiteralExpr(0, span)], IsBareArrayReference: false, span);
    }

    private static bool IsDisallowedBareMultiDim(ExprNode expr) =>
        expr is VariableAccessExpr { IsBareArrayReference: true, Subscripts.Length: 0 } va
        && (va.Variable.ArrayRank >= 2 || va.Variable.IsCharaData);

    internal static void EnsureValueExpression(ExprNode expr, string? filePath, DiagnosticBag diagnostics)
    {
        if (IsDisallowedBareMultiDim(expr))
        {
            var va = (VariableAccessExpr)expr;
            diagnostics.ReportError(
                "ERA1450",
                $"Variable '{va.Variable.Name}' requires explicit subscripts when evaluated as a scalar value.",
                va.Span,
                filePath,
                null,
                [va.Variable.Name]);
        }
    }

    private static void EnsureValueExpression(ExprNode expr, ref ParseContext ctx) =>
        EnsureValueExpression(expr, ctx.FilePath, ctx.Diagnostics);

    private ExprNode ValidateAndCoerceCaseOperandType(ExprNode expr, VariableValueKind expected, string? filePath, DiagnosticBag diagnostics)
    {
        EnsureValueExpression(expr, filePath, diagnostics);
        if (expr.ValueKind == expected)
        {
            return expr;
        }

        if (_symbols.Options.SkiaRealNumericProfile)
        {
            if (expected == VariableValueKind.Real && expr.ValueKind == VariableValueKind.Int)
            {
                return PromoteToReal(expr);
            }

            if (expected == VariableValueKind.Int && expr.ValueKind == VariableValueKind.Real)
            {
                return TruncateToInt(expr);
            }
        }

        diagnostics.ReportError(
            "ERA1451",
            $"CASE condition expression type ({expr.ValueKind}) does not match SELECTCASE expression type ({expected}).",
            expr.Span,
            filePath,
            null,
            [expr.ValueKind.ToString(), expected.ToString()]);
        return expr;
    }

    private static bool IsBinaryCaseOperator(OperatorKind op) =>
        op is OperatorKind.Equal or OperatorKind.NotEqual
            or OperatorKind.Less or OperatorKind.LessEqual
            or OperatorKind.Greater or OperatorKind.GreaterEqual
            or OperatorKind.Plus or OperatorKind.Minus or OperatorKind.Multiply or OperatorKind.Divide or OperatorKind.Modulo
            or OperatorKind.BitAnd or OperatorKind.BitOr or OperatorKind.BitXor
            or OperatorKind.ShiftLeft or OperatorKind.ShiftRight
            or OperatorKind.LogicalAnd or OperatorKind.LogicalOr or OperatorKind.LogicalXor or OperatorKind.LogicalNand or OperatorKind.LogicalNor;

    private bool ShouldStop(ref ParseContext ctx)
    {
        ErbToken cur = ctx.Stream.Current;
        if (cur.Kind == ErbTokenKind.EndOfLine)
        {
            return true;
        }

        if (cur.Kind is ErbTokenKind.CloseParen or ErbTokenKind.CloseBracket)
        {
            return true;
        }

        if (ctx.StopAtComma && cur.Kind == ErbTokenKind.Comma)
        {
            return true;
        }

        if (ctx.StopAtAssign && cur.Kind == ErbTokenKind.Operator && IsAssignmentStopOperator(cur.Operator))
        {
            return true;
        }

        if (ctx.AllowToKeyword && cur.Kind == ErbTokenKind.Identifier && cur.Text is not null)
        {
            StringComparison cmp = _symbols.Options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (cur.Text.Equals("TO", cmp))
            {
                return true;
            }
        }

        if (ctx.StopAtPxSuffix && cur.Kind == ErbTokenKind.Identifier && cur.Text is not null
            && cur.Text.Equals("px", StringComparison.OrdinalIgnoreCase)
            && ctx.Stream.Peek(1).Kind is ErbTokenKind.Comma or ErbTokenKind.EndOfLine)
        {
            return true;
        }

        return false;
    }

    private static bool IsAssignmentStopOperator(OperatorKind op) =>
        op is OperatorKind.Assign
            or OperatorKind.AssignStr
            or OperatorKind.AddAssign
            or OperatorKind.SubAssign
            or OperatorKind.MulAssign
            or OperatorKind.DivAssign
            or OperatorKind.ModAssign
            or OperatorKind.BitAndAssign
            or OperatorKind.BitOrAssign
            or OperatorKind.BitXorAssign
            or OperatorKind.ShiftLeftAssign
            or OperatorKind.ShiftRightAssign
            or OperatorKind.Equal;

    private static SourceSpan MergeSpan(SourceSpan a, SourceSpan b) =>
        new(a.FileId, a.StartLine, a.StartColumn, b.EndLine, Math.Max(a.EndColumn, b.EndColumn));

    private readonly record struct ParseContext(
        TokenStream Stream,
        UserFunctionSymbol? ActiveFunction,
        string? FilePath,
        DiagnosticBag Diagnostics,
        bool StopAtComma,
        bool StopAtAssign,
        bool AllowToKeyword,
        bool StopAtPxSuffix,
        bool InSubscript,
        ResolvedVariable? SubscriptVar,
        int SubscriptDimension,
        Action<UserFunctionSymbol>? OnUserFunctionReferenced,
        VariableValueKind? ExpectedValueKind,
        Action<string, string, SourceSpan, ImmutableArray<string>>? OnMissingFunction);
}
