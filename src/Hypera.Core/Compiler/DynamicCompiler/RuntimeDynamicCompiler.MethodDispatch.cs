using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    private long EvalBuiltinMethodInt(BuiltinMethodCallExpr bm, EmueraEngine engine, CallFrame? frame)
    {
        switch (bm.Method.Kind)
        {
            case BuiltinMethodKind.GETVAR when bm.Arguments is [ExprNode s]:
                return GetVariableInt(engine, frame, EvalStrNode(s, engine, frame));
            case BuiltinMethodKind.EXISTVAR when bm.Arguments is [ExprNode s]:
                return VariableExists(engine, frame, EvalStrNode(s, engine, frame));
            case BuiltinMethodKind.EXISTVAR when bm.Arguments is [ExprNode s, ExprNode flagExpr]:
                return VariableCellExists(engine, frame, EvalStrNode(s, engine, frame), EvalIntNode(flagExpr, engine, frame));
            case BuiltinMethodKind.SETVAR when bm.Arguments is [ExprNode n, ExprNode val]:
                if (val.ValueKind == VariableValueKind.Str)
                {
                    SetVariableStr(engine, frame, EvalStrNode(n, engine, frame), EvalStrNode(val, engine, frame));
                }
                else if (val.ValueKind == VariableValueKind.Real)
                {
                    SetVariableReal(engine, frame, EvalStrNode(n, engine, frame), BitConverter.Int64BitsToDouble(EvalIntNode(val, engine, frame)));
                }
                else
                {
                    SetVariableInt(engine, frame, EvalStrNode(n, engine, frame), EvalIntNode(val, engine, frame));
                }

                return 1L;
            case BuiltinMethodKind.TOINT when bm.Arguments is [ExprNode arg] && arg.ValueKind != VariableValueKind.Str:
                return arg.ValueKind == VariableValueKind.Real
                    ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(EvalIntNode(arg, engine, frame)))
                    : EvalIntNode(arg, engine, frame);
            case BuiltinMethodKind.POWER when bm.ValueKind == VariableValueKind.Real && bm.Arguments is [ExprNode bArg, ExprNode eArg]:
                return BitConverter.DoubleToInt64Bits(Math.Pow(
                    BitConverter.Int64BitsToDouble(EvalIntNode(bArg, engine, frame)),
                    BitConverter.Int64BitsToDouble(EvalIntNode(eArg, engine, frame))));
        }

        BuildScratchBuiltinCall(bm, engine, frame, out CallFrame scratchFrame, out Instruction insn);
        return VmBuiltinExecutor.ExecuteBuiltinMethodInt(engine, scratchFrame, insn);
    }

    private string EvalBuiltinMethodStr(BuiltinMethodCallExpr bm, EmueraEngine engine, CallFrame? frame)
    {
        switch (bm.Method.Kind)
        {
            case BuiltinMethodKind.STRFORM when bm.Arguments is [ExprNode s]:
                return EvaluateStrForm(engine, frame, EvalStrNode(s, engine, frame));
            case BuiltinMethodKind.GETVARS when bm.Arguments is [ExprNode s]:
                return GetVariableStr(engine, frame, EvalStrNode(s, engine, frame));
            case BuiltinMethodKind.TOSTR when bm.Arguments.Length >= 1 && bm.Arguments[0] is ExprNode numArg && numArg.ValueKind == VariableValueKind.Real:
            {
                double rv = BitConverter.Int64BitsToDouble(EvalIntNode(numArg, engine, frame));
                string fmt = bm.Arguments.Length >= 2 && bm.Arguments[1] is ExprNode fmtArg
                    ? EvalStrNode(fmtArg, engine, frame)
                    : string.Empty;
                return !string.IsNullOrEmpty(fmt)
                    ? rv.ToString(fmt, CultureInfo.InvariantCulture)
                    : rv.ToString(CultureInfo.InvariantCulture);
            }
        }

        BuildScratchBuiltinCall(bm, engine, frame, out CallFrame scratchFrame, out Instruction insn);
        return VmBuiltinExecutor.ExecuteBuiltinMethodStr(engine, scratchFrame, insn);
    }

    private void BuildScratchBuiltinCall(
        BuiltinMethodCallExpr bm,
        EmueraEngine engine,
        CallFrame? activeFrame,
        out CallFrame scratchFrame,
        out Instruction insn)
    {
        int count = bm.Arguments.Length;
        bool spill = count > BytecodeAbi.MaxInlineBuiltinArgs;
        int intCount = Math.Max(1, (spill ? count * 2 : count) + 1);
        int strCount = Math.Max(1, count + 1);

        scratchFrame = new CallFrame(
            activeFrame?.FunctionId ?? 0,
            activeFrame?.FunctionName ?? "<dynamic>",
            entryPc: 0,
            intRegisterCount: intCount,
            strRegisterCount: strCount)
        {
            LocalSlots = activeFrame?.LocalSlots ?? [],
        };

        MethodOverloadSpec? matchedOv = null;
        foreach (MethodOverloadSpec ov in bm.Method.Overloads)
        {
            if (count >= ov.MinArgs && (ov.IsVariadic || count <= ov.ParameterKinds.Length))
            {
                matchedOv = ov;
                break;
            }
        }

        var tags = count == 0 ? [] : new CallArgTag[count];
        ushort intBase = 1;
        ushort strBase = 1;

        bool useCharaElem = bm.Method.Kind is BuiltinMethodKind.CMATCH
            or BuiltinMethodKind.SUMCARRAY
            or BuiltinMethodKind.MAXCARRAY
            or BuiltinMethodKind.MINCARRAY
            or BuiltinMethodKind.INRANGECARRAY;
        for (int i = 0; i < count; i++)
        {
            ExprNode? arg = bm.Arguments[i];
            if (arg is null)
            {
                tags[i] = CallArgTag.Omitted;
            }
            else if (matchedOv is not null && IsRefParamAt(matchedOv, i) && arg is VariableAccessExpr refVa)
            {
                tags[i] = CallArgTag.ByRef;
                scratchFrame.IntRegisters[intBase + i] = EncodeRuntimeByRef(refVa, engine, activeFrame, useCharaElem);
            }
            else if (arg.ValueKind == VariableValueKind.Str)
            {
                tags[i] = CallArgTag.Str;
                scratchFrame.StrRegisters[strBase + i] = EvalStrNode(arg, engine, activeFrame);
            }
            else
            {
                tags[i] = CallArgTag.Int;
                scratchFrame.IntRegisters[intBase + i] = EvalIntNode(arg, engine, activeFrame);
            }

            if (spill)
            {
                scratchFrame.IntRegisters[intBase + count + i] = (long)tags[i];
            }
        }

        ushort aux = BytecodeAbi.PackBuiltinArgTags(tags);
        OpCode op = bm.Method.ReturnKind == VariableValueKind.Str ? OpCode.BuiltinCallStr : OpCode.BuiltinCallInt;
        BuiltinMethodKind emittedKind = bm.Method.Kind == BuiltinMethodKind.RAND && engine.Module.CompilerOptions.UseNewRandom
            ? BuiltinMethodKind.RandNew
            : bm.Method.Kind;
        insn = Instruction.Reg4(op, 0, intBase, strBase, (ushort)count, (int)emittedKind, aux);
    }

    private long EvalUserMethodInt(UserMethodCallExpr um, EmueraEngine engine, CallFrame? activeFrame)
    {
        if (um.TargetFunctionId < 0)
        {
            throw new KeyNotFoundException($"Target function '@{um.FunctionName}' was not found.");
        }

        CallFrame caller = CreateUserCallHostFrame(um.TargetFunctionId, um.Arguments, expectsStr: false, engine, activeFrame, out Instruction callInsn);
        int depthBefore = engine.InternalCallStack.Count;
        engine.InternalCallStack.Add(caller);
        try
        {
            engine.InvokeStaticCall(caller, callInsn, isTry: false, isJump: false);
            while (engine.InternalCallStack.Count > depthBefore + 1)
            {
                EngineStepStatus st = VmDispatcher.ExecuteStep(engine, 100_000, minCallDepth: depthBefore + 1);
                if (st is EngineStepStatus.Faulted or EngineStepStatus.WaitingInput or EngineStepStatus.Completed)
                {
                    break;
                }
            }

            return caller.IntRegisters[0];
        }
        finally
        {
            while (engine.InternalCallStack.Count > depthBefore)
            {
                engine.InternalCallStack.RemoveAt(engine.InternalCallStack.Count - 1);
            }
        }
    }

    private string EvalUserMethodStr(UserMethodCallExpr um, EmueraEngine engine, CallFrame? activeFrame)
    {
        if (um.TargetFunctionId < 0)
        {
            throw new KeyNotFoundException($"Target function '@{um.FunctionName}' was not found.");
        }

        CallFrame caller = CreateUserCallHostFrame(um.TargetFunctionId, um.Arguments, expectsStr: true, engine, activeFrame, out Instruction callInsn);
        int depthBefore = engine.InternalCallStack.Count;
        engine.InternalCallStack.Add(caller);
        try
        {
            engine.InvokeStaticCall(caller, callInsn, isTry: false, isJump: false);
            while (engine.InternalCallStack.Count > depthBefore + 1)
            {
                EngineStepStatus st = VmDispatcher.ExecuteStep(engine, 100_000, minCallDepth: depthBefore + 1);
                if (st is EngineStepStatus.Faulted or EngineStepStatus.WaitingInput or EngineStepStatus.Completed)
                {
                    break;
                }
            }

            return caller.StrRegisters[0];
        }
        finally
        {
            while (engine.InternalCallStack.Count > depthBefore)
            {
                engine.InternalCallStack.RemoveAt(engine.InternalCallStack.Count - 1);
            }
        }
    }

    private CallFrame CreateUserCallHostFrame(
        int targetFnId,
        ImmutableArray<ExprNode?> args,
        bool expectsStr,
        EmueraEngine engine,
        CallFrame? activeFrame,
        out Instruction callInsn)
    {
        int count = args.Length;
        bool spill = count > BytecodeAbi.MaxInlineUserCallArgs;
        int intCount = Math.Max(1, (spill ? count * 2 : count) + 1);
        int strCount = Math.Max(1, count + 1);

        var caller = new CallFrame(
            activeFrame?.FunctionId ?? 0,
            activeFrame?.FunctionName ?? "<dynamic>",
            entryPc: _module.Instructions.Length,
            intRegisterCount: intCount,
            strRegisterCount: strCount)
        {
            LocalSlots = activeFrame?.LocalSlots ?? [],
        };

        FunctionDescriptor targetDesc = _module.Functions[targetFnId];
        var tags = count == 0 ? [] : new CallArgTag[count];
        ushort intBase = 1;
        ushort strBase = 1;

        for (int i = 0; i < count; i++)
        {
            ExprNode? arg = args[i];
            if (arg is null)
            {
                tags[i] = CallArgTag.Omitted;
            }
            else if (i < targetDesc.Parameters.Length && targetDesc.Parameters[i].IsByRef && arg is VariableAccessExpr refVa)
            {
                tags[i] = CallArgTag.ByRef;
                caller.IntRegisters[intBase + i] = EncodeRuntimeByRef(refVa, engine, activeFrame, useCharaElementSubscript: false);
            }
            else if (arg.ValueKind == VariableValueKind.Str)
            {
                tags[i] = CallArgTag.Str;
                caller.StrRegisters[strBase + i] = EvalStrNode(arg, engine, activeFrame);
            }
            else
            {
                tags[i] = CallArgTag.Int;
                caller.IntRegisters[intBase + i] = EvalIntNode(arg, engine, activeFrame);
            }

            if (spill)
            {
                caller.IntRegisters[intBase + count + i] = (long)tags[i];
            }
        }

        ushort aux = BytecodeAbi.PackUserCallAux(tags, expectsStr, isMethodCall: true);
        callInsn = Instruction.Reg4(OpCode.Call, 0, intBase, strBase, (ushort)count, targetFnId, aux);
        return caller;
    }

    private long EncodeRuntimeByRef(VariableAccessExpr va, EmueraEngine engine, CallFrame? activeFrame, bool useCharaElementSubscript)
    {
        ExprNode? subExpr = null;
        if (!va.IsBareArrayReference && va.Subscripts.Length > 0)
        {
            if (useCharaElementSubscript && va.Variable.IsCharaData)
            {
                subExpr = va.Variable.ArrayRank >= 1 && va.Subscripts.Length >= 2 ? va.Subscripts[1] : null;
            }
            else
            {
                subExpr = va.Subscripts[0];
            }
        }

        int fixedIdx0 = subExpr switch
        {
            null => -1,
            IntLiteralExpr c0 => (int)c0.Value,
            _ => checked((int)EvalIntNode(subExpr, engine, activeFrame)),
        };

        if (activeFrame is not null && activeFrame.TryGetLocal(va.Variable.Name, _options.IgnoreCase, out FrameLocalStorage? loc) && loc is not null)
        {
            VariableSlotOrigin origin = loc.Scope == VariableScopeKind.Reference ? VariableSlotOrigin.RefPassthrough : VariableSlotOrigin.FrameLocal;
            return BytecodeAbi.PackByRefTarget(loc.LocalSlotIndex, origin, fixedIdx0);
        }

        return BytecodeAbi.PackByRefTarget(va.Variable.SlotId, VariableSlotOrigin.ModuleStatic, fixedIdx0);
    }

    private static bool IsRefParamAt(MethodOverloadSpec ov, int idx)
    {
        MethodParamKind pk = idx < ov.ParameterKinds.Length
            ? ov.ParameterKinds[idx]
            : ov.VariadicPairsKeyAndValue && ov.ParameterKinds.Length >= 2
                ? ov.ParameterKinds[ov.ParameterKinds.Length - 2 + ((idx - (ov.ParameterKinds.Length - 2)) % 2)]
                : ov.ParameterKinds[^1];

        return pk is MethodParamKind.CharaVar
            or MethodParamKind.RefInt1D or MethodParamKind.RefInt2D or MethodParamKind.RefInt3D or MethodParamKind.RefIntAny
            or MethodParamKind.RefStr or MethodParamKind.RefStr1D
            or MethodParamKind.RefAny1D or MethodParamKind.RefAnyArray
            or MethodParamKind.RefIntScalar;
    }
}
