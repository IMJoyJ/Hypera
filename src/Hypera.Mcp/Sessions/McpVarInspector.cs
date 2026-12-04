using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Mcp.Sessions;

/// <summary>
/// Strictly read-only variable and expression evaluator for <c>inspect_vars</c>.
/// Parses each expression via <see cref="ErbLexer"/> + <see cref="ExpressionParser"/>, rejects any assignment,
/// increment/decrement, print statement, user <c>#FUNCTION</c> call, or mutating builtin method, and evaluates
/// without mutating engine variables, RNG state, console buffer, or call stack.
/// </summary>
internal static class McpVarInspector
{
    private static readonly HashSet<BuiltinMethodKind> ReadOnlyBuiltinMethods =
    [
        // Character & CSV metadata queries
        BuiltinMethodKind.GETCHARA,
        BuiltinMethodKind.GETSPCHARA,
        BuiltinMethodKind.CSVNAME,
        BuiltinMethodKind.CSVCALLNAME,
        BuiltinMethodKind.CSVNICKNAME,
        BuiltinMethodKind.CSVMASTERNAME,
        BuiltinMethodKind.CSVCSTR,
        BuiltinMethodKind.CSVBASE,
        BuiltinMethodKind.CSVABL,
        BuiltinMethodKind.CSVMARK,
        BuiltinMethodKind.CSVEXP,
        BuiltinMethodKind.CSVRELATION,
        BuiltinMethodKind.CSVTALENT,
        BuiltinMethodKind.CSVCFLAG,
        BuiltinMethodKind.CSVEQUIP,
        BuiltinMethodKind.CSVJUEL,
        BuiltinMethodKind.FINDCHARA,
        BuiltinMethodKind.FINDLASTCHARA,
        BuiltinMethodKind.EXISTCSV,

        // General & console read-only queries
        BuiltinMethodKind.VARSIZE,
        BuiltinMethodKind.CHKFONT,
        BuiltinMethodKind.ISSKIP,
        BuiltinMethodKind.MOUSESKIP,
        BuiltinMethodKind.MESSKIP,
        BuiltinMethodKind.GETCOLOR,
        BuiltinMethodKind.GETDEFCOLOR,
        BuiltinMethodKind.GETFOCUSCOLOR,
        BuiltinMethodKind.GETBGCOLOR,
        BuiltinMethodKind.GETDEFBGCOLOR,
        BuiltinMethodKind.GETSTYLE,
        BuiltinMethodKind.GETFONT,
        BuiltinMethodKind.BARSTR,
        BuiltinMethodKind.CURRENTALIGN,
        BuiltinMethodKind.CURRENTREDRAW,
        BuiltinMethodKind.COLOR_FROMNAME,
        BuiltinMethodKind.COLOR_FROMRGB,
        BuiltinMethodKind.MONEYSTR,
        BuiltinMethodKind.PRINTCPERLINE,
        BuiltinMethodKind.PRINTCLENGTH,
        BuiltinMethodKind.SAVENOS,
        BuiltinMethodKind.GETTIME,
        BuiltinMethodKind.GETTIMES,
        BuiltinMethodKind.GETMILLISECOND,
        BuiltinMethodKind.GETSECOND,

        // Pure math (deliberately excludes RAND / RandNew)
        BuiltinMethodKind.MIN,
        BuiltinMethodKind.MAX,
        BuiltinMethodKind.ABS,
        BuiltinMethodKind.POWER,
        BuiltinMethodKind.SQRT,
        BuiltinMethodKind.CBRT,
        BuiltinMethodKind.LOG,
        BuiltinMethodKind.LOG10,
        BuiltinMethodKind.EXPONENT,
        BuiltinMethodKind.SIGN,
        BuiltinMethodKind.LIMIT,
        BuiltinMethodKind.ROUND,
        BuiltinMethodKind.FLOOR,
        BuiltinMethodKind.CEIL,
        BuiltinMethodKind.SIN,
        BuiltinMethodKind.COS,
        BuiltinMethodKind.TAN,
        BuiltinMethodKind.ASIN,
        BuiltinMethodKind.ACOS,
        BuiltinMethodKind.ATAN,
        BuiltinMethodKind.AbsReal,
        BuiltinMethodKind.MinReal,
        BuiltinMethodKind.MaxReal,
        BuiltinMethodKind.LimitReal,
        BuiltinMethodKind.SqrtReal,
        BuiltinMethodKind.CbrtReal,
        BuiltinMethodKind.LogReal,
        BuiltinMethodKind.Log10Real,
        BuiltinMethodKind.ExponentReal,

        // Pure array & bit queries
        BuiltinMethodKind.SUMARRAY,
        BuiltinMethodKind.SUMCARRAY,
        BuiltinMethodKind.MATCH,
        BuiltinMethodKind.CMATCH,
        BuiltinMethodKind.GROUPMATCH,
        BuiltinMethodKind.NOSAMES,
        BuiltinMethodKind.ALLSAMES,
        BuiltinMethodKind.MAXARRAY,
        BuiltinMethodKind.MAXCARRAY,
        BuiltinMethodKind.MINARRAY,
        BuiltinMethodKind.MINCARRAY,
        BuiltinMethodKind.GETBIT,
        BuiltinMethodKind.GETNUM,
        BuiltinMethodKind.GETNUMB,
        BuiltinMethodKind.GETPALAMLV,
        BuiltinMethodKind.GETEXPLV,
        BuiltinMethodKind.FINDELEMENT,
        BuiltinMethodKind.FINDLASTELEMENT,
        BuiltinMethodKind.INRANGE,
        BuiltinMethodKind.INRANGEARRAY,
        BuiltinMethodKind.INRANGECARRAY,

        // Pure string & config queries
        BuiltinMethodKind.STRLENS,
        BuiltinMethodKind.STRLENSU,
        BuiltinMethodKind.SUBSTRING,
        BuiltinMethodKind.SUBSTRINGU,
        BuiltinMethodKind.STRFIND,
        BuiltinMethodKind.STRFINDU,
        BuiltinMethodKind.STRCOUNT,
        BuiltinMethodKind.TOSTR,
        BuiltinMethodKind.TOINT,
        BuiltinMethodKind.TOUPPER,
        BuiltinMethodKind.TOLOWER,
        BuiltinMethodKind.TOHALF,
        BuiltinMethodKind.TOFULL,
        BuiltinMethodKind.LINEISEMPTY,
        BuiltinMethodKind.REPLACE,
        BuiltinMethodKind.UNICODE,
        BuiltinMethodKind.UNICODEBYTE,
        BuiltinMethodKind.CONVERT,
        BuiltinMethodKind.ISNUMERIC,
        BuiltinMethodKind.ESCAPE,
        BuiltinMethodKind.ENCODETOUNI,
        BuiltinMethodKind.CHARATU,
        BuiltinMethodKind.GETLINESTR,
        BuiltinMethodKind.STRJOIN,
        BuiltinMethodKind.GETCONFIG,
        BuiltinMethodKind.GETCONFIGS,

        // Pure HTML / sprite / graphics / reflection / container read-only queries
        BuiltinMethodKind.HTML_GETPRINTEDSTR,
        BuiltinMethodKind.HTML_TOPLAINTEXT,
        BuiltinMethodKind.HTML_ESCAPE,
        BuiltinMethodKind.HTML_STRINGLEN,
        BuiltinMethodKind.HTML_SUBSTRING,
        BuiltinMethodKind.HTML_STRINGLINES,
        BuiltinMethodKind.SPRITECREATED,
        BuiltinMethodKind.SPRITEWIDTH,
        BuiltinMethodKind.SPRITEHEIGHT,
        BuiltinMethodKind.SPRITEPOSX,
        BuiltinMethodKind.SPRITEPOSY,
        BuiltinMethodKind.SPRITEGETCOLOR,
        BuiltinMethodKind.CLIENTWIDTH,
        BuiltinMethodKind.CLIENTHEIGHT,
        BuiltinMethodKind.GCREATED,
        BuiltinMethodKind.GWIDTH,
        BuiltinMethodKind.GHEIGHT,
        BuiltinMethodKind.GGETCOLOR,
        BuiltinMethodKind.GGETFONT,
        BuiltinMethodKind.GGETFONTSIZE,
        BuiltinMethodKind.GGETFONTSTYLE,
        BuiltinMethodKind.GGETTEXTSIZE,
        BuiltinMethodKind.GGETBRUSH,
        BuiltinMethodKind.GGETPEN,
        BuiltinMethodKind.GGETPENWIDTH,
        BuiltinMethodKind.EXISTFILE,
        BuiltinMethodKind.EXISTVAR,
        BuiltinMethodKind.ISDEFINED,
        BuiltinMethodKind.EXISTSOUND,
        BuiltinMethodKind.EXISTFUNCTION,
        BuiltinMethodKind.EXISTMETH,
        BuiltinMethodKind.ERDNAME,
        BuiltinMethodKind.GETDISPLAYLINE,
        BuiltinMethodKind.GETDOINGFUNCTION,
        BuiltinMethodKind.MAP_EXIST,
        BuiltinMethodKind.MAP_GET,
        BuiltinMethodKind.MAP_SIZE,
        BuiltinMethodKind.MAP_HAS,
        BuiltinMethodKind.MAP_TOXML,
        BuiltinMethodKind.DT_EXIST,
        BuiltinMethodKind.DT_COLUMN_EXIST,
        BuiltinMethodKind.DT_COLUMN_LENGTH,
        BuiltinMethodKind.DT_ROW_LENGTH,
        BuiltinMethodKind.DT_CELL_GET,
        BuiltinMethodKind.DT_CELL_ISNULL,
        BuiltinMethodKind.DT_CELL_GETS,
        BuiltinMethodKind.DT_TOXML,
        BuiltinMethodKind.XML_EXIST,
        BuiltinMethodKind.XML_TOSTR,
        BuiltinMethodKind.ResolveKeywordIndex,
        BuiltinMethodKind.RepeatString,
    ];

