using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ExpressionParser
{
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
}
