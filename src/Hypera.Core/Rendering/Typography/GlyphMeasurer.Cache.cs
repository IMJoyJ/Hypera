using HarfBuzzSharp;
using SkiaSharp;

namespace Hypera.Rendering;

public sealed partial class GlyphMeasurer
{
    private readonly record struct FontCacheKey(
        string FamilyKey,
        int SizeHundredths,
        FontStyleFlags FaceStyle,
        PixelSamplingMode SamplingMode);

    private readonly record struct FallbackFontKey(
        IntPtr TypefaceHandle,
        int SizeHundredths,
        bool IsCrispTileMode,
        FontStyleFlags FaceStyle);

    private readonly record struct TextCacheKey(
        FontCacheKey FontKey,
        string Text);

    private sealed class HarfBuzzTypefaceData : IDisposable
    {
        public HarfBuzzTypefaceData(Blob blob, Face face, Font font, int unitsPerEm)
        {
            Blob = blob;
            Face = face;
            Font = font;
            UnitsPerEm = Math.Max(1, unitsPerEm);
        }

        public Blob Blob { get; }
        public Face Face { get; }
        public Font Font { get; }
        public int UnitsPerEm { get; }

        public void Dispose()
        {
            Font.Dispose();
            Face.Dispose();
            Blob.Dispose();
        }
    }

    /// <summary>
    /// Lazy 256-entry paged glyph-id table for BMP code points (0x0000..0xFFFF) per typeface,
    /// avoiding repeated native <see cref="SKFont.GetGlyph(int)"/> P/Invokes during measurement and drawing.
    /// </summary>
    private sealed class GlyphIdCache
    {
        private readonly int[]?[] _pages = new int[256][];

        public ushort GetGlyph(SKFont font, int codePoint)
        {
            if ((uint)codePoint > 0xFFFFu)
            {
                return font.GetGlyph(codePoint);
            }

            int pageIdx = codePoint >> 8;
            int[]? page = _pages[pageIdx];
            if (page is null)
            {
                page = new int[256];
                Array.Fill(page, -1);
                _pages[pageIdx] = page;
            }

            int slot = codePoint & 0xFF;
            int cached = page[slot];
            if (cached >= 0)
            {
                return (ushort)cached;
            }

            ushort gid = font.GetGlyph(codePoint);
            page[slot] = gid;
            return gid;
        }
    }

    private sealed class CachedFontEntry : IDisposable
    {
        public required SKFont Font { get; init; }
        public required bool IsCrispTileMode { get; init; }
        public required HarfBuzzTypefaceData? HbData { get; init; }
        public required GlyphIdCache Glyphs { get; init; }
        public required SKFontMetrics Metrics { get; init; }
        public required float BaselineOffset { get; init; }
        public float FullWidthAdvance { get; set; } = -1f;

        public void Dispose() => Font.Dispose();
    }

    private readonly record struct DrawPlanSegment(
        SKTextBlob? Blob,
        string? FallbackText,
        float FallbackOffsetX,
        SKFont? FallbackFont);

    private sealed class CachedDrawPlan : IDisposable
    {
        public CachedDrawPlan(float totalAdvance, DrawPlanSegment[] segments)
        {
            TotalAdvance = totalAdvance;
            Segments = segments;
        }

        public float TotalAdvance { get; }
        public DrawPlanSegment[] Segments { get; }

        public void Dispose()
        {
            for (int i = 0; i < Segments.Length; i++)
            {
                Segments[i].Blob?.Dispose();
            }
        }
    }

    private static float ComputeBaselineOffset(SKFont skFont, SKFontMetrics metrics, bool isCrispTileMode)
    {
        float ascent = -metrics.Ascent;
        if (isCrispTileMode)
        {
            return ascent > 0f ? MathF.Round(ascent) : MathF.Round(skFont.Size);
        }

        return ascent > 0f ? ascent : skFont.Size * 0.85f;
    }

    private static FontCacheKey BuildFontCacheKey(
        string? fontFamily,
        float fontSize,
        FontStyleFlags style,
        PixelSamplingMode samplingMode)
    {
        string normalizedFamily = string.IsNullOrWhiteSpace(fontFamily)
            ? string.Empty
            : fontFamily.Trim().ToUpperInvariant();
        int sizeHundredths = Math.Max(100, (int)MathF.Round(fontSize * 100f));
        FontStyleFlags faceStyle = style & (FontStyleFlags.Bold | FontStyleFlags.Italic);
        return new FontCacheKey(normalizedFamily, sizeHundredths, faceStyle, samplingMode);
    }

