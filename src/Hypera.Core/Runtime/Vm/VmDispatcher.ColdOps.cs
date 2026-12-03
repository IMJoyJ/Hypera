using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmDispatcher
{
    private static void ExecuteStrFormAppendFormatted(
        EmueraEngine engine,
        CallFrame frame,
        Instruction insn,
        long[] intRegs,
        string[] strRegs)
    {
        // Compiler emits Reg2(StrFormAppendFormatted, valReg, widthReg, aux: fmtFlags)
        var fmtFlags = (StrFormFormatFlags)(insn.Aux & 0xFF);
        string rawText = (fmtFlags & StrFormFormatFlags.IsString) != 0
            ? (strRegs[insn.A] ?? string.Empty)
            : (fmtFlags & StrFormFormatFlags.IsReal) != 0
                ? BitConverter.Int64BitsToDouble(intRegs[insn.A]).ToString(CultureInfo.InvariantCulture)
                : intRegs[insn.A].ToString(CultureInfo.InvariantCulture);
        long width = intRegs[insn.B];
        StringBuilder sb = frame.GetOrCreateStrForm();
        if (width <= 0)
        {
            sb.Append(rawText);
        }
        else
        {
            int curWidth = EastAsianStringOps.GetStrlenS(rawText, engine.Options.LanguageCodePage);
            int pad = (int)width - curWidth;
            if (pad <= 0)
            {
                sb.Append(rawText);
            }
            else if ((fmtFlags & StrFormFormatFlags.LeftAlign) != 0)
            {
                sb.Append(rawText).Append(' ', pad);
            }
            else
            {
                sb.Append(' ', pad).Append(rawText);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EngineStepStatus? ExecuteColdOp(
        EmueraEngine engine,
        CallFrame frame,
        Instruction insn,
        long[] intRegs,
        string[] strRegs,
        ref int pc)
    {
        switch (insn.Op)
        {
            // ---------------------------------------------------------
            // 0x00A1, 0x00B0..0x00B2: Phase Unwinding & Stackless Suspension
            // ---------------------------------------------------------
            case OpCode.BeginSystemPhase:
            {
                frame.ProgramCounter = pc;
                var phase = (SystemPhaseKind)(insn.Immediate != 0 ? insn.Immediate : (insn.Aux & 0xFF));
                bool force = (insn.Aux & 0x8000) != 0 || phase is SystemPhaseKind.ForceQuit or SystemPhaseKind.ForceQuitAndRestart;
                engine.SystemFlow.BeginPhase(phase, isForceBegin: force);
                return engine.Status == EngineStepStatus.Completed
                    ? EngineStepStatus.Completed
                    : EngineStepStatus.Running;
            }

            case OpCode.WaitInput:
                frame.ProgramCounter = pc;
                if (engine.BeginScriptWaitInputFromInsn(frame, insn))
                {
                    return EngineStepStatus.WaitingInput;
                }

                break;

            case OpCode.YieldFrame:
                frame.ProgramCounter = pc;
                engine.EmitYieldFrame(0L, notifyRedrawFlush: false, DisplayFrameReason.Yield);
                return EngineStepStatus.Yielded;

            case OpCode.AwaitMillis:
                frame.ProgramCounter = pc;
                engine.EmitYieldFrame(
                    insn.A < intRegs.Length && (insn.Aux & 1) != 0
                        ? Math.Max(0L, intRegs[insn.A])
                        : Math.Max(0L, insn.Immediate != 0 ? insn.Immediate : (insn.A < intRegs.Length ? intRegs[insn.A] : 0L)),
                    notifyRedrawFlush: true,
                    DisplayFrameReason.Await);
                return EngineStepStatus.Yielded;

            // ---------------------------------------------------------
            // 0x00C0..0x0106: Console, Graphics, Containers & Built-ins
            // ---------------------------------------------------------
            case OpCode.Print:
            case OpCode.PrintLine:
            case OpCode.PrintWait:
            case OpCode.PrintSingle:
            case OpCode.PrintColumn:
            case OpCode.PrintButton:
            case OpCode.PrintBar:
            case OpCode.DrawLine:
            case OpCode.ClearLine:
            case OpCode.ReuseLastLine:
            case OpCode.HtmlPrint:
            case OpCode.PrintImg:
            case OpCode.PrintShape:
            case OpCode.SetColor:
            case OpCode.SetBgColor:
            case OpCode.SetStyle:
            case OpCode.SetAlignment:
            case OpCode.SetFont:
                frame.ProgramCounter = pc;
                if (VmBuiltinExecutor.ExecuteConsoleOp(engine, frame, insn))
                {
                    return EngineStepStatus.WaitingInput;
                }

                break;

            case OpCode.GraphicsCreate:
            case OpCode.GraphicsDispose:
            case OpCode.GraphicsClear:
            case OpCode.GraphicsDrawSprite:
            case OpCode.GraphicsDrawText:
            case OpCode.GraphicsDrawRect:
            case OpCode.GraphicsCompose:
            case OpCode.SpriteCreate:
            case OpCode.SpriteDispose:
            case OpCode.CbgSetGraphics:
            case OpCode.CbgSetButtonMap:
            case OpCode.CbgSetSprite:
            case OpCode.CbgClear:
                frame.ProgramCounter = pc;
                VmBuiltinExecutor.ExecuteGraphicsOp(engine, frame, insn);
                break;

            case OpCode.DataTableOp:
                frame.ProgramCounter = pc;
                VmBuiltinExecutor.ExecuteDataTableOp(engine, frame, insn);
                break;

            case OpCode.XmlOp:
                frame.ProgramCounter = pc;
                VmBuiltinExecutor.ExecuteXmlOp(engine, frame, insn);
                break;

            case OpCode.MapOp:
                frame.ProgramCounter = pc;
                VmBuiltinExecutor.ExecuteMapOp(engine, frame, insn);
                break;

            case OpCode.AudioOp:
                frame.ProgramCounter = pc;
                VmBuiltinExecutor.ExecuteAudioOp(engine, frame, insn);
                break;

            case OpCode.BuiltinInstruction:
            {
                frame.ProgramCounter = pc;
                EngineStepStatus? specialStatus = VmBuiltinExecutor.ExecuteBuiltinInstruction(engine, frame, insn);
                if (specialStatus.HasValue)
                {
                    return specialStatus;
                }

                // Sync pc in case instruction mutated frame.ProgramCounter (e.g. RESTART)
                pc = frame.ProgramCounter;
                break;
            }

            // ---------------------------------------------------------
            // 0x0120..0x0127: Dynamic Runtime Evaluation Fallbacks
            // ---------------------------------------------------------
            case OpCode.DynamicEvalExprInt:
                frame.ProgramCounter = pc;
                intRegs[insn.A] = engine.ActiveDynamicEvaluator.EvaluateIntExpression(engine, frame, strRegs[insn.B]);
                break;

            case OpCode.DynamicEvalExprStr:
                frame.ProgramCounter = pc;
                strRegs[insn.A] = engine.ActiveDynamicEvaluator.EvaluateStrExpression(engine, frame, strRegs[insn.B]);
                break;

            case OpCode.DynamicEvalStrForm:
                frame.ProgramCounter = pc;
                strRegs[insn.A] = engine.ActiveDynamicEvaluator.EvaluateStrForm(engine, frame, strRegs[insn.B]);
                break;

            case OpCode.DynamicGetVarInt:
                frame.ProgramCounter = pc;
                intRegs[insn.A] = engine.ActiveDynamicEvaluator.GetVariableInt(engine, frame, strRegs[insn.B]);
                break;

            case OpCode.DynamicGetVarStr:
                frame.ProgramCounter = pc;
                strRegs[insn.A] = engine.ActiveDynamicEvaluator.GetVariableStr(engine, frame, strRegs[insn.B]);
                break;

            case OpCode.DynamicSetVarInt:
                frame.ProgramCounter = pc;
                if (insn.Aux != 0)
                {
                    engine.ActiveDynamicEvaluator.SetVariableReal(
                        engine,
                        frame,
                        strRegs[insn.A],
                        BitConverter.Int64BitsToDouble(intRegs[insn.B]));
                }
                else
                {
                    engine.ActiveDynamicEvaluator.SetVariableInt(engine, frame, strRegs[insn.A], intRegs[insn.B]);
                }

                break;

            case OpCode.DynamicSetVarStr:
                frame.ProgramCounter = pc;
                engine.ActiveDynamicEvaluator.SetVariableStr(engine, frame, strRegs[insn.A], strRegs[insn.B]);
                break;

            case OpCode.DynamicExistVar:
                frame.ProgramCounter = pc;
                intRegs[insn.A] = engine.ActiveDynamicEvaluator.VariableExists(engine, frame, strRegs[insn.B]);
                break;

            case OpCode.BeginDebugGuard:
            {
                bool isAssert = insn.Aux != 0;
                bool enabled = isAssert
                    ? engine.Options.UseDebugCommand
                    : (engine.Options.UseDebugCommand || engine.AlwaysCaptureDebugPrint);
                if (!enabled)
                {
                    pc = insn.Immediate;
                    break;
                }

                if (!isAssert && !engine.Options.UseDebugCommand && engine.AlwaysCaptureDebugPrint)
                {
                    frame.ProgramCounter = pc;
                    frame.PassiveDebugGuardEndPc = insn.Immediate;
                }

                break;
            }

            // ---------------------------------------------------------
            // 0x0130..0x0142: Cold-Branch Skia Real (IEEE-754 Double) Ops
            // ---------------------------------------------------------
            case OpCode.IntToReal:
                intRegs[insn.A] = BitConverter.DoubleToInt64Bits((double)intRegs[insn.B]);
                break;

            case OpCode.RealToInt:
            {
                double v = BitConverter.Int64BitsToDouble(intRegs[insn.B]);
                intRegs[insn.A] = double.IsNaN(v) ? 0L : unchecked((long)v);
                break;
            }

            case OpCode.RealToStr:
            {
                double v = BitConverter.Int64BitsToDouble(intRegs[insn.B]);
                strRegs[insn.A] = insn.Aux != 0 && !string.IsNullOrEmpty(strRegs[insn.C])
                    ? v.ToString(strRegs[insn.C], CultureInfo.InvariantCulture)
                    : v.ToString(CultureInfo.InvariantCulture);
                break;
            }

            case OpCode.StrFormAppendReal:
            {
                ushort srcReal = insn.Aux == 0xFFFE ? insn.B : insn.A;
                double v = BitConverter.Int64BitsToDouble(intRegs[srcReal]);
                frame.GetOrCreateStrForm().Append(v.ToString(CultureInfo.InvariantCulture));
                break;
            }

            case OpCode.AddReal:
                intRegs[insn.A] = BitConverter.DoubleToInt64Bits(
                    BitConverter.Int64BitsToDouble(intRegs[insn.B]) + BitConverter.Int64BitsToDouble(intRegs[insn.C]));
                break;

            case OpCode.SubReal:
                intRegs[insn.A] = BitConverter.DoubleToInt64Bits(
                    BitConverter.Int64BitsToDouble(intRegs[insn.B]) - BitConverter.Int64BitsToDouble(intRegs[insn.C]));
                break;

            case OpCode.MulReal:
                intRegs[insn.A] = BitConverter.DoubleToInt64Bits(
                    BitConverter.Int64BitsToDouble(intRegs[insn.B]) * BitConverter.Int64BitsToDouble(intRegs[insn.C]));
                break;

            case OpCode.DivReal:
            {
                double rhs = BitConverter.Int64BitsToDouble(intRegs[insn.C]);
                if (rhs == 0.0)
                {
                    frame.ProgramCounter = pc;
                    throw new DivideByZeroException("Real division by zero in ERB script.");
                }

                intRegs[insn.A] = BitConverter.DoubleToInt64Bits(BitConverter.Int64BitsToDouble(intRegs[insn.B]) / rhs);
                break;
            }

            case OpCode.ModReal:
            {
                double rhs = BitConverter.Int64BitsToDouble(intRegs[insn.C]);
                if (rhs == 0.0)
                {
                    frame.ProgramCounter = pc;
                    throw new DivideByZeroException("Real modulo by zero in ERB script.");
                }

                intRegs[insn.A] = BitConverter.DoubleToInt64Bits(BitConverter.Int64BitsToDouble(intRegs[insn.B]) % rhs);
                break;
            }

            case OpCode.NegReal:
                intRegs[insn.A] = BitConverter.DoubleToInt64Bits(-BitConverter.Int64BitsToDouble(intRegs[insn.B]));
                break;

            case OpCode.PowerReal:
                intRegs[insn.A] = BitConverter.DoubleToInt64Bits(
                    Math.Pow(BitConverter.Int64BitsToDouble(intRegs[insn.B]), BitConverter.Int64BitsToDouble(intRegs[insn.C])));
                break;

            case OpCode.CmpEqReal:
                intRegs[insn.A] = BitConverter.Int64BitsToDouble(intRegs[insn.B]) == BitConverter.Int64BitsToDouble(intRegs[insn.C]) ? 1L : 0L;
                break;

            case OpCode.CmpNeReal:
                intRegs[insn.A] = BitConverter.Int64BitsToDouble(intRegs[insn.B]) != BitConverter.Int64BitsToDouble(intRegs[insn.C]) ? 1L : 0L;
                break;

            case OpCode.CmpLtReal:
                intRegs[insn.A] = BitConverter.Int64BitsToDouble(intRegs[insn.B]) < BitConverter.Int64BitsToDouble(intRegs[insn.C]) ? 1L : 0L;
                break;

            case OpCode.CmpLeReal:
                intRegs[insn.A] = BitConverter.Int64BitsToDouble(intRegs[insn.B]) <= BitConverter.Int64BitsToDouble(intRegs[insn.C]) ? 1L : 0L;
                break;

            case OpCode.CmpGtReal:
                intRegs[insn.A] = BitConverter.Int64BitsToDouble(intRegs[insn.B]) > BitConverter.Int64BitsToDouble(intRegs[insn.C]) ? 1L : 0L;
                break;

            case OpCode.CmpGeReal:
                intRegs[insn.A] = BitConverter.Int64BitsToDouble(intRegs[insn.B]) >= BitConverter.Int64BitsToDouble(intRegs[insn.C]) ? 1L : 0L;
                break;

            case OpCode.LogicalNotReal:
                intRegs[insn.A] = BitConverter.Int64BitsToDouble(intRegs[insn.B]) == 0.0 ? 1L : 0L;
                break;

            case OpCode.DynamicExistVarCell:
                frame.ProgramCounter = pc;
                intRegs[insn.A] = engine.ActiveDynamicEvaluator.VariableCellExists(engine, frame, strRegs[insn.B], intRegs[insn.C]);
                break;

            default:
                frame.ProgramCounter = pc;
                throw new NotSupportedException($"Unsupported VM opcode '{insn.Op}' (0x{(ushort)insn.Op:X4}).");
        }

        return null;
    }
}
