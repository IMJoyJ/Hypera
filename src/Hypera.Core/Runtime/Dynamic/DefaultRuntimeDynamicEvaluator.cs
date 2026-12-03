using System.Globalization;
using System.Text;
using Hypera.Bytecode;

namespace Hypera.Runtime;

/// <summary>
/// Built-in zero-dependency dynamic evaluator supporting <c>GETVAR</c>/<c>GETVARS</c>/<c>SETVAR</c>/<c>EXISTVAR</c>,
/// <c>FORM</c> string interpolation (<c>%str%</c>, <c>{int,width,LEFT|RIGHT}</c>, <c>\@ cond ? a # b \@</c>),
/// and arithmetic/comparison/logical expressions across global, character, function-static, and frame-local/ref variables.
/// Can be overridden via <see cref="EmueraEngine.DynamicEvaluator"/> by <c>RuntimeDynamicCompiler</c>.
/// </summary>
public sealed partial class DefaultRuntimeDynamicEvaluator : IDynamicEvaluator
{
    public static DefaultRuntimeDynamicEvaluator Instance { get; } = new();

    public long EvaluateIntExpression(EmueraEngine engine, CallFrame? activeFrame, string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return 0L;
        }

        var parser = new MiniExprParser(engine, activeFrame, expression);
        return parser.ParseTernaryInt();
    }

    public string EvaluateStrExpression(EmueraEngine engine, CallFrame? activeFrame, string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> trimmed = expression.AsSpan().Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            return EvaluateStrForm(engine, activeFrame, trimmed[1..^1].ToString());
        }

        var parser = new MiniExprParser(engine, activeFrame, expression);
        return parser.ParseStringExpr();
    }

    public string EvaluateStrForm(EmueraEngine engine, CallFrame? activeFrame, string formTemplate)
    {
        if (string.IsNullOrEmpty(formTemplate))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(formTemplate.Length + 16);
        int i = 0;
        while (i < formTemplate.Length)
        {
            char c = formTemplate[i];
            if (c == '\\' && i + 1 < formTemplate.Length)
            {
                char next = formTemplate[i + 1];
                if (next == '@')
                {
                    int endAt = FindMatchingFormTernaryEnd(formTemplate, i + 2, out int qPos, out int hashPos);
                    if (endAt > i)
                    {
                        string condText = formTemplate.Substring(i + 2, qPos - (i + 2));
                        string trueForm = hashPos >= 0
                            ? formTemplate.Substring(qPos + 1, hashPos - (qPos + 1))
                            : formTemplate.Substring(qPos + 1, endAt - 2 - (qPos + 1));
                        string falseForm = hashPos >= 0
                            ? formTemplate.Substring(hashPos + 1, endAt - 2 - (hashPos + 1))
                            : string.Empty;

                        long cond = EvaluateIntExpression(engine, activeFrame, condText);
                        sb.Append(EvaluateStrForm(engine, activeFrame, cond != 0 ? trueForm.TrimStart() : falseForm.TrimStart()));
                        i = endAt;
                        continue;
                    }
                }

                sb.Append(next);
                i += 2;
                continue;
            }

            if (c is '%' or '{')
            {
                // Triple symbol handling (%%% or {{{) when !SystemIgnoreTripleSymbol
                if (!engine.Module.CompilerOptions.SystemIgnoreTripleSymbol &&
                    i + 2 < formTemplate.Length &&
                    formTemplate[i + 1] == c &&
                    formTemplate[i + 2] == c)
                {
                    sb.Append(c, 3);
                    i += 3;
                    continue;
                }

                char closing = c == '%' ? '%' : '}';
                int closeIdx = FindClosingDelimiter(formTemplate, i + 1, closing);
                if (closeIdx > i)
                {
                    string inner = formTemplate.Substring(i + 1, closeIdx - (i + 1));
                    AppendFormattedSegment(engine, activeFrame, sb, inner, isStrSegment: c == '%');
                    i = closeIdx + 1;
                    continue;
                }
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    public long GetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression)
    {
        ParseVariableDesignator(engine, activeFrame, variableExpression, out string varName, out string? funcScope, out Span<long> indices, out int indexCount);
        ReadOnlySpan<long> idxSpan = indices[..indexCount];

        if (funcScope is null && activeFrame is not null && activeFrame.TryGetLocal(varName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local) && local is not null)
        {
            if (local.ValueKind == VariableValueKind.Str)
            {
                throw new InvalidOperationException($"Local variable '{varName}' is not a numeric variable.");
            }

            int flat = local.ComputeFlatIndex(idxSpan);
            long rawLocal = local.IntArray![flat];
            return local.ValueKind == VariableValueKind.Real
                ? TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(rawLocal))
                : rawLocal;
        }

        VariableStore store = engine.RequireVariableStore();
        string lookupName = ResolveLookupVariableName(store, activeFrame, varName, funcScope);
        if (!store.TryResolveSlot(lookupName, out int slotId))
        {
            throw new KeyNotFoundException($"Unknown integer variable '{variableExpression}'.");
        }

        long raw = store.GetInt(slotId, idxSpan);
        VariableSlotStorage? slot = store.TryGetSlot(slotId);
        return slot is { ValueKind: VariableValueKind.Real }
            ? TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
            : raw;
    }

    public string GetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression)
    {
        ParseVariableDesignator(engine, activeFrame, variableExpression, out string varName, out string? funcScope, out Span<long> indices, out int indexCount);
        ReadOnlySpan<long> idxSpan = indices[..indexCount];

        if (funcScope is null && activeFrame is not null && activeFrame.TryGetLocal(varName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local) && local is not null)
        {
            if (local.ValueKind != VariableValueKind.Str)
            {
                throw new InvalidOperationException($"Local variable '{varName}' is not a string variable.");
            }

            int flat = local.ComputeFlatIndex(idxSpan);
            return local.StrArray![flat];
        }

        VariableStore store = engine.RequireVariableStore();
        string lookupName = ResolveLookupVariableName(store, activeFrame, varName, funcScope);
        if (!store.TryResolveSlot(lookupName, out int slotId))
        {
            throw new KeyNotFoundException($"Unknown string variable '{variableExpression}'.");
        }

        return store.GetStr(slotId, idxSpan);
    }

    public void SetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, long value)
    {
        ParseVariableDesignator(engine, activeFrame, variableExpression, out string varName, out string? funcScope, out Span<long> indices, out int indexCount);
        ReadOnlySpan<long> idxSpan = indices[..indexCount];

        if (funcScope is null && activeFrame is not null && activeFrame.TryGetLocal(varName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local) && local is not null)
        {
            if (local.ValueKind == VariableValueKind.Str)
            {
                throw new InvalidOperationException($"Local variable '{varName}' is not a numeric variable.");
            }

            int flat = local.ComputeFlatIndex(idxSpan);
            local.IntArray![flat] = local.ValueKind == VariableValueKind.Real
                ? BitConverter.DoubleToInt64Bits((double)value)
                : value;
            return;
        }

        VariableStore store = engine.RequireVariableStore();
        string lookupName = ResolveLookupVariableName(store, activeFrame, varName, funcScope);
        if (!store.TryResolveSlot(lookupName, out int slotId))
        {
            throw new KeyNotFoundException($"Unknown integer variable '{variableExpression}'.");
        }

        VariableSlotStorage? slot = store.TryGetSlot(slotId);
        long stored = slot is { ValueKind: VariableValueKind.Real }
            ? BitConverter.DoubleToInt64Bits((double)value)
            : value;
        store.SetInt(slotId, stored, idxSpan);
    }

    public void SetVariableReal(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, double value)
    {
        ParseVariableDesignator(engine, activeFrame, variableExpression, out string varName, out string? funcScope, out Span<long> indices, out int indexCount);
        ReadOnlySpan<long> idxSpan = indices[..indexCount];

        if (funcScope is null && activeFrame is not null && activeFrame.TryGetLocal(varName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local) && local is not null)
        {
            if (local.ValueKind == VariableValueKind.Str)
            {
                throw new InvalidOperationException($"Local variable '{varName}' is not a numeric variable.");
            }

            int flat = local.ComputeFlatIndex(idxSpan);
            local.IntArray![flat] = local.ValueKind == VariableValueKind.Real
                ? BitConverter.DoubleToInt64Bits(value)
                : TruncateDoubleToInt64(value);
            return;
        }

        VariableStore store = engine.RequireVariableStore();
        string lookupName = ResolveLookupVariableName(store, activeFrame, varName, funcScope);
        if (!store.TryResolveSlot(lookupName, out int slotId))
        {
            throw new KeyNotFoundException($"Unknown numeric variable '{variableExpression}'.");
        }

        VariableSlotStorage? slot = store.TryGetSlot(slotId);
        long stored = slot is { ValueKind: VariableValueKind.Real }
            ? BitConverter.DoubleToInt64Bits(value)
            : TruncateDoubleToInt64(value);
        store.SetInt(slotId, stored, idxSpan);
    }

    public void SetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, string value)
    {
        ParseVariableDesignator(engine, activeFrame, variableExpression, out string varName, out string? funcScope, out Span<long> indices, out int indexCount);
        ReadOnlySpan<long> idxSpan = indices[..indexCount];

        if (funcScope is null && activeFrame is not null && activeFrame.TryGetLocal(varName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local) && local is not null)
        {
            if (local.ValueKind != VariableValueKind.Str)
            {
                throw new InvalidOperationException($"Local variable '{varName}' is not a string variable.");
            }

            int flat = local.ComputeFlatIndex(idxSpan);
            local.StrArray![flat] = value ?? string.Empty;
            return;
        }

        VariableStore store = engine.RequireVariableStore();
        string lookupName = ResolveLookupVariableName(store, activeFrame, varName, funcScope);
        if (!store.TryResolveSlot(lookupName, out int slotId))
        {
            throw new KeyNotFoundException($"Unknown string variable '{variableExpression}'.");
        }

        store.SetStr(slotId, value ?? string.Empty, idxSpan);
    }

    public long VariableExists(EmueraEngine engine, CallFrame? activeFrame, string variableName)
    {
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return 0L;
        }

        string trimmed = variableName.Trim();
        if (trimmed.Contains(':'))
        {
            return 0L;
        }

        if (activeFrame is not null && activeFrame.TryGetLocal(trimmed, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local) && local is not null)
        {
            return local.ValueKind == VariableValueKind.Str ? 2L : 1L;
        }

        VariableStore store = engine.RequireVariableStore();
        string lookup = ResolveLookupVariableName(store, activeFrame, trimmed, null);
        if (store.TryResolveSlot(lookup, out int slotId))
        {
            VariableSlotStorage slot = store.GetSlotOrThrow(slotId);
            return slot.ValueKind == VariableValueKind.Str ? 2L : 1L;
        }

        return 0L;
    }

    public long VariableCellExists(EmueraEngine engine, CallFrame? activeFrame, string variableCellExpression, long flag)
    {
        if (flag == 0L)
        {
            return VariableExists(engine, activeFrame, variableCellExpression);
        }

        if (string.IsNullOrWhiteSpace(variableCellExpression))
        {
            return 0L;
        }

        try
        {
            string s = variableCellExpression.Trim();
            List<string> parts = SplitTopLevelColons(s);
            if (parts.Count == 0 || parts.Count > 4)
            {
                return 0L;
            }

            string head = parts[0].Trim();
            if (string.IsNullOrEmpty(head))
            {
                return 0L;
            }

            string varName;
            string? funcScope = null;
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
            if (funcScope is null
                && activeFrame is not null
                && activeFrame.TryGetLocal(varName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? local)
                && local is not null)
            {
                if (local.Scope == VariableScopeKind.Reference && !local.IsBoundRef)
                {
                    return 0L;
                }

                if (!TryEvaluateCellSubscripts(engine, activeFrame, store, varName, parts, isCharaData: false, out long s0, out long s1, out long s2, out int count))
                {
                    return 0L;
                }

                return AreIndicesInBounds(local.Rank, local.Dim0, local.Dim1, local.Dim2, count, s0, s1, s2) ? 1L : 0L;
            }

            string lookupName = ResolveLookupVariableName(store, activeFrame, varName, funcScope);
            if (!store.TryResolveSlot(lookupName, out int slotId))
            {
                return 0L;
            }

            VariableSlotStorage slot = store.GetSlotOrThrow(slotId);
            if (!TryEvaluateCellSubscripts(engine, activeFrame, store, varName, parts, slot.IsCharaData, out long i0, out long i1, out long i2, out int subCount))
            {
                return 0L;
            }

            if (slot.IsCharaData)
            {
                CharacterStore chars = store.Characters;
                if (!chars.TryGetSchema(slotId, out CharacterSlotSchema? schema) || schema is null)
                {
                    return 0L;
                }

                long charaIdx;
                int remCount;
                long r0 = 0, r1 = 0, r2 = 0;
                if (subCount == 0)
                {
                    charaIdx = store.Target;
                    remCount = 0;
                }
                else if (schema.SubRank >= 1 && subCount == 1)
                {
                    charaIdx = store.Target;
                    remCount = 1;
                    r0 = i0;
                }
                else
                {
                    charaIdx = i0;
                    remCount = subCount - 1;
                    r0 = i1;
                    r1 = i2;
                }

                if ((ulong)charaIdx >= (ulong)chars.Count)
                {
                    return 0L;
                }

                return AreIndicesInBounds(schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2, remCount, r0, r1, r2) ? 1L : 0L;
            }

            return AreIndicesInBounds(slot.Rank, slot.Dim0, slot.Dim1, slot.Dim2, subCount, i0, i1, i2) ? 1L : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private static long TruncateDoubleToInt64(double value) =>
        double.IsNaN(value) ? 0L : unchecked((long)value);

    private bool TryEvaluateCellSubscripts(
        EmueraEngine engine,
        CallFrame? activeFrame,
        VariableStore store,
        string varName,
        List<string> parts,
        bool isCharaData,
        out long s0,
        out long s1,
        out long s2,
        out int count)
    {
        s0 = s1 = s2 = 0;
        count = 0;
        int totalSubs = parts.Count - 1;
        for (int p = 1; p < parts.Count; p++)
        {
            string sub = parts[p].Trim();
            if (string.IsNullOrEmpty(sub))
            {
                return false;
            }

            if (sub.Length >= 2 && sub[0] == '(' && sub[^1] == ')')
            {
                sub = sub[1..^1].Trim();
            }

            // For 1-subscript chara syntax `CFLAG:好感度`, keyword dimension is 1 (character element dim),
            // whereas for 2-subscript `CFLAG:0:好感度`, p=2 is also dim 1!
            int kwDim = isCharaData
                ? (totalSubs == 1 ? 1 : p - 1)
                : p;

            long val;
            if (long.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out long literalIdx))
            {
                val = literalIdx;
            }
            else if (kwDim >= 1 && store.TryResolveKeywordIndex(varName, kwDim, sub, out long kwIdx))
            {
                val = kwIdx;
            }
            else if (IsBareIdentifierLike(sub))
            {
                // Unresolved bare identifier in cell subscript: only valid if it resolves to an existing numeric variable!
                if (VariableExists(engine, activeFrame, sub) != 1L)
                {
                    return false;
                }

                val = GetVariableInt(engine, activeFrame, sub);
            }
            else
            {
                val = EvaluateIntExpression(engine, activeFrame, sub);
            }

            if (count == 0) s0 = val;
            else if (count == 1) s1 = val;
            else if (count == 2) s2 = val;
            else return false;
            count++;
        }

        return true;
    }

    private static bool IsBareIdentifierLike(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!(char.IsLetterOrDigit(c) || c == '_' || c > 0x7F))
            {
                return false;
            }
        }

        return !char.IsAsciiDigit(text[0]);
    }

    internal static bool AreIndicesInBounds(int rank, int d0, int d1, int d2, int count, long i0, long i1, long i2)
    {
        if (rank <= 0)
        {
            return count == 0 || (count == 1 && i0 == 0);
        }

        if (count > rank)
        {
            return false;
        }

        if (count >= 1 && (ulong)i0 >= (ulong)d0) return false;
        if (count >= 2 && (ulong)i1 >= (ulong)d1) return false;
        if (count >= 3 && (ulong)i2 >= (ulong)d2) return false;
        return true;
    }
}
