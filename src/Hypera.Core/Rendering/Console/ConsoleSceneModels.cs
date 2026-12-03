namespace Hypera.Rendering;

/// <summary>
/// Background image layer registered via SETBGIMAGE.
/// </summary>
public sealed record BackgroundImageLayer(
    string SpriteName,
    int Depth,
    float Opacity = 1f);

/// <summary>
/// Client BackGround (CBG) layer registered via CBGSETG / CBGSETSPRITE / CBGSETBUTTONSPRITE.
/// Coordinates use Emuera's bottom-left origin: drawY = Y + LogicalHeight - imageHeight.
/// </summary>
public sealed record CbgLayer(
    int Depth,
    int X,
    int Y,
    int? GraphicsId = null,
    string? SpriteName = null,
    string? HoverSpriteName = null,
    bool IsButton = false,
    int ButtonValue = -1,
    string? Tooltip = null);

/// <summary>
/// Overlay island layer registered via HTML_PRINT_ISLAND.
/// </summary>
public sealed record HtmlIslandLayer(
    int Depth,
    IReadOnlyList<ConsoleLine> Lines);

/// <summary>
/// Tooltip configuration controlled by TOOLTIP_* instructions.
/// </summary>
public sealed record TooltipState(
    string? ActiveText = null,
    float AnchorX = 0f,
    float AnchorY = 0f,
    uint ForeColorRgba = 0x000000FFu,
    uint BackColorRgba = 0xFFFFE1FFu,
    string? FontFamily = null,
    int FontSize = 14,
    int DelayMs = 500,
    int DurationMs = 5000,
    bool CustomEnabled = false,
    int Format = 0,
    bool ImageEnabled = false);

/// <summary>
/// Complete immutable scene snapshot produced by <see cref="VirtualConsoleBuffer"/>
/// for <see cref="SkiaFrameCompositor"/> rendering and <see cref="ConsoleHitTester"/> queries.
/// </summary>
public sealed record ConsoleScene(
    LogicalViewport Viewport,
    uint BackgroundColorRgba,
    IReadOnlyList<BackgroundImageLayer> BackgroundImages,
    IReadOnlyList<CbgLayer> CbgLayers,
    int? CbgButtonMapGraphicsId,
    IReadOnlyList<ConsoleLine> VisibleLines,
    IReadOnlyList<HtmlIslandLayer> IslandLayers,
    TooltipState Tooltip,
    long ActiveButtonGeneration,
    int? HoveredCbgButtonValue = null,
    HtmlButtonContext? HoveredButton = null,
    long ElapsedAnimationMs = 0,
    string? DefaultFontFamily = null,
    IReadOnlyDictionary<string, long>? DynamicAssetVersions = null)
{
    /// <summary>
    /// Computes (or refreshes) the deduplicated <see cref="DynamicAssetVersions"/> side table
    /// against the supplied <paramref name="graphics"/> and <paramref name="sprites"/> registries.
    /// </summary>
    public ConsoleScene WithDynamicAssetVersions(GraphicsManager? graphics, SpriteRegistry? sprites) =>
        this with
        {
            DynamicAssetVersions = DynamicAssetVersionCollector.Collect(this, graphics, sprites),
        };

    /// <summary>
    /// Returns <see langword="true"/> when at least one visible layer or line in this scene
    /// references an animated sprite in <paramref name="sprites"/>.
    /// </summary>
    public bool ContainsAnimatedSprites(SpriteRegistry? sprites) =>
        DynamicAssetVersionCollector.ContainsAnimatedSprites(this, sprites);
}
