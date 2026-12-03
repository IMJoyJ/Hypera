using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private static EngineStepStatus? ExecuteBuiltinInstructionExtended(
        EmueraEngine engine,
        BuiltinInstructionKind kind,
        CallWindow w,
        VariableStore vars)
    {
        switch (kind)
        {
            // Input & Suspension Statement Forms
            case BuiltinInstructionKind.WAIT:
            case BuiltinInstructionKind.WAITANYKEY:
            case BuiltinInstructionKind.FORCEWAIT:
                return (!engine.IsSkipDisplay || kind == BuiltinInstructionKind.FORCEWAIT) &&
                       engine.IssueAnyKeyWait(canSkipWithMessageSkip: kind != BuiltinInstructionKind.FORCEWAIT)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TWAIT:
                return engine.IssueTimedWait(w.GetInt(0), forceNoSkip: w.GetInt(1) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.AWAIT:
                engine.EmitYieldFrame(Math.Max(1L, w.GetInt(0, 1L)), notifyRedrawFlush: true, DisplayFrameReason.Await);
                return EngineStepStatus.Yielded;

            case BuiltinInstructionKind.INPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.IntValue,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.INPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.StringValue,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEINPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.OneInt,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEINPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.OneString,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TINPUT:
            case BuiltinInstructionKind.TINPUTNF:
                return engine.IssueScriptInput(
                    InputRequestKind.IntValue,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defInt: w.GetInt(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TINPUTNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TINPUTS:
            case BuiltinInstructionKind.TINPUTSNF:
                return engine.IssueScriptInput(
                    InputRequestKind.StringValue,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defStr: w.GetStr(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TINPUTSNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TONEINPUT:
            case BuiltinInstructionKind.TONEINPUTNF:
                return engine.IssueScriptInput(
                    InputRequestKind.OneInt,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defInt: w.GetInt(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TONEINPUTNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TONEINPUTS:
            case BuiltinInstructionKind.TONEINPUTSNF:
                return engine.IssueScriptInput(
                    InputRequestKind.OneString,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defStr: w.GetStr(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TONEINPUTSNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.BINPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.IntValue,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.BINPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.StringValue,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEBINPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.OneInt,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEBINPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.OneString,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.INPUTMOUSEKEY:
                return engine.IssueScriptInput(
                    InputRequestKind.MouseClick,
                    WaitInputFlags.PrimitiveMouseKey | (w.HasArg(0) && w.GetInt(0) > 0 ? WaitInputFlags.HasTimeout : WaitInputFlags.None),
                    timeoutMs: w.HasArg(0) && w.GetInt(0) > 0 ? w.GetInt(0) : null)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.INPUTANY:
                return engine.IssueScriptInput(InputRequestKind.StringValue, WaitInputFlags.AnyValue)
                    ? EngineStepStatus.WaitingInput
                    : null;

            // Extended Console, HTML, Background Image, Tooltip, Persistence & Legacy Display Instructions
            case BuiltinInstructionKind.DEBUGCLEAR:
                if (engine.Options.UseDebugCommand || engine.AlwaysCaptureDebugPrint)
                {
                    engine.ClearDebugLog();
                }

                return null;

            case BuiltinInstructionKind.HTML_PRINT_ISLAND_CLEAR:
                engine.ConsoleBuffer.HtmlPrintIslandClear();
                return null;

            case BuiltinInstructionKind.HTML_TAGSPLIT:
                ExecuteHtmlTagSplit(vars, w);
                return null;

            case BuiltinInstructionKind.PRINT_ABL:
            case BuiltinInstructionKind.PRINT_TALENT:
            case BuiltinInstructionKind.PRINT_MARK:
            case BuiltinInstructionKind.PRINT_EXP:
            case BuiltinInstructionKind.PRINT_PALAM:
                ExecuteLegacyPrintCharaStat(engine, vars, kind, checked((int)w.GetInt(0)));
                return null;

            case BuiltinInstructionKind.PRINT_ITEM:
                ExecutePrintItem(engine, vars);
                return null;

            case BuiltinInstructionKind.PRINT_SHOPITEM:
                ExecutePrintShopItem(engine, vars);
                return null;

            case BuiltinInstructionKind.UPCHECK:
                ExecuteUpCheck(engine, vars);
                return null;

            case BuiltinInstructionKind.CUPCHECK:
                ExecuteCUpCheck(engine, vars, checked((int)w.GetInt(0)));
                return null;

            case BuiltinInstructionKind.SETBGIMAGE:
                ExecuteSetBgImage(engine, w);
                return null;

            case BuiltinInstructionKind.REMOVEBGIMAGE:
                if (w.HasArg(0))
                {
                    engine.ConsoleBuffer.RemoveBackgroundImage(w.GetStr(0));
                }

                return null;

            case BuiltinInstructionKind.CLEARBGIMAGE:
                engine.ConsoleBuffer.ClearBackgroundImages();
                return null;

            case BuiltinInstructionKind.SAVEVAR:
                ExecuteSaveVar(engine, w);
                return null;

            case BuiltinInstructionKind.LOADVAR:
                vars.Result = engine.LoadVarData(w.GetStr(0)) ? 1L : 0L;
                return null;

            case BuiltinInstructionKind.SAVECHARA:
                ExecuteSaveChara(engine, w);
                return null;

            case BuiltinInstructionKind.LOADCHARA:
                vars.Result = engine.LoadCharaData(w.GetStr(0)) ? 1L : 0L;
                return null;

            case BuiltinInstructionKind.TOOLTIP_SETCOLOR:
            case BuiltinInstructionKind.TOOLTIP_SETDELAY:
            case BuiltinInstructionKind.TOOLTIP_SETDURATION:
            case BuiltinInstructionKind.TOOLTIP_SETFONT:
            case BuiltinInstructionKind.TOOLTIP_SETFONTSIZE:
            case BuiltinInstructionKind.TOOLTIP_CUSTOM:
            case BuiltinInstructionKind.TOOLTIP_FORMAT:
            case BuiltinInstructionKind.TOOLTIP_IMG:
                ExecuteTooltipInstruction(engine, kind, w);
                return null;

            case BuiltinInstructionKind.CLEARTEXTBOX:
                engine.TextBoxText = string.Empty;
                return null;

            case BuiltinInstructionKind.FORCEKANA:
                engine.ForceKanaMode = (int)w.GetInt(0);
                return null;

            case BuiltinInstructionKind.SKIPLOG:
                engine.SkipLogEnabled = w.GetInt(0) != 0;
                return null;

            case BuiltinInstructionKind.UPDATECHECK:
                vars.Result = engine.ResolveConfigInt("ForbidUpdateCheck") != 0 ? 4L : 3L;
                return null;

            default:
                return null;
        }
    }
}
