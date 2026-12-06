using Hypera.Rendering;
using SkiaSharp;

namespace Hypera.Input.Rendering;

/// <summary>
/// Shared SkiaSharp 4.x overlay renderer for spatial focus outlines (<c>#14b8a6</c>),
/// virtual software cursors (using <see cref="SKPathBuilder"/>), and scrollback / mode badges.
/// Compatible with SkiaSharp 4.x without obsolete <see cref="SKPath"/> methods or removed <c>DrawDRRect</c>.
/// </summary>
public static class InputOverlayRenderer
{
    public static readonly SKColor DefaultFocusAccentColor = new(20, 184, 166, 240); // #14b8a6
    private static readonly SKColor FocusShadowColor = new(0, 0, 0, 175);
    private static readonly SKColor BadgeBgColor = new(15, 23, 42, 215);
    private static readonly SKColor BadgeStrokeColor = new(20, 184, 166, 220);
    private static readonly SKColor BadgeTextColor = new(226, 232, 240, 255);
    private static readonly SKColor CursorOutlineColor = new(15, 23, 42, 240);
    private static readonly SKColor CursorInteractiveFillColor = new(45, 212, 191, 255);

    /// <summary>
    /// Draws a crisp double-ring focus outline around <paramref name="bounds"/> using outer shadow
    /// and teal accent (#14b8a6 by default).
    /// </summary>
    public static void DrawFocusOutline(
        SKCanvas canvas,
        LogicalRect bounds,
        SKColor? accentColor = null,
        float cornerRadius = 3f)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return;
        }

        var rect = new SKRect(bounds.X - 2f, bounds.Y - 2f, bounds.Right + 2f, bounds.Bottom + 2f);
        float radius = MathF.Max(0f, cornerRadius);

        using var shadowPaint = new SKPaint
        {
            Color = FocusShadowColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3.5f,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, radius, radius, shadowPaint);

        using var borderPaint = new SKPaint
        {
            Color = accentColor ?? DefaultFocusAccentColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.75f,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, radius, radius, borderPaint);
    }

    /// <summary>
    /// Draws a crisp filled rounded ring via <c>ClipRoundRect(Difference) + DrawRoundRect</c>
    /// (SkiaSharp 4.x replacement for <c>SKCanvas.DrawDRRect</c>).
    /// </summary>
    public static void DrawFilledFocusRing(
        SKCanvas canvas,
        LogicalRect bounds,
        float thickness = 2f,
        float cornerRadius = 4f,
        SKColor? color = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (bounds.Width <= 0f || bounds.Height <= 0f || thickness <= 0f)
        {
            return;
        }

        var innerRect = new SKRect(bounds.X - 1f, bounds.Y - 1f, bounds.Right + 1f, bounds.Bottom + 1f);
        var outerRect = new SKRect(innerRect.Left - thickness, innerRect.Top - thickness, innerRect.Right + thickness, innerRect.Bottom + thickness);
        float innerRadius = MathF.Max(0f, cornerRadius);
        float outerRadius = innerRadius + thickness;

        using var innerRRect = new SKRoundRect(innerRect, innerRadius);
        using var outerRRect = new SKRoundRect(outerRect, outerRadius);
        using var fillPaint = new SKPaint
        {
            Color = color ?? DefaultFocusAccentColor,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };

        canvas.Save();
        try
        {
            canvas.ClipRoundRect(innerRRect, SKClipOperation.Difference, antialias: true);
            canvas.DrawRoundRect(outerRRect, fillPaint);
        }
        finally
        {
            canvas.Restore();
        }
    }

    /// <summary>
    /// Draws a high-contrast vector software pointer arrow constructed via <see cref="SKPathBuilder"/>.
    /// Tints teal when hovering over an interactive button or open OSK.
    /// </summary>
    public static void DrawSoftwareCursor(SKCanvas canvas, float x, float y, bool interactive)
    {
        ArgumentNullException.ThrowIfNull(canvas);

        using var builder = new SKPathBuilder();
        builder.MoveTo(x, y);
        builder.LineTo(x, y + 17f);
        builder.LineTo(x + 4.5f, y + 13f);
        builder.LineTo(x + 8f, y + 19.5f);
        builder.LineTo(x + 10.5f, y + 18.2f);
        builder.LineTo(x + 7f, y + 11.8f);
        builder.LineTo(x + 12.5f, y + 11.8f);
        builder.Close();
        using SKPath arrow = builder.Detach();

        using var outlinePaint = new SKPaint
        {
            Color = CursorOutlineColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.5f,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        using var fillPaint = new SKPaint
        {
            Color = interactive ? CursorInteractiveFillColor : SKColors.White,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };

        canvas.DrawPath(arrow, outlinePaint);
        canvas.DrawPath(arrow, fillPaint);
    }

    /// <summary>
    /// Draws the top-right <c>SCROLL +N</c> indicator badge when viewing console history lines.
    /// </summary>
    public static void DrawScrollBadge(
        SKCanvas canvas,
        int viewportWidth,
        int scrollOffsetLines,
        SKTypeface? uiTypeface = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (scrollOffsetLines <= 0 || viewportWidth <= 0)
        {
            return;
        }

        DrawTopRightBadge(canvas, viewportWidth, $"SCROLL +{scrollOffsetLines}", topOffset: 8f, uiTypeface);
    }

    /// <summary>
    /// Draws a compact top-right status badge (e.g. <c>NAV</c>, <c>INPUT</c>, <c>PAD</c>).
    /// </summary>
    public static void DrawTopRightBadge(
        SKCanvas canvas,
        int viewportWidth,
        string label,
        float topOffset = 8f,
        SKTypeface? uiTypeface = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (string.IsNullOrWhiteSpace(label) || viewportWidth <= 0)
        {
            return;
        }

        using var font = new SKFont(uiTypeface ?? SKTypeface.Default, 12f) { Edging = SKFontEdging.Antialias };
        float textW = font.MeasureText(label);
        const float padX = 8f;
        float badgeW = textW + (padX * 2f);
        const float badgeH = 22f;
        var rect = new SKRect(viewportWidth - badgeW - 8f, topOffset, viewportWidth - 8f, topOffset + badgeH);

        using var bgPaint = new SKPaint { Color = BadgeBgColor, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var strokePaint = new SKPaint { Color = BadgeStrokeColor, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        using var textPaint = new SKPaint { Color = BadgeTextColor, IsAntialias = true };

        canvas.DrawRoundRect(rect, 4f, 4f, bgPaint);
        canvas.DrawRoundRect(rect, 4f, 4f, strokePaint);
        SKFontMetrics metrics = font.Metrics;
        float baselineY = rect.MidY - ((metrics.Ascent + metrics.Descent) * 0.5f);
        canvas.DrawText(label, rect.MidX, baselineY, SKTextAlign.Center, font, textPaint);
    }
}
