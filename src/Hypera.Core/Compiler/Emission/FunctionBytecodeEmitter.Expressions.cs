using Hypera.Bytecode;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    // -------------------------------------------------------------------------
    // Expression Emission
    // -------------------------------------------------------------------------

    public void EmitLoadIntLiteral(ushort dstIntReg, long value)
    {
        _module.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, dstIntReg, value));
    }

    public void EmitLoadRealLiteral(ushort dstIntReg, double value)
    {
        int poolIdx = _module.InternInt(BitConverter.DoubleToInt64Bits(value));
        _module.Emit(Instruction.Reg1(OpCode.LoadIntConst, dstIntReg, poolIdx));
    }

    public void EmitLoadStrLiteral(ushort dstStrReg, string value)
    {
        int strIdx = _module.InternString(value);
        _module.Emit(Instruction.Reg1(OpCode.LoadStrConst, dstStrReg, strIdx));
    }

    public ushort EmitExprToIntReg(ExprNode expr)
    {
        ushort dst = AllocateIntReg();
        EmitIntExprInto(expr, dst);
        return dst;
    }

    public ushort EmitExprToStrReg(ExprNode expr)
    {
        ushort dst = AllocateStrReg();
        EmitStrExprInto(expr, dst);
        return dst;
    }

    public void EmitIntExprInto(ExprNode expr, ushort dstReg)
    {
        switch (expr)
        {
            case IntLiteralExpr lit:
                EmitLoadIntLiteral(dstReg, lit.Value);
                return;

            case RealLiteralExpr realLit:
                EmitLoadRealLiteral(dstReg, realLit.Value);
                return;

            case CastExpr cast:
                EmitIntExprInto(cast.Operand, dstReg);
                _module.Emit(Instruction.Reg2(
                    cast.Kind == CastKind.IntToReal ? OpCode.IntToReal : OpCode.RealToInt,
                    dstReg,
                    dstReg));
                return;

            case UnaryExpr un:
                {
                    EmitIntExprInto(un.Operand, dstReg);
                    OpCode op = un.Operand.ValueKind == VariableValueKind.Real
                        ? un.Operator switch
                        {
                            OperatorKind.Minus => OpCode.NegReal,
                            OperatorKind.LogicalNot => OpCode.LogicalNotReal,
                            _ => OpCode.Nop,
                        }
                        : un.Operator switch
                        {
                            OperatorKind.Minus => OpCode.NegInt,
                            OperatorKind.BitNot => OpCode.BitNot,
                            OperatorKind.LogicalNot => OpCode.LogicalNot,
                            _ => OpCode.Nop,
                        };
                    if (op != OpCode.Nop)
                    {
                        _module.Emit(Instruction.Reg2(op, dstReg, dstReg));
                    }

                    return;
                }

            case IncDecExpr incDec:
                EmitIncDecInto(incDec, dstReg);
                return;

            case BinaryExpr bin:
                EmitIntBinaryInto(bin, dstReg);
                return;

            case TernaryExpr tern:
                {
                    var mark = MarkTempRegs();
                    ushort condReg = EmitExprToIntReg(tern.Condition);
                    int jmpFalse = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
                    ReleaseTempRegs(mark);

                    EmitIntExprInto(tern.TrueExpr, dstReg);
                    int jmpEnd = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

                    _module.PatchImmediate(jmpFalse, _module.CurrentPc);
                    EmitIntExprInto(tern.FalseExpr, dstReg);
                    _module.PatchImmediate(jmpEnd, _module.CurrentPc);
                    return;
                }

            case VariableAccessExpr va:
                EmitVariableLoadInt(va, dstReg);
                return;

            case KeywordSubscriptExpr kw:
                {
                    // Dynamic string keyword subscript resolution via BuiltinCallInt(ResolveKeywordIndex)
                    var mark = MarkTempRegs();
                    ushort strBase = AllocateContiguousStrRegs(3);
                    ushort intBase = AllocateContiguousIntRegs(3);
                    EmitLoadStrLiteral(strBase, kw.VariableName);
                    EmitLoadIntLiteral((ushort)(intBase + 1), kw.DimensionIndex);
                    EmitStrExprInto(kw.KeyStringExpr, (ushort)(strBase + 2));

                    ushort aux = BytecodeAbi.PackBuiltinArgTags([CallArgTag.Str, CallArgTag.Int, CallArgTag.Str]);
                    _module.Emit(Instruction.Reg4(
                        OpCode.BuiltinCallInt,
                        dstReg,
                        intBase,
                        strBase,
                        3,
                        (int)BuiltinMethodKind.ResolveKeywordIndex,
                        aux));
                    ReleaseTempRegs(mark);
                    return;
                }

            case BuiltinMethodCallExpr bm:
                EmitBuiltinMethodCall(bm, dstReg);
                return;

            case UserMethodCallExpr um:
                if (um.TargetFunctionId < 0)
                {
                    EmitDynamicUserCall(
                        new StrLiteralExpr(um.FunctionName, um.Span),
                        um.Arguments,
                        dstReg,
                        expectsStr: false,
                        isMethodCall: true,
                        isTry: false,
                        isJump: false);
                }
                else
                {
                    EmitUserCall(um.TargetFunctionId, um.Arguments, dstReg, expectsStr: false, isMethodCall: true, isTry: false, isJump: false);
                }
                return;

            default:
                EmitLoadIntLiteral(dstReg, 0);
                return;
        }
    }

    public void EmitStrExprInto(ExprNode expr, ushort dstReg)
    {
        switch (expr)
        {
            case StrLiteralExpr lit:
                EmitLoadStrLiteral(dstReg, lit.Value);
                return;

            case StrFormExpr form:
                EmitStrFormInto(form, dstReg);
                return;

            case BinaryExpr { Operator: OperatorKind.Plus } concat:
                {
                    var mark = MarkTempRegs();
                    ushort lhs = EmitExprToStrReg(concat.Left);
                    ushort rhs = EmitExprToStrReg(concat.Right);
                    _module.Emit(Instruction.Reg3(OpCode.ConcatStr, dstReg, lhs, rhs));
                    ReleaseTempRegs(mark);
                    return;
                }

            case BinaryExpr { Operator: OperatorKind.Multiply } repeat:
                {
                    var mark = MarkTempRegs();
                    ushort intBase = AllocateContiguousIntRegs(2);
                    ushort strBase = AllocateContiguousStrRegs(2);
                    EmitStrExprInto(repeat.Left, strBase);
                    EmitIntExprInto(repeat.Right, (ushort)(intBase + 1));
                    ushort aux = BytecodeAbi.PackBuiltinArgTags([CallArgTag.Str, CallArgTag.Int]);
                    _module.Emit(Instruction.Reg4(OpCode.BuiltinCallStr, dstReg, intBase, strBase, 2, (int)BuiltinMethodKind.RepeatString, aux));
                    ReleaseTempRegs(mark);
                    return;
                }

            case TernaryExpr tern:
                {
                    var mark = MarkTempRegs();
                    ushort condReg = EmitExprToIntReg(tern.Condition);
                    int jmpFalse = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
                    ReleaseTempRegs(mark);

                    EmitStrExprInto(tern.TrueExpr, dstReg);
                    int jmpEnd = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

                    _module.PatchImmediate(jmpFalse, _module.CurrentPc);
                    EmitStrExprInto(tern.FalseExpr, dstReg);
                    _module.PatchImmediate(jmpEnd, _module.CurrentPc);
                    return;
                }

            case VariableAccessExpr va:
                EmitVariableLoadStr(va, dstReg);
                return;

            case BuiltinMethodCallExpr bm:
                EmitBuiltinMethodCall(bm, dstReg);
                return;

            case UserMethodCallExpr um:
                if (um.TargetFunctionId < 0)
                {
                    EmitDynamicUserCall(
                        new StrLiteralExpr(um.FunctionName, um.Span),
                        um.Arguments,
                        dstReg,
                        expectsStr: true,
                        isMethodCall: true,
                        isTry: false,
                        isJump: false);
                }
                else
                {
                    EmitUserCall(um.TargetFunctionId, um.Arguments, dstReg, expectsStr: true, isMethodCall: true, isTry: false, isJump: false);
                }
                return;

            default:
                EmitLoadStrLiteral(dstReg, string.Empty);
                return;
        }
    }

    private void EmitIntBinaryInto(BinaryExpr bin, ushort dstReg)
    {
        // Short-circuiting logical operators (&&, !&, ||, !|)
        if (bin.Operator is OperatorKind.LogicalAnd or OperatorKind.LogicalNand)
        {
            EmitIntExprInto(bin.Left, dstReg);
            int jmpShort = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, dstReg, immediate: 0));
            EmitIntExprInto(bin.Right, dstReg);
            // Normalize truthy non-zero to 1 / 0
            var mark = MarkTempRegs();
            ushort zeroReg = AllocateIntReg();
            EmitLoadIntLiteral(zeroReg, 0);
            _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, dstReg, dstReg, zeroReg));
            ReleaseTempRegs(mark);
            int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

            _module.PatchImmediate(jmpShort, _module.CurrentPc);
            EmitLoadIntLiteral(dstReg, 0);
            _module.PatchImmediate(jmpDone, _module.CurrentPc);

            if (bin.Operator == OperatorKind.LogicalNand)
            {
                _module.Emit(Instruction.Reg2(OpCode.LogicalNot, dstReg, dstReg));
            }

            return;
        }

        if (bin.Operator is OperatorKind.LogicalOr or OperatorKind.LogicalNor)
        {
            EmitIntExprInto(bin.Left, dstReg);
            int jmpShort = _module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, dstReg, immediate: 0));
            EmitIntExprInto(bin.Right, dstReg);
            var mark = MarkTempRegs();
            ushort zeroReg = AllocateIntReg();
            EmitLoadIntLiteral(zeroReg, 0);
            _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, dstReg, dstReg, zeroReg));
            ReleaseTempRegs(mark);
            int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

            _module.PatchImmediate(jmpShort, _module.CurrentPc);
            EmitLoadIntLiteral(dstReg, 1);
            _module.PatchImmediate(jmpDone, _module.CurrentPc);

            if (bin.Operator == OperatorKind.LogicalNor)
            {
                _module.Emit(Instruction.Reg2(OpCode.LogicalNot, dstReg, dstReg));
            }

            return;
        }

        // String comparisons (Ordinal!)
        if (bin.Left.ValueKind == VariableValueKind.Str && bin.Right.ValueKind == VariableValueKind.Str)
        {
            var mark = MarkTempRegs();
            ushort ls = EmitExprToStrReg(bin.Left);
            ushort rs = EmitExprToStrReg(bin.Right);
            OpCode strCmp = bin.Operator switch
            {
                OperatorKind.Equal => OpCode.CmpEqStr,
                OperatorKind.NotEqual => OpCode.CmpNeStr,
                OperatorKind.Less => OpCode.CmpLtStr,
                OperatorKind.LessEqual => OpCode.CmpLeStr,
                OperatorKind.Greater => OpCode.CmpGtStr,
                OperatorKind.GreaterEqual => OpCode.CmpGeStr,
                _ => OpCode.CmpEqStr,
            };
            _module.Emit(Instruction.Reg3(strCmp, dstReg, ls, rs));
            ReleaseTempRegs(mark);
            return;
        }

        // Real arithmetic & comparisons (both operands promoted to Real at parse time)
        if (bin.Left.ValueKind == VariableValueKind.Real && bin.Right.ValueKind == VariableValueKind.Real)
        {
            var realMark = MarkTempRegs();
            ushort lr = EmitExprToIntReg(bin.Left);
            ushort rr = EmitExprToIntReg(bin.Right);
            OpCode realOp = bin.Operator switch
            {
                OperatorKind.Plus => OpCode.AddReal,
                OperatorKind.Minus => OpCode.SubReal,
                OperatorKind.Multiply => OpCode.MulReal,
                OperatorKind.Divide => OpCode.DivReal,
                OperatorKind.Modulo => OpCode.ModReal,
                OperatorKind.Equal => OpCode.CmpEqReal,
                OperatorKind.NotEqual => OpCode.CmpNeReal,
                OperatorKind.Less => OpCode.CmpLtReal,
                OperatorKind.LessEqual => OpCode.CmpLeReal,
                OperatorKind.Greater => OpCode.CmpGtReal,
                OperatorKind.GreaterEqual => OpCode.CmpGeReal,
                _ => OpCode.AddReal,
            };
            _module.Emit(Instruction.Reg3(realOp, dstReg, lr, rr));
            ReleaseTempRegs(realMark);
            return;
        }

        var tempMark = MarkTempRegs();
        ushort lhs = EmitExprToIntReg(bin.Left);
        ushort rhs = EmitExprToIntReg(bin.Right);

        if (bin.Operator == OperatorKind.LogicalXor)
        {
            ushort zeroReg = AllocateIntReg();
            EmitLoadIntLiteral(zeroReg, 0);
            _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, lhs, lhs, zeroReg));
            _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, rhs, rhs, zeroReg));
            _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, dstReg, lhs, rhs));
            ReleaseTempRegs(tempMark);
            return;
        }

        OpCode intOp = bin.Operator switch
        {
            OperatorKind.Plus => OpCode.AddInt,
            OperatorKind.Minus => OpCode.SubInt,
            OperatorKind.Multiply => OpCode.MulInt,
            OperatorKind.Divide => OpCode.DivInt,
            OperatorKind.Modulo => OpCode.ModInt,
            OperatorKind.ShiftLeft => OpCode.ShiftLeft,
            OperatorKind.ShiftRight => OpCode.ShiftRight,
            OperatorKind.Less => OpCode.CmpLtInt,
            OperatorKind.LessEqual => OpCode.CmpLeInt,
            OperatorKind.Greater => OpCode.CmpGtInt,
            OperatorKind.GreaterEqual => OpCode.CmpGeInt,
            OperatorKind.Equal => OpCode.CmpEqInt,
            OperatorKind.NotEqual => OpCode.CmpNeInt,
            OperatorKind.BitAnd => OpCode.BitAnd,
            OperatorKind.BitXor => OpCode.BitXor,
            OperatorKind.BitOr => OpCode.BitOr,
            _ => OpCode.AddInt,
        };

        _module.Emit(Instruction.Reg3(intOp, dstReg, lhs, rhs));
        ReleaseTempRegs(tempMark);
    }

    private void EmitStrFormInto(StrFormExpr form, ushort dstStrReg)
    {
        if (form.Segments.Length == 0)
        {
            EmitLoadStrLiteral(dstStrReg, string.Empty);
            return;
        }

        if (form.Segments is [LiteralFormSegment singleLit])
        {
            EmitLoadStrLiteral(dstStrReg, singleLit.Text);
            return;
        }

        ushort depth = _strFormDepth++;
        _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, dstStrReg, aux: depth));

        foreach (CompiledFormSegment seg in form.Segments)
        {
            var mark = MarkTempRegs();
            switch (seg)
            {
                case LiteralFormSegment lit:
                    {
                        int poolIdx = _module.InternString(lit.Text);
                        _module.Emit(Instruction.Reg1(OpCode.StrFormAppendLiteral, dstStrReg, poolIdx, aux: depth));
                        break;
                    }

                case ValueFormSegment valSeg:
                    {
                        if (valSeg.Width is null)
                        {
                            if (valSeg.Value.ValueKind == VariableValueKind.Int)
                            {
                                ushort r = EmitExprToIntReg(valSeg.Value);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendInt, r, aux: depth));
                            }
                            else if (valSeg.Value.ValueKind == VariableValueKind.Real)
                            {
                                ushort r = EmitExprToIntReg(valSeg.Value);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendReal, r, aux: depth));
                            }
                            else
                            {
                                ushort r = EmitExprToStrReg(valSeg.Value);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, r, aux: depth));
                            }
                        }
                        else
                        {
                            ushort widthReg = EmitExprToIntReg(valSeg.Width);
                            StrFormFormatFlags fmt = valSeg.LeftAlign ? StrFormFormatFlags.LeftAlign : StrFormFormatFlags.IntRightAlign;
                            if (valSeg.Value.ValueKind == VariableValueKind.Str)
                            {
                                fmt |= StrFormFormatFlags.IsString;
                                ushort valReg = EmitExprToStrReg(valSeg.Value);
                                _module.Emit(Instruction.Reg2(
                                    OpCode.StrFormAppendFormatted,
                                    valReg,
                                    widthReg,
                                    aux: (ushort)fmt));
                            }
                            else
                            {
                                if (valSeg.Value.ValueKind == VariableValueKind.Real)
                                {
                                    fmt |= StrFormFormatFlags.IsReal;
                                }

                                ushort valReg = EmitExprToIntReg(valSeg.Value);
                                _module.Emit(Instruction.Reg2(
                                    OpCode.StrFormAppendFormatted,
                                    valReg,
                                    widthReg,
                                    aux: (ushort)fmt));
                            }
                        }
                        break;
                    }

                case ConditionalFormSegment condSeg:
                    {
                        ushort branchStrReg = AllocateStrReg();
                        ushort condReg = EmitExprToIntReg(condSeg.Condition);
                        int jmpFalse = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));

                        EmitStrFormInto(condSeg.TrueBranch, branchStrReg);
                        int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

                        _module.PatchImmediate(jmpFalse, _module.CurrentPc);
                        if (condSeg.FalseBranch is not null)
                        {
                            EmitStrFormInto(condSeg.FalseBranch, branchStrReg);
                        }
                        else
                        {
                            EmitLoadStrLiteral(branchStrReg, string.Empty);
                        }

                        _module.PatchImmediate(jmpDone, _module.CurrentPc);
                        _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, branchStrReg, aux: depth));
                        break;
                    }
            }

            ReleaseTempRegs(mark);
        }

        _module.Emit(Instruction.Reg1(OpCode.StrFormBuild, dstStrReg, aux: depth));
        _strFormDepth--;
    }
}