    public static McpInspectVarsResult Inspect(
        string sessionId,
        HyperaGameHost host,
        IReadOnlyList<string> expressions,
        bool includeCallstack)
    {
        EmueraEngine engine = host.Engine;
        CallFrame? activeFrame = engine.CallStack.Count > 0 ? engine.CallStack[^1] : null;
        SymbolTable symbols = host.DynamicCompiler.Symbols;
        UserFunctionSymbol? activeFuncSymbol = ResolveActiveFunctionSymbol(symbols, activeFrame);

        var lexer = new ErbLexer(engine.Module.CompilerOptions, isDebugMode: true, symbols.TryGetMacroTokens);
        var parser = new ExpressionParser(symbols);

        var results = new List<McpVarInspectionEntry>(expressions.Count);
        for (int i = 0; i < expressions.Count; i++)
        {
            string exprText = expressions[i] ?? string.Empty;
            results.Add(EvaluateSingleReadOnly(host, engine, activeFrame, activeFuncSymbol, lexer, parser, exprText));
        }

        IReadOnlyList<string>? callStack = includeCallstack ? CaptureCallStack(engine) : null;
        return new McpInspectVarsResult
        {
            SessionId = sessionId,
            Status = engine.Status,
            Location = McpDisplayFormatter.ResolveCurrentLocation(engine),
            Variables = results,
            CallStack = callStack,
        };
    }

