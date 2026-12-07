using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Input.State;
using Hypera.Rendering;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Input.Tests;

public sealed class ScrollFocusAndRightStickTests
{
    private static HtmlButtonContext MakeHtml(string value, long gen = 1) =>
        new(
            GenerationId: gen,
            IsButton: true,
            IsClearButton: false,
            IsInteger: long.TryParse(value, out long iv),
            IntValue: iv,
            StringValue: value,
            Title: null,
            FocusColorRgba: 0x14B8A6FFu);

    private static ConsoleFocusableTarget MakeTarget(
        HtmlButtonContext html,
        LogicalRect bounds,
        bool isVisible = true,
        int? preferredScrollOffsetLines = null,
        LogicalRect? unclippedBounds = null,
        LogicalPoint? activationPoint = null) =>
        new(
            FocusableTargetKind.HtmlButton,
            bounds,
            activationPoint ?? new LogicalPoint(bounds.X + (bounds.Width * 0.5f), bounds.Y + (bounds.Height * 0.5f)),
            HtmlButton: html,
            IsVisible: isVisible,
            PreferredScrollOffsetLines: preferredScrollOffsetLines,
            UnclippedBounds: unclippedBounds);

    private static InputPromptSnapshot MakePrompt(
        InputRequestKind kind,
        IReadOnlyList<ConsoleFocusableTarget>? targets = null,
        long gen = 1,
        bool isButtonOnly = false,
        EngineStepStatus status = EngineStepStatus.WaitingInput) =>
        new(
            EngineStatus: status,
            PendingRequest: new InputRequest(gen, kind),
            IsButtonOnly: isButtonOnly,
            Targets: targets ?? [],
            CurrentInputBuffer: string.Empty,
            ViewportWidth: 960f,
            ViewportHeight: 540f);

    private static InteractiveInputController CreateController(
        KeyboardInputMode mode = KeyboardInputMode.Modern,
        Action<InputPreferences>? configure = null)
    {
        var prefs = new InputPreferences { KeyboardMode = mode };
        configure?.Invoke(prefs);
        return new InteractiveInputController(prefs, HostPlatformPreset.Desktop);
    }

    [Fact]
    public void SetScrollOffsetCommand_ClampsNegativeValuesToZero()
    {
        Assert.Equal(InputCommandKind.SetScrollOffset, InputCommand.SetScrollOffset(14).Kind);
        Assert.Equal(14, InputCommand.SetScrollOffset(14).IntValue);
        Assert.Equal(0, InputCommand.SetScrollOffset(0).IntValue);
        Assert.Equal(0, InputCommand.SetScrollOffset(-7).IntValue);
    }

