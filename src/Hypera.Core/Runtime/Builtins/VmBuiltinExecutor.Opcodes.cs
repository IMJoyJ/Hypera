using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    // -------------------------------------------------------------------------
    // Console & Rich Layout Opcodes (0x00C0..0x00D1)
    // -------------------------------------------------------------------------

    public static bool ExecuteConsoleOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var flags = (PrintModifierFlags)insn.Aux;
        bool isPrintOpcode = insn.Op is OpCode.Print or OpCode.PrintLine or OpCode.PrintWait or OpCode.PrintSingle or OpCode.PrintColumn;
        if (isPrintOpcode && (flags & PrintModifierFlags.DebugOnly) != 0)
        {
            frame.PassiveDebugGuardEndPc = -1;
            if ((engine.Options.UseDebugCommand || engine.AlwaysCaptureDebugPrint) &&
                insn.Op is OpCode.Print or OpCode.PrintLine)
            {
                string[] dbgRegs = frame.StrRegisters;
                string dbgText = insn.A < dbgRegs.Length ? (dbgRegs[insn.A] ?? string.Empty) : string.Empty;
                bool dbgNewLine = insn.Op == OpCode.PrintLine || (flags & PrintModifierFlags.NewLine) != 0;
                engine.AppendDebugLog(dbgText, dbgNewLine);
            }

            return false;
        }

        if (engine.IsSkipDisplay && insn.Op is not (OpCode.SetColor or OpCode.SetBgColor or OpCode.SetStyle or OpCode.SetAlignment or OpCode.SetFont))
        {
            return false;
        }

        string[] strRegs = frame.StrRegisters;
        long[] intRegs = frame.IntRegisters;

        switch (insn.Op)
        {
            case OpCode.Print:
            {
                string text = insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
                engine.PrintStyled(text, flags);
                bool noNewLineWait = (flags & PrintModifierFlags.NoNewLineWait) != 0;
                return (flags & (PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait)) != 0
                    && engine.IssueAnyKeyWait(canSkipWithMessageSkip: true, flushPendingLine: !noNewLineWait);
            }

            case OpCode.PrintLine:
            {
                string text = insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
                engine.PrintStyled(text, flags | PrintModifierFlags.NewLine);
                return false;
            }

            case OpCode.PrintWait:
            {
                string text = insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
                bool noNewLineWait = (flags & PrintModifierFlags.NoNewLineWait) != 0;
                PrintModifierFlags eff = noNewLineWait
                    ? (flags | PrintModifierFlags.WaitInput)
                    : (flags | PrintModifierFlags.NewLine | PrintModifierFlags.WaitInput);
                engine.PrintStyled(text, eff);
                return engine.IssueAnyKeyWait(canSkipWithMessageSkip: true, flushPendingLine: !noNewLineWait);
            }

            case OpCode.PrintSingle:
            {
                string text = insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
                engine.PrintStyled(text, flags | PrintModifierFlags.SingleLine | PrintModifierFlags.NewLine);
                return false;
            }

            case OpCode.PrintColumn:
            {
                string text = insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
                bool rightAlign = (flags & PrintModifierFlags.LeftAlignColumn) == 0;
                engine.PrintColumnCell(text, rightAlign, flags);
                return false;
            }

            case OpCode.PrintButton:
            {
                string label = (strRegs[insn.A] ?? string.Empty).Replace("\n", string.Empty, StringComparison.Ordinal);
                bool isStrButton = (insn.Aux & 0x8000) != 0;
                if (isStrButton)
                {
                    engine.PrintButtonSpan(label, isInt: false, intVal: 0L, strVal: strRegs[insn.B] ?? string.Empty);
                }
                else
                {
                    engine.PrintButtonSpan(label, isInt: true, intVal: intRegs[insn.B], strVal: null);
                }

                return false;
            }

            case OpCode.PrintBar:
            {
                VariableStore vars = engine.RequireVariableStore();
                string bar = EastAsianStringOps.BarStr(
                    intRegs[insn.A],
                    intRegs[insn.B],
                    intRegs[insn.C],
                    vars.ReplaceConfig.BarChar1,
                    vars.ReplaceConfig.BarChar2);
                engine.PrintStyled(bar, flags);
                return false;
            }

            case OpCode.DrawLine:
            {
                string? custom = insn.Aux != 0 && insn.A < strRegs.Length ? strRegs[insn.A] : null;
                engine.PrintDrawLine(custom);
                return false;
            }

            case OpCode.ClearLine:
                engine.ClearLines(insn.A < intRegs.Length ? (int)Math.Max(0, intRegs[insn.A]) : Math.Max(0, insn.Immediate));
                return false;

            case OpCode.ReuseLastLine:
            {
                string text = insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
                engine.ReuseLastLine(text);
                return false;
            }

            case OpCode.HtmlPrint:
            {
                string html = insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
                bool isIsland = (flags & PrintModifierFlags.HtmlIsland) != 0;
                bool noNewLine = (flags & PrintModifierFlags.HtmlNoNewLine) != 0;
                engine.PrintHtml(html, isIsland, noNewLine);
                return false;
            }

            case OpCode.PrintImg:
            {
                string resName = strRegs[insn.A] ?? string.Empty;
                int w = insn.B < intRegs.Length ? (int)intRegs[insn.B] : engine.Options.FontSize;
                int h = insn.C < intRegs.Length ? (int)intRegs[insn.C] : engine.Options.FontSize;
                int y = insn.D < intRegs.Length ? (int)intRegs[insn.D] : 0;
                engine.AppendDisplayOperation(new DisplayOperation(DisplayOperationKind.DrawSprite, new LogicalRect(0, y, w, h), ResourceKey: resName));
                return false;
            }

            case OpCode.PrintShape:
            {
                int x = insn.A < intRegs.Length ? (int)intRegs[insn.A] : 0;
                int y = insn.B < intRegs.Length ? (int)intRegs[insn.B] : 0;
                int w = insn.C < intRegs.Length ? (int)intRegs[insn.C] : 0;
                int h = insn.D < intRegs.Length ? (int)intRegs[insn.D] : 0;
                engine.AppendDisplayOperation(new DisplayOperation(DisplayOperationKind.DrawShape, new LogicalRect(x, y, w, h), ColorRgba: engine.CurrentForeColorRgba));
                return false;
            }

            case OpCode.SetColor:
                if (insn.Aux == 0xFFFF)
                {
                    engine.ResetForeColor();
                }
                else
                {
                    engine.SetForeColorRgb24(intRegs[insn.A]);
                }

                return false;

            case OpCode.SetBgColor:
                if (insn.Aux == 0xFFFF)
                {
                    engine.ResetBackColor();
                }
                else
                {
                    engine.SetBackColorRgb24(intRegs[insn.A]);
                }

                return false;

            case OpCode.SetStyle:
                engine.CurrentFontStyle = insn.Aux == 0xFFFF ? 0 : (int)intRegs[insn.A];
                return false;

            case OpCode.SetAlignment:
            {
                string align = insn.A < strRegs.Length ? (strRegs[insn.A] ?? "LEFT") : "LEFT";
                engine.SetTextAlignment(align);
                return false;
            }

            case OpCode.SetFont:
            {
                string fontName = insn.Aux == 0xFFFF || insn.A >= strRegs.Length || string.IsNullOrEmpty(strRegs[insn.A])
                    ? engine.Options.FontName
                    : strRegs[insn.A];
                if (!string.IsNullOrWhiteSpace(fontName) && !engine.Fonts.HasFont(fontName))
                {
                    engine.RecordDiagnostic(
                        "FONT",
                        $"SETFONT requested unregistered font '{fontName}' (custom aliases: {string.Join(", ", engine.Fonts.CustomFamilyNames)})",
                        dedupeKey: $"SETFONT:{fontName.Trim()}");
                }

                engine.CurrentFontName = fontName;
                return false;
            }
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // Dedicated Graphics / Sprite / CBG Opcodes (0x00E0..0x00EC)
    // -------------------------------------------------------------------------

    public static void ExecuteGraphicsOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        long[] ir = frame.IntRegisters;
        string[] sr = frame.StrRegisters;

        switch (insn.Op)
        {
            case OpCode.GraphicsCreate:
                ir[insn.A] = engine.Graphics.Create((int)ir[insn.B], (int)ir[insn.C], (int)ir[insn.D]) ? 1L : 0L;
                break;

            case OpCode.GraphicsDispose:
                ir[insn.A] = engine.Graphics.DisposeSurface((int)ir[insn.B]) ? 1L : 0L;
                break;

            case OpCode.GraphicsClear:
                ir[insn.A] = engine.Graphics.Clear((int)ir[insn.B], (uint)ir[insn.C]) ? 1L : 0L;
                break;

            case OpCode.SpriteDispose:
                ir[insn.A] = engine.Sprites.DisposeSprite(sr[insn.B] ?? string.Empty) ? 1L : 0L;
                break;

            case OpCode.CbgSetGraphics:
                engine.ConsoleBuffer.CbgSetGraphics((int)ir[insn.B], (int)ir[insn.C], (int)ir[insn.D], insn.Immediate);
                if (insn.A < ir.Length) ir[insn.A] = 1L;
                break;

            case OpCode.CbgSetButtonMap:
                engine.ConsoleBuffer.CbgSetButtonMap((int)ir[insn.B]);
                if (insn.A < ir.Length) ir[insn.A] = 1L;
                break;

            case OpCode.CbgSetSprite:
                engine.ConsoleBuffer.CbgSetSprite(sr[insn.B] ?? string.Empty, (int)ir[insn.C], (int)ir[insn.D], insn.Immediate);
                if (insn.A < ir.Length) ir[insn.A] = 1L;
                break;

            case OpCode.CbgClear:
                engine.ConsoleBuffer.CbgClear();
                if (insn.A < ir.Length) ir[insn.A] = 1L;
                break;
        }
    }

    // -------------------------------------------------------------------------
    // Extended Subsystem Opcodes: DataTableOp / XmlOp / MapOp / AudioOp
    // -------------------------------------------------------------------------

    public static void ExecuteDataTableOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var subOp = (DataTableSubOp)(insn.Immediate != 0 ? insn.Immediate : insn.Aux);
        var w = new CallWindow(engine, frame, insn);
        if (subOp == DataTableSubOp.ToXml)
        {
            frame.StrRegisters[insn.A] = EvalDataTableToXml(engine, w);
        }
        else if (subOp == DataTableSubOp.CellGets)
        {
            frame.StrRegisters[insn.A] = EvalDataTableCellGets(engine, w);
        }
        else
        {
            long res = EvalDataTableInt(engine, subOp, w);
            if (insn.A < frame.IntRegisters.Length)
            {
                frame.IntRegisters[insn.A] = res;
            }
        }
    }

    public static void ExecuteXmlOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var subOp = (XmlSubOp)(insn.Immediate != 0 ? insn.Immediate : insn.Aux);
        var w = new CallWindow(engine, frame, insn);
        if (subOp == XmlSubOp.ToStr)
        {
            frame.StrRegisters[insn.A] = engine.RequireVariableStore().Xmls.ToStr(w.GetAnyAsKeyString(0));
        }
        else
        {
            frame.IntRegisters[insn.A] = EvalXmlInt(engine, subOp, w);
        }
    }

    public static void ExecuteMapOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var subOp = (MapSubOp)(insn.Immediate != 0 ? insn.Immediate : insn.Aux);
        var w = new CallWindow(engine, frame, insn);
        if (subOp is MapSubOp.Get or MapSubOp.GetKeys or MapSubOp.ToXml)
        {
            frame.StrRegisters[insn.A] = EvalMapStr(engine, subOp, w);
        }
        else
        {
            frame.IntRegisters[insn.A] = EvalMapInt(engine, subOp, w);
        }
    }

    public static void ExecuteAudioOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var subOp = (AudioSubOp)(insn.Immediate != 0 ? insn.Immediate : insn.Aux);
        var w = new CallWindow(engine, frame, insn);
        switch (subOp)
        {
            case AudioSubOp.PlaySound:
            {
                string path = w.GetStr(0);
                int repeatCount = w.HasArg(1) ? (int)w.GetInt(1, 1) : 1;
                int ch = w.HasArg(2) ? Math.Clamp((int)w.GetInt(2), 0, 9) : 0;
                engine.Audio.PlaySoundEffect(ch, path, loop: repeatCount <= 0 || repeatCount > 1);
                break;
            }
            case AudioSubOp.StopSound:
                if (w.HasArg(0))
                {
                    int ch = (int)w.GetInt(0);
                    if (ch >= 0 && ch < 10) engine.Audio.StopSoundEffect(ch);
                    else engine.Audio.StopAllSoundEffects();
                }
                else
                {
                    engine.Audio.StopAllSoundEffects();
                }

                break;
            case AudioSubOp.PlayBgm:
                engine.Audio.PlayBgm(w.GetStr(0), loop: true);
                break;
            case AudioSubOp.StopBgm:
                engine.Audio.StopBgm();
                break;
            case AudioSubOp.SetSoundVolume:
            {
                int vol = (int)w.GetInt(0);
                for (int ch = 0; ch < 10; ch++)
                {
                    engine.Audio.SetSoundEffectVolume(ch, vol);
                }

                break;
            }
            case AudioSubOp.SetBgmVolume:
                engine.Audio.SetBgmVolume((int)w.GetInt(0));
                break;
        }
    }
}
