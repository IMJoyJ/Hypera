using System.Globalization;
using System.Text;
using Hypera.Bytecode;

namespace Hypera.Runtime;

public sealed partial class DefaultRuntimeDynamicEvaluator
{
    // -------------------------------------------------------------------------
    // Formatting & Mini Expression Parser Helpers
    // -------------------------------------------------------------------------

    private void AppendFormattedSegment(
        EmueraEngine engine,
        CallFrame? activeFrame,
        StringBuilder sb,
        string rawSegment,
        bool isStrSegment)
    {
        SplitTopLevelCommas(rawSegment, out string exprPart, out string? widthPart, out string? alignPart);
        string rendered;
        if (engine.Module.CompilerOptions.SkiaRealNumericProfile
            && TryGetRealVariableValue(engine, activeFrame, exprPart, out double realVal))
        {
            rendered = realVal.ToString(CultureInfo.InvariantCulture);
        }
        else if (isStrSegment)
        {
            rendered = TryEvaluateStringOrVariable(engine, activeFrame, exprPart);
        }
        else
        {
            long val = EvaluateIntExpression(engine, activeFrame, exprPart);
            rendered = val.ToString(CultureInfo.InvariantCulture);
        }

        if (string.IsNullOrWhiteSpace(widthPart))
        {
            sb.Append(rendered);
            return;
        }

        long targetWidth = EvaluateIntExpression(engine, activeFrame, widthPart);
        if (targetWidth <= 0)
        {
            sb.Append(rendered);
            return;
        }

        bool leftAlign = alignPart is not null && alignPart.Trim().Equals("LEFT", StringComparison.OrdinalIgnoreCase);
        int currentByteWidth = EastAsianStringOps.GetStrlenS(rendered, engine.Options.LanguageCodePage);
        int padSpaces = (int)targetWidth - currentByteWidth;
        if (padSpaces <= 0)
        {
            sb.Append(rendered);
            return;
        }

        if (leftAlign)
        {
            sb.Append(rendered).Append(' ', padSpaces);
        }
        else
        {
            sb.Append(' ', padSpaces).Append(rendered);
        }
    }

    private string TryEvaluateStringOrVariable(EmueraEngine engine, CallFrame? activeFrame, string expr)
    {
        string trimmed = expr.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (trimmed.Contains('+') || (trimmed.StartsWith('"') && trimmed.EndsWith('"')))
        {
            return EvaluateStrExpression(engine, activeFrame, trimmed);
        }

        return GetVariableStr(engine, activeFrame, trimmed);
    }

    private bool TryGetRealVariableValue(
        EmueraEngine engine,
        CallFrame? activeFrame,
        string expr,
        out double realValue)
    {
        realValue = 0.0;
        string trimmed = expr.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '"' || char.IsAsciiDigit(trimmed[0]))
        {
            return false;
        }

