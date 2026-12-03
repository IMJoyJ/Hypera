using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Data;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private static long EvalArrayMultiSort(EmueraEngine engine, CallWindow w)
    {
        if (w.Count < 1 || w.GetTag(0) != CallArgTag.ByRef)
        {
            return 0L;
        }

        int[] perm;
        VariableValueKind msortKind = w.ResolveRefValueKind(0);
        if (msortKind == VariableValueKind.Str)
        {
            if (!SpanBuiltins.TryBuildMultiSortPermutation(w.ResolveRefStrSpan(0), ascending: true, fixedLength: -1, abortOnEmptyWhenUnbounded: false, out perm))
            {
                return 0L;
            }
        }
        else if (msortKind == VariableValueKind.Real)
        {
            perm = SpanBuiltins.BuildMultiSortPermutationReal(w.ResolveRefIntSpan(0), ascending: true, fixedLength: -1);
        }
        else
        {
            perm = SpanBuiltins.BuildMultiSortPermutation(w.ResolveRefIntSpan(0), ascending: true, fixedLength: -1);
        }

        for (int i = 0; i < w.Count; i++)
        {
            if (!ApplyMultiSortToRefArg(engine, w, i, perm))
            {
                return 0L;
            }
        }

        return 1L;
    }

    private static long EvalArrayMultiSortEx(EmueraEngine engine, CallWindow w)
    {
        VariableStore vars = engine.RequireVariableStore();
        bool asc = !w.HasArg(2) || w.GetInt(2, 1L) != 0;
        int fixedLen = w.HasArg(3) ? (int)w.GetInt(3) : -1;
        if (fixedLen == 0)
        {
            return 0L;
        }

        int[] perm;
        if (w.GetTag(0) == CallArgTag.ByRef)
        {
            VariableValueKind exKind = w.ResolveRefValueKind(0);
            if (exKind == VariableValueKind.Str)
            {
                if (!SpanBuiltins.TryBuildMultiSortPermutation(w.ResolveRefStrSpan(0), asc, fixedLen, abortOnEmptyWhenUnbounded: true, out perm))
                {
                    return 0L;
                }
            }
            else if (exKind == VariableValueKind.Real)
            {
                perm = SpanBuiltins.BuildMultiSortPermutationReal(w.ResolveRefIntSpan(0), asc, fixedLen);
            }
            else
            {
                perm = SpanBuiltins.BuildMultiSortPermutation(w.ResolveRefIntSpan(0), asc, fixedLen);
            }
        }
        else
        {
            string keyVarName = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(vars, w.Frame, w.GetStr(0).Trim(), null);
            if (!vars.TryResolveSlot(keyVarName, out int keySlot))
            {
                return 0L;
            }

            VariableSlotStorage ks = vars.GetSlotOrThrow(keySlot);
            if (ks.ValueKind == VariableValueKind.Str)
            {
                if (!SpanBuiltins.TryBuildMultiSortPermutation(vars.GetStrSpan(keySlot), asc, fixedLen, abortOnEmptyWhenUnbounded: true, out perm))
                {
                    return 0L;
                }
            }
            else if (ks.ValueKind == VariableValueKind.Real)
            {
                perm = SpanBuiltins.BuildMultiSortPermutationReal(vars.GetIntSpan(keySlot), asc, fixedLen);
            }
            else
            {
                perm = SpanBuiltins.BuildMultiSortPermutation(vars.GetIntSpan(keySlot), asc, fixedLen);
            }
        }

        ReadOnlySpan<string> targetNames = w.ResolveRefStrSpan(1);
        for (int i = 0; i < targetNames.Length; i++)
        {
            string tName = targetNames[i];
            if (string.IsNullOrWhiteSpace(tName))
            {
                break;
            }

            if (!ApplyMultiSortByName(vars, w.Frame, tName.Trim(), perm))
            {
                return 0L;
            }
        }

        return 1L;
    }

    private static bool ApplyMultiSortToRefArg(EmueraEngine engine, CallWindow w, int argIndex, ReadOnlySpan<int> perm)
    {
        var (slotId, origin, _) = w.GetByRef(argIndex);
        if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
        {
            FrameLocalStorage loc = w.Frame.LocalSlots[slotId];
            int stride = loc.Dim1 * loc.Dim2;
            return loc.ValueKind != VariableValueKind.Str
                ? SpanBuiltins.ApplyFirstDimensionPermutation(loc.GetIntSpan(), loc.Dim0, stride, perm)
                : SpanBuiltins.ApplyFirstDimensionPermutation(loc.GetStrSpan(), loc.Dim0, stride, perm);
        }

        VariableStore vars = engine.RequireVariableStore();
        VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
        int rowStride = slot.Dim1 * slot.Dim2;
        return slot.ValueKind != VariableValueKind.Str
            ? SpanBuiltins.ApplyFirstDimensionPermutation(vars.GetIntSpan(slotId), slot.Dim0, rowStride, perm)
            : SpanBuiltins.ApplyFirstDimensionPermutation(vars.GetStrSpan(slotId), slot.Dim0, rowStride, perm);
    }

    private static bool ApplyMultiSortByName(VariableStore vars, CallFrame frame, string name, ReadOnlySpan<int> perm)
    {
        if (frame.TryGetLocal(name, vars.CompilerOptions.IgnoreCase, out FrameLocalStorage? loc) && loc is not null)
        {
            int stride = loc.Dim1 * loc.Dim2;
            return loc.ValueKind != VariableValueKind.Str
                ? SpanBuiltins.ApplyFirstDimensionPermutation(loc.GetIntSpan(), loc.Dim0, stride, perm)
                : SpanBuiltins.ApplyFirstDimensionPermutation(loc.GetStrSpan(), loc.Dim0, stride, perm);
        }

        string lookup = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(vars, frame, name, null);
        if (!vars.TryResolveSlot(lookup, out int slotId))
        {
            return false;
        }

        VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
        int rowStride = slot.Dim1 * slot.Dim2;
        return slot.ValueKind != VariableValueKind.Str
            ? SpanBuiltins.ApplyFirstDimensionPermutation(vars.GetIntSpan(slotId), slot.Dim0, rowStride, perm)
            : SpanBuiltins.ApplyFirstDimensionPermutation(vars.GetStrSpan(slotId), slot.Dim0, rowStride, perm);
    }

    private static void CopyNamedArray(EmueraEngine engine, CallFrame frame, string srcName, string dstName)
    {
        VariableStore vars = engine.RequireVariableStore();
        bool srcIsLocal = frame.TryGetLocal(srcName, vars.CompilerOptions.IgnoreCase, out FrameLocalStorage? srcLoc) && srcLoc is not null;
        bool dstIsLocal = frame.TryGetLocal(dstName, vars.CompilerOptions.IgnoreCase, out FrameLocalStorage? dstLoc) && dstLoc is not null;

        int srcSlot = -1;
        int dstSlot = -1;
        if (!srcIsLocal)
        {
            string sLookup = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(vars, frame, srcName, null);
            if (!vars.TryResolveSlot(sLookup, out srcSlot))
            {
                throw new KeyNotFoundException($"ARRAYCOPY source variable '{srcName}' not found.");
            }
        }

        if (!dstIsLocal)
        {
            string dLookup = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(vars, frame, dstName, null);
            if (!vars.TryResolveSlot(dLookup, out dstSlot))
            {
                throw new KeyNotFoundException($"ARRAYCOPY destination variable '{dstName}' not found.");
            }
        }

        VariableValueKind srcKind = srcIsLocal ? srcLoc!.ValueKind : vars.GetSlotOrThrow(srcSlot).ValueKind;
        VariableValueKind dstKind = dstIsLocal ? dstLoc!.ValueKind : vars.GetSlotOrThrow(dstSlot).ValueKind;
        if (srcKind != dstKind)
        {
            throw new InvalidOperationException($"ARRAYCOPY type mismatch between '{srcName}' and '{dstName}'.");
        }

        if (srcKind != VariableValueKind.Str)
        {
            ReadOnlySpan<long> srcSpan = srcIsLocal ? srcLoc!.GetIntSpan() : vars.GetIntSpan(srcSlot);
            Span<long> dstSpan = dstIsLocal ? dstLoc!.GetIntSpan() : vars.GetIntSpan(dstSlot);
            SpanBuiltins.ArrayCopy(srcSpan, dstSpan);
        }
        else
        {
            ReadOnlySpan<string> srcSpan = srcIsLocal ? srcLoc!.GetStrSpan() : vars.GetStrSpan(srcSlot);
            Span<string> dstSpan = dstIsLocal ? dstLoc!.GetStrSpan() : vars.GetStrSpan(dstSlot);
            SpanBuiltins.ArrayCopy(srcSpan, dstSpan);
        }
    }

    private static long EvalCsvCharaInt(CharacterStore chars, BuiltinMethodKind kind, long charaNo, int index, bool sp)
    {
        CharacterTemplate? tmpl = chars.TryGetTemplate(charaNo, sp);
        if (tmpl is null)
        {
            return 0L;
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

        return dict.TryGetValue(index, out long v) ? v : 0L;
    }

    private static string EvalCsvCharaStr(CharacterStore chars, BuiltinMethodKind kind, long charaNo, int indexOrSp, bool sp)
    {
        bool useSp = kind == BuiltinMethodKind.CSVCSTR ? sp : indexOrSp != 0;
        CharacterTemplate? tmpl = chars.TryGetTemplate(charaNo, useSp);
        if (tmpl is null)
        {
            return string.Empty;
        }

        return kind switch
        {
            BuiltinMethodKind.CSVNAME => tmpl.Name,
            BuiltinMethodKind.CSVCALLNAME => tmpl.CallName,
            BuiltinMethodKind.CSVNICKNAME => tmpl.NickName,
            BuiltinMethodKind.CSVMASTERNAME => tmpl.MasterName,
            BuiltinMethodKind.CSVCSTR => tmpl.CStr.TryGetValue(indexOrSp, out string? s) ? s : string.Empty,
            _ => string.Empty,
        };
    }
}
