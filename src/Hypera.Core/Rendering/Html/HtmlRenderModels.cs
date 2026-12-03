using System.Globalization;

namespace Hypera.Rendering;

public enum TextAlignment : byte
{
    Left = 0,
    Center = 1,
    Right = 2,
}

public enum DivDisplayMode : byte
{
    Relative = 0,
    Absolute = 1,
}

public enum ConsolePartKind : byte
{
    Text = 0,
    Image = 1,
    RectShape = 2,
    SpaceShape = 3,
    Div = 4,
}

/// <summary>
/// Represents an Emuera HTML numeric measurement: either explicit logical pixels (<c>px</c>)
/// or a percentage of <c>FontSize</c> (100 == 1.0 * FontSize).
/// </summary>
public readonly record struct MixedNum(float Value, bool IsPixel)
{
    public static MixedNum Zero => new(0f, true);

    public float Resolve(int fontSize, bool clampPositiveSubPixelToOne = false)
    {
        float resolved = IsPixel ? Value : (Value * fontSize) / 100f;
        if (clampPositiveSubPixelToOne && Value > 0f && resolved > 0f && resolved < 1f)
        {
            return 1f;
        }

        return resolved;
    }

    public static bool TryParse(string? raw, out MixedNum result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        bool isPx = false;
        if (span.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            isPx = true;
            span = span[..^2].Trim();
        }
        else if (span.EndsWith("%", StringComparison.Ordinal))
        {
            span = span[..^1].Trim();
        }

        if (float.TryParse(span, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out float num))
        {
            result = new MixedNum(num, isPx);
            return true;
        }

        return false;
    }
}

/// <summary>
/// 4-side box spacing (Top, Right, Bottom, Left) resolved in logical pixels.
/// </summary>
public readonly record struct BoxEdges(float Top, float Right, float Bottom, float Left)
{
    public static BoxEdges Zero => new(0f, 0f, 0f, 0f);
    public bool IsZero => Top == 0f && Right == 0f && Bottom == 0f && Left == 0f;
}

/// <summary>
/// 4-side RGBA colors (Top, Right, Bottom, Left) for div borders.
/// </summary>
public readonly record struct BoxBorderColors(uint TopRgba, uint RightRgba, uint BottomRgba, uint LeftRgba);

public sealed record HtmlButtonContext(
    long GenerationId,
    bool IsButton,
    bool IsClearButton,
    bool IsInteger,
    long IntValue,
    string StringValue,
    string? Title,
    uint FocusColorRgba);

public sealed record DivBoxStyle(
    DivDisplayMode DisplayMode,
    int Depth,
    float XPos,
    float YPos,
    float Width,
    float Height,
    uint? BackgroundColorRgba,
    BoxEdges Margin,
    BoxEdges Border,
    BoxEdges Padding,
    BoxEdges Radius,
    BoxBorderColors? BorderColors,
    IReadOnlyList<ConsoleLine> Children);

public sealed record ConsoleRenderPart(
    ConsolePartKind Kind,
    float X,
    float YOffset,
    float Width,
    float Height,
    int Depth = 0,
    string? Text = null,
    uint ColorRgba = 0xC0C0C0FFu,
    uint FocusColorRgba = 0xFFFF00FFu,
    string? FontFamily = null,
    int FontSize = 18,
    FontStyleFlags FontStyle = FontStyleFlags.Regular,
    PixelSamplingMode SamplingMode = PixelSamplingMode.Auto,
    HtmlButtonContext? Button = null,
    string? ImageSrc = null,
    string? ImageSrcHover = null,
    string? ImageSrcMap = null,
    bool FlipX = false,
    bool FlipY = false,
    DivBoxStyle? Div = null)
{
    public bool IsEscapedFromLine(int lineHeight) =>
        Depth != 0 ||
        Kind == ConsolePartKind.Div ||
        YOffset < 0f ||
        (YOffset + Height) > lineHeight + 0.01f;
}

public sealed record ConsoleLine(
    long LogicalLineId,
    bool IsLogicalLine,
    TextAlignment Alignment,
    bool NoWrap,
    string RawHtml,
    string PlainText,
    float ContentWidth,
    int LineHeight,
    IReadOnlyList<ConsoleRenderPart> Parts,
    bool ReplacedInPlace = false,
    bool IsTemporary = false);

public sealed record HtmlParseStyle(
    string FontFamily,
    int FontSize,
    int LineHeight,
    uint ForeColorRgba,
    uint FocusColorRgba,
    TextAlignment Alignment = TextAlignment.Left,
    FontStyleFlags FontStyle = FontStyleFlags.Regular,
    PixelSamplingMode SamplingMode = PixelSamplingMode.Auto,
    bool ReplaceBackslashWithYen = false,
    bool ButtonWrap = false,
    bool ExpandTabs = false);
