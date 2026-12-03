using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    // =========================================================================
    // Direct AST Evaluation Engine (Against EmueraEngine + CallFrame)
    // =========================================================================

    private long EvalIntNode(ExprNode node, EmueraEngine engine, CallFrame? frame)
    {
        switch (node)
        {
            case IntLiteralExpr lit:
                return lit.Value;

            case RealLiteralExpr rlit:
                return BitConverter.DoubleToInt64Bits(rlit.Value);

            case CastExpr cast:
            {
                long src = EvalIntNode(cast.Operand, engine, frame);
                return cast.Kind switch
                {
                    CastKind.IntToReal => BitConverter.DoubleToInt64Bits((double)src),
                    CastKind.RealToInt => ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(src)),
                    _ => src,
                };
            }

            case UnaryExpr un:
            {
                long v = EvalIntNode(un.Operand, engine, frame);
                if (un.Operand.ValueKind == VariableValueKind.Real)
                {
                    double rv = BitConverter.Int64BitsToDouble(v);
                    return un.Operator switch
                    {
                        OperatorKind.Minus => BitConverter.DoubleToInt64Bits(-rv),
                        OperatorKind.LogicalNot => rv == 0.0 ? 1L : 0L,
                        _ => v,
                    };
                }

                return un.Operator switch
                {
                    OperatorKind.Minus => unchecked(-v),
                    OperatorKind.BitNot => ~v,
                    OperatorKind.LogicalNot => v == 0L ? 1L : 0L,
                    _ => v,
                };
            }

            case IncDecExpr inc:
            {
                Span<long> subs = stackalloc long[3];
                int subCount = EvalSubscripts(inc.Target.Subscripts, subs, engine, frame);
                long cur = ReadResolvedVariableInt(inc.Target.Variable, subs[..subCount], engine, frame);
                if (inc.Target.ValueKind == VariableValueKind.Real)
                {
                    double curD = BitConverter.Int64BitsToDouble(cur);
                    double nextD = inc.Operator == OperatorKind.Increment ? curD + 1.0 : curD - 1.0;
                    long nextBits = BitConverter.DoubleToInt64Bits(nextD);
                    WriteResolvedVariableInt(inc.Target.Variable, subs[..subCount], nextBits, engine, frame);
                    return inc.IsPostfix ? cur : nextBits;
                }

                long next = inc.Operator == OperatorKind.Increment ? unchecked(cur + 1L) : unchecked(cur - 1L);
                WriteResolvedVariableInt(inc.Target.Variable, subs[..subCount], next, engine, frame);
                return inc.IsPostfix ? cur : next;
            }

            case BinaryExpr bin:
                return EvalIntBinary(bin, engine, frame);

            case TernaryExpr tern:
                return EvalIntNode(tern.Condition, engine, frame) != 0L
                    ? EvalIntNode(tern.TrueExpr, engine, frame)
                    : EvalIntNode(tern.FalseExpr, engine, frame);

            case VariableAccessExpr va:
                return ReadVariableInt(va, engine, frame);

            case KeywordSubscriptExpr kw:
            {
                string key = EvalStrNode(kw.KeyStringExpr, engine, frame);
                IVariableStore vars = engine.RequireVariablesInterface();
                if (!vars.TryResolveKeywordIndex(kw.VariableName, kw.DimensionIndex, key, out long idx))
                {
                    throw new KeyNotFoundException($"Keyword '{key}' was not found for '{kw.VariableName}' dimension {kw.DimensionIndex}.");
                }

                return idx;
            }

            case BuiltinMethodCallExpr bm:
                return EvalBuiltinMethodInt(bm, engine, frame);

            case UserMethodCallExpr um:
                return EvalUserMethodInt(um, engine, frame);

            default:
                return 0L;
        }
    }

    private string EvalStrNode(ExprNode node, EmueraEngine engine, CallFrame? frame)
    {
        switch (node)
        {
            case StrLiteralExpr lit:
                return lit.Value;

            case StrFormExpr form:
                return EvalStrFormNode(form, engine, frame);

            case BinaryExpr { Operator: OperatorKind.Plus } concat:
                return string.Concat(EvalStrNode(concat.Left, engine, frame), EvalStrNode(concat.Right, engine, frame));

            case BinaryExpr { Operator: OperatorKind.Multiply } repeat:
            {
                string s = EvalStrNode(repeat.Left, engine, frame);
                long count = EvalIntNode(repeat.Right, engine, frame);
                if (count <= 0 || string.IsNullOrEmpty(s)) return string.Empty;
                var sb = new StringBuilder(s.Length * (int)Math.Min(count, 1024));
                for (long i = 0; i < count; i++) sb.Append(s);
                return sb.ToString();
            }

            case TernaryExpr tern:
                return EvalIntNode(tern.Condition, engine, frame) != 0L
                    ? EvalStrNode(tern.TrueExpr, engine, frame)
                    : EvalStrNode(tern.FalseExpr, engine, frame);

            case VariableAccessExpr va:
                return ReadVariableStr(va, engine, frame);

            case BuiltinMethodCallExpr bm:
                return EvalBuiltinMethodStr(bm, engine, frame);

            case UserMethodCallExpr um:
                return EvalUserMethodStr(um, engine, frame);

            default:
                return string.Empty;
        }
    }

    private long EvalIntBinary(BinaryExpr bin, EmueraEngine engine, CallFrame? frame)
    {
        if (bin.Operator is OperatorKind.LogicalAnd or OperatorKind.LogicalNand)
        {
            bool truth = EvalIntNode(bin.Left, engine, frame) != 0L && EvalIntNode(bin.Right, engine, frame) != 0L;
            if (bin.Operator == OperatorKind.LogicalNand) truth = !truth;
            return truth ? 1L : 0L;
        }

        if (bin.Operator is OperatorKind.LogicalOr or OperatorKind.LogicalNor)
        {
            bool truth = EvalIntNode(bin.Left, engine, frame) != 0L || EvalIntNode(bin.Right, engine, frame) != 0L;
            if (bin.Operator == OperatorKind.LogicalNor) truth = !truth;
            return truth ? 1L : 0L;
        }

        if (bin.Left.ValueKind == VariableValueKind.Str && bin.Right.ValueKind == VariableValueKind.Str)
        {
            string ls = EvalStrNode(bin.Left, engine, frame);
            string rs = EvalStrNode(bin.Right, engine, frame);
            int cmp = string.CompareOrdinal(ls, rs);
            return bin.Operator switch
            {
                OperatorKind.Equal => cmp == 0 ? 1L : 0L,
                OperatorKind.NotEqual => cmp != 0 ? 1L : 0L,
                OperatorKind.Less => cmp < 0 ? 1L : 0L,
                OperatorKind.LessEqual => cmp <= 0 ? 1L : 0L,
                OperatorKind.Greater => cmp > 0 ? 1L : 0L,
                OperatorKind.GreaterEqual => cmp >= 0 ? 1L : 0L,
                _ => 0L,
            };
        }

        if (bin.Left.ValueKind == VariableValueKind.Real || bin.Right.ValueKind == VariableValueKind.Real)
        {
            double l = bin.Left.ValueKind == VariableValueKind.Real
                ? BitConverter.Int64BitsToDouble(EvalIntNode(bin.Left, engine, frame))
                : (double)EvalIntNode(bin.Left, engine, frame);
            double r = bin.Right.ValueKind == VariableValueKind.Real
                ? BitConverter.Int64BitsToDouble(EvalIntNode(bin.Right, engine, frame))
                : (double)EvalIntNode(bin.Right, engine, frame);

            return bin.Operator switch
            {
                OperatorKind.Plus => BitConverter.DoubleToInt64Bits(l + r),
                OperatorKind.Minus => BitConverter.DoubleToInt64Bits(l - r),
                OperatorKind.Multiply => BitConverter.DoubleToInt64Bits(l * r),
                OperatorKind.Divide => r == 0.0 ? throw new DivideByZeroException("Real division by zero.") : BitConverter.DoubleToInt64Bits(l / r),
                OperatorKind.Modulo => r == 0.0 ? throw new DivideByZeroException("Real modulo by zero.") : BitConverter.DoubleToInt64Bits(l % r),
                OperatorKind.Less => l < r ? 1L : 0L,
                OperatorKind.LessEqual => l <= r ? 1L : 0L,
                OperatorKind.Greater => l > r ? 1L : 0L,
                OperatorKind.GreaterEqual => l >= r ? 1L : 0L,
                OperatorKind.Equal => l == r ? 1L : 0L,
                OperatorKind.NotEqual => l != r ? 1L : 0L,
                OperatorKind.LogicalXor => ((l != 0.0) ^ (r != 0.0)) ? 1L : 0L,
                _ => 0L,
            };
        }

        long lhs = EvalIntNode(bin.Left, engine, frame);
        long rhs = EvalIntNode(bin.Right, engine, frame);

        return bin.Operator switch
        {
            OperatorKind.Plus => unchecked(lhs + rhs),
            OperatorKind.Minus => unchecked(lhs - rhs),
            OperatorKind.Multiply => unchecked(lhs * rhs),
            OperatorKind.Divide => rhs == 0L ? throw new DivideByZeroException("Integer division by zero.") : (lhs == long.MinValue && rhs == -1L ? long.MinValue : lhs / rhs),
            OperatorKind.Modulo => rhs == 0L ? throw new DivideByZeroException("Integer modulo by zero.") : (lhs == long.MinValue && rhs == -1L ? 0L : lhs % rhs),
            OperatorKind.ShiftLeft => lhs << (int)rhs,
            OperatorKind.ShiftRight => lhs >> (int)rhs,
            OperatorKind.Less => lhs < rhs ? 1L : 0L,
            OperatorKind.LessEqual => lhs <= rhs ? 1L : 0L,
            OperatorKind.Greater => lhs > rhs ? 1L : 0L,
            OperatorKind.GreaterEqual => lhs >= rhs ? 1L : 0L,
            OperatorKind.Equal => lhs == rhs ? 1L : 0L,
            OperatorKind.NotEqual => lhs != rhs ? 1L : 0L,
            OperatorKind.BitAnd => lhs & rhs,
            OperatorKind.BitXor => lhs ^ rhs,
            OperatorKind.BitOr => lhs | rhs,
            OperatorKind.LogicalXor => ((lhs != 0L) ^ (rhs != 0L)) ? 1L : 0L,
            _ => 0L,
        };
    }

    private string EvalStrFormNode(StrFormExpr form, EmueraEngine engine, CallFrame? frame)
    {
        if (form.Segments.IsEmpty)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(64);
        foreach (CompiledFormSegment seg in form.Segments)
        {
            switch (seg)
            {
                case LiteralFormSegment lit:
                    sb.Append(lit.Text);
                    break;

                case ValueFormSegment valSeg:
                {
                    string raw = valSeg.Value.ValueKind == VariableValueKind.Str
                        ? EvalStrNode(valSeg.Value, engine, frame)
                        : valSeg.Value.ValueKind == VariableValueKind.Real
                            ? BitConverter.Int64BitsToDouble(EvalIntNode(valSeg.Value, engine, frame)).ToString(CultureInfo.InvariantCulture)
                            : EvalIntNode(valSeg.Value, engine, frame).ToString(CultureInfo.InvariantCulture);

                    if (valSeg.Width is null)
                    {
                        sb.Append(raw);
                    }
                    else
                    {
                        long width = EvalIntNode(valSeg.Width, engine, frame);
                        if (width <= 0)
                        {
                            sb.Append(raw);
                        }
                        else
                        {
                            int curWidth = EastAsianStringOps.GetStrlenS(raw, engine.Options.LanguageCodePage);
                            int pad = (int)width - curWidth;
                            if (pad <= 0)
                            {
                                sb.Append(raw);
                            }
                            else if (valSeg.LeftAlign)
                            {
                                sb.Append(raw).Append(' ', pad);
                            }
                            else
                            {
                                sb.Append(' ', pad).Append(raw);
                            }
                        }
                    }

                    break;
                }

                case ConditionalFormSegment condSeg:
                {
                    if (EvalIntNode(condSeg.Condition, engine, frame) != 0L)
                    {
                        sb.Append(EvalStrFormNode(condSeg.TrueBranch, engine, frame));
                    }
                    else if (condSeg.FalseBranch is not null)
                    {
                        sb.Append(EvalStrFormNode(condSeg.FalseBranch, engine, frame));
                    }

                    break;
                }
            }
        }

        return sb.ToString();
    }
}
