using System.Diagnostics;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;
using SkiaSharp;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    // -------------------------------------------------------------------------
    // Graphics, Memory, HTML_TAGSPLIT, BGImage, Tooltip
    // -------------------------------------------------------------------------

    private static long EvalGraphicsGetTextSize(EmueraEngine engine, VariableStore vars, CallWindow w)
    {
        string text = w.GetStr(0);
        string fontName = w.GetStr(1);
        float fontSize = (float)Math.Max(1L, w.GetInt(2, engine.Options.FontSize));
        FontStyleFlags style = w.HasArg(3) ? (FontStyleFlags)(w.GetInt(3) & 0xF) : FontStyleFlags.Regular;

        SKSize size = engine.Graphics.GetTextSize(text, fontName, fontSize, style);
        long width = (long)Math.Round(size.Width);
        long height = (long)Math.Round(size.Height);
        if (vars.ResultSpan.Length > 1)
        {
            vars.ResultSpan[1] = height;
        }

        return width;
    }

    private static long EvalClearMemory()
    {
        long before;
        long after;
        using (Process p1 = Process.GetCurrentProcess())
        {
            before = p1.WorkingSet64;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using (Process p2 = Process.GetCurrentProcess())
        {
            after = p2.WorkingSet64;
        }

        return Math.Max(0L, before - after);
    }

    private static void ExecuteHtmlTagSplit(VariableStore vars, CallWindow w)
    {
        string html = w.GetStr(0);
        string[] tokens = HtmlPrintEngine.TagSplit(html);

        Span<string> dstArr = w.Count >= 2 && w.GetTag(1) == CallArgTag.ByRef
            ? w.ResolveRefStrSpan(1)
            : vars.ResultsSpan;
        int copyCount = Math.Min(tokens.Length, dstArr.Length);
        for (int i = 0; i < copyCount; i++)
        {
            dstArr[i] = tokens[i];
        }

        if (w.Count >= 3 && w.GetTag(2) == CallArgTag.ByRef)
        {
            w.WriteRefScalarInt(2, tokens.Length);
        }
        else
        {
            vars.Result = tokens.Length;
        }
    }

    private static void ExecuteSetBgImage(EmueraEngine engine, CallWindow w)
    {
        if (!w.HasArg(0))
        {
            return;
        }

        string spriteName = w.GetStr(0);
        int depth = 0;
        float opacity = 1f;

        if (w.HasArg(1))
        {
            if (w.GetTag(1) == CallArgTag.Int)
            {
                depth = (int)w.GetInt(1);
            }
            else if (int.TryParse(w.GetStr(1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedDepth))
            {
                depth = parsedDepth;
            }
        }

        if (w.HasArg(2))
        {
            if (w.GetTag(2) == CallArgTag.Int)
            {
                long rawOp = w.GetInt(2);
                opacity = rawOp > 1 ? rawOp / 255f : rawOp;
            }
            else if (float.TryParse(w.GetStr(2).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedOp))
            {
                opacity = parsedOp > 1f ? parsedOp / 255f : parsedOp;
            }
        }

        engine.ConsoleBuffer.SetBackgroundImage(spriteName, depth, opacity);
    }

    private static void ExecuteTooltipInstruction(EmueraEngine engine, BuiltinInstructionKind kind, CallWindow w)
    {
        TooltipState cur = engine.ConsoleBuffer.Tooltip;
        engine.ConsoleBuffer.Tooltip = kind switch
        {
            BuiltinInstructionKind.TOOLTIP_SETCOLOR => cur with
            {
                ForeColorRgba = Rgb24ToRgba(w.GetInt(0)),
                BackColorRgba = Rgb24ToRgba(w.GetInt(1)),
            },
            BuiltinInstructionKind.TOOLTIP_SETDELAY => cur with { DelayMs = Math.Clamp((int)w.GetInt(0), 0, 32767) },
            BuiltinInstructionKind.TOOLTIP_SETDURATION => cur with { DurationMs = Math.Clamp((int)w.GetInt(0), 0, 32767) },
            BuiltinInstructionKind.TOOLTIP_SETFONT => cur with { FontFamily = w.GetStr(0) },
            BuiltinInstructionKind.TOOLTIP_SETFONTSIZE => cur with { FontSize = Math.Max(1, (int)w.GetInt(0)) },
            BuiltinInstructionKind.TOOLTIP_CUSTOM => cur with { CustomEnabled = w.GetInt(0) != 0 },
            BuiltinInstructionKind.TOOLTIP_FORMAT => cur with { Format = (int)w.GetInt(0) },
            BuiltinInstructionKind.TOOLTIP_IMG => cur with { ImageEnabled = w.GetInt(0) != 0 },
            _ => cur,
        };
    }

    // -------------------------------------------------------------------------
    // SAVEVAR / SAVECHARA Instruction Helpers
    // -------------------------------------------------------------------------

    private static void ExecuteSaveVar(EmueraEngine engine, CallWindow w)
    {
        string name = w.GetStr(0);
        string desc = w.HasArg(1) ? w.GetStr(1) : string.Empty;
        var varNames = new List<string>(Math.Max(0, w.Count - 2));
        for (int i = 2; i < w.Count; i++)
        {
            varNames.Add(w.GetStr(i));
        }

        engine.SaveVarData(name, desc, varNames);
    }

    private static void ExecuteSaveChara(EmueraEngine engine, CallWindow w)
    {
        string name = w.GetStr(0);
        string desc = w.HasArg(1) ? w.GetStr(1) : string.Empty;
        var indices = new List<int>(Math.Max(0, w.Count - 2));
        for (int i = 2; i < w.Count; i++)
        {
            indices.Add(checked((int)w.GetInt(i)));
        }

        engine.SaveCharaData(name, desc, indices);
    }

    // -------------------------------------------------------------------------
    // Legacy Display & Parameter Update Instructions (PRINT_* / UPCHECK / CUPCHECK)
    // -------------------------------------------------------------------------

    private static void ExecuteLegacyPrintCharaStat(EmueraEngine engine, VariableStore vars, BuiltinInstructionKind kind, int charaIdx)
    {
        CharacterStore chars = vars.Characters;
        if ((uint)charaIdx >= (uint)chars.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(charaIdx), $"{kind}: character index {charaIdx} out of range [0..{chars.Count}).");
        }

        (string varName, string nameVarName) = kind switch
        {
            BuiltinInstructionKind.PRINT_ABL => ("ABL", "ABLNAME"),
            BuiltinInstructionKind.PRINT_TALENT => ("TALENT", "TALENTNAME"),
            BuiltinInstructionKind.PRINT_MARK => ("MARK", "MARKNAME"),
            BuiltinInstructionKind.PRINT_EXP => ("EXP", "EXPNAME"),
            _ => ("PALAM", "PALAMNAME"),
        };

        if (!vars.TryResolveExistingSlot(varName, out int valSlotId))
        {
            return;
        }

        ReadOnlySpan<long> values = chars.GetIntSpan(charaIdx, valSlotId);
        ReadOnlySpan<string> names = vars.TryResolveExistingSlot(nameVarName, out int nameSlotId)
            ? vars.GetStrSpan(nameSlotId)
            : [];

        int count = Math.Min(values.Length, names.Length);
        var lineSb = new StringBuilder();
        int perLine = Math.Max(1, engine.Options.PrintCPerLine);
        int col = 0;

        for (int i = 0; i < count; i++)
        {
            string label = names[i];
            long val = values[i];
            if (string.IsNullOrEmpty(label) || val == 0)
            {
                continue;
            }

            if (kind == BuiltinInstructionKind.PRINT_TALENT)
            {
                lineSb.Append('[').Append(label).Append("] ");
            }
            else if (kind == BuiltinInstructionKind.PRINT_MARK)
            {
                lineSb.Append(label).Append(":LV").Append(val).Append(' ');
            }
            else if (kind == BuiltinInstructionKind.PRINT_PALAM)
            {
                long lv = vars.GetPalamLv(val, 15);
                string bar = EastAsianStringOps.BarStr(val, Math.Max(1L, val), 10, vars.ReplaceConfig.BarChar1, vars.ReplaceConfig.BarChar2);
                lineSb.Append(label).Append("Lv").Append(lv).Append(bar).Append(val).Append(' ');
            }
            else
            {
                lineSb.Append(label).Append(':').Append(val).Append(' ');
            }

            col++;
            if (kind != BuiltinInstructionKind.PRINT_TALENT && col >= perLine)
            {
                engine.PrintStyled(lineSb.ToString(), PrintModifierFlags.NewLine);
                lineSb.Clear();
                col = 0;
            }
        }

        if (lineSb.Length > 0)
        {
            engine.PrintStyled(lineSb.ToString(), PrintModifierFlags.NewLine);
        }
    }

    private static void ExecutePrintItem(EmueraEngine engine, VariableStore vars)
    {
        if (!vars.TryResolveExistingSlot("ITEM", out int itemSlot) || !vars.TryResolveExistingSlot("ITEMNAME", out int nameSlot))
        {
            return;
        }

        ReadOnlySpan<long> items = vars.GetIntSpan(itemSlot);
        ReadOnlySpan<string> names = vars.GetStrSpan(nameSlot);
        int count = Math.Min(items.Length, names.Length);
        var sb = new StringBuilder();

        for (int i = 0; i < count; i++)
        {
            if (items[i] <= 0 || string.IsNullOrEmpty(names[i]))
            {
                continue;
            }

            sb.Append(names[i]);
            if (items[i] > 1)
            {
                sb.Append('(').Append(items[i]).Append(')');
            }

            sb.Append(' ');
        }

        engine.PrintStyled(sb.Length > 0 ? sb.ToString() : "なし", PrintModifierFlags.NewLine);
    }

    private static void ExecutePrintShopItem(EmueraEngine engine, VariableStore vars)
    {
        if (!vars.TryResolveExistingSlot("ITEMSALES", out int salesSlot) || !vars.TryResolveExistingSlot("ITEMNAME", out int nameSlot))
        {
            return;
        }

        ReadOnlySpan<long> sales = vars.GetIntSpan(salesSlot);
        ReadOnlySpan<string> names = vars.GetStrSpan(nameSlot);
        ReadOnlySpan<long> prices = vars.TryResolveExistingSlot("ITEMPRICE", out int priceSlot)
            ? vars.GetIntSpan(priceSlot)
            : [];

        int limit = Math.Min(vars.ReplaceConfig.MaxShopItem, Math.Min(sales.Length, names.Length));
        int perLine = Math.Max(1, engine.Options.PrintCPerLine);
        int col = 0;

        for (int i = 0; i < limit; i++)
        {
            if (sales[i] == 0 || string.IsNullOrEmpty(names[i]))
            {
                continue;
            }

            long price = i < prices.Length ? prices[i] : 0L;
            string money = EastAsianStringOps.MoneyStr(price, null, vars.ReplaceConfig.MoneyLabel, vars.ReplaceConfig.MoneyFirst);
            string cell = $"[{i}] {names[i]}({money})";
            engine.PrintButtonColumn(cell, i, rightAlign: false);
            col++;
            if (col >= perLine)
            {
                engine.PrintNewLine();
                col = 0;
            }
        }

        if (col > 0)
        {
            engine.PrintNewLine();
        }
    }

    private static void ExecuteUpCheck(EmueraEngine engine, VariableStore vars)
    {
        int targetIdx = checked((int)vars.Target);
        if ((uint)targetIdx >= (uint)vars.Characters.Count)
        {
            return;
        }

        if (!vars.TryResolveExistingSlot("UP", out int upSlot) ||
            !vars.TryResolveExistingSlot("DOWN", out int downSlot) ||
            !vars.TryResolveExistingSlot("PALAM", out int palamSlot))
        {
            return;
        }

        Span<long> up = vars.GetIntSpan(upSlot);
        Span<long> down = vars.GetIntSpan(downSlot);
        Span<long> palam = vars.Characters.GetIntSpan(targetIdx, palamSlot);
        ReadOnlySpan<string> names = vars.TryResolveExistingSlot("PALAMNAME", out int nameSlot)
            ? vars.GetStrSpan(nameSlot)
            : [];

        int count = Math.Min(palam.Length, Math.Min(up.Length, down.Length));
        for (int i = 0; i < count; i++)
        {
            long u = up[i];
            long d = down[i];
            if (u == 0 && d == 0)
            {
                continue;
            }

            long before = palam[i];
            long after = before + u - d;
            string label = i < names.Length && !string.IsNullOrEmpty(names[i]) ? names[i] : $"PALAM:{i}";
            engine.PrintStyled($"{label} {before}+{u}-{d}={after}", PrintModifierFlags.NewLine);
            palam[i] = after;
            up[i] = 0;
            down[i] = 0;
        }
    }

    private static void ExecuteCUpCheck(EmueraEngine engine, VariableStore vars, int charaIdx)
    {
        if ((uint)charaIdx >= (uint)vars.Characters.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(charaIdx), $"CUPCHECK: character index {charaIdx} out of range [0..{vars.Characters.Count}).");
        }

        if (!vars.TryResolveExistingSlot("CUP", out int cupSlot) ||
            !vars.TryResolveExistingSlot("CDOWN", out int cdownSlot) ||
            !vars.TryResolveExistingSlot("PALAM", out int palamSlot))
        {
            return;
        }

        Span<long> cup = vars.Characters.GetIntSpan(charaIdx, cupSlot);
        Span<long> cdown = vars.Characters.GetIntSpan(charaIdx, cdownSlot);
        Span<long> palam = vars.Characters.GetIntSpan(charaIdx, palamSlot);
        ReadOnlySpan<string> names = vars.TryResolveExistingSlot("PALAMNAME", out int nameSlot)
            ? vars.GetStrSpan(nameSlot)
            : [];

        int count = Math.Min(palam.Length, Math.Min(cup.Length, cdown.Length));
        for (int i = 0; i < count; i++)
        {
            long u = cup[i];
            long d = cdown[i];
            if (u == 0 && d == 0)
            {
                continue;
            }

            long before = palam[i];
            long after = before + u - d;
            string label = i < names.Length && !string.IsNullOrEmpty(names[i]) ? names[i] : $"PALAM:{i}";
            engine.PrintStyled($"{label} {before}+{u}-{d}={after}", PrintModifierFlags.NewLine);
            palam[i] = after;
            cup[i] = 0;
            cdown[i] = 0;
        }
    }

    // -------------------------------------------------------------------------
    // EE SQLite Extension Family (SQL_*)
    // -------------------------------------------------------------------------

    private static long EvalSqliteInt(EmueraEngine engine, BuiltinMethodKind kind, CallWindow w)
    {
        SqliteStore store = engine.GetOrCreateSqliteStore();

        return kind switch
        {
            BuiltinMethodKind.SQL_CONNECTION_OPEN => store.OpenDefaultConnection(w.GetStr(0)),
            BuiltinMethodKind.SQL_CONNECT => store.Connect(w.GetStr(0), w.HasArg(1) ? w.GetStr(1) : null),
            BuiltinMethodKind.SQL_CLOSE or BuiltinMethodKind.SQL_DISCONNECT =>
                store.CloseConnection(w.HasArg(0) ? w.GetStr(0) : null),
            BuiltinMethodKind.SQL_EXECUTE_NONQUERY => w.Count >= 2
                ? store.ExecuteNonQuery(w.GetStr(0), w.GetStr(1), ReadOnlySpan<object?>.Empty)
                : store.ExecuteNonQueryDefault(w.GetStr(0)),
            BuiltinMethodKind.SQL_EXECUTE_READER => w.GetTag(0) == CallArgTag.Str
                ? store.ExecuteReader(w.GetStr(0), w.GetStr(1), ReadOnlySpan<object?>.Empty)
                : store.ExecuteReaderLegacy(w.GetInt(0), w.GetStr(1)),
            BuiltinMethodKind.SQL_EXECUTE_SCALAR_LONG => w.Count >= 2
                ? store.ExecuteScalarLong(w.GetStr(0), w.GetStr(1), ReadOnlySpan<object?>.Empty)
                : store.ExecuteScalarLongDefault(w.GetStr(0)),
            BuiltinMethodKind.SQL_P_EXECUTE_NONQUERY =>
                store.ExecuteNonQuery(w.GetStr(0), w.GetStr(1), ExtractSqlParameters(w, 2)),
            BuiltinMethodKind.SQL_P_EXECUTE_READER =>
                store.ExecuteReader(w.GetStr(0), w.GetStr(1), ExtractSqlParameters(w, 2)),
            BuiltinMethodKind.SQL_P_EXECUTE_SCALAR_LONG =>
                store.ExecuteScalarLong(w.GetStr(0), w.GetStr(1), ExtractSqlParameters(w, 2)),
            BuiltinMethodKind.SQL_READER_READ => store.ReaderRead(w.GetInt(0)),
            BuiltinMethodKind.SQL_READER_GET_LONG => store.ReaderGetLong(w.GetInt(0), w.GetInt(1)),
            BuiltinMethodKind.SQL_READER_IS_NULL or BuiltinMethodKind.SQL_READER_ISNULL =>
                store.ReaderIsNull(w.GetInt(0), w.GetInt(1)),
            BuiltinMethodKind.SQL_READER_CLOSE => store.ReaderClose(w.GetInt(0)),
            BuiltinMethodKind.SQL_IMPORT_MAP_XML => store.ImportMapXml(w.GetStr(0), w.GetStr(1), w.GetStr(2)),
            _ => 0L,
        };
    }

    private static string EvalSqliteStr(EmueraEngine engine, BuiltinMethodKind kind, CallWindow w)
    {
        SqliteStore store = engine.GetOrCreateSqliteStore();

        return kind switch
        {
            BuiltinMethodKind.SQL_EXECUTE_SCALAR_STRING => w.Count >= 2
                ? store.ExecuteScalarString(w.GetStr(0), w.GetStr(1), ReadOnlySpan<object?>.Empty)
                : store.ExecuteScalarStringDefault(w.GetStr(0)),
            BuiltinMethodKind.SQL_P_EXECUTE_SCALAR_STRING =>
                store.ExecuteScalarString(w.GetStr(0), w.GetStr(1), ExtractSqlParameters(w, 2)),
            BuiltinMethodKind.SQL_READER_GET_STRING => store.ReaderGetString(w.GetInt(0), w.GetInt(1)),
            _ => string.Empty,
        };
    }

    private static object?[] ExtractSqlParameters(CallWindow w, int startIndex)
    {
        int paramCount = Math.Max(0, w.Count - startIndex);
        if (paramCount == 0)
        {
            return [];
        }

        object?[] values = new object?[paramCount];
        for (int i = 0; i < paramCount; i++)
        {
            int argIdx = startIndex + i;
            values[i] = w.GetTag(argIdx) switch
            {
                CallArgTag.Str => w.GetStr(argIdx),
                CallArgTag.Int => w.GetInt(argIdx),
                CallArgTag.ByRef => w.GetAnyAsKeyString(argIdx),
                _ => null,
            };
        }

        return values;
    }
}
