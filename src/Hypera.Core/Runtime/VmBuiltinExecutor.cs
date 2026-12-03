using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

/// <summary>
/// Unpacks register call windows (<c>B = intBase, C = strBase, D = argCount, Aux = packed CallArgTags</c>)
/// and dispatches all built-in Emuera expression methods, statements, console/graphics ops, and EM+EE container ops.
/// </summary>
internal static partial class VmBuiltinExecutor
{
    internal readonly ref struct CallWindow
    {
        public readonly EmueraEngine Engine;
        public readonly CallFrame Frame;
        public readonly ushort IntBase;
        public readonly ushort StrBase;
        public readonly int Count;
        public readonly ushort Aux;

        public CallWindow(EmueraEngine engine, CallFrame frame, Instruction insn)
        {
            Engine = engine;
            Frame = frame;
            IntBase = insn.B;
            StrBase = insn.C;
            Count = insn.D;
            Aux = insn.Aux;
        }

        public CallArgTag GetTag(int index)
        {
            if ((uint)index >= (uint)Count)
            {
                return CallArgTag.Omitted;
            }

            if (Count <= BytecodeAbi.MaxInlineBuiltinArgs)
            {
                return BytecodeAbi.UnpackBuiltinArgTag(Aux, index);
            }

            int spillReg = IntBase + Count + index;
            return spillReg < Frame.IntRegisters.Length ? (CallArgTag)Frame.IntRegisters[spillReg] : CallArgTag.Omitted;
        }

        public bool HasArg(int index) => (uint)index < (uint)Count && GetTag(index) != CallArgTag.Omitted;

        public long GetInt(int index, long defaultValue = 0L) =>
            HasArg(index) && (IntBase + index) < Frame.IntRegisters.Length
                ? Frame.IntRegisters[IntBase + index]
                : defaultValue;

        public string GetStr(int index, string defaultValue = "") =>
            HasArg(index) && (StrBase + index) < Frame.StrRegisters.Length
                ? (Frame.StrRegisters[StrBase + index] ?? defaultValue)
                : defaultValue;

        public string GetAnyAsKeyString(int index)
        {
            CallArgTag tag = GetTag(index);
            if (tag == CallArgTag.Str)
            {
                return GetStr(index);
            }

            if (tag == CallArgTag.ByRef)
            {
                return ReadRefScalarStr(index);
            }

            return GetInt(index).ToString(CultureInfo.InvariantCulture);
        }

        public (int SlotId, VariableSlotOrigin Origin, int FixedIndex0) GetByRef(int index) =>
            BytecodeAbi.UnpackByRefTarget(Frame.IntRegisters[IntBase + index]);

        public Span<long> ResolveRefIntSpan(int index)
        {
            var (slotId, origin, fixedIdx0) = GetByRef(index);
            if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
            {
                return Frame.LocalSlots[slotId].GetIntSpan();
            }

            VariableStore vars = Engine.RequireVariableStore();
            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (slot.IsCharaData)
            {
                int charaIdx = fixedIdx0 >= 0 ? fixedIdx0 : checked((int)vars.Target);
                return vars.Characters.GetIntSpan(charaIdx, slotId);
            }

            return vars.GetIntSpan(slotId);
        }

        public Span<string> ResolveRefStrSpan(int index)
        {
            var (slotId, origin, fixedIdx0) = GetByRef(index);
            if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
            {
                return Frame.LocalSlots[slotId].GetStrSpan();
            }

            VariableStore vars = Engine.RequireVariableStore();
            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (slot.IsCharaData)
            {
                int charaIdx = fixedIdx0 >= 0 ? fixedIdx0 : checked((int)vars.Target);
                return vars.Characters.GetStrSpan(charaIdx, slotId);
            }

            return vars.GetStrSpan(slotId);
        }

        public VariableValueKind ResolveRefValueKind(int index)
        {
            var (slotId, origin, _) = GetByRef(index);
            if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
            {
                return Frame.LocalSlots[slotId].ValueKind;
            }

            return Engine.RequireVariableStore().GetSlotOrThrow(slotId).ValueKind;
        }

        public void WriteRefScalarInt(int index, long value)
        {
            Span<long> span = ResolveRefIntSpan(index);
            var (_, _, fixedIdx0) = GetByRef(index);
            int targetIdx = fixedIdx0 >= 0 && fixedIdx0 < span.Length ? fixedIdx0 : 0;
            if ((uint)targetIdx < (uint)span.Length)
            {
                span[targetIdx] = value;
            }
        }

        public string ReadRefScalarStr(int index)
        {
            Span<string> span = ResolveRefStrSpan(index);
            var (_, _, fixedIdx0) = GetByRef(index);
            int targetIdx = fixedIdx0 >= 0 && fixedIdx0 < span.Length ? fixedIdx0 : 0;
            return (uint)targetIdx < (uint)span.Length ? span[targetIdx] : string.Empty;
        }

        public void WriteRefScalarStr(int index, string value)
        {
            Span<string> span = ResolveRefStrSpan(index);
            var (_, _, fixedIdx0) = GetByRef(index);
            int targetIdx = fixedIdx0 >= 0 && fixedIdx0 < span.Length ? fixedIdx0 : 0;
            if ((uint)targetIdx < (uint)span.Length)
            {
                span[targetIdx] = value ?? string.Empty;
            }
        }
    }

    private static long SetResults0AndReturn(VariableStore vars, string text, long code)
    {
        vars.Results = text;
        return code;
    }

    private static long RgbaToRgb24(uint rgba) =>
        (rgba >> 8) & 0xFF_FFFF;

    private static uint Rgb24ToRgba(long rgb24) =>
        (((uint)rgb24 & 0x00FF_FFFFu) << 8) | 0xFFu;
}