    [Fact]
    public void SyncPrompt_RefreshesBoundsUnclippedAndVisibility_AndRetainsOffScreenFocus()
    {
        var ctrl = CreateController();
        HtmlButtonContext btn0 = MakeHtml("0");
        HtmlButtonContext btn1 = MakeHtml("1");

        var initial0 = MakeTarget(btn0, new LogicalRect(10, 100, 80, 24), isVisible: true, preferredScrollOffsetLines: null, unclippedBounds: new LogicalRect(10, 100, 80, 24));
        var initial1 = MakeTarget(btn1, new LogicalRect(10, 480, 80, 24), isVisible: true, preferredScrollOffsetLines: null, unclippedBounds: new LogicalRect(10, 480, 80, 24));
        var cmds = new List<InputCommand>();

        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, [initial0, initial1]), cmds);
        ctrl.HandleKeyDown(KeyChord.Parse("ArrowDown"), MakePrompt(InputRequestKind.IntValue, [initial0, initial1]), cmds);
        Assert.Same(initial1, ctrl.SceneFocus.Target);

        // Scroll slightly so btn1 is partially clipped at bottom edge
        var clipped1 = MakeTarget(
            btn1,
            new LogicalRect(10, 526, 80, 14),
            isVisible: true,
            preferredScrollOffsetLines: 2,
            unclippedBounds: new LogicalRect(10, 526, 80, 24));
        Assert.NotEqual(SceneFocusState.FromButton(initial1), SceneFocusState.FromButton(clipped1));

        cmds.Clear();
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, [initial0, clipped1]), cmds);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Same(clipped1, ctrl.SceneFocus.Target);
        Assert.Equal(new LogicalRect(10, 526, 80, 14), ctrl.SceneFocus.Target!.Bounds);
        Assert.Equal(new LogicalRect(10, 526, 80, 24), ctrl.SceneFocus.Target.UnclippedBounds);
        Assert.Equal(2, ctrl.SceneFocus.Target.PreferredScrollOffsetLines);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.FocusChanged && ReferenceEquals(c.Target, clipped1));

        // Scroll further so btn1 is completely off-screen below viewport (IsVisible == false): focus MUST remain!
        var offscreen1 = MakeTarget(
            btn1,
            new LogicalRect(10, 680, 80, 24),
            isVisible: false,
            preferredScrollOffsetLines: 0,
            unclippedBounds: new LogicalRect(10, 680, 80, 24));
        cmds.Clear();
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, [initial0, offscreen1]), cmds);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Same(offscreen1, ctrl.SceneFocus.Target);
        Assert.False(ctrl.SceneFocus.Target!.IsVisible);
        Assert.Equal(0, ctrl.SceneFocus.Target.PreferredScrollOffsetLines);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.FocusChanged && ReferenceEquals(c.Target, offscreen1));

        // Only UnclippedBounds changes (tall button still spanning full viewport): must update and emit FocusChanged
        var tallA = MakeTarget(btn1, new LogicalRect(10, 0, 80, 540), isVisible: true, preferredScrollOffsetLines: 4, unclippedBounds: new LogicalRect(10, -20, 80, 700));
        var tallB = MakeTarget(btn1, new LogicalRect(10, 0, 80, 540), isVisible: true, preferredScrollOffsetLines: 4, unclippedBounds: new LogicalRect(10, -40, 80, 700));
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, [initial0, tallA]), cmds);
        cmds.Clear();
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, [initial0, tallB]), cmds);
        Assert.Same(tallB, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.FocusChanged && ReferenceEquals(c.Target, tallB));

        // Identical snapshot with new record instance refreshes reference without duplicate FocusChanged
        var tallBCopy = tallB with { };
        cmds.Clear();
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, [initial0, tallBCopy]), cmds);
        Assert.Same(tallBCopy, ctrl.SceneFocus.Target);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.FocusChanged);
    }

    [Fact]
    public void DirectionalNavigation_FromOffScreenAndBoundary_EmitsSetScrollOffset()
    {
        var ctrl = CreateController(KeyboardInputMode.Modern, p => p.FocusWrapAround = false);
        HtmlButtonContext h0 = MakeHtml("0");
        HtmlButtonContext h1 = MakeHtml("1");
        HtmlButtonContext h2 = MakeHtml("2");

        var t0 = MakeTarget(h0, new LogicalRect(20, 100, 100, 24), isVisible: true, preferredScrollOffsetLines: null);
        var t1 = MakeTarget(h1, new LogicalRect(20, 620, 100, 24), isVisible: false, preferredScrollOffsetLines: 5);
        var t2 = MakeTarget(h2, new LogicalRect(20, 700, 100, 24), isVisible: false, preferredScrollOffsetLines: 0);
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.IntValue, [t0, t1, t2]);
        ctrl.SyncPrompt(prompt);

        var cmds = new List<InputCommand>();

        // Keyboard ArrowDown from visible t0 -> off-screen t1 emits SetScrollOffset(5)
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("ArrowDown"), prompt, cmds));
        Assert.Same(t1, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.MoveFocus && c.Direction == NavigationDirection.Down);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 5);

        // Gamepad DpadDown from off-screen t1 -> off-screen bottom boundary t2 emits SetScrollOffset(0)
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.DpadDown), 16.0, prompt, cmds);
        Assert.Same(t2, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 0);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        // Boundary ArrowDown on off-screen t2 (FocusWrapAround == false, stays on t2) STILL emits SetScrollOffset(0)!
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("ArrowDown"), prompt, cmds));
        Assert.Same(t2, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 0);

        // Navigating to a partially clipped visible target ALSO emits SetScrollOffset
        var partial1 = MakeTarget(h1, new LogicalRect(20, 526, 100, 14), isVisible: true, preferredScrollOffsetLines: 3, unclippedBounds: new LogicalRect(20, 526, 100, 24));
        InputPromptSnapshot partialPrompt = MakePrompt(InputRequestKind.IntValue, [t0, partial1]);
        ctrl.SyncPrompt(partialPrompt);
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("ArrowDown"), partialPrompt, cmds));
        Assert.Same(partial1, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 3);

        // Navigating to a fully visible target does NOT emit SetScrollOffset
        cmds.Clear();
        ctrl.HandleKeyDown(KeyChord.Parse("ArrowUp"), partialPrompt, cmds);
        Assert.Same(t0, ctrl.SceneFocus.Target);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.SetScrollOffset);
    }

    [Fact]
    public void InputBox_NavigateUpWhileScrolledAway_SelectsBottomOffScreenButtonAndEmitsSetScrollOffset()
    {
        var ctrl = CreateController(KeyboardInputMode.Modern);
        var topVisible = MakeTarget(MakeHtml("TOP"), new LogicalRect(20, 80, 100, 24), isVisible: true, preferredScrollOffsetLines: null);
        var bottomOffscreen = MakeTarget(MakeHtml("BOT"), new LogicalRect(20, 920, 100, 24), isVisible: false, preferredScrollOffsetLines: 0);
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.StringValue, [topVisible, bottomOffscreen]);

        ctrl.SyncPrompt(prompt);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        // Keyboard ArrowUp
        var cmds = new List<InputCommand>();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("ArrowUp"), prompt, cmds));
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Same(bottomOffscreen, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 0);

        // Return to InputBox, then verify Gamepad D-pad Up emits SetScrollOffset too
        ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), prompt, cmds);
        ctrl.HandleKeyUp(KeyChord.Parse("KeyX"), cmds);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.DpadUp), 16.0, prompt, cmds);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Same(bottomOffscreen, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 0);
    }

    [Fact]
    public void ConfirmOffScreenButton_EmitsSetScrollOffsetImmediatelyBeforeActivateFocusedButton()
    {
        var ctrl = CreateController(KeyboardInputMode.Modern);
        HtmlButtonContext html = MakeHtml("99");
        var offscreen = MakeTarget(html, new LogicalRect(20, 840, 100, 24), isVisible: false, preferredScrollOffsetLines: 12);
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.IntValue, [offscreen]);
        ctrl.SyncPrompt(prompt);

        // Keyboard Confirm
        var cmds = new List<InputCommand>();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyZ"), prompt, cmds));
        int scrollIdx = cmds.FindIndex(c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 12);
        int activateIdx = cmds.FindIndex(c => c.Kind == InputCommandKind.ActivateFocusedButton && ReferenceEquals(c.Target, offscreen));
        Assert.True(scrollIdx >= 0, "Expected SetScrollOffset(12)");
        Assert.Equal(scrollIdx + 1, activateIdx);

        // Gamepad Confirm
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.South), 16.0, prompt, cmds);
        scrollIdx = cmds.FindIndex(c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 12);
        activateIdx = cmds.FindIndex(c => c.Kind == InputCommandKind.ActivateFocusedButton && ReferenceEquals(c.Target, offscreen));
        Assert.True(scrollIdx >= 0, "Expected SetScrollOffset(12) on gamepad Confirm");
        Assert.Equal(scrollIdx + 1, activateIdx);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        // Visible (even partially clipped) target activates directly without extra SetScrollOffset
        var clippedVisible = MakeTarget(html, new LogicalRect(20, 524, 100, 16), isVisible: true, preferredScrollOffsetLines: 2);
        InputPromptSnapshot visPrompt = MakePrompt(InputRequestKind.IntValue, [clippedVisible]);
        ctrl.SyncPrompt(visPrompt);
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Enter"), visPrompt, cmds));
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.SetScrollOffset);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ActivateFocusedButton && ReferenceEquals(c.Target, clippedVisible));

        // Even before SyncPrompt refreshes SceneFocus, fresher off-screen target in prompt.Targets triggers reveal first
        var movedOffscreen = MakeTarget(html, new LogicalRect(20, 760, 100, 24), isVisible: false, preferredScrollOffsetLines: 8);
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyZ"), MakePrompt(InputRequestKind.IntValue, [movedOffscreen]), cmds));
        scrollIdx = cmds.FindIndex(c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 8);
        activateIdx = cmds.FindIndex(c => c.Kind == InputCommandKind.ActivateFocusedButton && ReferenceEquals(c.Target, movedOffscreen));
        Assert.True(scrollIdx >= 0, "Expected SetScrollOffset(8) from live prompt target");
        Assert.Equal(scrollIdx + 1, activateIdx);
    }

    [Fact]
    public void FindNearestToPoint_AndPointerHover_PreferVisibleTargets_FallbackOnlyWhenNoneVisible()
    {
        var invisibleCloser = MakeTarget(MakeHtml("OFF"), new LogicalRect(100, 100, 80, 24), isVisible: false, preferredScrollOffsetLines: 15);
        var visibleFarther = MakeTarget(MakeHtml("VIS"), new LogicalRect(100, 300, 80, 24), isVisible: true);

        Assert.Same(visibleFarther, SceneFocusState.FindNearestToPoint([invisibleCloser, visibleFarther], 140f, 112f));
        Assert.Same(invisibleCloser, SceneFocusState.FindNearestToPoint([invisibleCloser], 140f, 112f));

        // Pointer move inside an off-screen/invisible target's bounds does NOT steal focus
        var ctrl = CreateController(KeyboardInputMode.Modern);
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.IntValue, [visibleFarther, invisibleCloser]);
        ctrl.SyncPrompt(prompt);
        Assert.Same(visibleFarther, ctrl.SceneFocus.Target);

        var cmds = new List<InputCommand>();
        ctrl.HandlePointerMove(140f, 112f, inside: true, prompt, cmds);
        Assert.Same(visibleFarther, ctrl.SceneFocus.Target);

        // VirtualCursor -> Focus snap prefers visible target
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.North), 16.0, prompt, cmds);
        Assert.Equal(PointerControlMode.VirtualCursor, ctrl.PointerMode);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);
        ctrl.HandlePointerMove(140f, 112f, inside: true, prompt, cmds);
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.DpadDown), 16.0, prompt, cmds);
        Assert.Same(visibleFarther, ctrl.SceneFocus.Target);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        // When ZERO visible targets exist, VirtualCursor -> Focus falls back to off-screen target and reveals it
        InputPromptSnapshot onlyOffscreen = MakePrompt(InputRequestKind.IntValue, [invisibleCloser]);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.North), 16.0, onlyOffscreen, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, onlyOffscreen, cmds);
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.North), 16.0, onlyOffscreen, cmds);
        Assert.Same(invisibleCloser, ctrl.SceneFocus.Target);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetScrollOffset && c.IntValue == 15);
    }

    [Theory]
    [InlineData(KeyboardInputMode.Legacy)]
    [InlineData(KeyboardInputMode.Modern)]
    public void RightStickScroll_PolaritySpeedFlickAndStates_WorkInLegacyAndModern(KeyboardInputMode mode)
    {
        var ctrl = CreateController(mode, p => p.ScrollLinesPerStep = 10); // independent of discrete step size
        var cmds = new List<InputCommand>();

        // 1. AnyKey wait state: deadzone ignored, gentle flick emits immediate +1 / -1
        InputPromptSnapshot waitPrompt = MakePrompt(InputRequestKind.AnyKey, gen: 1);
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -0.20f), 16.6667, waitPrompt, cmds);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.Scroll);

        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -0.35f), 16.6667, waitPrompt, cmds);
        Assert.Equal(LastInputDevice.Gamepad, ctrl.LastInputDevice);
        Assert.Equal(1, cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue));

        // Instant reversal without neutral frame emits immediate -1
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: 0.35f), 16.6667, waitPrompt, cmds);
        Assert.Equal(-1, cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue));
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.6667, waitPrompt, cmds);

        // 2. Full deflection UP (RightY = -1) over 1 second @ 60fps -> ~28 lines/sec (NOT 81 or 270!)
        int totalUp60 = 0;
        for (int i = 0; i < 60; i++)
        {
            cmds.Clear();
            ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -1.0f), 1000.0 / 60.0, waitPrompt, cmds);
            totalUp60 += cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue);
        }

        Assert.InRange(totalUp60, 26, 30);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.6667, waitPrompt, cmds);

        // Full deflection DOWN (RightY = +1) over 1 second @ 120fps -> frame-rate independent -28 lines/sec
        int totalDown120 = 0;
        for (int i = 0; i < 120; i++)
        {
            cmds.Clear();
            ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: 1.0f), 1000.0 / 120.0, waitPrompt, cmds);
            totalDown120 += cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue);
        }

        Assert.InRange(totalDown120, -30, -26);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.6667, waitPrompt, cmds);

        // Half deflection past default deadzone 0.22 (0.61 -> linear 0.5 -> single quadratic 0.25 -> ~7 lines/sec, NOT double-squared ~1.75)
        int totalHalf = 0;
        for (int i = 0; i < 60; i++)
        {
            cmds.Clear();
            ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -0.61f), 1000.0 / 60.0, waitPrompt, cmds);
            totalHalf += cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue);
        }

        Assert.InRange(totalHalf, 6, 8);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.6667, waitPrompt, cmds);

        // 3. WaitingInput with InputBox focus
        var btn = MakeTarget(MakeHtml("1", gen: 2), new LogicalRect(20, 100, 100, 24));
        InputPromptSnapshot strPrompt = MakePrompt(InputRequestKind.StringValue, [btn], gen: 2);
        ctrl.SyncPrompt(strPrompt);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -1.0f), 16.6667, strPrompt, cmds);
        Assert.Equal(1, cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue));
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.6667, strPrompt, cmds);

        // Suppressed when OSK is open
        ctrl.Osk.Open(OskTab.Lower);
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -1.0f), 16.6667, strPrompt, cmds);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.Scroll);
        ctrl.Osk.Close();

        // Suppressed when IsCapturingBinding is true
        ctrl.IsCapturingBinding = true;
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -1.0f), 16.6667, strPrompt, cmds);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.Scroll);
        ctrl.IsCapturingBinding = false;

        // Large single-frame delta scales proportionally instead of capping to 1 line
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -1.0f), 1000.0, strPrompt, cmds);
        Assert.Equal(28, cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue));
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.6667, strPrompt, cmds);

        // 4. WaitingInput with ConsoleButton focus
        InputPromptSnapshot intPrompt = MakePrompt(InputRequestKind.IntValue, [btn], gen: 3);
        ctrl.SyncPrompt(intPrompt);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: 1.0f), 16.6667, intPrompt, cmds);
        Assert.Equal(-1, cmds.Where(c => c.Kind == InputCommandKind.Scroll).Sum(c => c.IntValue));
    }
}
