using System.Globalization;
using System.Text;

namespace Hypera.Rendering;

public static partial class HtmlPrintEngine
{
    /// <summary>
    /// Parses Emuera HTML markup into one or more laid-out physical <see cref="ConsoleLine"/>s.
    /// </summary>
    public static IReadOnlyList<ConsoleLine> ParseToLines(
        string html,
        long logicalLineId,
        int maxWidth,
        long buttonGeneration,
        HtmlParseStyle baseStyle,
        GlyphMeasurer measurer,
        SpriteRegistry? sprites = null,
        bool noWrapOverride = false,
        int structuralDepth = 0)
    {
        ArgumentNullException.ThrowIfNull(measurer);
        html ??= string.Empty;

        var fontStack = new Stack<(string Family, uint Color, uint FocusColor)>();
        fontStack.Push((baseStyle.FontFamily, baseStyle.ForeColorRgba, baseStyle.FocusColorRgba));

        int boldDepth = (baseStyle.FontStyle & FontStyleFlags.Bold) != 0 ? 1 : 0;
        int italicDepth = (baseStyle.FontStyle & FontStyleFlags.Italic) != 0 ? 1 : 0;
        int underlineDepth = (baseStyle.FontStyle & FontStyleFlags.Underline) != 0 ? 1 : 0;
        int strikeDepth = (baseStyle.FontStyle & FontStyleFlags.Strikeout) != 0 ? 1 : 0;

        HtmlButtonContext? currentButton = null;
        TextAlignment alignment = baseStyle.Alignment;
        bool noWrap = noWrapOverride;

        int effectiveLineHeight = measurer.GetEffectiveLineHeight(
            baseStyle.FontFamily,
            baseStyle.FontSize,
            baseStyle.LineHeight,
            baseStyle.SamplingMode);

        var lines = new List<ConsoleLine>();
        var currentParts = new List<ConsoleRenderPart>();
        var currentPlain = new StringBuilder();
        float cursorX = 0f;
        float lineMaxRight = 0f;
        bool firstPhysicalLine = true;

        void FlushCurrentLine(bool forceEmpty = false)
        {
            if (!forceEmpty && currentParts.Count == 0 && !firstPhysicalLine)
            {
                return;
            }

            float contentW = MathF.Max(lineMaxRight, cursorX);
            List<ConsoleRenderPart> finalParts = ApplyAlignment(currentParts, alignment, maxWidth, contentW);

            lines.Add(new ConsoleLine(
                LogicalLineId: logicalLineId,
                IsLogicalLine: firstPhysicalLine,
                Alignment: alignment,
                NoWrap: noWrap,
                RawHtml: firstPhysicalLine ? html : string.Empty,
                PlainText: currentPlain.ToString(),
                ContentWidth: contentW,
                LineHeight: effectiveLineHeight,
                Parts: finalParts));

            firstPhysicalLine = false;
            currentParts = [];
            currentPlain.Clear();
            cursorX = 0f;
            lineMaxRight = 0f;
        }

        FontStyleFlags CurrentFontStyle()
        {
            FontStyleFlags flags = FontStyleFlags.Regular;
            if (boldDepth > 0) flags |= FontStyleFlags.Bold;
            if (italicDepth > 0) flags |= FontStyleFlags.Italic;
            if (underlineDepth > 0) flags |= FontStyleFlags.Underline;
            if (strikeDepth > 0) flags |= FontStyleFlags.Strikeout;
            return flags;
        }

        string[] tokens = TagSplit(html);
        for (int t = 0; t < tokens.Length; t++)
        {
            string token = tokens[t];
            if (token.Length == 0)
            {
                continue;
            }

            if (token[0] == '<' && token[^1] == '>')
            {
                if (token.StartsWith("<!--", StringComparison.Ordinal))
                {
                    continue;
                }

                ParseTagHeader(token, out string tagName, out bool isClosing, out bool isSelfClosing, out Dictionary<string, string> attrs);
                string lower = tagName.ToLowerInvariant();

                switch (lower)
                {
                    case "p":
                        if (!isClosing && attrs.TryGetValue("align", out string? alignVal))
                        {
                            alignment = alignVal.ToLowerInvariant() switch
                            {
                                "center" => TextAlignment.Center,
                                "right" => TextAlignment.Right,
                                _ => TextAlignment.Left,
                            };
                        }

                        break;

                    case "nobr":
                        if (!isClosing)
                        {
                            noWrap = true;
                        }

                        break;

                    case "br":
                        FlushCurrentLine(forceEmpty: true);
                        break;

                    case "b":
                        boldDepth = isClosing ? Math.Max(0, boldDepth - 1) : boldDepth + 1;
                        break;

                    case "i":
                        italicDepth = isClosing ? Math.Max(0, italicDepth - 1) : italicDepth + 1;
                        break;

                    case "u":
                        underlineDepth = isClosing ? Math.Max(0, underlineDepth - 1) : underlineDepth + 1;
                        break;

                    case "s":
                        strikeDepth = isClosing ? Math.Max(0, strikeDepth - 1) : strikeDepth + 1;
                        break;

                    case "font":
                        if (isClosing)
                        {
                            if (fontStack.Count > 1)
                            {
                                fontStack.Pop();
                            }
                        }
                        else if (!isSelfClosing)
                        {
                            var top = fontStack.Peek();
                            string face = attrs.TryGetValue("face", out string? f) && !string.IsNullOrWhiteSpace(f)
                                ? f.Trim()
                                : top.Family;
                            uint color = attrs.TryGetValue("color", out string? c) && RenderingColor.TryParseHtmlColor(c, out uint parsedC)
                                ? parsedC
                                : top.Color;
                            uint bcolor = attrs.TryGetValue("bcolor", out string? bc) && RenderingColor.TryParseHtmlColor(bc, out uint parsedBc)
                                ? parsedBc
                                : top.FocusColor;
                            fontStack.Push((face, color, bcolor));
                        }

                        break;

                    case "button":
                    case "nonbutton":
                    case "clearbutton":
                        if (isClosing)
                        {
                            currentButton = null;
                        }
                        else
                        {
                            // Emuera pos='...' sets cursorX directly WITHOUT clamping upward via max(cursorX, pos)!
                            if (attrs.TryGetValue("pos", out string? posStr) && MixedNum.TryParse(posStr, out MixedNum posMn))
                            {
                                cursorX = posMn.Resolve(baseStyle.FontSize);
                            }

                            string? title = attrs.TryGetValue("title", out string? ttl) ? Unescape(ttl) : null;
                            bool isBtn = lower is "button" or "clearbutton";
                            bool isClearBtn = lower == "clearbutton";
                            string rawVal = attrs.TryGetValue("value", out string? v) ? Unescape(v) : string.Empty;
                            bool isInt = long.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out long intVal);

                            currentButton = new HtmlButtonContext(
                                GenerationId: buttonGeneration,
                                IsButton: isBtn,
                                IsClearButton: isClearBtn,
                                IsInteger: isInt,
                                IntValue: isInt ? intVal : 0L,
                                StringValue: rawVal,
                                Title: title,
                                FocusColorRgba: fontStack.Peek().FocusColor);
                        }

                        break;

                    case "img":
                        if (!isClosing)
                        {
                            ConsoleRenderPart imgPart = BuildImagePart(attrs, cursorX, baseStyle, sprites, currentButton);
                            if (!noWrap && maxWidth > 0 && cursorX > 0f && cursorX + imgPart.Width > maxWidth + 0.01f)
                            {
                                FlushCurrentLine();
                                imgPart = imgPart with { X = 0f };
                            }

                            currentParts.Add(imgPart);
                            cursorX = imgPart.X + imgPart.Width;
                            lineMaxRight = MathF.Max(lineMaxRight, cursorX);
                        }

                        break;

                    case "shape":
                        if (!isClosing)
                        {
                            ConsoleRenderPart? shapePart = BuildShapePart(attrs, cursorX, baseStyle, fontStack.Peek(), currentButton);
                            if (shapePart is not null)
                            {
                                if (!noWrap && maxWidth > 0 && cursorX > 0f && cursorX + shapePart.Width > maxWidth + 0.01f)
                                {
                                    FlushCurrentLine();
                                    shapePart = shapePart with { X = 0f };
                                }

                                currentParts.Add(shapePart);
                                cursorX = shapePart.X + shapePart.Width;
                                lineMaxRight = MathF.Max(lineMaxRight, cursorX);
                            }
                        }

                        break;

                    case "div":
                        if (!isClosing)
                        {
                            string innerHtml = CollectDivInnerHtml(tokens, ref t);
                            if (structuralDepth < MaxStructuralNestingDepth)
                            {
                                ConsoleRenderPart divPart = BuildDivPart(
                                    attrs,
                                    innerHtml,
                                    cursorX,
                                    logicalLineId,
                                    buttonGeneration,
                                    baseStyle,
                                    fontStack.Peek(),
                                    measurer,
                                    sprites,
                                    structuralDepth + 1);
                                currentParts.Add(divPart);
                            }
                        }

                        break;
                }

                continue;
            }

            // Plain text segment
            string unescaped = Unescape(token);
            string display = DisplayTextProjector.ProjectForDisplay(unescaped, baseStyle.ReplaceBackslashWithYen, baseStyle.ExpandTabs);
            if (display.Length == 0)
            {
                continue;
            }

            var activeFont = fontStack.Peek();
            FontStyleFlags activeStyle = CurrentFontStyle();
            int partFontSize = baseStyle.FontSize;

            if (noWrap || maxWidth <= 0)
            {
                float w = measurer.MeasureTextWidth(display, partFontSize, activeFont.Family, activeStyle, baseStyle.SamplingMode);
                currentParts.Add(new ConsoleRenderPart(
                    Kind: ConsolePartKind.Text,
                    X: cursorX,
                    YOffset: 0f,
                    Width: w,
                    Height: partFontSize,
                    Depth: 0,
                    Text: display,
                    ColorRgba: activeFont.Color,
                    FocusColorRgba: activeFont.FocusColor,
                    FontFamily: activeFont.Family,
                    FontSize: partFontSize,
                    FontStyle: activeStyle,
                    SamplingMode: baseStyle.SamplingMode,
                    Button: currentButton));
                currentPlain.Append(display);
                cursorX += w;
                lineMaxRight = MathF.Max(lineMaxRight, cursorX);
            }
            else
            {
                ReadOnlySpan<char> remaining = display.AsSpan();
                while (!remaining.IsEmpty)
                {
                    float available = maxWidth - cursorX;
                    float fullWidth = measurer.MeasureTextWidth(remaining, partFontSize, activeFont.Family, activeStyle, baseStyle.SamplingMode);

                    if (fullWidth <= available + 0.001f)
                    {
                        string piece = remaining.ToString();
                        currentParts.Add(new ConsoleRenderPart(
                            Kind: ConsolePartKind.Text,
                            X: cursorX,
                            YOffset: 0f,
                            Width: fullWidth,
                            Height: partFontSize,
                            Depth: 0,
                            Text: piece,
                            ColorRgba: activeFont.Color,
                            FocusColorRgba: activeFont.FocusColor,
                            FontFamily: activeFont.Family,
                            FontSize: partFontSize,
                            FontStyle: activeStyle,
                            SamplingMode: baseStyle.SamplingMode,
                            Button: currentButton));
                        currentPlain.Append(piece);
                        cursorX += fullWidth;
                        lineMaxRight = MathF.Max(lineMaxRight, cursorX);
                        break;
                    }

                    // If ButtonWrap is enabled and we're mid-line inside a button that fits on a fresh line, wrap before the button!
                    if (baseStyle.ButtonWrap && currentButton is not null && cursorX > 0f && fullWidth <= maxWidth + 0.001f)
                    {
                        FlushCurrentLine();
                        continue;
                    }

                    int breakIdx = measurer.FindWrapBreakIndex(
                        remaining,
                        available,
                        partFontSize,
                        activeFont.Family,
                        activeStyle,
                        baseStyle.SamplingMode,
                        forceAtLeastOneChar: cursorX <= 0f);

                    if (breakIdx <= 0)
                    {
                        FlushCurrentLine();
                        continue;
                    }

                    string slice = remaining[..breakIdx].ToString();
                    float sliceW = measurer.MeasureTextWidth(slice, partFontSize, activeFont.Family, activeStyle, baseStyle.SamplingMode);
                    currentParts.Add(new ConsoleRenderPart(
                        Kind: ConsolePartKind.Text,
                        X: cursorX,
                        YOffset: 0f,
                        Width: sliceW,
                        Height: partFontSize,
                        Depth: 0,
                        Text: slice,
                        ColorRgba: activeFont.Color,
                        FocusColorRgba: activeFont.FocusColor,
                        FontFamily: activeFont.Family,
                        FontSize: partFontSize,
                        FontStyle: activeStyle,
                        SamplingMode: baseStyle.SamplingMode,
                        Button: currentButton));
                    currentPlain.Append(slice);
                    cursorX += sliceW;
                    lineMaxRight = MathF.Max(lineMaxRight, cursorX);

                    remaining = remaining[breakIdx..];
                    if (!remaining.IsEmpty)
                    {
                        FlushCurrentLine();
                    }
                }
            }
        }

        FlushCurrentLine(forceEmpty: lines.Count == 0);
        return lines;
    }

    private static List<ConsoleRenderPart> ApplyAlignment(
        List<ConsoleRenderPart> parts,
        TextAlignment alignment,
        int maxWidth,
        float contentWidth)
    {
        if (alignment == TextAlignment.Left || maxWidth <= 0 || maxWidth == int.MaxValue || parts.Count == 0)
        {
            return parts;
        }

        float deltaX = alignment switch
        {
            TextAlignment.Center => MathF.Max(0f, (maxWidth - contentWidth) * 0.5f),
            TextAlignment.Right => MathF.Max(0f, maxWidth - contentWidth),
            _ => 0f,
        };

        if (deltaX <= 0f)
        {
            return parts;
        }

        var shifted = new List<ConsoleRenderPart>(parts.Count);
        foreach (ConsoleRenderPart p in parts)
        {
            if (p.Kind == ConsolePartKind.Div && p.Div?.DisplayMode == DivDisplayMode.Absolute)
            {
                shifted.Add(p);
            }
            else
            {
                shifted.Add(p with { X = p.X + deltaX });
            }
        }

        return shifted;
    }
}
