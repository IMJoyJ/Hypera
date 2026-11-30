using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Compiler;

/// <summary>
/// Result of attempting to fold an <see cref="ExprNode"/> to a compile-time constant literal.
/// </summary>
public readonly record struct ConstantFoldResult(
    ExprNode? FoldedExpr,
    SourceSpan FailureSpan,
    string? FailureReason)
{
    public bool IsSuccess => FoldedExpr is not null;

    public static ConstantFoldResult FromLiteral(ExprNode literal) =>
        new(literal, default, null);

    public static ConstantFoldResult Fail(SourceSpan span, string reason) =>
        new(null, span, reason);
}

/// <summary>
/// Lightweight, allocation-minimal compile-time constant folder for <c>#DIM</c>/<c>#DIMS</c> initializers,
/// array dimensions, <c>#LOCALSIZE</c>/<c>#LOCALSSIZE</c>, and <c>@Function</c> default parameters.
/// Evaluates pure literals, operators, <c>#DIM(S) CONST</c> references, <c>GAMEBASE_*</c> / config / replace
/// constants, foldable <c>FORM</c> strings, and upstream <c>CanRestructure=true</c> built-in methods purely
/// at compile time with zero runtime overhead.
/// </summary>
public sealed class CompileTimeConstantFolder
{
    private const int MaxFoldDepth = 64;
    private const int MaxStrFormDepth = 8;
    private const int MaxRepeatedStringLength = 10_000_000;

    private static readonly IReadOnlyDictionary<ConfigCode, object> DefaultConfigValues =
        ConfigLoader.CreateDefaultConfigValues();

    private readonly SymbolTable _symbols;
    private readonly ConfigLoadResult _config;
    private readonly GameBaseData _gameBase;
    private readonly ErbLexer? _lexer;
    private readonly ExpressionParser? _expressionParser;
    private readonly Func<GameData>? _lazyGameDataProvider;

    private GameData? _cachedGameData;
    private RegexCache? _regexCache;

