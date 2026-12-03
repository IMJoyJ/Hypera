using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private void PreRegisterScopedVariable(
        UserFunctionSymbol fn,
        bool isString,
        ReadOnlySpan<char> rawTail,
        PreprocessedLine line,
        int leadSkip,
        SymbolTable symbols,
        ErbLexer lexer,
        ExpressionParser exprParser,
        CompileTimeConstantFolder constantFolder,
        DiagnosticBag diagnostics,
        bool isDebugMode)
    {
        if (rawTail.IsEmpty || !(rawTail[0] == ' ' || rawTail[0] == '\t' || (_options.SystemAllowFullSpace && rawTail[0] == '\u3000')))
        {
            return;
        }

        ReadOnlySpan<char> argText = StripTrailingCommentOutsideQuotes(
            rawTail,
            _options.EnableSpecialCommentPrefixes,
            isDebugMode,
            _options.SystemAllowFullSpace).Trim();
        int eqIdx = FindTopLevelEquals(argText);
        ReadOnlySpan<char> lhs = eqIdx >= 0 ? argText[..eqIdx].Trim() : argText;

        List<string> parts = SplitTopLevelCommas(lhs);
        string varName = parts.Count > 0 ? parts[0].Trim() : string.Empty;
        SourceSpan span = line.CreateSpan(leadSkip, line.Text.Length - leadSkip);
        string kind = isString ? "VARS" : "VARI";

        if (string.IsNullOrEmpty(varName) || char.IsAsciiDigit(varName[0]))
        {
            diagnostics.ReportError("ERA1520", $"Invalid variable name '{varName}' in {kind}.", span, fn.FilePath, null, [varName, kind]);
            return;
        }

        // Allow VARI/VARS to shadow built-in variables (LOCAL, LOCALS, ARG, ARGS, STR, COUNT, etc.)
        // while still forbidding syntax/modifier keywords, macros, instructions, and methods.
        if (symbols.IsScopedVarForbiddenKeyword(varName)
            || symbols.IsMacroDefined(varName)
            || BuiltinInstructionCatalog.TryGet(varName, _options.IgnoreCase, _options.UseScopedVariableInstruction, out _)
            || BuiltinMethodCatalog.TryGet(varName, _options.IgnoreCase, _options.SkiaRealNumericProfile, out _))
        {
            diagnostics.ReportError("ERA1521", $"Scoped variable '{varName}' conflicts with a reserved keyword, instruction, or method.", span, fn.FilePath, null, [varName], "diag.ERA1521.conflict");
            return;
        }

        if (fn.PrivateVariables.TryGetValue(varName, out ResolvedVariable? existing))
        {
            if (existing.ValueKind != (isString ? VariableValueKind.Str : VariableValueKind.Int))
            {
                diagnostics.ReportError("ERA1521", $"Conflicting redeclaration of scoped variable '{varName}'.", span, fn.FilePath, null, [varName], "diag.ERA1521.redecl");
            }

            return;
        }

        ImmutableArray<int> dims = [1];
        if (parts.Count > 1)
        {
            if (parts.Count - 1 > 3)
            {
                string extraDim = parts[4].Trim();
                diagnostics.ReportError("ERA1522", $"Invalid array dimension '{extraDim}' in {kind} (at most 3 dimensions supported).", span, fn.FilePath, null, [extraDim, kind]);
                return;
            }

            var dimBuilder = ImmutableArray.CreateBuilder<int>(parts.Count - 1);
            for (int i = 1; i < parts.Count; i++)
            {
                string dimStr = parts[i].Trim();
                if (!TryFoldScopedVarDimension(dimStr, line, fn, lexer, exprParser, constantFolder, out int d))
                {
                    diagnostics.ReportError("ERA1522", $"Invalid array dimension '{dimStr}' in {kind}.", span, fn.FilePath, null, [dimStr, kind]);
                    return;
                }

                dimBuilder.Add(d);
            }

            dims = dimBuilder.ToImmutable();
        }
        else if (eqIdx >= 0)
        {
            ReadOnlySpan<char> rhs = argText[(eqIdx + 1)..].Trim();
            int inferredCount = CountTopLevelCommaItems(rhs);
            if (inferredCount > 1 && inferredCount <= 1_000_000)
            {
                dims = [inferredCount];
            }
        }

        fn.PrivateVariables[varName] = new ResolvedVariable
        {
            SlotId = -1,
            Name = varName,
            ValueKind = isString ? VariableValueKind.Str : VariableValueKind.Int,
            Scope = VariableScopeKind.FunctionDynamic,
            ArrayRank = dims.Length,
            Dimensions = dims,
            IsRegisterPromoted = false,
            OwnerFunctionName = fn.Name,
        };
    }

    private static bool TryFoldScopedVarDimension(
        string dimText,
        PreprocessedLine line,
        UserFunctionSymbol fn,
        ErbLexer lexer,
        ExpressionParser exprParser,
        CompileTimeConstantFolder constantFolder,
        out int dimension)
    {
        dimension = 0;
        if (string.IsNullOrWhiteSpace(dimText))
        {
            return false;
        }

        if (int.TryParse(dimText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int direct))
        {
            if (direct is > 0 and <= 1_000_000)
            {
                dimension = direct;
                return true;
            }

            return false;
        }

        var localDiags = new DiagnosticBag();
        SourceSpan fallbackSpan = line.CreateSpan(0, line.Text.Length);
        ImmutableArray<ErbToken> tokens = lexer.Tokenize(dimText, line.FileId, fn.FilePath, line.LineNo, line.StartColumn, localDiags);
        var ts = new TokenStream(tokens, fallbackSpan);
        if (ts.IsAtEnd)
        {
            return false;
        }

        ExprNode dimExpr = exprParser.ParseExpression(ts, fn, fn.FilePath, localDiags, stopAtComma: true);
        if (localDiags.HasErrors || !ts.IsAtEnd)
        {
            return false;
        }

        if (!constantFolder.TryFoldInt(dimExpr, out long folded, out _, out _, activeFunction: fn, filePath: fn.FilePath, lineNo: line.LineNo)
            || folded is <= 0 or > 1_000_000)
        {
            return false;
        }

        dimension = (int)folded;
        return true;
    }

    private static List<string> SplitTopLevelCommas(ReadOnlySpan<char> span)
    {
        var result = new List<string>(4);
        int start = 0;
        int parenDepth = 0;
        int bracketDepth = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (TrySkipStringLiteral(span, ref i))
            {
                i--;
                continue;
            }

            char c = span[i];
            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == '[') bracketDepth++;
            else if (c == ']' && bracketDepth > 0) bracketDepth--;
            else if (c == ',' && parenDepth == 0 && bracketDepth == 0)
            {
                result.Add(span[start..i].ToString());
                start = i + 1;
            }
        }

        result.Add(span[start..].ToString());
        return result;
    }

    private static int CountTopLevelCommaItems(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return 0;
        }

        int count = 1;
        int parenDepth = 0;
        int bracketDepth = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (TrySkipStringLiteral(span, ref i))
            {
                i--;
                continue;
            }

            char c = span[i];
            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == '[') bracketDepth++;
            else if (c == ']' && bracketDepth > 0) bracketDepth--;
            else if (c == ',' && parenDepth == 0 && bracketDepth == 0)
            {
                count++;
            }
        }

        return count;
    }
}
