using System.Globalization;
using System.Text;

namespace Hypera.Rendering;

public static partial class HtmlPrintEngine
{
    private static ConsoleRenderPart BuildImagePart(
        Dictionary<string, string> attrs,
        float cursorX,
        HtmlParseStyle baseStyle,
        SpriteRegistry? sprites,
        HtmlButtonContext? button)
    {
        string src = attrs.TryGetValue("src", out string? s) ? Unescape(s).Trim() : string.Empty;
        string? srcb = attrs.TryGetValue("srcb", out string? sb) && !string.IsNullOrWhiteSpace(sb) ? Unescape(sb).Trim() : null;
        string? srcm = attrs.TryGetValue("srcm", out string? sm) && !string.IsNullOrWhiteSpace(sm) ? Unescape(sm).Trim() : null;

        int fontSize = baseStyle.FontSize;
        MixedNum wMn = default;
        MixedNum hMn = default;
        bool hasW = attrs.TryGetValue("width", out string? wStr) && MixedNum.TryParse(wStr, out wMn);
        bool hasH = attrs.TryGetValue("height", out string? hStr) && MixedNum.TryParse(hStr, out hMn);
        float ypos = attrs.TryGetValue("ypos", out string? yStr) && MixedNum.TryParse(yStr, out MixedNum yMn)
            ? yMn.Resolve(fontSize)
            : 0f;

        bool flipX = false;
        bool flipY = false;

        float widthPx;
        float heightPx;

        int spriteW = 0;
        int spriteH = 0;
        if (sprites is not null && sprites.TryGetDefinition(src, out SpriteDefinition spriteDef))
        {
            spriteW = spriteDef.Width;
            spriteH = spriteDef.Height;
        }

        if (hasH)
        {
            if (hMn.Value < 0f)
            {
                flipY = true;
                hMn = new MixedNum(-hMn.Value, hMn.IsPixel);
            }

            heightPx = hMn.Resolve(fontSize, clampPositiveSubPixelToOne: true);
        }
        else
        {
            heightPx = fontSize;
        }

        if (hasW)
        {
            if (wMn.Value < 0f)
            {
                flipX = true;
                wMn = new MixedNum(-wMn.Value, wMn.IsPixel);
            }

            widthPx = wMn.Resolve(fontSize, clampPositiveSubPixelToOne: true);
        }
        else if (spriteW > 0 && spriteH > 0)
        {
            widthPx = MathF.Max(1f, heightPx * spriteW / spriteH);
        }
        else
        {
            widthPx = fontSize;
        }

        return new ConsoleRenderPart(
            Kind: ConsolePartKind.Image,
            X: cursorX,
            YOffset: ypos,
            Width: widthPx,
            Height: heightPx,
            Depth: 0,
            FontSize: fontSize,
            SamplingMode: baseStyle.SamplingMode,
            Button: button,
            ImageSrc: src,
            ImageSrcHover: srcb,
            ImageSrcMap: srcm,
            FlipX: flipX,
            FlipY: flipY);
    }

    private static ConsoleRenderPart? BuildShapePart(
        Dictionary<string, string> attrs,
        float cursorX,
        HtmlParseStyle baseStyle,
        (string Family, uint Color, uint FocusColor) activeFont,
        HtmlButtonContext? button)
    {
        if (!attrs.TryGetValue("type", out string? typeStr))
        {
            return null;
        }

        int fontSize = baseStyle.FontSize;
        string paramStr = attrs.TryGetValue("param", out string? p) ? p : string.Empty;
        string[] parts = paramStr.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        uint color = attrs.TryGetValue("color", out string? c) && RenderingColor.TryParseHtmlColor(c, out uint pc)
            ? pc
            : activeFont.Color;
        uint bcolor = attrs.TryGetValue("bcolor", out string? bc) && RenderingColor.TryParseHtmlColor(bc, out uint pbc)
            ? pbc
            : activeFont.FocusColor;

        if (typeStr.Equals("space", StringComparison.OrdinalIgnoreCase))
        {
            float w = parts.Length >= 1 && MixedNum.TryParse(parts[0], out MixedNum wMn)
                ? MathF.Max(0f, wMn.Resolve(fontSize))
                : 0f;
            return new ConsoleRenderPart(
                Kind: ConsolePartKind.SpaceShape,
                X: cursorX,
                YOffset: 0f,
                Width: w,
                Height: fontSize,
                Depth: 0,
                ColorRgba: color,
                FocusColorRgba: bcolor,
                FontSize: fontSize,
                Button: button);
        }

        if (typeStr.Equals("rect", StringComparison.OrdinalIgnoreCase))
        {
            float rx = 0f, ry = 0f, rw = 0f, rh = 0f;
            if (parts.Length >= 4)
            {
                if (MixedNum.TryParse(parts[0], out MixedNum m0)) rx = m0.Resolve(fontSize);
                if (MixedNum.TryParse(parts[1], out MixedNum m1)) ry = m1.Resolve(fontSize);
                if (MixedNum.TryParse(parts[2], out MixedNum m2)) rw = m2.Resolve(fontSize, clampPositiveSubPixelToOne: true);
                if (MixedNum.TryParse(parts[3], out MixedNum m3)) rh = m3.Resolve(fontSize, clampPositiveSubPixelToOne: true);
            }
            else if (parts.Length == 2)
            {
                if (MixedNum.TryParse(parts[0], out MixedNum m0)) rw = m0.Resolve(fontSize, clampPositiveSubPixelToOne: true);
                if (MixedNum.TryParse(parts[1], out MixedNum m1)) rh = m1.Resolve(fontSize, clampPositiveSubPixelToOne: true);
            }

            return new ConsoleRenderPart(
                Kind: ConsolePartKind.RectShape,
                X: cursorX + rx,
                YOffset: ry,
                Width: MathF.Max(0f, rw),
                Height: MathF.Max(0f, rh),
                Depth: 0,
                ColorRgba: color,
                FocusColorRgba: bcolor,
                FontSize: fontSize,
                Button: button);
        }

        return null;
    }

