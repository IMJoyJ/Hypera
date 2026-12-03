using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

internal static partial class VmDispatcher
{
    // -------------------------------------------------------------------------
    // Fast Inlined Static / FrameLocal / Character / Ref Slot Helpers
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LoadInt0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex0D()];
        }

        return fastVars is not null ? fastVars.GetInt0D(insn.Immediate) : engine.RequireVariablesInterface().GetInt(insn.Immediate);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInt0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex0D()] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt0D(insn.Immediate, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string LoadStr0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex0D()];
        }

        return fastVars is not null ? fastVars.GetStr0D(insn.Immediate) : engine.RequireVariablesInterface().GetStr(insn.Immediate);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreStr0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex0D()] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr0D(insn.Immediate, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LoadInt1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex1D(idx0)];
        }

        return fastVars is not null ? fastVars.GetInt1D(insn.Immediate, idx0) : engine.RequireVariablesInterface().GetInt(insn.Immediate, [idx0]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInt1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex1D(idx0)] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt1D(insn.Immediate, idx0, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value, [idx0]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LoadInt2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex2D(idx0, idx1)];
        }

        return fastVars is not null ? fastVars.GetInt2D(insn.Immediate, idx0, idx1) : engine.RequireVariablesInterface().GetInt(insn.Immediate, [idx0, idx1]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInt2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex2D(idx0, idx1)] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt2D(insn.Immediate, idx0, idx1, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value, [idx0, idx1]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LoadInt3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)];
        }

        return fastVars is not null ? fastVars.GetInt3D(insn.Immediate, idx0, idx1, idx2) : engine.RequireVariablesInterface().GetInt(insn.Immediate, [idx0, idx1, idx2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInt3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt3D(insn.Immediate, idx0, idx1, idx2, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value, [idx0, idx1, idx2]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string LoadStr1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex1D(idx0)];
        }

        return fastVars is not null ? fastVars.GetStr1D(insn.Immediate, idx0) : engine.RequireVariablesInterface().GetStr(insn.Immediate, [idx0]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreStr1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex1D(idx0)] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr1D(insn.Immediate, idx0, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value, [idx0]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string LoadStr2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex2D(idx0, idx1)];
        }

        return fastVars is not null ? fastVars.GetStr2D(insn.Immediate, idx0, idx1) : engine.RequireVariablesInterface().GetStr(insn.Immediate, [idx0, idx1]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreStr2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex2D(idx0, idx1)] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr2D(insn.Immediate, idx0, idx1, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value, [idx0, idx1]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string LoadStr3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)];
        }

        return fastVars is not null ? fastVars.GetStr3D(insn.Immediate, idx0, idx1, idx2) : engine.RequireVariablesInterface().GetStr(insn.Immediate, [idx0, idx1, idx2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreStr3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr3D(insn.Immediate, idx0, idx1, idx2, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value, [idx0, idx1, idx2]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LoadCharaInt1D(EmueraEngine engine, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = checked((int)intRegs[insn.B]);
        if (fastChars is not null)
        {
            return fastChars.GetInt1DOrScalar(charaIdx, insn.Immediate, intRegs[insn.C]);
        }

        bool isScalar0D = insn.Aux == 1;
        return engine.RequireCharactersInterface().GetInt(charaIdx, insn.Immediate, isScalar0D ? default : [intRegs[insn.C]]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreCharaInt1D(EmueraEngine engine, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = checked((int)intRegs[insn.B]);
        long val = intRegs[insn.A];
        if (fastChars is not null)
        {
            fastChars.SetInt1DOrScalar(charaIdx, insn.Immediate, intRegs[insn.C], val);
            return;
        }

        bool isScalar0D = insn.Aux == 1;
        engine.RequireCharactersInterface().SetInt(charaIdx, insn.Immediate, val, isScalar0D ? default : [intRegs[insn.C]]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LoadCharaInt2D(EmueraEngine engine, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = checked((int)intRegs[insn.B]);
        long i0 = intRegs[insn.C];
        long i1 = intRegs[insn.D];
        return fastChars is not null
            ? fastChars.GetInt2D(charaIdx, insn.Immediate, i0, i1)
            : engine.RequireCharactersInterface().GetInt(charaIdx, insn.Immediate, [i0, i1]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreCharaInt2D(EmueraEngine engine, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = checked((int)intRegs[insn.B]);
        long i0 = intRegs[insn.C];
        long i1 = intRegs[insn.D];
        long val = intRegs[insn.A];
        if (fastChars is not null)
        {
            fastChars.SetInt2D(charaIdx, insn.Immediate, i0, i1, val);
        }
        else
        {
            engine.RequireCharactersInterface().SetInt(charaIdx, insn.Immediate, val, [i0, i1]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string LoadCharaStr1D(EmueraEngine engine, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = checked((int)intRegs[insn.B]);
        if (insn.Aux == 2 && fastChars is not null)
        {
            return fastChars.GetStr2D(charaIdx, insn.Immediate, intRegs[insn.C], intRegs[insn.D]);
        }

        bool isScalar0D = fastChars is not null
            ? (fastChars.TryGetSchema(insn.Immediate, out CharacterSlotSchema? s) && s is { SubRank: 0 })
            : insn.Aux == 1;
        long subIdx = isScalar0D ? 0L : intRegs[insn.C];
        return fastChars is not null
            ? fastChars.GetStr1D(charaIdx, insn.Immediate, subIdx)
            : engine.RequireCharactersInterface().GetStr(charaIdx, insn.Immediate, isScalar0D ? default : [subIdx]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreCharaStr1D(EmueraEngine engine, CharacterStore? fastChars, Instruction insn, long[] intRegs, string val)
    {
        int charaIdx = checked((int)intRegs[insn.B]);
        if (insn.Aux == 2 && fastChars is not null)
        {
            fastChars.SetStr2D(charaIdx, insn.Immediate, intRegs[insn.C], intRegs[insn.D], val);
            return;
        }

        bool isScalar0D = fastChars is not null
            ? (fastChars.TryGetSchema(insn.Immediate, out CharacterSlotSchema? s) && s is { SubRank: 0 })
            : insn.Aux == 1;
        long subIdx = isScalar0D ? 0L : intRegs[insn.C];
        if (fastChars is not null)
        {
            fastChars.SetStr1D(charaIdx, insn.Immediate, subIdx, val);
        }
        else
        {
            engine.RequireCharactersInterface().SetStr(charaIdx, insn.Immediate, val, isScalar0D ? default : [subIdx]);
        }
    }

    private static void ExecuteBindRefSlot(EmueraEngine engine, CallFrame frame, Instruction insn, long[] intRegs, string[] strRegs)
    {
        FrameLocalStorage refSlot = frame.LocalSlots[insn.A];
        var origin = (VariableSlotOrigin)(insn.Aux & 0xFF);
        bool hasCharaIdx = (insn.Aux & 0x100) != 0;

        if (origin == VariableSlotOrigin.DynamicByName)
        {
            string targetName = strRegs[insn.B].Trim();
            if (frame.TryGetLocal(targetName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? localTarget) && localTarget is not null)
            {
                refSlot.CopyBindingFrom(localTarget);
                return;
            }

            VariableStore store = engine.RequireVariableStore();
            string resolved = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(store, frame, targetName, null);
            if (!store.TryResolveSlot(resolved, out int resolvedSlotId))
            {
                throw new KeyNotFoundException($"REFBYNAME target variable '{targetName}' was not found.");
            }

            BindRefToGlobalOrCharaSlot(engine, refSlot, resolvedSlotId, hasCharaIdx ? checked((int)intRegs[insn.C]) : -1);
            return;
        }

        if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
        {
            FrameLocalStorage srcLocal = frame.LocalSlots[insn.Immediate];
            refSlot.CopyBindingFrom(srcLocal);
            return;
        }

        int fixedChara = hasCharaIdx ? checked((int)intRegs[insn.B]) : -1;
        BindRefToGlobalOrCharaSlot(engine, refSlot, insn.Immediate, fixedChara);
    }

    internal static void BindRefToGlobalOrCharaSlot(EmueraEngine engine, FrameLocalStorage refSlot, int targetSlotId, int charaIndex)
    {
        VariableStore store = engine.RequireVariableStore();
        VariableSlotStorage slot = store.GetSlotOrThrow(targetSlotId);
        if (slot.IsConst || slot.CalcKind != BuiltinCalcKind.None)
        {
            throw new InvalidOperationException($"Cannot bind #DIM REF '{refSlot.Name}' to constant/calculated variable '{slot.Name}'.");
        }

        if (slot.ValueKind != refSlot.ValueKind)
        {
            throw new InvalidOperationException(
                $"Cannot bind reference '{refSlot.Name}' ({refSlot.ValueKind}) to variable '{slot.Name}' ({slot.ValueKind}).");
        }

        if (slot.IsCharaData)
        {
            int cIdx = charaIndex >= 0 ? charaIndex : checked((int)store.Target);
            CharacterStore chars = store.Characters;
            if (!chars.TryGetSchema(targetSlotId, out CharacterSlotSchema? schema) || schema is null)
            {
                throw new KeyNotFoundException($"Character schema missing for slot {targetSlotId}.");
            }

            if (slot.ValueKind != VariableValueKind.Str)
            {
                refSlot.BindIntArray(chars.GetRawIntArray(cIdx, targetSlotId), 0, Math.Max(1, schema.SubRank), schema.Dim0, schema.Dim1, schema.Dim2);
            }
            else
            {
                refSlot.BindStrArray(chars.GetRawStrArray(cIdx, targetSlotId), 0, Math.Max(1, schema.SubRank), schema.Dim0, schema.Dim1, schema.Dim2);
            }

            return;
        }

        if (slot.ValueKind != VariableValueKind.Str)
        {
            refSlot.BindIntArray(slot.IntData!, 0, Math.Max(1, slot.Rank), slot.Dim0, slot.Dim1, slot.Dim2);
        }
        else
        {
            refSlot.BindStrArray(slot.StrData!, 0, Math.Max(1, slot.Rank), slot.Dim0, slot.Dim1, slot.Dim2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeRefIndex(FrameLocalStorage refSlot, Instruction insn, long[] intRegs)
    {
        int dimCount = insn.Aux > 0 ? insn.Aux : refSlot.Rank;
        return dimCount switch
        {
            0 => refSlot.ComputeFlatIndex0D(),
            1 => refSlot.ComputeFlatIndex1D(intRegs[insn.B]),
            2 => refSlot.ComputeFlatIndex2D(intRegs[insn.B], intRegs[insn.C]),
            _ => refSlot.ComputeFlatIndex3D(intRegs[insn.B], intRegs[insn.C], intRegs[insn.D]),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetCountFast(EmueraEngine engine, VariableStore? fastVars)
    {
        if (fastVars is not null)
        {
            return fastVars.GetSlotOrThrow(fastVars.CountSlotId).IntData![0];
        }

        IVariableStore v = engine.RequireVariablesInterface();
        return v.TryResolveSlot("COUNT", out int slot) ? v.GetInt(slot, [0]) : 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetCountFast(EmueraEngine engine, VariableStore? fastVars, long value)
    {
        if (fastVars is not null)
        {
            fastVars.GetSlotOrThrow(fastVars.CountSlotId).IntData![0] = value;
            return;
        }

        IVariableStore v = engine.RequireVariablesInterface();
        if (v.TryResolveSlot("COUNT", out int slot))
        {
            v.SetInt(slot, value, [0]);
        }
    }
}
