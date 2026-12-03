using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class CompileTimeConstantFolder
{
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
}