    private static ConsoleRenderPart BuildDivPart(
        Dictionary<string, string> attrs,
        string innerHtml,
        float cursorX,
        long logicalLineId,
        long buttonGeneration,
        HtmlParseStyle baseStyle,
        (string Family, uint Color, uint FocusColor) activeFont,
        GlyphMeasurer measurer,
        SpriteRegistry? sprites,
        int nextStructuralDepth)
    {
        int fontSize = baseStyle.FontSize;

        float xPos = 0f;
        float yPos = 0f;
        float width = 0f;
        float height = 0f;

        // rect='x,y,w,h' (all non-px MixedNums use FontSize!)
        if (attrs.TryGetValue("rect", out string? rectStr))
        {
            string[] r = rectStr.Split(',', StringSplitOptions.TrimEntries);
            if (r.Length >= 4)
            {
                if (MixedNum.TryParse(r[0], out MixedNum m0)) xPos = m0.Resolve(fontSize);
                if (MixedNum.TryParse(r[1], out MixedNum m1)) yPos = m1.Resolve(fontSize);
                if (MixedNum.TryParse(r[2], out MixedNum m2)) width = MathF.Abs(m2.Resolve(fontSize));
                if (MixedNum.TryParse(r[3], out MixedNum m3)) height = MathF.Abs(m3.Resolve(fontSize));
            }
        }

        // size='w,h'
        if (attrs.TryGetValue("size", out string? sizeStr))
        {
            string[] s = sizeStr.Split(',', StringSplitOptions.TrimEntries);
            if (s.Length >= 2)
            {
                if (MixedNum.TryParse(s[0], out MixedNum m0)) width = MathF.Abs(m0.Resolve(fontSize));
                if (MixedNum.TryParse(s[1], out MixedNum m1)) height = MathF.Abs(m1.Resolve(fontSize));
            }
        }

        if (attrs.TryGetValue("xpos", out string? xStr) && MixedNum.TryParse(xStr, out MixedNum xMn))
        {
            xPos = xMn.Resolve(fontSize);
        }

        if (attrs.TryGetValue("ypos", out string? yStr) && MixedNum.TryParse(yStr, out MixedNum yMn))
        {
            yPos = yMn.Resolve(fontSize);
        }

        if (attrs.TryGetValue("width", out string? wStr) && MixedNum.TryParse(wStr, out MixedNum wMn))
        {
            width = MathF.Abs(wMn.Resolve(fontSize));
        }

        if (attrs.TryGetValue("height", out string? hStr) && MixedNum.TryParse(hStr, out MixedNum hMn))
        {
            height = MathF.Abs(hMn.Resolve(fontSize));
        }

        // Arbitrary signed ZIndex depth decoupled from MaxStructuralNestingDepth!
        int zDepth = 0;
        if (attrs.TryGetValue("depth", out string? dStr))
        {
            _ = int.TryParse(dStr.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out zDepth);
        }

        DivDisplayMode displayMode = DivDisplayMode.Relative;
        if (attrs.TryGetValue("display", out string? dispStr) &&
            dispStr.Trim().Equals("absolute", StringComparison.OrdinalIgnoreCase))
        {
            displayMode = DivDisplayMode.Absolute;
        }

        BoxEdges margin = ParseBoxEdges(attrs.GetValueOrDefault("margin"), fontSize);
        BoxEdges border = ParseBoxEdges(attrs.GetValueOrDefault("border"), fontSize);
        BoxEdges padding = ParseBoxEdges(attrs.GetValueOrDefault("padding"), fontSize);
        BoxEdges radius = ParseBoxEdges(attrs.GetValueOrDefault("radius"), fontSize);

        uint? bgColor = null;
        if (attrs.TryGetValue("color", out string? bgStr) && RenderingColor.TryParseHtmlColor(bgStr, out uint parsedBg))
        {
            bgColor = parsedBg;
        }

        BoxBorderColors? borderColors = ParseBorderColors(attrs.GetValueOrDefault("bcolor"));

        float innerMaxW = width > 0f
            ? MathF.Max(1f, width - margin.Left - margin.Right - border.Left - border.Right - padding.Left - padding.Right)
            : int.MaxValue;

        var childStyle = baseStyle with
        {
            FontFamily = activeFont.Family,
            ForeColorRgba = activeFont.Color,
            FocusColorRgba = activeFont.FocusColor,
            Alignment = TextAlignment.Left,
        };

        IReadOnlyList<ConsoleLine> children = string.IsNullOrEmpty(innerHtml)
            ? []
            : ParseToLines(
                innerHtml,
                logicalLineId,
                (int)MathF.Floor(innerMaxW),
                buttonGeneration,
                childStyle,
                measurer,
                sprites,
                noWrapOverride: width <= 0f,
                structuralDepth: nextStructuralDepth);

        var divBox = new DivBoxStyle(
            DisplayMode: displayMode,
            Depth: zDepth,
            XPos: xPos,
            YPos: yPos,
            Width: width,
            Height: height,
            BackgroundColorRgba: bgColor,
            Margin: margin,
            Border: border,
            Padding: padding,
            Radius: radius,
            BorderColors: borderColors,
            Children: children);

        return new ConsoleRenderPart(
            Kind: ConsolePartKind.Div,
            X: displayMode == DivDisplayMode.Absolute ? xPos : cursorX + xPos,
            YOffset: yPos,
            Width: width,
            Height: height,
            Depth: zDepth,
            FontFamily: activeFont.Family,
            FontSize: fontSize,
            SamplingMode: baseStyle.SamplingMode,
            Div: divBox);
    }

