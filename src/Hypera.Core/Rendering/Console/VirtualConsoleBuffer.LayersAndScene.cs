namespace Hypera.Rendering;

public sealed partial class VirtualConsoleBuffer
{
    // --- SETBGIMAGE / REMOVEBGIMAGE / CLEARBGIMAGE ---

    public void SetBackgroundImage(string spriteName, int depth = 0, float opacity = 1f)
    {
        if (string.IsNullOrWhiteSpace(spriteName))
        {
            return;
        }

        _backgroundImages.Add(new BackgroundImageLayer(spriteName.Trim(), depth, Math.Clamp(opacity, 0f, 1f)));
        _visualMutationVersion++;
    }

    public void RemoveBackgroundImage(string spriteName)
    {
        if (string.IsNullOrWhiteSpace(spriteName))
        {
            return;
        }

        if (_backgroundImages.RemoveAll(bg => bg.SpriteName.Equals(spriteName.Trim(), StringComparison.OrdinalIgnoreCase)) > 0)
        {
            _visualMutationVersion++;
        }
    }

    public void ClearBackgroundImages()
    {
        if (_backgroundImages.Count > 0)
        {
            _backgroundImages.Clear();
            _visualMutationVersion++;
        }
    }

    // --- CBG Layers & Button Map ---

    public void CbgSetGraphics(int graphicsId, int x, int y, int zDepth)
    {
        _cbgLayers.Add(new CbgLayer(zDepth, x, y, GraphicsId: graphicsId));
        _visualMutationVersion++;
    }

    public void CbgSetSprite(string spriteName, int x, int y, int zDepth)
    {
        _cbgLayers.Add(new CbgLayer(zDepth, x, y, SpriteName: spriteName));
        _visualMutationVersion++;
    }

    public void CbgSetButtonSprite(
        int buttonValue,
        string normalSprite,
        string hoverSprite,
        int x,
        int y,
        int zDepth,
        string? tooltip = null)
    {
        _cbgLayers.Add(new CbgLayer(
            Depth: zDepth,
            X: x,
            Y: y,
            SpriteName: normalSprite,
            HoverSpriteName: hoverSprite,
            IsButton: true,
            ButtonValue: buttonValue,
            Tooltip: tooltip));
        _visualMutationVersion++;
    }

    public void CbgSetButtonMap(int graphicsId)
    {
        _cbgButtonMapGraphicsId = graphicsId;
        _visualMutationVersion++;
    }

    public void CbgRemoveButtonMap()
    {
        _cbgButtonMapGraphicsId = null;
        _visualMutationVersion++;
    }

    public void CbgRemoveRange(int zMin, int zMax)
    {
        int lo = Math.Min(zMin, zMax);
        int hi = Math.Max(zMin, zMax);
        if (_cbgLayers.RemoveAll(c => c.Depth >= lo && c.Depth <= hi) > 0)
        {
            _visualMutationVersion++;
        }
    }

    public void CbgClearButtons()
    {
        _cbgLayers.RemoveAll(c => c.IsButton);
        _cbgButtonMapGraphicsId = null;
        _visualMutationVersion++;
    }

    public void CbgClear()
    {
        _cbgLayers.Clear();
        _cbgButtonMapGraphicsId = null;
        _visualMutationVersion++;
    }

    // --- HTML_PRINT_ISLAND / HTML_PRINT_ISLAND_CLEAR ---

    public void HtmlPrintIsland(string html, int depth = 0)
    {
        HtmlParseStyle style = BuildCurrentParseStyle();
        IReadOnlyList<ConsoleLine> lines = HtmlPrintEngine.ParseToLines(
            html ?? string.Empty,
            logicalLineId: -1,
            maxWidth: Viewport.LogicalWidth,
            buttonGeneration: _buttonGeneration,
            style,
            _measurer,
            _sprites,
            noWrapOverride: false);
        _islandLayers.Add(new HtmlIslandLayer(depth, lines));
        _visualMutationVersion++;
    }

    public void HtmlPrintIslandClear()
    {
        if (_islandLayers.Count > 0)
        {
            _islandLayers.Clear();
            _visualMutationVersion++;
        }
    }