    public CompileTimeConstantFolder(
        SymbolTable symbols,
        ConfigLoadResult? config = null,
        GameBaseData? gameBase = null,
        ErbLexer? lexer = null,
        ExpressionParser? expressionParser = null,
        Func<GameData>? lazyGameDataProvider = null,
        GameData? preloadedGameData = null)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        _symbols = symbols;
        _config = config ?? CreateDefaultConfigResult(symbols.Options);
        _cachedGameData = preloadedGameData;
        _gameBase = gameBase ?? preloadedGameData?.GameBase ?? GameBaseData.Default;
        _lexer = lexer;
        _expressionParser = expressionParser;
        _lazyGameDataProvider = lazyGameDataProvider;
    }

    public ConstantFoldResult TryFold(
        ExprNode expr,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ArgumentNullException.ThrowIfNull(expr);
        return FoldCore(expr, activeFunction, filePath, lineNo, depth: 0, strFormDepth: 0);
    }

    public bool TryFoldInt(
        ExprNode expr,
        out long value,
        out SourceSpan failureSpan,
        out string? failureReason,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ConstantFoldResult res = TryFold(expr, activeFunction, filePath, lineNo);
        if (res.FoldedExpr is IntLiteralExpr il)
        {
            value = il.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        value = 0L;
        if (res.IsSuccess)
        {
            failureSpan = expr.Span;
            failureReason = $"expected integer constant, got {res.FoldedExpr!.ValueKind}";
            return false;
        }

        failureSpan = res.FailureSpan;
        failureReason = res.FailureReason;
        return false;
    }

    public bool TryFoldReal(
        ExprNode expr,
        out double value,
        out SourceSpan failureSpan,
        out string? failureReason,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ConstantFoldResult res = TryFold(expr, activeFunction, filePath, lineNo);
        if (res.FoldedExpr is RealLiteralExpr rl)
        {
            value = rl.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        if (res.FoldedExpr is IntLiteralExpr il)
        {
            value = (double)il.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        value = 0.0;
        if (res.IsSuccess)
        {
            failureSpan = expr.Span;
            failureReason = $"expected numeric constant, got {res.FoldedExpr!.ValueKind}";
            return false;
        }

        failureSpan = res.FailureSpan;
        failureReason = res.FailureReason;
        return false;
    }

    public bool TryFoldStr(
        ExprNode expr,
        out string value,
        out SourceSpan failureSpan,
        out string? failureReason,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ConstantFoldResult res = TryFold(expr, activeFunction, filePath, lineNo);
        if (res.FoldedExpr is StrLiteralExpr sl)
        {
            value = sl.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        value = string.Empty;
        if (res.IsSuccess)
        {
            failureSpan = expr.Span;
            failureReason = $"expected string constant, got {res.FoldedExpr!.ValueKind}";
            return false;
        }

        failureSpan = res.FailureSpan;
        failureReason = res.FailureReason;
        return false;
    }

    private ConstantFoldResult FoldCore(
        ExprNode expr,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (depth >= MaxFoldDepth)
        {
            return ConstantFoldResult.Fail(expr.Span, "constant expression nesting depth exceeded");
        }

        switch (expr)
        {
            case IntLiteralExpr il:
                return ConstantFoldResult.FromLiteral(il);

            case RealLiteralExpr rl:
                return ConstantFoldResult.FromLiteral(rl);

            case StrLiteralExpr sl:
                return ConstantFoldResult.FromLiteral(sl);

            case CastExpr cast:
            {
                ConstantFoldResult inner = FoldCore(cast.Operand, activeFunction, filePath, lineNo, depth + 1, strFormDepth);
                if (!inner.IsSuccess)
                {
                    return inner;
                }

                if (cast.Kind == CastKind.IntToReal && inner.FoldedExpr is IntLiteralExpr cil)
                {
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr((double)cil.Value, cast.Span));
                }

                if (cast.Kind == CastKind.RealToInt && inner.FoldedExpr is RealLiteralExpr crl)
                {
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(ExpressionParser.TruncateDoubleToInt64(crl.Value), cast.Span));
                }

                return ConstantFoldResult.Fail(cast.Span, $"cannot fold cast '{cast.Kind}' on '{inner.FoldedExpr?.ValueKind}'");
            }

            case UnaryExpr unary:
                return FoldUnary(unary, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case BinaryExpr binary:
                return FoldBinary(binary, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case TernaryExpr ternary:
                return FoldTernary(ternary, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case VariableAccessExpr varAccess:
                return FoldVariableAccess(varAccess, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case StrFormExpr strForm:
                return FoldStrForm(strForm, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case KeywordSubscriptExpr kwSub:
                return FoldKeywordSubscript(kwSub, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case BuiltinMethodCallExpr builtinCall:
                return FoldBuiltinMethod(builtinCall, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case UserMethodCallExpr userCall:
                return ConstantFoldResult.Fail(userCall.Span, $"user function '@{userCall.FunctionName}' cannot be evaluated at compile time");

            case IncDecExpr incDec:
                return ConstantFoldResult.Fail(incDec.Span, $"increment/decrement on '{incDec.Target.Variable.Name}' cannot be evaluated at compile time");

            default:
                return ConstantFoldResult.Fail(expr.Span, $"expression node '{expr.GetType().Name}' is not a compile-time constant");
        }
    }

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

    private ConstantFoldResult FoldVariableAccess(
        VariableAccessExpr varAccess,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        ResolvedVariable v = varAccess.Variable;

        // 1. User #DIM(S) CONST (scalar or 1D array element)
        if (v.Scope == VariableScopeKind.Constant && v.IsConst && !v.IsCalc)
        {
            long idx = 0L;
            if (varAccess.Subscripts.Length == 1)
            {
                ConstantFoldResult subRes = FoldCore(varAccess.Subscripts[0], activeFunction, filePath, lineNo, depth, strFormDepth);
                if (!subRes.IsSuccess)
                {
                    return subRes;
                }

                if (subRes.FoldedExpr is not IntLiteralExpr idxLit)
                {
                    return ConstantFoldResult.Fail(varAccess.Subscripts[0].Span, $"subscript of constant '{v.Name}' must be an integer constant");
                }

                idx = idxLit.Value;
            }
            else if (varAccess.Subscripts.Length > 1)
            {
                return ConstantFoldResult.Fail(varAccess.Span, $"constant '{v.Name}' does not support multi-dimensional subscripts");
            }

            if (v.ValueKind == VariableValueKind.Int)
            {
                if ((ulong)idx < (ulong)v.DefaultIntValues.Length)
                {
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(v.DefaultIntValues[(int)idx], varAccess.Span));
                }

                return ConstantFoldResult.Fail(varAccess.Span, $"constant array index {idx} out of range for '{v.Name}'");
            }

            if (v.ValueKind == VariableValueKind.Real)
            {
                if ((ulong)idx < (ulong)v.DefaultIntValues.Length)
                {
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(BitConverter.Int64BitsToDouble(v.DefaultIntValues[(int)idx]), varAccess.Span));
                }

                return ConstantFoldResult.Fail(varAccess.Span, $"constant array index {idx} out of range for '{v.Name}'");
            }

            if ((ulong)idx < (ulong)v.DefaultStrValues.Length)
            {
                return ConstantFoldResult.FromLiteral(new StrLiteralExpr(v.DefaultStrValues[(int)idx], varAccess.Span));
            }

            return ConstantFoldResult.Fail(varAccess.Span, $"constant array index {idx} out of range for '{v.Name}'");
        }

        // 2. Compile-time read-only built-in scalar constants (GAMEBASE_*, __INT_MAX__, __INT_MIN__, DRAWLINESTR, MONEYLABEL, etc.)
        if (v.IsCalc && v.IsReadOnly && varAccess.Subscripts.Length == 0)
        {
            if (TryFoldReadOnlyCalcVar(v.Name, activeFunction, filePath, lineNo, varAccess.Span, out ExprNode? calcLit) && calcLit is not null)
            {
                return ConstantFoldResult.FromLiteral(calcLit);
            }

            return ConstantFoldResult.Fail(varAccess.Span, $"runtime variable '{v.Name}' cannot be evaluated at compile time");
        }

        // 3. Read-only CSV constant 1D arrays (ITEMPRICE, ABLNAME, TALENTNAME, etc.)
        if (v.IsConst && v.IsReadOnly && !v.IsCalc && v.ArrayRank == 1 && varAccess.Subscripts.Length <= 1)
        {
            long idx = 0L;
            if (varAccess.Subscripts.Length == 1)
            {
                ConstantFoldResult subRes = FoldCore(varAccess.Subscripts[0], activeFunction, filePath, lineNo, depth, strFormDepth);
                if (!subRes.IsSuccess)
                {
                    return subRes;
                }

                if (subRes.FoldedExpr is not IntLiteralExpr idxLit)
                {
                    return ConstantFoldResult.Fail(varAccess.Subscripts[0].Span, $"subscript of '{v.Name}' must be an integer constant");
                }

                idx = idxLit.Value;
            }

            GameData? gd = GetGameData();
            if (gd is not null)
            {
                if (v.Name.Equals("ITEMPRICE", StringComparison.OrdinalIgnoreCase))
                {
                    long price = (ulong)idx < (ulong)gd.ItemPrices.Count ? gd.ItemPrices[(int)idx] : 0L;
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(price, varAccess.Span));
                }

                if (v.ValueKind == VariableValueKind.Str)
                {
                    string tableKey = v.Name.ToUpperInvariant();
                    if (gd.NameTables.TryGetValue(tableKey, out CsvNameTable? table))
                    {
                        string text = (ulong)idx < (ulong)table.Length ? table[(int)idx] : string.Empty;
                        return ConstantFoldResult.FromLiteral(new StrLiteralExpr(text, varAccess.Span));
                    }
                }
            }
        }

        return ConstantFoldResult.Fail(varAccess.Span, $"non-constant variable '{v.Name}'");
    }

    private bool TryFoldReadOnlyCalcVar(
        string name,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        SourceSpan span,
        out ExprNode? literal)
    {
        literal = null;
        ReplaceConfiguration rep = _symbols.External.ReplaceConfig;

        switch (name.ToUpperInvariant())
        {
            case "GAMEBASE_AUTHOR":
            case "GAMEBASE_AUTHER":
                literal = new StrLiteralExpr(_gameBase.Author, span);
                return true;
            case "GAMEBASE_TITLE":
                literal = new StrLiteralExpr(_gameBase.Title, span);
                return true;
            case "GAMEBASE_INFO":
                literal = new StrLiteralExpr(_gameBase.Info, span);
                return true;
            case "GAMEBASE_YEAR":
                literal = new StrLiteralExpr(_gameBase.Year, span);
                return true;
            case "GAMEBASE_URL":
                literal = new StrLiteralExpr(_gameBase.Url, span);
                return true;
            case "GAMEBASE_VERSIONNAME":
                literal = new StrLiteralExpr(_gameBase.VersionName, span);
                return true;
            case "GAMEBASE_GAMECODE":
                literal = new IntLiteralExpr(_gameBase.Code, span);
                return true;
            case "GAMEBASE_VERSION":
                literal = new IntLiteralExpr(_gameBase.Version, span);
                return true;
            case "GAMEBASE_ALLOWVERSION":
                literal = new IntLiteralExpr(_gameBase.AllowVersion, span);
                return true;
            case "GAMEBASE_DEFAULTCHARA":
                literal = new IntLiteralExpr(_gameBase.DefaultChara, span);
                return true;
            case "GAMEBASE_NOITEM":
                literal = new IntLiteralExpr(_gameBase.NoItem, span);
                return true;
            case "__INT_MAX__":
                literal = new IntLiteralExpr(long.MaxValue, span);
                return true;
            case "__INT_MIN__":
                literal = new IntLiteralExpr(long.MinValue, span);
                return true;
            case "EMUERA_VERSION":
                literal = new StrLiteralExpr("Hypera 1.0", span);
                return true;
            case "MONEYLABEL":
                literal = new StrLiteralExpr(rep.MoneyLabel, span);
                return true;
            case "DRAWLINESTR":
                literal = new StrLiteralExpr(
                    BuildCompileTimeLineString(string.IsNullOrEmpty(rep.DrawLineString) ? "-" : rep.DrawLineString),
                    span);
                return true;
            case "__FILE__":
                literal = new StrLiteralExpr(
                    _symbols.External.IsDebugMode ? ExtractFileName(filePath) : string.Empty,
                    span);
                return true;
            case "__FUNCTION__":
                literal = new StrLiteralExpr(
                    _symbols.External.IsDebugMode ? (activeFunction?.Name ?? string.Empty) : string.Empty,
                    span);
                return true;
            case "__LINE__":
                literal = new IntLiteralExpr(
                    _symbols.External.IsDebugMode ? (lineNo > 0 ? lineNo : -1L) : 0L,
                    span);
                return true;
            default:
                return false;
        }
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

    private ConstantFoldResult FoldBuiltinMethod(
        BuiltinMethodCallExpr call,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        BuiltinMethodKind kind = call.Method.Kind;
        ImmutableArray<ExprNode?> rawArgs = call.Arguments;
        SourceSpan span = call.Span;

        // Methods whose first argument is a variable reference (NOT evaluated as a scalar value)
        switch (kind)
        {
            case BuiltinMethodKind.GETNUM:
                return FoldGetNum(rawArgs, span, activeFunction, filePath, lineNo, depth, strFormDepth);

            case BuiltinMethodKind.ERDNAME:
                return FoldErdName(rawArgs, span, activeFunction, filePath, lineNo, depth, strFormDepth);

            case BuiltinMethodKind.FINDELEMENT:
            case BuiltinMethodKind.FINDLASTELEMENT:
                return FoldFindElementOnConstArray(kind == BuiltinMethodKind.FINDLASTELEMENT, rawArgs, span, activeFunction, filePath, lineNo, depth, strFormDepth);

            case BuiltinMethodKind.STRJOIN:
                return FoldStrJoinOnConstArray(rawArgs, span, activeFunction, filePath, lineNo, depth, strFormDepth);
        }

        // Reject known non-restructurable methods early before folding arguments
        if (!IsFoldableValueMethod(kind))
        {
            return ConstantFoldResult.Fail(span, $"runtime method '{kind}' cannot be evaluated at compile time");
        }

        // Fold all provided arguments to constant literals
        ExprNode?[] foldedArgs = rawArgs.Length == 0 ? [] : new ExprNode?[rawArgs.Length];
        for (int i = 0; i < rawArgs.Length; i++)
        {
            ExprNode? arg = rawArgs[i];
            if (arg is null)
            {
                foldedArgs[i] = null;
                continue;
            }

            ConstantFoldResult argRes = FoldCore(arg, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!argRes.IsSuccess)
            {
                return argRes;
            }

            foldedArgs[i] = argRes.FoldedExpr;
        }

        int codePage = _config.RuntimeOptions.LanguageCodePage;
        ReplaceConfiguration rep = _symbols.External.ReplaceConfig;

        try
        {
            switch (kind)
            {
                // Math (pure)
                case BuiltinMethodKind.ABS when foldedArgs is [IntLiteralExpr x]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Abs(x.Value), span));

                case BuiltinMethodKind.SIGN when foldedArgs is [IntLiteralExpr x]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Sign(x.Value), span));

                case BuiltinMethodKind.SQRT when foldedArgs is [IntLiteralExpr x]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Sqrt(x.Value), span));

                case BuiltinMethodKind.CBRT when foldedArgs is [IntLiteralExpr x]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Cbrt(x.Value), span));

                case BuiltinMethodKind.LOG when foldedArgs is [IntLiteralExpr x]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Log(x.Value), span));

                case BuiltinMethodKind.LOG10 when foldedArgs is [IntLiteralExpr x]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Log10(x.Value), span));

                case BuiltinMethodKind.EXPONENT when foldedArgs is [IntLiteralExpr x]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Exponent(x.Value), span));

                case BuiltinMethodKind.POWER when foldedArgs is [IntLiteralExpr b, IntLiteralExpr e]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Power(b.Value, e.Value), span));

                case BuiltinMethodKind.POWER when foldedArgs is [RealLiteralExpr rb, RealLiteralExpr re]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Pow(rb.Value, re.Value), span));

                case BuiltinMethodKind.ROUND when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Round(rv.Value), span));

                case BuiltinMethodKind.FLOOR when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Floor(rv.Value), span));

                case BuiltinMethodKind.CEIL when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Ceiling(rv.Value), span));

                case BuiltinMethodKind.SIN when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Sin(rv.Value), span));

                case BuiltinMethodKind.COS when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Cos(rv.Value), span));

                case BuiltinMethodKind.TAN when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Tan(rv.Value), span));

                case BuiltinMethodKind.ASIN when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Asin(rv.Value), span));

                case BuiltinMethodKind.ACOS when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Acos(rv.Value), span));

                case BuiltinMethodKind.ATAN when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Atan(rv.Value), span));

                case BuiltinMethodKind.AbsReal when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Abs(rv.Value), span));

                case BuiltinMethodKind.SqrtReal when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Sqrt(rv.Value), span));

                case BuiltinMethodKind.CbrtReal when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Cbrt(rv.Value), span));

                case BuiltinMethodKind.LogReal when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Log(rv.Value), span));

                case BuiltinMethodKind.Log10Real when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Log10(rv.Value), span));

                case BuiltinMethodKind.ExponentReal when foldedArgs is [RealLiteralExpr rv]:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Exp(rv.Value), span));

                case BuiltinMethodKind.LimitReal when foldedArgs is [RealLiteralExpr rv, RealLiteralExpr rlo, RealLiteralExpr rhi] && rlo.Value <= rhi.Value:
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(Math.Clamp(rv.Value, rlo.Value, rhi.Value), span));

                case BuiltinMethodKind.MinReal when foldedArgs.Length >= 1 && foldedArgs[0] is RealLiteralExpr firstMinR:
                {
                    double best = firstMinR.Value;
                    for (int i = 1; i < foldedArgs.Length; i++)
                    {
                        if (foldedArgs[i] is not RealLiteralExpr cur)
                        {
                            return ConstantFoldResult.Fail(span, "MIN requires real constant arguments");
                        }

                        if (cur.Value < best) best = cur.Value;
                    }

                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(best, span));
                }

                case BuiltinMethodKind.MaxReal when foldedArgs.Length >= 1 && foldedArgs[0] is RealLiteralExpr firstMaxR:
                {
                    double best = firstMaxR.Value;
                    for (int i = 1; i < foldedArgs.Length; i++)
                    {
                        if (foldedArgs[i] is not RealLiteralExpr cur)
                        {
                            return ConstantFoldResult.Fail(span, "MAX requires real constant arguments");
                        }

                        if (cur.Value > best) best = cur.Value;
                    }

                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr(best, span));
                }

                case BuiltinMethodKind.LIMIT when foldedArgs is [IntLiteralExpr v, IntLiteralExpr lo, IntLiteralExpr hi]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.Limit(v.Value, lo.Value, hi.Value), span));

                case BuiltinMethodKind.INRANGE when foldedArgs is [IntLiteralExpr v, IntLiteralExpr lo, IntLiteralExpr hi]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.InRange(v.Value, lo.Value, hi.Value), span));

                case BuiltinMethodKind.GETBIT when foldedArgs is [IntLiteralExpr v, IntLiteralExpr bit]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(SpanBuiltins.GetBit(v.Value, bit.Value), span));

                case BuiltinMethodKind.MIN when foldedArgs.Length >= 1 && foldedArgs[0] is IntLiteralExpr firstMin:
                {
                    long best = firstMin.Value;
                    for (int i = 1; i < foldedArgs.Length; i++)
                    {
                        if (foldedArgs[i] is not IntLiteralExpr cur)
                        {
                            return ConstantFoldResult.Fail(span, "MIN requires integer constant arguments");
                        }

                        if (cur.Value < best) best = cur.Value;
                    }

                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(best, span));
                }

                case BuiltinMethodKind.MAX when foldedArgs.Length >= 1 && foldedArgs[0] is IntLiteralExpr firstMax:
                {
                    long best = firstMax.Value;
                    for (int i = 1; i < foldedArgs.Length; i++)
                    {
                        if (foldedArgs[i] is not IntLiteralExpr cur)
                        {
                            return ConstantFoldResult.Fail(span, "MAX requires integer constant arguments");
                        }

                        if (cur.Value > best) best = cur.Value;
                    }

                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(best, span));
                }

                case BuiltinMethodKind.GROUPMATCH when foldedArgs.Length >= 2 && foldedArgs[0] is not null:
                {
                    long count = 0L;
                    if (foldedArgs[0] is IntLiteralExpr keyI)
                    {
                        for (int i = 1; i < foldedArgs.Length; i++)
                        {
                            if (foldedArgs[i] is IntLiteralExpr cand && cand.Value == keyI.Value) count++;
                        }
                    }
                    else if (foldedArgs[0] is StrLiteralExpr keyS)
                    {
                        for (int i = 1; i < foldedArgs.Length; i++)
                        {
                            if (foldedArgs[i] is StrLiteralExpr cand && string.Equals(cand.Value, keyS.Value, StringComparison.Ordinal)) count++;
                        }
                    }

                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(count, span));
                }

                case BuiltinMethodKind.NOSAMES when foldedArgs.Length >= 2:
                {
                    bool allDistinct = true;
                    for (int i = 0; i < foldedArgs.Length && allDistinct; i++)
                    {
                        for (int j = i + 1; j < foldedArgs.Length; j++)
                        {
                            if (LiteralsEqual(foldedArgs[i], foldedArgs[j]))
                            {
                                allDistinct = false;
                                break;
                            }
                        }
                    }

                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(allDistinct ? 1L : 0L, span));
                }

                case BuiltinMethodKind.ALLSAMES when foldedArgs.Length >= 2:
                {
                    bool allSame = true;
                    for (int i = 1; i < foldedArgs.Length; i++)
                    {
                        if (!LiteralsEqual(foldedArgs[0], foldedArgs[i]))
                        {
                            allSame = false;
                            break;
                        }
                    }

                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(allSame ? 1L : 0L, span));
                }

                // String operations (pure)
                case BuiltinMethodKind.TOUPPER when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.ToUpper(s.Value), span));

                case BuiltinMethodKind.TOLOWER when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.ToLower(s.Value), span));

                case BuiltinMethodKind.TOHALF when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.ToHalf(s.Value), span));

                case BuiltinMethodKind.TOFULL when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.ToFull(s.Value), span));

                case BuiltinMethodKind.TOSTR when foldedArgs.Length is 1 or 2 && foldedArgs[0] is IntLiteralExpr n:
                {
                    string fmt = foldedArgs.Length == 2 && foldedArgs[1] is StrLiteralExpr fs ? fs.Value : string.Empty;
                    string result = string.IsNullOrEmpty(fmt)
                        ? n.Value.ToString(CultureInfo.InvariantCulture)
                        : n.Value.ToString(fmt, CultureInfo.InvariantCulture);
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(result, span));
                }

                case BuiltinMethodKind.TOSTR when foldedArgs.Length is 1 or 2 && foldedArgs[0] is RealLiteralExpr rn:
                {
                    string fmt = foldedArgs.Length == 2 && foldedArgs[1] is StrLiteralExpr fs ? fs.Value : string.Empty;
                    string result = string.IsNullOrEmpty(fmt)
                        ? rn.Value.ToString(CultureInfo.InvariantCulture)
                        : rn.Value.ToString(fmt, CultureInfo.InvariantCulture);
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(result, span));
                }

                case BuiltinMethodKind.TOINT when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.ParseEmueraInt(s.Value, codePage), span));

                case BuiltinMethodKind.TOINT when foldedArgs is [RealLiteralExpr rn]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(ExpressionParser.TruncateDoubleToInt64(rn.Value), span));

                case BuiltinMethodKind.TOINT when foldedArgs is [IntLiteralExpr n]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(n.Value, span));

                case BuiltinMethodKind.ISNUMERIC when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.IsNumeric(s.Value) ? 1L : 0L, span));

                case BuiltinMethodKind.STRLENS when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.GetStrlenS(s.Value, codePage), span));

                case BuiltinMethodKind.STRLENSU when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.GetStrlenSU(s.Value), span));

                case BuiltinMethodKind.SUBSTRING when foldedArgs.Length is >= 1 and <= 3 && foldedArgs[0] is StrLiteralExpr s:
                {
                    long start = foldedArgs.Length >= 2 && foldedArgs[1] is IntLiteralExpr st ? st.Value : 0L;
                    long count = foldedArgs.Length >= 3 && foldedArgs[2] is IntLiteralExpr cnt ? cnt.Value : -1L;
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.SubstringS(s.Value, start, count, codePage), span));
                }

                case BuiltinMethodKind.SUBSTRINGU when foldedArgs.Length is >= 1 and <= 3 && foldedArgs[0] is StrLiteralExpr s:
                {
                    long start = foldedArgs.Length >= 2 && foldedArgs[1] is IntLiteralExpr st ? st.Value : 0L;
                    long count = foldedArgs.Length >= 3 && foldedArgs[2] is IntLiteralExpr cnt ? cnt.Value : -1L;
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.SubstringU(s.Value, start, count), span));
                }

                case BuiltinMethodKind.CHARATU when foldedArgs is [StrLiteralExpr s, IntLiteralExpr pos]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.CharAtU(s.Value, pos.Value), span));

                case BuiltinMethodKind.STRFIND when foldedArgs.Length is 2 or 3 && foldedArgs[0] is StrLiteralExpr s && foldedArgs[1] is StrLiteralExpr needle:
                {
                    long start = foldedArgs.Length == 3 && foldedArgs[2] is IntLiteralExpr st ? st.Value : 0L;
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.StrFind(s.Value, needle.Value, start, codePage), span));
                }

                case BuiltinMethodKind.STRFINDU when foldedArgs.Length is 2 or 3 && foldedArgs[0] is StrLiteralExpr s && foldedArgs[1] is StrLiteralExpr needle:
                {
                    long start = foldedArgs.Length == 3 && foldedArgs[2] is IntLiteralExpr st ? st.Value : 0L;
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.StrFindU(s.Value, needle.Value, start), span));
                }

                case BuiltinMethodKind.STRCOUNT when foldedArgs is [StrLiteralExpr s, StrLiteralExpr pat]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.StrCount(s.Value, pat.Value, GetRegexCache()), span));

                case BuiltinMethodKind.REPLACE when foldedArgs.Length is 3 or 4
                    && foldedArgs[0] is StrLiteralExpr src
                    && foldedArgs[1] is StrLiteralExpr pat
                    && foldedArgs[2] is StrLiteralExpr replacement:
                {
                    int mode = foldedArgs.Length == 4 && foldedArgs[3] is IntLiteralExpr m ? (int)m.Value : 0;
                    if (mode == 1)
                    {
                        return ConstantFoldResult.Fail(span, "REPLACE mode 1 with array argument cannot be folded without a constant array");
                    }

                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(
                        EastAsianStringOps.Replace(src.Value, pat.Value, replacement.Value, mode, GetRegexCache()),
                        span));
                }

                case BuiltinMethodKind.ESCAPE when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.Escape(s.Value), span));

                case BuiltinMethodKind.UNICODE when foldedArgs is [IntLiteralExpr cp]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.Unicode(cp.Value), span));

                case BuiltinMethodKind.UNICODEBYTE when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.UnicodeByte(s.Value), span));

                case BuiltinMethodKind.ENCODETOUNI when foldedArgs.Length is 1 or 2 && foldedArgs[0] is StrLiteralExpr s:
                {
                    int pos = foldedArgs.Length == 2 && foldedArgs[1] is IntLiteralExpr p ? (int)p.Value : 0;
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EastAsianStringOps.EncodeToUni(s.Value, pos), span));
                }

                case BuiltinMethodKind.CONVERT when foldedArgs is [IntLiteralExpr v, IntLiteralExpr radix]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(EastAsianStringOps.ConvertRadix(v.Value, radix.Value), span));

                case BuiltinMethodKind.BARSTR when foldedArgs is [IntLiteralExpr v, IntLiteralExpr max, IntLiteralExpr len]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(
                        EastAsianStringOps.BarStr(v.Value, max.Value, len.Value, rep.BarChar1, rep.BarChar2),
                        span));

                case BuiltinMethodKind.MONEYSTR when foldedArgs.Length is 1 or 2 && foldedArgs[0] is IntLiteralExpr amount:
                {
                    string? fmt = foldedArgs.Length == 2 && foldedArgs[1] is StrLiteralExpr fs ? fs.Value : null;
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(
                        EastAsianStringOps.MoneyStr(amount.Value, fmt, rep.MoneyLabel, rep.MoneyFirst),
                        span));
                }

                case BuiltinMethodKind.GETLINESTR when foldedArgs is [StrLiteralExpr pat]:
                {
                    if (string.IsNullOrEmpty(pat.Value))
                    {
                        return ConstantFoldResult.Fail(span, "GETLINESTR pattern cannot be empty");
                    }

                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(BuildCompileTimeLineString(pat.Value), span));
                }

                case BuiltinMethodKind.STRFORM when foldedArgs is [StrLiteralExpr fmtText]:
                    return FoldDynamicStrForm(fmtText.Value, span, activeFunction, filePath, lineNo, depth + 1, strFormDepth + 1);

                case BuiltinMethodKind.HTML_ESCAPE when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(HtmlPrintEngine.Escape(s.Value), span));

                case BuiltinMethodKind.HTML_TOPLAINTEXT when foldedArgs is [StrLiteralExpr s]:
                    return ConstantFoldResult.FromLiteral(new StrLiteralExpr(HtmlPrintEngine.ToPlainText(s.Value), span));

                // Config & Color constants (resolved from ConfigLoadResult + CompilerOptions + ReplaceConfig)
                case BuiltinMethodKind.GETCONFIG when foldedArgs is [StrLiteralExpr cfgKey]:
                    if (TryResolveConfigInt(cfgKey.Value, out long cfgInt, out string? cfgErr))
                    {
                        return ConstantFoldResult.FromLiteral(new IntLiteralExpr(cfgInt, span));
                    }

                    return ConstantFoldResult.Fail(span, cfgErr ?? $"invalid GETCONFIG key '{cfgKey.Value}'");

                case BuiltinMethodKind.GETCONFIGS when foldedArgs is [StrLiteralExpr cfgKey]:
                    if (TryResolveConfigStr(cfgKey.Value, out string cfgStr, out string? cfgStrErr))
                    {
                        return ConstantFoldResult.FromLiteral(new StrLiteralExpr(cfgStr, span));
                    }

                    return ConstantFoldResult.Fail(span, cfgStrErr ?? $"invalid GETCONFIGS key '{cfgKey.Value}'");

                case BuiltinMethodKind.GETDEFCOLOR when foldedArgs.Length == 0:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr((_config.RuntimeOptions.ForeColorRgba >> 8) & 0x00FF_FFFFu, span));

                case BuiltinMethodKind.GETDEFBGCOLOR when foldedArgs.Length == 0:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr((_config.RuntimeOptions.BackColorRgba >> 8) & 0x00FF_FFFFu, span));

                case BuiltinMethodKind.GETFOCUSCOLOR when foldedArgs.Length == 0:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr((_config.RuntimeOptions.FocusColorRgba >> 8) & 0x00FF_FFFFu, span));

                case BuiltinMethodKind.PRINTCPERLINE when foldedArgs.Length == 0:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(_config.RuntimeOptions.PrintCPerLine, span));

                case BuiltinMethodKind.PRINTCLENGTH when foldedArgs.Length == 0:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(_config.RuntimeOptions.PrintCLength, span));

                case BuiltinMethodKind.SAVENOS when foldedArgs.Length == 0:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(_config.RuntimeOptions.SaveDataNos, span));

                case BuiltinMethodKind.COLOR_FROMRGB when foldedArgs is [IntLiteralExpr r, IntLiteralExpr g, IntLiteralExpr b]:
                {
                    if ((ulong)r.Value > 255 || (ulong)g.Value > 255 || (ulong)b.Value > 255)
                    {
                        return ConstantFoldResult.Fail(span, "COLOR_FROMRGB channel value out of range (0..255)");
                    }

                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr((r.Value << 16) | (g.Value << 8) | b.Value, span));
                }

                case BuiltinMethodKind.COLOR_FROMNAME when foldedArgs is [StrLiteralExpr colorName]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(
                        RenderingColor.TryColorFromName(colorName.Value, out long rgb24) ? rgb24 : -1L,
                        span));

                // Symbol & keyword metadata
                case BuiltinMethodKind.GETNUMB when foldedArgs is [StrLiteralExpr varName, StrLiteralExpr keyword]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(ResolveGetNumIndex(varName.Value, keyword.Value, dim1Based: 1), span));

                case BuiltinMethodKind.VARSIZE when foldedArgs.Length is 1 or 2
                    && foldedArgs[0] is StrLiteralExpr varNameExpr
                    && (foldedArgs.Length == 1 || foldedArgs[1] is null or IntLiteralExpr):
                {
                    long dim = foldedArgs.Length == 2 && foldedArgs[1] is IntLiteralExpr dimLit ? dimLit.Value : 0L;
                    if (TryFoldVarSize(varNameExpr.Value, dim, activeFunction, out long size))
                    {
                        return ConstantFoldResult.FromLiteral(new IntLiteralExpr(size, span));
                    }

                    return ConstantFoldResult.Fail(span, $"VARSIZE target '{varNameExpr.Value}' cannot be resolved at compile time");
                }

                case BuiltinMethodKind.ISDEFINED when foldedArgs is [StrLiteralExpr macroName]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(_symbols.IsMacroDefined(macroName.Value) ? 1L : 0L, span));

                case BuiltinMethodKind.EXISTVAR when foldedArgs is [StrLiteralExpr existName]:
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(EvaluateExistVar(existName.Value, activeFunction), span));

                // CSV Character Template Queries (CanRestructure = true in upstream)
                case BuiltinMethodKind.EXISTCSV when foldedArgs.Length is 1 or 2 && foldedArgs[0] is IntLiteralExpr charaNo:
                {
                    bool sp = foldedArgs.Length == 2 && foldedArgs[1] is IntLiteralExpr spLit && spLit.Value != 0L;
                    GameData? gd = GetGameData();
                    if (gd is null)
                    {
                        return ConstantFoldResult.Fail(span, "CSV character data is unavailable for EXISTCSV folding");
                    }

                    bool exists = sp
                        ? gd.SpCharacters.ContainsKey((int)charaNo.Value)
                        : gd.Characters.ContainsKey((int)charaNo.Value);
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(exists ? 1L : 0L, span));
                }

                case BuiltinMethodKind.CSVNAME:
                case BuiltinMethodKind.CSVCALLNAME:
                case BuiltinMethodKind.CSVNICKNAME:
                case BuiltinMethodKind.CSVMASTERNAME:
                case BuiltinMethodKind.CSVCSTR:
                    return FoldCsvCharaStr(kind, foldedArgs, span);

                case BuiltinMethodKind.CSVBASE:
                case BuiltinMethodKind.CSVABL:
                case BuiltinMethodKind.CSVMARK:
                case BuiltinMethodKind.CSVEXP:
                case BuiltinMethodKind.CSVRELATION:
                case BuiltinMethodKind.CSVTALENT:
                case BuiltinMethodKind.CSVCFLAG:
                case BuiltinMethodKind.CSVEQUIP:
                case BuiltinMethodKind.CSVJUEL:
                    return FoldCsvCharaInt(kind, foldedArgs, span);

                default:
                    return ConstantFoldResult.Fail(span, $"method '{kind}' could not be folded with the provided arguments");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or FormatException)
        {
            return ConstantFoldResult.Fail(span, $"compile-time evaluation of '{kind}' failed: {ex.Message}");
        }
    }

    private static bool IsFoldableValueMethod(BuiltinMethodKind kind) =>
        kind is BuiltinMethodKind.ABS
            or BuiltinMethodKind.SIGN
            or BuiltinMethodKind.SQRT
            or BuiltinMethodKind.CBRT
            or BuiltinMethodKind.LOG
            or BuiltinMethodKind.LOG10
            or BuiltinMethodKind.EXPONENT
            or BuiltinMethodKind.POWER
            or BuiltinMethodKind.LIMIT
            or BuiltinMethodKind.INRANGE
            or BuiltinMethodKind.GETBIT
            or BuiltinMethodKind.MIN
            or BuiltinMethodKind.MAX
            or BuiltinMethodKind.GROUPMATCH
            or BuiltinMethodKind.NOSAMES
            or BuiltinMethodKind.ALLSAMES
            or BuiltinMethodKind.TOUPPER
            or BuiltinMethodKind.TOLOWER
            or BuiltinMethodKind.TOHALF
            or BuiltinMethodKind.TOFULL
            or BuiltinMethodKind.TOSTR
            or BuiltinMethodKind.TOINT
            or BuiltinMethodKind.ISNUMERIC
            or BuiltinMethodKind.STRLENS
            or BuiltinMethodKind.STRLENSU
            or BuiltinMethodKind.SUBSTRING
            or BuiltinMethodKind.SUBSTRINGU
            or BuiltinMethodKind.CHARATU
            or BuiltinMethodKind.STRFIND
            or BuiltinMethodKind.STRFINDU
            or BuiltinMethodKind.STRCOUNT
            or BuiltinMethodKind.REPLACE
            or BuiltinMethodKind.ESCAPE
            or BuiltinMethodKind.UNICODE
            or BuiltinMethodKind.UNICODEBYTE
            or BuiltinMethodKind.ENCODETOUNI
            or BuiltinMethodKind.CONVERT
            or BuiltinMethodKind.BARSTR
            or BuiltinMethodKind.MONEYSTR
            or BuiltinMethodKind.GETLINESTR
            or BuiltinMethodKind.STRFORM
            or BuiltinMethodKind.HTML_ESCAPE
            or BuiltinMethodKind.HTML_TOPLAINTEXT
            or BuiltinMethodKind.GETCONFIG
            or BuiltinMethodKind.GETCONFIGS
            or BuiltinMethodKind.GETDEFCOLOR
            or BuiltinMethodKind.GETDEFBGCOLOR
            or BuiltinMethodKind.GETFOCUSCOLOR
            or BuiltinMethodKind.PRINTCPERLINE
            or BuiltinMethodKind.PRINTCLENGTH
            or BuiltinMethodKind.SAVENOS
            or BuiltinMethodKind.COLOR_FROMRGB
            or BuiltinMethodKind.COLOR_FROMNAME
            or BuiltinMethodKind.GETNUMB
            or BuiltinMethodKind.VARSIZE
            or BuiltinMethodKind.ISDEFINED
            or BuiltinMethodKind.EXISTVAR
            or BuiltinMethodKind.EXISTCSV
            or BuiltinMethodKind.CSVNAME
            or BuiltinMethodKind.CSVCALLNAME
            or BuiltinMethodKind.CSVNICKNAME
            or BuiltinMethodKind.CSVMASTERNAME
            or BuiltinMethodKind.CSVCSTR
            or BuiltinMethodKind.CSVBASE
            or BuiltinMethodKind.CSVABL
            or BuiltinMethodKind.CSVMARK
            or BuiltinMethodKind.CSVEXP
            or BuiltinMethodKind.CSVRELATION
            or BuiltinMethodKind.CSVTALENT
            or BuiltinMethodKind.CSVCFLAG
            or BuiltinMethodKind.CSVEQUIP
            or BuiltinMethodKind.CSVJUEL;

    private ConstantFoldResult FoldGetNum(
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan span,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (rawArgs.Length < 2 || rawArgs[0] is null || rawArgs[1] is null)
        {
            return ConstantFoldResult.Fail(span, "GETNUM requires variable and keyword arguments");
        }

        ResolvedVariable? targetVar = ExtractVariableReference(rawArgs[0]!);
        if (targetVar is null)
        {
            return ConstantFoldResult.Fail(rawArgs[0]!.Span, "first argument of GETNUM must be a variable reference");
        }

        ConstantFoldResult keyRes = FoldCore(rawArgs[1]!, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!keyRes.IsSuccess)
        {
            return keyRes;
        }

        if (keyRes.FoldedExpr is not StrLiteralExpr keyStr)
        {
            return ConstantFoldResult.Fail(rawArgs[1]!.Span, "second argument of GETNUM must be a string constant");
        }

        int dim1Based = 1;
        if (rawArgs.Length >= 3 && rawArgs[2] is not null)
        {
            ConstantFoldResult dimRes = FoldCore(rawArgs[2]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!dimRes.IsSuccess)
            {
                return dimRes;
            }

            if (dimRes.FoldedExpr is not IntLiteralExpr dimLit)
            {
                return ConstantFoldResult.Fail(rawArgs[2]!.Span, "third argument of GETNUM must be an integer constant");
            }

            dim1Based = (int)dimLit.Value;
        }

        long idx = ResolveGetNumIndex(targetVar.Name, keyStr.Value, dim1Based);
        return ConstantFoldResult.FromLiteral(new IntLiteralExpr(idx, span));
    }

    private long ResolveGetNumIndex(string varName, string keyword, int dim1Based)
    {
        if (string.IsNullOrEmpty(varName) || string.IsNullOrEmpty(keyword) || _symbols.External.KeywordResolver is null)
        {
            return -1L;
        }

        bool hasBuiltin = BuiltinVariableCatalog.TryGet(varName, ignoreCase: true, out BuiltinVariableSpec? spec) && spec is not null;
        bool isBuiltinChara = hasBuiltin && spec!.IsCharaData;
        int normalizedDim = dim1Based <= 0 ? 1 : dim1Based;
        int resolverDim = isBuiltinChara ? normalizedDim : normalizedDim - 1;

        return _symbols.External.KeywordResolver(varName, resolverDim, keyword, out long resolved)
            ? resolved
            : -1L;
    }

    private ConstantFoldResult FoldErdName(
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan span,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (rawArgs.Length < 2 || rawArgs[0] is null || rawArgs[1] is null)
        {
            return ConstantFoldResult.Fail(span, "ERDNAME requires variable and index arguments");
        }

        ResolvedVariable? targetVar = ExtractVariableReference(rawArgs[0]!);
        if (targetVar is null)
        {
            return ConstantFoldResult.Fail(rawArgs[0]!.Span, "first argument of ERDNAME must be a variable reference");
        }

        ConstantFoldResult idxRes = FoldCore(rawArgs[1]!, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!idxRes.IsSuccess || idxRes.FoldedExpr is not IntLiteralExpr idxLit)
        {
            return idxRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[1]!.Span, "ERDNAME index must be an integer constant") : idxRes;
        }

        int dim = 1;
        if (rawArgs.Length >= 3 && rawArgs[2] is not null)
        {
            ConstantFoldResult dimRes = FoldCore(rawArgs[2]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!dimRes.IsSuccess || dimRes.FoldedExpr is not IntLiteralExpr dimLit)
            {
                return dimRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[2]!.Span, "ERDNAME dimension must be an integer constant") : dimRes;
            }

            dim = dimLit.Value <= 0 ? 1 : (int)dimLit.Value;
        }

        GameData? gd = GetGameData();
        if (gd is null)
        {
            return ConstantFoldResult.Fail(span, "ERD data is unavailable for ERDNAME folding");
        }

        foreach (ErdDefinition erd in gd.ErdDefinitions)
        {
            int erdDim = erd.DimensionIndex <= 0 ? 1 : erd.DimensionIndex;
            if (erdDim == dim
                && erd.VariableName.Equals(targetVar.Name, StringComparison.OrdinalIgnoreCase)
                && erd.TryGetName((int)idxLit.Value, out string? name)
                && name is not null)
            {
                return ConstantFoldResult.FromLiteral(new StrLiteralExpr(name, span));
            }
        }

        return ConstantFoldResult.FromLiteral(new StrLiteralExpr(string.Empty, span));
    }

    private ConstantFoldResult FoldFindElementOnConstArray(
        bool last,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan span,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (rawArgs.Length < 2 || rawArgs[0] is null || rawArgs[1] is null)
        {
            return ConstantFoldResult.Fail(span, "FINDELEMENT requires array and target arguments");
        }

        ResolvedVariable? arrVar = ExtractVariableReference(rawArgs[0]!);
        if (arrVar is null || arrVar.Scope != VariableScopeKind.Constant || !arrVar.IsConst || arrVar.IsCalc)
        {
            return ConstantFoldResult.Fail(rawArgs[0]!.Span, "FINDELEMENT can only fold on a #DIM(S) CONST array");
        }

        ConstantFoldResult targetRes = FoldCore(rawArgs[1]!, activeFunction, filePath, lineNo, depth, strFormDepth);
        if (!targetRes.IsSuccess)
        {
            return targetRes;
        }

        int start = 0;
        if (rawArgs.Length >= 3 && rawArgs[2] is not null)
        {
            ConstantFoldResult sRes = FoldCore(rawArgs[2]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!sRes.IsSuccess || sRes.FoldedExpr is not IntLiteralExpr sLit)
            {
                return sRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[2]!.Span, "FINDELEMENT start must be an integer constant") : sRes;
            }

            start = (int)sLit.Value;
        }

        int end = -1;
        if (rawArgs.Length >= 4 && rawArgs[3] is not null)
        {
            ConstantFoldResult eRes = FoldCore(rawArgs[3]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!eRes.IsSuccess || eRes.FoldedExpr is not IntLiteralExpr eLit)
            {
                return eRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[3]!.Span, "FINDELEMENT end must be an integer constant") : eRes;
            }

            end = (int)eLit.Value;
        }

        bool isExact = false;
        if (rawArgs.Length >= 5 && rawArgs[4] is not null)
        {
            ConstantFoldResult xRes = FoldCore(rawArgs[4]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!xRes.IsSuccess || xRes.FoldedExpr is not IntLiteralExpr xLit)
            {
                return xRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[4]!.Span, "FINDELEMENT exact flag must be an integer constant") : xRes;
            }

            isExact = xLit.Value != 0L;
        }

        try
        {
            if (arrVar.ValueKind == VariableValueKind.Int && targetRes.FoldedExpr is IntLiteralExpr targetInt)
            {
                long found = SpanBuiltins.FindElement(arrVar.DefaultIntValues.AsSpan(), targetInt.Value, start, end, last);
                return ConstantFoldResult.FromLiteral(new IntLiteralExpr(found, span));
            }

            if (arrVar.ValueKind == VariableValueKind.Str && targetRes.FoldedExpr is StrLiteralExpr targetStr)
            {
                long found = SpanBuiltins.FindElement(arrVar.DefaultStrValues.AsSpan(), targetStr.Value, GetRegexCache(), start, end, isExact, last);
                return ConstantFoldResult.FromLiteral(new IntLiteralExpr(found, span));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            return ConstantFoldResult.Fail(span, ex.Message);
        }

        return ConstantFoldResult.Fail(span, "FINDELEMENT target type does not match constant array element type");
    }

    private ConstantFoldResult FoldStrJoinOnConstArray(
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan span,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (rawArgs.Length < 1 || rawArgs[0] is null)
        {
            return ConstantFoldResult.Fail(span, "STRJOIN requires an array argument");
        }

        ResolvedVariable? arrVar = ExtractVariableReference(rawArgs[0]!);
        if (arrVar is null || arrVar.Scope != VariableScopeKind.Constant || !arrVar.IsConst || arrVar.IsCalc)
        {
            return ConstantFoldResult.Fail(rawArgs[0]!.Span, "STRJOIN can only fold on a #DIM(S) CONST array");
        }

        string delim = ",";
        if (rawArgs.Length >= 2 && rawArgs[1] is not null)
        {
            ConstantFoldResult dRes = FoldCore(rawArgs[1]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!dRes.IsSuccess || dRes.FoldedExpr is not StrLiteralExpr dLit)
            {
                return dRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[1]!.Span, "STRJOIN delimiter must be a string constant") : dRes;
            }

            delim = dLit.Value;
        }

        int start = 0;
        if (rawArgs.Length >= 3 && rawArgs[2] is not null)
        {
            ConstantFoldResult sRes = FoldCore(rawArgs[2]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!sRes.IsSuccess || sRes.FoldedExpr is not IntLiteralExpr sLit)
            {
                return sRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[2]!.Span, "STRJOIN start must be an integer constant") : sRes;
            }

            start = (int)sLit.Value;
        }

        int count = -1;
        if (rawArgs.Length >= 4 && rawArgs[3] is not null)
        {
            ConstantFoldResult cRes = FoldCore(rawArgs[3]!, activeFunction, filePath, lineNo, depth, strFormDepth);
            if (!cRes.IsSuccess || cRes.FoldedExpr is not IntLiteralExpr cLit)
            {
                return cRes.IsSuccess ? ConstantFoldResult.Fail(rawArgs[3]!.Span, "STRJOIN count must be an integer constant") : cRes;
            }

            count = (int)cLit.Value;
        }

        string joined = arrVar.ValueKind == VariableValueKind.Str
            ? EastAsianStringOps.StrJoin(arrVar.DefaultStrValues.AsSpan(), delim, start, count)
            : EastAsianStringOps.StrJoinInt(arrVar.DefaultIntValues.AsSpan(), delim, start, count);
        return ConstantFoldResult.FromLiteral(new StrLiteralExpr(joined, span));
    }

    private ConstantFoldResult FoldDynamicStrForm(
        string formSource,
        SourceSpan span,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (strFormDepth > MaxStrFormDepth || _lexer is null || _expressionParser is null)
        {
            return ConstantFoldResult.Fail(span, "STRFORM cannot be folded in this context");
        }

        var probeDiag = new DiagnosticBag();
        int pos = 0;
        ImmutableArray<RawFormPart> parts = _lexer.ScanFormattedString(
            formSource,
            ref pos,
            FormTerminator.EndOfLine,
            trimOuterSpaces: false,
            span.FileId,
            filePath,
            span.StartLine,
            span.StartColumn,
            probeDiag);
        if (probeDiag.HasErrors)
        {
            return ConstantFoldResult.Fail(span, "STRFORM contains invalid formatted string syntax");
        }

        ExprNode parsed = _expressionParser.StrFormParser.ParsePartsToExpression(
            parts,
            span,
            activeFunction,
            filePath,
            probeDiag);
        if (probeDiag.HasErrors)
        {
            return ConstantFoldResult.Fail(span, "STRFORM contains an expression that failed to parse");
        }

        return FoldCore(parsed, activeFunction, filePath, lineNo, depth, strFormDepth);
    }

    private ConstantFoldResult FoldCsvCharaInt(BuiltinMethodKind kind, ExprNode?[] foldedArgs, SourceSpan span)
    {
        if (foldedArgs.Length < 2 || foldedArgs[0] is not IntLiteralExpr charaNo || foldedArgs[1] is not IntLiteralExpr idxLit)
        {
            return ConstantFoldResult.Fail(span, $"{kind} requires constant character and index arguments");
        }

        bool sp = foldedArgs.Length >= 3 && foldedArgs[2] is IntLiteralExpr spLit && spLit.Value != 0L;
        GameData? gd = GetGameData();
        if (gd is null)
        {
            return ConstantFoldResult.Fail(span, $"CSV character data is unavailable for {kind} folding");
        }

        IReadOnlyDictionary<int, CharacterTemplate> map = sp ? gd.SpCharacters : gd.Characters;
        if (!map.TryGetValue((int)charaNo.Value, out CharacterTemplate? tmpl))
        {
            return ConstantFoldResult.FromLiteral(new IntLiteralExpr(0L, span));
        }

        IReadOnlyDictionary<int, long> dict = kind switch
        {
            BuiltinMethodKind.CSVBASE => tmpl.MaxBase.Count > 0 ? tmpl.MaxBase : tmpl.Base,
            BuiltinMethodKind.CSVABL => tmpl.Abl,
            BuiltinMethodKind.CSVMARK => tmpl.Mark,
            BuiltinMethodKind.CSVEXP => tmpl.Exp,
            BuiltinMethodKind.CSVRELATION => tmpl.Relation,
            BuiltinMethodKind.CSVTALENT => tmpl.Talent,
            BuiltinMethodKind.CSVCFLAG => tmpl.CFlag,
            BuiltinMethodKind.CSVEQUIP => tmpl.Equip,
            BuiltinMethodKind.CSVJUEL => tmpl.Juel,
            _ => tmpl.CFlag,
        };

        long val = dict.TryGetValue((int)idxLit.Value, out long v) ? v : 0L;
        return ConstantFoldResult.FromLiteral(new IntLiteralExpr(val, span));
    }

    private ConstantFoldResult FoldCsvCharaStr(BuiltinMethodKind kind, ExprNode?[] foldedArgs, SourceSpan span)
    {
        if (foldedArgs.Length < 1 || foldedArgs[0] is not IntLiteralExpr charaNo)
        {
            return ConstantFoldResult.Fail(span, $"{kind} requires a constant character number");
        }

        int arg1 = foldedArgs.Length >= 2 && foldedArgs[1] is IntLiteralExpr a1 ? (int)a1.Value : 0;
        bool arg2Sp = foldedArgs.Length >= 3 && foldedArgs[2] is IntLiteralExpr a2 && a2.Value != 0L;
        bool useSp = kind == BuiltinMethodKind.CSVCSTR ? arg2Sp : arg1 != 0;

        GameData? gd = GetGameData();
        if (gd is null)
        {
            return ConstantFoldResult.Fail(span, $"CSV character data is unavailable for {kind} folding");
        }

        IReadOnlyDictionary<int, CharacterTemplate> map = useSp ? gd.SpCharacters : gd.Characters;
        if (!map.TryGetValue((int)charaNo.Value, out CharacterTemplate? tmpl))
        {
            return ConstantFoldResult.FromLiteral(new StrLiteralExpr(string.Empty, span));
        }

        string val = kind switch
        {
            BuiltinMethodKind.CSVNAME => tmpl.Name,
            BuiltinMethodKind.CSVCALLNAME => tmpl.CallName,
            BuiltinMethodKind.CSVNICKNAME => tmpl.NickName,
            BuiltinMethodKind.CSVMASTERNAME => tmpl.MasterName,
            BuiltinMethodKind.CSVCSTR => tmpl.CStr.TryGetValue(arg1, out string? s) ? s : string.Empty,
            _ => string.Empty,
        };

        return ConstantFoldResult.FromLiteral(new StrLiteralExpr(val, span));
    }

    private bool TryFoldVarSize(string rawVarName, long rawDim, UserFunctionSymbol? activeFunction, out long size)
    {
        size = 0L;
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

        return true;
    }

    private long EvaluateExistVar(string variableName, UserFunctionSymbol? activeFunction)
    {
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return 0L;
        }

        string trimmed = variableName.Trim();
        int colon = trimmed.IndexOf(':');
        if (colon > 0)
        {
            trimmed = trimmed[..colon].Trim();
        }

        string? explicitFunc = null;
        int atIdx = trimmed.IndexOf('@');
        if (atIdx > 0)
        {
            explicitFunc = trimmed[(atIdx + 1)..].Trim();
            trimmed = trimmed[..atIdx].Trim();
        }

        if (_symbols.TryResolveVariable(trimmed, explicitFunc, activeFunction, out ResolvedVariable? resolved) && resolved is not null)
        {
            return resolved.ValueKind == VariableValueKind.Str ? 2L : 1L;
        }

        return 0L;
    }

    private bool TryResolveConfigInt(string key, out long value, out string? error)
    {
        value = 0L;
        error = null;
        if (!ConfigLoader.TryResolveConfigCode(key, out ConfigCode code))
        {
            error = $"unknown GETCONFIG key '{key}'";
            return false;
        }

        RuntimeOptions rt = _config.RuntimeOptions;
        ReplaceConfiguration rep = _symbols.External.ReplaceConfig;
        CompilerOptions comp = _symbols.Options;

        switch (code)
        {
            // RuntimeOptions
            case ConfigCode.WindowX: value = rt.WindowX; return true;
            case ConfigCode.WindowY: value = rt.WindowY; return true;
            case ConfigCode.FontSize: value = rt.FontSize; return true;
            case ConfigCode.LineHeight: value = rt.LineHeight; return true;
            case ConfigCode.PrintCPerLine: value = rt.PrintCPerLine; return true;
            case ConfigCode.PrintCLength: value = rt.PrintCLength; return true;
            case ConfigCode.SaveDataNos: value = rt.SaveDataNos; return true;
            case ConfigCode.MaxLog: value = rt.MaxLog; return true;
            case ConfigCode.InfiniteLoopAlertTime: value = rt.InfiniteLoopAlertTimeMs; return true;
            case ConfigCode.UseMouse: value = rt.UseMouse ? 1L : 0L; return true;
            case ConfigCode.UseSaveFolder: value = rt.UseSaveFolder ? 1L : 0L; return true;
            case ConfigCode.SystemSaveInBinary: value = rt.SystemSaveInBinary ? 1L : 0L; return true;
            case ConfigCode.ZipSaveData: value = rt.ZipSaveData ? 1L : 0L; return true;
            case ConfigCode.UseDebugCommand: value = rt.UseDebugCommand ? 1L : 0L; return true;
            case ConfigCode.TextDrawingMode: value = (long)rt.TextDrawingMode; return true;
            case ConfigCode.ButtonWrap: value = rt.ButtonWrap ? 1L : 0L; return true;
            case ConfigCode.AllowLongInputByMouse: value = rt.AllowLongInputByMouse ? 1L : 0L; return true;
            case ConfigCode.ForeColor: value = (rt.ForeColorRgba >> 8) & 0x00FF_FFFFu; return true;
            case ConfigCode.BackColor: value = (rt.BackColorRgba >> 8) & 0x00FF_FFFFu; return true;
            case ConfigCode.FocusColor: value = (rt.FocusColorRgba >> 8) & 0x00FF_FFFFu; return true;
            case ConfigCode.LogColor: value = (rt.LogColorRgba >> 8) & 0x00FF_FFFFu; return true;

            // ReplaceConfiguration
            case ConfigCode.MoneyFirst: value = rep.MoneyFirst ? 1L : 0L; return true;
            case ConfigCode.MaxShopItem: value = rep.MaxShopItem; return true;
            case ConfigCode.ComAbleDefault: value = rep.ComAbleDefault; return true;
            case ConfigCode.pbandDef: value = rep.PbandDef; return true;
            case ConfigCode.RelationDef: value = rep.RelationDef; return true;

            // CompilerOptions (live overrides take precedence over file values)
            case ConfigCode.IgnoreCase: value = comp.IgnoreCase ? 1L : 0L; return true;
            case ConfigCode.CompatiFunctionNoignoreCase: value = comp.CompatiFunctionNoIgnoreCase ? 1L : 0L; return true;
            case ConfigCode.SystemAllowFullSpace: value = comp.SystemAllowFullSpace ? 1L : 0L; return true;
            case ConfigCode.SystemIgnoreTripleSymbol: value = comp.SystemIgnoreTripleSymbol ? 1L : 0L; return true;
            case ConfigCode.CompatiErrorLine: value = comp.CompatiErrorLine ? 1L : 0L; return true;
            case ConfigCode.CompatiRAND: value = comp.CompatiRAND ? 1L : 0L; return true;
            case ConfigCode.CompatiCALLNAME: value = comp.CompatiCALLNAME ? 1L : 0L; return true;
            case ConfigCode.CompatiCallEvent: value = comp.CompatiCallEvent ? 1L : 0L; return true;
            case ConfigCode.CompatiSPChara: value = comp.CompatiSPChara ? 1L : 0L; return true;
            case ConfigCode.CompatiLinefeedAs1739: value = comp.CompatiLinefeedAs1739 ? 1L : 0L; return true;
            case ConfigCode.CompatiFuncArgOptional: value = comp.CompatiFuncArgOptional ? 1L : 0L; return true;
            case ConfigCode.CompatiFuncArgAutoConvert: value = comp.CompatiFuncArgAutoConvert ? 1L : 0L; return true;
            case ConfigCode.TimesNotRigorousCalculation: value = comp.TimesNotRigorousCalculation ? 1L : 0L; return true;
            case ConfigCode.SystemNoTarget: value = comp.SystemNoTarget ? 1L : 0L; return true;
            case ConfigCode.SystemIgnoreStringSet: value = comp.SystemIgnoreStringSet ? 1L : 0L; return true;
            case ConfigCode.ReduceArgumentOnLoad: value = (long)comp.ReduceArgumentOnLoad; return true;
            case ConfigCode.FunctionNotFoundWarning: value = (long)comp.FunctionNotFoundWarning; return true;
            case ConfigCode.UseERD: value = comp.UseERD ? 1L : 0L; return true;
            case ConfigCode.VarsizeDimConfig: value = comp.VarsizeDimConfig ? 1L : 0L; return true;
            case ConfigCode.CheckDuplicateIdentifier: value = comp.CheckDuplicateIdentifier ? 1L : 0L; return true;
            case ConfigCode.IgnoreUncalledFunction: value = comp.IgnoreUncalledFunction ? 1L : 0L; return true;
            case ConfigCode.AllowFunctionOverloading: value = comp.AllowFunctionOverloading ? 1L : 0L; return true;
            case ConfigCode.WarnFunctionOverloading: value = comp.WarnFunctionOverloading ? 1L : 0L; return true;
            case ConfigCode.WarnNormalFunctionOverloading: value = comp.WarnNormalFunctionOverloading ? 1L : 0L; return true;
            case ConfigCode.SearchSubdirectory: value = comp.SearchSubdirectory ? 1L : 0L; return true;
            case ConfigCode.SortWithFilename: value = comp.SortWithFilename ? 1L : 0L; return true;
            case ConfigCode.UseRenameFile: value = comp.UseRenameFile ? 1L : 0L; return true;
            case ConfigCode.UseReplaceFile: value = comp.UseReplaceFile ? 1L : 0L; return true;
        }

        object? raw = null;
        if (_config.RawValues.TryGetValue(code, out object? configured))
        {
            raw = configured;
        }
        else if (DefaultConfigValues.TryGetValue(code, out object? defVal))
        {
            raw = defVal;
        }

        switch (raw)
        {
            case bool b: value = b ? 1L : 0L; return true;
            case int i: value = i; return true;
            case long l: value = l; return true;
            case uint u: value = (u >> 8) & 0x00FF_FFFFu; return true;
            case Enum e: value = Convert.ToInt64(e, CultureInfo.InvariantCulture); return true;
            default:
                error = $"GETCONFIG key '{key}' does not have an integer value (use GETCONFIGS)";
                return false;
        }
    }

    private bool TryResolveConfigStr(string key, out string value, out string? error)
    {
        value = string.Empty;
        error = null;
        if (!ConfigLoader.TryResolveConfigCode(key, out ConfigCode code))
        {
            error = $"unknown GETCONFIGS key '{key}'";
            return false;
        }

        RuntimeOptions rt = _config.RuntimeOptions;
        ReplaceConfiguration rep = _symbols.External.ReplaceConfig;
        switch (code)
        {
            case ConfigCode.TextDrawingMode: value = rt.TextDrawingMode.ToString(); return true;
            case ConfigCode.FontName: value = rt.FontName; return true;
            case ConfigCode.MoneyLabel: value = rep.MoneyLabel; return true;
            case ConfigCode.LoadLabel: value = rep.LoadLabel; return true;
            case ConfigCode.DrawLineString: value = rep.DrawLineString; return true;
            case ConfigCode.BarChar1: value = rep.BarChar1.ToString(); return true;
            case ConfigCode.BarChar2: value = rep.BarChar2.ToString(); return true;
            case ConfigCode.TitleMenuString0: value = rep.TitleMenuString0; return true;
            case ConfigCode.TitleMenuString1: value = rep.TitleMenuString1; return true;
            case ConfigCode.TimeupLabel: value = rep.TimeupLabel; return true;
            case ConfigCode.ReplaceContinuationBR: value = _symbols.Options.ReplaceContinuationBR; return true;
            case ConfigCode.ReduceArgumentOnLoad: value = _symbols.Options.ReduceArgumentOnLoad.ToString(); return true;
            case ConfigCode.FunctionNotFoundWarning: value = _symbols.Options.FunctionNotFoundWarning.ToString(); return true;
        }

        object? raw = null;
        if (_config.RawValues.TryGetValue(code, out object? configured))
        {
            raw = configured;
        }
        else if (DefaultConfigValues.TryGetValue(code, out object? defVal))
        {
            raw = defVal;
        }

        switch (raw)
        {
            case string s: value = s; return true;
            case char c: value = c.ToString(); return true;
            case Enum e: value = e.ToString(); return true;
            default:
                error = $"GETCONFIGS key '{key}' does not have a string value (use GETCONFIG)";
                return false;
        }
    }

    private string BuildCompileTimeLineString(string pattern)
    {
        RuntimeOptions rt = _config.RuntimeOptions;
        int cols = Math.Max(1, rt.WindowX / Math.Max(1, rt.FontSize / 2));
        int unitWidth = Math.Max(1, EastAsianStringOps.GetStrlenS(pattern, rt.LanguageCodePage));
        int repeatCount = Math.Max(1, cols / unitWidth);
        if (repeatCount == 1)
        {
            return pattern;
        }

        var sb = new StringBuilder(repeatCount * pattern.Length);
        for (int i = 0; i < repeatCount; i++)
        {
            sb.Append(pattern);
        }

        return sb.ToString();
    }

    private static string ExtractFileName(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return string.Empty;
        }

        int sep = filePath.LastIndexOfAny(['/', '\\']);
        return sep < 0 ? filePath : filePath[(sep + 1)..];
    }

    private static ResolvedVariable? ExtractVariableReference(ExprNode node) =>
        node switch
        {
            VariableAccessExpr va => va.Variable,
            IntLiteralExpr { ConstArraySource: { } constIntRef } => constIntRef.Variable,
            RealLiteralExpr { ConstArraySource: { } constRealRef } => constRealRef.Variable,
            StrLiteralExpr { ConstArraySource: { } constStrRef } => constStrRef.Variable,
            _ => null,
        };

    private static bool LiteralsEqual(ExprNode? a, ExprNode? b) =>
        (a, b) switch
        {
            (IntLiteralExpr ia, IntLiteralExpr ib) => ia.Value == ib.Value,
            (RealLiteralExpr ra, RealLiteralExpr rb) => ra.Value == rb.Value,
            (StrLiteralExpr sa, StrLiteralExpr sb) => string.Equals(sa.Value, sb.Value, StringComparison.Ordinal),
            _ => false,
        };

    private GameData? GetGameData() =>
        _cachedGameData ??= _lazyGameDataProvider?.Invoke();

    private RegexCache GetRegexCache() =>
        _regexCache ??= new RegexCache();

    private static ConfigLoadResult CreateDefaultConfigResult(CompilerOptions options) =>
        new(
            options,
            RuntimeOptions.Default,
            DefaultConfigValues,
            new HashSet<ConfigCode>(),
            new SettingJsonData());
}