    public static IReadOnlyList<string> CaptureCallStack(EmueraEngine engine)
    {
        IReadOnlyList<CallFrame> frames = engine.CallStack;
        if (frames.Count == 0)
        {
            return [];
        }

        var result = new List<string>(frames.Count);
        for (int i = frames.Count - 1; i >= 0; i--)
        {
            CallFrame frame = frames[i];
            int pc = Math.Max(0, frame.ProgramCounter - 1);
            if (engine.Module.SourceMap.TryLookup(pc, out SourceLocation loc) && loc.LineNo > 0)
            {
                result.Add(string.Create(CultureInfo.InvariantCulture, $"@{frame.FunctionName}:{loc.LineNo}"));
            }
            else
            {
                result.Add($"@{frame.FunctionName}");
            }
        }

        return result;
    }

    private static McpVarInspectionEntry EvaluateSingleReadOnly(
        HyperaGameHost host,
        EmueraEngine engine,
        CallFrame? activeFrame,
        UserFunctionSymbol? activeFuncSymbol,
        ErbLexer lexer,
        ExpressionParser parser,
        string rawExpression)
    {
        string trimmed = rawExpression.Trim();
        if (trimmed.Length == 0)
        {
            return new McpVarInspectionEntry(rawExpression, false, null, null, "Expression is empty.");
        }

        try
        {
            var diagnostics = new DiagnosticBag();
            var span = new SourceSpan(0, 1, 1, 1, trimmed.Length);
            ImmutableArray<ErbToken> assignCheckTokens = lexer.Tokenize(trimmed, 0, "<inspect>", 1, 1, diagnostics, LexModeFlags.AllowAssignment);

            if (ContainsMutatingToken(assignCheckTokens, out string? mutatingTokenReason))
            {
                return new McpVarInspectionEntry(rawExpression, false, null, null, mutatingTokenReason);
            }

            diagnostics = new DiagnosticBag();
            ImmutableArray<ErbToken> tokens = lexer.Tokenize(trimmed, 0, "<inspect>", 1, 1, diagnostics, LexModeFlags.None);
            var stream = new TokenStream(tokens, span);
            if (stream.IsAtEnd)
            {
                return new McpVarInspectionEntry(rawExpression, false, null, null, "Expression produced no tokens.");
            }

            ExprNode ast = parser.ParseExpression(stream, activeFuncSymbol, "<inspect>", diagnostics);
            if (!stream.IsAtEnd)
            {
                string unexpected = stream.Current.Text ?? stream.Current.Kind.ToString();
                return new McpVarInspectionEntry(
                    rawExpression,
                    false,
                    null,
                    null,
                    $"Unexpected trailing token '{unexpected}' in inspect expression.");
            }

            if (diagnostics.HasErrors)
            {
                string firstError = "Failed to parse expression.";
                foreach (Diagnostic diag in diagnostics.ToImmutableArray())
                {
                    if (diag.Severity == DiagnosticSeverity.Error)
                    {
                        firstError = diag.Message;
                        break;
                    }
                }

                return new McpVarInspectionEntry(rawExpression, false, null, null, firstError);
            }

            if (!ValidateReadOnlyAst(ast, out string? purityError))
            {
                return new McpVarInspectionEntry(rawExpression, false, null, null, purityError);
            }

            if (ast.ValueKind == VariableValueKind.Str)
            {
                string strVal = host.DynamicCompiler.EvaluateStrExpression(engine, activeFrame, trimmed);
                return new McpVarInspectionEntry(rawExpression, true, "str", strVal, null);
            }

            if (ast.ValueKind == VariableValueKind.Real)
            {
                string realVal = host.DynamicCompiler.ExecuteDebugCommand(engine, activeFrame, trimmed);
                return new McpVarInspectionEntry(rawExpression, true, "real", realVal, null);
            }

            long intVal = host.DynamicCompiler.EvaluateIntExpression(engine, activeFrame, trimmed);
            return new McpVarInspectionEntry(
                rawExpression,
                true,
                "int",
                intVal.ToString(CultureInfo.InvariantCulture),
                null);
        }
        catch (Exception ex)
        {
            return new McpVarInspectionEntry(rawExpression, false, null, null, ex.Message);
        }
    }

