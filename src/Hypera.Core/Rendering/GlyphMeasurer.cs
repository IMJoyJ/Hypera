using HarfBuzzSharp;
using SkiaSharp;

namespace Hypera.Rendering;

/// <summary>
/// Cross-platform SkiaSharp + HarfBuzzSharp glyph metric &amp; zero-seam text renderer.
/// Eliminates GDI+ DrawText padding overhang and GRAPHICS 1.04x quantization bugs,
/// aligns East-Asian box-drawing/geometric symbols to full-width U+3000 advance for standard fonts,
/// renders custom game tile fonts with exact integer hmtx advance and 0px seams,
/// and caches <see cref="SKFont"/>, glyph indices, widths, and shaped <see cref="SKTextBlob"/> runs
/// for high-throughput text output and 4K/HiDPI rendering.
/// </summary>
public sealed partial class GlyphMeasurer : IDisposable
{
    private const int MaxWidthCacheEntries = 4096;
    private const int MaxDrawPlanCacheEntries = 2048;
    private const int MaxCachedStringLength = 512;

    private readonly object _sync = new();
    private readonly FontRegistry _fontRegistry;
    private readonly Dictionary<IntPtr, HarfBuzzTypefaceData?> _hbCache = [];
    private readonly Dictionary<IntPtr, GlyphIdCache> _glyphIdCaches = [];
    private readonly Dictionary<FontCacheKey, CachedFontEntry> _fontCache = [];
    private readonly Dictionary<FallbackFontKey, SKFont> _fallbackFontCache = [];
    private readonly Dictionary<TextCacheKey, float> _widthCache = [];
    private readonly Queue<TextCacheKey> _widthCacheOrder = [];
    private readonly Dictionary<TextCacheKey, CachedDrawPlan> _drawPlanCache = [];
    private readonly Queue<TextCacheKey> _drawPlanOrder = [];
    private readonly HarfBuzzSharp.Buffer _reusableHbBuffer = new();
    private readonly SKPaint _reusableFillPaint = new() { Style = SKPaintStyle.Fill };
    private readonly SKPaint _reusableStrokePaint = new() { Style = SKPaintStyle.Stroke };
    private bool _disposed;

    public GlyphMeasurer(FontRegistry fontRegistry)
    {
        ArgumentNullException.ThrowIfNull(fontRegistry);
        _fontRegistry = fontRegistry;
    }

    public FontRegistry Fonts => _fontRegistry;

    /// <summary>
    /// Returns true if the code point is an East-Asian box-drawing or geometric symbol
    /// that must align to full-width U+3000 advance in standard Era text fonts.
    /// Note: U+2014 (EM DASH '—') is intentionally excluded because MS Gothic renders it at its native
    /// half-width (8px at 16px) seamlessly matching classic Emuera TextRenderer layouts.
    /// </summary>
    public static bool IsBoxDrawingOrGeometricSymbol(int codePoint) =>
        (codePoint >= 0x2500 && codePoint <= 0x257F) ||
        (codePoint >= 0x25A0 && codePoint <= 0x25FF) ||
        codePoint == 0x2015 ||
        codePoint == 0x2225 ||
        (codePoint >= 0x2605 && codePoint <= 0x2606);

