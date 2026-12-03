using System.Collections.Immutable;
using Hypera.Bytecode;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    // -------------------------------------------------------------------------
    // Variable Load / Store / IncDec Emission
    // -------------------------------------------------------------------------

    public void EmitVariableLoadInt(VariableAccessExpr va, ushort dstIntReg)
    {
        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedLoadInt(va.Variable, dstIntReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    public void EmitVariableStoreInt(VariableAccessExpr va, ushort srcIntReg)
    {
        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedStoreInt(va.Variable, srcIntReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    public void EmitVariableLoadStr(VariableAccessExpr va, ushort dstStrReg)
    {
        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedLoadStr(va.Variable, dstStrReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    public void EmitVariableStoreStr(VariableAccessExpr va, ushort srcStrReg)
    {
        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedStoreStr(va.Variable, srcStrReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    private void EmitIncDecInto(IncDecExpr incDec, ushort dstReg)
    {
        // Evaluate subscripts ONCE so side-effects inside A:(I++)++ only run once!
        var mark = MarkTempRegs();
        VariableAccessExpr va = incDec.Target;
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);

        ushort curReg = AllocateIntReg();
        ushort deltaReg = AllocateIntReg();
        ushort updatedReg = AllocateIntReg();

        EmitResolvedLoadInt(va.Variable, curReg, va.Subscripts.Length, s0, s1, s2);
        if (va.ValueKind == VariableValueKind.Real)
        {
            EmitLoadRealLiteral(deltaReg, incDec.Operator == OperatorKind.Increment ? 1.0 : -1.0);
            _module.Emit(Instruction.Reg3(OpCode.AddReal, updatedReg, curReg, deltaReg));
        }
        else
        {
            EmitLoadIntLiteral(deltaReg, incDec.Operator == OperatorKind.Increment ? 1L : -1L);
            _module.Emit(Instruction.Reg3(OpCode.AddInt, updatedReg, curReg, deltaReg));
        }
        EmitResolvedStoreInt(va.Variable, updatedReg, va.Subscripts.Length, s0, s1, s2);

        ushort resultSrc = incDec.IsPostfix ? curReg : updatedReg;
        if (resultSrc != dstReg)
        {
            _module.Emit(Instruction.Reg2(OpCode.MoveInt, dstReg, resultSrc));
        }

        ReleaseTempRegs(mark);
    }

    public void EmitSubscriptRegs(ImmutableArray<ExprNode> subs, out ushort s0, out ushort s1, out ushort s2)
    {
        s0 = subs.Length >= 1 ? EmitExprToIntReg(subs[0]) : (ushort)0;
        s1 = subs.Length >= 2 ? EmitExprToIntReg(subs[1]) : (ushort)0;
        s2 = subs.Length >= 3 ? EmitExprToIntReg(subs[2]) : (ushort)0;
    }

    public void EmitResolvedLoadInt(ResolvedVariable v, ushort dstReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.LoadRefInt, dstReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.LoadCharaInt2D, dstReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.LoadCharaInt1D, dstReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.LoadCharaInt1D, dstReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.LoadStaticInt, dstReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.LoadStaticInt1D, dstReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.LoadStaticInt2D, dstReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.LoadStaticInt3D, dstReg, s0, s1, s2, slot, aux));
                break;
        }
    }

    public void EmitResolvedStoreInt(ResolvedVariable v, ushort srcReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.StoreRefInt, srcReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.StoreCharaInt2D, srcReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.StoreCharaInt1D, srcReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.StoreCharaInt1D, srcReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.StoreStaticInt, srcReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, srcReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.StoreStaticInt2D, srcReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.StoreStaticInt3D, srcReg, s0, s1, s2, slot, aux));
                break;
        }
    }

    public void EmitResolvedLoadStr(ResolvedVariable v, ushort dstReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.LoadRefStr, dstReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.LoadCharaStr1D, dstReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.LoadCharaStr1D, dstReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.LoadCharaStr1D, dstReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.LoadStaticStr, dstReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.LoadStaticStr1D, dstReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.LoadStaticStr2D, dstReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.LoadStaticStr3D, dstReg, s0, s1, s2, slot, aux));
                break;
        }
    }

    public void EmitResolvedStoreStr(ResolvedVariable v, ushort srcReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.StoreRefStr, srcReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.StoreCharaStr1D, srcReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.StoreCharaStr1D, srcReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.StoreCharaStr1D, srcReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.StoreStaticStr, srcReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.StoreStaticStr1D, srcReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.StoreStaticStr2D, srcReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.StoreStaticStr3D, srcReg, s0, s1, s2, slot, aux));
                break;
        }
    }
}