    private static string CollectDivInnerHtml(string[] tokens, ref int index)
    {
        var sb = new StringBuilder();
        int nesting = 1;
        while (++index < tokens.Length)
        {
            string tok = tokens[index];
            if (tok.Length >= 2 && tok[0] == '<' && tok[^1] == '>' && !tok.StartsWith("<!--", StringComparison.Ordinal))
            {
                ParseTagHeader(tok, out string tagName, out bool isClosing, out bool isSelfClosing, out _);
                if (tagName.Equals("div", StringComparison.OrdinalIgnoreCase))
                {
                    if (isClosing)
                    {
                        nesting--;
                        if (nesting == 0)
                        {
                            break;
                        }
                    }
                    else if (!isSelfClosing)
                    {
                        nesting++;
                    }
                }
            }

            sb.Append(tok);
        }

        return sb.ToString();
    }

    private static BoxEdges ParseBoxEdges(string? raw, int fontSize)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return BoxEdges.Zero;
        }

        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        float[] vals = new float[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            vals[i] = MixedNum.TryParse(parts[i], out MixedNum mn) ? MathF.Max(0f, mn.Resolve(fontSize)) : 0f;
        }

        return vals.Length switch
        {
            1 => new BoxEdges(vals[0], vals[0], vals[0], vals[0]),
            2 => new BoxEdges(vals[0], vals[1], vals[0], vals[1]),
            3 => new BoxEdges(vals[0], vals[1], vals[2], vals[1]),
            >= 4 => new BoxEdges(vals[0], vals[1], vals[2], vals[3]),
            _ => BoxEdges.Zero,
        };
    }

    private static BoxBorderColors? ParseBorderColors(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        uint[] cols = new uint[parts.Length];
        bool anyValid = false;
        for (int i = 0; i < parts.Length; i++)
        {
            if (RenderingColor.TryParseHtmlColor(parts[i], out uint rgba))
            {
                cols[i] = rgba;
                anyValid = true;
            }
        }

        if (!anyValid)
        {
            return null;
        }

        return cols.Length switch
        {
            1 => new BoxBorderColors(cols[0], cols[0], cols[0], cols[0]),
            2 => new BoxBorderColors(cols[0], cols[1], cols[0], cols[1]),
            3 => new BoxBorderColors(cols[0], cols[1], cols[2], cols[1]),
            >= 4 => new BoxBorderColors(cols[0], cols[1], cols[2], cols[3]),
            _ => null,
        };
    }

    private static int FindTagClose(string s, int start)
    {
        char quote = '\0';
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return i;
            }
        }

        return -1;
    }

    private static void ParseTagHeader(
        string token,
        out string tagName,
        out bool isClosing,
        out bool isSelfClosing,
        out Dictionary<string, string> attributes)
    {
        attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ReadOnlySpan<char> inner = token.AsSpan(1, token.Length - 2).Trim();

        isClosing = false;
        isSelfClosing = false;

        if (inner.Length > 0 && inner[0] == '/')
        {
            isClosing = true;
            inner = inner[1..].TrimStart();
        }

        if (inner.Length > 0 && inner[^1] == '/')
        {
            isSelfClosing = true;
            inner = inner[..^1].TrimEnd();
        }

        int i = 0;
        while (i < inner.Length && !char.IsWhiteSpace(inner[i]))
        {
            i++;
        }

        tagName = inner[..i].ToString();
        if (isClosing)
        {
            return;
        }

        while (i < inner.Length)
        {
            while (i < inner.Length && char.IsWhiteSpace(inner[i])) i++;
            if (i >= inner.Length) break;

            int keyStart = i;
            while (i < inner.Length && inner[i] != '=' && !char.IsWhiteSpace(inner[i])) i++;
            string key = inner[keyStart..i].ToString();

            while (i < inner.Length && char.IsWhiteSpace(inner[i])) i++;
            if (i >= inner.Length || inner[i] != '=')
            {
                if (!string.IsNullOrEmpty(key))
                {
                    attributes[key] = string.Empty;
                }

                continue;
            }

            i++; // skip '='
            while (i < inner.Length && char.IsWhiteSpace(inner[i])) i++;
            if (i >= inner.Length)
            {
                attributes[key] = string.Empty;
                break;
            }

            string val;
            if (inner[i] is '\'' or '"')
            {
                char q = inner[i++];
                int valStart = i;
                while (i < inner.Length && inner[i] != q) i++;
                val = inner[valStart..i].ToString();
                if (i < inner.Length) i++;
            }
            else
            {
                int valStart = i;
                while (i < inner.Length && !char.IsWhiteSpace(inner[i])) i++;
                val = inner[valStart..i].ToString();
            }

            if (!string.IsNullOrEmpty(key))
            {
                attributes[key] = val;
            }
        }
    }

    private static bool IsVoidTag(string tagName) =>
        tagName.Equals("br", StringComparison.OrdinalIgnoreCase) ||
        tagName.Equals("img", StringComparison.OrdinalIgnoreCase) ||
        tagName.Equals("shape", StringComparison.OrdinalIgnoreCase) ||
        tagName.Equals("nobr", StringComparison.OrdinalIgnoreCase);

    private static bool TryDecodeEntity(ReadOnlySpan<char> entity, out string decoded)
    {
        if (entity.Equals("amp", StringComparison.OrdinalIgnoreCase)) { decoded = "&"; return true; }
        if (entity.Equals("lt", StringComparison.OrdinalIgnoreCase)) { decoded = "<"; return true; }
        if (entity.Equals("gt", StringComparison.OrdinalIgnoreCase)) { decoded = ">"; return true; }
        if (entity.Equals("quot", StringComparison.OrdinalIgnoreCase)) { decoded = "\""; return true; }
        if (entity.Equals("apos", StringComparison.OrdinalIgnoreCase)) { decoded = "'"; return true; }
        if (entity.Equals("nbsp", StringComparison.OrdinalIgnoreCase)) { decoded = "\u00A0"; return true; }

        if (entity.Length >= 2 && entity[0] == '#')
        {
            int codePoint;
            bool ok = entity[1] is 'x' or 'X'
                ? int.TryParse(entity[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out codePoint)
                : int.TryParse(entity[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out codePoint);
            if (ok && codePoint >= 0 && codePoint <= 0x10FFFF && (codePoint < 0xD800 || codePoint > 0xDFFF))
            {
                decoded = char.ConvertFromUtf32(codePoint);
                return true;
            }
        }

        decoded = string.Empty;
        return false;
    }
}
