using System.Globalization;
using System.Text;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class CompileTimeConstantFolder
{
    private ConstantFoldResult FoldUnary(
        UnaryExpr unary,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        ConstantFoldResult inner = FoldCore(unary.Operand, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!inner.IsSuccess)
        {
            return inner;
        }

        if (inner.FoldedExpr is RealLiteralExpr rl)
        {
            return unary.Operator switch
            {
                OperatorKind.Plus => ConstantFoldResult.FromLiteral(new RealLiteralExpr(rl.Value, unary.Span)),
                OperatorKind.Minus => ConstantFoldResult.FromLiteral(new RealLiteralExpr(-rl.Value, unary.Span)),
                OperatorKind.LogicalNot => ConstantFoldResult.FromLiteral(new IntLiteralExpr(rl.Value == 0.0 ? 1L : 0L, unary.Span)),
                _ => ConstantFoldResult.Fail(unary.Span, $"unsupported real unary operator '{unary.Operator}'"),
            };
        }

        if (inner.FoldedExpr is not IntLiteralExpr il)
        {
            return ConstantFoldResult.Fail(unary.Span, $"unary operator '{unary.Operator}' requires an integer operand");
        }

        long val = unchecked(unary.Operator switch
        {
            OperatorKind.Plus => il.Value,
            OperatorKind.Minus => -il.Value,
            OperatorKind.BitNot => ~il.Value,
            OperatorKind.LogicalNot => il.Value == 0L ? 1L : 0L,
            _ => long.MinValue,
        });

        if (unary.Operator is not (OperatorKind.Plus or OperatorKind.Minus or OperatorKind.BitNot or OperatorKind.LogicalNot))
        {
            return ConstantFoldResult.Fail(unary.Span, $"unsupported unary operator '{unary.Operator}'");
        }

        return ConstantFoldResult.FromLiteral(new IntLiteralExpr(val, unary.Span));
    }

    private ConstantFoldResult FoldBinary(
        BinaryExpr binary,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        ConstantFoldResult leftRes = FoldCore(binary.Left, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!leftRes.IsSuccess)
        {
            return leftRes;
        }

        ConstantFoldResult rightRes = FoldCore(binary.Right, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!rightRes.IsSuccess)
        {
            return rightRes;
        }

        if (leftRes.FoldedExpr is IntLiteralExpr li && rightRes.FoldedExpr is IntLiteralExpr ri)
        {
            long a = li.Value;
            long b = ri.Value;
            if (binary.Operator is OperatorKind.Divide or OperatorKind.Modulo && b == 0L)
            {
                return ConstantFoldResult.Fail(binary.Span, "division by zero in constant expression");
            }

            long folded;
            unchecked
            {
                switch (binary.Operator)
                {
                    case OperatorKind.Plus: folded = a + b; break;
                    case OperatorKind.Minus: folded = a - b; break;
                    case OperatorKind.Multiply: folded = a * b; break;
                    case OperatorKind.Divide: folded = (b == -1L && a == long.MinValue) ? long.MinValue : a / b; break;
                    case OperatorKind.Modulo: folded = (b == -1L && a == long.MinValue) ? 0L : a % b; break;
                    case OperatorKind.ShiftLeft: folded = (b < 0 || b >= 64) ? 0L : (a << (int)b); break;
                    case OperatorKind.ShiftRight: folded = (b < 0 || b >= 64) ? (a < 0 ? -1L : 0L) : (a >> (int)b); break;
                    case OperatorKind.Less: folded = a < b ? 1L : 0L; break;
                    case OperatorKind.LessEqual: folded = a <= b ? 1L : 0L; break;
                    case OperatorKind.Greater: folded = a > b ? 1L : 0L; break;
                    case OperatorKind.GreaterEqual: folded = a >= b ? 1L : 0L; break;
                    case OperatorKind.Equal: folded = a == b ? 1L : 0L; break;
                    case OperatorKind.NotEqual: folded = a != b ? 1L : 0L; break;
                    case OperatorKind.BitAnd: folded = a & b; break;
                    case OperatorKind.BitXor: folded = a ^ b; break;
                    case OperatorKind.BitOr: folded = a | b; break;
                    case OperatorKind.LogicalAnd: folded = (a != 0 && b != 0) ? 1L : 0L; break;
                    case OperatorKind.LogicalNand: folded = !(a != 0 && b != 0) ? 1L : 0L; break;
                    case OperatorKind.LogicalOr: folded = (a != 0 || b != 0) ? 1L : 0L; break;
                    case OperatorKind.LogicalNor: folded = !(a != 0 || b != 0) ? 1L : 0L; break;
                    case OperatorKind.LogicalXor: folded = ((a != 0) != (b != 0)) ? 1L : 0L; break;
                    default:
                        return ConstantFoldResult.Fail(binary.Span, $"unsupported integer operator '{binary.Operator}'");
                }
            }

            return ConstantFoldResult.FromLiteral(new IntLiteralExpr(folded, binary.Span));
        }

        if ((leftRes.FoldedExpr is RealLiteralExpr || rightRes.FoldedExpr is RealLiteralExpr)
            && leftRes.FoldedExpr is IntLiteralExpr or RealLiteralExpr
            && rightRes.FoldedExpr is IntLiteralExpr or RealLiteralExpr)
        {
            double a = leftRes.FoldedExpr is RealLiteralExpr lr ? lr.Value : ((IntLiteralExpr)leftRes.FoldedExpr).Value;
            double b = rightRes.FoldedExpr is RealLiteralExpr rr ? rr.Value : ((IntLiteralExpr)rightRes.FoldedExpr).Value;
            if (binary.Operator is OperatorKind.Divide or OperatorKind.Modulo && b == 0.0)
            {
                return ConstantFoldResult.Fail(binary.Span, "real division or modulo by zero");
            }

            return binary.Operator switch
            {
                OperatorKind.Plus => ConstantFoldResult.FromLiteral(new RealLiteralExpr(a + b, binary.Span)),
                OperatorKind.Minus => ConstantFoldResult.FromLiteral(new RealLiteralExpr(a - b, binary.Span)),
                OperatorKind.Multiply => ConstantFoldResult.FromLiteral(new RealLiteralExpr(a * b, binary.Span)),
                OperatorKind.Divide => ConstantFoldResult.FromLiteral(new RealLiteralExpr(a / b, binary.Span)),
                OperatorKind.Modulo => ConstantFoldResult.FromLiteral(new RealLiteralExpr(a % b, binary.Span)),
                OperatorKind.Equal => ConstantFoldResult.FromLiteral(new IntLiteralExpr(a == b ? 1L : 0L, binary.Span)),
                OperatorKind.NotEqual => ConstantFoldResult.FromLiteral(new IntLiteralExpr(a != b ? 1L : 0L, binary.Span)),
                OperatorKind.Less => ConstantFoldResult.FromLiteral(new IntLiteralExpr(a < b ? 1L : 0L, binary.Span)),
                OperatorKind.LessEqual => ConstantFoldResult.FromLiteral(new IntLiteralExpr(a <= b ? 1L : 0L, binary.Span)),
                OperatorKind.Greater => ConstantFoldResult.FromLiteral(new IntLiteralExpr(a > b ? 1L : 0L, binary.Span)),
                OperatorKind.GreaterEqual => ConstantFoldResult.FromLiteral(new IntLiteralExpr(a >= b ? 1L : 0L, binary.Span)),
                _ => ConstantFoldResult.Fail(binary.Span, $"unsupported real operator '{binary.Operator}'"),
            };
        }

        if (leftRes.FoldedExpr is StrLiteralExpr ls && rightRes.FoldedExpr is StrLiteralExpr rs)
        {
            switch (binary.Operator)
            {
                case OperatorKind.Plus:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(string.Concat(ls.Value, rs.Value), binary.Span));
                case OperatorKind.Equal:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(string.Equals(ls.Value, rs.Value, StringComparison.Ordinal) ? 1L : 0L, binary.Span));
                case OperatorKind.NotEqual:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(!string.Equals(ls.Value, rs.Value, StringComparison.Ordinal) ? 1L : 0L, binary.Span));
                case OperatorKind.Less:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(string.CompareOrdinal(ls.Value, rs.Value) < 0 ? 1L : 0L, binary.Span));
                case OperatorKind.LessEqual:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(string.CompareOrdinal(ls.Value, rs.Value) <= 0 ? 1L : 0L, binary.Span));
                case OperatorKind.Greater:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(string.CompareOrdinal(ls.Value, rs.Value) > 0 ? 1L : 0L, binary.Span));
                case OperatorKind.GreaterEqual:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(string.CompareOrdinal(ls.Value, rs.Value) >= 0 ? 1L : 0L, binary.Span));
                default:
                    return ConstantFoldResult.Fail(binary.Span, $"unsupported string operator '{binary.Operator}'");
            }
        }

        if (binary.Operator == OperatorKind.Multiply
            && leftRes.FoldedExpr is StrLiteralExpr mulStr
            && rightRes.FoldedExpr is IntLiteralExpr mulCount)
        {
            if (mulCount.Value <= 0 || mulStr.Value.Length == 0)
            {
                return ConstantFoldResult.FromLiteral(new StrLiteralExpr(string.Empty, binary.Span));
            }

            if (mulCount.Value > MaxRepeatedStringLength
                || (long)mulStr.Value.Length * mulCount.Value > MaxRepeatedStringLength)
            {
                return ConstantFoldResult.Fail(binary.Span, "repeated string constant exceeds maximum allowed length");
            }

            int count = (int)mulCount.Value;
            var sb = new StringBuilder(mulStr.Value.Length * count);
            for (int i = 0; i < count; i++)
            {
                sb.Append(mulStr.Value);
            }

            return ConstantFoldResult.FromLiteral(new StrLiteralExpr(sb.ToString(), binary.Span));
        }

        return ConstantFoldResult.Fail(binary.Span, $"incompatible operand types for operator '{binary.Operator}'");
    }

    private ConstantFoldResult FoldTernary(
        TernaryExpr ternary,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        ConstantFoldResult condRes = FoldCore(ternary.Condition, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!condRes.IsSuccess)
        {
            return condRes;
        }

        if (condRes.FoldedExpr is not IntLiteralExpr condInt)
        {
            return ConstantFoldResult.Fail(ternary.Condition.Span, "ternary condition must fold to an integer");
        }

        ExprNode branch = condInt.Value != 0L ? ternary.TrueExpr : ternary.FalseExpr;
        return FoldCore(branch, activeFunction, filePath, lineNo, depth, strFormDepth);
    }

    private ConstantFoldResult FoldStrForm(
        StrFormExpr strForm,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (strForm.Segments.IsDefaultOrEmpty)
        {
            return ConstantFoldResult.FromLiteral(new StrLiteralExpr(string.Empty, strForm.Span));
        }

        var sb = new StringBuilder();
        int codePage = _config.RuntimeOptions.LanguageCodePage;

        foreach (CompiledFormSegment seg in strForm.Segments)
        {
            switch (seg)
            {
                case LiteralFormSegment lit:
                    sb.Append(lit.Text);
                    break;

                case ValueFormSegment valSeg:
                {
                    ConstantFoldResult valRes = FoldCore(valSeg.Value, activeFunction, filePath, lineNo, depth, strFormDepth);
                    if (!valRes.IsSuccess)
                    {
                        return valRes;
                    }

                    string rawText = valRes.FoldedExpr switch
                    {
                        StrLiteralExpr s => s.Value,
                        IntLiteralExpr i => i.Value.ToString(CultureInfo.InvariantCulture),
                        RealLiteralExpr r => r.Value.ToString(CultureInfo.InvariantCulture),
                        _ => string.Empty,
                    };

                    if (valSeg.Width is null)
                    {
                        sb.Append(rawText);
                    }
                    else
                    {
                        ConstantFoldResult widthRes = FoldCore(valSeg.Width, activeFunction, filePath, lineNo, depth, strFormDepth);
                        if (!widthRes.IsSuccess)
                        {
                            return widthRes;
                        }

                        if (widthRes.FoldedExpr is not IntLiteralExpr widthInt)
                        {
                            return ConstantFoldResult.Fail(valSeg.Width.Span, "FORM format width must be an integer constant");
                        }

                        AppendFormattedWidth(sb, rawText, widthInt.Value, valSeg.LeftAlign, codePage);
                    }

                    break;
                }

                case ConditionalFormSegment condSeg:
                {
                    ConstantFoldResult condRes = FoldCore(condSeg.Condition, activeFunction, filePath, lineNo, depth, strFormDepth);
                    if (!condRes.IsSuccess)
                    {
                        return condRes;
                    }

                    if (condRes.FoldedExpr is not IntLiteralExpr condInt)
                    {
                        return ConstantFoldResult.Fail(condSeg.Condition.Span, "FORM conditional expression must be an integer constant");
                    }

                    StrFormExpr? chosen = condInt.Value != 0L ? condSeg.TrueBranch : condSeg.FalseBranch;
                    if (chosen is not null)
                    {
                        ConstantFoldResult branchRes = FoldStrForm(chosen, activeFunction, filePath, lineNo, depth + 1, strFormDepth);
                        if (!branchRes.IsSuccess)
                        {
                            return branchRes;
                        }

                        if (branchRes.FoldedExpr is StrLiteralExpr branchStr)
                        {
                            sb.Append(branchStr.Value);
                        }
                    }

                    break;
                }

                default:
                    return ConstantFoldResult.Fail(seg.Span, $"unsupported FORM segment '{seg.GetType().Name}'");
            }
        }

        return ConstantFoldResult.FromLiteral(new StrLiteralExpr(sb.ToString(), strForm.Span));
    }

    private static void AppendFormattedWidth(StringBuilder sb, string rawText, long width, bool leftAlign, int codePage)
    {
        if (width <= 0)
        {
            sb.Append(rawText);
            return;
        }

        int curWidth = EastAsianStringOps.GetStrlenS(rawText, codePage);
        int pad = (int)Math.Min(int.MaxValue, width) - curWidth;
        if (pad <= 0)
        {
            sb.Append(rawText);
        }
        else if (leftAlign)
        {
            sb.Append(rawText).Append(' ', pad);
        }
        else
        {
            sb.Append(' ', pad).Append(rawText);
        }
    }

    private ConstantFoldResult FoldKeywordSubscript(
        KeywordSubscriptExpr kwSub,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        ConstantFoldResult keyRes = FoldCore(kwSub.KeyStringExpr, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!keyRes.IsSuccess)
        {
            return keyRes;
        }

        if (keyRes.FoldedExpr is not StrLiteralExpr keyStr)
        {
            return ConstantFoldResult.Fail(kwSub.KeyStringExpr.Span, "keyword subscript must fold to a string constant");
        }

        if (_symbols.External.KeywordResolver is not null
            && _symbols.External.KeywordResolver(kwSub.VariableName, kwSub.DimensionIndex, keyStr.Value, out long resolved))
        {
            return ConstantFoldResult.FromLiteral(new IntLiteralExpr(resolved, kwSub.Span));
        }

        return ConstantFoldResult.Fail(kwSub.Span, $"keyword '{keyStr.Value}' could not be resolved for '{kwSub.VariableName}'");
    }
}
