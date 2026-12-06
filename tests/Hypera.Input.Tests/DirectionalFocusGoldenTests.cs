using Hypera.Input.State;
using Hypera.Rendering;
using Xunit;

namespace Hypera.Input.Tests;

/// <summary>
/// Deterministic golden spatial-focus test cases matching <see cref="ConsoleButtonNavigator"/>
/// (same-row tie-breaks, 45° horizontal diagonal cone <c>perpEdgeGap &lt;= primaryEdgeGap</c>,
/// vertical scoring, wrap-around, and nearest-point selection) so Web <c>hyperaInput.js</c>
/// can mirror identical expectations in Phase 4.
/// </summary>
public sealed class DirectionalFocusGoldenTests
{
    private static ConsoleFocusableTarget Btn(string id, float x, float y, float w, float h)
    {
        var html = new HtmlButtonContext(1, true, false, false, 0, id, null, 0x14B8A6FFu);
        return new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(x, y, w, h),
            new LogicalPoint(x + (w * 0.5f), y + (h * 0.5f)),
            HtmlButton: html);
    }

    [Fact]
    public void Grid2x3_CardinalNavigationAndWrapAround_Golden()
    {
        // Row 0: A(0,0,80,24), B(120,0,80,24), C(240,0,80,24)
        // Row 1: D(0,40,80,24), E(120,40,80,24), F(240,40,80,24)
        ConsoleFocusableTarget a = Btn("A", 0, 0, 80, 24);
        ConsoleFocusableTarget b = Btn("B", 120, 0, 80, 24);
        ConsoleFocusableTarget c = Btn("C", 240, 0, 80, 24);
        ConsoleFocusableTarget d = Btn("D", 0, 40, 80, 24);
        ConsoleFocusableTarget e = Btn("E", 120, 40, 80, 24);
        ConsoleFocusableTarget f = Btn("F", 240, 40, 80, 24);
        ConsoleFocusableTarget[] grid = [a, b, c, d, e, f];

        Assert.Same(a, ConsoleButtonNavigator.FindDefaultTarget(grid, NavigationDirection.Down));
        Assert.Same(d, ConsoleButtonNavigator.FindDefaultTarget(grid, NavigationDirection.Up));
        Assert.Same(c, ConsoleButtonNavigator.FindDefaultTarget(grid, NavigationDirection.Left));

        Assert.Same(b, ConsoleButtonNavigator.MoveFocus(grid, a, NavigationDirection.Right, wrapAround: true));
        Assert.Same(a, ConsoleButtonNavigator.MoveFocus(grid, c, NavigationDirection.Right, wrapAround: true));
        Assert.Same(c, ConsoleButtonNavigator.MoveFocus(grid, c, NavigationDirection.Right, wrapAround: false));
        Assert.Same(c, ConsoleButtonNavigator.MoveFocus(grid, a, NavigationDirection.Left, wrapAround: true));

        Assert.Same(e, ConsoleButtonNavigator.MoveFocus(grid, b, NavigationDirection.Down, wrapAround: true));
        Assert.Same(b, ConsoleButtonNavigator.MoveFocus(grid, e, NavigationDirection.Down, wrapAround: true));
        Assert.Same(e, ConsoleButtonNavigator.MoveFocus(grid, e, NavigationDirection.Down, wrapAround: false));
        Assert.Same(f, ConsoleButtonNavigator.MoveFocus(grid, c, NavigationDirection.Up, wrapAround: true));
    }

    [Fact]
    public void Horizontal45DegreeCone_SelectsInsideCone_RejectsOutsideCone_Golden()
    {
        // Origin: (0, 100, 60, 20) -> right edge x=60, bottom edge y=120
        // Inside 45° cone: primaryEdgeGap = 160 - 60 = 100, perpEdgeGap = 200 - 120 = 80 (80 <= 100 -> IN CONE)
        // Steep outside cone: primaryEdgeGap = 110 - 60 = 50, perpEdgeGap = 240 - 120 = 120 (120 > 50 -> OUT OF CONE)
        ConsoleFocusableTarget origin = Btn("O", 0, 100, 60, 20);
        ConsoleFocusableTarget steep = Btn("STEEP", 110, 240, 60, 20);
        ConsoleFocusableTarget inCone = Btn("CONE", 160, 200, 60, 20);
        ConsoleFocusableTarget[] targets = [origin, steep, inCone];

        Assert.Same(inCone, ConsoleButtonNavigator.MoveFocus(targets, origin, NavigationDirection.Right, wrapAround: true));

        // With only steep candidate outside the 45° cone, horizontal move stays on origin
        ConsoleFocusableTarget[] steepOnly = [origin, steep];
        Assert.Same(origin, ConsoleButtonNavigator.MoveFocus(steepOnly, origin, NavigationDirection.Right, wrapAround: true));

        // Exact 45° boundary: primaryEdgeGap == perpEdgeGap == 60 -> inclusive (accepted)
        ConsoleFocusableTarget exact45 = Btn("EXACT45", 120, 180, 60, 20);
        Assert.Same(exact45, ConsoleButtonNavigator.MoveFocus([origin, exact45], origin, NavigationDirection.Right, wrapAround: false));
    }

    [Fact]
    public void NearestToPoint_PrefersSmallestContainingRect_ThenEdgeDistance_Golden()
    {
        ConsoleFocusableTarget big = Btn("BIG", 0, 0, 200, 100);
        ConsoleFocusableTarget inner = Btn("INNER", 50, 20, 40, 20);
        ConsoleFocusableTarget side = Btn("SIDE", 260, 0, 40, 20);
        ConsoleFocusableTarget[] targets = [big, inner, side];

        Assert.Same(inner, ConsoleButtonNavigator.FindNearestToPoint(targets, 60, 25));
        Assert.Same(big, ConsoleButtonNavigator.FindNearestToPoint(targets, 10, 10));
        Assert.Same(side, ConsoleButtonNavigator.FindNearestToPoint(targets, 250, 10));
    }

    [Fact]
    public void TryRestoreButtonFocus_DisambiguatesDuplicateDisplayValuesByNearestCenter()
    {
        ConsoleFocusableTarget oldTarget = Btn("選択", 300, 120, 80, 24);
        ConsoleFocusableTarget leftNew = Btn("選択", 40, 120, 80, 24);
        ConsoleFocusableTarget rightNew = Btn("選択", 310, 124, 80, 24);

        ConsoleFocusableTarget? restored = SceneFocusState.TryRestoreButtonFocus([leftNew, rightNew], oldTarget);
        Assert.Same(rightNew, restored);
    }
}
