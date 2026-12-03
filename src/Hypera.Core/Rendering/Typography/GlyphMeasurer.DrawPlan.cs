using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;

namespace Hypera.Rendering;

public sealed partial class GlyphMeasurer
{
    private CachedDrawPlan BuildDrawPlanLocked(ReadOnlySpan<char> span, CachedFontEntry entry, FontStyleFlags style)
    {
        if (entry.IsCrispTileMode)
        {
            return BuildCrispTileDrawPlanLocked(span, entry);
        }

        return BuildStandardDrawPlanLocked(span, entry, style);
    }

    private static CachedDrawPlan BuildCrispTileDrawPlanLocked(ReadOnlySpan<char> span, CachedFontEntry entry)
    {
        var glyphs = new List<ushort>(span.Length);
        var positions = new List<SKPoint>(span.Length);

        float cursorX = 0f;
        int i = 0;
        while (i < span.Length)
        {
            int codePoint = DecodeCodePoint(span, ref i);
            ushort gid = entry.Glyphs.GetGlyph(entry.Font, codePoint);
            float adv = GetCrispGlyphAdvance(gid, entry.Font, entry.HbData);
            glyphs.Add(gid);
            positions.Add(new SKPoint(MathF.Round(cursorX), 0f));
            cursorX += adv;
        }

        if (glyphs.Count == 0)
        {
            return new CachedDrawPlan(0f, []);
        }

        using var builder = new SKTextBlobBuilder();
        SKPositionedRunBuffer run = builder.AllocatePositionedRun(entry.Font, glyphs.Count);
        run.SetGlyphs(CollectionsMarshal.AsSpan(glyphs));
        run.SetPositions(CollectionsMarshal.AsSpan(positions));
        SKTextBlob? blob = builder.Build();
        return blob is not null
            ? new CachedDrawPlan(cursorX, [new DrawPlanSegment(blob, null, 0f, null)])
            : new CachedDrawPlan(cursorX, []);
    }

    private CachedDrawPlan BuildStandardDrawPlanLocked(ReadOnlySpan<char> span, CachedFontEntry entry, FontStyleFlags style)
    {
        var segments = new List<DrawPlanSegment>(4);
        float? fullWidthAdvance = null;
        float cursorX = 0f;

        // Batch consecutive box-drawing glyphs sharing the same SKFont into a single SKTextBlob
        // (e.g. a 46-char DRAWLINE "━━━━..." compiles to 1 SKTextBlob instead of 46!).
        SKFont? boxBatchFont = null;
        List<ushort>? boxBatchGlyphs = null;
        List<SKPoint>? boxBatchPositions = null;

        void FlushBoxBatch()
        {
            if (boxBatchFont is null || boxBatchGlyphs is null || boxBatchGlyphs.Count == 0 || boxBatchPositions is null)
            {
                return;
            }

            using var builder = new SKTextBlobBuilder();
            SKPositionedRunBuffer run = builder.AllocatePositionedRun(boxBatchFont, boxBatchGlyphs.Count);
            run.SetGlyphs(CollectionsMarshal.AsSpan(boxBatchGlyphs));
            run.SetPositions(CollectionsMarshal.AsSpan(boxBatchPositions));
            SKTextBlob? blob = builder.Build();
            if (blob is not null)
            {
                segments.Add(new DrawPlanSegment(blob, null, 0f, null));
            }

            boxBatchFont = null;
            boxBatchGlyphs.Clear();
            boxBatchPositions.Clear();
        }

        SKTypeface? activeFallback = null;
        int runStart = 0;
        int i = 0;
        while (i < span.Length)
        {
            int cpStart = i;
            int codePoint = DecodeCodePoint(span, ref i);
            if (IsBoxDrawingOrGeometricSymbol(codePoint))
            {
                if (cpStart > runStart)
                {
                    FlushBoxBatch();
                    cursorX += AppendShapedRunSegmentLocked(segments, span[runStart..cpStart], cursorX, entry, activeFallback, style);
                }

                fullWidthAdvance ??= GetFullWidthAdvanceLocked(entry);
                float targetAdv = fullWidthAdvance.Value;

                SKFont? boxFont = null;
                ushort gid = entry.Glyphs.GetGlyph(entry.Font, codePoint);
                if (gid != 0)
                {
                    boxFont = entry.Font;
                }
                else
                {
                    SKTypeface? fbTf = _fontRegistry.ResolveCharacterFallback(codePoint, style);
                    if (fbTf is not null)
                    {
                        SKFont fbFont = GetOrCreateFallbackFontLocked(fbTf, entry, style);
                        GlyphIdCache fbGlyphs = GetOrCreateGlyphCacheLocked(fbTf);
                        ushort fbGid = fbGlyphs.GetGlyph(fbFont, codePoint);
                        if (fbGid != 0)
                        {
                            gid = fbGid;
                            boxFont = fbFont;
                        }
                    }
                }

                if (boxFont is not null && gid != 0)
                {
                    Span<ushort> gSpan = [gid];
                    Span<float> wSpan = [0f];
                    boxFont.GetGlyphWidths(gSpan, wSpan, Span<SKRect>.Empty);
                    float offset = wSpan[0] > 0f && wSpan[0] < targetAdv
                        ? (targetAdv - wSpan[0]) * 0.5f
                        : 0f;

                    if (boxBatchFont is not null && !ReferenceEquals(boxBatchFont, boxFont))
                    {
                        FlushBoxBatch();
                    }

                    boxBatchFont = boxFont;
                    boxBatchGlyphs ??= new List<ushort>(16);
                    boxBatchPositions ??= new List<SKPoint>(16);
                    boxBatchGlyphs.Add(gid);
                    boxBatchPositions.Add(new SKPoint(cursorX + offset, 0f));
                }
                else
                {
                    FlushBoxBatch();
                    segments.Add(new DrawPlanSegment(null, char.ConvertFromUtf32(codePoint), cursorX, entry.Font));
                }

                cursorX += targetAdv;
                activeFallback = null;
                runStart = i;
                continue;
            }

            if (boxBatchFont is not null)
            {
                FlushBoxBatch();
            }

            SKTypeface? neededFallback = codePoint >= 0x20 && entry.Glyphs.GetGlyph(entry.Font, codePoint) == 0
                ? _fontRegistry.ResolveCharacterFallback(codePoint, style)
                : null;

            if (!ReferenceEquals(neededFallback, activeFallback))
            {
                if (cpStart > runStart)
                {
                    cursorX += AppendShapedRunSegmentLocked(segments, span[runStart..cpStart], cursorX, entry, activeFallback, style);
                }

                activeFallback = neededFallback;
                runStart = cpStart;
            }
        }

        if (runStart < span.Length)
        {
            FlushBoxBatch();
            cursorX += AppendShapedRunSegmentLocked(segments, span[runStart..], cursorX, entry, activeFallback, style);
        }

        FlushBoxBatch();
        return new CachedDrawPlan(cursorX, segments.Count == 0 ? [] : [.. segments]);
    }

