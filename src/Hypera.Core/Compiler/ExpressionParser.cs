using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Full Emuera expression parser with exact operator precedence, constant folding,
/// variable subscript &amp; keyword resolution, <c>AllowFunctionOverloading</c> method binding,
/// <c>ref</c> array argument validation, and <c>SELECTCASE</c> clause parsing.
/// </summary>
public sealed partial class ExpressionParser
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
