using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    // -------------------------------------------------------------------------
    // Console Output & Display Helpers
    // -------------------------------------------------------------------------

    public void RegisterButtonDescriptor(string text, bool isInt, long intValue, string? strValue = null, LogicalRect bounds = default)
    {
        _currentCycleButtons.Add(new ButtonDescriptor(
            _buttonGeneration,
            text,
            isInt,
            intValue,
            strValue,
            bounds,
            Options.FocusColorRgba));
    }

    internal void PrintStyled(string text, PrintModifierFlags flags)
    {
        uint color = (flags & PrintModifierFlags.DefaultColor) != 0 ? Options.ForeColorRgba : CurrentForeColorRgba;
        string projected = (flags & PrintModifierFlags.ForceKana) != 0
            ? ForceKanaMode switch
            {
                1 => EastAsianStringOps.ToKatakana(text),
                2 => EastAsianStringOps.ToHiragana(text, widenHalfwidth: false),
                3 => EastAsianStringOps.ToHalf(EastAsianStringOps.ToKatakana(text)),
                _ => text,
            }
            : text;

        bool isSingleLine = (flags & PrintModifierFlags.SingleLine) != 0;
        if (isSingleLine)
        {
            // Match EmueraConsole.PrintSingleLine: empty string is a no-op; non-empty flushes pending line first.
            if (string.IsNullOrEmpty(projected))
            {
                return;
            }

            FlushPendingLine();
        }

        bool useDefaultColor = (flags & PrintModifierFlags.DefaultColor) != 0;
        bool isPlainText = (flags & PrintModifierFlags.PlainText) != 0;

        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            projected,
            color,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);

        if (isPlainText)
        {
            ConsoleBuffer.PrintPlain(projected, useDefaultColor: useDefaultColor);
        }
        else
        {
            ConsoleBuffer.Print(projected, useDefaultColor: useDefaultColor);
        }

        if (isSingleLine)
        {
            PrintNewLine(noWrap: true);
        }
        else if ((flags & PrintModifierFlags.NewLine) != 0)
        {
            PrintNewLine();
        }
    }

    internal void PrintColumnCell(string text, bool rightAlign, PrintModifierFlags flags)
    {
        // Match EmueraConsole.CreateTypeCString: PRINTC right-pads to PrintCLength, PRINTLC left-pads to PrintCLength + 1.
        int widthCols = rightAlign
            ? Math.Max(1, Options.PrintCLength)
            : Math.Max(1, Options.PrintCLength) + 1;
        int textBytes = EastAsianStringOps.GetStrlenS(text, Options.LanguageCodePage);
        int pad = Math.Max(0, widthCols - textBytes);
        bool useDefaultColor = (flags & PrintModifierFlags.DefaultColor) != 0;
        bool isPlainText = (flags & PrintModifierFlags.PlainText) != 0;
        string projected = (flags & PrintModifierFlags.ForceKana) != 0
            ? ForceKanaMode switch
            {
                1 => EastAsianStringOps.ToKatakana(text),
                2 => EastAsianStringOps.ToHiragana(text, widenHalfwidth: false),
                3 => EastAsianStringOps.ToHalf(EastAsianStringOps.ToKatakana(text)),
                _ => text,
            }
            : text;

        if (isPlainText)
        {
            string padded = rightAlign ? new string(' ', pad) + projected : projected + new string(' ', pad);
            PrintStyled(padded, flags);
            return;
        }

        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        if (rightAlign && pad > 0)
        {
            ConsoleBuffer.PrintPlain(new string(' ', pad), useDefaultColor: useDefaultColor);
        }

        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            projected,
            useDefaultColor ? Options.ForeColorRgba : CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.PrintAutoButtonCell(projected, useDefaultColor: useDefaultColor);

        if (!rightAlign && pad > 0)
        {
            ConsoleBuffer.PrintPlain(new string(' ', pad), useDefaultColor: useDefaultColor);
        }

        if ((flags & PrintModifierFlags.NewLine) != 0)
        {
            PrintNewLine();
        }
    }

    internal void PrintButtonSpan(string label, bool isInt, long intVal, string? strVal)
    {
        RegisterButtonDescriptor(label, isInt, intVal, strVal);
        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintButtonSpan,
            default,
            label,
            CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize,
            ButtonGeneration: _buttonGeneration,
            ButtonIntValue: isInt ? intVal : null,
            ButtonStrValue: isInt ? null : (strVal ?? string.Empty)));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        ConsoleBuffer.PrintButton(label, isInt ? intVal.ToString(CultureInfo.InvariantCulture) : (strVal ?? string.Empty));
    }

    internal void PrintButtonLine(string label, long intVal)
    {
        PrintButtonSpan(label, isInt: true, intVal, null);
        PrintNewLine();
    }

    internal void PrintButtonColumn(string label, long intVal, bool rightAlign)
    {
        int widthCols = Math.Max(1, Options.PrintCLength);
        int textBytes = EastAsianStringOps.GetStrlenS(label, Options.LanguageCodePage);
        int pad = Math.Max(0, widthCols - textBytes);
        if (rightAlign && pad > 0)
        {
            PrintStyled(new string(' ', pad), PrintModifierFlags.PlainText);
        }

        PrintButtonSpan(label, isInt: true, intVal, null);
        if (!rightAlign && pad > 0)
        {
            PrintStyled(new string(' ', pad), PrintModifierFlags.PlainText);
        }
    }

    internal void PrintTextLine(string text) => PrintStyled(text, PrintModifierFlags.NewLine);

    internal void PrintSingleLine(string text, bool isTemporary = false)
    {
        FlushPendingLine();

        if (!string.IsNullOrEmpty(text))
        {
            RecordDisplayOperation(new DisplayOperation(
                DisplayOperationKind.PrintTextSpan,
                default,
                text,
                Options.ForeColorRgba,
                CurrentFontName,
                Options.FontSize));
            ConsoleBuffer.CurrentFontFamily = CurrentFontName;
            ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
            ConsoleBuffer.PrintPlain(text, useDefaultColor: true);
        }

        PrintNewLine(noWrap: true, isTemporary: isTemporary);
    }

    internal void PrintNewLine(bool noWrap = false, bool isTemporary = false)
    {
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.NewLine, default));
        ConsoleBuffer.NewLine(noWrap, isTemporary);
        SyncLineCount();
    }

    /// <summary>
    /// Mirrors Emuera's <c>EmueraConsole.PrintFlush(false)</c>: commits the current pending line if non-empty,
    /// and does nothing when the pending buffer is already empty.
    /// </summary>
    internal void FlushPendingLine()
    {
        if (ConsoleBuffer.HasPendingLine)
        {
            PrintNewLine();
        }
    }

    internal string BuildLineString(string? customPattern = null, string? fontName = null)
    {
        string unit = string.IsNullOrEmpty(customPattern) ? (FastVariables?.ReplaceConfig.DrawLineString ?? "-") : customPattern;
        if (string.IsNullOrEmpty(unit))
        {
            unit = "-";
        }

        float unitPx = Glyphs.MeasureTextWidth(
            unit,
            Options.FontSize,
            fontName ?? CurrentFontName,
            FontStyleFlags.Regular);

        int repeatCount;
        if (unitPx > 0.5f)
        {
            repeatCount = Math.Max(1, (int)MathF.Floor(Viewport.LogicalWidth / unitPx));
        }
        else
        {
            int cols = Math.Max(1, Viewport.LogicalWidth / Math.Max(1, Options.FontSize / 2));
            int unitWidth = Math.Max(1, EastAsianStringOps.GetStrlenS(unit, Options.LanguageCodePage));
            repeatCount = Math.Max(1, cols / unitWidth);
        }

        var sb = new StringBuilder(repeatCount * unit.Length);
        for (int i = 0; i < repeatCount; i++)
        {
            sb.Append(unit);
        }

        return sb.ToString();
    }

    internal void PrintDrawLine(string? customPattern = null)
    {
        FlushPendingLine();
        string line = BuildLineString(customPattern);
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.DrawLineRule, default, line, CurrentForeColorRgba, CurrentFontName, Options.FontSize));
        FontStyleFlags prevStyle = ConsoleBuffer.FontStyle;
        string prevFont = ConsoleBuffer.CurrentFontFamily;
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = FontStyleFlags.Regular;
        ConsoleBuffer.PrintPlain(line);
        ConsoleBuffer.NewLine(noWrap: true);
        ConsoleBuffer.FontStyle = prevStyle;
        ConsoleBuffer.CurrentFontFamily = prevFont;
        SyncLineCount();
    }

    internal void ClearLines(int logicalCount)
    {
        if (logicalCount <= 0)
        {
            return;
        }

        ConsoleBuffer.ClearLine(logicalCount);
        SyncLineCount();
    }

    internal void ReuseLastLine(string replacement)
    {
        // Match Emuera REUSELASTLINE -> PrintTemporaryLine -> PrintSingleLine(str, temporary: true).
        if (string.IsNullOrEmpty(replacement))
        {
            return;
        }

        FlushPendingLine();
        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            replacement,
            CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        ConsoleBuffer.Print(replacement, useDefaultColor: false);
        PrintNewLine(noWrap: true, isTemporary: true);
    }

    internal void PrintHtml(string html, bool isIsland, bool noNewLine)
    {
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        string plainText;
        if (isIsland)
        {
            ConsoleBuffer.HtmlPrintIsland(html);
            plainText = HtmlPrintEngine.ToPlainText(html);
        }
        else if (noNewLine)
        {
            ConsoleBuffer.HtmlPrint(html, noWrap: false, noNewLine: true);
            plainText = HtmlPrintEngine.ToPlainText(html);
        }
        else
        {
            FlushPendingLine();
            ConsoleBuffer.HtmlPrint(html, noWrap: false, noNewLine: false);
            SyncLineCount();
            plainText = ConsoleBuffer.LastCommittedPlainText;
        }

        // Also register any <button value='...'> elements parsed from HTML into current button generation!
        ExtractHtmlButtons(html);
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.PrintTextSpan, default, plainText, CurrentForeColorRgba, CurrentFontName, Options.FontSize));
        if (!noNewLine && !isIsland)
        {
            RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.NewLine, default));
        }
    }

    internal void SetForeColorRgb24(long rgb)
    {
        CurrentForeColorRgba = (((uint)(rgb & 0xFF_FFFF)) << 8) | 0xFFu;
        ConsoleBuffer.CurrentForeColorRgba = CurrentForeColorRgba;
    }

    internal void ResetForeColor()
    {
        CurrentForeColorRgba = Options.ForeColorRgba;
        ConsoleBuffer.CurrentForeColorRgba = CurrentForeColorRgba;
    }

    internal void SetBackColorRgb24(long rgb)
    {
        CurrentBackColorRgba = (((uint)(rgb & 0xFF_FFFF)) << 8) | 0xFFu;
        ConsoleBuffer.CurrentBackColorRgba = CurrentBackColorRgba;
    }

    internal void ResetBackColor()
    {
        CurrentBackColorRgba = Options.BackColorRgba;
        ConsoleBuffer.CurrentBackColorRgba = CurrentBackColorRgba;
    }

    internal void SetTextAlignment(string align)
    {
        switch (align.Trim().ToUpperInvariant())
        {
            case "CENTER":
                CurrentAlignmentName = "CENTER";
                ConsoleBuffer.Alignment = TextAlignment.Center;
                break;
            case "RIGHT":
                CurrentAlignmentName = "RIGHT";
                ConsoleBuffer.Alignment = TextAlignment.Right;
                break;
            default:
                CurrentAlignmentName = "LEFT";
                ConsoleBuffer.Alignment = TextAlignment.Left;
                break;
        }
    }

    internal bool CheckSoundExists(string relativeSoundPath)
    {
        if (string.IsNullOrWhiteSpace(relativeSoundPath)) return false;
        string normalized = VfsPathNormalizer.Normalize(relativeSoundPath);
        return FileSystem.FileExists(normalized) || FileSystem.FileExists("sound/" + normalized);
    }

    private void ExtractHtmlButtons(string html)
    {
        ReadOnlySpan<char> span = html.AsSpan();
        int idx = span.IndexOf("<button", StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            int tagEnd = span[idx..].IndexOf('>');
            if (tagEnd < 0) break;
            ReadOnlySpan<char> tag = span.Slice(idx, tagEnd + 1);
            int valPos = tag.IndexOf("value", StringComparison.OrdinalIgnoreCase);
            if (valPos >= 0)
            {
                int eq = tag[valPos..].IndexOf('=');
                if (eq >= 0)
                {
                    ReadOnlySpan<char> afterEq = tag[(valPos + eq + 1)..].TrimStart();
                    if (!afterEq.IsEmpty && (afterEq[0] is '\'' or '"'))
                    {
                        char q = afterEq[0];
                        int closeQ = afterEq[1..].IndexOf(q);
                        if (closeQ >= 0)
                        {
                            string valStr = afterEq.Slice(1, closeQ).ToString();
                            if (long.TryParse(valStr, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long intBtn))
                            {
                                RegisterButtonDescriptor(valStr, isInt: true, intBtn, valStr);
                            }
                            else
                            {
                                RegisterButtonDescriptor(valStr, isInt: false, 0L, valStr);
                            }
                        }
                    }
                }
            }

            span = span[(idx + tagEnd + 1)..];
            idx = span.IndexOf("<button", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SyncLineCount()
    {
        if (FastVariables is not null)
        {
            FastVariables.ContextLineCount = ConsoleBuffer.LineCount;
        }
    }
}
