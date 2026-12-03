using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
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
public sealed partial class CompileTimeConstantFolder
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
