using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    private enum ParamBindKind : byte
    {
        ByRef = 0,
        FrameLocalInt = 1,
        FrameLocalIntSub = 2,
        FrameLocalStr = 3,
        FrameLocalStrSub = 4,
        GlobalInt0D = 5,
        GlobalInt1D = 6,
        GlobalInt2D = 7,
        GlobalInt3D = 8,
        GlobalStr0D = 9,
        GlobalStr1D = 10,
        GlobalStr2D = 11,
        GlobalStr3D = 12,
    }

    private readonly record struct CompiledParamBinding(
        ParamBindKind Kind,
        int TargetIndex,
        long Sub0,
        long Sub1,
        long Sub2,
        byte SubRank,
        bool HasDefaultValue,
        long DefaultIntValue,
        string DefaultStrValue);

    private sealed class FunctionRuntimePlan
    {
        private const int MaxOverflowPool = 3;

        public required FunctionDescriptor Descriptor { get; init; }
        public required int IntRegCount { get; init; }
        public required int StrRegCount { get; init; }
        public required int FrameLocalCount { get; init; }
        public required VariableSlotDescriptor[] DynamicLocals { get; init; }
        public required VariableSlotDescriptor[] RefLocals { get; init; }
        public required CompiledParamBinding[] ParamBindings { get; init; }
        public int ArgSlotId;
        public int ArgsSlotId;
        public int ArgfSlotId;
        public long ResolvedDynamicSlotVersion;

        // Fast 1-slot inline pool + small overflow array for recursion (up to 4 pooled frames per function).
        private CallFrame? _pooled0;
        private CallFrame?[]? _overflow;
        private int _overflowCount;

        public CallFrame? TryPopPooled()
        {
            CallFrame? f = _pooled0;
            if (f is not null)
            {
                _pooled0 = null;
                return f;
            }

            if (_overflowCount > 0)
            {
                int idx = --_overflowCount;
                f = _overflow![idx];
                _overflow[idx] = null;
                return f;
            }

            return null;
        }

        public void ReturnPooled(CallFrame frame)
        {
            if (_pooled0 is null)
            {
                _pooled0 = frame;
                return;
            }

            _overflow ??= new CallFrame?[MaxOverflowPool];
            if (_overflowCount < MaxOverflowPool)
            {
                _overflow[_overflowCount++] = frame;
            }
        }
    }

    private FunctionRuntimePlan GetOrCreateFunctionPlan(FunctionDescriptor desc)
    {
        int fnId = desc.FunctionId;
        if ((uint)fnId < (uint)_functionPlans.Length)
        {
            FunctionRuntimePlan? existing = _functionPlans[fnId];
            if (existing is not null)
            {
                if (FastVariables is not null && existing.ResolvedDynamicSlotVersion != FastVariables.DynamicSlotVersion)
                {
                    RefreshPlanArgSlots(existing);
                }

                return existing;
            }
        }

        int frameLocalCount = 0;
        int dynCount = 0;
        int refCount = 0;
        for (int i = 0; i < desc.LocalVariables.Length; i++)
        {
            VariableScopeKind scope = desc.LocalVariables[i].Scope;
            if (scope == VariableScopeKind.FunctionDynamic)
            {
                frameLocalCount = Math.Max(frameLocalCount, desc.LocalVariables[i].SlotId + 1);
                dynCount++;
            }
            else if (scope == VariableScopeKind.Reference)
            {
                frameLocalCount = Math.Max(frameLocalCount, desc.LocalVariables[i].SlotId + 1);
                refCount++;
            }
        }

        VariableSlotDescriptor[] dynLocals = dynCount > 0 ? new VariableSlotDescriptor[dynCount] : [];
        VariableSlotDescriptor[] refLocals = refCount > 0 ? new VariableSlotDescriptor[refCount] : [];
        int dIdx = 0;
        int rIdx = 0;
        for (int i = 0; i < desc.LocalVariables.Length; i++)
        {
            VariableSlotDescriptor lv = desc.LocalVariables[i];
            if (lv.Scope == VariableScopeKind.FunctionDynamic)
            {
                dynLocals[dIdx++] = lv;
            }
            else if (lv.Scope == VariableScopeKind.Reference)
            {
                refLocals[rIdx++] = lv;
            }
        }

        StringComparison varCmp = Module.CompilerOptions.IgnoreCase
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        CompiledParamBinding[] paramBindings = desc.Parameters.Length > 0
            ? new CompiledParamBinding[desc.Parameters.Length]
            : [];
        for (int i = 0; i < desc.Parameters.Length; i++)
        {
            FunctionParameterDescriptor p = desc.Parameters[i];
            if (p.IsByRef)
            {
                paramBindings[i] = new CompiledParamBinding(ParamBindKind.ByRef, p.RegisterOrSlotIndex, 0L, 0L, 0L, 0, false, 0L, string.Empty);
                continue;
            }

            int colon = p.Name.IndexOf(':');
            string baseName = colon > 0 ? p.Name[..colon] : p.Name;
            byte subRank = 0;
            long sub0 = 0L;
            long sub1 = 0L;
            long sub2 = 0L;
            if (colon > 0)
            {
                ParseParamSubscripts(p.Name.AsSpan(colon + 1), out subRank, out sub0, out sub1, out sub2);
            }

            bool isFrameLocal = false;
            bool isFrameLocalRank1 = false;
            for (int k = 0; k < dynLocals.Length; k++)
            {
                if (dynLocals[k].SlotId == p.RegisterOrSlotIndex &&
                    dynLocals[k].ValueKind == p.ValueKind &&
                    string.Equals(dynLocals[k].Name, baseName, varCmp))
                {
                    isFrameLocal = true;
                    isFrameLocalRank1 = dynLocals[k].Dimensions.Length <= 1;
                    break;
                }
            }

            bool isNumeric = p.ValueKind != VariableValueKind.Str;
            bool useZeroFlatFastPath = subRank == 0 || (subRank == 1 && sub0 == 0L && isFrameLocalRank1);
            ParamBindKind kind = (isNumeric, isFrameLocal, subRank) switch
            {
                (true, true, _) when useZeroFlatFastPath => ParamBindKind.FrameLocalInt,
                (true, true, _) => ParamBindKind.FrameLocalIntSub,
                (false, true, _) when useZeroFlatFastPath => ParamBindKind.FrameLocalStr,
                (false, true, _) => ParamBindKind.FrameLocalStrSub,
                (true, false, 0) => ParamBindKind.GlobalInt0D,
                (true, false, 1) => ParamBindKind.GlobalInt1D,
                (true, false, 2) => ParamBindKind.GlobalInt2D,
                (true, false, _) => ParamBindKind.GlobalInt3D,
                (false, false, 0) => ParamBindKind.GlobalStr0D,
                (false, false, 1) => ParamBindKind.GlobalStr1D,
                (false, false, 2) => ParamBindKind.GlobalStr2D,
                (false, false, _) => ParamBindKind.GlobalStr3D,
            };

            paramBindings[i] = new CompiledParamBinding(
                kind,
                p.RegisterOrSlotIndex,
                sub0,
                sub1,
                sub2,
                subRank,
                p.HasDefaultValue,
                p.DefaultIntValue,
                p.DefaultStrValue ?? string.Empty);
        }

        var plan = new FunctionRuntimePlan
        {
            Descriptor = desc,
            IntRegCount = Math.Max((int)desc.IntRegisterCount, 1),
            StrRegCount = Math.Max((int)desc.StrRegisterCount, 1),
            FrameLocalCount = frameLocalCount,
            DynamicLocals = dynLocals,
            RefLocals = refLocals,
            ParamBindings = paramBindings,
            ArgSlotId = -1,
            ArgsSlotId = -1,
            ArgfSlotId = -1,
            ResolvedDynamicSlotVersion = -1,
        };

        RefreshPlanArgSlots(plan);

        if ((uint)fnId < (uint)_functionPlans.Length)
        {
            _functionPlans[fnId] = plan;
        }

        return plan;
    }

    private void RefreshPlanArgSlots(FunctionRuntimePlan plan)
    {
        if (FastVariables is null)
        {
            plan.ArgSlotId = -1;
            plan.ArgsSlotId = -1;
            plan.ArgfSlotId = -1;
            plan.ResolvedDynamicSlotVersion = 0;
            return;
        }

        string name = plan.Descriptor.Name;
        plan.ArgSlotId = FastVariables.TryResolveExistingSlot($"ARG@{name}", out int argId) ? argId : -1;
        plan.ArgsSlotId = FastVariables.TryResolveExistingSlot($"ARGS@{name}", out int argsId) ? argsId : -1;
        plan.ArgfSlotId = Module.CompilerOptions.SkiaRealNumericProfile
            && FastVariables.TryResolveExistingSlot($"ARGF@{name}", out int argfId)
            ? argfId
            : -1;
        plan.ResolvedDynamicSlotVersion = FastVariables.DynamicSlotVersion;
    }

    private static CallFrame AcquireActivationFrame(
        FunctionRuntimePlan plan,
        ushort callerReturnReg,
        bool expectsStrReturn,
        bool discardReturnReg)
    {
        FunctionDescriptor desc = plan.Descriptor;
        CallFrame? pooled = plan.TryPopPooled();
        if (pooled is not null)
        {
            pooled.ResetForReuse(desc.EntryPc, callerReturnReg, expectsStrReturn, discardReturnReg);
            return pooled;
        }

        FrameLocalStorage[] localSlots = plan.FrameLocalCount > 0 ? new FrameLocalStorage[plan.FrameLocalCount] : [];
        for (int i = 0; i < plan.DynamicLocals.Length; i++)
        {
            VariableSlotDescriptor lv = plan.DynamicLocals[i];
            localSlots[lv.SlotId] = FrameLocalStorage.CreateDynamic(lv.SlotId, lv);
        }

        for (int i = 0; i < plan.RefLocals.Length; i++)
        {
            VariableSlotDescriptor lv = plan.RefLocals[i];
            localSlots[lv.SlotId] = FrameLocalStorage.CreateUnboundRef(lv.SlotId, lv.Name, lv.ValueKind, Math.Max(1, lv.Dimensions.Length));
        }

        return new CallFrame(
            desc.FunctionId,
            desc.Name,
            desc.EntryPc,
            plan.IntRegCount,
            plan.StrRegCount,
            callerReturnReg,
            expectsStrReturn)
        {
            IsMethodFunction = desc.IsMethodFunction,
            DiscardCallerRegisterWrite = discardReturnReg,
            LocalSlots = localSlots,
        };
    }

    private void ReturnFrameToPool(CallFrame frame)
    {
        int fnId = frame.FunctionId;
        if ((uint)fnId < (uint)_functionPlans.Length && _functionPlans[fnId] is { } plan)
        {
            plan.ReturnPooled(frame);
        }
    }

    private void BindCallArguments(CallFrame caller, CallFrame callee, FunctionRuntimePlan plan, Instruction insn)
    {
        FunctionDescriptor target = plan.Descriptor;
        // Clear ARG@FUNC / ARGS@FUNC before binding arguments (O(1) pre-resolved slot IDs, zero string allocations!)
        ResetFunctionArgStatics(plan);

        int passedCount = insn.D;
        ushort intBase = insn.B;
        ushort strBase = insn.C;
        ushort aux = insn.Aux;

        CallArgTag GetArgTag(int idx)
        {
            if ((uint)idx >= (uint)passedCount)
            {
                return CallArgTag.Omitted;
            }

            if (passedCount <= BytecodeAbi.MaxInlineUserCallArgs)
            {
                return BytecodeAbi.UnpackUserCallArgTag(aux, idx);
            }

            int tagReg = intBase + passedCount + idx;
            return tagReg < caller.IntRegisters.Length ? (CallArgTag)caller.IntRegisters[tagReg] : CallArgTag.Omitted;
        }

        // Bind declared formal parameters via pre-compiled binding descriptors
        CompiledParamBinding[] bindings = plan.ParamBindings;
        for (int i = 0; i < bindings.Length; i++)
        {
            CompiledParamBinding b = bindings[i];
            CallArgTag tag = GetArgTag(i);

            switch (b.Kind)
            {
                case ParamBindKind.ByRef:
                {
                    if (tag != CallArgTag.ByRef)
                    {
                        throw new InvalidOperationException($"Missing by-reference argument #{i + 1} for '@{target.Name}'.");
                    }

                    var (slotId, origin, fixedIdx0) = BytecodeAbi.UnpackByRefTarget(caller.IntRegisters[intBase + i]);
                    FrameLocalStorage dstRef = callee.LocalSlots[b.TargetIndex];
                    if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
                    {
                        dstRef.CopyBindingFrom(caller.LocalSlots[slotId]);
                    }
                    else
                    {
                        VmDispatcher.BindRefToGlobalOrCharaSlot(this, dstRef, slotId, fixedIdx0);
                    }

                    break;
                }

                case ParamBindKind.FrameLocalInt:
                {
                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    callee.LocalSlots[b.TargetIndex].IntArray![0] = val;
                    break;
                }

                case ParamBindKind.FrameLocalIntSub:
                {
                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FrameLocalStorage loc = callee.LocalSlots[b.TargetIndex];
                    loc.IntArray![ComputeFrameLocalParamFlatIndex(loc, b)] = val;
                    break;
                }

                case ParamBindKind.GlobalInt0D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt0D(b.TargetIndex, val);
                    break;
                }

                case ParamBindKind.GlobalInt1D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt1D(b.TargetIndex, b.Sub0, val);
                    break;
                }

                case ParamBindKind.GlobalInt2D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt2D(b.TargetIndex, b.Sub0, b.Sub1, val);
                    break;
                }

                case ParamBindKind.GlobalInt3D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    long val = tag == CallArgTag.Int
                        ? caller.IntRegisters[intBase + i]
                        : b.HasDefaultValue ? b.DefaultIntValue : 0L;
                    FastVariables?.SetInt3D(b.TargetIndex, b.Sub0, b.Sub1, b.Sub2, val);
                    break;
                }

                case ParamBindKind.FrameLocalStr:
                {
                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    callee.LocalSlots[b.TargetIndex].StrArray![0] = val;
                    break;
                }

                case ParamBindKind.FrameLocalStrSub:
                {
                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FrameLocalStorage loc = callee.LocalSlots[b.TargetIndex];
                    loc.StrArray![ComputeFrameLocalParamFlatIndex(loc, b)] = val;
                    break;
                }

                case ParamBindKind.GlobalStr0D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr0D(b.TargetIndex, val);
                    break;
                }

                case ParamBindKind.GlobalStr1D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr1D(b.TargetIndex, b.Sub0, val);
                    break;
                }

                case ParamBindKind.GlobalStr2D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr2D(b.TargetIndex, b.Sub0, b.Sub1, val);
                    break;
                }

                case ParamBindKind.GlobalStr3D:
                {
                    if (tag == CallArgTag.Omitted && !b.HasDefaultValue)
                    {
                        break;
                    }

                    string val = tag switch
                    {
                        CallArgTag.Str => caller.StrRegisters[strBase + i] ?? string.Empty,
                        CallArgTag.Int when Module.CompilerOptions.CompatiFuncArgAutoConvert =>
                            caller.IntRegisters[intBase + i].ToString(CultureInfo.InvariantCulture),
                        _ => b.HasDefaultValue ? b.DefaultStrValue : string.Empty,
                    };
                    FastVariables?.SetStr3D(b.TargetIndex, b.Sub0, b.Sub1, b.Sub2, val);
                    break;
                }
            }
        }

        // Also mirror positional non-declared arguments into ARG@FUNC / ARGS@FUNC without forcing dense allocation
        if (bindings.Length == 0 && passedCount > 0 && FastVariables is not null)
        {
            for (int i = 0; i < passedCount; i++)
            {
                CallArgTag tag = GetArgTag(i);
                if (tag == CallArgTag.Int)
                {
                    int argSlot = plan.ArgSlotId;
                    if (argSlot < 0 && FastVariables.TryResolveSlot($"ARG@{target.Name}", out int resolvedArg))
                    {
                        argSlot = resolvedArg;
                        plan.ArgSlotId = resolvedArg;
                        plan.ResolvedDynamicSlotVersion = FastVariables.DynamicSlotVersion;
                    }

                    if (argSlot >= 0 && (uint)i < (uint)FastVariables.GetSlotDimension0(argSlot))
                    {
                        FastVariables.SetInt1D(argSlot, i, caller.IntRegisters[intBase + i]);
                    }
                }
                else if (tag == CallArgTag.Str)
                {
                    int argsSlot = plan.ArgsSlotId;
                    if (argsSlot < 0 && FastVariables.TryResolveSlot($"ARGS@{target.Name}", out int resolvedArgs))
                    {
                        argsSlot = resolvedArgs;
                        plan.ArgsSlotId = resolvedArgs;
                        plan.ResolvedDynamicSlotVersion = FastVariables.DynamicSlotVersion;
                    }

                    if (argsSlot >= 0 && (uint)i < (uint)FastVariables.GetSlotDimension0(argsSlot))
                    {
                        FastVariables.SetStr1D(argsSlot, i, caller.StrRegisters[strBase + i] ?? string.Empty);
                    }
                }
            }
        }
    }

    private static void ParseParamSubscripts(ReadOnlySpan<char> subTail, out byte subRank, out long sub0, out long sub1, out long sub2)
    {
        sub0 = 0L;
        sub1 = 0L;
        sub2 = 0L;

        int c1 = subTail.IndexOf(':');
        if (c1 < 0)
        {
            subRank = 1;
            sub0 = long.Parse(subTail, CultureInfo.InvariantCulture);
            return;
        }

        sub0 = long.Parse(subTail[..c1], CultureInfo.InvariantCulture);
        ReadOnlySpan<char> rest1 = subTail[(c1 + 1)..];
        int c2 = rest1.IndexOf(':');
        if (c2 < 0)
        {
            subRank = 2;
            sub1 = long.Parse(rest1, CultureInfo.InvariantCulture);
            return;
        }

        subRank = 3;
        sub1 = long.Parse(rest1[..c2], CultureInfo.InvariantCulture);
        sub2 = long.Parse(rest1[(c2 + 1)..], CultureInfo.InvariantCulture);
    }

    private static int ComputeFrameLocalParamFlatIndex(FrameLocalStorage loc, CompiledParamBinding b) =>
        b.SubRank switch
        {
            1 => loc.ComputeFlatIndex1D(b.Sub0),
            2 => loc.ComputeFlatIndex2D(b.Sub0, b.Sub1),
            3 => loc.ComputeFlatIndex3D(b.Sub0, b.Sub1, b.Sub2),
            _ => loc.ComputeFlatIndex0D(),
        };

    private void ResetFunctionArgStatics(FunctionRuntimePlan plan)
    {
        if (FastVariables is null)
        {
            return;
        }

        if (plan.ArgSlotId >= 0)
        {
            FastVariables.ClearSlot(plan.ArgSlotId);
        }

        if (plan.ArgsSlotId >= 0)
        {
            FastVariables.ClearSlot(plan.ArgsSlotId);
        }

        if (plan.ArgfSlotId >= 0)
        {
            FastVariables.ClearSlot(plan.ArgfSlotId);
        }
    }

    private bool HasRegisteredName(string varName) =>
        FastVariables is not null && FastVariables.TryResolveExistingSlot(varName, out _);
}
