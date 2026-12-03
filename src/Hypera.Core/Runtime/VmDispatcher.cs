using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;

namespace Hypera.Runtime;

/// <summary>
/// Blazing-fast stackless register bytecode dispatcher executing flat 16-byte <see cref="Instruction"/> streams
/// with local register array caching (<c>long[] intRegs</c>, <c>string[] strRegs</c>, <c>ReadOnlySpan&lt;Instruction&gt;</c>).
/// </summary>
internal static partial class VmDispatcher
{
    public static EngineStepStatus ExecuteStep(EmueraEngine engine, int budget, int minCallDepth = 0)
    {
        BytecodeModule module = engine.Module;
        ReadOnlySpan<Instruction> insns = module.Instructions.AsSpan();
        ReadOnlySpan<long> intConsts = module.IntConstants.AsSpan();
        ReadOnlySpan<string> strConsts = module.StringConstants.AsSpan();
        CompilerOptions compilerOpts = module.CompilerOptions;
        List<CallFrame> callStack = engine.InternalCallStack;
        VariableStore? fastVars = engine.FastVariables;
        VariableSlotStorage?[]? hotSlots = fastVars?.HotSlotsArray;
        CharacterStore? fastChars = engine.FastCharacters;

        int executed = 0;

        try
        {
        ReloadFrame:
            while (executed < budget)
        {
            if (minCallDepth > 0 && callStack.Count <= minCallDepth)
            {
                return EngineStepStatus.Yielded;
            }

            if (callStack.Count == 0)
            {
                if (engine.TryAdvanceEventsOrSystemFlow())
                {
                    if (engine.Status == EngineStepStatus.WaitingInput)
                    {
                        return EngineStepStatus.WaitingInput;
                    }

                    if (callStack.Count > 0)
                    {
                        continue;
                    }
                }

                return EngineStepStatus.Completed;
            }

            CallFrame frame = callStack[^1];
            long[] intRegs = frame.IntRegisters;
            string[] strRegs = frame.StrRegisters;
            int pc = frame.ProgramCounter;
            int insnLen = insns.Length;

            while (executed < budget)
            {
                if ((uint)pc >= (uint)insnLen)
                {
                    frame.ProgramCounter = pc;
                    engine.CompleteCurrentFrameVoid();
                    goto ReloadFrame;
                }

                Instruction insn = insns[pc++];
                executed++;

                switch (insn.Op)
                {
                    // ---------------------------------------------------------
                    // 0x0000..0x0014: Control & Constant / Register Moves
                    // ---------------------------------------------------------
                    case OpCode.Nop:
                        break;

                    case OpCode.Halt:
                        frame.ProgramCounter = pc;
                        callStack.Clear();
                        engine.ClearEventStack();
                        return EngineStepStatus.Completed;

                    case OpCode.LoadIntImm:
                        intRegs[insn.A] = insn.WideImmediate;
                        break;

                    case OpCode.LoadIntConst:
                        intRegs[insn.A] = intConsts[insn.Immediate];
                        break;

                    case OpCode.LoadStrConst:
                        strRegs[insn.A] = strConsts[insn.Immediate];
                        break;

                    case OpCode.MoveInt:
                        intRegs[insn.A] = intRegs[insn.B];
                        break;

                    case OpCode.MoveStr:
                        strRegs[insn.A] = strRegs[insn.B] ?? string.Empty;
                        break;

                    // ---------------------------------------------------------
                    // 0x0020..0x0039: 64-bit Arithmetic, Bitwise & Comparisons
                    // ---------------------------------------------------------
                    case OpCode.AddInt:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] + intRegs[insn.C]; }
                        break;

                    case OpCode.SubInt:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] - intRegs[insn.C]; }
                        break;

                    case OpCode.MulInt:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] * intRegs[insn.C]; }
                        break;

                    case OpCode.DivInt:
                    {
                        long rhs = intRegs[insn.C];
                        if (rhs == 0L)
                        {
                            frame.ProgramCounter = pc;
                            throw new DivideByZeroException("Integer division by zero in ERB script.");
                        }

                        intRegs[insn.A] = rhs == -1L && intRegs[insn.B] == long.MinValue
                            ? long.MinValue
                            : intRegs[insn.B] / rhs;
                        break;
                    }

                    case OpCode.ModInt:
                    {
                        long rhs = intRegs[insn.C];
                        if (rhs == 0L)
                        {
                            frame.ProgramCounter = pc;
                            throw new DivideByZeroException("Integer modulo by zero in ERB script.");
                        }

                        intRegs[insn.A] = rhs == -1L && intRegs[insn.B] == long.MinValue
                            ? 0L
                            : intRegs[insn.B] % rhs;
                        break;
                    }

                    case OpCode.NegInt:
                        unchecked { intRegs[insn.A] = -intRegs[insn.B]; }
                        break;

                    case OpCode.PowerInt:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = SpanBuiltins.Power(intRegs[insn.B], intRegs[insn.C]);
                        break;

                    case OpCode.TimesFloat:
                    {
                        double factor = insn.Aux == 1
                            ? BitConverter.Int64BitsToDouble(intRegs[insn.C])
                            : (uint)insn.Immediate < (uint)intConsts.Length
                                ? BitConverter.Int64BitsToDouble(intConsts[insn.Immediate])
                                : BitConverter.Int64BitsToDouble(insn.WideImmediate);
                        intRegs[insn.A] = SpanBuiltins.Times(intRegs[insn.B], factor, compilerOpts.TimesNotRigorousCalculation);
                        break;
                    }

                    case OpCode.BitAnd:
                        intRegs[insn.A] = intRegs[insn.B] & intRegs[insn.C];
                        break;

                    case OpCode.BitOr:
                        intRegs[insn.A] = intRegs[insn.B] | intRegs[insn.C];
                        break;

                    case OpCode.BitXor:
                        intRegs[insn.A] = intRegs[insn.B] ^ intRegs[insn.C];
                        break;

                    case OpCode.BitNot:
                        intRegs[insn.A] = ~intRegs[insn.B];
                        break;

                    case OpCode.ShiftLeft:
                        intRegs[insn.A] = intRegs[insn.B] << (int)intRegs[insn.C];
                        break;

                    case OpCode.ShiftRight:
                        intRegs[insn.A] = intRegs[insn.B] >> (int)intRegs[insn.C];
                        break;

                    case OpCode.UnsignedShiftRight:
                        intRegs[insn.A] = (long)((ulong)intRegs[insn.B] >>> (int)intRegs[insn.C]);
                        break;

                    case OpCode.LogicalAnd:
                        intRegs[insn.A] = (intRegs[insn.B] != 0L && intRegs[insn.C] != 0L) ? 1L : 0L;
                        break;

                    case OpCode.LogicalOr:
                        intRegs[insn.A] = (intRegs[insn.B] != 0L || intRegs[insn.C] != 0L) ? 1L : 0L;
                        break;

                    case OpCode.LogicalNot:
                        intRegs[insn.A] = intRegs[insn.B] == 0L ? 1L : 0L;
                        break;

                    case OpCode.CmpEqInt:
                        intRegs[insn.A] = intRegs[insn.B] == intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpNeInt:
                        intRegs[insn.A] = intRegs[insn.B] != intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpLtInt:
                        intRegs[insn.A] = intRegs[insn.B] < intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpLeInt:
                        intRegs[insn.A] = intRegs[insn.B] <= intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpGtInt:
                        intRegs[insn.A] = intRegs[insn.B] > intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpGeInt:
                        intRegs[insn.A] = intRegs[insn.B] >= intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.SelectInt:
                        intRegs[insn.A] = intRegs[insn.B] != 0L ? intRegs[insn.C] : intRegs[insn.D];
                        break;

                    // ---------------------------------------------------------
                    // 0x0040..0x004F: String & StrForm Building
                    // ---------------------------------------------------------
                    case OpCode.ConcatStr:
                        strRegs[insn.A] = string.Concat(strRegs[insn.B], strRegs[insn.C]);
                        break;

                    case OpCode.CmpEqStr:
                        intRegs[insn.A] = string.Equals(strRegs[insn.B], strRegs[insn.C], StringComparison.Ordinal) ? 1L : 0L;
                        break;

                    case OpCode.CmpNeStr:
                        intRegs[insn.A] = !string.Equals(strRegs[insn.B], strRegs[insn.C], StringComparison.Ordinal) ? 1L : 0L;
                        break;

                    case OpCode.CmpLtStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) < 0 ? 1L : 0L;
                        break;

                    case OpCode.CmpLeStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) <= 0 ? 1L : 0L;
                        break;

                    case OpCode.CmpGtStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) > 0 ? 1L : 0L;
                        break;

                    case OpCode.CmpGeStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) >= 0 ? 1L : 0L;
                        break;

                    case OpCode.SelectStr:
                        strRegs[insn.A] = intRegs[insn.B] != 0L ? strRegs[insn.C] : strRegs[insn.D];
                        break;

                    case OpCode.ToStr:
                        strRegs[insn.A] = insn.Aux != 0 && !string.IsNullOrEmpty(strRegs[insn.C])
                            ? intRegs[insn.B].ToString(strRegs[insn.C], CultureInfo.InvariantCulture)
                            : intRegs[insn.B].ToString(CultureInfo.InvariantCulture);
                        break;

                    case OpCode.ToInt:
                        intRegs[insn.A] = EastAsianStringOps.ParseEmueraInt(strRegs[insn.B], engine.Options.LanguageCodePage);
                        break;

                    case OpCode.StrFormBegin:
                        frame.BeginStrForm();
                        break;

                    case OpCode.StrFormAppendLiteral:
                        frame.GetOrCreateStrForm().Append(
                            (uint)insn.Immediate < (uint)strConsts.Length ? strConsts[insn.Immediate] : strRegs[insn.A]);
                        break;

                    case OpCode.StrFormAppendInt:
                    {
                        // Compiler emits Reg1(StrFormAppendInt, valIntReg, aux: depth) -> value is in A (fallback Aux==0xFFFE uses B)
                        ushort srcInt = insn.Aux == 0xFFFE ? insn.B : insn.A;
                        Span<char> numBuf = stackalloc char[24];
                        if (intRegs[srcInt].TryFormat(numBuf, out int written, provider: CultureInfo.InvariantCulture))
                        {
                            frame.GetOrCreateStrForm().Append(numBuf[..written]);
                        }
                        else
                        {
                            frame.GetOrCreateStrForm().Append(intRegs[srcInt].ToString(CultureInfo.InvariantCulture));
                        }

                        break;
                    }

                    case OpCode.StrFormAppendStr:
                    {
                        ushort srcStr = insn.Aux == 0xFFFE ? insn.B : insn.A;
                        frame.GetOrCreateStrForm().Append(strRegs[srcStr]);
                        break;
                    }

                    case OpCode.StrFormAppendFormatted:
                        ExecuteStrFormAppendFormatted(engine, frame, insn, intRegs, strRegs);
                        break;

                    case OpCode.StrFormBuild:
                        strRegs[insn.A] = frame.FinishStrForm();
                        break;

                    // ---------------------------------------------------------
                    // 0x0060..0x007A: Static, Local, Character & Ref Load/Store
                    // ---------------------------------------------------------
                    case OpCode.LoadStaticInt:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                intRegs[insn.A] = local.IntArray![0];
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt0D(engine, fastVars, frame, insn);
                        break;

                    case OpCode.StoreStaticInt:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                local.IntArray![0] = intRegs[insn.A];
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreInt0D(engine, fastVars, frame, insn, intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                strRegs[insn.A] = local.StrArray![0];
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr0D(engine, fastVars, frame, insn);
                        break;

                    case OpCode.StoreStaticStr:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                local.StrArray![0] = strRegs[insn.A] ?? string.Empty;
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreStr0D(engine, fastVars, frame, insn, strRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticInt1D:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            long i0 = intRegs[insn.B];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                            {
                                intRegs[insn.A] = local.IntArray![(int)i0];
                                break;
                            }
                        }
                        else if (hotSlots is not null && (uint)insn.Immediate < (uint)hotSlots.Length)
                        {
                            VariableSlotStorage? slot = hotSlots[insn.Immediate];
                            if (slot is not null && slot.IsSimpleInt1D)
                            {
                                long i0 = intRegs[insn.B];
                                if ((ulong)i0 < (ulong)slot.Dim0)
                                {
                                    long[]? dense = slot.FastDenseInt;
                                    if (dense is not null)
                                    {
                                        intRegs[insn.A] = (uint)i0 < (uint)dense.Length ? dense[(int)i0] : 0L;
                                        break;
                                    }

                                    long[]?[]? pages = slot.FastIntPages;
                                    if (pages is not null)
                                    {
                                        int flat = (int)i0;
                                        long[]? page = pages[flat >> 8];
                                        intRegs[insn.A] = page is not null ? page[flat & 255] : 0L;
                                        break;
                                    }
                                }
                            }
                        }

                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt1D(engine, fastVars, frame, insn, intRegs[insn.B]);
                        break;

                    case OpCode.StoreStaticInt1D:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            long i0 = intRegs[insn.B];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                            {
                                local.IntArray![(int)i0] = intRegs[insn.A];
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreInt1D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticInt2D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C]);
                        break;

                    case OpCode.StoreStaticInt2D:
                        frame.ProgramCounter = pc;
                        StoreInt2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticInt3D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D]);
                        break;

                    case OpCode.StoreStaticInt3D:
                        frame.ProgramCounter = pc;
                        StoreInt3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D], intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr1D:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr1D(engine, fastVars, frame, insn, intRegs[insn.B]);
                        break;

                    case OpCode.StoreStaticStr1D:
                        frame.ProgramCounter = pc;
                        StoreStr1D(engine, fastVars, frame, insn, intRegs[insn.B], strRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr2D:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C]);
                        break;

                    case OpCode.StoreStaticStr2D:
                        frame.ProgramCounter = pc;
                        StoreStr2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], strRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr3D:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D]);
                        break;

                    case OpCode.StoreStaticStr3D:
                        frame.ProgramCounter = pc;
                        StoreStr3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D], strRegs[insn.A]);
                        break;

                    case OpCode.LoadCharaInt1D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadCharaInt1D(engine, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaInt1D:
                        frame.ProgramCounter = pc;
                        StoreCharaInt1D(engine, fastChars, insn, intRegs);
                        break;

                    case OpCode.LoadCharaInt2D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadCharaInt2D(engine, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaInt2D:
                        frame.ProgramCounter = pc;
                        StoreCharaInt2D(engine, fastChars, insn, intRegs);
                        break;

                    case OpCode.LoadCharaStr1D:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadCharaStr1D(engine, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaStr1D:
                        frame.ProgramCounter = pc;
                        StoreCharaStr1D(engine, fastChars, insn, intRegs, strRegs[insn.A]);
                        break;

                    case OpCode.BindRefSlot:
                        frame.ProgramCounter = pc;
                        ExecuteBindRefSlot(engine, frame, insn, intRegs, strRegs);
                        break;

                    case OpCode.LoadRefInt:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        intRegs[insn.A] = refSlot.IntArray![idx];
                        break;
                    }

                    case OpCode.StoreRefInt:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        refSlot.IntArray![idx] = intRegs[insn.A];
                        break;
                    }

                    case OpCode.LoadRefStr:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        strRegs[insn.A] = refSlot.StrArray![idx];
                        break;
                    }

                    case OpCode.StoreRefStr:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        refSlot.StrArray![idx] = strRegs[insn.A] ?? string.Empty;
                        break;
                    }

                    // ---------------------------------------------------------
                    // 0x0080..0x0083: Zero-Allocation Loop Superinstructions
                    // ---------------------------------------------------------
                    case OpCode.ForInit:
                    {
                        long cur;
                        long end;
                        long step;
                        if ((insn.Aux & 1) != 0)
                        {
                            // 4-operand mode: A=cnt, B=start, C=end, D=step
                            cur = intRegs[insn.B];
                            intRegs[insn.A] = cur;
                            end = intRegs[insn.C];
                            step = intRegs[insn.D];
                        }
                        else
                        {
                            // Symmetric 3-operand mode: A=cnt (pre-loaded with start), B=end, C=step
                            cur = intRegs[insn.A];
                            end = intRegs[insn.B];
                            step = intRegs[insn.C];
                        }

                        if (!((step > 0 && cur < end) || (step < 0 && cur > end)))
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    case OpCode.ForStep:
                    {
                        long end = (insn.Aux & 1) != 0 ? intRegs[insn.C] : intRegs[insn.B];
                        long step = (insn.Aux & 1) != 0 ? intRegs[insn.D] : intRegs[insn.C];
                        long next = unchecked(intRegs[insn.A] + step);
                        intRegs[insn.A] = next;
                        if ((step > 0 && next < end) || (step < 0 && next > end))
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    case OpCode.RepeatInit:
                    {
                        long end = intRegs[insn.A];
                        frame.RepeatEnd = end;
                        SetCountFast(engine, fastVars, 0L);
                        if (end <= 0L)
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    case OpCode.RepeatStep:
                    {
                        long end = (insn.Aux & 1) != 0 ? intRegs[insn.A] : frame.RepeatEnd;
                        long next = unchecked(GetCountFast(engine, fastVars) + 1L);
                        SetCountFast(engine, fastVars, next);
                        if (next < end)
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    // ---------------------------------------------------------
                    // 0x0090..0x00A1: Jumps, Calls, Catch & Phase Unwinding
                    // ---------------------------------------------------------
                    case OpCode.Jump:
                        pc = insn.Immediate;
                        break;

                    case OpCode.JumpIfTrue:
                        if (intRegs[insn.A] != 0L)
                        {
                            pc = insn.Immediate;
                        }

                        break;

                    case OpCode.JumpIfFalse:
                        if (intRegs[insn.A] == 0L)
                        {
                            pc = insn.Immediate;
                        }

                        break;

                    case OpCode.JumpTable:
                    {
                        // Jump table encoded in IntConstants[Immediate .. Immediate + Aux): [val0, targetPc0, ...] or dense offset
                        long idx = intRegs[insn.A];
                        int count = insn.Aux;
                        int tableBase = insn.Immediate;
                        if ((ulong)idx < (ulong)count && tableBase + (int)idx < intConsts.Length)
                        {
                            pc = (int)intConsts[tableBase + (int)idx];
                        }
                        else if (insn.B > 0)
                        {
                            pc = insn.B;
                        }

                        break;
                    }

                    case OpCode.CatchEnter:
                        frame.ActiveCatchTargetPc = insn.Immediate;
                        break;

                    case OpCode.CatchLeave:
                        frame.ActiveCatchTargetPc = null;
                        break;

                    case OpCode.Call:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: false, isJump: false);
                        goto ReloadFrame;

                    case OpCode.TryCall:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: true, isJump: false);
                        goto ReloadFrame;

                    case OpCode.JumpFunc:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: false, isJump: true);
                        goto ReloadFrame;

                    case OpCode.TryJumpFunc:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: true, isJump: true);
                        goto ReloadFrame;

                    case OpCode.CallDynamic:
                        frame.ProgramCounter = pc;
                        engine.InvokeDynamicCall(frame, insn, isJump: false);
                        goto ReloadFrame;

                    case OpCode.JumpFuncDynamic:
                        frame.ProgramCounter = pc;
                        engine.InvokeDynamicCall(frame, insn, isJump: true);
                        goto ReloadFrame;

                    case OpCode.CallEventGroup:
                    {
                        frame.ProgramCounter = pc;
                        string evName = (uint)insn.Immediate < (uint)strConsts.Length
                            ? strConsts[insn.Immediate]
                            : strRegs[insn.A];
                        engine.InvokeScriptCallEvent(evName, isJump: (insn.Aux & 1) != 0);
                        goto ReloadFrame;
                    }

                    case OpCode.CallSharpPlugin:
                        frame.ProgramCounter = pc;
                        engine.InvokeSharpPlugin(frame, insn);
                        break;

                    case OpCode.ReturnVoid:
                        frame.ProgramCounter = pc;
                        engine.CompleteCurrentFrameVoid();
                        goto ReloadFrame;

                    case OpCode.ReturnInt:
                        frame.ProgramCounter = pc;
                        engine.CompleteCurrentFrameInt(intRegs[insn.A], syncResultArray: !frame.IsMethodFunction);
                        goto ReloadFrame;

                    case OpCode.ReturnStr:
                        frame.ProgramCounter = pc;
                        engine.CompleteCurrentFrameStr(strRegs[insn.A] ?? string.Empty, syncResultsArray: !frame.IsMethodFunction);
                        goto ReloadFrame;

                    // ---------------------------------------------------------
                    // 0x0104..0x0105: Hot Built-in Expression Calls
                    // ---------------------------------------------------------
                    case OpCode.BuiltinCallInt:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = VmBuiltinExecutor.ExecuteBuiltinMethodInt(engine, frame, insn);
                        break;

                    case OpCode.BuiltinCallStr:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = VmBuiltinExecutor.ExecuteBuiltinMethodStr(engine, frame, insn);
                        break;

                    default:
                    {
                        EngineStepStatus? coldStatus = ExecuteColdOp(engine, frame, insn, intRegs, strRegs, ref pc);
                        if (coldStatus.HasValue)
                        {
                            if (coldStatus.Value == EngineStepStatus.Running)
                            {
                                goto ReloadFrame;
                            }

                            return coldStatus.Value;
                        }

                        break;
                    }
                }
            }

            frame.ProgramCounter = pc;
        }

        return callStack.Count == 0 && !engine.SystemFlow.IsActive
            ? EngineStepStatus.Completed
            : EngineStepStatus.Yielded;
        }
        finally
        {
            engine.AccumulateStepInstructions(executed);
        }
    }
}