    private static bool ContainsMutatingToken(ImmutableArray<ErbToken> tokens, out string? reason)
    {
        int parenDepth = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            ErbToken t = tokens[i];
            if (t.Kind == ErbTokenKind.OpenParen)
            {
                parenDepth++;
            }
            else if (t.Kind == ErbTokenKind.CloseParen && parenDepth > 0)
            {
                parenDepth--;
            }
            else if (t.Kind == ErbTokenKind.Comma && parenDepth == 0)
            {
                reason = "Top-level comma-separated expressions are forbidden in read-only inspect_vars.";
                return true;
            }
            else if (t.Kind == ErbTokenKind.Operator && IsMutatingOperator(t.Operator))
            {
                reason = $"Mutating operator '{t.Operator}' is forbidden in read-only inspect_vars.";
                return true;
            }
        }

        reason = null;
        return false;
    }

    private static bool IsMutatingOperator(OperatorKind op) => op is
        OperatorKind.Assign or
        OperatorKind.AssignStr or
        OperatorKind.AddAssign or
        OperatorKind.SubAssign or
        OperatorKind.MulAssign or
        OperatorKind.DivAssign or
        OperatorKind.ModAssign or
        OperatorKind.BitAndAssign or
        OperatorKind.BitOrAssign or
        OperatorKind.BitXorAssign or
        OperatorKind.ShiftLeftAssign or
        OperatorKind.ShiftRightAssign or
        OperatorKind.Increment or
        OperatorKind.Decrement;

    private static bool ValidateReadOnlyAst(ExprNode node, out string? error)
    {
        switch (node)
        {
            case IncDecExpr:
                error = "Increment/decrement expressions are forbidden in read-only inspect_vars.";
                return false;

            case UserMethodCallExpr um:
                error = $"Calling user #FUNCTION '{um.FunctionName}' is forbidden in read-only inspect_vars.";
                return false;

            case BuiltinMethodCallExpr bm:
                if (bm.Method.Kind == BuiltinMethodKind.EXISTVAR && bm.Arguments.Length > 1)
                {
                    error = "Multi-argument EXISTVAR dynamically evaluates subscript expressions and is forbidden in read-only inspect_vars.";
                    return false;
                }

                if (!ReadOnlyBuiltinMethods.Contains(bm.Method.Kind))
                {
                    error = $"Builtin method '{bm.Method.Kind}' is not permitted in read-only inspect_vars.";
                    return false;
                }

                foreach (ExprNode? arg in bm.Arguments)
                {
                    if (arg is not null && !ValidateReadOnlyAst(arg, out error))
                    {
                        return false;
                    }
                }

                break;

            case IntLiteralExpr or RealLiteralExpr or StrLiteralExpr:
                break;

            case UnaryExpr un:
                return ValidateReadOnlyAst(un.Operand, out error);

            case CastExpr cast:
                return ValidateReadOnlyAst(cast.Operand, out error);

            case BinaryExpr bin:
                return ValidateReadOnlyAst(bin.Left, out error) && ValidateReadOnlyAst(bin.Right, out error);

            case TernaryExpr tern:
                return ValidateReadOnlyAst(tern.Condition, out error)
                    && ValidateReadOnlyAst(tern.TrueExpr, out error)
                    && ValidateReadOnlyAst(tern.FalseExpr, out error);

            case KeywordSubscriptExpr kw:
                return ValidateReadOnlyAst(kw.KeyStringExpr, out error);

            case VariableAccessExpr va:
                foreach (ExprNode sub in va.Subscripts)
                {
                    if (!ValidateReadOnlyAst(sub, out error))
                    {
                        return false;
                    }
                }

                break;

            case StrFormExpr form:
                foreach (CompiledFormSegment seg in form.Segments)
                {
                    switch (seg)
                    {
                        case LiteralFormSegment:
                            break;
                        case ValueFormSegment v:
                            if (!ValidateReadOnlyAst(v.Value, out error)) return false;
                            if (v.Width is not null && !ValidateReadOnlyAst(v.Width, out error)) return false;
                            break;
                        case ConditionalFormSegment c:
                            if (!ValidateReadOnlyAst(c.Condition, out error)) return false;
                            if (!ValidateReadOnlyAst(c.TrueBranch, out error)) return false;
                            if (c.FalseBranch is not null && !ValidateReadOnlyAst(c.FalseBranch, out error)) return false;
                            break;
                        default:
                            error = $"Form segment '{seg.GetType().Name}' is not permitted in read-only inspect_vars.";
                            return false;
                    }
                }

                break;

            default:
                error = $"Expression node '{node.GetType().Name}' is not permitted in read-only inspect_vars.";
                return false;
        }

        error = null;
        return true;
    }

    private static UserFunctionSymbol? ResolveActiveFunctionSymbol(SymbolTable symbols, CallFrame? frame)
    {
        if (frame is null || string.IsNullOrEmpty(frame.FunctionName))
        {
            return null;
        }

        if (!symbols.TryGetFunctionsByName(frame.FunctionName, out IReadOnlyList<UserFunctionSymbol> defs) || defs.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < defs.Count; i++)
        {
            if (defs[i].FunctionId == frame.FunctionId)
            {
                return defs[i];
            }
        }

        return defs[0];
    }
}
