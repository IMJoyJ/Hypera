using System.Collections.Immutable;
using System.Globalization;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class CompileTimeConstantFolder
{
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
}
