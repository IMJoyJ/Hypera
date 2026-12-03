using System.Collections.Immutable;
using Hypera.Bytecode;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    // -------------------------------------------------------------------------
    // Built-in Method, User Call, & Dynamic Eval Emission
    // -------------------------------------------------------------------------

    public void EmitBuiltinMethodCall(BuiltinMethodCallExpr bm, ushort dstReg)
    {
        // Route explicit dynamic evaluation built-ins directly to Dynamic* opcodes!
        switch (bm.Method.Kind)
        {
            case BuiltinMethodKind.STRFORM when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicEvalStrForm, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.GETVAR when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicGetVarInt, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.GETVARS when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicGetVarStr, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.EXISTVAR when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicExistVar, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.EXISTVAR when bm.Arguments is [ExprNode strArg, ExprNode flagArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    ushort flagReg = EmitExprToIntReg(flagArg);
                    _module.Emit(Instruction.Reg3(OpCode.DynamicExistVarCell, dstReg, src, flagReg));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.SETVAR when bm.Arguments is [ExprNode nameArg, ExprNode valArg]:
                {
                    var m = MarkTempRegs();
                    ushort nameReg = EmitExprToStrReg(nameArg);
                    if (valArg.ValueKind == VariableValueKind.Str)
                    {
                        ushort valReg = EmitExprToStrReg(valArg);
                        _module.Emit(Instruction.Reg2(OpCode.DynamicSetVarStr, nameReg, valReg));
                    }
                    else
                    {
                        ushort valReg = EmitExprToIntReg(valArg);
                        ushort realFlag = valArg.ValueKind == VariableValueKind.Real ? (ushort)1 : (ushort)0;
                        _module.Emit(Instruction.Reg2(OpCode.DynamicSetVarInt, nameReg, valReg, aux: realFlag));
                    }

                    EmitLoadIntLiteral(dstReg, 1);
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.TOSTR when bm.Arguments.Length is 1 or 2 && bm.Arguments[0] is ExprNode numArg && (bm.Arguments.Length == 1 || bm.Arguments[1] is null):
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToIntReg(numArg);
                    OpCode op = numArg.ValueKind == VariableValueKind.Real ? OpCode.RealToStr : OpCode.ToStr;
                    _module.Emit(Instruction.Reg2(op, dstReg, src, aux: 0));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.TOSTR when bm.Arguments is [ExprNode numArg, ExprNode fmtArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToIntReg(numArg);
                    ushort fmt = EmitExprToStrReg(fmtArg);
                    OpCode op = numArg.ValueKind == VariableValueKind.Real ? OpCode.RealToStr : OpCode.ToStr;
                    _module.Emit(Instruction.Reg3(op, dstReg, src, fmt, aux: 1));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.TOINT when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    if (strArg.ValueKind == VariableValueKind.Real)
                    {
                        EmitIntExprInto(strArg, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.RealToInt, dstReg, dstReg));
                    }
                    else if (strArg.ValueKind == VariableValueKind.Int)
                    {
                        EmitIntExprInto(strArg, dstReg);
                    }
                    else
                    {
                        ushort src = EmitExprToStrReg(strArg);
                        _module.Emit(Instruction.Reg2(OpCode.ToInt, dstReg, src));
                    }

                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.POWER when bm.Arguments is [ExprNode bArg, ExprNode eArg]:
                {
                    var m = MarkTempRegs();
                    ushort bReg = EmitExprToIntReg(bArg);
                    ushort eReg = EmitExprToIntReg(eArg);
                    OpCode op = bm.ValueKind == VariableValueKind.Real ? OpCode.PowerReal : OpCode.PowerInt;
                    _module.Emit(Instruction.Reg3(op, dstReg, bReg, eReg));
                    ReleaseTempRegs(m);
                    return;
                }
        }

        // Determine matching overload so ByRef arguments are tagged as CallArgTag.ByRef
        MethodOverloadSpec? matchedOv = null;
        foreach (MethodOverloadSpec ov in bm.Method.Overloads)
        {
            if (bm.Arguments.Length >= ov.MinArgs && (ov.IsVariadic || bm.Arguments.Length <= ov.ParameterKinds.Length))
            {
                matchedOv = ov;
                break;
            }
        }

        var mark = MarkTempRegs();
        bool useCharaElem = bm.Method.Kind is BuiltinMethodKind.CMATCH
            or BuiltinMethodKind.SUMCARRAY
            or BuiltinMethodKind.MAXCARRAY
            or BuiltinMethodKind.MINCARRAY
            or BuiltinMethodKind.INRANGECARRAY;
        PrepareCallArgumentWindow(
            bm.Arguments,
            argIdx => matchedOv is not null && IsRefParamAt(matchedOv, argIdx),
            BytecodeAbi.MaxInlineBuiltinArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags,
            byRefUsesCharaElementSubscript: useCharaElem);

        ushort aux = BytecodeAbi.PackBuiltinArgTags(tags);
        OpCode callOp = bm.Method.ReturnKind == VariableValueKind.Str ? OpCode.BuiltinCallStr : OpCode.BuiltinCallInt;
        BuiltinMethodKind emittedKind = bm.Method.Kind == BuiltinMethodKind.RAND && _module.Symbols.Options.UseNewRandom
            ? BuiltinMethodKind.RandNew
            : bm.Method.Kind;
        _module.Emit(Instruction.Reg4(callOp, dstReg, intBase, strBase, (ushort)bm.Arguments.Length, (int)emittedKind, aux));
        ReleaseTempRegs(mark);
    }

    public void EmitBuiltinInstruction(
        BuiltinInstructionKind kind,
        IReadOnlyList<ExprNode?> args,
        Func<int, bool>? isByRefAt = null)
    {
        var mark = MarkTempRegs();
        PrepareCallArgumentWindow(
            args,
            isByRefAt ?? (static _ => false),
            BytecodeAbi.MaxInlineBuiltinArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags,
            byRefUsesCharaElementSubscript: kind == BuiltinInstructionKind.CVARSET);

        ushort aux = BytecodeAbi.PackBuiltinArgTags(tags);
        _module.Emit(Instruction.Reg4(OpCode.BuiltinInstruction, 0, intBase, strBase, (ushort)args.Count, (int)kind, aux));
        ReleaseTempRegs(mark);
    }

    public void EmitUserCall(
        int targetFunctionId,
        ImmutableArray<ExprNode?> args,
        ushort dstReturnReg,
        bool expectsStr,
        bool isMethodCall,
        bool isTry,
        bool isJump)
    {
        UserFunctionSymbol? targetSym = targetFunctionId >= 0 && targetFunctionId < _module.Symbols.AllFunctions.Count
            ? _module.Symbols.AllFunctions[targetFunctionId]
            : null;

        var mark = MarkTempRegs();
        PrepareCallArgumentWindow(
            args,
            argIdx => targetSym is not null && argIdx < targetSym.Parameters.Count && targetSym.Parameters[argIdx].TargetVariable.Variable.IsByRef,
            BytecodeAbi.MaxInlineUserCallArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags);

        ushort aux = BytecodeAbi.PackUserCallAux(tags, expectsStr, isMethodCall);
        OpCode op = isJump
            ? (isTry ? OpCode.TryJumpFunc : OpCode.JumpFunc)
            : (isTry ? OpCode.TryCall : OpCode.Call);

        _module.Emit(Instruction.Reg4(op, dstReturnReg, intBase, strBase, (ushort)args.Length, targetFunctionId, aux));
        ReleaseTempRegs(mark);
    }

    public void EmitDynamicUserCall(
        ExprNode funcNameExpr,
        ImmutableArray<ExprNode?> args,
        ushort dstReturnReg,
        bool expectsStr,
        bool isMethodCall,
        bool isTry,
        bool isJump)
    {
        var mark = MarkTempRegs();
        ushort nameStrReg = EmitExprToStrReg(funcNameExpr);
        PrepareCallArgumentWindow(
            args,
            static _ => false,
            BytecodeAbi.MaxInlineUserCallArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags);

        ushort aux = BytecodeAbi.PackUserCallAux(tags, expectsStr, isMethodCall);
        int imm = nameStrReg | (isTry ? (1 << 16) : 0);
        OpCode op = isJump ? OpCode.JumpFuncDynamic : OpCode.CallDynamic;
        _module.Emit(Instruction.Reg4(op, dstReturnReg, intBase, strBase, (ushort)args.Length, imm, aux));
        ReleaseTempRegs(mark);
    }

    public void PrepareCallArgumentWindow(
        IReadOnlyList<ExprNode?> args,
        Func<int, bool> isByRefAt,
        int maxInlineTags,
        out ushort intBase,
        out ushort strBase,
        out CallArgTag[] tags,
        bool byRefUsesCharaElementSubscript = false)
    {
        int count = args.Count;
        tags = count == 0 ? [] : new CallArgTag[count];
        if (count == 0)
        {
            intBase = 0;
            strBase = 0;
            return;
        }

        bool spillTags = count > maxInlineTags;
        int intWindowLen = spillTags ? count * 2 : count;
        intBase = AllocateContiguousIntRegs(intWindowLen);
        strBase = AllocateContiguousStrRegs(count);

        for (int i = 0; i < count; i++)
        {
            ExprNode? arg = args[i];
            if (arg is null)
            {
                tags[i] = CallArgTag.Omitted;
            }
            else if (isByRefAt(i) && arg is VariableAccessExpr refVa)
            {
                tags[i] = CallArgTag.ByRef;
                EmitByRefVariableInto(refVa, (ushort)(intBase + i), byRefUsesCharaElementSubscript);
            }
            else if (arg.ValueKind == VariableValueKind.Str)
            {
                tags[i] = CallArgTag.Str;
                EmitStrExprInto(arg, (ushort)(strBase + i));
            }
            else
            {
                tags[i] = CallArgTag.Int;
                EmitIntExprInto(arg, (ushort)(intBase + i));
            }

            if (spillTags)
            {
                EmitLoadIntLiteral((ushort)(intBase + count + i), (long)tags[i]);
            }
        }
    }

    private static ExprNode? SelectByRefIndexExpr(VariableAccessExpr va, bool useCharaElementSubscript)
    {
        if (va.IsBareArrayReference || va.Subscripts.Length == 0)
        {
            return null;
        }

        if (useCharaElementSubscript && va.Variable.IsCharaData)
        {
            return va.Variable.ArrayRank >= 1 && va.Subscripts.Length >= 2
                ? va.Subscripts[1]
                : null;
        }

        return va.Subscripts[0];
    }

    private void EmitByRefVariableInto(VariableAccessExpr va, ushort dstReg, bool useCharaElementSubscript)
    {
        ResolvedVariable v = va.Variable;
        int slotId;
        VariableSlotOrigin origin;
        if (v.IsByRef && _localSlotMap.TryGetValue(v, out int refIdx))
        {
            slotId = refIdx;
            origin = VariableSlotOrigin.RefPassthrough;
        }
        else if (_localSlotMap.TryGetValue(v, out int localIdx))
        {
            slotId = localIdx;
            origin = VariableSlotOrigin.FrameLocal;
        }
        else
        {
            slotId = v.SlotId;
            origin = VariableSlotOrigin.ModuleStatic;
        }

        ExprNode? subExpr = SelectByRefIndexExpr(va, useCharaElementSubscript);
        if (subExpr is null)
        {
            EmitLoadIntLiteral(dstReg, BytecodeAbi.PackByRefTarget(slotId, origin, -1));
            return;
        }

        if (subExpr is IntLiteralExpr c0)
        {
            EmitLoadIntLiteral(dstReg, BytecodeAbi.PackByRefTarget(slotId, origin, (int)c0.Value));
            return;
        }

        // Dynamic ByRef subscript (e.g. VARSET TEQUIP:LOCAL:0, 0 / VARSET DOWNBASE:キャラ_ID:0, 0 /
        // MATCH(CFLAG:LOCAL:0, 1) / CMATCH(CFLAG:IDX, 1)): pack runtime index into bits 40..63.
        long basePacked = BytecodeAbi.PackByRefTarget(slotId, origin, -1);
        var mark = MarkTempRegs();
        EmitIntExprInto(subExpr, dstReg);
        ushort tmp = AllocateIntReg();
        EmitLoadIntLiteral(tmp, 1L);
        _module.Emit(Instruction.Reg3(OpCode.AddInt, dstReg, dstReg, tmp));
        EmitLoadIntLiteral(tmp, 0xFF_FFFFL);
        _module.Emit(Instruction.Reg3(OpCode.BitAnd, dstReg, dstReg, tmp));
        EmitLoadIntLiteral(tmp, 40L);
        _module.Emit(Instruction.Reg3(OpCode.ShiftLeft, dstReg, dstReg, tmp));
        EmitLoadIntLiteral(tmp, basePacked);
        _module.Emit(Instruction.Reg3(OpCode.BitOr, dstReg, dstReg, tmp));
        ReleaseTempRegs(mark);
    }

    public long EncodeByRefVariable(VariableAccessExpr va)
    {
        ResolvedVariable v = va.Variable;
        int fixedIdx0 = (!va.IsBareArrayReference && va.Subscripts is [IntLiteralExpr c0, ..])
            ? (int)c0.Value
            : -1;

        if (v.IsByRef && _localSlotMap.TryGetValue(v, out int refIdx))
        {
            return BytecodeAbi.PackByRefTarget(refIdx, VariableSlotOrigin.RefPassthrough, fixedIdx0);
        }

        if (_localSlotMap.TryGetValue(v, out int localIdx))
        {
            return BytecodeAbi.PackByRefTarget(localIdx, VariableSlotOrigin.FrameLocal, fixedIdx0);
        }

        return BytecodeAbi.PackByRefTarget(v.SlotId, VariableSlotOrigin.ModuleStatic, fixedIdx0);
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
