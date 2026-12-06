using SkiaSharp;

namespace Hypera.Input.Osk;

public enum OskHitKind : byte
{
    None = 0,
    PanelBackground = 1,
    Tab = 2,
    Candidate = 3,
    CandidatePrevPage = 4,
    CandidateNextPage = 5,
    Key = 6,
}

public readonly record struct OskHitResult(
    OskHitKind Kind,
    OskTab Tab = OskTab.Lower,
    int Index = -1,
    int Row = -1,
    int Col = -1);

/// <summary>
/// Shared SkiaSharp 4.x renderer and hit-tester for <see cref="OskSession"/> (usable by Libretro, WinForms, and WPF).
/// Renders a dark translucent Slate &amp; Teal panel with header preview, clickable tab strip,
/// IME composition &amp; paginated candidate bar (for <c>拼</c> / <c>あ</c>), and weighted key grid.
/// </summary>
public static class SkiaOnScreenKeyboardRenderer
{
    // Slate & Teal palette matching Hypera desktop/web dark theme
    private static readonly SKColor PanelBgColor = new(15, 23, 42, 235);
    private static readonly SKColor PanelBorderColor = new(51, 65, 85, 255);
    private static readonly SKColor HeaderBgColor = new(30, 41, 59, 235);
    private static readonly SKColor StripBgColor = new(20, 30, 48, 240);
    private static readonly SKColor TabBgColor = new(30, 41, 59, 230);
    private static readonly SKColor TabActiveBgColor = new(13, 148, 136, 245);
    private static readonly SKColor CandBgColor = new(30, 41, 59, 245);
    private static readonly SKColor KeyBgColor = new(30, 41, 59, 245);
    private static readonly SKColor KeyActionBgColor = new(51, 65, 85, 245);
    private static readonly SKColor KeyPrimaryBgColor = new(13, 148, 136, 245);
    private static readonly SKColor KeyDangerBgColor = new(127, 29, 29, 235);
    private static readonly SKColor KeyActiveToggleBgColor = new(15, 118, 110, 245);
    private static readonly SKColor SelectedBgColor = new(20, 184, 166, 90);
    private static readonly SKColor SelectedBorderColor = new(20, 184, 166, 255); // #14b8a6
    private static readonly SKColor KeyBorderColor = new(71, 85, 105, 210);
    private static readonly SKColor TextPrimaryColor = new(241, 245, 249, 255);
    private static readonly SKColor TextMutedColor = new(148, 163, 184, 255);
    private static readonly SKColor TextDisabledColor = new(100, 116, 139, 170);
    private static readonly SKColor AccentTealColor = new(45, 212, 191, 255);
    private static readonly SKColor BadgeBgColor = new(15, 23, 42, 200);

    private readonly record struct TabLayoutEntry(OskTabDescriptor Descriptor, SKRect Rect);
    private readonly record struct CandidateLayoutEntry(int Index, string Text, SKRect Rect);
    private readonly record struct KeyLayoutEntry(int Row, int Col, SKRect Rect, OskKey Key);

    private sealed class ComputedLayout
    {
        public SKRect PanelRect;
        public SKRect HeaderRect;
        public SKRect TabStripRect;
        public bool HasCandidateStrip;
        public SKRect CandidateStripRect;
        public SKRect CandidateReadingRect;
        public SKRect CandidatePrevRect;
        public SKRect CandidateNextRect;
        public SKRect CandidatePageLabelRect;
        public List<TabLayoutEntry> Tabs = [];
        public List<CandidateLayoutEntry> Candidates = [];
        public List<KeyLayoutEntry> Keys = [];
    }

    public static bool ContainsPoint(
        OskSession session,
        float logicalX,
        float logicalY,
        int viewportWidth,
        int viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsOpen || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return false;
        }

