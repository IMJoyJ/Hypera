using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Libretro.Core;
using Hypera.Libretro.Native;
using Hypera.Rendering;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Libretro.Tests;

public sealed partial class HyperaLibretroCoreTests
{
    private static readonly string TallHistoryMenuErb = """
        @SYSTEM_TITLE
        FLAG:0 = -1
        FOR LOCAL, 0, 120
            PRINTFORML HISTORY_LINE_{LOCAL}
        NEXT
        JUMP MENU

        @MENU
        PRINTBUTTON "[0] Zero", 0
        PRINTBUTTON "  [1] One", 1
        PRINTL
        PRINTBUTTON "[2] Two", 2
        PRINTBUTTON "  [3] Three", 3
        PRINTL
        PRINTBUTTON "[4] Four", 4
        PRINTBUTTON "  [5] Five", 5
        PRINTL
        INPUT
        FLAG:0 = RESULT
        PRINTW WAIT_AFTER_INPUT
        JUMP MENU
        """;

    private static readonly string SixtyVerticalButtonsErb = """
        @SYSTEM_TITLE
        FLAG:0 = -1
        JUMP BTN_MENU

        @BTN_MENU
        FOR LOCAL, 0, 60
            PRINTBUTTON @"[{LOCAL}] Button {LOCAL}", LOCAL
            PRINTL
        NEXT
        INPUT
        FLAG:0 = RESULT
        JUMP BTN_MENU
        """;

    [Fact]
    public void ScrollUp_MovesFocusedTargetBoundsDown_HidesOutlineWhenOffScreen_AndRestoresOnScrollBack()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("scroll_track", TallHistoryMenuErb);
        var host = ws.CreateHost();
        host.Variables[CoreOptions.KeyScrollLines] = "1";
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Focus [0] via D-pad Down; verify visible & teal focus outline drawn around it.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        ConsoleFocusableTarget initial = Assert.IsType<ConsoleFocusableTarget>(core.FocusedTarget);
        Assert.Equal("0", initial.DisplayValue);
        Assert.True(initial.IsVisible);
        HtmlButtonContext initialHtml = Assert.IsType<HtmlButtonContext>(initial.HtmlButton);
        Assert.True(
            CountTealOutlinePixelsInRect(host.LastFrameBgra!, ViewportWidth, ViewportHeight, initial.EffectiveDrawBounds, pad: 4) > 0,
            "Expected visible teal focus outline around focused button [0].");

        // Scroll up 1 line with L1: button slides DOWN by one line height (~22px) matching text.
        TapJoypad(core, host, LibretroAbi.JoypadL);
        Assert.Equal(1, core.Engine!.ConsoleBuffer.ScrollOffsetLines);
        ConsoleFocusableTarget afterOne = Assert.IsType<ConsoleFocusableTarget>(core.FocusedTarget);
        Assert.Same(initialHtml, afterOne.HtmlButton);
        Assert.True(afterOne.EffectiveDrawBounds.Y > initial.EffectiveDrawBounds.Y + 10f);
        Assert.Equal(
            initial.EffectiveDrawBounds.Y + core.Engine.Viewport.LineHeight,
            afterOne.EffectiveDrawBounds.Y,
            precision: 1);

        // Scroll far up so [0] is completely below the viewport (IsVisible == false).
        host.MouseWheelUp = 20;
        core.RunFrame();
        host.MouseWheelUp = 0;
        core.RunFrame();

