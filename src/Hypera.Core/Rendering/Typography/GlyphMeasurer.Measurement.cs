using HarfBuzzSharp;
using SkiaSharp;

namespace Hypera.Rendering;

public sealed partial class GlyphMeasurer
{
    private float GetFullWidthAdvanceLocked(CachedFontEntry entry)
    {
        if (entry.FullWidthAdvance >= 0f)
        {
            return entry.FullWidthAdvance;
        }

        ushort ideographicSpaceGid = entry.Glyphs.GetGlyph(entry.Font, 0x3000);
        if (ideographicSpaceGid != 0)
        {
            if (entry.HbData is not null)
            {
                int rawAdv = entry.HbData.Font.GetHorizontalGlyphAdvance(ideographicSpaceGid);
                if (rawAdv > 0)
                {
                    entry.FullWidthAdvance = rawAdv * entry.Font.Size / entry.HbData.UnitsPerEm;
                    return entry.FullWidthAdvance;
                }
            }

            Span<ushort> glyphs = [ideographicSpaceGid];
            Span<float> widths = [0f];
            entry.Font.GetGlyphWidths(glyphs, widths, Span<SKRect>.Empty);
            if (widths[0] > 0f)
            {
                entry.FullWidthAdvance = widths[0];
                return entry.FullWidthAdvance;
            }
        }

        entry.FullWidthAdvance = entry.Font.Size;
        return entry.FullWidthAdvance;
    }

    private float MeasureRunWithEntryLocked(ReadOnlySpan<char> text, CachedFontEntry entry, FontStyleFlags style)
    {
        if (entry.IsCrispTileMode)
        {
            return MeasureCrispTileRunWidthLocked(text, entry);
        }

        return MeasureStandardRunWidthLocked(text, entry, style);
    }

    private static float MeasureCrispTileRunWidthLocked(ReadOnlySpan<char> text, CachedFontEntry entry)
    {
        float total = 0f;
        int i = 0;
        while (i < text.Length)
        {
            int codePoint = DecodeCodePoint(text, ref i);
            ushort gid = entry.Glyphs.GetGlyph(entry.Font, codePoint);
            total += GetCrispGlyphAdvance(gid, entry.Font, entry.HbData);
        }

        return total;
    }

    private float MeasureStandardRunWidthLocked(
        ReadOnlySpan<char> text,
        CachedFontEntry entry,
        FontStyleFlags style)
    {
        float? fullWidthAdvance = null;
        float total = 0f;

        SKTypeface? activeFallback = null;
        int runStart = 0;
        int i = 0;
        while (i < text.Length)
        {
            int cpStart = i;
            int codePoint = DecodeCodePoint(text, ref i);
            if (IsBoxDrawingOrGeometricSymbol(codePoint))
            {
                if (cpStart > runStart)
                {
                    total += MeasureRunSliceLocked(text[runStart..cpStart], entry, activeFallback, style);
                }

                fullWidthAdvance ??= GetFullWidthAdvanceLocked(entry);
                total += fullWidthAdvance.Value;
                activeFallback = null;
                runStart = i;
                continue;
            }

            SKTypeface? neededFallback = codePoint >= 0x20 && entry.Glyphs.GetGlyph(entry.Font, codePoint) == 0
                ? _fontRegistry.ResolveCharacterFallback(codePoint, style)
                : null;

            if (!ReferenceEquals(neededFallback, activeFallback))
            {
                if (cpStart > runStart)
                {
                    total += MeasureRunSliceLocked(text[runStart..cpStart], entry, activeFallback, style);
                }

                activeFallback = neededFallback;
                runStart = cpStart;
            }
        }

        if (runStart < text.Length)
        {
            total += MeasureRunSliceLocked(text[runStart..], entry, activeFallback, style);
        }

        return total;
    }

    private float MeasureRunSliceLocked(
        ReadOnlySpan<char> slice,
        CachedFontEntry primary,
        SKTypeface? fallbackTypeface,
        FontStyleFlags style)
    {
        if (fallbackTypeface is null)
        {
            return MeasureShapedSliceWidthLocked(slice, primary.Font, primary.HbData);
        }

        SKFont fbFont = GetOrCreateFallbackFontLocked(fallbackTypeface, primary, style);
        HarfBuzzTypefaceData? fbHb = GetOrCreateHarfBuzzLocked(fallbackTypeface);
        return MeasureShapedSliceWidthLocked(slice, fbFont, fbHb);
    }

    private float MeasureShapedSliceWidthLocked(ReadOnlySpan<char> slice, SKFont skFont, HarfBuzzTypefaceData? hbData)
    {
        if (slice.IsEmpty)
        {
            return 0f;
        }

        if (hbData is not null)
        {
            _reusableHbBuffer.ClearContents();
            _reusableHbBuffer.AddUtf16(slice);
            _reusableHbBuffer.GuessSegmentProperties();
            hbData.Font.Shape(_reusableHbBuffer);

            float scale = skFont.Size / hbData.UnitsPerEm;
            ReadOnlySpan<GlyphPosition> positions = _reusableHbBuffer.GetGlyphPositionSpan();
            float total = 0f;
            for (int i = 0; i < positions.Length; i++)
            {
                total += positions[i].XAdvance * scale;
            }

            if (total > 0f || slice.IsWhiteSpace())
            {
                return total;
            }
        }

        int glyphCount = skFont.CountGlyphs(slice);
        if (glyphCount <= 0)
        {
            return 0f;
        }

        ushort[] glyphs = new ushort[glyphCount];
        skFont.GetGlyphs(slice, glyphs);
        float[] widths = new float[glyphCount];
        skFont.GetGlyphWidths(glyphs, widths, Span<SKRect>.Empty);

        float sum = 0f;
        for (int i = 0; i < widths.Length; i++)
        {
            sum += widths[i];
        }

        return sum;
    }

    private static float GetCrispGlyphAdvance(ushort gid, SKFont skFont, HarfBuzzTypefaceData? hbData)
    {
        if (hbData is not null && gid != 0)
        {
            int rawAdv = hbData.Font.GetHorizontalGlyphAdvance(gid);
            if (rawAdv > 0)
            {
                return MathF.Round(rawAdv * skFont.Size / hbData.UnitsPerEm);
            }
        }

        Span<ushort> glyphs = [gid];
        Span<float> widths = [0f];
        skFont.GetGlyphWidths(glyphs, widths, Span<SKRect>.Empty);
        return MathF.Round(widths[0]);
    }

    private static int DecodeCodePoint(ReadOnlySpan<char> text, ref int index)
    {
        char c = text[index++];
        if (char.IsHighSurrogate(c) && index < text.Length && char.IsLowSurrogate(text[index]))
        {
            char low = text[index++];
            return char.ConvertToUtf32(c, low);
        }

        return c;
    }

    private static int NextRuneBoundary(ReadOnlySpan<char> text, int index)
    {
        if (index >= text.Length)
        {
            return text.Length;
        }

        if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
        {
            return index + 2;
        }

        return index + 1;
    }
}