    /// <summary>
    /// For custom tile fonts (or explicit crisp mode), enforces LineHeight == FontSize so vertical tile seams are 0px.
    /// </summary>
    public int GetEffectiveLineHeight(
        string? fontFamily,
        int fontSize,
        int configuredLineHeight,
        PixelSamplingMode samplingMode = PixelSamplingMode.Auto)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool isCrisp = samplingMode == PixelSamplingMode.CrispNearestNeighbor ||
                       (samplingMode == PixelSamplingMode.Auto && _fontRegistry.IsCustomTileFont(fontFamily));
        return isCrisp ? Math.Max(1, fontSize) : Math.Max(1, configuredLineHeight);
    }

    /// <summary>
    /// Measures exact zero-overhang pixel advance width of <paramref name="text"/>.
    /// </summary>
    public float MeasureTextWidth(
        ReadOnlySpan<char> text,
        float fontSize,
        string? fontFamily = null,
        FontStyleFlags style = FontStyleFlags.Regular,
        PixelSamplingMode samplingMode = PixelSamplingMode.Auto)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (text.IsEmpty)
        {
            return 0f;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FontCacheKey fontKey = BuildFontCacheKey(fontFamily, fontSize, style, samplingMode);
            CachedFontEntry entry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, samplingMode);
            return MeasureRunWithEntryLocked(text, entry, style);
        }
    }

    public float MeasureTextWidth(
        string? text,
        float fontSize,
        string? fontFamily = null,
        FontStyleFlags style = FontStyleFlags.Regular,
        PixelSamplingMode samplingMode = PixelSamplingMode.Auto)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FontCacheKey fontKey = BuildFontCacheKey(fontFamily, fontSize, style, samplingMode);
            if (text.Length <= MaxCachedStringLength)
            {
                var cacheKey = new TextCacheKey(fontKey, text);
                if (_widthCache.TryGetValue(cacheKey, out float cachedWidth))
                {
                    return cachedWidth;
                }

                if (_drawPlanCache.TryGetValue(cacheKey, out CachedDrawPlan? existingPlan))
                {
                    AddWidthCacheLocked(cacheKey, existingPlan.TotalAdvance);
                    return existingPlan.TotalAdvance;
                }

                CachedFontEntry entry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, samplingMode);
                float width = MeasureRunWithEntryLocked(text.AsSpan(), entry, style);
                AddWidthCacheLocked(cacheKey, width);
                return width;
            }

            CachedFontEntry uncachedEntry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, samplingMode);
            return MeasureRunWithEntryLocked(text.AsSpan(), uncachedEntry, style);
        }
    }

    /// <summary>
    /// Measures both width and height of text (used by GGETTEXTSIZE and layout calculations).
    /// </summary>
    public SKSize MeasureTextSize(
        string? text,
        float fontSize,
        string? fontFamily = null,
        FontStyleFlags style = FontStyleFlags.Regular,
        PixelSamplingMode samplingMode = PixelSamplingMode.Auto)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FontCacheKey fontKey = BuildFontCacheKey(fontFamily, fontSize, style, samplingMode);
            CachedFontEntry entry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, samplingMode);
            float width = string.IsNullOrEmpty(text) ? 0f : MeasureRunWithEntryLocked(text.AsSpan(), entry, style);
            if (entry.IsCrispTileMode)
            {
                return new SKSize(width, entry.Font.Size);
            }

            float lineHeight = MathF.Ceiling(entry.Metrics.Descent - entry.Metrics.Ascent);
            return new SKSize(width, MathF.Max(entry.Font.Size, lineHeight));
        }
    }

    /// <summary>
    /// Measures the full-width U+3000 ideographic space advance for a font (falling back to fontSize when absent).
    /// </summary>
    public float MeasureFullWidthAdvance(
        float fontSize,
        string? fontFamily = null,
        FontStyleFlags style = FontStyleFlags.Regular)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FontCacheKey fontKey = BuildFontCacheKey(fontFamily, fontSize, style, PixelSamplingMode.SmoothAntialiased);
            CachedFontEntry entry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, PixelSamplingMode.SmoothAntialiased);
            return GetFullWidthAdvanceLocked(entry);
        }
    }

    /// <summary>
    /// Finds the maximum UTF-16 prefix length of <paramref name="text"/> that fits within <paramref name="maxWidth"/>
    /// using binary search over glyph measurements without splitting UTF-16 surrogate pairs.
    /// </summary>
    public int FindWrapBreakIndex(
        ReadOnlySpan<char> text,
        float maxWidth,
        float fontSize,
        string? fontFamily = null,
        FontStyleFlags style = FontStyleFlags.Regular,
        PixelSamplingMode samplingMode = PixelSamplingMode.Auto,
        bool forceAtLeastOneChar = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (text.IsEmpty)
        {
            return 0;
        }

        if (maxWidth <= 0f)
        {
            return forceAtLeastOneChar ? NextRuneBoundary(text, 0) : 0;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FontCacheKey fontKey = BuildFontCacheKey(fontFamily, fontSize, style, samplingMode);
            CachedFontEntry entry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, samplingMode);

            if (MeasureRunWithEntryLocked(text, entry, style) <= maxWidth + 0.001f)
            {
                return text.Length;
            }

            // Collect valid rune end indices so binary search never splits a surrogate pair.
            var boundaries = new List<int>(text.Length);
            int idx = 0;
            while (idx < text.Length)
            {
                idx = NextRuneBoundary(text, idx);
                boundaries.Add(idx);
            }

            int lo = 0;
            int hi = boundaries.Count - 1;
            int best = -1;

            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int charEnd = boundaries[mid];
                float w = MeasureRunWithEntryLocked(text[..charEnd], entry, style);
                if (w <= maxWidth + 0.001f)
                {
                    best = charEnd;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            if (best <= 0)
            {
                return forceAtLeastOneChar ? boundaries[0] : 0;
            }

            return best;
        }
    }

    /// <summary>
    /// Renders text onto <paramref name="canvas"/> with exact zero-seam glyph positioning,
    /// full-width box-drawing alignment, and underline/strikeout decorations.
    /// <paramref name="topY"/> is the top of the text box (not baseline).
    /// </summary>
    public float DrawText(
        SKCanvas canvas,
        string text,
        float x,
        float topY,
        float fontSize,
        string? fontFamily,
        FontStyleFlags style,
        SKColor color,
        PixelSamplingMode samplingMode = PixelSamplingMode.Auto)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(canvas);
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FontCacheKey fontKey = BuildFontCacheKey(fontFamily, fontSize, style, samplingMode);
            CachedFontEntry entry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, samplingMode);

            CachedDrawPlan? plan;
            bool disposePlanAfterDraw = false;
            if (text.Length <= MaxCachedStringLength)
            {
                var cacheKey = new TextCacheKey(fontKey, text);
                if (!_drawPlanCache.TryGetValue(cacheKey, out plan))
                {
                    plan = BuildDrawPlanLocked(text.AsSpan(), entry, style);
                    AddDrawPlanCacheLocked(cacheKey, plan);
                }
            }
            else
            {
                plan = BuildDrawPlanLocked(text.AsSpan(), entry, style);
                disposePlanAfterDraw = true;
            }

            try
            {
                float startX = entry.IsCrispTileMode ? MathF.Round(x) : x;
                float baselineY = (entry.IsCrispTileMode ? MathF.Round(topY) : topY) + entry.BaselineOffset;

                _reusableFillPaint.Color = color;
                _reusableFillPaint.IsAntialias = !entry.IsCrispTileMode;

                DrawPlanSegment[] segments = plan.Segments;
                for (int i = 0; i < segments.Length; i++)
                {
                    DrawPlanSegment seg = segments[i];
                    if (seg.Blob is not null)
                    {
                        canvas.DrawText(seg.Blob, startX, baselineY, _reusableFillPaint);
                    }
                    else if (seg.FallbackText is not null && seg.FallbackFont is not null)
                    {
                        canvas.DrawText(seg.FallbackText, startX + seg.FallbackOffsetX, baselineY, SKTextAlign.Left, seg.FallbackFont, _reusableFillPaint);
                    }
                }

                if ((style & (FontStyleFlags.Underline | FontStyleFlags.Strikeout)) != 0 && plan.TotalAdvance > 0f)
                {
                    DrawDecorationsLocked(canvas, startX, baselineY, plan.TotalAdvance, entry, style, color);
                }

                return plan.TotalAdvance;
            }
            finally
            {
                if (disposePlanAfterDraw)
                {
                    plan.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Computes the baseline Y coordinate from the top of the text cell.
    /// For crisp tile fonts, aligns the integer ascent so full-cell glyphs fill [topY, topY + fontSize) with 0px seams.
    /// </summary>
    public static float ComputeBaselineY(SKFont skFont, float topY, bool isCrispTileMode)
    {
        float offset = ComputeBaselineOffset(skFont, skFont.Metrics, isCrispTileMode);
        return (isCrispTileMode ? MathF.Round(topY) : topY) + offset;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (CachedDrawPlan plan in _drawPlanCache.Values)
            {
                plan.Dispose();
            }

            foreach (CachedFontEntry entry in _fontCache.Values)
            {
                entry.Dispose();
            }

            foreach (SKFont fbFont in _fallbackFontCache.Values)
            {
                fbFont.Dispose();
            }

            foreach (HarfBuzzTypefaceData? data in _hbCache.Values)
            {
                data?.Dispose();
            }

            _drawPlanCache.Clear();
            _drawPlanOrder.Clear();
            _widthCache.Clear();
            _widthCacheOrder.Clear();
            _fontCache.Clear();
            _fallbackFontCache.Clear();
            _glyphIdCaches.Clear();
            _hbCache.Clear();
            _reusableHbBuffer.Dispose();
            _reusableFillPaint.Dispose();
            _reusableStrokePaint.Dispose();
        }
    }
}