        SKRect panelRect = ComputePanelRect(session.ActiveTab, viewportWidth, viewportHeight);
        return panelRect.Contains(logicalX, logicalY);
    }

    public static OskHitResult HitTest(
        OskSession session,
        float logicalX,
        float logicalY,
        int viewportWidth,
        int viewportHeight,
        SKTypeface? uiTypeface = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsOpen || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return default;
        }

        ComputedLayout layout = ComputeLayout(session, viewportWidth, viewportHeight, uiTypeface);
        if (!layout.PanelRect.Contains(logicalX, logicalY))
        {
            return default;
        }

        for (int i = 0; i < layout.Tabs.Count; i++)
        {
            TabLayoutEntry tab = layout.Tabs[i];
            if (tab.Descriptor.Enabled && tab.Rect.Contains(logicalX, logicalY))
            {
                return new OskHitResult(OskHitKind.Tab, Tab: tab.Descriptor.Tab, Index: i);
            }
        }

        if (layout.HasCandidateStrip && layout.CandidateStripRect.Contains(logicalX, logicalY))
        {
            if (layout.CandidatePrevRect.Width > 0f && layout.CandidatePrevRect.Contains(logicalX, logicalY))
            {
                return new OskHitResult(OskHitKind.CandidatePrevPage);
            }

            if (layout.CandidateNextRect.Width > 0f && layout.CandidateNextRect.Contains(logicalX, logicalY))
            {
                return new OskHitResult(OskHitKind.CandidateNextPage);
            }

            for (int i = 0; i < layout.Candidates.Count; i++)
            {
                if (layout.Candidates[i].Rect.Contains(logicalX, logicalY))
                {
                    return new OskHitResult(OskHitKind.Candidate, Index: layout.Candidates[i].Index);
                }
            }
        }

        for (int i = 0; i < layout.Keys.Count; i++)
        {
            KeyLayoutEntry entry = layout.Keys[i];
            if (entry.Rect.Contains(logicalX, logicalY))
            {
                return new OskHitResult(OskHitKind.Key, Row: entry.Row, Col: entry.Col);
            }
        }

        return new OskHitResult(OskHitKind.PanelBackground);
    }

    public static OskAction HandlePointerClick(
        OskSession session,
        float logicalX,
        float logicalY,
        int viewportWidth,
        int viewportHeight,
        SKTypeface? uiTypeface = null)
    {
        OskHitResult hit = HitTest(session, logicalX, logicalY, viewportWidth, viewportHeight, uiTypeface);
        return ApplyHit(session, hit);
    }

    public static OskAction ApplyHit(OskSession session, OskHitResult hit)
    {
        ArgumentNullException.ThrowIfNull(session);
        return hit.Kind switch
        {
            OskHitKind.Tab => session.SwitchTab(hit.Tab)
                ? new OskAction(OskActionKind.TabChanged, hit.Tab.ToString())
                : default,
            OskHitKind.Candidate => session.SelectCandidate(hit.Index),
            OskHitKind.CandidatePrevPage => session.PreviousCandidatePage()
                ? new OskAction(OskActionKind.CompositionChanged, session.DisplayComposition)
                : default,
            OskHitKind.CandidateNextPage => session.NextCandidatePage()
                ? new OskAction(OskActionKind.CompositionChanged, session.DisplayComposition)
                : default,
            OskHitKind.Key => session.ActivateKey(hit.Row, hit.Col),
            _ => default,
        };
    }

    public static void Render(
        SKCanvas canvas,
        OskSession session,
        int viewportWidth,
        int viewportHeight,
        string currentBuffer,
        string? promptHint = null,
        SKTypeface? uiTypeface = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsOpen || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        currentBuffer ??= string.Empty;
        SKTypeface effectiveTypeface = uiTypeface ?? SKTypeface.Default;
        ComputedLayout layout = ComputeLayout(session, viewportWidth, viewportHeight, effectiveTypeface);

        float panelRadius = Math.Clamp(layout.PanelRect.Height * 0.035f, 6f, 12f);
        using var panelRRect = new SKRoundRect(layout.PanelRect, panelRadius);

        using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        using var strokePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeWidth = 1.5f };

        // 1. Panel background & border
        fillPaint.Color = PanelBgColor;
        canvas.DrawRoundRect(panelRRect, fillPaint);
        strokePaint.Color = PanelBorderColor;
        canvas.DrawRoundRect(panelRRect, strokePaint);

        // 2. Header bar (prompt hint + live committed buffer + uncommitted composition preview + active badge)
        RenderHeader(canvas, session, layout.HeaderRect, currentBuffer, promptHint, effectiveTypeface, fillPaint, strokePaint);

        // 3. Clickable tab strip
        RenderTabStrip(canvas, session, layout.Tabs, effectiveTypeface, fillPaint, strokePaint);

        // 4. Optional IME candidate bar (Pinyin / Hiragana)
        if (layout.HasCandidateStrip)
        {
            RenderCandidateStrip(canvas, session, layout, effectiveTypeface, fillPaint, strokePaint);
        }

        // 5. Key grid
        int maxRow = layout.Keys.Count > 0 ? layout.Keys[^1].Row : 0;
        int clampedRow = Math.Clamp(session.Row, 0, maxRow);
        float baseKeyFontSize = Math.Clamp(
            layout.Keys.Count > 0 ? layout.Keys[0].Rect.Height * 0.44f : 14f,
            10f,
            20f);

        using var keyFont = new SKFont(effectiveTypeface, baseKeyFontSize) { Edging = SKFontEdging.Antialias };
        using var smallKeyFont = new SKFont(effectiveTypeface, MathF.Max(9.5f, baseKeyFontSize * 0.78f)) { Edging = SKFontEdging.Antialias };

        for (int i = 0; i < layout.Keys.Count; i++)
        {
            KeyLayoutEntry entry = layout.Keys[i];
            bool isSelected = !session.InCandidateBar && entry.Row == clampedRow && entry.Col == session.Col;
            RenderKey(canvas, entry.Rect, entry.Key, isSelected, keyFont, smallKeyFont, fillPaint, strokePaint);
        }
    }

    public static void RenderCompactInputBar(
        SKCanvas canvas,
        int viewportWidth,
        int viewportHeight,
        string currentBuffer,
        string? promptHint = null,
        SKTypeface? uiTypeface = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        currentBuffer ??= string.Empty;
        float barWidth = MathF.Min(720f, viewportWidth * 0.90f);
        float barHeight = Math.Clamp(viewportHeight * 0.08f, 34f, 48f);
        float bottomMargin = Math.Clamp(viewportHeight * 0.025f, 8f, 18f);
        float left = (viewportWidth - barWidth) * 0.5f;
        float top = Math.Max(4f, viewportHeight - barHeight - bottomMargin);
        var barRect = new SKRect(left, top, left + barWidth, top + barHeight);

        using var barRRect = new SKRoundRect(barRect, 8f);
        using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true, Color = new SKColor(15, 23, 42, 228) };
        using var strokePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeWidth = 1.5f, Color = SelectedBorderColor };

        canvas.DrawRoundRect(barRRect, fillPaint);
        canvas.DrawRoundRect(barRRect, strokePaint);

        SKTypeface effectiveTypeface = uiTypeface ?? SKTypeface.Default;
        float fontSize = Math.Clamp(barHeight * 0.40f, 12f, 18f);
        using var font = new SKFont(effectiveTypeface, fontSize) { Edging = SKFontEdging.Antialias };

        float padX = 12f;
        float textLeft = barRect.Left + padX;
        float rightEdge = barRect.Right - padX;
        float baselineY = ComputeCenteredBaselineY(font, barRect);

        if (!string.IsNullOrWhiteSpace(promptHint))
        {
            float maxHintWidth = barWidth * 0.38f;
            string hintText = EllipsizeStartOrEnd(promptHint.Trim(), font, maxHintWidth, ellipsizeStart: false);
            fillPaint.Color = TextMutedColor;
            canvas.DrawText(hintText, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
            textLeft += font.MeasureText(hintText) + 12f;
        }

        float availableInputWidth = MathF.Max(40f, rightEdge - textLeft);
        string inputDisplay = BuildInputDisplayString(currentBuffer, string.Empty, font, availableInputWidth);
        fillPaint.Color = TextPrimaryColor;
        canvas.DrawText(inputDisplay, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
    }

    private static void RenderHeader(
        SKCanvas canvas,
        OskSession session,
        SKRect headerRect,
        string currentBuffer,
        string? promptHint,
        SKTypeface typeface,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        using var headerRRect = new SKRoundRect(headerRect, 6f);
        fillPaint.Color = HeaderBgColor;
        canvas.DrawRoundRect(headerRRect, fillPaint);
        strokePaint.Color = PanelBorderColor;
        strokePaint.StrokeWidth = 1f;
        canvas.DrawRoundRect(headerRRect, strokePaint);

        float fontSize = Math.Clamp(headerRect.Height * 0.44f, 11f, 17f);
        float badgeFontSize = Math.Clamp(headerRect.Height * 0.31f, 9f, 12.5f);
        using var font = new SKFont(typeface, fontSize) { Edging = SKFontEdging.Antialias };
        using var badgeFont = new SKFont(typeface, badgeFontSize) { Edging = SKFontEdging.Antialias };

        string activeBadge = OskLayoutModel.GetTabDisplayBadge(session.ActiveTab);
        if (session.ActiveTab == OskTab.Presets && session.PresetPageCount > 1)
        {
            activeBadge = $"{activeBadge} {session.PresetPage + 1}/{session.PresetPageCount}";
        }
        else if (session.ActiveTab == OskTab.Hiragana && session.RomajiMode)
        {
            activeBadge = "あ Ro";
        }
        else if (session.ActiveTab is OskTab.Hiragana or OskTab.Katakana && session.KanaVoicing != KanaVoicingMode.Plain)
        {
            string mod = session.KanaVoicing switch
            {
                KanaVoicingMode.Dakuten => "゛",
                KanaVoicingMode.Handakuten => "゜",
                KanaVoicingMode.Small => "小",
                _ => string.Empty,
            };
            activeBadge = $"{activeBadge} {mod}";
        }

        float badgePaddingX = 8f;
        float badgeWidth = badgeFont.MeasureText(activeBadge) + (badgePaddingX * 2f);
        float badgeHeight = MathF.Min(headerRect.Height - 6f, badgeFontSize + 9f);
        float badgeRight = headerRect.Right - 8f;
        float badgeTop = headerRect.MidY - (badgeHeight * 0.5f);
        var badgeRect = new SKRect(badgeRight - badgeWidth, badgeTop, badgeRight, badgeTop + badgeHeight);

        using var badgeRRect = new SKRoundRect(badgeRect, 5f);
        fillPaint.Color = BadgeBgColor;
        canvas.DrawRoundRect(badgeRRect, fillPaint);
        strokePaint.Color = SelectedBorderColor;
        strokePaint.StrokeWidth = 1f;
        canvas.DrawRoundRect(badgeRRect, strokePaint);

        fillPaint.Color = AccentTealColor;
        canvas.DrawText(activeBadge, badgeRect.MidX, ComputeCenteredBaselineY(badgeFont, badgeRect), SKTextAlign.Center, badgeFont, fillPaint);

        float textLeft = headerRect.Left + 10f;
        float textRight = badgeRect.Left - 10f;
        float baselineY = ComputeCenteredBaselineY(font, headerRect);

        if (!string.IsNullOrWhiteSpace(promptHint) && headerRect.Width >= 320f)
        {
            float maxHintWidth = MathF.Min((textRight - textLeft) * 0.34f, 190f);
            if (maxHintWidth >= 48f)
            {
                string hint = EllipsizeStartOrEnd(promptHint.Trim(), font, maxHintWidth, ellipsizeStart: false);
                fillPaint.Color = TextMutedColor;
                canvas.DrawText(hint, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
                textLeft += font.MeasureText(hint) + 10f;
            }
        }

        float inputWidth = MathF.Max(36f, textRight - textLeft);
        string comp = session.DisplayComposition;
        if (comp.Length == 0)
        {
            string displayInput = BuildInputDisplayString(currentBuffer, string.Empty, font, inputWidth);
            fillPaint.Color = TextPrimaryColor;
            canvas.DrawText(displayInput, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
            return;
        }

        string compWithCursor = $"[{comp}]_";
        float compW = font.MeasureText(compWithCursor);
        float prefixAvail = MathF.Max(0f, inputWidth - compW);
        string prefix = $"> {currentBuffer}";
        if (prefixAvail >= font.MeasureText("> "))
        {
            if (font.MeasureText(prefix) > prefixAvail)
            {
                string trimmedBody = EllipsizeStartOrEnd(currentBuffer, font, MathF.Max(8f, prefixAvail - font.MeasureText("> ")), ellipsizeStart: true);
                prefix = $"> {trimmedBody}";
            }

            fillPaint.Color = TextPrimaryColor;
            canvas.DrawText(prefix, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
            textLeft += font.MeasureText(prefix);
        }

        string compDraw = EllipsizeStartOrEnd(compWithCursor, font, MathF.Max(20f, textRight - textLeft), ellipsizeStart: true);
        fillPaint.Color = AccentTealColor;
        canvas.DrawText(compDraw, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
    }

    private static void RenderTabStrip(
        SKCanvas canvas,
        OskSession session,
        List<TabLayoutEntry> tabs,
        SKTypeface typeface,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        if (tabs.Count == 0)
        {
            return;
        }

        float fontSize = Math.Clamp(tabs[0].Rect.Height * 0.52f, 9.5f, 13.5f);
        using var font = new SKFont(typeface, fontSize) { Edging = SKFontEdging.Antialias };

        for (int i = 0; i < tabs.Count; i++)
        {
            TabLayoutEntry entry = tabs[i];
            bool active = entry.Descriptor.Tab == session.ActiveTab;
            bool enabled = entry.Descriptor.Enabled;

            using var rrect = new SKRoundRect(entry.Rect, 4f);
            fillPaint.Color = active ? TabActiveBgColor : TabBgColor;
            canvas.DrawRoundRect(rrect, fillPaint);

            strokePaint.Color = active ? AccentTealColor : KeyBorderColor;
            strokePaint.StrokeWidth = active ? 1.4f : 0.9f;
            canvas.DrawRoundRect(rrect, strokePaint);

            fillPaint.Color = !enabled ? TextDisabledColor : TextPrimaryColor;
            canvas.DrawText(entry.Descriptor.Label, entry.Rect.MidX, ComputeCenteredBaselineY(font, entry.Rect), SKTextAlign.Center, font, fillPaint);
        }
    }

    private static void RenderCandidateStrip(
        SKCanvas canvas,
        OskSession session,
        ComputedLayout layout,
        SKTypeface typeface,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        SKRect strip = layout.CandidateStripRect;
        using var stripRRect = new SKRoundRect(strip, 5f);
        fillPaint.Color = StripBgColor;
        canvas.DrawRoundRect(stripRRect, fillPaint);
        strokePaint.Color = session.InCandidateBar ? SelectedBorderColor : PanelBorderColor;
        strokePaint.StrokeWidth = session.InCandidateBar ? 1.5f : 1f;
        canvas.DrawRoundRect(stripRRect, strokePaint);

        float fontSize = Math.Clamp(strip.Height * 0.48f, 10f, 15.5f);
        float hintFontSize = Math.Clamp(strip.Height * 0.36f, 8.5f, 11.5f);
        using var font = new SKFont(typeface, fontSize) { Edging = SKFontEdging.Antialias };
        using var hintFont = new SKFont(typeface, hintFontSize) { Edging = SKFontEdging.Antialias };

        // Reading pill on the left
        string reading = session.DisplayComposition;
        string readingText = reading.Length > 0
            ? EllipsizeStartOrEnd(reading, hintFont, MathF.Max(16f, layout.CandidateReadingRect.Width - 6f), ellipsizeStart: true)
            : (session.ActiveTab == OskTab.Pinyin ? "pinyin..." : (session.RomajiMode ? "romaji..." : "かな..."));
        fillPaint.Color = reading.Length > 0 ? AccentTealColor : TextMutedColor;
        canvas.DrawText(readingText, layout.CandidateReadingRect.Left + 4f, ComputeCenteredBaselineY(hintFont, layout.CandidateReadingRect), SKTextAlign.Left, hintFont, fillPaint);

        // Prev / Next page buttons (L1 / R1)
        bool hasMultiPage = session.CandidatePageCount > 1;
        RenderPageButton(canvas, layout.CandidatePrevRect, "◀ L1", hasMultiPage, hintFont, fillPaint, strokePaint);
        RenderPageButton(canvas, layout.CandidateNextRect, "R1 ▶", hasMultiPage, hintFont, fillPaint, strokePaint);

        if (layout.CandidatePageLabelRect.Width > 0f && session.CandidatePageCount > 0)
        {
            string pageText = $"{session.CandidatePage + 1}/{session.CandidatePageCount}";
            fillPaint.Color = TextMutedColor;
            canvas.DrawText(pageText, layout.CandidatePageLabelRect.MidX, ComputeCenteredBaselineY(hintFont, layout.CandidatePageLabelRect), SKTextAlign.Center, hintFont, fillPaint);
        }

        // Candidate chips
        for (int i = 0; i < layout.Candidates.Count; i++)
        {
            CandidateLayoutEntry cand = layout.Candidates[i];
            bool selected = session.InCandidateBar && cand.Index == session.CandidateIndex;
            using var chipRRect = new SKRoundRect(cand.Rect, 4f);

            fillPaint.Color = selected ? SelectedBgColor : CandBgColor;
            canvas.DrawRoundRect(chipRRect, fillPaint);

            strokePaint.Color = selected ? SelectedBorderColor : KeyBorderColor;
            strokePaint.StrokeWidth = selected ? 2f : 0.9f;
            canvas.DrawRoundRect(chipRRect, strokePaint);

            string label = EllipsizeStartOrEnd(cand.Text, font, MathF.Max(10f, cand.Rect.Width - 8f), ellipsizeStart: false);
            fillPaint.Color = TextPrimaryColor;
            canvas.DrawText(label, cand.Rect.MidX, ComputeCenteredBaselineY(font, cand.Rect), SKTextAlign.Center, font, fillPaint);
        }
    }

    private static void RenderPageButton(
        SKCanvas canvas,
        SKRect rect,
        string label,
        bool enabled,
        SKFont font,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }

        using var rrect = new SKRoundRect(rect, 4f);
        fillPaint.Color = enabled ? KeyActionBgColor : TabBgColor;
        canvas.DrawRoundRect(rrect, fillPaint);
        strokePaint.Color = KeyBorderColor;
        strokePaint.StrokeWidth = 0.8f;
        canvas.DrawRoundRect(rrect, strokePaint);

        fillPaint.Color = enabled ? TextPrimaryColor : TextDisabledColor;
        canvas.DrawText(label, rect.MidX, ComputeCenteredBaselineY(font, rect), SKTextAlign.Center, font, fillPaint);
    }

    private static void RenderKey(
        SKCanvas canvas,
        SKRect rect,
        OskKey key,
        bool isSelected,
        SKFont normalFont,
        SKFont smallFont,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        float radius = Math.Clamp(MathF.Min(rect.Width, rect.Height) * 0.16f, 4f, 8f);
        using var rrect = new SKRoundRect(rect, radius);

        fillPaint.Color = key.Style switch
        {
            OskKeyVisualStyle.Primary => KeyPrimaryBgColor,
            OskKeyVisualStyle.Danger => KeyDangerBgColor,
            OskKeyVisualStyle.ActiveToggle => KeyActiveToggleBgColor,
            OskKeyVisualStyle.Action => KeyActionBgColor,
            _ => KeyBgColor,
        };
        canvas.DrawRoundRect(rrect, fillPaint);

        if (isSelected)
        {
            fillPaint.Color = SelectedBgColor;
            canvas.DrawRoundRect(rrect, fillPaint);
            strokePaint.Color = SelectedBorderColor;
            strokePaint.StrokeWidth = 2.2f;
        }
        else
        {
            strokePaint.Color = key.Style == OskKeyVisualStyle.Primary ? AccentTealColor : KeyBorderColor;
            strokePaint.StrokeWidth = 1f;
        }

        canvas.DrawRoundRect(rrect, strokePaint);

        SKFont chosenFont = key.Label.Length > 2 ? smallFont : normalFont;
        float maxLabelWidth = MathF.Max(8f, rect.Width - 6f);
        string label = chosenFont.MeasureText(key.Label) > maxLabelWidth
            ? EllipsizeStartOrEnd(key.Label, chosenFont, maxLabelWidth, ellipsizeStart: false)
            : key.Label;

        fillPaint.Color = TextPrimaryColor;
        canvas.DrawText(label, rect.MidX, ComputeCenteredBaselineY(chosenFont, rect), SKTextAlign.Center, chosenFont, fillPaint);
    }

    private static ComputedLayout ComputeLayout(
        OskSession session,
        int viewportWidth,
        int viewportHeight,
        SKTypeface? typeface)
    {
        var layout = new ComputedLayout();
        SKRect panel = ComputePanelRect(session.ActiveTab, viewportWidth, viewportHeight);
        layout.PanelRect = panel;

        float padX = Math.Clamp(panel.Width * 0.018f, 6f, 14f);
        float padY = Math.Clamp(panel.Height * 0.025f, 5f, 11f);
        float gapX = Math.Clamp(panel.Width * 0.006f, 3f, 6f);
        float gapY = Math.Clamp(panel.Height * 0.014f, 3f, 6f);
        float innerWidth = MathF.Max(20f, panel.Width - (padX * 2f));
        float y = panel.Top + padY;

        // 1. Header bar
        float headerHeight = Math.Clamp(panel.Height * 0.13f, 24f, 38f);
        layout.HeaderRect = new SKRect(panel.Left + padX, y, panel.Right - padX, y + headerHeight);
        y = layout.HeaderRect.Bottom + gapY;

        // 2. Clickable tab strip
        float tabHeight = Math.Clamp(panel.Height * 0.095f, 20f, 28f);
        layout.TabStripRect = new SKRect(panel.Left + padX, y, panel.Right - padX, y + tabHeight);
        IReadOnlyList<OskTabDescriptor> tabs = session.GetTabs();
        if (tabs.Count > 0)
        {
            float tabGap = 3f;
            float tabW = MathF.Max(12f, (innerWidth - (tabGap * (tabs.Count - 1))) / tabs.Count);
            float tx = panel.Left + padX;
            for (int i = 0; i < tabs.Count; i++)
            {
                float w = i == tabs.Count - 1 ? (panel.Right - padX) - tx : tabW;
                layout.Tabs.Add(new TabLayoutEntry(tabs[i], new SKRect(tx, y, tx + w, y + tabHeight)));
                tx += w + tabGap;
            }
        }

        y = layout.TabStripRect.Bottom + gapY;

        // 3. Optional IME candidate strip
        if (session.IsImeTab)
        {
            layout.HasCandidateStrip = true;
            float candH = Math.Clamp(panel.Height * 0.115f, 24f, 34f);
            SKRect strip = new(panel.Left + padX, y, panel.Right - padX, y + candH);
            layout.CandidateStripRect = strip;

            float innerPad = 4f;
            float readingW = Math.Clamp(strip.Width * 0.16f, 52f, 118f);
            float pageBtnW = Math.Clamp(strip.Width * 0.068f, 30f, 48f);
            float pageLabelW = session.CandidatePageCount > 0 ? 34f : 0f;

            layout.CandidateReadingRect = new SKRect(strip.Left + innerPad, strip.Top + 2f, strip.Left + innerPad + readingW, strip.Bottom - 2f);
            float rightCursor = strip.Right - innerPad;
            layout.CandidateNextRect = new SKRect(rightCursor - pageBtnW, strip.Top + 3f, rightCursor, strip.Bottom - 3f);
            rightCursor = layout.CandidateNextRect.Left - 3f;

            if (pageLabelW > 0f)
            {
                layout.CandidatePageLabelRect = new SKRect(rightCursor - pageLabelW, strip.Top + 2f, rightCursor, strip.Bottom - 2f);
                rightCursor = layout.CandidatePageLabelRect.Left - 3f;
            }

            layout.CandidatePrevRect = new SKRect(rightCursor - pageBtnW, strip.Top + 3f, rightCursor, strip.Bottom - 3f);
            float chipsLeft = layout.CandidateReadingRect.Right + 4f;
            float chipsRight = layout.CandidatePrevRect.Left - 4f;
            float chipsAvail = MathF.Max(0f, chipsRight - chipsLeft);

            IReadOnlyList<string> cands = session.Candidates;
            if (cands.Count > 0 && chipsAvail > 16f)
            {
                float chipGap = 3f;
                int count = cands.Count;
                float fontSize = Math.Clamp(candH * 0.48f, 10f, 15.5f);
                using var measureFont = new SKFont(typeface ?? SKTypeface.Default, fontSize);

                float[] weights = new float[count];
                float totalW = 0f;
                for (int i = 0; i < count; i++)
                {
                    float w = MathF.Max(28f, measureFont.MeasureText(cands[i]) + 14f);
                    weights[i] = w;
                    totalW += w;
                }

                float usable = MathF.Max(10f, chipsAvail - (chipGap * (count - 1)));
                float scale = totalW > usable ? usable / totalW : MathF.Min(1.35f, usable / totalW);
                float cx = chipsLeft;
                for (int i = 0; i < count; i++)
                {
                    float w = weights[i] * scale;
                    if (cx + w > chipsRight)
                    {
                        w = chipsRight - cx;
                    }

                    if (w <= 4f)
                    {
                        break;
                    }

                    layout.Candidates.Add(new CandidateLayoutEntry(i, cands[i], new SKRect(cx, strip.Top + 3f, cx + w, strip.Bottom - 3f)));
                    cx += w + chipGap;
                }
            }

            y = strip.Bottom + gapY;
        }

        // 4. Key grid
        IReadOnlyList<IReadOnlyList<OskKey>> rows = session.GetCurrentRows();
        if (rows.Count == 0)
        {
            return layout;
        }

        float gridBottom = panel.Bottom - padY;
        float gridHeight = MathF.Max(20f, gridBottom - y);
        float rowHeight = (gridHeight - (gapY * Math.Max(0, rows.Count - 1))) / rows.Count;

        for (int r = 0; r < rows.Count; r++)
        {
            IReadOnlyList<OskKey> row = rows[r];
            if (row.Count == 0)
            {
                continue;
            }

            float totalWeight = 0f;
            for (int c = 0; c < row.Count; c++)
            {
                totalWeight += MathF.Max(0.25f, row[c].Weight);
            }

            float usableRowWidth = MathF.Max(10f, innerWidth - (gapX * Math.Max(0, row.Count - 1)));
            float unitWidth = usableRowWidth / totalWeight;
            float ry = y + (r * (rowHeight + gapY));
            float rx = panel.Left + padX;

            for (int c = 0; c < row.Count; c++)
            {
                float w = MathF.Max(0.25f, row[c].Weight) * unitWidth;
                if (c == row.Count - 1)
                {
                    w = (panel.Right - padX) - rx;
                }

                layout.Keys.Add(new KeyLayoutEntry(r, c, new SKRect(rx, ry, rx + w, ry + rowHeight), row[c]));
                rx += w + gapX;
            }
        }

        return layout;
    }

    private static SKRect ComputePanelRect(OskTab tab, int viewportWidth, int viewportHeight)
    {
        float panelWidth;
        float panelHeight;

        if (tab == OskTab.Numpad)
        {
            panelWidth = MathF.Min(420f, viewportWidth * 0.88f);
            panelHeight = MathF.Min(320f, viewportHeight * 0.48f);
        }
        else if (tab is OskTab.Pinyin or OskTab.Hiragana)
        {
            panelWidth = MathF.Min(790f, viewportWidth * 0.95f);
            panelHeight = MathF.Min(390f, viewportHeight * 0.54f);
        }
        else
        {
            panelWidth = MathF.Min(780f, viewportWidth * 0.94f);
            panelHeight = MathF.Min(360f, viewportHeight * 0.50f);
        }

        float bottomMargin = Math.Clamp(viewportHeight * 0.02f, 6f, 16f);
        float left = (viewportWidth - panelWidth) * 0.5f;
        float top = Math.Max(4f, viewportHeight - panelHeight - bottomMargin);
        return new SKRect(left, top, left + panelWidth, top + panelHeight);
    }

    private static float ComputeCenteredBaselineY(SKFont font, SKRect rect)
    {
        SKFontMetrics metrics = font.Metrics;
        float textCenterOffset = (metrics.Ascent + metrics.Descent) * 0.5f;
        return rect.MidY - textCenterOffset;
    }

    private static string BuildInputDisplayString(string currentBuffer, string composition, SKFont font, float maxWidth)
    {
        string body = composition.Length > 0 ? $"{currentBuffer}[{composition}]" : currentBuffer;
        string full = $"> {body}_";
        if (font.MeasureText(full) <= maxWidth)
        {
            return full;
        }

        string trimmedBody = EllipsizeStartOrEnd(body, font, MathF.Max(12f, maxWidth - font.MeasureText("> _")), ellipsizeStart: true);
        return $"> {trimmedBody}_";
    }

    private static string EllipsizeStartOrEnd(string text, SKFont font, float maxWidth, bool ellipsizeStart)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "…";
        if (font.MeasureText(ellipsis) >= maxWidth)
        {
            return ellipsis;
        }

        int low = 0;
        int high = text.Length;
        string best = ellipsis;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            string slice = ellipsizeStart ? SafeSuffix(text, mid) : SafePrefix(text, mid);
            string candidate = ellipsizeStart ? ellipsis + slice : slice + ellipsis;
            if (font.MeasureText(candidate) <= maxWidth)
            {
                best = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return best;
    }

    private static string SafePrefix(string text, int length)
    {
        if (length <= 0) return string.Empty;
        if (length >= text.Length) return text;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }

    private static string SafeSuffix(string text, int length)
    {
        if (length <= 0) return string.Empty;
        if (length >= text.Length) return text;
        int start = text.Length - length;
        if (char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }
}
