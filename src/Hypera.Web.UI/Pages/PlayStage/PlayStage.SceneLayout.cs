using System.Globalization;
using System.Text;
using Hypera.Rendering;
using Hypera.Web.UI.Services;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    private List<StageRenderItem> BuildRenderItems(ConsoleScene scene, IReadOnlyList<float> lineTops)
    {
        var items = new List<StageRenderItem>();
        int seq = 0;

        foreach (BackgroundImageLayer bg in scene.BackgroundImages)
        {
            items.Add(new StageRenderItem(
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
                Opacity: bg.Opacity,
                SamplingMode: PixelSamplingMode.SmoothAntialiased));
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

            items.Add(new StageRenderItem(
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
                SamplingMode: PixelSamplingMode.CrispNearestNeighbor));
        }

        for (int i = 0; i < scene.VisibleLines.Count; i++)
        {
            float lineTop = i < lineTops.Count ? lineTops[i] : 0f;
            EmitLineItems(items, scene, scene.VisibleLines[i], lineTop, originOffsetX: 0f, layerGroup: 1, ref seq);
        }

        foreach (HtmlIslandLayer island in scene.IslandLayers.OrderByDescending(static l => l.Depth))
        {
            float y = 0f;
            foreach (ConsoleLine line in island.Lines)
            {
                EmitLineItems(items, scene, line, y, originOffsetX: 0f, layerGroup: 2, ref seq, depthOverride: island.Depth);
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

    private void EmitLineItems(
        List<StageRenderItem> items,
        ConsoleScene scene,
        ConsoleLine line,
        float lineTopY,
        float originOffsetX,
        int layerGroup,
        ref int seq,
        int? depthOverride = null)
    {
        foreach (ConsoleRenderPart part in line.Parts)
        {
            int depth = depthOverride ?? part.Depth;
            PixelSamplingMode sampling = part.SamplingMode;
            if (sampling == PixelSamplingMode.Auto &&
                !string.IsNullOrWhiteSpace(part.FontFamily) &&
                _customCrispFonts.Contains(part.FontFamily))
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

                    bool isActiveButton = part.Button is { IsButton: true } btn && btn.GenerationId == scene.ActiveButtonGeneration;
                    items.Add(new StageRenderItem(
                        Key: $"txt_{seq++}",
                        Kind: isActiveButton ? StageItemKind.Button : StageItemKind.Text,
                        LayerGroup: layerGroup,
                        Depth: depth,
                        Order: seq,
                        X: originOffsetX + part.X,
                        Y: lineTopY + part.YOffset,
                        Width: part.Width,
                        Height: part.Height,
                        Text: part.Text,
                        ColorRgba: part.ColorRgba,
                        FontFamily: part.FontFamily,
                        FontSize: part.FontSize,
                        FontStyle: part.FontStyle,
                        SamplingMode: sampling,
                        Button: isActiveButton ? part.Button : null,
                        Tooltip: part.Button?.Title));
                    break;
                }

                case ConsolePartKind.Image:
                {
                    string? srcKey = NormalizeVisualAssetKey(part.ImageSrc);
                    if (string.IsNullOrEmpty(srcKey))
                    {
                        break;
                    }

                    string? hoverKey = NormalizeVisualAssetKey(part.ImageSrcHover);
                    bool interactive = (part.Button is { IsButton: true } b && b.GenerationId == scene.ActiveButtonGeneration)
                        || !string.IsNullOrWhiteSpace(part.ImageSrcMap);

                    items.Add(new StageRenderItem(
                        Key: $"img_{seq++}",
                        Kind: StageItemKind.Image,
                        LayerGroup: layerGroup,
                        Depth: depth,
                        Order: seq,
                        X: originOffsetX + part.X,
                        Y: lineTopY + part.YOffset,
                        Width: part.Width,
                        Height: part.Height,
                        AssetKey: srcKey,
                        HoverAssetKey: hoverKey,
                        FlipX: part.FlipX,
                        FlipY: part.FlipY,
                        IsInteractiveImage: interactive,
                        SamplingMode: sampling,
                        Button: part.Button,
                        Tooltip: part.Button?.Title));
                    break;
                }

                case ConsolePartKind.RectShape:
                    items.Add(new StageRenderItem(
                        Key: $"shp_{seq++}",
                        Kind: StageItemKind.Shape,
                        LayerGroup: layerGroup,
                        Depth: depth,
                        Order: seq,
                        X: originOffsetX + part.X,
                        Y: lineTopY + part.YOffset,
                        Width: part.Width,
                        Height: part.Height,
                        ColorRgba: part.ColorRgba));
                    break;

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

                    int divDepth = depthOverride ?? part.Div.Depth;
                    if ((part.Div.BackgroundColorRgba.HasValue && (part.Div.BackgroundColorRgba.Value & 0xFFu) > 0) ||
                        !part.Div.Border.IsZero)
                    {
                        items.Add(new StageRenderItem(
                            Key: $"div_{seq++}",
                            Kind: StageItemKind.DivBox,
                            LayerGroup: layerGroup,
                            Depth: divDepth,
                            Order: seq,
                            X: outer.X,
                            Y: outer.Y,
                            Width: outer.Width,
                            Height: outer.Height,
                            DivStyle: part.Div));
                    }

                    LogicalRect content = ConsoleHitTester.ComputeDivContentRect(outer, part.Div);
                    float childY = content.Y;
                    foreach (ConsoleLine childLine in part.Div.Children)
                    {
                        EmitLineItems(items, scene, childLine, childY, content.X, layerGroup, ref seq, depthOverride: divDepth);
                        childY += Math.Max(1, childLine.LineHeight);
                    }

                    break;
                }
            }
        }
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

    private void OnItemHover(StageRenderItem item, bool entering)
    {
        if (string.IsNullOrEmpty(item.HoverAssetKey))
        {
            return;
        }

        _hoveredItemKey = entering ? item.Key : (_hoveredItemKey == item.Key ? null : _hoveredItemKey);
    }

    private static string BuildTextClass(string baseClass, StageRenderItem item) =>
        item.SamplingMode == PixelSamplingMode.CrispNearestNeighbor
            ? $"{baseClass} hypera-font-crisp"
            : baseClass;

    private static string BuildTextStyle(StageRenderItem item)
    {
        var sb = new StringBuilder(128);
        sb.Append("left:").Append(item.X.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("top:").Append(item.Y.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("font-size:").Append(item.FontSize).Append("px;");
        sb.Append("color:").Append(FormatHelpers.FormatRgbaCss(item.ColorRgba)).Append(';');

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

        return sb.ToString();
    }

    private static string BuildImageClass(StageRenderItem item)
    {
        string samplingClass = item.SamplingMode == PixelSamplingMode.CrispNearestNeighbor
            ? "hypera-img-crisp"
            : "hypera-img-smooth";
        return item.IsInteractiveImage
            ? $"hypera-op hypera-op-image hypera-op-image-interactive {samplingClass}"
            : $"hypera-op hypera-op-image {samplingClass}";
    }

    private static string BuildImageStyle(StageRenderItem item, AssetCacheEntry asset, LogicalViewport vp)
    {
        float w = item.Width > 0f ? item.Width : Math.Max(1, asset.Width);
        float h = item.Height > 0f ? item.Height : Math.Max(1, asset.Height);
        float top = item.IsBottomLeftCbg ? (item.Y + vp.LogicalHeight - h) : item.Y;

        var sb = new StringBuilder(128);
        sb.Append("left:").Append(item.X.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("top:").Append(top.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("width:").Append(w.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("height:").Append(h.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");

        if (item.Opacity < 0.999f)
        {
            sb.Append("opacity:").Append(Math.Clamp(item.Opacity, 0f, 1f).ToString("0.###", CultureInfo.InvariantCulture)).Append(';');
        }

        if (item.FlipX || item.FlipY)
        {
            sb.Append("transform:scale(")
              .Append(item.FlipX ? "-1" : "1")
              .Append(',')
              .Append(item.FlipY ? "-1" : "1")
              .Append(");");
        }

        return sb.ToString();
    }

    private static string BuildShapeStyle(StageRenderItem item) =>
        $"left:{item.X.ToString("0.##", CultureInfo.InvariantCulture)}px;" +
        $"top:{item.Y.ToString("0.##", CultureInfo.InvariantCulture)}px;" +
        $"width:{Math.Max(0f, item.Width).ToString("0.##", CultureInfo.InvariantCulture)}px;" +
        $"height:{Math.Max(0f, item.Height).ToString("0.##", CultureInfo.InvariantCulture)}px;" +
        $"background-color:{FormatHelpers.FormatRgbaCss(item.ColorRgba)};";

    private static string BuildDivStyle(StageRenderItem item)
    {
        var sb = new StringBuilder(192);
        sb.Append("left:").Append(item.X.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("top:").Append(item.Y.ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("width:").Append(Math.Max(0f, item.Width).ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");
        sb.Append("height:").Append(Math.Max(0f, item.Height).ToString("0.##", CultureInfo.InvariantCulture)).Append("px;");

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

                if (div.BorderColors is { } bc)
                {
                    sb.Append("border-top-color:").Append(FormatHelpers.FormatRgbaCss(bc.TopRgba)).Append(';');
                    sb.Append("border-right-color:").Append(FormatHelpers.FormatRgbaCss(bc.RightRgba)).Append(';');
                    sb.Append("border-bottom-color:").Append(FormatHelpers.FormatRgbaCss(bc.BottomRgba)).Append(';');
                    sb.Append("border-left-color:").Append(FormatHelpers.FormatRgbaCss(bc.LeftRgba)).Append(';');
                }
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

        return sb.ToString();
    }
}