    /// <summary>
    /// Captures the current visible console scene for rendering and pixel hit-testing.
    /// </summary>
    public ConsoleScene CaptureScene(
        int? hoveredCbgButtonValue = null,
        HtmlButtonContext? hoveredButton = null,
        long elapsedAnimationMs = 0,
        bool includeDynamicAssetVersions = false)
    {
        int effLineH = _measurer.GetEffectiveLineHeight(
            CurrentFontFamily,
            Viewport.FontSize,
            Viewport.LineHeight,
            SamplingMode);
        int maxVisible = Math.Max(1, (Viewport.LogicalHeight / effLineH) + 2);

        List<ConsoleLine> allLines = _physicalLines;
        ConsoleLine? pendingLine = GetOrBuildPendingLine();

        int totalCount = allLines.Count + (pendingLine is not null ? 1 : 0);
        int endExclusive = Math.Clamp(totalCount - _scrollOffsetLines, 0, totalCount);
        int start = Math.Max(0, endExclusive - maxVisible);

        // Include scrolled-off lines above the viewport ONLY when they contain tall/positive-ypos
        // images, shapes, or relative divs whose rendered pixels still extend downward into [0, LogicalHeight).
        if (start > 0 && endExclusive > start)
        {
            float baseVisibleHeight = 0f;
            for (int i = start; i < endExclusive; i++)
            {
                ConsoleLine ln = i < allLines.Count ? allLines[i] : pendingLine!;
                baseVisibleHeight += Math.Max(1, ln.LineHeight);
            }

            const int MaxTopOverscanLines = 64;
            int minProbe = Math.Max(0, start - MaxTopOverscanLines);
            float probeTopY = Viewport.LogicalHeight - baseVisibleHeight;
            int extendedStart = start;

            for (int probe = start - 1; probe >= minProbe; probe--)
            {
                ConsoleLine ln = allLines[probe];
                probeTopY -= Math.Max(1, ln.LineHeight);

                bool reachesIntoViewport = false;
                for (int p = 0; p < ln.Parts.Count; p++)
                {
                    ConsoleRenderPart part = ln.Parts[p];
                    if (!part.IsEscapedFromLine(ln.LineHeight))
                    {
                        continue;
                    }

                    if (part.Kind == ConsolePartKind.Div && part.Div is not null)
                    {
                        if (part.Div.DisplayMode == DivDisplayMode.Relative &&
                            probeTopY + part.Div.YPos + part.Div.Height > 0f)
                        {
                            reachesIntoViewport = true;
                            break;
                        }
                    }
                    else if (probeTopY + part.YOffset + part.Height > 0f)
                    {
                        reachesIntoViewport = true;
                        break;
                    }
                }

                if (reachesIntoViewport)
                {
                    extendedStart = probe;
                }
            }

            start = extendedStart;
        }

        var visible = new List<ConsoleLine>(endExclusive - start);
        for (int i = start; i < endExclusive; i++)
        {
            if (i < allLines.Count)
            {
                visible.Add(allLines[i]);
            }
            else if (pendingLine is not null)
            {
                visible.Add(pendingLine);
            }
        }

        IReadOnlyDictionary<string, long>? dynamicAssetVersions = includeDynamicAssetVersions
            ? DynamicAssetVersionCollector.Collect(
                _backgroundImages,
                _cbgLayers,
                visible,
                _islandLayers,
                _graphics,
                _sprites)
            : null;

        return new ConsoleScene(
            Viewport: Viewport,
            BackgroundColorRgba: CurrentBackColorRgba,
            BackgroundImages: [.. _backgroundImages],
            CbgLayers: [.. _cbgLayers],
            CbgButtonMapGraphicsId: _cbgButtonMapGraphicsId,
            VisibleLines: visible,
            IslandLayers: [.. _islandLayers],
            Tooltip: _tooltip,
            ActiveButtonGeneration: _buttonGeneration,
            HoveredCbgButtonValue: hoveredCbgButtonValue,
            HoveredButton: hoveredButton,
            ElapsedAnimationMs: elapsedAnimationMs,
            DefaultFontFamily: DefaultFontFamily,
            DynamicAssetVersions: dynamicAssetVersions);
    }
}