    private float AppendShapedRunSegmentLocked(
        List<DrawPlanSegment> segments,
        ReadOnlySpan<char> slice,
        float startX,
        CachedFontEntry primary,
        SKTypeface? fallbackTypeface,
        FontStyleFlags style)
    {
        if (slice.IsEmpty)
        {
            return 0f;
        }

        SKFont skFont;
        HarfBuzzTypefaceData? hbData;
        if (fallbackTypeface is null)
        {
            skFont = primary.Font;
            hbData = primary.HbData;
        }
        else
        {
            skFont = GetOrCreateFallbackFontLocked(fallbackTypeface, primary, style);
            hbData = GetOrCreateHarfBuzzLocked(fallbackTypeface);
        }

        if (hbData is not null)
        {
            _reusableHbBuffer.ClearContents();
            _reusableHbBuffer.AddUtf16(slice);
            _reusableHbBuffer.GuessSegmentProperties();
            hbData.Font.Shape(_reusableHbBuffer);

            ReadOnlySpan<GlyphInfo> infos = _reusableHbBuffer.GetGlyphInfoSpan();
            ReadOnlySpan<GlyphPosition> positions = _reusableHbBuffer.GetGlyphPositionSpan();
            if (infos.Length > 0)
            {
                float scale = skFont.Size / hbData.UnitsPerEm;
                ushort[] glyphArray = new ushort[infos.Length];
                SKPoint[] posArray = new SKPoint[infos.Length];

                float cursorX = startX;
                for (int g = 0; g < infos.Length; g++)
                {
                    glyphArray[g] = (ushort)infos[g].Codepoint;
                    float gx = cursorX + (positions[g].XOffset * scale);
                    float gy = -(positions[g].YOffset * scale);
                    posArray[g] = new SKPoint(gx, gy);
                    cursorX += positions[g].XAdvance * scale;
                }

                using var builder = new SKTextBlobBuilder();
                SKPositionedRunBuffer run = builder.AllocatePositionedRun(skFont, infos.Length);
                run.SetGlyphs(glyphArray);
                run.SetPositions(posArray);

                SKTextBlob? blob = builder.Build();
                if (blob is not null)
                {
                    segments.Add(new DrawPlanSegment(blob, null, 0f, null));
                }

                return cursorX - startX;
            }
        }

        string str = slice.ToString();
        segments.Add(new DrawPlanSegment(null, str, startX, skFont));
        return MeasureShapedSliceWidthLocked(slice, skFont, hbData);
    }

    private void DrawDecorationsLocked(
        SKCanvas canvas,
        float startX,
        float baselineY,
        float width,
        CachedFontEntry entry,
        FontStyleFlags style,
        SKColor color)
    {
        SKFontMetrics metrics = entry.Metrics;
        float fontSize = entry.Font.Size;
        float thickness = MathF.Max(1f, entry.IsCrispTileMode ? MathF.Round(fontSize / 16f) : fontSize / 16f);
        _reusableStrokePaint.Color = color;
        _reusableStrokePaint.StrokeWidth = thickness;
        _reusableStrokePaint.IsAntialias = !entry.IsCrispTileMode;

        if ((style & FontStyleFlags.Underline) != 0)
        {
            float uy = baselineY + (metrics.UnderlinePosition ?? (fontSize * 0.12f));
            if (entry.IsCrispTileMode)
            {
                uy = MathF.Round(uy);
            }

            canvas.DrawLine(startX, uy, startX + width, uy, _reusableStrokePaint);
        }

        if ((style & FontStyleFlags.Strikeout) != 0)
        {
            float sy = baselineY + (metrics.StrikeoutPosition ?? (-fontSize * 0.3f));
            if (entry.IsCrispTileMode)
            {
                sy = MathF.Round(sy);
            }

            canvas.DrawLine(startX, sy, startX + width, sy, _reusableStrokePaint);
        }
    }
}