    private CachedFontEntry GetOrCreateFontEntryLocked(
        FontCacheKey key,
        string? fontFamily,
        float fontSize,
        FontStyleFlags style,
        PixelSamplingMode samplingMode)
    {
        if (_fontCache.TryGetValue(key, out CachedFontEntry? existing))
        {
            return existing;
        }

        SKFont skFont = _fontRegistry.CreateFont(fontFamily, fontSize, key.FaceStyle, samplingMode, out bool isCrispTileMode);
        SKTypeface typeface = skFont.Typeface;
        HarfBuzzTypefaceData? hbData = GetOrCreateHarfBuzzLocked(typeface);
        GlyphIdCache glyphCache = GetOrCreateGlyphCacheLocked(typeface);
        SKFontMetrics metrics = skFont.Metrics;
        float baselineOffset = ComputeBaselineOffset(skFont, metrics, isCrispTileMode);

        var created = new CachedFontEntry
        {
            Font = skFont,
            IsCrispTileMode = isCrispTileMode,
            HbData = hbData,
            Glyphs = glyphCache,
            Metrics = metrics,
            BaselineOffset = baselineOffset,
        };

        _fontCache[key] = created;
        return created;
    }

    private SKFont GetOrCreateFallbackFontLocked(SKTypeface fallbackTypeface, CachedFontEntry primary, FontStyleFlags style)
    {
        FontStyleFlags faceStyle = style & (FontStyleFlags.Bold | FontStyleFlags.Italic);
        int sizeHundredths = Math.Max(100, (int)MathF.Round(primary.Font.Size * 100f));
        var key = new FallbackFontKey(fallbackTypeface.Handle, sizeHundredths, primary.IsCrispTileMode, faceStyle);
        if (_fallbackFontCache.TryGetValue(key, out SKFont? cached))
        {
            return cached;
        }

        bool wantBold = (faceStyle & FontStyleFlags.Bold) != 0;
        bool wantItalic = (faceStyle & FontStyleFlags.Italic) != 0;
        SKFont templateFont = primary.Font;
        var created = new SKFont(fallbackTypeface, templateFont.Size)
        {
            Edging = templateFont.Edging,
            Subpixel = templateFont.Subpixel,
            Hinting = templateFont.Hinting,
            LinearMetrics = templateFont.LinearMetrics,
            ForceAutoHinting = templateFont.ForceAutoHinting,
            Embolden = wantBold && !fallbackTypeface.IsBold,
            SkewX = wantItalic && !fallbackTypeface.IsItalic ? -0.25f : 0f,
        };

        _fallbackFontCache[key] = created;
        return created;
    }

    private GlyphIdCache GetOrCreateGlyphCacheLocked(SKTypeface typeface)
    {
        IntPtr handle = typeface.Handle;
        if (!_glyphIdCaches.TryGetValue(handle, out GlyphIdCache? cache))
        {
            cache = new GlyphIdCache();
            _glyphIdCaches[handle] = cache;
        }

        return cache;
    }

    private void AddWidthCacheLocked(TextCacheKey key, float width)
    {
        if (_widthCache.TryAdd(key, width))
        {
            _widthCacheOrder.Enqueue(key);
            while (_widthCache.Count > MaxWidthCacheEntries && _widthCacheOrder.Count > 0)
            {
                _widthCache.Remove(_widthCacheOrder.Dequeue());
            }
        }
    }

    private void AddDrawPlanCacheLocked(TextCacheKey key, CachedDrawPlan plan)
    {
        if (_drawPlanCache.TryAdd(key, plan))
        {
            _drawPlanOrder.Enqueue(key);
            while (_drawPlanCache.Count > MaxDrawPlanCacheEntries && _drawPlanOrder.Count > 0)
            {
                TextCacheKey evictedKey = _drawPlanOrder.Dequeue();
                if (_drawPlanCache.Remove(evictedKey, out CachedDrawPlan? evicted))
                {
                    evicted.Dispose();
                }
            }
        }
    }

    private HarfBuzzTypefaceData? GetOrCreateHarfBuzzLocked(SKTypeface typeface)
    {
        if (typeface is null)
        {
            return null;
        }

        IntPtr handle = typeface.Handle;
        if (_hbCache.TryGetValue(handle, out HarfBuzzTypefaceData? existing))
        {
            return existing;
        }

        HarfBuzzTypefaceData? created = null;
        try
        {
            using SKStreamAsset? stream = typeface.OpenStream(out int ttcIndex);
            if (stream is not null && stream.Length > 0)
            {
                int length = stream.Length;
                byte[] buffer = new byte[length];
                int read = stream.Read(buffer, length);
                if (read > 0)
                {
                    Blob blob = CreateDuplicatedBlob(buffer, read);
                    var face = new Face(blob, ttcIndex);
                    var font = new Font(face);
                    int upem = face.UnitsPerEm > 0 ? face.UnitsPerEm : 1000;
                    font.SetScale(upem, upem);
                    created = new HarfBuzzTypefaceData(blob, face, font, upem);
                }
            }
        }
        catch
        {
            created?.Dispose();
            created = null;
        }

        _hbCache[handle] = created;
        return created;
    }

    private static unsafe Blob CreateDuplicatedBlob(byte[] buffer, int length)
    {
        fixed (byte* ptr = buffer)
        {
            return new Blob((IntPtr)ptr, length, MemoryMode.Duplicate);
        }
    }
}
