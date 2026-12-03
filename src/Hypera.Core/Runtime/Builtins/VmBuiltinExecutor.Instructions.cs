using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    // -------------------------------------------------------------------------
    // BuiltinInstruction (Statement-Form Instructions)
    // Returns non-null EngineStepStatus ONLY when suspending, halting, or reloading frame!
    // -------------------------------------------------------------------------

    public static EngineStepStatus? ExecuteBuiltinInstruction(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var kind = (BuiltinInstructionKind)insn.Immediate;
        var w = new CallWindow(engine, frame, insn);
        VariableStore vars = engine.RequireVariableStore();
        CharacterStore chars = vars.Characters;

        switch (kind)
        {
            // Character Roster Instructions
            case BuiltinInstructionKind.ADDCHARA:
                for (int i = 0; i < Math.Max(1, w.Count); i++)
                {
                    chars.AddCharacter(w.GetInt(i));
                }

                return null;

            case BuiltinInstructionKind.ADDSPCHARA:
                for (int i = 0; i < Math.Max(1, w.Count); i++)
                {
                    chars.AddSpCharacter(w.GetInt(i), enforceCompatiSwitch: true);
                }

                return null;

            case BuiltinInstructionKind.ADDDEFCHARA:
                chars.AddDefaultCharacters(vars.GameBase.DefaultChara);
                return null;

            case BuiltinInstructionKind.ADDVOIDCHARA:
                chars.AddVoidCharacter();
                return null;

            case BuiltinInstructionKind.DELCHARA:
            {
                Span<long> ids = w.Count <= 16 ? stackalloc long[w.Count] : new long[w.Count];
                for (int i = 0; i < w.Count; i++) ids[i] = w.GetInt(i);
                chars.DeleteCharacters(ids);
                return null;
            }

            case BuiltinInstructionKind.DELALLCHARA:
                chars.ClearCharacters();
                return null;

            case BuiltinInstructionKind.SWAPCHARA:
                chars.SwapCharacters(checked((int)w.GetInt(0)), checked((int)w.GetInt(1)));
                return null;

            case BuiltinInstructionKind.COPYCHARA:
                chars.CopyCharacter(checked((int)w.GetInt(0)), checked((int)w.GetInt(1)));
                return null;

            case BuiltinInstructionKind.ADDCOPYCHARA:
                for (int i = 0; i < w.Count; i++)
                {
                    chars.AddCopyCharacter(checked((int)w.GetInt(i)));
                }

                return null;

            case BuiltinInstructionKind.PICKUPCHARA:
            {
                Span<long> keep = w.Count <= 32 ? stackalloc long[w.Count] : new long[w.Count];
                for (int i = 0; i < w.Count; i++) keep[i] = w.GetInt(i);
                chars.PickUpCharacters(keep);
                return null;
            }

            case BuiltinInstructionKind.SORTCHARA:
            {
                int slotId = -1;
                long fixedSubValue = -1;
                bool ascending = true;
                if (w.Count >= 1 && w.GetTag(0) == CallArgTag.ByRef)
                {
                    var (sId, _, fixedSub) = w.GetByRef(0);
                    slotId = sId;
                    fixedSubValue = fixedSub;
                    ascending = !w.HasArg(1) || w.GetInt(1, 1L) >= 0;
                }
                else if (w.Count >= 1)
                {
                    ascending = w.GetInt(0, 1L) >= 0;
                }

                if (fixedSubValue >= 0)
                {
                    Span<long> oneSub = [fixedSubValue];
                    chars.SortCharacters(slotId, oneSub, ascending, fixMaster: true);
                }
                else
                {
                    chars.SortCharacters(slotId, default, ascending, fixMaster: true);
                }

                return null;
            }

            case BuiltinInstructionKind.RESET_STAIN:
                chars.ResetStain(checked((int)w.GetInt(0)));
                return null;

            // Array & Bitwise Instructions
            case BuiltinInstructionKind.VARSET:
            {
                var (varSlotId, varOrigin, _) = w.GetByRef(0);
                if (varOrigin is not (VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough))
                {
                    VariableSlotStorage targetSlot = vars.GetSlotOrThrow(varSlotId);
                    if (!targetSlot.IsCharaData && targetSlot.CalcKind == BuiltinCalcKind.None)
                    {
                        if (targetSlot.ValueKind == VariableValueKind.Str)
                        {
                            string fill = w.HasArg(1) ? w.GetStr(1) : string.Empty;
                            int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                            int end = w.HasArg(3) ? (int)w.GetInt(3) : targetSlot.TotalLength;
                            targetSlot.VarSetStr(fill, start, end);
                        }
                        else
                        {
                            long fill = w.HasArg(1) ? w.GetInt(1) : 0L;
                            int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                            int end = w.HasArg(3) ? (int)w.GetInt(3) : targetSlot.TotalLength;
                            targetSlot.VarSetInt(fill, start, end);
                        }

                        return null;
                    }
                }

                if (w.ResolveRefValueKind(0) == VariableValueKind.Str)
                {
                    Span<string> dst = w.ResolveRefStrSpan(0);
                    string fill = w.HasArg(1) ? w.GetStr(1) : string.Empty;
                    int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                    int end = w.HasArg(3) ? (int)w.GetInt(3) : dst.Length;
                    SpanBuiltins.VarSet(dst, fill, start, end);
                }
                else
                {
                    Span<long> dst = w.ResolveRefIntSpan(0);
                    long fill = w.HasArg(1) ? w.GetInt(1) : 0L;
                    int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                    int end = w.HasArg(3) ? (int)w.GetInt(3) : dst.Length;
                    SpanBuiltins.VarSet(dst, fill, start, end);
                }

                return null;
            }

            case BuiltinInstructionKind.CVARSET:
            {
                var (slotId, _, fixedSub) = w.GetByRef(0);
                long subIdx = w.HasArg(1) ? w.GetInt(1) : (fixedSub >= 0 ? fixedSub : 0L);
                int start = w.HasArg(3) ? (int)w.GetInt(3) : 0;
                int end = w.HasArg(4) ? (int)w.GetInt(4) : chars.Count;
                if (w.ResolveRefValueKind(0) == VariableValueKind.Str)
                {
                    chars.CVarSetStr(slotId, [subIdx], w.HasArg(2) ? w.GetStr(2) : string.Empty, start, end);
                }
                else
                {
                    chars.CVarSetInt(slotId, [subIdx], w.HasArg(2) ? w.GetInt(2) : 0L, start, end);
                }

                return null;
            }

            case BuiltinInstructionKind.ARRAYSHIFT:
            {
                int shift = (int)w.GetInt(1);
                if (w.ResolveRefValueKind(0) == VariableValueKind.Str)
                {
                    Span<string> dst = w.ResolveRefStrSpan(0);
                    string def = w.GetStr(2);
                    int start = w.HasArg(3) ? (int)w.GetInt(3) : 0;
                    int num = w.HasArg(4) ? (int)w.GetInt(4) : -1;
                    SpanBuiltins.ArrayShift(dst, shift, def, start, num);
                }
                else
                {
                    Span<long> dst = w.ResolveRefIntSpan(0);
                    long def = w.GetInt(2);
                    int start = w.HasArg(3) ? (int)w.GetInt(3) : 0;
                    int num = w.HasArg(4) ? (int)w.GetInt(4) : -1;
                    SpanBuiltins.ArrayShift(dst, shift, def, start, num);
                }

                return null;
            }

            case BuiltinInstructionKind.ARRAYREMOVE:
            {
                int start = (int)w.GetInt(1);
                int count = (int)w.GetInt(2);
                if (w.ResolveRefValueKind(0) == VariableValueKind.Str)
                {
                    SpanBuiltins.ArrayRemove(w.ResolveRefStrSpan(0), string.Empty, start, count);
                }
                else
                {
                    SpanBuiltins.ArrayRemove(w.ResolveRefIntSpan(0), 0L, start, count);
                }

                return null;
            }

            case BuiltinInstructionKind.ARRAYSORT:
            {
                bool asc = !w.HasArg(1) || w.GetInt(1, 1L) >= 0;
                int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                int count = w.HasArg(3) ? (int)w.GetInt(3) : -1;
                VariableValueKind sortKind = w.ResolveRefValueKind(0);
                if (sortKind == VariableValueKind.Str)
                {
                    SpanBuiltins.ArraySort(w.ResolveRefStrSpan(0), asc, start, count);
                }
                else if (sortKind == VariableValueKind.Real)
                {
                    SpanBuiltins.ArraySortReal(w.ResolveRefIntSpan(0), asc, start, count);
                }
                else
                {
                    SpanBuiltins.ArraySort(w.ResolveRefIntSpan(0), asc, start, count);
                }

                return null;
            }

            case BuiltinInstructionKind.ARRAYCOPY:
            {
                string srcName = w.GetStr(0);
                string dstName = w.GetStr(1);
                CopyNamedArray(engine, frame, srcName, dstName);
                return null;
            }

            case BuiltinInstructionKind.SPLIT:
            {
                string src = w.GetStr(0);
                string delim = w.GetStr(1);
                Span<string> target = w.Count >= 3 && w.GetTag(2) == CallArgTag.ByRef
                    ? w.ResolveRefStrSpan(2)
                    : vars.ResultsSpan;
                int splitCount = EastAsianStringOps.Split(src, delim, target);
                if (w.Count >= 4 && w.GetTag(3) == CallArgTag.ByRef)
                {
                    w.WriteRefScalarInt(3, splitCount);
                }
                else
                {
                    vars.Result = splitCount;
                }

                return null;
            }

            case BuiltinInstructionKind.SETBIT:
            case BuiltinInstructionKind.CLEARBIT:
            case BuiltinInstructionKind.INVERTBIT:
            {
                Span<long> dst = w.ResolveRefIntSpan(0);
                var (_, _, fixedIdx) = w.GetByRef(0);
                int elemIdx = fixedIdx >= 0 && fixedIdx < dst.Length ? fixedIdx : 0;
                for (int i = 1; i < w.Count; i++)
                {
                    long bit = w.GetInt(i);
                    dst[elemIdx] = kind switch
                    {
                        BuiltinInstructionKind.SETBIT => SpanBuiltins.SetBit(dst[elemIdx], bit),
                        BuiltinInstructionKind.CLEARBIT => SpanBuiltins.ClearBit(dst[elemIdx], bit),
                        _ => SpanBuiltins.InvertBit(dst[elemIdx], bit),
                    };
                }

                return null;
            }

            case BuiltinInstructionKind.SWAP:
            {
                if (w.ResolveRefValueKind(0) == VariableValueKind.Str)
                {
                    string a = w.ReadRefScalarStr(0);
                    string b = w.ReadRefScalarStr(1);
                    w.WriteRefScalarStr(0, b);
                    w.WriteRefScalarStr(1, a);
                }
                else
                {
                    Span<long> s0 = w.ResolveRefIntSpan(0);
                    Span<long> s1 = w.ResolveRefIntSpan(1);
                    int i0 = Math.Max(0, w.GetByRef(0).FixedIndex0);
                    int i1 = Math.Max(0, w.GetByRef(1).FixedIndex0);
                    (s0[i0], s1[i1]) = (s1[i1], s0[i0]);
                }

                return null;
            }

            case BuiltinInstructionKind.POWER:
                w.WriteRefScalarInt(0, SpanBuiltins.Power(w.GetInt(1), w.GetInt(2)));
                return null;

            // RNG & Data Reset / Save / Load
            case BuiltinInstructionKind.RANDOMIZE:
                vars.Random.Randomize(w.HasArg(0) ? w.GetInt(0) : Environment.TickCount64);
                return null;

            case BuiltinInstructionKind.DUMPRAND:
                vars.DumpRandToSlot();
                return null;

            case BuiltinInstructionKind.INITRAND:
                vars.InitRandFromSlot();
                return null;

            case BuiltinInstructionKind.RESETDATA:
                vars.ResetNonGlobalVariables();
                return null;

            case BuiltinInstructionKind.RESETGLOBAL:
                vars.ResetGlobalVariables();
                return null;

            case BuiltinInstructionKind.PUTFORM:
                vars.SaveDataText += w.GetStr(0);
                return null;

            case BuiltinInstructionKind.SAVEDATA:
                engine.SaveToSlot(checked((int)w.GetInt(0)), w.GetStr(1));
                return null;

            case BuiltinInstructionKind.LOADDATA:
                engine.SystemFlow.ExecuteLoadData(checked((int)w.GetInt(0)));
                return EngineStepStatus.Running;

            case BuiltinInstructionKind.DELDATA:
                engine.DeleteSaveSlot(checked((int)w.GetInt(0)));
                return null;

            case BuiltinInstructionKind.SAVEGAME:
                engine.SystemFlow.EnterSaveOrLoadDialog(isSave: true, fromOpening: false);
                return EngineStepStatus.Running;

            case BuiltinInstructionKind.LOADGAME:
                engine.SystemFlow.EnterSaveOrLoadDialog(isSave: false, fromOpening: false);
                return EngineStepStatus.Running;

            case BuiltinInstructionKind.SAVEGLOBAL:
                engine.SaveGlobal();
                return null;

            case BuiltinInstructionKind.LOADGLOBAL:
                vars.Result = engine.LoadGlobal() ? 1L : 0L;
                return null;

            // Control Flow & System Flow
            case BuiltinInstructionKind.RESTART:
                frame.ProgramCounter = frame.EntryPc;
                return null;

            case BuiltinInstructionKind.THROW:
                throw new InvalidOperationException(w.HasArg(0) ? w.GetStr(0) : "Script THROW executed.");

            case BuiltinInstructionKind.ASSERT:
                if (engine.Options.UseDebugCommand && w.GetInt(0) == 0L)
                {
                    throw new InvalidOperationException("Script ASSERT failed.");
                }

                return null;

            case BuiltinInstructionKind.BEGIN:
                engine.SystemFlow.BeginPhaseByName(w.GetStr(0), isForceBegin: false);
                return EngineStepStatus.Running;

            case BuiltinInstructionKind.FORCE_BEGIN:
                engine.SystemFlow.BeginPhaseByName(w.GetStr(0), isForceBegin: true);
                return EngineStepStatus.Running;

            case BuiltinInstructionKind.DOTRAIN:
                engine.SystemFlow.StartDoTrain(w.GetInt(0));
                return EngineStepStatus.Running;

            case BuiltinInstructionKind.CALLTRAIN:
                engine.SystemFlow.StartCallTrain(w.GetInt(0));
                return EngineStepStatus.Running;

            case BuiltinInstructionKind.STOPCALLTRAIN:
                engine.SystemFlow.StopCallTrain();
                return null;

            case BuiltinInstructionKind.QUIT:
            case BuiltinInstructionKind.FORCE_QUIT:
                engine.HaltFromSystemQuit(restartRequested: false);
                return EngineStepStatus.Completed;

            case BuiltinInstructionKind.QUIT_AND_RESTART:
            case BuiltinInstructionKind.FORCE_QUIT_AND_RESTART:
                engine.HaltFromSystemQuit(restartRequested: true);
                return EngineStepStatus.Completed;

            // Console State & Statement Forms
            case BuiltinInstructionKind.SKIPDISP:
                engine.IsSkipDisplay = w.GetInt(0) != 0L;
                return null;

            case BuiltinInstructionKind.REDRAW:
                engine.SetRedrawMode((int)w.GetInt(0, 1L));
                return null;

            case BuiltinInstructionKind.BREAKBUTTON:
                engine.AdvanceButtonGeneration();
                return null;

            case BuiltinInstructionKind.STRLEN:
            case BuiltinInstructionKind.STRLENFORM:
                vars.Result = EastAsianStringOps.GetStrlenS(w.GetStr(0), engine.Options.LanguageCodePage);
                return null;

            case BuiltinInstructionKind.STRLENU:
            case BuiltinInstructionKind.STRLENFORMU:
                vars.Result = EastAsianStringOps.GetStrlenSU(w.GetStr(0));
                return null;

            case BuiltinInstructionKind.GETTIME:
            {
                DateTime now = DateTime.Now;
                long packed = now.Year;
                packed = (packed * 100) + now.Month;
                packed = (packed * 100) + now.Day;
                packed = (packed * 100) + now.Hour;
                packed = (packed * 100) + now.Minute;
                packed = (packed * 100) + now.Second;
                packed = (packed * 1000) + now.Millisecond;
                vars.Result = packed;
                vars.Results = now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
                return null;
            }

            case BuiltinInstructionKind.ENCODETOUNI:
            {
                string s = w.GetStr(0);
                Span<long> res = vars.ResultSpan;
                res[0] = s.Length;
                int limit = Math.Min(s.Length, res.Length - 1);
                for (int i = 0; i < limit; i++)
                {
                    res[i + 1] = s[i];
                }

                return null;
            }

            case BuiltinInstructionKind.DT_COLUMN_OPTIONS:
                EvalDataTableInt(engine, DataTableSubOp.ColumnOptions, w);
                return null;


            default:
                return ExecuteBuiltinInstructionExtended(engine, kind, w, vars);
        }
    }
}
