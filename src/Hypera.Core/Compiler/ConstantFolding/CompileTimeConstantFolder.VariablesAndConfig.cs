using System.Globalization;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class CompileTimeConstantFolder
{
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
}
