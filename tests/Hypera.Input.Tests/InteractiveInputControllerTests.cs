using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Input.State;
using Hypera.Rendering;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Input.Tests;

public sealed class InteractiveInputControllerTests
{
    private static ConsoleFocusableTarget MakeButton(string value, float x, float y, float w = 100f, float h = 24f, long gen = 1)
    {
        var html = new HtmlButtonContext(
            GenerationId: gen,
            IsButton: true,
            IsClearButton: false,
            IsInteger: long.TryParse(value, out long iv),
            IntValue: iv,
            StringValue: value,
            Title: null,
            FocusColorRgba: 0x14B8A6FFu);
        var bounds = new LogicalRect(x, y, w, h);
        return new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            bounds,
            new LogicalPoint(x + (w * 0.5f), y + (h * 0.5f)),
            HtmlButton: html);
    }

    private static InputPromptSnapshot MakePrompt(
        InputRequestKind kind,
        long gen = 1,
        bool isButtonOnly = false,
        IReadOnlyList<ConsoleFocusableTarget>? targets = null,
        string buffer = "",
        long? timeoutMs = null,
        EngineStepStatus status = EngineStepStatus.WaitingInput) =>
        new(
            EngineStatus: status,
            PendingRequest: new InputRequest(gen, kind, TimeoutMilliseconds: timeoutMs),
            IsButtonOnly: isButtonOnly,
            Targets: targets ?? [],
            CurrentInputBuffer: buffer,
            ViewportWidth: 960f,
            ViewportHeight: 540f);

    private static InteractiveInputController CreateModernController(
        HostPlatformPreset platform = HostPlatformPreset.Desktop,
        Action<InputPreferences>? configure = null)
    {
        var prefs = new InputPreferences { KeyboardMode = KeyboardInputMode.Modern };
        configure?.Invoke(prefs);
        return new InteractiveInputController(prefs, platform, CreateMiniEngine());
    }

    private static EmbeddedOskCandidateEngine CreateMiniEngine()
    {
        using var zhMs = new MemoryStream();
        HimeDictionaryCodec.Write(zhMs, OskLanguage.ChinesePinyin,
        [
            new("ni", ["你", "泥", "拟", "逆", "尼", "匿", "腻", "溺", "睨", "妮"]),
            new("xiaoming", ["小明"]),
        ]);
        using var jaMs = new MemoryStream();
        HimeDictionaryCodec.Write(jaMs, OskLanguage.JapaneseKana,
        [
            new("にほん", ["日本", "二本"]),
            new("ゆうしゃ", ["勇者"]),
        ]);
        return new EmbeddedOskCandidateEngine(
            HimeDictionaryCodec.Read(zhMs.ToArray()),
            HimeDictionaryCodec.Read(jaMs.ToArray()));
    }

    [Fact]
    public void LegacyMode_DoesNotInterceptKeyboardNav_AllowsGlobalHotkeys_AndAllowsGamepad()
    {
        var ctrl = new InteractiveInputController(new InputPreferences()); // default Legacy
        ConsoleFocusableTarget[] targets = [MakeButton("0", 10, 10), MakeButton("1", 10, 50)];
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.IntValue, gen: 1, targets: targets);
        var cmds = new List<InputCommand>();
        ctrl.SyncPrompt(prompt, cmds);
        cmds.Clear();

        // Keyboard nav / Z / X not intercepted in Legacy
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("ArrowDown"), prompt, cmds));
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("KeyZ"), prompt, cmds));
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), prompt, cmds));
        Assert.Empty(cmds);

        // Global StateAndHistory & HostChrome hotkeys STILL fire in Legacy
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("F2"), prompt, cmds));
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("F4"), prompt, cmds));
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("F6"), prompt, cmds));
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("F7"), prompt, cmds));
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("F11"), prompt, cmds));
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SaveState);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.LoadState);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SaveSlotPrev);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SaveSlotNext);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ToggleFullscreen);

        // Gamepad works fully in Legacy mode
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.DpadDown), 16.0, prompt, cmds);
        Assert.Equal(LastInputDevice.Gamepad, ctrl.LastInputDevice);
        Assert.Equal("1", ctrl.SceneFocus.Target?.DisplayValue);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.MoveFocus && c.Direction == NavigationDirection.Down);
    }

    [Fact]
    public void InitialFocusRules_CoverBinputNumericWithAndWithoutButtons_AndAllStringPrompts()
    {
        var ctrl = CreateModernController();
        ConsoleFocusableTarget[] btns = [MakeButton("1", 10, 10), MakeButton("2", 10, 50)];

        // 1. BINPUT* disables InputBox -> ConsoleButton
        InputPromptSnapshot binput = MakePrompt(InputRequestKind.StringValue, gen: 1, isButtonOnly: true, targets: btns);
        ctrl.SyncPrompt(binput);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Equal("1", ctrl.SceneFocus.Target?.DisplayValue);

        var cmds = new List<InputCommand>();
        // X/Esc cannot move to InputBox on BINPUT*
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), binput, cmds));
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        // Select cannot open OSK on BINPUT*
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, binput, cmds);
        Assert.False(ctrl.Osk.IsOpen);

        // 2. Numeric INPUT with buttons > 0 -> ConsoleButton
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, gen: 2, targets: btns));
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);

        // 3. Numeric INPUT with 0 buttons -> InputBox
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.IntValue, gen: 3, targets: []));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        // 4. All string prompts (INPUTS / ONEINPUTS / TINPUTS / TONEINPUTS) start in InputBox even with buttons!
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.StringValue, gen: 4, targets: btns));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        ctrl.SyncPrompt(MakePrompt(InputRequestKind.OneString, gen: 5, targets: btns));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        ctrl.SyncPrompt(MakePrompt(InputRequestKind.StringValue, gen: 6, targets: btns, timeoutMs: 1000));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        ctrl.SyncPrompt(MakePrompt(InputRequestKind.OneString, gen: 7, targets: btns, timeoutMs: 1000));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
    }

    [Fact]
    public void NumericInput_TypingDigitsOrMinus_JumpsToInputBoxAndAppendsFirstChar()
    {
        var ctrl = CreateModernController();
        ConsoleFocusableTarget[] btns = [MakeButton("1", 10, 10), MakeButton("2", 10, 50)];
        InputPromptSnapshot numPrompt = MakePrompt(InputRequestKind.IntValue, gen: 1, targets: btns);
        ctrl.SyncPrompt(numPrompt);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);

        var cmds = new List<InputCommand>();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Digit7"), numPrompt, cmds, typedChar: "7"));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.FocusTextInput);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.AppendInputText && c.Text == "7" && !c.BoolValue);

        // Minus on regular INPUT (IntValue) jumps to InputBox with "-" so negative integers can be typed
        InputPromptSnapshot negIntPrompt = MakePrompt(InputRequestKind.IntValue, gen: 2, targets: btns);
        ctrl.SyncPrompt(negIntPrompt);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Minus"), negIntPrompt, cmds, typedChar: "-"));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.FocusTextInput);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.AppendInputText && c.Text == "-" && !c.BoolValue);

        // Minus on ONEINPUT stays on ConsoleButton (no jump, no ghost "-"); only ASCII digits 0..9 submit immediately
        InputPromptSnapshot oneInt = MakePrompt(InputRequestKind.OneInt, gen: 3, targets: btns);
        ctrl.SyncPrompt(oneInt);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        cmds.Clear();
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("Minus"), oneInt, cmds, typedChar: "-"));
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Empty(cmds);
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("NumpadSubtract"), oneInt, cmds, typedChar: "-"));
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Empty(cmds);

        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Digit5"), oneInt, cmds, typedChar: "5"));
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.AppendInputText && c.Text == "5" && c.BoolValue);

        InputPromptSnapshot oneInt2 = MakePrompt(InputRequestKind.OneInt, gen: 4, targets: btns);
        ctrl.SyncPrompt(oneInt2);
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Numpad4"), oneInt2, cmds));
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.AppendInputText && c.Text == "4" && c.BoolValue);
    }

    [Fact]
    public void Tinputs_AutoRefresh_PreservesConsoleButtonFocusAcrossRunningFrame_ResetAfterSubmit()
    {
        var ctrl = CreateModernController();
        ConsoleFocusableTarget[] gen1Btns =
        [
            MakeButton("TOP", 10, 10, gen: 1),
            MakeButton("KEEP", 10, 80, gen: 1),
            MakeButton("KEEP", 250, 80, gen: 1),
        ];
        InputPromptSnapshot p1 = MakePrompt(InputRequestKind.StringValue, gen: 1, targets: gen1Btns, timeoutMs: 1000);
        ctrl.SyncPrompt(p1);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        // ArrowUp jumps to bottom-left ("KEEP" at x=10), ArrowRight moves to second "KEEP" at x=250
        var cmds = new List<InputCommand>();
        ctrl.HandleKeyDown(KeyChord.Parse("ArrowUp"), p1, cmds);
        ctrl.HandleKeyDown(KeyChord.Parse("ArrowRight"), p1, cmds);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Equal(250f, ctrl.SceneFocus.Target!.Bounds.X);

        // Engine briefly runs timeout branch
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.StringValue, gen: 1, status: EngineStepStatus.Running));
        Assert.Equal(SceneFocusKind.None, ctrl.SceneFocus.Kind);

        // New TINPUTS gen 2 with fresh HtmlButtonContext instances at slightly shifted position
        ConsoleFocusableTarget[] gen2Btns =
        [
            MakeButton("TOP", 10, 10, gen: 2),
            MakeButton("KEEP", 10, 82, gen: 2),
            MakeButton("KEEP", 252, 82, gen: 2),
        ];
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.StringValue, gen: 2, targets: gen2Btns, timeoutMs: 1000));
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Equal("KEEP", ctrl.SceneFocus.Target!.DisplayValue);
        Assert.Equal(252f, ctrl.SceneFocus.Target!.Bounds.X);

        // After an explicit submission, the next TINPUTS returns to InputBox
        ctrl.NotifyInputSubmitted();
        ConsoleFocusableTarget[] gen3Btns = [MakeButton("KEEP", 252, 82, gen: 3)];
        ctrl.SyncPrompt(MakePrompt(InputRequestKind.StringValue, gen: 3, targets: gen3Btns, timeoutMs: 1000));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
    }

    [Fact]
    public void InputBoxAndConsoleButton_KeyboardAndGamepadRules_MatchSection42()
    {
        var ctrl = CreateModernController();
        ConsoleFocusableTarget[] btns = [MakeButton("A", 10, 10), MakeButton("B", 10, 60)];
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.StringValue, gen: 1, targets: btns, buffer: "abc");
        ctrl.SyncPrompt(prompt);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        var cmds = new List<InputCommand>();

        // Z / X / Space / Left / Right pass through to edit text freely
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("KeyZ"), prompt, cmds));
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), prompt, cmds));
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("Space"), prompt, cmds));
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("ArrowLeft"), prompt, cmds));
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("ArrowRight"), prompt, cmds));

        // Down is no-op in InputBox
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("ArrowDown"), prompt, cmds));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        // Enter submits, Esc clears
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Enter"), prompt, cmds));
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SubmitInputBuffer);
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Escape"), prompt, cmds));
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ClearInput);
        Assert.True(ctrl.IsCancelConsumedByUi);
        ctrl.HandleKeyUp(KeyChord.Parse("Escape"), cmds);
        Assert.False(ctrl.IsCancelConsumedByUi);

        // Gamepad B in InputBox backspaces 1 char (NOT ClearInput!) and marks cancel consumed
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.East), 16.0, prompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.BackspaceInput);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.ClearInput);
        Assert.True(ctrl.IsCancelConsumedByUi);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);
        Assert.False(ctrl.IsCancelConsumedByUi);

        // Gamepad X in InputBox only fires Undo when buffer is EMPTY
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.West), 16.0, prompt, cmds);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.Undo);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        InputPromptSnapshot emptyPrompt = prompt with { CurrentInputBuffer = "" };
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.West), 16.0, emptyPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.Undo);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, emptyPrompt, cmds);

        // ArrowUp jumps to bottom button ("B"); ArrowDown stays strictly in buttons (never slips into InputBox!)
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("ArrowUp"), prompt, cmds));
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Equal("B", ctrl.SceneFocus.Target!.DisplayValue);

        ctrl.HandleKeyDown(KeyChord.Parse("ArrowDown"), prompt, cmds);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Equal("A", ctrl.SceneFocus.Target!.DisplayValue);

        // Z activates focused button
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyZ"), prompt, cmds));
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ActivateFocusedButton && c.Target!.DisplayValue == "A");

        // X returns to InputBox
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), prompt, cmds));
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.FocusTextInput);
    }

    [Fact]
    public void OskOpen_FirstPhysicalKeySwallowed_ClearsComposition_PreservesCommittedBuffer()
    {
        var ctrl = CreateModernController();
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.StringValue, gen: 1, buffer: "英雄");
        ctrl.SyncPrompt(prompt);

        var cmds = new List<InputCommand>();
        // Gamepad A in InputBox opens OSK
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.South), 16.0, prompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);
        Assert.True(ctrl.Osk.IsOpen);

        ctrl.Osk.SwitchTab(OskTab.Pinyin);
        ctrl.Osk.TypeText("xiaoming");
        Assert.Equal("xiaoming", ctrl.Osk.CompositionText);

        // Pure modifier key does NOT close OSK prematurely
        cmds.Clear();
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("AltLeft"), prompt, cmds));
        Assert.True(ctrl.Osk.IsOpen);

        // First real physical key closes OSK, clears uncommitted composition, preserves committed buffer, SWALLOWS key!
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyA"), prompt, cmds, typedChar: "a"));
        Assert.False(ctrl.Osk.IsOpen);
        Assert.Empty(ctrl.Osk.CompositionText);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        Assert.Equal(LastInputDevice.KeyboardMouse, ctrl.LastInputDevice);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.CloseOsk);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.FocusTextInput);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.ClearInput);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.AppendInputText);

        // Second key goes through normally to edit InputBox
        cmds.Clear();
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("KeyB"), prompt, cmds, typedChar: "b"));
    }

    [Fact]
    public void OskGamepad_BClearsCompositionFirstThenCloses_StartFlushesAndSubmits_XBackspaces()
    {
        var ctrl = CreateModernController();
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.StringValue, gen: 1, buffer: "勇者");
        ctrl.SyncPrompt(prompt);
        var cmds = new List<InputCommand>();

        ctrl.Osk.Open(OskTab.Pinyin);
        ctrl.Osk.TypeText("ni");
        Assert.True(ctrl.Osk.HasComposition);
        Assert.True(ctrl.Osk.CandidatePageCount >= 2); // 10 candidates, pageSize 8

        // R1 advances page, L1 returns
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.R1), 16.0, prompt, cmds);
        Assert.Equal(1, ctrl.Osk.CandidatePage);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.L1), 16.0, prompt, cmds);
        Assert.Equal(0, ctrl.Osk.CandidatePage);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        // X backspaces composition (NOT game Undo!)
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.West), 16.0, prompt, cmds);
        Assert.Equal("n", ctrl.Osk.CompositionText);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.Undo);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        // First B clears composition, OSK stays open
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.East), 16.0, prompt, cmds);
        Assert.True(ctrl.Osk.IsOpen);
        Assert.False(ctrl.Osk.HasComposition);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.CloseOsk);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        // Second B closes OSK preserving committed buffer
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.East), 16.0, prompt, cmds);
        Assert.False(ctrl.Osk.IsOpen);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.CloseOsk);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.ClearInput);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);

        // Start flushes trailing romaji 'n' -> 'ん' and submits
        ctrl.Osk.Open(OskTab.Hiragana);
        ctrl.Osk.ToggleRomajiMode();
        ctrl.Osk.TypeText("nihon");
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Start), 16.0, prompt, cmds);
        Assert.False(ctrl.Osk.IsOpen);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.AppendInputText && c.Text == "にほん");
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SubmitInputBuffer);
    }

    [Fact]
    public void CancelConsumedByUi_PreventsSkipLeakUntilButtonReleased()
    {
        var ctrl = CreateModernController();
        InputPromptSnapshot inputPrompt = MakePrompt(InputRequestKind.StringValue, gen: 1, buffer: "abc");
        InputPromptSnapshot waitPrompt = MakePrompt(InputRequestKind.AnyKey, gen: 2);
        ctrl.SyncPrompt(inputPrompt);
        var cmds = new List<InputCommand>();

        // Press & hold gamepad B in InputBox (consumes B for backspace)
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.East), 16.0, inputPrompt, cmds);
        Assert.False(ctrl.IsMessageSkipActive);

        // Transition to AnyKey wait while B is STILL held -> MUST NOT trigger message skip!
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.East), 16.0, waitPrompt, cmds);
        Assert.False(ctrl.IsMessageSkipActive);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.SetMessageSkip && c.BoolValue);

        // Release B, then press B again in wait state -> NOW message skip activates!
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, waitPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.East), 16.0, waitPrompt, cmds);
        Assert.True(ctrl.IsMessageSkipActive);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetMessageSkip && c.BoolValue);

        // OnFocusLost force-clears skip
        cmds.Clear();
        ctrl.OnFocusLost(cmds);
        Assert.False(ctrl.IsMessageSkipActive);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetMessageSkip && !c.BoolValue);

        // OnGamepadDisconnected force-clears skip
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.R1), 16.0, waitPrompt, cmds);
        Assert.True(ctrl.IsMessageSkipActive);
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.Neutral, 16.0, waitPrompt, cmds);
        Assert.False(ctrl.IsMessageSkipActive);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SetMessageSkip && !c.BoolValue);
    }

    [Fact]
    public void CtrlZ_YieldsToNativeUndoInNonEmptyInputBox_AltLeftAlwaysUndoes_AndGuardsWork()
    {
        var ctrl = CreateModernController(configure: p =>
            p.SetKeyboardOverride(GameAction.SaveState, [KeyChord.Parse("KeyS")])); // bare printable global hotkey
        ConsoleFocusableTarget[] btns = [MakeButton("OK", 10, 10)];
        InputPromptSnapshot nonEmpty = MakePrompt(InputRequestKind.StringValue, gen: 1, targets: btns, buffer: "hello");
        InputPromptSnapshot empty = nonEmpty with { CurrentInputBuffer = "" };
        ctrl.SyncPrompt(nonEmpty);
        var cmds = new List<InputCommand>();

        // Ctrl+Z yields when InputBox is non-empty and OSK is closed
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("Ctrl+KeyZ"), nonEmpty, cmds));
        Assert.Empty(cmds);

        // Alt+ArrowLeft ALWAYS fires game Undo even when InputBox is non-empty
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Alt+ArrowLeft"), nonEmpty, cmds));
        Assert.Single(cmds, c => c.Kind == InputCommandKind.Undo);

        // Ctrl+Z fires game Undo when InputBox is empty
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Ctrl+KeyZ"), empty, cmds));
        Assert.Single(cmds, c => c.Kind == InputCommandKind.Undo);

        // Bare printable global hotkey ('S') does NOT fire in InputBox
        cmds.Clear();
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("KeyS"), nonEmpty, cmds));
        Assert.Empty(cmds);

        // Bare printable global hotkey DOES fire in ConsoleButton
        ctrl.HandleKeyDown(KeyChord.Parse("ArrowUp"), nonEmpty, cmds);
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyS"), nonEmpty, cmds));
        Assert.Single(cmds, c => c.Kind == InputCommandKind.SaveState);

        // Ctrl+Z fires game Undo in ConsoleButton even when buffer non-empty
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Ctrl+KeyZ"), nonEmpty, cmds));
        Assert.Single(cmds, c => c.Kind == InputCommandKind.Undo);

        // IME composing guard blocks everything
        cmds.Clear();
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("Alt+ArrowLeft"), nonEmpty, cmds, isComposing: true));
        Assert.Empty(cmds);

        // IsCapturingBinding guard blocks keyboard and gamepad
        ctrl.IsCapturingBinding = true;
        Assert.False(ctrl.HandleKeyDown(KeyChord.Parse("Alt+ArrowLeft"), nonEmpty, cmds));
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.West), 16.0, nonEmpty, cmds);
        Assert.Empty(cmds);
    }

    [Fact]
    public void MouseClickClosesOsk_UseVirtualKeyboardSettingRespected_AndSaveStateChordsDoNotPopOsk()
    {
        var ctrl = CreateModernController(configure: p => p.ApplyGamepadSaveStateChordPreset(true));
        InputPromptSnapshot prompt = MakePrompt(InputRequestKind.StringValue, gen: 1, buffer: "hi");
        ctrl.SyncPrompt(prompt);
        var cmds = new List<InputCommand>();

        // Clicking INPUT with UseVirtualKeyboardWhenUsingMouse=false does NOT open OSK
        ctrl.HandleInputBoxClicked(prompt, cmds, isTouch: true);
        Assert.Equal(LastInputDevice.Touch, ctrl.LastInputDevice);
        Assert.False(ctrl.Osk.IsOpen);

        // Holding Select + pressing R1 fires SaveState without opening OSK or activating skip
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, prompt, cmds);
        Assert.False(ctrl.Osk.IsOpen);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select, GamepadButton.R1), 16.0, prompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SaveState);
        Assert.False(ctrl.IsMessageSkipActive);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);
        Assert.False(ctrl.Osk.IsOpen); // release of chord-consumed Select does NOT open OSK!

        // Bare Select tap (press then release without chord) opens OSK cleanly
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, prompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, prompt, cmds);
        Assert.True(ctrl.Osk.IsOpen);

        // Direct OSK pointer action responds even though UseVirtualKeyboardWhenUsingMouse=false
        cmds.Clear();
        ctrl.ApplyOskAction(new OskAction(OskActionKind.InputText, "!"), prompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.AppendInputText && c.Text == "!");

        // Clicking game area closes OSK and emits ClickLogicalPoint
        cmds.Clear();
        ctrl.HandlePointerClickGameArea(200f, 100f, isRightClick: false, prompt, cmds);
        Assert.False(ctrl.Osk.IsOpen);
        Assert.Equal(LastInputDevice.KeyboardMouse, ctrl.LastInputDevice);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.CloseOsk);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ClickLogicalPoint && c.LogicalX == 200f && c.LogicalY == 100f);

        // Right-click while OSK is open closes OSK without starting right-click skip
        ctrl.Osk.Open(OskTab.Lower);
        cmds.Clear();
        ctrl.HandlePointerClickGameArea(200f, 100f, isRightClick: true, prompt, cmds);
        Assert.False(ctrl.Osk.IsOpen);
        Assert.False(ctrl.IsMessageSkipActive);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.CloseOsk);
    }

    [Fact]
    public void NintendoPreset_VirtualCursor_UseVirtualKeyboardTrue_AndKeyboardCancelGuard()
    {
        var ctrl = CreateModernController(configure: p =>
        {
            p.ApplyGamepadLayoutPreset(GamepadLayoutPreset.Nintendo);
            p.UseVirtualKeyboardWhenUsingMouse = true;
        });

        ConsoleFocusableTarget[] btns = [MakeButton("1", 100, 100), MakeButton("2", 100, 160)];
        InputPromptSnapshot numPrompt = MakePrompt(InputRequestKind.IntValue, gen: 1, targets: btns);
        ctrl.SyncPrompt(numPrompt);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);

        var cmds = new List<InputCommand>();

        // Nintendo East confirms focused button
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.East), 16.0, numPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ActivateFocusedButton && c.Target!.DisplayValue == "1");
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);

        // Left stick transitions seamlessly to VirtualCursor and moves clamped in viewport
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, LeftX: 1.0f, LeftY: 0f), 100.0, numPrompt, cmds);
        Assert.Equal(PointerControlMode.VirtualCursor, ctrl.PointerMode);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.MoveVirtualCursor);

        // Nintendo East clicks virtual cursor point
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: GamepadStateSnapshot.ButtonBit(GamepadButton.East)), 16.0, numPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ClickLogicalPoint);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);

        // Y (North) toggles back to Focus mode
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.North), 16.0, numPrompt, cmds);
        Assert.Equal(PointerControlMode.Focus, ctrl.PointerMode);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);

        // Nintendo South cancels back to InputBox
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.South), 16.0, numPrompt, cmds);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);

        // Clicking INPUT when UseVirtualKeyboardWhenUsingMouse=true auto-opens OSK (Numpad for numeric prompt!)
        cmds.Clear();
        ctrl.HandleInputBoxClicked(numPrompt, cmds);
        Assert.True(ctrl.Osk.IsOpen);
        Assert.Equal(OskTab.Numpad, ctrl.Osk.ActiveTab);
        ctrl.Osk.Close();

        // Keyboard X consumed transitioning ConsoleButton -> InputBox cannot leak into skip during wait until KeyUp
        ctrl.HandleKeyDown(KeyChord.Parse("ArrowUp"), numPrompt, cmds);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), numPrompt, cmds);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);

        InputPromptSnapshot waitPrompt = MakePrompt(InputRequestKind.AnyKey, gen: 2);
        cmds.Clear();
        ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), waitPrompt, cmds, isRepeat: true);
        Assert.False(ctrl.IsMessageSkipActive);
        ctrl.HandleKeyUp(KeyChord.Parse("KeyX"), cmds);
        ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), waitPrompt, cmds);
        Assert.True(ctrl.IsMessageSkipActive);
    }

    [Fact]
    public void InputBox_VirtualCursor_ConfirmClicksPoint_SelectOpensOsk_AndUpEmitsFocusMode()
    {
        var ctrl = CreateModernController();
        ConsoleFocusableTarget[] btns = [MakeButton("TOP", 100, 100), MakeButton("BOT", 100, 180)];
        InputPromptSnapshot strPrompt = MakePrompt(InputRequestKind.StringValue, gen: 1, targets: btns);
        ctrl.SyncPrompt(strPrompt);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        Assert.Equal(PointerControlMode.Focus, ctrl.PointerMode);

        var cmds = new List<InputCommand>();

        // Left stick enters VirtualCursor while SceneFocus remains InputBox
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, LeftX: 1.0f, LeftY: 0f), 100.0, strPrompt, cmds);
        Assert.Equal(SceneFocusKind.InputBox, ctrl.SceneFocus.Kind);
        Assert.Equal(PointerControlMode.VirtualCursor, ctrl.PointerMode);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ToggleFocusCursorMode && c.PointerMode == PointerControlMode.VirtualCursor);

        // Confirm (A) in VirtualCursor clicks logical point instead of opening OSK
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.South), 16.0, strPrompt, cmds);
        Assert.False(ctrl.Osk.IsOpen);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ClickLogicalPoint && c.LogicalX == ctrl.VirtualCursorX && c.LogicalY == ctrl.VirtualCursorY);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, strPrompt, cmds);

        // ToggleOsk (Select) STILL opens OSK while in VirtualCursor
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, strPrompt, cmds);
        Assert.True(ctrl.Osk.IsOpen);
        ctrl.Osk.Close();
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, strPrompt, cmds);

        // Gamepad D-pad Up jumps to bottom button AND emits ToggleFocusCursorMode(Focus)
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.DpadUp), 16.0, strPrompt, cmds);
        Assert.Equal(PointerControlMode.Focus, ctrl.PointerMode);
        Assert.Equal(SceneFocusKind.ConsoleButton, ctrl.SceneFocus.Kind);
        Assert.Equal("BOT", ctrl.SceneFocus.Target!.DisplayValue);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ToggleFocusCursorMode && c.PointerMode == PointerControlMode.Focus);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, strPrompt, cmds);

        // Return to InputBox, activate VirtualCursor via Y, then keyboard ArrowUp also emits ToggleFocusCursorMode(Focus)
        ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), strPrompt, cmds);
        ctrl.HandleKeyUp(KeyChord.Parse("KeyX"), cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.North), 16.0, strPrompt, cmds);
        Assert.Equal(PointerControlMode.VirtualCursor, ctrl.PointerMode);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, strPrompt, cmds);

        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("ArrowUp"), strPrompt, cmds));
        Assert.Equal(PointerControlMode.Focus, ctrl.PointerMode);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ToggleFocusCursorMode && c.PointerMode == PointerControlMode.Focus);
    }

    [Fact]
    public void ChordPrimaryButton_ReleasedAfterModifier_DoesNotLeakIntoSkipScrollOrDpad()
    {
        var ctrl = CreateModernController(configure: p => p.ApplyGamepadSaveStateChordPreset(true));
        ConsoleFocusableTarget[] btns = [MakeButton("L", 40, 100), MakeButton("R", 200, 100)];
        InputPromptSnapshot numPrompt = MakePrompt(InputRequestKind.IntValue, gen: 1, targets: btns);
        ctrl.SyncPrompt(numPrompt);
        Assert.Equal("L", ctrl.SceneFocus.Target!.DisplayValue);

        var cmds = new List<InputCommand>();

        // 1. Select+R1 (SaveState), then release Select FIRST while R1 remains held -> NO FastForwardSkip leak!
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, numPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select, GamepadButton.R1), 16.0, numPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SaveState);
        Assert.False(ctrl.IsMessageSkipActive);

        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.R1), 16.0, numPrompt, cmds);
        Assert.False(ctrl.IsMessageSkipActive);
        Assert.False(ctrl.Osk.IsOpen);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.SetMessageSkip && c.BoolValue);

        // Releasing R1 and re-pressing R1 activates FastForwardSkip again
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.R1), 16.0, numPrompt, cmds);
        Assert.True(ctrl.IsMessageSkipActive);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);
        Assert.False(ctrl.IsMessageSkipActive);

        // 2. Select+L1 (LoadState), release Select FIRST while L1 remains held -> NO ScrollUp leak!
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, numPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select, GamepadButton.L1), 16.0, numPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.LoadState);
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.L1), 16.0, numPrompt, cmds);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.Scroll);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);

        // 3. Select+DpadRight (SaveSlotNext), release Select FIRST while DpadRight remains held -> NO MoveFocus leak!
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, numPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select, GamepadButton.DpadRight), 16.0, numPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.SaveSlotNext);
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.DpadRight), 16.0, numPrompt, cmds);
        Assert.Equal("L", ctrl.SceneFocus.Target!.DisplayValue);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.MoveFocus);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);

        // Also check Select+DpadRight while OSK is open does not move OSK cursor when Select releases first
        ctrl.Osk.Open(OskTab.Lower);
        int origCol = ctrl.Osk.Col;
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, numPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select, GamepadButton.DpadRight), 16.0, numPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.DpadRight), 16.0, numPrompt, cmds);
        Assert.Equal(origCol, ctrl.Osk.Col);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, numPrompt, cmds);
    }

    [Fact]
    public void GamepadScrollback_WorksDuringWaitState_AndRespectsChordSuppression()
    {
        var ctrl = CreateModernController(configure: p => p.ApplyGamepadSaveStateChordPreset(true));
        InputPromptSnapshot waitPrompt = MakePrompt(InputRequestKind.AnyKey, gen: 1);
        var cmds = new List<InputCommand>();

        // L1 scrolls up
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.L1), 16.0, waitPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.Scroll && c.IntValue > 0);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, waitPrompt, cmds);

        // L2 scrolls down
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.L2), 16.0, waitPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.Scroll && c.IntValue < 0);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, waitPrompt, cmds);

        // R3 scrolls to bottom
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.R3), 16.0, waitPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.ScrollToBottom);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, waitPrompt, cmds);

        // Right stick UP (negative Y) scrolls older lines into view (positive Scroll)
        cmds.Clear();
        ctrl.PollGamepad(new GamepadStateSnapshot(IsConnected: true, ButtonsMask: 0u, RightY: -1.0f), 16.6667, waitPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.Scroll && c.IntValue > 0);
        ctrl.PollGamepad(GamepadStateSnapshot.ConnectedNeutral, 16.0, waitPrompt, cmds);

        // Select+L1 (LoadState) in wait state released modifier-first does NOT leak into ScrollUp
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select), 16.0, waitPrompt, cmds);
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.Select, GamepadButton.L1), 16.0, waitPrompt, cmds);
        Assert.Contains(cmds, c => c.Kind == InputCommandKind.LoadState);
        cmds.Clear();
        ctrl.PollGamepad(GamepadStateSnapshot.FromButtons(GamepadButton.L1), 16.0, waitPrompt, cmds);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.Scroll);
    }

    [Fact]
    public void PhysicalCancelKeyClosingOsk_SetsCancelConsumedGuardUntilKeyUp()
    {
        var ctrl = CreateModernController();
        InputPromptSnapshot strPrompt = MakePrompt(InputRequestKind.StringValue, gen: 1, buffer: "abc");
        InputPromptSnapshot waitPrompt = MakePrompt(InputRequestKind.AnyKey, gen: 2);
        ctrl.SyncPrompt(strPrompt);
        var cmds = new List<InputCommand>();

        // 1. KeyX closing OSK sets _keyboardCancelConsumedByUi
        ctrl.Osk.Open(OskTab.Lower);
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), strPrompt, cmds));
        Assert.False(ctrl.Osk.IsOpen);
        Assert.True(ctrl.IsCancelConsumedByUi);

        // Holding KeyX across prompt -> WAIT must NOT start skip before KeyUp
        cmds.Clear();
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), waitPrompt, cmds, isRepeat: true));
        Assert.False(ctrl.IsMessageSkipActive);
        Assert.DoesNotContain(cmds, c => c.Kind == InputCommandKind.SetMessageSkip && c.BoolValue);

        // After KeyUp, pressing KeyX starts skip normally
        ctrl.HandleKeyUp(KeyChord.Parse("KeyX"), cmds);
        Assert.False(ctrl.IsCancelConsumedByUi);
        ctrl.HandleKeyDown(KeyChord.Parse("KeyX"), waitPrompt, cmds);
        Assert.True(ctrl.IsMessageSkipActive);
        ctrl.HandleKeyUp(KeyChord.Parse("KeyX"), cmds);

        // 2. Escape closing OSK also sets & clears _keyboardCancelConsumedByUi cleanly
        ctrl.SyncPrompt(strPrompt);
        ctrl.Osk.Open(OskTab.Lower);
        Assert.True(ctrl.HandleKeyDown(KeyChord.Parse("Escape"), strPrompt, cmds));
        Assert.False(ctrl.Osk.IsOpen);
        Assert.True(ctrl.IsCancelConsumedByUi);
        ctrl.HandleKeyUp(KeyChord.Parse("Escape"), cmds);
        Assert.False(ctrl.IsCancelConsumedByUi);
    }
}
