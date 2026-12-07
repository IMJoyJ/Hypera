using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Input.State;

/// <summary>
/// Read-only view of the engine's current input request, active focusable targets, and committed input buffer.
/// </summary>
public readonly record struct InputPromptSnapshot(
    EngineStepStatus EngineStatus,
    InputRequest? PendingRequest,
    bool IsButtonOnly,
    IReadOnlyList<ConsoleFocusableTarget> Targets,
    string CurrentInputBuffer,
    float ViewportWidth,
    float ViewportHeight)
{
    public bool IsValueInputPrompt =>
        EngineStatus == EngineStepStatus.WaitingInput &&
        PendingRequest is { Kind: InputRequestKind.IntValue or InputRequestKind.OneInt or InputRequestKind.StringValue or InputRequestKind.OneString };

    public bool IsNumericInputPrompt =>
        EngineStatus == EngineStepStatus.WaitingInput &&
        PendingRequest is { Kind: InputRequestKind.IntValue or InputRequestKind.OneInt };

    public bool IsStringInputPrompt =>
        EngineStatus == EngineStepStatus.WaitingInput &&
        PendingRequest is { Kind: InputRequestKind.StringValue or InputRequestKind.OneString };

    public bool IsImmediateSingleCharPrompt =>
        EngineStatus == EngineStepStatus.WaitingInput &&
        PendingRequest is { Kind: InputRequestKind.OneInt or InputRequestKind.OneString };

    public bool IsWaitOrRunningState =>
        EngineStatus is EngineStepStatus.Running or EngineStepStatus.Yielded ||
        (EngineStatus == EngineStepStatus.WaitingInput &&
         PendingRequest is { Kind: InputRequestKind.AnyKey or InputRequestKind.TimedWait or InputRequestKind.MouseClick });
}

/// <summary>
/// Unified host-agnostic input state machine coordinating Legacy/Modern keyboard modes,
/// standard gamepads, pointer/touch switching, first-class <c>InputBox</c> vs <c>ConsoleButton</c> focus,
/// trilingual <see cref="OskSession"/>, global hotkeys, and cancel-to-skip leak suppression.
/// </summary>
public sealed class InteractiveInputController
{
    /// <summary>
    /// Maximum continuous right-stick scrollback speed in console lines per second at full deflection.
    /// </summary>
    public const float RightStickMaxLinesPerSecond = 28f;

    private const double ReferenceFrameMs = 1000.0 / 60.0;

    private static readonly GameAction[] GlobalNonUndoActions =
    [
        GameAction.SaveState,
        GameAction.LoadState,
        GameAction.SaveSlotPrev,
        GameAction.SaveSlotNext,
        GameAction.ToggleFullscreen,
    ];

    private readonly DirectionalRepeater _dpadRepeater = new(channelCount: 4);
    private readonly DirectionalRepeater _scrollRepeater = new(channelCount: 2);

    private InputPreferences _preferences;
    private EffectiveInputBindings _effective;
    private OskTab _lastTextOskTab = OskTab.Lower;

    private long _trackedGenerationId = -1;
    private InputRequestKind? _lastValuePromptKind;
    private bool _lastValuePromptHadTimeout;
    private SceneFocusKind _lastValueFocusKind;
    private ConsoleFocusableTarget? _lastValueFocusedTarget;
    private bool _inputSubmittedSinceLastPrompt;

    private uint _prevGamepadMask;
    private uint _gamepadChordModifiersConsumed;
    private uint _gamepadChordButtonsConsumed;
    private bool _wasGamepadConnected;
    private float _rightStickScrollAccum;
    private int _rightStickLastSign;

    private bool _keyboardCancelConsumedByUi;
    private bool _gamepadCancelConsumedByUi;

    private bool _keyboardCancelSkipHeld;
    private bool _keyboardFastForwardSkipHeld;
    private bool _gamepadCancelSkipHeld;
    private bool _gamepadFastForwardSkipHeld;
    private bool _mouseRightSkipHeld;

    public InteractiveInputController(
        InputPreferences? preferences = null,
        HostPlatformPreset platform = HostPlatformPreset.Desktop,
        IOskCandidateEngine? candidateEngine = null,
        OskSession? oskSession = null)
    {
        Platform = platform;
        _preferences = (preferences?.Clone() ?? new InputPreferences()).Normalize();
        _effective = _preferences.ResolveEffectiveBindings(platform);
        PointerMode = _preferences.PointerMode == PointerControlMode.None
            ? PointerControlMode.Focus
            : _preferences.PointerMode;
        Osk = oskSession ?? new OskSession(candidateEngine ?? EmbeddedOskCandidateEngine.Shared);
    }

    public HostPlatformPreset Platform { get; }

    public InputPreferences Preferences => _preferences;

    public EffectiveInputBindings EffectiveBindings => _effective;

    public OskSession Osk { get; }

    public SceneFocusState SceneFocus { get; private set; } = SceneFocusState.None;

    public PointerControlMode PointerMode { get; private set; } = PointerControlMode.Focus;

    public LastInputDevice LastInputDevice { get; private set; } = LastInputDevice.KeyboardMouse;

    public bool IsCapturingBinding { get; set; }

    public bool IsMessageSkipActive { get; private set; }

    public float VirtualCursorX { get; private set; }

    public float VirtualCursorY { get; private set; }

    /// <summary>
    /// Exposed for diagnostics/testing: indicates whether the currently held cancel input was consumed by a UI
    /// action (backspace, closing OSK, switching from button to input box) and therefore cannot trigger skip until released.
    /// </summary>
    public bool IsCancelConsumedByUi => _keyboardCancelConsumedByUi || _gamepadCancelConsumedByUi;

    public void UpdatePreferences(InputPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        _preferences = preferences.Clone().Normalize();
        _effective = _preferences.ResolveEffectiveBindings(Platform);
    }

    public void NotifyInputSubmitted()
    {
        _inputSubmittedSinceLastPrompt = true;
        _lastValueFocusKind = SceneFocusKind.None;
        _lastValueFocusedTarget = null;
    }

