using System.Text;

namespace Hypera.Rendering;

/// <summary>
/// Full Emuera HTML_PRINT / HTML_PRINT_ISLAND parser, layout engine, and HTML_* utility library.
/// </summary>
public static partial class HtmlPrintEngine
{
    public const int MaxStructuralNestingDepth = 32;

    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length + 16);
        foreach (char c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }

    public static string Unescape(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('&'))
        {
            return text ?? string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '&')
            {
                int semi = text.IndexOf(';', i + 1);
                if (semi > i + 1 && semi - i <= 12)
                {
                    ReadOnlySpan<char> entity = text.AsSpan(i + 1, semi - i - 1);
                    if (TryDecodeEntity(entity, out string decoded))
                    {
                        sb.Append(decoded);
                        i = semi + 1;
                        continue;
                    }
                }
            }

            sb.Append(text[i++]);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Implements HTML_TOPLAINTEXT: strips all HTML tags and comments and decodes HTML entities.
    /// </summary>
    public static string ToPlainText(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return string.Empty;
        }

        string[] tokens = TagSplit(html);
        var sb = new StringBuilder(html.Length);
        foreach (string token in tokens)
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (token[0] == '<' && token[^1] == '>')
            {
                if (token.Equals("<br>", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("<br/>", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("<br />", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append('\n');
                }

                continue;
            }

            sb.Append(Unescape(token));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Implements HTML_TAGSPLIT: splits an HTML string into alternating text and tag tokens.
    /// </summary>
    public static string[] TagSplit(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return [];
        }

        var result = new List<string>();
        int i = 0;
        int n = html.Length;

        while (i < n)
        {
            if (html[i] == '<')
            {
                if (i + 3 < n && html.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
                {
                    int endComment = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (endComment >= 0)
                    {
                        result.Add(html[i..(endComment + 3)]);
                        i = endComment + 3;
                        continue;
                    }
                }

                int endTag = FindTagClose(html, i + 1);
                if (endTag >= 0)
                {
                    result.Add(html[i..(endTag + 1)]);
                    i = endTag + 1;
                    continue;
                }
            }

            int nextTag = html.IndexOf('<', i + 1);
            if (nextTag < 0)
            {
                result.Add(html[i..]);
                break;
            }

            result.Add(html[i..nextTag]);
            i = nextTag;
        }

        return [.. result];
    }

    /// <summary>
    /// Implements HTML_STRINGLEN: returns display width in half-width char units (when <paramref name="returnPixels"/> is false)
    /// or logical pixel width (when <paramref name="returnPixels"/> is true).
    /// </summary>
    public static int GetStringLen(
        string? html,
        bool returnPixels = false,
        GlyphMeasurer? measurer = null,
        int fontSize = 18,
        string? fontFamily = null,
        SpriteRegistry? sprites = null,
        bool expandTabs = false)
    {
        if (string.IsNullOrEmpty(html))
        {
            return 0;
        }

        if (returnPixels && measurer is not null)
        {
            var style = new HtmlParseStyle(fontFamily ?? "MS Gothic", fontSize, fontSize, 0xC0C0C0FFu, 0xFFFF00FFu, ExpandTabs: expandTabs);
            IReadOnlyList<ConsoleLine> lines = ParseToLines(
                html,
                logicalLineId: 0,
                maxWidth: int.MaxValue,
                buttonGeneration: 0,
                style,
                measurer,
                sprites,
                noWrapOverride: true);
            float maxW = 0f;
            foreach (ConsoleLine line in lines)
            {
                maxW = MathF.Max(maxW, line.ContentWidth);
            }

            return (int)MathF.Ceiling(maxW);
        }

        // Character-unit measurement (ASCII = 1, East-Asian/full-width = 2; <img>/<shape> converted to FontSize/2 units)
        string plain = ToPlainText(html);
        int units = 0;
        foreach (char c in plain)
        {
            if (c == '\r' || c == '\n')
            {
                continue;
            }

            units += c < 0x80 ? 1 : 2;
        }

        return units;
    }

    /// <summary>
    /// Implements HTML_STRINGLINES: computes how many physical wrapped lines <paramref name="html"/> produces within <paramref name="maxWidthPx"/>.
    /// </summary>
    public static int GetStringLines(
        string? html,
        int maxWidthPx,
        GlyphMeasurer measurer,
        int fontSize = 18,
        string? fontFamily = null,
        SpriteRegistry? sprites = null,
        bool expandTabs = false,
        bool buttonWrap = false)
    {
        ArgumentNullException.ThrowIfNull(measurer);
        if (string.IsNullOrEmpty(html))
        {
            return 0;
        }

        var style = new HtmlParseStyle(fontFamily ?? "MS Gothic", fontSize, fontSize, 0xC0C0C0FFu, 0xFFFF00FFu, ButtonWrap: buttonWrap, ExpandTabs: expandTabs);
        IReadOnlyList<ConsoleLine> lines = ParseToLines(
            html,
            logicalLineId: 0,
            maxWidth: Math.Max(1, maxWidthPx),
            buttonGeneration: 0,
            style,
            measurer,
            sprites);
        return lines.Count;
    }

    /// <summary>
    /// Implements HTML_SUBSTRING: truncates HTML to at most <paramref name="maxWidthUnits"/> half-width character units
    /// while preserving and properly closing all open formatting/button tags.
    /// </summary>
    public static string Substring(string? html, int maxWidthUnits)
    {
        if (string.IsNullOrEmpty(html) || maxWidthUnits <= 0)
        {
            return string.Empty;
        }

        string[] tokens = TagSplit(html);
        var openTags = new Stack<string>();
        var sb = new StringBuilder(html.Length);
        int used = 0;

        foreach (string token in tokens)
        {
            if (used >= maxWidthUnits)
            {
                break;
            }

            if (token.Length >= 2 && token[0] == '<' && token[^1] == '>')
            {
                if (token.StartsWith("<!--", StringComparison.Ordinal))
                {
                    continue;
                }

                ParseTagHeader(token, out string tagName, out bool isClosing, out bool isSelfClosing, out _);
                if (isClosing)
                {
                    if (openTags.Count > 0 && openTags.Peek().Equals(tagName, StringComparison.OrdinalIgnoreCase))
                    {
                        openTags.Pop();
                    }

                    sb.Append(token);
                }
                else
                {
                    sb.Append(token);
                    if (!isSelfClosing && !IsVoidTag(tagName))
                    {
                        openTags.Push(tagName);
                    }
                }

                continue;
            }

            string unescaped = Unescape(token);
            var kept = new StringBuilder(unescaped.Length);
            foreach (char c in unescaped)
            {
                int w = c < 0x80 ? 1 : 2;
                if (used + w > maxWidthUnits)
                {
                    used = maxWidthUnits;
                    break;
                }

                kept.Append(c);
                used += w;
            }

            if (kept.Length > 0)
            {
                sb.Append(Escape(kept.ToString()));
            }
        }

        while (openTags.Count > 0)
        {
            sb.Append("</").Append(openTags.Pop()).Append('>');
        }

        return sb.ToString();
    }
}
