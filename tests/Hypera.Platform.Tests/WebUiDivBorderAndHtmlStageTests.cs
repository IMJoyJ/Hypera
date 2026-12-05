using Hypera.Rendering;
using Hypera.Web.UI.Pages;
using Hypera.Web.UI.Services;
using Xunit;

namespace Hypera.Platform.Tests;

/// <summary>
/// Verifies PlayStage HTML/div projection rules so Web and MAUI hosts match SkiaFrameCompositor:
/// - Explicit default border color fallback (never leaks CSS currentColor from host theme)
/// - Transparent explicit bcolor stays zero-alpha
/// - Content-box clip-path inset for overflowing div children and culling of completely off-box children
/// - Nonbutton tooltips and interactive shape button metadata / focus colors
/// </summary>
public sealed class WebUiDivBorderAndHtmlStageTests
{
    [Fact]
    public void BuildDivStyle_OmittedBcolor_EmitsDefaultForeColor_IgnoringSetColor()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        const uint defaultFore = 0xC0C0C0FFu;

        var vp = new LogicalViewport(640, 360, 16, 16);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial", foreColorRgba: defaultFore, backColorRgba: 0x000000FFu);
        console.CurrentForeColorRgba = 0xFF3399FFu; // active SETCOLOR must not alter default div border color

        console.HtmlPrint(
            "<div height='2200' width='1568' border='15' margin='35' padding='2px,2px,2px,0'>" +
            "<img src='1000_TARGET' height='2000' width='1368' ypos='7px'/></div>" +
            "<div display='absolute' xpos='300px' ypos='20px' width='80px' height='40px' border='2px' bcolor='transparent'></div>");

        ConsoleScene scene = console.CaptureScene();
        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        List<PlayStage.StageRenderItem> items = PlayStage.BuildRenderItems(scene, lineTops);

        List<PlayStage.StageRenderItem> divs = items.Where(i => i.Kind == PlayStage.StageItemKind.DivBox).ToList();
        Assert.Equal(2, divs.Count);

        string expectedDefaultCss = FormatHelpers.FormatRgbaCss(defaultFore);
        string omittedStyle = PlayStage.BuildDivStyle(divs[0]);
        Assert.Contains($"border-top-color:{expectedDefaultCss};", omittedStyle, StringComparison.Ordinal);
        Assert.Contains($"border-right-color:{expectedDefaultCss};", omittedStyle, StringComparison.Ordinal);
        Assert.Contains($"border-bottom-color:{expectedDefaultCss};", omittedStyle, StringComparison.Ordinal);
        Assert.Contains($"border-left-color:{expectedDefaultCss};", omittedStyle, StringComparison.Ordinal);

        string expectedTransparentCss = FormatHelpers.FormatRgbaCss(0u);
        string transparentStyle = PlayStage.BuildDivStyle(divs[1]);
        Assert.Contains($"border-top-color:{expectedTransparentCss};", transparentStyle, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRenderItems_ClipsOverflowingDivChildren_AndCullsCompletelyOutsideItems()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(300, 200, 16, 16);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        // outer: x=[10..90), y=[100..180); border=10px -> content: x=[20..80), y=[110..170) (60x60)
        // Image 1: 100x60 starting at (20,110) -> overflows right by 40px -> clip-path:inset(0px 40px 0px 0px)
        // Shape 2: placed at x=120 inside content (totally past right edge 80) -> culled completely
        console.HtmlPrint(
            "<div display='absolute' xpos='10px' ypos='20px' width='80px' height='80px' border='10px'>" +
            "<nobr><img src='PLACEHOLDER_PORTRAIT' width='100px' height='60px'/>" +
            "<shape type='rect' param='0px,0px,20px,20px' color='#00FF00'/></nobr></div>");

        ConsoleScene scene = console.CaptureScene();
        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        List<PlayStage.StageRenderItem> items = PlayStage.BuildRenderItems(scene, lineTops);

        PlayStage.StageRenderItem img = Assert.Single(items, i => i.Kind == PlayStage.StageItemKind.Image);
        var dummyAsset = new PlayStage.AssetCacheEntry("blob:placeholder", 100, 60, false, false, 1);
        string imgStyle = PlayStage.BuildImageStyle(img, dummyAsset, vp);
        Assert.Contains("clip-path:inset(0px 40px 0px 0px);", imgStyle, StringComparison.Ordinal);

        Assert.DoesNotContain(items, i => i.Kind == PlayStage.StageItemKind.Shape);
    }

    [Fact]
    public void BuildRenderItems_PreservesNonButtonTooltip_AndInteractiveShapeButtonFocusColor()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(400, 100, 16, 16);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        console.HtmlPrint(
            "<nonbutton title='Trait explanation'>[Trait]</nonbutton>" +
            "<font bcolor='#FF00FF'><button value='42' title='Click shape'>" +
            "<shape type='rect' param='20px,10px' color='#00FF00'/></button></font>");

        ConsoleScene scene = console.CaptureScene();
        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        List<PlayStage.StageRenderItem> items = PlayStage.BuildRenderItems(scene, lineTops);

        PlayStage.StageRenderItem nonBtnText = Assert.Single(items, i => i.Kind == PlayStage.StageItemKind.Text && i.Text == "[Trait]");
        Assert.Equal("Trait explanation", nonBtnText.Tooltip);

        PlayStage.StageRenderItem shapeBtn = Assert.Single(items, i => i.Kind == PlayStage.StageItemKind.Shape);
        Assert.NotNull(shapeBtn.Button);
        Assert.True(shapeBtn.Button!.IsButton);
        Assert.Equal(42L, shapeBtn.Button.IntValue);
        Assert.Equal("Click shape", shapeBtn.Tooltip);
        Assert.Equal("hypera-op hypera-op-shape hypera-op-shape-interactive", PlayStage.BuildShapeClass(shapeBtn));
        Assert.Contains($"--hypera-focus-color:{FormatHelpers.FormatRgbaCss(0xFF00FFFFu)};", PlayStage.BuildShapeStyle(shapeBtn), StringComparison.Ordinal);
    }
}
