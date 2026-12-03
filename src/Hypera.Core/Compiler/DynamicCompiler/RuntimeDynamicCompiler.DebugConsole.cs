using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    // =========================================================================
    // @debug Console Statement / Expression Evaluator
    // =========================================================================

    /// <summary>
    /// Compiles and executes an interactive <c>@debug</c> console command (assignment, <c>++</c>/<c>--</c>,
    /// <c>PRINT*</c>, or arbitrary int/string expression) in the context of <paramref name="activeFrame"/>.
    /// </summary>
    public string ExecuteDebugCommand(EmueraEngine engine, CallFrame? activeFrame, string commandLine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return string.Empty;
        }

        CallFrame? frame = activeFrame ?? (engine.CallStack.Count > 0 ? engine.CallStack[^1] : null);
        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(frame);
        string trimmed = commandLine.Trim();

        int spaceIdx = 0;
        while (spaceIdx < trimmed.Length && (char.IsLetterOrDigit(trimmed[spaceIdx]) || trimmed[spaceIdx] == '_'))
        {
            spaceIdx++;
        }

        string headKw = trimmed[..spaceIdx];
        if (!string.IsNullOrEmpty(headKw)
            && BuiltinInstructionCatalog.TryGet(headKw, _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? spec)
            && spec is not null
            && (spec.Traits & InstructionTraitFlags.IsPrint) != 0)
        {
            string rest = spaceIdx < trimmed.Length ? trimmed[spaceIdx..].TrimStart() : string.Empty;
            string rendered = spec.ArgPattern is InstructionArgumentPattern.FormString or InstructionArgumentPattern.FormStringNullable
                ? EvaluateStrForm(engine, frame, rest)
                : spec.ArgPattern is InstructionArgumentPattern.StrExpr or InstructionArgumentPattern.StrExprNullable
                    ? EvaluateStrExpression(engine, frame, rest)
                    : spec.ArgPattern == InstructionArgumentPattern.PrintV
                        ? EvaluateIntExpression(engine, frame, rest).ToString(CultureInfo.InvariantCulture)
                        : rest;

            engine.PrintStyled(rendered, spec.PrintFlags);
            return rendered;
        }

        var diagnostics = new DiagnosticBag();
        var span = new SourceSpan(0, 1, 1, 1, trimmed.Length);
        ImmutableArray<ErbToken> tokens = _lexer.Tokenize(trimmed, 0, "<@debug>", 1, 1, diagnostics, LexModeFlags.AllowAssignment);

        int assignTokIdx = FindTopLevelAssignmentToken(tokens);
        if (assignTokIdx > 0)
        {
            var lhsStream = new TokenStream(tokens[..assignTokIdx], span);
            VariableAccessExpr? lhs = _exprParser.ParseVariableLValue(lhsStream, fnSym, "<@debug>", diagnostics);
            diagnostics.ThrowIfErrors();
            if (lhs is not null)
            {
                OperatorKind op = tokens[assignTokIdx].Operator;
                var rhsStream = new TokenStream(tokens[(assignTokIdx + 1)..], span);
                if (lhs.ValueKind == VariableValueKind.Str)
                {
                    string rhsVal = op == OperatorKind.Assign
                        ? EvaluateStrFormCore(engine, frame, ExtractAfterEquals(trimmed), trimOuterSpaces: true)
                        : EvalStrNode(_exprParser.ParseStrExpression(rhsStream, fnSym, "<@debug>", diagnostics), engine, frame);
                    diagnostics.ThrowIfErrors();
                    string finalStr = op == OperatorKind.AddAssign
                        ? ReadVariableStr(lhs, engine, frame) + rhsVal
                        : rhsVal;
                    WriteVariableStr(lhs, finalStr, engine, frame);
                    return finalStr;
                }
                else if (lhs.ValueKind == VariableValueKind.Real)
                {
                    ExprNode rhsNode = _exprParser.ParseExpression(rhsStream, fnSym, "<@debug>", diagnostics, expectedValueKind: VariableValueKind.Real);
                    diagnostics.ThrowIfErrors();
                    double rhsVal = BitConverter.Int64BitsToDouble(EvalIntNode(ExpressionParser.PromoteToReal(rhsNode), engine, frame));
                    double cur = op == OperatorKind.Assign ? 0.0 : BitConverter.Int64BitsToDouble(ReadVariableInt(lhs, engine, frame));
                    double next = op switch
                    {
                        OperatorKind.Assign => rhsVal,
                        OperatorKind.AddAssign => cur + rhsVal,
                        OperatorKind.SubAssign => cur - rhsVal,
                        OperatorKind.MulAssign => cur * rhsVal,
                        OperatorKind.DivAssign => rhsVal == 0.0 ? throw new DivideByZeroException("Real division by zero.") : cur / rhsVal,
                        OperatorKind.ModAssign => rhsVal == 0.0 ? throw new DivideByZeroException("Real modulo by zero.") : cur % rhsVal,
                        _ => rhsVal,
                    };
                    WriteVariableInt(lhs, BitConverter.DoubleToInt64Bits(next), engine, frame);
                    return next.ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    long rhsVal = EvalIntNode(_exprParser.ParseIntExpression(rhsStream, fnSym, "<@debug>", diagnostics), engine, frame);
                    diagnostics.ThrowIfErrors();
                    long cur = op == OperatorKind.Assign ? 0L : ReadVariableInt(lhs, engine, frame);
                    long next = op switch
                    {
                        OperatorKind.Assign => rhsVal,
                        OperatorKind.AddAssign => unchecked(cur + rhsVal),
                        OperatorKind.SubAssign => unchecked(cur - rhsVal),
                        OperatorKind.MulAssign => unchecked(cur * rhsVal),
                        OperatorKind.DivAssign => cur / rhsVal,
                        OperatorKind.ModAssign => cur % rhsVal,
                        OperatorKind.BitAndAssign => cur & rhsVal,
                        OperatorKind.BitOrAssign => cur | rhsVal,
                        OperatorKind.BitXorAssign => cur ^ rhsVal,
                        OperatorKind.ShiftLeftAssign => cur << (int)rhsVal,
                        OperatorKind.ShiftRightAssign => cur >> (int)rhsVal,
                        _ => rhsVal,
                    };
                    WriteVariableInt(lhs, next, engine, frame);
                    return next.ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        ImmutableArray<ErbToken> exprTokens = _lexer.Tokenize(trimmed, 0, "<@debug>", 1, 1, diagnostics, LexModeFlags.None);
        var exprStream = new TokenStream(exprTokens, span);
        ExprNode expr = _exprParser.ParseExpression(exprStream, fnSym, "<@debug>", diagnostics);
        if (!exprStream.IsAtEnd)
        {
            string tok = exprStream.Current.Text ?? exprStream.Current.Kind.ToString();
            diagnostics.ReportError("ERA1905", $"Unexpected token '{tok}' in @debug expression.", exprStream.Current.Span, "<@debug>", null, [tok]);
        }

        diagnostics.ThrowIfErrors();
        return expr.ValueKind == VariableValueKind.Str
            ? EvalStrNode(expr, engine, frame)
            : expr.ValueKind == VariableValueKind.Real
                ? BitConverter.Int64BitsToDouble(EvalIntNode(expr, engine, frame)).ToString(CultureInfo.InvariantCulture)
                : EvalIntNode(expr, engine, frame).ToString(CultureInfo.InvariantCulture);
    }

    private static int FindTopLevelAssignmentToken(ImmutableArray<ErbToken> tokens)
    {
        int depth = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            ErbToken t = tokens[i];
            if (t.Kind == ErbTokenKind.OpenParen) depth++;
            else if (t.Kind == ErbTokenKind.CloseParen && depth > 0) depth--;
            else if (depth == 0 && t.Kind == ErbTokenKind.Operator)
            {
                if (t.Operator is OperatorKind.Assign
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
                    or OperatorKind.ShiftRightAssign)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static string ExtractAfterEquals(string text)
    {
        int eq = text.IndexOf('=');
        if (eq < 0 || eq + 1 >= text.Length) return string.Empty;
        ReadOnlySpan<char> rhs = text.AsSpan(eq + 1);
        if (!rhs.IsEmpty && (rhs[0] == ' ' || rhs[0] == '\t')) rhs = rhs[1..];
        return rhs.ToString();
    }
}
