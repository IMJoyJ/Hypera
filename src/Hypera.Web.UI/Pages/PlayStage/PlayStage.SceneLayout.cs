using System.Globalization;
using System.Text;
using Hypera.Rendering;
using Hypera.Web.UI.Services;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    private List<StageRenderItem> BuildRenderItems(ConsoleScene scene, IReadOnlyList<float> lineTops) =>
        BuildRenderItems(scene, lineTops, _customCrispFonts);

    internal static List<StageRenderItem> BuildRenderItems(
        ConsoleScene scene,
        IReadOnlyList<float> lineTops,
        IReadOnlySet<string>? customCrispFonts = null)
    {
        var items = new List<StageRenderItem>();
        int seq = 0;

        foreach (BackgroundImageLayer bg in scene.BackgroundImages)
        {
            float effectiveOpacity = bg.Opacity * (bg.TransformOpacity / 255f);
            var bgItem = new StageRenderItem(
                Key: $"bg_{seq++}",
                Kind: StageItemKind.Image,
                LayerGroup: 0,
                Depth: bg.Depth,
                Order: seq,
                X: 0f,
                Y: 0f,
                Width: scene.Viewport.LogicalWidth,
                Height: scene.Viewport.LogicalHeight,
                AssetKey: NormalizeVisualAssetKey(bg.SpriteName),
                Opacity: effectiveOpacity,
                SamplingMode: PixelSamplingMode.SmoothAntialiased,
                OffsetX: bg.OffsetX,
                OffsetY: bg.OffsetY,
                Scale: bg.ScalePercent / 100f,
                RotationDegrees: bg.RotationDegrees);
            items.Add(bgItem with { CssClass = BuildImageClass(bgItem) });
        }

        foreach (CbgLayer cbg in scene.CbgLayers)
        {
            string? assetKey = !string.IsNullOrWhiteSpace(cbg.SpriteName)
                ? NormalizeVisualAssetKey(cbg.SpriteName)
                : (cbg.GraphicsId.HasValue ? $"g:{cbg.GraphicsId.Value}" : null);

            if (string.IsNullOrEmpty(assetKey))
            {
                continue;
            }

            string? hoverKey = !string.IsNullOrWhiteSpace(cbg.HoverSpriteName)
                ? NormalizeVisualAssetKey(cbg.HoverSpriteName)
                : null;

            var cbgItem = new StageRenderItem(
                Key: $"cbg_{seq++}",
                Kind: StageItemKind.Image,
                LayerGroup: 1,
                Depth: cbg.Depth,
                Order: seq,
                X: cbg.X,
                Y: cbg.Y,
                Width: 0f,
                Height: 0f,
                IsBottomLeftCbg: true,
                AssetKey: assetKey,
                HoverAssetKey: hoverKey,
                IsInteractiveImage: cbg.IsButton,
                Tooltip: cbg.Tooltip,
                SamplingMode: PixelSamplingMode.CrispNearestNeighbor);
            items.Add(cbgItem with { CssClass = BuildImageClass(cbgItem) });
        }

        for (int i = 0; i < scene.VisibleLines.Count; i++)
        {
            float lineTop = i < lineTops.Count ? lineTops[i] : 0f;
            EmitLineItems(items, scene, scene.VisibleLines[i], lineTop, originOffsetX: 0f, layerGroup: 1, ref seq, customCrispFonts: customCrispFonts);
        }

        foreach (HtmlIslandLayer island in scene.IslandLayers.OrderByDescending(static l => l.Depth))
        {
            float y = 0f;
            foreach (ConsoleLine line in island.Lines)
            {
                EmitLineItems(items, scene, line, y, originOffsetX: 0f, layerGroup: 2, ref seq, depthOverride: island.Depth, customCrispFonts: customCrispFonts);
                y += Math.Max(1, line.LineHeight);
            }
        }

        items.Sort(static (a, b) =>
        {
            int cmp = a.LayerGroup.CompareTo(b.LayerGroup);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = b.Depth.CompareTo(a.Depth);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        return items;
    }

    private static void EmitLineItems(
        List<StageRenderItem> items,
        ConsoleScene scene,
        ConsoleLine line,
        float lineTopY,
        float originOffsetX,
        int layerGroup,
        ref int seq,
        int? depthOverride = null,
        LogicalRect? clipRect = null,
        IReadOnlySet<string>? customCrispFonts = null)
    {
        foreach (ConsoleRenderPart part in line.Parts)
        {
            int depth = depthOverride ?? part.Depth;
            PixelSamplingMode sampling = part.SamplingMode;
            if (sampling == PixelSamplingMode.Auto &&
                customCrispFonts is not null &&
                !string.IsNullOrWhiteSpace(part.FontFamily) &&
                customCrispFonts.Contains(part.FontFamily))
            {
                sampling = PixelSamplingMode.CrispNearestNeighbor;
            }

            switch (part.Kind)
            {
                case ConsolePartKind.Text:
                {
                    if (string.IsNullOrEmpty(part.Text))
                    {
                        break;
                    }

                    float x = originOffsetX + part.X;
                    float y = lineTopY + part.YOffset;
                    if (IsFullyClippedOut(x, y, part.Width, part.Height, clipRect))
                    {
                        break;
                    }

                    bool isActiveButton = part.Button is { IsButton: true } btn && btn.GenerationId == scene.ActiveButtonGeneration;
                    var textItem = new StageRenderItem(
                        Key: $"txt_{seq++}",
                        Kind: isActiveButton ? StageItemKind.Button : StageItemKind.Text,
                        LayerGroup: layerGroup,
                        Depth: depth,
                        Order: seq,
                        X: x,
                        Y: y,
                        Width: part.Width,
                        Height: part.Height,
                        Text: part.Text,
                        ColorRgba: part.ColorRgba,
                        FocusColorRgba: isActiveButton ? part.FocusColorRgba : null,
                        FontFamily: part.FontFamily,
                        FontSize: part.FontSize,
                        FontStyle: part.FontStyle,
                        SamplingMode: sampling,
                        Button: isActiveButton ? part.Button : null,
                        Tooltip: part.Button?.Title,
                        ClipRect: clipRect,
                        BackgroundRgba: part.BackgroundRgba,
                        OutlineColorRgba: part.OutlineColorRgba,
                        OutlineWidth: part.OutlineWidth);
                    string textBaseClass = isActiveButton ? "hypera-op hypera-op-button" : "hypera-op hypera-op-text";
                    items.Add(textItem with
                    {
                        CssClass = BuildTextClass(textBaseClass, textItem),
                        InlineStyle = BuildTextStyle(textItem),
                    });
                    break;
                }

                case ConsolePartKind.Image:
                {
                    string? srcKey = NormalizeVisualAssetKey(part.ImageSrc);
                    if (string.IsNullOrEmpty(srcKey))
                    {
                        break;
                    }

                    float x = originOffsetX + part.X;
                    float y = lineTopY + part.YOffset;
                    if (IsFullyClippedOut(x, y, part.Width, part.Height, clipRect))
                    {
                        break;
                    }

                    string? hoverKey = NormalizeVisualAssetKey(part.ImageSrcHover);
                    bool interactive = (part.Button is { IsButton: true } b && b.GenerationId == scene.ActiveButtonGeneration)
                        || !string.IsNullOrWhiteSpace(part.ImageSrcMap);

                    var imgItem = new StageRenderItem(
                        Key: $"img_{seq++}",
                        Kind: StageItemKind.Image,
                        LayerGroup: layerGroup,
                        Depth: depth,
                        Order: seq,
                        X: x,
                        Y: y,
                        Width: part.Width,
                        Height: part.Height,
                        AssetKey: srcKey,
                        HoverAssetKey: hoverKey,
                        FlipX: part.FlipX,
                        FlipY: part.FlipY,
                        IsInteractiveImage: interactive,
                        SamplingMode: sampling,
                        Button: part.Button,
                        Tooltip: part.Button?.Title,
                        ClipRect: clipRect);
                    items.Add(imgItem with { CssClass = BuildImageClass(imgItem) });
                    break;
                }

                case ConsolePartKind.RectShape:
                {
                    if (part.Width <= 0f || part.Height <= 0f)
                    {
                        break;
                    }

                    float x = originOffsetX + part.X;
                    float y = lineTopY + part.YOffset;
                    if (IsFullyClippedOut(x, y, part.Width, part.Height, clipRect))
                    {
                        break;
                    }

                    bool isActiveButton = part.Button is { IsButton: true } btn && btn.GenerationId == scene.ActiveButtonGeneration;
                    var shapeItem = new StageRenderItem(
                        Key: $"shp_{seq++}",
                        Kind: StageItemKind.Shape,
                        LayerGroup: layerGroup,
                        Depth: depth,
                        Order: seq,
                        X: x,
                        Y: y,
                        Width: part.Width,
                        Height: part.Height,
                        ColorRgba: part.ColorRgba,
                        FocusColorRgba: isActiveButton ? part.FocusColorRgba : null,
                        Button: isActiveButton ? part.Button : null,
                        Tooltip: part.Button?.Title,
                        ClipRect: clipRect);
                    items.Add(shapeItem with
                    {
                        CssClass = BuildShapeClass(shapeItem),
                        InlineStyle = BuildShapeStyle(shapeItem),
                    });
                    break;
                }

                case ConsolePartKind.Div:
                {
                    if (part.Div is null)
                    {
                        break;
                    }

                    LogicalRect outer = ConsoleHitTester.ComputeDivOuterRect(
                        part with { X = part.X + originOffsetX },
                        part.Div,
                        lineTopY,
                        scene.Viewport);

                    if (outer.Width <= 0f || outer.Height <= 0f || IsFullyClippedOut(outer.X, outer.Y, outer.Width, outer.Height, clipRect))
                    {
                        break;
                    }

                    int divDepth = depthOverride ?? part.Div.Depth;
                    if ((part.Div.BackgroundColorRgba.HasValue && (part.Div.BackgroundColorRgba.Value & 0xFFu) > 0) ||
                        !part.Div.Border.IsZero)
                    {
                        var divItem = new StageRenderItem(
                            Key: $"div_{seq++}",
                            Kind: StageItemKind.DivBox,
                            LayerGroup: layerGroup,
                            Depth: divDepth,
                            Order: seq,
                            X: outer.X,
                            Y: outer.Y,
                            Width: outer.Width,
                            Height: outer.Height,
                            ColorRgba: scene.DefaultForeColorRgba,
                            DivStyle: part.Div,
                            ClipRect: clipRect);
                        items.Add(divItem with
                        {
                            CssClass = "hypera-op hypera-op-div",
                            InlineStyle = BuildDivStyle(divItem),
                        });
                    }

                    LogicalRect content = ConsoleHitTester.ComputeDivContentRect(outer, part.Div);
                    LogicalRect effectiveChildClip = IntersectRect(clipRect, content);
                    if (effectiveChildClip.Width <= 0f || effectiveChildClip.Height <= 0f)
                    {
                        break;
                    }

                    float childY = content.Y;
                    foreach (ConsoleLine childLine in part.Div.Children)
                    {
                        EmitLineItems(
                            items,
                            scene,
                            childLine,
                            childY,
                            content.X,
                            layerGroup,
                            ref seq,
                            depthOverride: divDepth,
                            clipRect: effectiveChildClip,
                            customCrispFonts: customCrispFonts);
                        childY += Math.Max(1, childLine.LineHeight);
                    }

                    break;
                }
            }
        }
    }

    private static LogicalRect IntersectRect(LogicalRect? parentClip, LogicalRect rect)
    {
        if (parentClip is not { } p)
        {
            return rect;
        }

        float left = MathF.Max(p.X, rect.X);
        float top = MathF.Max(p.Y, rect.Y);
        float right = MathF.Min(p.Right, rect.Right);
        float bottom = MathF.Min(p.Bottom, rect.Bottom);
        return new LogicalRect(left, top, MathF.Max(0f, right - left), MathF.Max(0f, bottom - top));
    }

    private static bool IsFullyClippedOut(float x, float y, float w, float h, LogicalRect? clip)
    {
        if (clip is not { } c || w <= 0f || h <= 0f)
        {
            return false;
        }

        return x + w <= c.X || x >= c.Right || y + h <= c.Y || y >= c.Bottom;
    }

    private static void AppendClipPathStyle(StringBuilder sb, float x, float y, float w, float h, LogicalRect? clip)
    {
        if (clip is not { } c || w <= 0f || h <= 0f)
        {
            return;
        }

        float top = MathF.Max(0f, c.Y - y);
        float right = MathF.Max(0f, (x + w) - c.Right);
        float bottom = MathF.Max(0f, (y + h) - c.Bottom);
        float left = MathF.Max(0f, c.X - x);

        if (top <= 0.01f && right <= 0.01f && bottom <= 0.01f && left <= 0.01f)
        {
            return;
        }

        sb.Append("clip-path:inset(")
          .Append(top.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
          .Append(right.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
          .Append(bottom.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
          .Append(left.ToString("0.##", CultureInfo.InvariantCulture)).Append("px);");
    }

    private static string? NormalizeVisualAssetKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase))
        {
            string name = trimmed["sprite:".Length..].Trim();
            return name.Length == 0 ? null : $"sprite:{name}";
        }

        if (trimmed.StartsWith("g:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("graphics:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("vfs:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return $"sprite:{trimmed}";
    }

    internal static void ResolveImageStyles(
        List<StageRenderItem> items,
        LogicalViewport viewport,
        IReadOnlyDictionary<string, AssetCacheEntry> assetCache)
    {
        for (int i = 0; i < items.Count; i++)
        {
            StageRenderItem item = items[i];
            if (item.Kind != StageItemKind.Image)
            {
                continue;
            }

            AssetCacheEntry? normalAsset = !string.IsNullOrEmpty(item.AssetKey)
                && assetCache.TryGetValue(item.AssetKey, out AssetCacheEntry? a)
                && !string.IsNullOrEmpty(a.BlobUrl)
                    ? a
                    : null;

            AssetCacheEntry? hoverAsset = !string.IsNullOrEmpty(item.HoverAssetKey)
                && assetCache.TryGetValue(item.HoverAssetKey, out AssetCacheEntry? ha)
                && !string.IsNullOrEmpty(ha.BlobUrl)
                    ? ha
                    : null;

            string normalStyle = normalAsset is not null
                ? BuildImageStyle(item, normalAsset, viewport)
                : string.Empty;

            string? hoverStyle;
            if (hoverAsset is null)
            {
                hoverStyle = null;
            }
            else if (normalAsset is not null
                && ((item.Width > 0f && item.Height > 0f)
                    || (Math.Max(1, hoverAsset.Width) == Math.Max(1, normalAsset.Width)
                        && Math.Max(1, hoverAsset.Height) == Math.Max(1, normalAsset.Height))))
            {
                hoverStyle = normalStyle;
            }
            else
            {
                hoverStyle = BuildImageStyle(item, hoverAsset, viewport);
            }

            items[i] = item with
            {
                InlineStyle = normalStyle,
                HoverInlineStyle = hoverStyle,
                ResolvedAssetUrl = normalAsset?.BlobUrl,
                ResolvedHoverAssetUrl = hoverAsset?.BlobUrl,
            };
        }
    }

    internal static string BuildTextClass(string baseClass, StageRenderItem item) =>
        item.SamplingMode == PixelSamplingMode.CrispNearestNeighbor
            ? $"{baseClass} hypera-font-crisp"
            : baseClass;

    internal static string BuildTextStyle(StageRenderItem item)
    {
        var sb = new StringBuilder(160);
        sb.Append("left:").Append(item.X.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("top:").Append(item.Y.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("font-size:").Append(item.FontSize).Append("px;");
        sb.Append("color:").Append(FormatHelpers.FormatRgbaCss(item.ColorRgba)).Append(';');
        if (item.FocusColorRgba.HasValue)
        {
            sb.Append("--hypera-focus-color:").Append(FormatHelpers.FormatRgbaCss(item.FocusColorRgba.Value)).Append(';');
        }

        string font = string.IsNullOrWhiteSpace(item.FontFamily)
            ? "monospace"
            : $"'{item.FontFamily.Replace("'", "\\'")}', monospace";
        sb.Append("font-family:").Append(font).Append(';');

        if ((item.FontStyle & FontStyleFlags.Bold) != 0)
        {
            sb.Append("font-weight:700;");
        }

        if ((item.FontStyle & FontStyleFlags.Italic) != 0)
        {
            sb.Append("font-style:italic;");
        }

        bool underline = (item.FontStyle & FontStyleFlags.Underline) != 0;
        bool strike = (item.FontStyle & FontStyleFlags.Strikeout) != 0;
        if (underline || strike)
        {
            sb.Append("text-decoration:");
            if (underline)
            {
                sb.Append("underline");
            }

            if (underline && strike)
            {
                sb.Append(' ');
            }

            if (strike)
            {
                sb.Append("line-through");
            }

            sb.Append(';');
        }

        if ((item.BackgroundRgba & 0xFFu) != 0)
        {
            sb.Append("background-color:").Append(FormatHelpers.FormatRgbaCss(item.BackgroundRgba)).Append(';');
            if (item.Width > 0f)
            {
                sb.Append("min-width:").Append(item.Width.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
            }

            if (item.Height > 0f)
            {
                sb.Append("min-height:").Append(item.Height.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
            }
        }

        if (item.OutlineWidth > 0 && (item.OutlineColorRgba & 0xFFu) != 0)
        {
            int strokePx = item.OutlineWidth * 2;
            sb.Append("paint-order:stroke fill;-webkit-text-stroke:")
              .Append(strokePx.ToString(CultureInfo.InvariantCulture))
              .Append("px ")
              .Append(FormatHelpers.FormatRgbaCss(item.OutlineColorRgba))
              .Append(';');
        }

        AppendClipPathStyle(sb, item.X, item.Y, item.Width, item.Height, item.ClipRect);
        return sb.ToString();
    }

    internal static string? FormatOverlayCss(ConsoleScene scene, long nowMs)
    {
        if (scene.Overlay is not { } overlay)
        {
            return null;
        }

        uint rgba = overlay.Evaluate(nowMs);
        return (rgba & 0xFFu) == 0 ? null : FormatHelpers.FormatRgbaCss(rgba);
    }

    internal static string BuildImageClass(StageRenderItem item)
    {
        string samplingClass = item.SamplingMode == PixelSamplingMode.CrispNearestNeighbor
            ? "hypera-img-crisp"
            : "hypera-img-smooth";
        return item.IsInteractiveImage
            ? $"hypera-op hypera-op-image hypera-op-image-interactive {samplingClass}"
            : $"hypera-op hypera-op-image {samplingClass}";
    }

    internal static string BuildImageStyle(StageRenderItem item, AssetCacheEntry asset, LogicalViewport vp)
    {
        float w = item.Width > 0f ? item.Width : Math.Max(1, asset.Width);
        float h = item.Height > 0f ? item.Height : Math.Max(1, asset.Height);
        float top = item.IsBottomLeftCbg ? (item.Y + vp.LogicalHeight - h) : item.Y;

        var sb = new StringBuilder(160);
        sb.Append("left:").Append(item.X.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("top:").Append(top.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("width:").Append(w.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("height:").Append(h.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");

        if (item.Opacity < 0.999f)
        {
            sb.Append("opacity:").Append(Math.Clamp(item.Opacity, 0f, 1f).ToString("0.###", CultureInfo.InvariantCulture)).Append(';');
        }

        bool hasOffset = MathF.Abs(item.OffsetX) > 0.001f || MathF.Abs(item.OffsetY) > 0.001f;
        float rotMod = item.RotationDegrees % 360f;
        bool hasRotation = MathF.Abs(rotMod) > 0.001f;
        float sx = item.Scale * (item.FlipX ? -1f : 1f);
        float sy = item.Scale * (item.FlipY ? -1f : 1f);
        bool hasScale = MathF.Abs(sx - 1f) > 0.0001f || MathF.Abs(sy - 1f) > 0.0001f;
        if (hasOffset || hasRotation || hasScale)
        {
            sb.Append("transform:");
            bool first = true;
            if (hasOffset)
            {
                sb.Append("translate(")
                  .Append(item.OffsetX.ToString("0.##", CultureInfo.InvariantCulture)).Append("px,")
                  .Append(item.OffsetY.ToString("0.##", CultureInfo.InvariantCulture)).Append("px)");
                first = false;
            }

            if (hasRotation)
            {
                if (!first)
                {
                    sb.Append(' ');
                }

                sb.Append("rotate(")
                  .Append(rotMod.ToString("0.##", CultureInfo.InvariantCulture))
                  .Append("deg)");
                first = false;
            }

            if (hasScale)
            {
                if (!first)
                {
                    sb.Append(' ');
                }

                sb.Append("scale(")
                  .Append(sx.ToString("0.####", CultureInfo.InvariantCulture))
                  .Append(',')
                  .Append(sy.ToString("0.####", CultureInfo.InvariantCulture))
                  .Append(')');
            }

            sb.Append(';');
        }

        AppendClipPathStyle(sb, item.X, top, w, h, item.ClipRect);
        return sb.ToString();
    }

    internal static string BuildShapeClass(StageRenderItem item)
    {
        if (item.Button is { IsButton: true })
        {
            return "hypera-op hypera-op-shape hypera-op-shape-interactive";
        }

        return !string.IsNullOrEmpty(item.Tooltip)
            ? "hypera-op hypera-op-shape hypera-op-has-tooltip"
            : "hypera-op hypera-op-shape";
    }

    internal static string BuildShapeStyle(StageRenderItem item)
    {
        float w = Math.Max(0f, item.Width);
        float h = Math.Max(0f, item.Height);
        var sb = new StringBuilder(160);
        sb.Append("left:").Append(item.X.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("top:").Append(item.Y.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("width:").Append(w.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("height:").Append(h.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("background-color:").Append(FormatHelpers.FormatRgbaCss(item.ColorRgba)).Append(';');
        if (item.FocusColorRgba.HasValue)
        {
            sb.Append("--hypera-focus-color:").Append(FormatHelpers.FormatRgbaCss(item.FocusColorRgba.Value)).Append(';');
        }

        AppendClipPathStyle(sb, item.X, item.Y, w, h, item.ClipRect);
        return sb.ToString();
    }

    internal static string BuildDivStyle(StageRenderItem item)
    {
        float w = Math.Max(0f, item.Width);
        float h = Math.Max(0f, item.Height);
        var sb = new StringBuilder(224);
        sb.Append("left:").Append(item.X.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("top:").Append(item.Y.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("width:").Append(w.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("height:").Append(h.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");

        if (item.DivStyle is { } div)
        {
            if (div.BackgroundColorRgba.HasValue)
            {
                sb.Append("background-color:").Append(FormatHelpers.FormatRgbaCss(div.BackgroundColorRgba.Value)).Append(';');
            }

            if (!div.Border.IsZero)
            {
                sb.Append("border-style:solid;");
                sb.Append("border-width:")
                  .Append(div.Border.Top.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
                  .Append(div.Border.Right.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
                  .Append(div.Border.Bottom.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
                  .Append(div.Border.Left.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");

                // Always emit explicit border colors (falling back to scene.DefaultForeColorRgba stored on item.ColorRgba)
                // so CSS never leaks the host MudBlazor theme's currentColor into game layouts.
                BoxBorderColors bc = div.ResolveBorderColors(item.ColorRgba);
                sb.Append("border-top-color:").Append(FormatHelpers.FormatRgbaCss(bc.TopRgba)).Append(';');
                sb.Append("border-right-color:").Append(FormatHelpers.FormatRgbaCss(bc.RightRgba)).Append(';');
                sb.Append("border-bottom-color:").Append(FormatHelpers.FormatRgbaCss(bc.BottomRgba)).Append(';');
                sb.Append("border-left-color:").Append(FormatHelpers.FormatRgbaCss(bc.LeftRgba)).Append(';');
            }

            if (!div.Radius.IsZero)
            {
                sb.Append("border-radius:")
                  .Append(div.Radius.Top.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
                  .Append(div.Radius.Right.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
                  .Append(div.Radius.Bottom.ToString("0.##", CultureInfo.InvariantCulture)).Append("px ")
                  .Append(div.Radius.Left.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
            }
        }

        AppendClipPathStyle(sb, item.X, item.Y, w, h, item.ClipRect);
        return sb.ToString();
    }
}