        Assert.True(core.Engine.ConsoleBuffer.ScrollOffsetLines >= 15);
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);
        ConsoleFocusableTarget offscreen = Assert.IsType<ConsoleFocusableTarget>(core.FocusedTarget);
        Assert.Same(initialHtml, offscreen.HtmlButton);
        Assert.False(offscreen.IsVisible);
        Assert.Equal(0, offscreen.PreferredScrollOffsetLines);
        Assert.Equal(string.Empty, core.Engine.HoveredButtonValue);

        // No teal focus outline left floating anywhere below the top-right SCROLL badge (y >= 40).
        int strayTeal = CountTealOutlinePixelsInRect(
            host.LastFrameBgra!,
            ViewportWidth,
            ViewportHeight,
            new LogicalRect(0, 40, ViewportWidth, ViewportHeight - 40),
            pad: 0);
        Assert.Equal(0, strayTeal);

        // Scroll back down to bottom: same logical button returns visible at original bounds with outline.
        host.MouseWheelDown = 40;
        core.RunFrame();
        host.MouseWheelDown = 0;
        core.RunFrame();

        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);
        ConsoleFocusableTarget restored = Assert.IsType<ConsoleFocusableTarget>(core.FocusedTarget);
        Assert.Same(initialHtml, restored.HtmlButton);
        Assert.True(restored.IsVisible);
        Assert.Equal(initial.EffectiveDrawBounds, restored.EffectiveDrawBounds);
        Assert.True(
            CountTealOutlinePixelsInRect(host.LastFrameBgra!, ViewportWidth, ViewportHeight, restored.EffectiveDrawBounds, pad: 4) > 0,
            "Expected teal focus outline to return after scrolling back down.");
    }

    [Fact]
    public void DpadNavigation_WhileScrolledPastAllButtons_SwitchesNeighborAndRevealsOnSameFrame()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("dpad_offscreen_reveal", TallHistoryMenuErb);
        var host = ws.CreateHost();
        host.Variables[CoreOptions.KeyFocusWrap] = "disabled";
        host.Variables[CoreOptions.KeyScrollLines] = "5";
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Focus [0] then scroll up past all 6 active buttons.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        Assert.Equal("0", core.FocusedTarget?.DisplayValue);

        host.MouseWheelUp = 6; // +30 lines
        core.RunFrame();
        host.MouseWheelUp = 0;
        Assert.True(core.Engine!.ConsoleBuffer.ScrollOffsetLines >= 25);
        Assert.False(core.FocusedTarget!.IsVisible);

        // Press D-pad Right: switches [0] -> [1] AND reveals [1] on the exact same frame!
        host.SetJoypadButton(LibretroAbi.JoypadRight, true);
        core.RunFrame();
        Assert.Equal("1", core.FocusedTarget?.DisplayValue);
        Assert.True(core.FocusedTarget!.IsVisible);
        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);
        Assert.True(
            CountTealOutlinePixelsInRect(host.LastFrameBgra!, ViewportWidth, ViewportHeight, core.FocusedTarget.EffectiveDrawBounds, pad: 4) > 0);
        host.SetJoypadButton(LibretroAbi.JoypadRight, false);
        core.RunFrame();

        // Move to bottom-most right boundary [5], scroll away, press Down (boundary stays on [5]): still reveals!
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        Assert.Equal("5", core.FocusedTarget?.DisplayValue);

        host.MouseWheelUp = 6;
        core.RunFrame();
        host.MouseWheelUp = 0;
        Assert.False(core.FocusedTarget!.IsVisible);

        host.SetJoypadButton(LibretroAbi.JoypadDown, true);
        core.RunFrame();
        Assert.Equal("5", core.FocusedTarget?.DisplayValue);
        Assert.True(core.FocusedTarget!.IsVisible);
        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);
    }

    [Fact]
    public void ConfirmButtonA_WhileFocusedButtonOffScreen_ScrollsIntoViewAndActivatesExactButton()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("confirm_offscreen", SixtyVerticalButtonsErb);
        var host = ws.CreateHost();
        host.Variables[CoreOptions.KeyScrollLines] = "5";
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // D-pad Up focuses bottom-most button [59].
        TapJoypad(core, host, LibretroAbi.JoypadUp);
        Assert.Equal("59", core.FocusedTarget?.DisplayValue);
        Assert.True(core.FocusedTarget!.IsVisible);

        // Scroll up 25 lines so a DIFFERENT visible button occupies [59]'s old screen Y, while [59] is off-screen.
        host.MouseWheelUp = 5;
        core.RunFrame();
        host.MouseWheelUp = 0;
        Assert.Equal(25, core.Engine!.ConsoleBuffer.ScrollOffsetLines);
        Assert.Equal("59", core.FocusedTarget?.DisplayValue);
        Assert.False(core.FocusedTarget!.IsVisible);
        Assert.NotNull(core.FocusedTarget.PreferredScrollOffsetLines);

        // Pressing A scrolls [59] back into view and activates [59] (NOT the button at the old Y!).
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(59L, GetFlag(core, 0));
        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);

        // Auto-focus selects top-most [0], which is off-screen ABOVE the viewport at ScrollOffsetLines == 0.
        Assert.Equal("0", core.FocusedTarget?.DisplayValue);
        Assert.False(core.FocusedTarget!.IsVisible);
        Assert.True(core.FocusedTarget.PreferredScrollOffsetLines > 0);
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(0L, GetFlag(core, 0));
    }

    [Fact]
    public void RightAnalogStick_ScrollsWithCorrectPolarity_ImmediateFlick_Smooth28LinesPerSec_AndOskGuard()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("right_stick_scroll", TallHistoryMenuErb);
        var host = ws.CreateHost();
        host.Variables[CoreOptions.KeyScrollLines] = "8"; // verify right stick does NOT scale to 216 lines/sec!
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();
        Assert.True(core.Engine!.ConsoleBuffer.MaxScrollOffsetLines >= 80);

        // Inside deadzone (~0.18 < 0.22) -> no scroll.
        host.RightStickY = -6000;
        core.RunFrame();
        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);

        // Gentle flick UP (-0.35 past 0.22 deadzone) -> immediate +1 line!
        host.RightStickY = -11468;
        core.RunFrame();
        Assert.Equal(1, core.Engine.ConsoleBuffer.ScrollOffsetLines);

        // Instant reversal DOWN without neutral frame -> immediate -1 line back to 0!
        host.RightStickY = 11468;
        core.RunFrame();
        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);

        host.RightStickY = 0;
        core.RunFrame();

        // Full tilt UP (-32767) for 60 frames (1.0s @ 60Hz) -> ~28 lines/sec (26..30).
        host.RightStickY = -32767;
        for (int i = 0; i < 60; i++)
        {
            core.RunFrame();
        }

        int afterFullUp = core.Engine.ConsoleBuffer.ScrollOffsetLines;
        Assert.InRange(afterFullUp, 26, 30);

        host.RightStickY = 0;
        core.RunFrame();

        // Half deflection past deadzone (-0.61 -> linear 0.5 -> single quadratic 0.25 -> ~7 lines/sec, NOT double-squared ~1.75).
        host.RightStickY = -19988;
        for (int i = 0; i < 60; i++)
        {
            core.RunFrame();
        }

        int halfDelta = core.Engine.ConsoleBuffer.ScrollOffsetLines - afterFullUp;
        Assert.InRange(halfDelta, 6, 8);

        host.RightStickY = 0;
        core.RunFrame();

        // Suppressed while OSK is open.
        int beforeOsk = core.Engine.ConsoleBuffer.ScrollOffsetLines;
        core.OnScreenKeyboard.Open(OskTab.Lower);
        host.RightStickY = -32767;
        for (int i = 0; i < 5; i++)
        {
            core.RunFrame();
        }

        Assert.Equal(beforeOsk, core.Engine.ConsoleBuffer.ScrollOffsetLines);
        core.OnScreenKeyboard.Close();
        host.RightStickY = 0;
        core.RunFrame();

        // Full tilt DOWN (+32767) for 60 frames decreases ScrollOffsetLines by ~28 lines.
        int beforeDown = core.Engine.ConsoleBuffer.ScrollOffsetLines;
        host.RightStickY = 32767;
        for (int i = 0; i < 60; i++)
        {
            core.RunFrame();
        }

        int downDelta = beforeDown - core.Engine.ConsoleBuffer.ScrollOffsetLines;
        Assert.InRange(downDelta, 26, 30);

        // Hold further DOWN clamps cleanly at 0.
        for (int i = 0; i < 60; i++)
        {
            core.RunFrame();
        }

        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);
        host.RightStickY = 0;
        core.RunFrame();

        // Also works during PRINTW (AnyKey wait state)!
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(InputRequestKind.AnyKey, core.Engine.PendingInputRequest?.Kind);
        host.RightStickY = -32767;
        core.RunFrame();
        Assert.Equal(1, core.Engine.ConsoleBuffer.ScrollOffsetLines);
    }

    [Fact]
    public void VirtualCursorToggleToFocus_PrefersVisibleTargetWhenScrolled()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("vcursor_visible_snap", SixtyVerticalButtonsErb);
        var host = ws.CreateHost();
        host.Variables[CoreOptions.KeyScrollLines] = "5";
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Enter VirtualCursor via Y, scroll mid-way so buttons exist above, inside, and below viewport.
        TapJoypad(core, host, LibretroAbi.JoypadY);
        Assert.Equal(PointerControlMode.VirtualCursor, core.ControlMode);
        host.MouseWheelUp = 4; // +20 lines
        core.RunFrame();
        host.MouseWheelUp = 0;

        // Toggle back to Focus via Y -> snaps to a VISIBLE button!
        TapJoypad(core, host, LibretroAbi.JoypadY);
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);
        Assert.NotNull(core.FocusedTarget);
        Assert.True(core.FocusedTarget!.IsVisible);
    }

    private static int CountTealOutlinePixelsInRect(byte[] bgra, int width, int height, LogicalRect rect, int pad)
    {
        int x0 = Math.Clamp((int)MathF.Floor(rect.X - pad), 0, width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(rect.Y - pad), 0, height - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(rect.Right + pad), 0, width - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(rect.Bottom + pad), 0, height - 1);

        int count = 0;
        for (int y = y0; y <= y1; y++)
        {
            int rowStart = y * width * 4;
            for (int x = x0; x <= x1; x++)
            {
                int i = rowStart + (x * 4);
                byte b = bgra[i];
                byte g = bgra[i + 1];
                byte r = bgra[i + 2];
                // InputOverlayRenderer.DefaultFocusAccentColor is RGB(20, 184, 166) (#14b8a6).
                if (g >= 110 && b >= 100 && r <= 70 && (g - r) >= 70)
                {
                    count++;
                }
            }
        }

        return count;
    }
}
