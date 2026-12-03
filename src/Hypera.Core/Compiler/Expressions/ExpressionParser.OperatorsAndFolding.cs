using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class ExpressionParser
{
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
}