        // Only treat simple variable designators (no top-level operators outside parens) as direct Real slots.
        int depth = 0;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (depth == 0 && c is '+' or '-' or '*' or '/' or '%' or '=' or '!' or '<' or '>' or '&' or '|' or '^' or '?' or ',')
            {
                return false;
            }
        }

        try
        {
            ParseVariableDesignator(engine, activeFrame, trimmed, out string varName, out string? funcScope, out Span<long> indices, out int indexCount);
            ReadOnlySpan<long> idxSpan = indices[..indexCount];

            if (funcScope is null
                && activeFrame is not null
                && activeFrame.TryGetLocal(varName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local)
                && local is not null)
            {
                if (local.ValueKind != VariableValueKind.Real)
                {
                    return false;
                }

                int flat = local.ComputeFlatIndex(idxSpan);
                realValue = BitConverter.Int64BitsToDouble(local.IntArray![flat]);
                return true;
            }

            VariableStore store = engine.RequireVariableStore();
            string lookupName = ResolveLookupVariableName(store, activeFrame, varName, funcScope);
            if (!store.TryResolveSlot(lookupName, out int slotId))
            {
                return false;
            }

            VariableSlotStorage? slot = store.TryGetSlot(slotId);
            if (slot is not { ValueKind: VariableValueKind.Real })
            {
                return false;
            }

            realValue = BitConverter.Int64BitsToDouble(store.GetInt(slotId, idxSpan));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ParseVariableDesignator(
        EmueraEngine engine,
        CallFrame? activeFrame,
        string rawDesignator,
        out string varName,
        out string? funcScope,
        out Span<long> indicesOut,
        out int indexCount)
    {
        indicesOut = new long[3];
        indexCount = 0;
        funcScope = null;

        string s = (rawDesignator ?? string.Empty).Trim();
        var parts = SplitTopLevelColons(s);
        string head = parts[0].Trim();

        int atPos = head.IndexOf('@');
        if (atPos > 0)
        {
            varName = head[..atPos].Trim();
            funcScope = head[(atPos + 1)..].Trim();
        }
        else
        {
            varName = head;
        }

        VariableStore store = engine.RequireVariableStore();
        for (int p = 1; p < parts.Count && indexCount < 3; p++)
        {
            string sub = parts[p].Trim();
            if (sub.Length >= 2 && sub[0] == '(' && sub[^1] == ')')
            {
                sub = sub[1..^1].Trim();
            }

            if (long.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out long literalIdx))
            {
                indicesOut[indexCount++] = literalIdx;
            }
            else if (store.TryResolveKeywordIndex(varName, p, sub, out long kwIdx))
            {
                indicesOut[indexCount++] = kwIdx;
            }
            else
            {
                indicesOut[indexCount++] = EvaluateIntExpression(engine, activeFrame, sub);
            }
        }
    }

    internal static string ResolveLookupVariableName(
        VariableStore store,
        CallFrame? activeFrame,
        string varName,
        string? explicitFuncScope)
    {
        if (!string.IsNullOrEmpty(explicitFuncScope))
        {
            string candidate = $"{varName}@{explicitFuncScope}";
            if (store.TryResolveSlot(candidate, out _))
            {
                return candidate;
            }
        }

        if (activeFrame is not null)
        {
            // Check function-private static #DIM (`FUNC::VAR` or `VAR@FUNC`) and function-static `LOCAL@FUNC`
            string scopedAt = $"{varName}@{activeFrame.FunctionName}";
            if (_HasDirectName(store, scopedAt))
            {
                return scopedAt;
            }

            string scopedColons = $"{activeFrame.FunctionName}::{varName}";
            if (_HasDirectName(store, scopedColons))
            {
                return scopedColons;
            }

            if (varName.Equals("LOCAL", StringComparison.OrdinalIgnoreCase) ||
                varName.Equals("LOCALS", StringComparison.OrdinalIgnoreCase) ||
                varName.Equals("ARG", StringComparison.OrdinalIgnoreCase) ||
                varName.Equals("ARGS", StringComparison.OrdinalIgnoreCase) ||
                (store.CompilerOptions.SkiaRealNumericProfile &&
                    (varName.Equals("LOCALF", StringComparison.OrdinalIgnoreCase) ||
                     varName.Equals("ARGF", StringComparison.OrdinalIgnoreCase))))
            {
                return scopedAt;
            }
        }

        return varName;
    }

    private static bool _HasDirectName(VariableStore store, string candidate) =>
        store.TryResolveExistingSlot(candidate, out _);

    private static List<string> SplitTopLevelColons(string s)
    {
        var parts = new List<string>(4);
        int depth = 0;
        bool inQuotes = false;
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"' && (i == 0 || s[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c == '(') depth++;
                else if (c == ')') depth--;
                else if (c == ':' && depth == 0)
                {
                    parts.Add(s[start..i]);
                    start = i + 1;
                }
            }
        }

        parts.Add(s[start..]);
        return parts;
    }

    private static void SplitTopLevelCommas(string s, out string first, out string? second, out string? third)
    {
        second = null;
        third = null;
        int depth = 0;
        bool inQuotes = false;
        int firstComma = -1;
        int secondComma = -1;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"' && (i == 0 || s[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c == '(') depth++;
                else if (c == ')') depth--;
                else if (c == ',' && depth == 0)
                {
                    if (firstComma < 0)
                    {
                        firstComma = i;
                    }
                    else if (secondComma < 0)
                    {
                        secondComma = i;
                        break;
                    }
                }
            }
        }

        if (firstComma < 0)
        {
            first = s;
        }
        else if (secondComma < 0)
        {
            first = s[..firstComma];
            second = s[(firstComma + 1)..];
        }
        else
        {
            first = s[..firstComma];
            second = s.Substring(firstComma + 1, secondComma - (firstComma + 1));
            third = s[(secondComma + 1)..];
        }
    }

    private static int FindClosingDelimiter(string s, int start, char delimiter)
    {
        int parenDepth = 0;
        bool inQuotes = false;
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                i++;
                continue;
            }

            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c == '(') parenDepth++;
                else if (c == ')') parenDepth--;
                else if (c == delimiter && parenDepth <= 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static int FindMatchingFormTernaryEnd(string s, int start, out int questionPos, out int hashPos)
    {
        questionPos = -1;
        hashPos = -1;
        int nested = 0;
        for (int i = start; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                if (s[i + 1] == '@')
                {
                    if (questionPos < 0)
                    {
                        nested++;
                    }
                    else if (nested > 0)
                    {
                        nested--;
                    }
                    else
                    {
                        return i + 2;
                    }

                    i++;
                    continue;
                }

                i++;
                continue;
            }

            if (nested == 0)
            {
                if (s[i] == '?' && questionPos < 0)
                {
                    questionPos = i;
                }
                else if (s[i] == '#' && questionPos >= 0 && hashPos < 0)
                {
                    hashPos = i;
                }
            }
        }

        return -1;
    }
}