    /// <summary>
    /// Synchronizes <see cref="SceneFocus"/> against the latest engine prompt and visible button targets.
    /// Call whenever a frame or input request generation updates.
    /// </summary>
    public void SyncPrompt(
        InputPromptSnapshot prompt,
        List<InputCommand>? output = null,
        bool isTimeoutRefresh = false)
    {
        IReadOnlyList<ConsoleFocusableTarget> targets = prompt.Targets ?? [];
        ClampCursorToViewport(prompt.ViewportWidth, prompt.ViewportHeight);

        if (!prompt.IsValueInputPrompt || prompt.PendingRequest is not { } req)
        {
            if (SceneFocus.Kind != SceneFocusKind.None)
            {
                // Snapshot prior button focus across transient Running frames so TINPUTS auto-refresh preserves it.
                if (SceneFocus.Kind == SceneFocusKind.ConsoleButton && _lastValuePromptHadTimeout && !_inputSubmittedSinceLastPrompt)
                {
                    _lastValueFocusKind = SceneFocusKind.ConsoleButton;
                    _lastValueFocusedTarget = SceneFocus.Target;
                }

                SetSceneFocus(SceneFocusState.None, output);
            }

            if (Osk.IsOpen)
            {
                Osk.Close(clearComposition: true);
                output?.Add(InputCommand.CloseOsk());
            }

            _trackedGenerationId = prompt.PendingRequest?.GenerationId ?? -1;
            return;
        }

        // Same generation: preserve focus kind, refresh live target reference if needed.
        if (req.GenerationId == _trackedGenerationId)
        {
            if (prompt.IsButtonOnly && SceneFocus.Kind == SceneFocusKind.InputBox)
            {
                ConsoleFocusableTarget? def = ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down);
                SetSceneFocus(def is not null ? SceneFocusState.FromButton(def) : SceneFocusState.None, output);
            }
            else if (SceneFocus.Kind == SceneFocusKind.ConsoleButton)
            {
                ConsoleFocusableTarget? refreshed = SceneFocusState.TryRestoreButtonFocus(targets, SceneFocus.Target)
                    ?? ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down);
                if (refreshed is not null)
                {
                    SetSceneFocus(SceneFocusState.FromButton(refreshed), output);
                }
                else
                {
                    SetSceneFocus(prompt.IsButtonOnly ? SceneFocusState.None : SceneFocusState.InputBox, output);
                }
            }
            else if (SceneFocus.Kind == SceneFocusKind.None && targets.Count > 0 && (prompt.IsButtonOnly || prompt.IsNumericInputPrompt))
            {
                ConsoleFocusableTarget? def = ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down);
                if (def is not null)
                {
                    SetSceneFocus(SceneFocusState.FromButton(def), output);
                }
            }

            RememberPromptFocus(req);
            return;
        }

        // New value input prompt generation!
        bool prevWasTimedString = _lastValuePromptHadTimeout &&
                                  _lastValuePromptKind is InputRequestKind.StringValue or InputRequestKind.OneString;
        bool currIsTimedString = req.TimeoutMilliseconds.HasValue &&
                                 req.Kind is InputRequestKind.StringValue or InputRequestKind.OneString;
        bool shouldPreserveTimedFocus =
            !prompt.IsButtonOnly &&
            (isTimeoutRefresh || (prevWasTimedString && currIsTimedString && !_inputSubmittedSinceLastPrompt)) &&
            (_lastValueFocusKind == SceneFocusKind.ConsoleButton || SceneFocus.Kind == SceneFocusKind.ConsoleButton);

        ConsoleFocusableTarget? prevButton = SceneFocus.Kind == SceneFocusKind.ConsoleButton
            ? SceneFocus.Target
            : _lastValueFocusedTarget;

        _trackedGenerationId = req.GenerationId;
        _inputSubmittedSinceLastPrompt = false;

        SceneFocusState nextFocus;
        if (prompt.IsButtonOnly)
        {
            // BINPUT* disables InputBox unconditionally.
            if (Osk.IsOpen)
            {
                Osk.Close(clearComposition: true);
                output?.Add(InputCommand.CloseOsk());
            }

            ConsoleFocusableTarget? def = ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down);
            nextFocus = def is not null ? SceneFocusState.FromButton(def) : SceneFocusState.None;
        }
        else if (shouldPreserveTimedFocus &&
                 SceneFocusState.TryRestoreButtonFocus(targets, prevButton) is { } restored)
        {
            nextFocus = SceneFocusState.FromButton(restored);
        }
        else if (req.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt)
        {
            if (targets.Count > 0)
            {
                ConsoleFocusableTarget def = ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down)!;
                nextFocus = SceneFocusState.FromButton(def);
            }
            else
            {
                nextFocus = SceneFocusState.InputBox;
            }
        }
        else
        {
            // All INPUTS / ONEINPUTS / TINPUTS / TONEINPUTS default to InputBoxFirst.
            if (_preferences.StringInputPolicy == ModernStringInputPolicy.ButtonsFirstWhenAvailable && targets.Count > 0)
            {
                ConsoleFocusableTarget def = ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down)!;
                nextFocus = SceneFocusState.FromButton(def);
            }
            else
            {
                nextFocus = SceneFocusState.InputBox;
            }
        }

        SetSceneFocus(nextFocus, output);
        if (nextFocus.Kind == SceneFocusKind.InputBox && LastInputDevice == LastInputDevice.KeyboardMouse && !Osk.IsOpen)
        {
            output?.Add(InputCommand.FocusTextInput());
        }

        RememberPromptFocus(req);
    }

    /// <summary>
    /// Processes a physical keyboard key-down event using W3C <c>KeyboardEvent.code</c>.
    /// Returns <see langword="true"/> when the event was consumed and should not reach native text controls.
    /// </summary>
    public bool HandleKeyDown(
        KeyChord chord,
        InputPromptSnapshot prompt,
        List<InputCommand> output,
        string? typedChar = null,
        bool isComposing = false,
        bool isRepeat = false)
    {
        ArgumentNullException.ThrowIfNull(output);

        // Priority 1: Binding capture guard suspends all game dispatch.
        if (IsCapturingBinding)
        {
            return false;
        }

        // Priority 2: IME composition guard passes all keys directly to system IME.
        if (isComposing)
        {
            return false;
        }

        if (chord.IsEmpty)
        {
            return false;
        }

        bool isModifierOnly = KeyChord.IsModifierOnlyCode(chord.Code);
        if (!isModifierOnly)
        {
            LastInputDevice = LastInputDevice.KeyboardMouse;
        }

        // Priority 3: Global preemptive hotkeys (StateAndHistory & HostChrome).
        bool yieldToNativeUndo = false;
        if (!isModifierOnly && TryDispatchGlobalKeyboardHotkey(chord, prompt, isRepeat, output, out yieldToNativeUndo))
        {
            return true;
        }

        if (yieldToNativeUndo)
        {
            return false;
        }

        bool isLegacy = _preferences.KeyboardMode == KeyboardInputMode.Legacy;

        // Priority 4: Wait states (AnyKey / TimedWait / MouseClick / Running / Yielded).
        if (prompt.IsWaitOrRunningState)
        {
            if (isLegacy)
            {
                return false;
            }

            if (isModifierOnly)
            {
                return false;
            }

            if (_effective.MatchesKeyboard(GameAction.Confirm, chord))
            {
                if (!isRepeat)
                {
                    output.Add(InputCommand.AdvanceWait());
                }

                return true;
            }

            if (_effective.MatchesKeyboard(GameAction.CancelOrSkip, chord))
            {
                if (!_keyboardCancelConsumedByUi)
                {
                    _keyboardCancelSkipHeld = true;
                    UpdateCombinedSkip(output);
                }

                return true;
            }

            if (_effective.MatchesKeyboard(GameAction.FastForwardSkip, chord))
            {
                _keyboardFastForwardSkipHeld = true;
                UpdateCombinedSkip(output);
                return true;
            }

            if (TryDispatchKeyboardScroll(chord, output))
            {
                return true;
            }

            return false;
        }

        // Priority 5: First physical keypress while OSK is open closes OSK, clears uncommitted composition,
        // preserves committed INPUT buffer, switches SceneFocus = InputBox, and SWALLOWS that first keypress.
        if (Osk.IsOpen && !isModifierOnly)
        {
            if (_effective.MatchesKeyboard(GameAction.CancelOrSkip, chord) ||
                (chord.Modifiers == KeyModifiers.None && string.Equals(chord.Code, "Escape", StringComparison.Ordinal)))
            {
                _keyboardCancelConsumedByUi = true;
            }

            CloseOskPreservingBuffer(prompt, output, focusInputBox: true);
            return true;
        }

        // Legacy mode: never intercept navigation, Z, X, or editing keys.
        if (isLegacy || isModifierOnly)
        {
            return false;
        }

        // Priority 6: Modern value-input keyboard dispatch.
        if (TryDispatchKeyboardScroll(chord, output))
        {
            return true;
        }

        if (_effective.MatchesKeyboard(GameAction.ToggleOsk, chord))
        {
            if (!isRepeat && !prompt.IsButtonOnly)
            {
                OpenOskForPrompt(prompt, output);
            }

            return true;
        }

        if (!prompt.IsValueInputPrompt)
        {
            return false;
        }

        IReadOnlyList<ConsoleFocusableTarget> targets = prompt.Targets ?? [];

        if (SceneFocus.Kind == SceneFocusKind.InputBox)
        {
            if (_effective.MatchesKeyboard(GameAction.SubmitInput, chord))
            {
                if (!isRepeat)
                {
                    output.Add(InputCommand.SubmitInputBuffer());
                }

                return true;
            }

            if (chord.Modifiers == KeyModifiers.None && string.Equals(chord.Code, "Escape", StringComparison.Ordinal))
            {
                _keyboardCancelConsumedByUi = true;
                output.Add(InputCommand.ClearInput());
                return true;
            }

            if (_effective.MatchesKeyboard(GameAction.NavigateUp, chord))
            {
                ConsoleFocusableTarget? bottom = SceneFocusState.FindBottomButton(targets);
                if (bottom is not null)
                {
                    EnsureFocusPointerMode(output);
                    SetSceneFocus(SceneFocusState.FromButton(bottom), output);
                    RememberCurrentFocus();
                    EmitRevealScrollIfNeeded(bottom, output);
                }

                return true;
            }

            if (_effective.MatchesKeyboard(GameAction.NavigateDown, chord))
            {
                return true; // Explicit no-op in InputBox.
            }

            // Z, X, Space, Left, Right, and all text/editing keys pass through freely to edit the input box.
            return false;
        }

        // SceneFocus == ConsoleButton (or None on BINPUT* with targets)
        if (TryGetKeyboardNavDirection(chord, out NavigationDirection dir))
        {
            MoveButtonFocusStrictly(targets, dir, output);
            return true;
        }

        if (_effective.MatchesKeyboard(GameAction.Confirm, chord))
        {
            if (!isRepeat && SceneFocus.Target is { } activeTarget)
            {
                EmitActivateFocusedButton(targets, activeTarget, output);
            }

            return true;
        }

        if (_effective.MatchesKeyboard(GameAction.CancelOrSkip, chord))
        {
            _keyboardCancelConsumedByUi = true;
            if (!prompt.IsButtonOnly)
            {
                SetSceneFocus(SceneFocusState.InputBox, output);
                RememberCurrentFocus();
                output.Add(InputCommand.FocusTextInput());
            }

            return true;
        }

        if (prompt.IsNumericInputPrompt &&
            !prompt.IsButtonOnly &&
            TryExtractNumericJumpChar(chord, typedChar, out char numChar) &&
            (prompt.PendingRequest?.Kind != InputRequestKind.OneInt || char.IsAsciiDigit(numChar)))
        {
            bool submitImmediate = prompt.PendingRequest?.Kind == InputRequestKind.OneInt;
            SetSceneFocus(SceneFocusState.InputBox, output);
            RememberCurrentFocus();
            output.Add(InputCommand.FocusTextInput());
            output.Add(InputCommand.AppendInputText(numChar.ToString(), submitIfImmediate: submitImmediate));
            return true;
        }

        if (_effective.MatchesKeyboard(GameAction.SubmitInput, chord))
        {
            if (!isRepeat)
            {
                output.Add(InputCommand.SubmitInputBuffer());
            }

            return true;
        }

        if (_effective.MatchesKeyboard(GameAction.ToggleFocusCursorMode, chord))
        {
            if (!isRepeat)
            {
                ToggleFocusAndVirtualCursor(targets, output);
            }

            return true;
        }

        return false;
    }

    public void HandleKeyUp(KeyChord chord, List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (chord.IsEmpty)
        {
            return;
        }

        if (_effective.MatchesKeyboardCode(GameAction.CancelOrSkip, chord.Code) ||
            string.Equals(chord.Code, "Escape", StringComparison.Ordinal))
        {
            _keyboardCancelSkipHeld = false;
            _keyboardCancelConsumedByUi = false;
            UpdateCombinedSkip(output);
        }

        if (_effective.MatchesKeyboardCode(GameAction.FastForwardSkip, chord.Code))
        {
            _keyboardFastForwardSkipHeld = false;
            UpdateCombinedSkip(output);
        }
    }

    /// <summary>
    /// Helper for canvas-only hosts (without a native textbox) to process typed characters when <c>SceneFocus == InputBox</c>.
    /// Marks <c>submitIfImmediate = true</c> on <c>ONEINPUT</c>/<c>ONEINPUTS</c>.
    /// </summary>
    public bool HandleDirectTextInput(string text, InputPromptSnapshot prompt, List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (IsCapturingBinding || string.IsNullOrEmpty(text) || prompt.IsButtonOnly || !prompt.IsValueInputPrompt)
        {
            return false;
        }

        if (Osk.IsOpen)
        {
            CloseOskPreservingBuffer(prompt, output, focusInputBox: true);
            return true;
        }

        if (SceneFocus.Kind != SceneFocusKind.InputBox)
        {
            return false;
        }

        LastInputDevice = LastInputDevice.KeyboardMouse;
        bool immediate = prompt.IsImmediateSingleCharPrompt;
        output.Add(InputCommand.AppendInputText(text, submitIfImmediate: immediate));
        return true;
    }

    /// <summary>
    /// Advances gamepad state by <paramref name="deltaMs"/> milliseconds. Active in BOTH Legacy and Modern keyboard modes.
    /// </summary>
    public void PollGamepad(
        GamepadStateSnapshot current,
        double deltaMs,
        InputPromptSnapshot prompt,
        List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);

        if (!_preferences.GamepadEnabled)
        {
            if (_wasGamepadConnected || _gamepadCancelSkipHeld || _gamepadFastForwardSkipHeld)
            {
                OnGamepadDisconnected(output);
            }

            return;
        }

        if (!current.IsConnected)
        {
            if (_wasGamepadConnected || _gamepadCancelSkipHeld || _gamepadFastForwardSkipHeld)
            {
                OnGamepadDisconnected(output);
            }

            return;
        }

        _wasGamepadConnected = true;

        uint mask = current.ButtonsMask;
        uint pressed = mask & ~_prevGamepadMask;
        uint released = _prevGamepadMask & ~mask;
        _prevGamepadMask = mask;

        // Clear chord consumption flags once the corresponding buttons are released.
        uint releasedConsumedModifiers = _gamepadChordModifiersConsumed & released;
        _gamepadChordModifiersConsumed &= mask;
        _gamepadChordButtonsConsumed &= mask;

        if (IsCapturingBinding)
        {
            ResetRightStickScroll();
            if (_gamepadCancelSkipHeld || _gamepadFastForwardSkipHeld)
            {
                _gamepadCancelSkipHeld = false;
                _gamepadFastForwardSkipHeld = false;
                UpdateCombinedSkip(output);
            }

            return;
        }

        (float leftX, float leftY) = AnalogStickMath.ApplyRadialDeadzone(
            current.LeftX,
            current.LeftY,
            _preferences.AnalogDeadzone,
            quadraticCurve: true);
        float rightY = AnalogStickMath.ApplyAxisDeadzone(
            current.RightY,
            _preferences.AnalogDeadzone,
            quadraticCurve: true);

        if (pressed != 0 || leftX != 0f || leftY != 0f || rightY != 0f)
        {
            LastInputDevice = LastInputDevice.Gamepad;
        }

        // Release cancel-consumed guard once cancel button is fully released.
        bool cancelHeld = _effective.IsGamepadHeld(GameAction.CancelOrSkip, mask);
        if (!cancelHeld)
        {
            _gamepadCancelConsumedByUi = false;
            _gamepadCancelSkipHeld = false;
        }

        uint consumedPressed = 0u;

        // Priority 3a: Two-button modifier-chord global hotkeys (e.g. Select + R1 for SaveState).
        consumedPressed |= DispatchGamepadGlobalHotkeys(mask, pressed, requireModifier: true, prompt, output);

        // Priority 3b: Single-button global hotkeys (excluding Undo, which has special OSK/InputBox rules).
        uint availablePressed = pressed & ~consumedPressed;
        for (int i = 0; i < GlobalNonUndoActions.Length; i++)
        {
            GameAction action = GlobalNonUndoActions[i];
            if (_effective.IsGamepadJustPressed(action, mask, availablePressed, out GamepadBinding matched, requireModifier: false, allowModifier: false))
            {
                EmitGlobalAction(action, output);
                consumedPressed |= GamepadStateSnapshot.ButtonBit(matched.Button);
                availablePressed &= ~GamepadStateSnapshot.ButtonBit(matched.Button);
            }
        }

        // Defer bare ToggleOsk to release edge only when its button is also used as a chord modifier (e.g. Select+R1).
        bool toggleOskTriggered = CheckToggleOskTrigger(mask, availablePressed, released, releasedConsumedModifiers);

        // Mask out primary buttons that participated in an active/recently-fired chord until those buttons are released.
        uint unconsumedMask = mask & ~_gamepadChordButtonsConsumed;

        // Priority 4: Wait states (AnyKey / TimedWait / MouseClick / Running / Yielded).
        if (prompt.IsWaitOrRunningState)
        {
            _dpadRepeater.Reset();

            if (!Osk.IsOpen)
            {
                ProcessGamepadScrollback(mask, unconsumedMask, availablePressed, rightY, deltaMs, output);
            }
            else
            {
                _scrollRepeater.Reset();
                ResetRightStickScroll();
            }

            if (_effective.IsGamepadJustPressed(GameAction.Undo, mask, availablePressed, out GamepadBinding undoMatched))
            {
                EmitGlobalAction(GameAction.Undo, output);
                consumedPressed |= GamepadStateSnapshot.ButtonBit(undoMatched.Button);
                availablePressed &= ~GamepadStateSnapshot.ButtonBit(undoMatched.Button);
            }

            if (_effective.IsGamepadJustPressed(GameAction.Confirm, mask, availablePressed, out _))
            {
                output.Add(InputCommand.AdvanceWait());
            }

            if (_effective.IsGamepadJustPressed(GameAction.CancelOrSkip, mask, availablePressed, out _) &&
                _preferences.BButton == BButtonBehavior.Undo)
            {
                _gamepadCancelConsumedByUi = true;
                output.Add(InputCommand.Undo());
            }

            bool unconsumedCancelHeld = _effective.IsGamepadHeld(GameAction.CancelOrSkip, unconsumedMask);
            _gamepadCancelSkipHeld = !Osk.IsOpen &&
                                     unconsumedCancelHeld &&
                                     !_gamepadCancelConsumedByUi &&
                                     _preferences.BButton == BButtonBehavior.RightClick;

            _gamepadFastForwardSkipHeld = !Osk.IsOpen &&
                                          !HasAnyActiveChordModifier(mask) &&
                                          _effective.IsGamepadHeld(GameAction.FastForwardSkip, unconsumedMask);

            UpdateCombinedSkip(output);
            return;
        }

        // Priority 5/6a: OSK open routing.
        if (Osk.IsOpen)
        {
            _gamepadCancelSkipHeld = false;
            _gamepadFastForwardSkipHeld = false;
            UpdateCombinedSkip(output);
            _scrollRepeater.Reset();
            ResetRightStickScroll();

            if (toggleOskTriggered)
            {
                CloseOskPreservingBuffer(prompt, output, focusInputBox: true);
                return;
            }

            PollOskGamepad(mask, unconsumedMask, availablePressed, deltaMs, prompt, output);
            return;
        }

        // Value input (OSK closed): CancelOrSkip never activates skip here; FastForwardSkip follows R1/R2 unless in/from chord.
        _gamepadCancelSkipHeld = false;
        _gamepadFastForwardSkipHeld = !HasAnyActiveChordModifier(mask) &&
                                      _effective.IsGamepadHeld(GameAction.FastForwardSkip, unconsumedMask);
        UpdateCombinedSkip(output);

        // Scrollback (L1 / L2 / R3 / Right Stick Y)
        ProcessGamepadScrollback(mask, unconsumedMask, availablePressed, rightY, deltaMs, output);

        if (!prompt.IsValueInputPrompt)
        {
            _dpadRepeater.Reset();
            return;
        }

        IReadOnlyList<ConsoleFocusableTarget> targets = prompt.Targets ?? [];

        // Left analog stick seamlessly activates & moves virtual cursor.
        if (leftX != 0f || leftY != 0f)
        {
            AdvanceVirtualCursor(leftX, leftY, deltaMs, prompt.ViewportWidth, prompt.ViewportHeight, output);
        }

        if (SceneFocus.Kind == SceneFocusKind.InputBox)
        {
            bool upHeld = !HasAnyActiveChordModifier(mask) && _effective.IsGamepadHeld(GameAction.NavigateUp, unconsumedMask);
            if (_dpadRepeater.Update(0, upHeld, deltaMs))
            {
                ConsoleFocusableTarget? bottom = SceneFocusState.FindBottomButton(targets);
                if (bottom is not null)
                {
                    EnsureFocusPointerMode(output);
                    SetSceneFocus(SceneFocusState.FromButton(bottom), output);
                    RememberCurrentFocus();
                    EmitRevealScrollIfNeeded(bottom, output);
                }
            }

            _dpadRepeater.ResetChannel(1);
            _dpadRepeater.ResetChannel(2);
            _dpadRepeater.ResetChannel(3);

            if (toggleOskTriggered)
            {
                if (!prompt.IsButtonOnly)
                {
                    OpenOskForPrompt(prompt, output);
                }

                return;
            }

            if (_effective.IsGamepadJustPressed(GameAction.Confirm, mask, availablePressed, out _))
            {
                if (PointerMode == PointerControlMode.VirtualCursor)
                {
                    output.Add(InputCommand.ClickLogicalPoint(VirtualCursorX, VirtualCursorY));
                }
                else if (!prompt.IsButtonOnly)
                {
                    OpenOskForPrompt(prompt, output);
                }

                return;
            }

            if (_effective.IsGamepadJustPressed(GameAction.SubmitInput, mask, availablePressed, out _))
            {
                output.Add(InputCommand.SubmitInputBuffer());
                return;
            }

            if (_effective.IsGamepadJustPressed(GameAction.CancelOrSkip, mask, availablePressed, out _))
            {
                // Frozen decision #5: Gamepad B in InputBox backspaces 1 char and prevents skip leak until release.
                _gamepadCancelConsumedByUi = true;
                if (prompt.CurrentInputBuffer.Length > 0)
                {
                    output.Add(InputCommand.BackspaceInput());
                }

                return;
            }

            if (_effective.IsGamepadJustPressed(GameAction.Undo, mask, availablePressed, out _))
            {
                if (prompt.CurrentInputBuffer.Length == 0)
                {
                    output.Add(InputCommand.Undo());
                }

                return;
            }

            if (_effective.IsGamepadJustPressed(GameAction.ToggleFocusCursorMode, mask, availablePressed, out _))
            {
                ToggleFocusAndVirtualCursor(targets, output);
            }

            return;
        }

        // SceneFocus == ConsoleButton (or None during BINPUT*)
        if (!HasAnyActiveChordModifier(mask))
        {
            NavigationDirection? navDir = _dpadRepeater.UpdateCardinal(
                _effective.IsGamepadHeld(GameAction.NavigateUp, unconsumedMask),
                _effective.IsGamepadHeld(GameAction.NavigateDown, unconsumedMask),
                _effective.IsGamepadHeld(GameAction.NavigateLeft, unconsumedMask),
                _effective.IsGamepadHeld(GameAction.NavigateRight, unconsumedMask),
                deltaMs);

            if (navDir.HasValue)
            {
                if (PointerMode == PointerControlMode.VirtualCursor)
                {
                    PointerMode = PointerControlMode.Focus;
                    output.Add(InputCommand.ToggleFocusCursorMode(PointerMode));
                    ConsoleFocusableTarget? nearest = SceneFocusState.FindNearestToPoint(targets, VirtualCursorX, VirtualCursorY);
                    if (nearest is not null)
                    {
                        SetSceneFocus(SceneFocusState.FromButton(nearest), output);
                        RememberCurrentFocus();
                        EmitRevealScrollIfNeeded(nearest, output);
                    }
                }
                else
                {
                    MoveButtonFocusStrictly(targets, navDir.Value, output);
                }
            }
        }
        else
        {
            _dpadRepeater.Reset();
        }

        if (toggleOskTriggered && !prompt.IsButtonOnly)
        {
            OpenOskForPrompt(prompt, output);
            return;
        }

        if (_effective.IsGamepadJustPressed(GameAction.Confirm, mask, availablePressed, out _))
        {
            if (PointerMode == PointerControlMode.VirtualCursor)
            {
                output.Add(InputCommand.ClickLogicalPoint(VirtualCursorX, VirtualCursorY));
            }
            else if (SceneFocus.Target is { } active)
            {
                EmitActivateFocusedButton(targets, active, output);
            }
        }

        if (_effective.IsGamepadJustPressed(GameAction.CancelOrSkip, mask, availablePressed, out _))
        {
            _gamepadCancelConsumedByUi = true;
            if (!prompt.IsButtonOnly)
            {
                SetSceneFocus(SceneFocusState.InputBox, output);
                RememberCurrentFocus();
                output.Add(InputCommand.FocusTextInput());
            }
        }

        if (_effective.IsGamepadJustPressed(GameAction.SubmitInput, mask, availablePressed, out _))
        {
            output.Add(InputCommand.SubmitInputBuffer());
        }

        if (_effective.IsGamepadJustPressed(GameAction.Undo, mask, availablePressed, out _))
        {
            output.Add(InputCommand.Undo());
        }

        if (_effective.IsGamepadJustPressed(GameAction.ToggleFocusCursorMode, mask, availablePressed, out _))
        {
            ToggleFocusAndVirtualCursor(targets, output);
        }
    }

    public void HandlePointerMove(
        float logicalX,
        float logicalY,
        bool inside,
        InputPromptSnapshot prompt,
        List<InputCommand> output,
        bool isTouch = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        LastInputDevice = isTouch ? LastInputDevice.Touch : LastInputDevice.KeyboardMouse;
        VirtualCursorX = Math.Clamp(logicalX, 0f, MathF.Max(0f, prompt.ViewportWidth - 1f));
        VirtualCursorY = Math.Clamp(logicalY, 0f, MathF.Max(0f, prompt.ViewportHeight - 1f));

        if (inside && prompt.IsValueInputPrompt && !Osk.IsOpen && SceneFocus.Kind == SceneFocusKind.ConsoleButton)
        {
            IReadOnlyList<ConsoleFocusableTarget> targets = prompt.Targets ?? [];
            ConsoleFocusableTarget? containing = FindSmallestContainingTarget(targets, logicalX, logicalY);
            if (containing is not null && !containing.Matches(SceneFocus.Target))
            {
                SetSceneFocus(SceneFocusState.FromButton(containing), output);
                RememberCurrentFocus();
            }
        }

        output.Add(InputCommand.HoverLogicalPoint(VirtualCursorX, VirtualCursorY, inside));
    }

    public void HandlePointerClickGameArea(
        float logicalX,
        float logicalY,
        bool isRightClick,
        InputPromptSnapshot prompt,
        List<InputCommand> output,
        bool isTouch = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (IsCapturingBinding)
        {
            return;
        }

        LastInputDevice = isTouch ? LastInputDevice.Touch : LastInputDevice.KeyboardMouse;
        VirtualCursorX = Math.Clamp(logicalX, 0f, MathF.Max(0f, prompt.ViewportWidth - 1f));
        VirtualCursorY = Math.Clamp(logicalY, 0f, MathF.Max(0f, prompt.ViewportHeight - 1f));

        if (isRightClick)
        {
            if (Osk.IsOpen)
            {
                CloseOskPreservingBuffer(prompt, output, focusInputBox: true);
                return;
            }

            _mouseRightSkipHeld = true;
            UpdateCombinedSkip(output);
            output.Add(InputCommand.ClickLogicalPoint(VirtualCursorX, VirtualCursorY, rightClick: true));
            return;
        }

        if (Osk.IsOpen)
        {
            CloseOskPreservingBuffer(prompt, output, focusInputBox: false);
        }

        if (prompt.IsWaitOrRunningState && prompt.PendingRequest?.Kind is InputRequestKind.AnyKey or InputRequestKind.TimedWait)
        {
            output.Add(InputCommand.AdvanceWait());
            return;
        }

        output.Add(InputCommand.ClickLogicalPoint(VirtualCursorX, VirtualCursorY, rightClick: false));
    }

    public void HandlePointerRightButtonUp(List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_mouseRightSkipHeld)
        {
            _mouseRightSkipHeld = false;
            UpdateCombinedSkip(output);
        }
    }

    public void HandleInputBoxClicked(
        InputPromptSnapshot prompt,
        List<InputCommand> output,
        bool isTouch = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (IsCapturingBinding || prompt.IsButtonOnly)
        {
            return;
        }

        LastInputDevice = isTouch ? LastInputDevice.Touch : LastInputDevice.KeyboardMouse;
        SetSceneFocus(SceneFocusState.InputBox, output);
        RememberCurrentFocus();
        output.Add(InputCommand.FocusTextInput());

        if (_preferences.UseVirtualKeyboardWhenUsingMouse && !Osk.IsOpen)
        {
            OpenOskForPrompt(prompt, output);
        }
    }

    public void HandleSubmitButtonClicked(List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (IsCapturingBinding)
        {
            return;
        }

        if (Osk.IsOpen)
        {
            string flushed = Osk.FlushComposition();
            if (flushed.Length > 0)
            {
                output.Add(InputCommand.AppendInputText(flushed));
            }

            Osk.Close(clearComposition: true);
            output.Add(InputCommand.CloseOsk());
        }

        output.Add(InputCommand.SubmitInputBuffer());
    }

    public void HandleOskToggleButtonClicked(InputPromptSnapshot prompt, List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (IsCapturingBinding || prompt.IsButtonOnly)
        {
            return;
        }

        if (Osk.IsOpen)
        {
            CloseOskPreservingBuffer(prompt, output, focusInputBox: true);
        }
        else
        {
            OpenOskForPrompt(prompt, output);
        }
    }

    /// <summary>
    /// Translates a direct pointer/touch OSK action (always active even when <see cref="InputPreferences.UseVirtualKeyboardWhenUsingMouse"/> is <see langword="false"/>).
    /// </summary>
    public void ApplyOskAction(OskAction action, InputPromptSnapshot prompt, List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        switch (action.Kind)
        {
            case OskActionKind.None:
            case OskActionKind.CompositionChanged:
                break;

            case OskActionKind.TabChanged:
                if (Osk.ActiveTab != OskTab.Numpad)
                {
                    _lastTextOskTab = Osk.ActiveTab;
                }

                break;

            case OskActionKind.InputText:
                if (!string.IsNullOrEmpty(action.Text))
                {
                    bool immediate = prompt.IsImmediateSingleCharPrompt && action.Text.Length == 1;
                    output.Add(InputCommand.AppendInputText(action.Text, submitIfImmediate: immediate));
                    if (immediate)
                    {
                        Osk.Close(clearComposition: true);
                        output.Add(InputCommand.CloseOsk());
                    }
                }

                break;

            case OskActionKind.Backspace:
                output.Add(InputCommand.BackspaceInput());
                break;

            case OskActionKind.Clear:
                output.Add(InputCommand.ClearInput());
                break;

            case OskActionKind.Cancel:
                CloseOskPreservingBuffer(prompt, output, focusInputBox: true);
                break;

            case OskActionKind.Submit:
                if (!string.IsNullOrEmpty(action.Text))
                {
                    output.Add(InputCommand.AppendInputText(action.Text));
                }

                Osk.Close(clearComposition: true);
                output.Add(InputCommand.CloseOsk());
                output.Add(InputCommand.SubmitInputBuffer());
                break;

            case OskActionKind.OpenNativeIme:
                output.Add(InputCommand.OpenNativeIme());
                break;
        }
    }

    /// <summary>
    /// Forces all message-skip latches off and resets repeaters when the host window loses focus.
    /// </summary>
    public void OnFocusLost(List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _keyboardCancelSkipHeld = false;
        _keyboardFastForwardSkipHeld = false;
        _gamepadCancelSkipHeld = false;
        _gamepadFastForwardSkipHeld = false;
        _mouseRightSkipHeld = false;
        _keyboardCancelConsumedByUi = false;
        _gamepadCancelConsumedByUi = false;
        _gamepadChordModifiersConsumed = 0u;
        _gamepadChordButtonsConsumed = 0u;
        ResetRightStickScroll();
        _dpadRepeater.Reset();
        _scrollRepeater.Reset();
        UpdateCombinedSkip(output);
    }

    /// <summary>
    /// Forces gamepad message-skip latches off and resets repeaters on controller disconnect.
    /// </summary>
    public void OnGamepadDisconnected(List<InputCommand> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _wasGamepadConnected = false;
        _prevGamepadMask = 0u;
        _gamepadChordModifiersConsumed = 0u;
        _gamepadChordButtonsConsumed = 0u;
        _gamepadCancelSkipHeld = false;
        _gamepadFastForwardSkipHeld = false;
        _gamepadCancelConsumedByUi = false;
        ResetRightStickScroll();
        _dpadRepeater.Reset();
        _scrollRepeater.Reset();
        UpdateCombinedSkip(output);
    }

    private void ProcessGamepadScrollback(
        uint mask,
        uint unconsumedMask,
        uint availablePressed,
        float rightY,
        double deltaMs,
        List<InputCommand> output)
    {
        if (!HasAnyActiveChordModifier(mask))
        {
            if (_scrollRepeater.Update(0, _effective.IsGamepadHeld(GameAction.ScrollUp, unconsumedMask), deltaMs))
            {
                output.Add(InputCommand.Scroll(_preferences.ScrollLinesPerStep));
            }

            if (_scrollRepeater.Update(1, _effective.IsGamepadHeld(GameAction.ScrollDown, unconsumedMask), deltaMs))
            {
                output.Add(InputCommand.Scroll(-_preferences.ScrollLinesPerStep));
            }
        }
        else
        {
            _scrollRepeater.Reset();
        }

        if (_effective.IsGamepadJustPressed(GameAction.ScrollToBottom, mask, availablePressed, out _))
        {
            output.Add(InputCommand.ScrollToBottom());
        }

        // rightY is already deadzone-filtered with a single quadratic curve via AnalogStickMath.ApplyAxisDeadzone;
        // do not square it again. W3C/XInput polarity: RightY < 0 (UP) -> Scroll(+lines), RightY > 0 (DOWN) -> Scroll(-lines).
        if (rightY != 0f)
        {
            int scrollSign = rightY < 0f ? 1 : -1;
            double dtSec = (double.IsFinite(deltaMs) && deltaMs > 0.0 ? deltaMs : ReferenceFrameMs) / 1000.0;
            float deltaLines = (float)(-rightY * RightStickMaxLinesPerSecond * dtSec);

            if (scrollSign != _rightStickLastSign)
            {
                // Newly tilted past deadzone or reversed direction: guarantee immediate 1-line flick response.
                _rightStickLastSign = scrollSign;
                _rightStickScrollAccum = MathF.Abs(deltaLines) >= 1f ? deltaLines : scrollSign;
            }
            else
            {
                _rightStickScrollAccum += deltaLines;
            }

            int wholeLines = (int)_rightStickScrollAccum;
            if (wholeLines != 0)
            {
                _rightStickScrollAccum -= wholeLines;
                output.Add(InputCommand.Scroll(wholeLines));
            }
        }
        else
        {
            ResetRightStickScroll();
        }
    }

    private void EnsureFocusPointerMode(List<InputCommand> output)
    {
        if (PointerMode != PointerControlMode.Focus)
        {
            PointerMode = PointerControlMode.Focus;
            output.Add(InputCommand.ToggleFocusCursorMode(PointerControlMode.Focus));
        }
    }

    private void PollOskGamepad(
        uint mask,
        uint unconsumedMask,
        uint availablePressed,
        double deltaMs,
        InputPromptSnapshot prompt,
        List<InputCommand> output)
    {
        if (!HasAnyActiveChordModifier(mask))
        {
            NavigationDirection? navDir = _dpadRepeater.UpdateCardinal(
                _effective.IsGamepadHeld(GameAction.NavigateUp, unconsumedMask),
                _effective.IsGamepadHeld(GameAction.NavigateDown, unconsumedMask),
                _effective.IsGamepadHeld(GameAction.NavigateLeft, unconsumedMask),
                _effective.IsGamepadHeld(GameAction.NavigateRight, unconsumedMask),
                deltaMs);

            if (navDir.HasValue)
            {
                switch (navDir.Value)
                {
                    case NavigationDirection.Up: Osk.MoveCursor(-1, 0); break;
                    case NavigationDirection.Down: Osk.MoveCursor(1, 0); break;
                    case NavigationDirection.Left: Osk.MoveCursor(0, -1); break;
                    case NavigationDirection.Right: Osk.MoveCursor(0, 1); break;
                }
            }
        }
        else
        {
            _dpadRepeater.Reset();
        }

        if ((availablePressed & GamepadStateSnapshot.ButtonBit(GamepadButton.L1)) != 0)
        {
            Osk.PreviousCandidatePage();
        }

        if ((availablePressed & GamepadStateSnapshot.ButtonBit(GamepadButton.R1)) != 0)
        {
            Osk.NextCandidatePage();
        }

        if (_effective.IsGamepadJustPressed(GameAction.Confirm, mask, availablePressed, out _))
        {
            ApplyOskAction(Osk.ActivateSelected(), prompt, output);
            return;
        }

        if ((availablePressed & GamepadStateSnapshot.ButtonBit(GamepadButton.West)) != 0)
        {
            ApplyOskAction(Osk.Backspace(), prompt, output);
            return;
        }

        if (_effective.IsGamepadJustPressed(GameAction.CancelOrSkip, mask, availablePressed, out _))
        {
            _gamepadCancelConsumedByUi = true;
            OskAction cancelAction = Osk.Cancel();
            if (cancelAction.Kind == OskActionKind.Cancel)
            {
                ApplyOskAction(cancelAction, prompt, output);
            }

            return;
        }

        if (_effective.IsGamepadJustPressed(GameAction.SubmitInput, mask, availablePressed, out _))
        {
            string flushed = Osk.FlushComposition();
            ApplyOskAction(new OskAction(OskActionKind.Submit, flushed.Length > 0 ? flushed : null), prompt, output);
        }
    }

    private bool TryDispatchGlobalKeyboardHotkey(
        KeyChord chord,
        InputPromptSnapshot prompt,
        bool isRepeat,
        List<InputCommand> output,
        out bool yieldToNativeUndo)
    {
        yieldToNativeUndo = false;
        bool blockBarePrintable = SceneFocus.Kind == SceneFocusKind.InputBox || Osk.IsOpen;

        if (_effective.MatchesKeyboard(GameAction.Undo, chord))
        {
            if (chord.IsBarePrintableKey && blockBarePrintable)
            {
                return false;
            }

            // Special rule (Plan 4.1): Ctrl+Z yields to native text undo when editing non-empty InputBox with OSK closed.
            // Alt+ArrowLeft always fires game Undo.
            bool isCtrlZ = chord.Modifiers == KeyModifiers.Ctrl &&
                           string.Equals(chord.Code, "KeyZ", StringComparison.Ordinal);
            if (isCtrlZ &&
                !Osk.IsOpen &&
                prompt.CurrentInputBuffer.Length > 0 &&
                (SceneFocus.Kind == SceneFocusKind.InputBox ||
                 (_preferences.KeyboardMode == KeyboardInputMode.Legacy && !prompt.IsButtonOnly && prompt.IsValueInputPrompt)))
            {
                yieldToNativeUndo = true;
                return false;
            }

            if (!isRepeat)
            {
                output.Add(InputCommand.Undo());
            }

            return true;
        }

        for (int i = 0; i < GlobalNonUndoActions.Length; i++)
        {
            GameAction action = GlobalNonUndoActions[i];
            if (!_effective.MatchesKeyboard(action, chord))
            {
                continue;
            }

            if (chord.IsBarePrintableKey && blockBarePrintable)
            {
                return false;
            }

            if (!isRepeat)
            {
                EmitGlobalAction(action, output);
            }

            return true;
        }

        return false;
    }

    private uint DispatchGamepadGlobalHotkeys(
        uint mask,
        uint pressed,
        bool requireModifier,
        InputPromptSnapshot prompt,
        List<InputCommand> output)
    {
        uint consumed = 0u;

        if (_effective.IsGamepadJustPressed(GameAction.Undo, mask, pressed, out GamepadBinding undoMatched, requireModifier: requireModifier))
        {
            bool allowUndo = !Osk.IsOpen && (SceneFocus.Kind != SceneFocusKind.InputBox || prompt.CurrentInputBuffer.Length == 0);
            if (allowUndo)
            {
                EmitGlobalAction(GameAction.Undo, output);
            }

            uint btnBit = GamepadStateSnapshot.ButtonBit(undoMatched.Button);
            consumed |= btnBit;
            if (undoMatched.Modifier.HasValue)
            {
                _gamepadChordModifiersConsumed |= GamepadStateSnapshot.ButtonBit(undoMatched.Modifier.Value);
                _gamepadChordButtonsConsumed |= btnBit;
            }
        }

        for (int i = 0; i < GlobalNonUndoActions.Length; i++)
        {
            GameAction action = GlobalNonUndoActions[i];
            if (_effective.IsGamepadJustPressed(action, mask, pressed & ~consumed, out GamepadBinding matched, requireModifier: requireModifier))
            {
                EmitGlobalAction(action, output);
                uint btnBit = GamepadStateSnapshot.ButtonBit(matched.Button);
                consumed |= btnBit;
                if (matched.Modifier.HasValue)
                {
                    _gamepadChordModifiersConsumed |= GamepadStateSnapshot.ButtonBit(matched.Modifier.Value);
                    _gamepadChordButtonsConsumed |= btnBit;
                }
            }
        }

        return consumed;
    }

    private bool CheckToggleOskTrigger(uint mask, uint availablePressed, uint released, uint releasedConsumedModifiers)
    {
        IReadOnlyList<GamepadBinding> bindings = _effective.GetGamepadBindings(GameAction.ToggleOsk);
        for (int i = 0; i < bindings.Count; i++)
        {
            GamepadBinding b = bindings[i];
            if (b.HasModifier)
            {
                if (b.IsJustPressed(mask, availablePressed))
                {
                    _gamepadChordModifiersConsumed |= GamepadStateSnapshot.ButtonBit(b.Modifier!.Value);
                    _gamepadChordButtonsConsumed |= GamepadStateSnapshot.ButtonBit(b.Button);
                    return true;
                }

                continue;
            }

            uint bit = GamepadStateSnapshot.ButtonBit(b.Button);
            if (IsButtonUsedAsAnyChordModifier(b.Button))
            {
                if ((released & bit) != 0 && (releasedConsumedModifiers & bit) == 0)
                {
                    return true;
                }
            }
            else if ((availablePressed & bit) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsButtonUsedAsAnyChordModifier(GamepadButton button)
    {
        IReadOnlyList<GameAction> actions = GameActionMetadata.AllActions;
        for (int i = 0; i < actions.Count; i++)
        {
            IReadOnlyList<GamepadBinding> list = _effective.GetGamepadBindings(actions[i]);
            for (int j = 0; j < list.Count; j++)
            {
                if (list[j].Modifier == button)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool HasAnyActiveChordModifier(uint mask)
    {
        if (mask == 0u)
        {
            return false;
        }

        IReadOnlyList<GameAction> actions = GameActionMetadata.AllActions;
        for (int i = 0; i < actions.Count; i++)
        {
            IReadOnlyList<GamepadBinding> list = _effective.GetGamepadBindings(actions[i]);
            for (int j = 0; j < list.Count; j++)
            {
                if (list[j].Modifier is { } mod && (mask & GamepadStateSnapshot.ButtonBit(mod)) != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryDispatchKeyboardScroll(KeyChord chord, List<InputCommand> output)
    {
        if (_effective.MatchesKeyboard(GameAction.ScrollUp, chord))
        {
            output.Add(InputCommand.Scroll(_preferences.ScrollLinesPerStep));
            return true;
        }

        if (_effective.MatchesKeyboard(GameAction.ScrollDown, chord))
        {
            output.Add(InputCommand.Scroll(-_preferences.ScrollLinesPerStep));
            return true;
        }

        if (_effective.MatchesKeyboard(GameAction.ScrollToBottom, chord))
        {
            output.Add(InputCommand.ScrollToBottom());
            return true;
        }

        return false;
    }

    private bool TryGetKeyboardNavDirection(KeyChord chord, out NavigationDirection direction)
    {
        if (_effective.MatchesKeyboard(GameAction.NavigateUp, chord)) { direction = NavigationDirection.Up; return true; }
        if (_effective.MatchesKeyboard(GameAction.NavigateDown, chord)) { direction = NavigationDirection.Down; return true; }
        if (_effective.MatchesKeyboard(GameAction.NavigateLeft, chord)) { direction = NavigationDirection.Left; return true; }
        if (_effective.MatchesKeyboard(GameAction.NavigateRight, chord)) { direction = NavigationDirection.Right; return true; }
        direction = NavigationDirection.Down;
        return false;
    }

    private void MoveButtonFocusStrictly(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        NavigationDirection direction,
        List<InputCommand> output)
    {
        output.Add(InputCommand.MoveFocus(direction));
        if (targets.Count == 0)
        {
            return;
        }

        ConsoleFocusableTarget? current = SceneFocus.Target;
        ConsoleFocusableTarget? next = ConsoleButtonNavigator.MoveFocus(
            targets,
            current,
            direction,
            _preferences.FocusWrapAround);

        if (next is not null)
        {
            SetSceneFocus(SceneFocusState.FromButton(next), output);
            RememberCurrentFocus();
            EmitRevealScrollIfNeeded(next, output);
        }
        else if (current is not null)
        {
            ConsoleFocusableTarget liveCurrent = SceneFocusState.TryRestoreButtonFocus(targets, current) ?? current;
            EmitRevealScrollIfNeeded(liveCurrent, output);
        }
    }

    private void AdvanceVirtualCursor(
        float curvedX,
        float curvedY,
        double deltaMs,
        float viewportWidth,
        float viewportHeight,
        List<InputCommand> output)
    {
        if (PointerMode != PointerControlMode.VirtualCursor)
        {
            if (SceneFocus.Target is { IsVisible: true } prev)
            {
                VirtualCursorX = prev.ActivationPoint.X;
                VirtualCursorY = prev.ActivationPoint.Y;
            }
            else if (VirtualCursorX == 0f && VirtualCursorY == 0f && viewportWidth > 0f && viewportHeight > 0f)
            {
                VirtualCursorX = viewportWidth * 0.5f;
                VirtualCursorY = viewportHeight * 0.5f;
            }

            PointerMode = PointerControlMode.VirtualCursor;
            output.Add(InputCommand.ToggleFocusCursorMode(PointerMode));
        }

        float dtSec = (float)((double.IsFinite(deltaMs) && deltaMs > 0.0 ? deltaMs : ReferenceFrameMs) / 1000.0);
        float maxW = MathF.Max(0f, viewportWidth - 1f);
        float maxH = MathF.Max(0f, viewportHeight - 1f);
        float nextX = Math.Clamp(VirtualCursorX + (curvedX * _preferences.VirtualCursorSpeed * dtSec), 0f, maxW);
        float nextY = Math.Clamp(VirtualCursorY + (curvedY * _preferences.VirtualCursorSpeed * dtSec), 0f, maxH);

        if (MathF.Abs(nextX - VirtualCursorX) >= 0.05f || MathF.Abs(nextY - VirtualCursorY) >= 0.05f)
        {
            VirtualCursorX = nextX;
            VirtualCursorY = nextY;
            output.Add(InputCommand.MoveVirtualCursor(VirtualCursorX, VirtualCursorY));
            output.Add(InputCommand.HoverLogicalPoint(VirtualCursorX, VirtualCursorY, inside: true));
        }
    }

    private void ToggleFocusAndVirtualCursor(IReadOnlyList<ConsoleFocusableTarget> targets, List<InputCommand> output)
    {
        if (PointerMode == PointerControlMode.VirtualCursor)
        {
            PointerMode = PointerControlMode.Focus;
            output.Add(InputCommand.ToggleFocusCursorMode(PointerMode));
            ConsoleFocusableTarget? nearest = SceneFocusState.FindNearestToPoint(targets, VirtualCursorX, VirtualCursorY);
            if (nearest is not null)
            {
                SetSceneFocus(SceneFocusState.FromButton(nearest), output);
                RememberCurrentFocus();
                EmitRevealScrollIfNeeded(nearest, output);
            }
        }
        else
        {
            if (SceneFocus.Target is { IsVisible: true } current)
            {
                VirtualCursorX = current.ActivationPoint.X;
                VirtualCursorY = current.ActivationPoint.Y;
            }

            PointerMode = PointerControlMode.VirtualCursor;
            output.Add(InputCommand.ToggleFocusCursorMode(PointerMode));
            output.Add(InputCommand.MoveVirtualCursor(VirtualCursorX, VirtualCursorY));
        }
    }

    private void OpenOskForPrompt(InputPromptSnapshot prompt, List<InputCommand> output)
    {
        OskTab tab = prompt.IsNumericInputPrompt ? OskTab.Numpad : _lastTextOskTab;
        Osk.Open(tab);
        output.Add(InputCommand.OpenOsk(Osk.ActiveTab));
    }

    private void CloseOskPreservingBuffer(InputPromptSnapshot prompt, List<InputCommand> output, bool focusInputBox)
    {
        Osk.Close(clearComposition: true);
        output.Add(InputCommand.CloseOsk());

        if (focusInputBox && !prompt.IsButtonOnly && prompt.IsValueInputPrompt)
        {
            SetSceneFocus(SceneFocusState.InputBox, output);
            RememberCurrentFocus();
            output.Add(InputCommand.FocusTextInput());
        }
    }

    private void SetSceneFocus(SceneFocusState next, List<InputCommand>? output)
    {
        ConsoleFocusableTarget? prevTarget = SceneFocus.Target;
        ConsoleFocusableTarget? nextTarget = next.Target;

        bool sameKind = SceneFocus.Kind == next.Kind;
        bool bothNull = prevTarget is null && nextTarget is null;
        bool sameSnapshot = prevTarget is not null &&
                            nextTarget is not null &&
                            prevTarget.Matches(nextTarget) &&
                            AreTargetSnapshotsEqual(prevTarget, nextTarget);

        if (sameKind && (bothNull || sameSnapshot))
        {
            if (!ReferenceEquals(prevTarget, nextTarget))
            {
                SceneFocus = next;
            }

            return;
        }

        SceneFocus = next;
        output?.Add(InputCommand.FocusChanged(next));
    }

    private void ResetRightStickScroll()
    {
        _rightStickScrollAccum = 0f;
        _rightStickLastSign = 0;
    }

    private static bool AreTargetSnapshotsEqual(ConsoleFocusableTarget a, ConsoleFocusableTarget b) =>
        a.Bounds == b.Bounds &&
        a.ActivationPoint == b.ActivationPoint &&
        a.IsVisible == b.IsVisible &&
        a.PreferredScrollOffsetLines == b.PreferredScrollOffsetLines &&
        a.UnclippedBounds == b.UnclippedBounds &&
        string.Equals(a.TooltipText, b.TooltipText, StringComparison.Ordinal);

    private static void EmitRevealScrollIfNeeded(ConsoleFocusableTarget target, List<InputCommand> output)
    {
        if (target.PreferredScrollOffsetLines is int revealOffset)
        {
            output.Add(InputCommand.SetScrollOffset(revealOffset));
        }
    }

    private static void EmitActivateFocusedButton(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        ConsoleFocusableTarget fallbackTarget,
        List<InputCommand> output)
    {
        ConsoleFocusableTarget liveTarget = SceneFocusState.TryRestoreButtonFocus(targets, fallbackTarget) ?? fallbackTarget;
        if (!liveTarget.IsVisible && liveTarget.PreferredScrollOffsetLines is int revealOffset)
        {
            output.Add(InputCommand.SetScrollOffset(revealOffset));
        }

        output.Add(InputCommand.ActivateFocusedButton(liveTarget));
    }

    private void RememberPromptFocus(InputRequest req)
    {
        _lastValuePromptKind = req.Kind;
        _lastValuePromptHadTimeout = req.TimeoutMilliseconds.HasValue;
        RememberCurrentFocus();
    }

    private void RememberCurrentFocus()
    {
        _lastValueFocusKind = SceneFocus.Kind;
        _lastValueFocusedTarget = SceneFocus.Target;
    }

    private void UpdateCombinedSkip(List<InputCommand> output)
    {
        bool combined = _keyboardCancelSkipHeld ||
                        _keyboardFastForwardSkipHeld ||
                        _gamepadCancelSkipHeld ||
                        _gamepadFastForwardSkipHeld ||
                        _mouseRightSkipHeld;

        if (combined != IsMessageSkipActive)
        {
            IsMessageSkipActive = combined;
            output.Add(InputCommand.SetMessageSkip(combined));
        }
    }

    private void ClampCursorToViewport(float viewportWidth, float viewportHeight)
    {
        if (viewportWidth > 0f)
        {
            VirtualCursorX = Math.Clamp(VirtualCursorX, 0f, MathF.Max(0f, viewportWidth - 1f));
        }

        if (viewportHeight > 0f)
        {
            VirtualCursorY = Math.Clamp(VirtualCursorY, 0f, MathF.Max(0f, viewportHeight - 1f));
        }
    }

    private static void EmitGlobalAction(GameAction action, List<InputCommand> output)
    {
        switch (action)
        {
            case GameAction.Undo: output.Add(InputCommand.Undo()); break;
            case GameAction.SaveState: output.Add(InputCommand.SaveState()); break;
            case GameAction.LoadState: output.Add(InputCommand.LoadState()); break;
            case GameAction.SaveSlotPrev: output.Add(InputCommand.SaveSlotPrev()); break;
            case GameAction.SaveSlotNext: output.Add(InputCommand.SaveSlotNext()); break;
            case GameAction.ToggleFullscreen: output.Add(InputCommand.ToggleFullscreen()); break;
        }
    }

    private static bool TryExtractNumericJumpChar(KeyChord chord, string? typedChar, out char ch)
    {
        ch = '\0';
        if (chord.HasNonShiftModifier)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(typedChar) && typedChar.Length == 1)
        {
            char c = typedChar[0];
            if (char.IsAsciiDigit(c) || c == '-')
            {
                ch = c;
                return true;
            }
        }

        if (chord.Modifiers != KeyModifiers.None)
        {
            return false;
        }

        string code = chord.Code;
        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && char.IsAsciiDigit(code[5]))
        {
            ch = code[5];
            return true;
        }

        if (code.Length == 7 && code.StartsWith("Numpad", StringComparison.Ordinal) && char.IsAsciiDigit(code[6]))
        {
            ch = code[6];
            return true;
        }

        if (code is "Minus" or "NumpadSubtract")
        {
            ch = '-';
            return true;
        }

        return false;
    }

    private static ConsoleFocusableTarget? FindSmallestContainingTarget(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        float x,
        float y)
    {
        ConsoleFocusableTarget? best = null;
        float bestArea = float.PositiveInfinity;
        for (int i = 0; i < targets.Count; i++)
        {
            ConsoleFocusableTarget t = targets[i];
            if (!t.IsVisible || !t.Bounds.Contains(x, y))
            {
                continue;
            }

            float area = t.Bounds.Width * t.Bounds.Height;
            if (area < bestArea)
            {
                bestArea = area;
                best = t;
            }
        }

        return best;
    }
}
