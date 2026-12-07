namespace Hypera.Input.Models;

/// <summary>
/// Resolved read-only keyboard and gamepad bindings produced by applying user overrides
/// over a specific <see cref="HostPlatformPreset"/>, <see cref="KeyboardInputMode"/>, and <see cref="GamepadLayoutPreset"/>.
/// </summary>
public sealed class EffectiveInputBindings
{
    private readonly IReadOnlyList<KeyChord>[] _keyboardByAction;
    private readonly IReadOnlyList<GamepadBinding>[] _gamepadByAction;

    internal EffectiveInputBindings(
        HostPlatformPreset platform,
        KeyboardInputMode keyboardMode,
        GamepadLayoutPreset gamepadLayout,
        IReadOnlyList<KeyChord>[] keyboardByAction,
        IReadOnlyList<GamepadBinding>[] gamepadByAction)
    {
        Platform = platform;
        KeyboardMode = keyboardMode;
        GamepadLayout = gamepadLayout;
        _keyboardByAction = keyboardByAction;
        _gamepadByAction = gamepadByAction;

        var kbMap = new Dictionary<GameAction, IReadOnlyList<KeyChord>>(GameActionMetadata.AllActions.Count);
        var gpMap = new Dictionary<GameAction, IReadOnlyList<GamepadBinding>>(GameActionMetadata.AllActions.Count);
        foreach (GameAction action in GameActionMetadata.AllActions)
        {
            int idx = (int)action;
            kbMap[action] = keyboardByAction[idx];
            gpMap[action] = gamepadByAction[idx];
        }

        Keyboard = kbMap;
        Gamepad = gpMap;
    }

    public HostPlatformPreset Platform { get; }

    public KeyboardInputMode KeyboardMode { get; }

    public GamepadLayoutPreset GamepadLayout { get; }

    public IReadOnlyDictionary<GameAction, IReadOnlyList<KeyChord>> Keyboard { get; }

    public IReadOnlyDictionary<GameAction, IReadOnlyList<GamepadBinding>> Gamepad { get; }

    public IReadOnlyList<KeyChord> GetKeyboardBindings(GameAction action) => _keyboardByAction[(int)action];

    public IReadOnlyList<GamepadBinding> GetGamepadBindings(GameAction action) => _gamepadByAction[(int)action];

    public bool MatchesKeyboard(GameAction action, KeyChord chord)
    {
        IReadOnlyList<KeyChord> list = _keyboardByAction[(int)action];
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] == chord)
            {
                return true;
            }
        }

        return false;
    }

    public bool MatchesKeyboardCode(GameAction action, string code)
    {
        IReadOnlyList<KeyChord> list = _keyboardByAction[(int)action];
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Code, code, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsGamepadHeld(GameAction action, uint buttonsMask, bool allowModifierChords = true, bool allowBareButtons = true)
    {
        IReadOnlyList<GamepadBinding> list = _gamepadByAction[(int)action];
        for (int i = 0; i < list.Count; i++)
        {
            GamepadBinding b = list[i];
            if (b.HasModifier && !allowModifierChords) continue;
            if (!b.HasModifier && !allowBareButtons) continue;
            if (b.IsHeld(buttonsMask))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsGamepadJustPressed(
        GameAction action,
        uint buttonsMask,
        uint pressedMask,
        out GamepadBinding matchedBinding,
        bool requireModifier = false,
        bool allowModifier = true)
    {
        IReadOnlyList<GamepadBinding> list = _gamepadByAction[(int)action];
        for (int i = 0; i < list.Count; i++)
        {
            GamepadBinding b = list[i];
            if (requireModifier && !b.HasModifier) continue;
            if (!allowModifier && b.HasModifier) continue;
            if (b.IsJustPressed(buttonsMask, pressedMask))
            {
                matchedBinding = b;
                return true;
            }
        }

        matchedBinding = default;
        return false;
    }

    /// <summary>
    /// Formats the first keyboard binding for UI menu shortcut hints (e.g. <c>"F2"</c>, <c>"Ctrl+Z"</c>),
    /// or <see langword="null"/> if unbound.
    /// </summary>
    public string? GetPrimaryKeyboardDisplayLabel(GameAction action)
    {
        IReadOnlyList<KeyChord> list = _keyboardByAction[(int)action];
        return list.Count > 0 ? list[0].ToDisplayLabel() : null;
    }
}

/// <summary>
/// Persisted user input preferences storing diff-based keyboard and gamepad binding overrides
/// relative to the active host platform preset.
/// </summary>
public sealed class InputPreferences
{
    public const int CurrentSchemaVersion = 1;
    public const float DefaultAnalogDeadzone = 0.22f;
    public const float MinAnalogDeadzone = 0.05f;
    public const float MaxAnalogDeadzone = 0.85f;
    public const float DefaultVirtualCursorSpeed = 650f;
    public const float MinVirtualCursorSpeed = 100f;
    public const float MaxVirtualCursorSpeed = 2400f;
    public const int DefaultScrollLinesPerStep = 3;
    public const int DefaultMouseWheelScrollLines = 3;
    public const int MinMouseWheelScrollLines = 1;
    public const int MaxMouseWheelScrollLines = 20;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public KeyboardInputMode KeyboardMode { get; set; } = KeyboardInputMode.Legacy;

    public ModernStringInputPolicy StringInputPolicy { get; set; } = ModernStringInputPolicy.InputBoxFirst;

    public bool GamepadEnabled { get; set; } = true;

    public GamepadLayoutPreset GamepadLayout { get; set; } = GamepadLayoutPreset.Xbox;

    public PointerControlMode PointerMode { get; set; } = PointerControlMode.Focus;

    public PointerCursorMode PointerCursor { get; set; } = PointerCursorMode.Auto;

    public float AnalogDeadzone { get; set; } = DefaultAnalogDeadzone;

    /// <summary>
    /// Left-stick virtual mouse maximum speed in logical pixels per second.
    /// </summary>
    public float VirtualCursorSpeed { get; set; } = DefaultVirtualCursorSpeed;

    public int ScrollLinesPerStep { get; set; } = DefaultScrollLinesPerStep;

    /// <summary>
    /// Console lines scrolled per mouse wheel notch (<c>1..20</c>, default <c>3</c>).
    /// </summary>
    public int MouseWheelScrollLines { get; set; } = DefaultMouseWheelScrollLines;

    public bool FocusWrapAround { get; set; } = true;

    public bool ShowFocusOutline { get; set; } = true;

    public BButtonBehavior BButton { get; set; } = BButtonBehavior.RightClick;

    public bool UseVirtualKeyboardWhenUsingMouse { get; set; }

    /// <summary>
    /// Diff-based keyboard overrides. Absent key or <see langword="null"/> value inherits platform default;
    /// an explicit empty list unbinds the action.
    /// </summary>
    public Dictionary<GameAction, List<KeyChord>>? KeyboardOverrides { get; set; }

    /// <summary>
    /// Diff-based gamepad overrides. Absent key or <see langword="null"/> value inherits layout preset default;
    /// an explicit empty list unbinds the action.
    /// </summary>
    public Dictionary<GameAction, List<GamepadBinding>>? GamepadOverrides { get; set; }

    public EffectiveInputBindings ResolveEffectiveBindings(HostPlatformPreset platform)
    {
        int count = GameActionMetadata.AllActions.Count;
        var kb = new IReadOnlyList<KeyChord>[count];
        var gp = new IReadOnlyList<GamepadBinding>[count];

        for (int i = 0; i < count; i++)
        {
            GameAction action = GameActionMetadata.AllActions[i];

            if (KeyboardOverrides is not null &&
                KeyboardOverrides.TryGetValue(action, out List<KeyChord>? kbOverride) &&
                kbOverride is not null)
            {
                kb[i] = DeduplicateKeyChords(kbOverride);
            }
            else
            {
                kb[i] = GetDefaultKeyboardBindings(action, platform, KeyboardMode);
            }

            if (GamepadOverrides is not null &&
                GamepadOverrides.TryGetValue(action, out List<GamepadBinding>? gpOverride) &&
                gpOverride is not null)
            {
                gp[i] = DeduplicateGamepadBindings(gpOverride);
            }
            else
            {
                gp[i] = GetDefaultGamepadBindings(action, GamepadLayout);
            }
        }

        return new EffectiveInputBindings(platform, KeyboardMode, GamepadLayout, kb, gp);
    }

    public static IReadOnlyList<KeyChord> GetDefaultKeyboardBindings(
        GameAction action,
        HostPlatformPreset platform,
        KeyboardInputMode mode)
    {
        bool isModern = mode == KeyboardInputMode.Modern;
        bool isWeb = platform == HostPlatformPreset.Web;
        bool isCli = platform == HostPlatformPreset.Cli;

        return action switch
        {
            GameAction.NavigateUp => isModern ? DefaultArrowUp : [],
            GameAction.NavigateDown => isModern ? DefaultArrowDown : [],
            GameAction.NavigateLeft => isModern ? DefaultArrowLeft : [],
            GameAction.NavigateRight => isModern ? DefaultArrowRight : [],
            GameAction.Confirm => isModern ? DefaultModernConfirm : DefaultEnterOnly,
            GameAction.CancelOrSkip => isModern ? DefaultModernCancel : [],
            GameAction.FastForwardSkip => [],
            GameAction.ToggleFocusCursorMode => [],
            GameAction.SubmitInput => DefaultEnterOnly,
            GameAction.ToggleOsk => [],

            GameAction.ScrollUp => isCli ? [] : DefaultPageUp,
            GameAction.ScrollDown => isCli ? [] : DefaultPageDown,
            GameAction.ScrollToBottom => isCli ? [] : DefaultCtrlEnd,

            GameAction.Undo => isCli ? DefaultCliUndo : DefaultDesktopUndo,
            GameAction.SaveState => isCli ? [] : (isWeb ? DefaultWebSaveState : DefaultDesktopSaveState),
            GameAction.LoadState => isCli ? [] : (isWeb ? DefaultWebLoadState : DefaultDesktopLoadState),
            GameAction.SaveSlotPrev => isCli ? [] : (isWeb ? DefaultWebSaveSlotPrev : DefaultDesktopSaveSlotPrev),
            GameAction.SaveSlotNext => isCli ? [] : (isWeb ? DefaultWebSaveSlotNext : DefaultDesktopSaveSlotNext),

            GameAction.ToggleFullscreen => isCli ? [] : DefaultFullscreen,
            _ => [],
        };
    }

    public static IReadOnlyList<GamepadBinding> GetDefaultGamepadBindings(
        GameAction action,
        GamepadLayoutPreset layout = GamepadLayoutPreset.Xbox)
    {
        bool nintendo = layout == GamepadLayoutPreset.Nintendo;

        return action switch
        {
            GameAction.NavigateUp => DefaultGpDpadUp,
            GameAction.NavigateDown => DefaultGpDpadDown,
            GameAction.NavigateLeft => DefaultGpDpadLeft,
            GameAction.NavigateRight => DefaultGpDpadRight,
            GameAction.Confirm => nintendo ? DefaultGpEast : DefaultGpSouth,
            GameAction.CancelOrSkip => nintendo ? DefaultGpSouth : DefaultGpEast,
            GameAction.FastForwardSkip => DefaultGpFastForward,
            GameAction.ToggleFocusCursorMode => DefaultGpNorth,
            GameAction.SubmitInput => DefaultGpStart,
            GameAction.ToggleOsk => DefaultGpSelect,

            GameAction.ScrollUp => DefaultGpL1,
            GameAction.ScrollDown => DefaultGpL2,
            GameAction.ScrollToBottom => DefaultGpR3,

            GameAction.Undo => DefaultGpWest,
            GameAction.SaveState => [],
            GameAction.LoadState => [],
            GameAction.SaveSlotPrev => [],
            GameAction.SaveSlotNext => [],
            GameAction.ToggleFullscreen => [],
            _ => [],
        };
    }

    /// <summary>
    /// Sets or clears a keyboard override. Passing <see langword="null"/> resets the action to inherit preset defaults;
    /// passing an empty list explicitly unbinds the action. When <paramref name="pruneAgainstPlatform"/> is provided,
    /// overrides identical to that platform's default are pruned to keep diff storage minimal.
    /// </summary>
    public void SetKeyboardOverride(
        GameAction action,
        IReadOnlyList<KeyChord>? chords,
        HostPlatformPreset? pruneAgainstPlatform = null)
    {
        if (chords is null)
        {
            if (KeyboardOverrides is not null)
            {
                KeyboardOverrides.Remove(action);
                if (KeyboardOverrides.Count == 0)
                {
                    KeyboardOverrides = null;
                }
            }

            return;
        }

        KeyChord[] cleaned = DeduplicateKeyChords(chords);
        if (pruneAgainstPlatform.HasValue &&
            SequenceEquals(cleaned, GetDefaultKeyboardBindings(action, pruneAgainstPlatform.Value, KeyboardMode)))
        {
            SetKeyboardOverride(action, null);
            return;
        }

        KeyboardOverrides ??= [];
        KeyboardOverrides[action] = [.. cleaned];
    }

    /// <summary>
    /// Sets or clears a gamepad override. Passing <see langword="null"/> inherits layout preset default;
    /// passing an empty list explicitly unbinds the action.
    /// </summary>
    public void SetGamepadOverride(
        GameAction action,
        IReadOnlyList<GamepadBinding>? bindings,
        bool pruneIfMatchesDefault = true)
    {
        if (bindings is null)
        {
            if (GamepadOverrides is not null)
            {
                GamepadOverrides.Remove(action);
                if (GamepadOverrides.Count == 0)
                {
                    GamepadOverrides = null;
                }
            }

            return;
        }

        GamepadBinding[] cleaned = DeduplicateGamepadBindings(bindings);
        if (pruneIfMatchesDefault &&
            SequenceEquals(cleaned, GetDefaultGamepadBindings(action, GamepadLayout)))
        {
            SetGamepadOverride(action, null);
            return;
        }

        GamepadOverrides ??= [];
        GamepadOverrides[action] = [.. cleaned];
    }

    /// <summary>
    /// Switches between <see cref="GamepadLayoutPreset.Xbox"/> and <see cref="GamepadLayoutPreset.Nintendo"/> presets,
    /// optionally clearing custom <see cref="GameAction.Confirm"/> and <see cref="GameAction.CancelOrSkip"/> overrides
    /// so the preset takes immediate effect.
    /// </summary>
    public void ApplyGamepadLayoutPreset(GamepadLayoutPreset layout, bool clearFaceButtonOverrides = true)
    {
        GamepadLayout = Enum.IsDefined(layout) ? layout : GamepadLayoutPreset.Xbox;
        if (clearFaceButtonOverrides)
        {
            SetGamepadOverride(GameAction.Confirm, null);
            SetGamepadOverride(GameAction.CancelOrSkip, null);
        }
    }

    /// <summary>
    /// Applies or clears the optional <c>Select + R1/L1/DpadLeft/DpadRight</c> gamepad save-state chord preset.
    /// </summary>
    public void ApplyGamepadSaveStateChordPreset(bool enabled = true)
    {
        if (!enabled)
        {
            SetGamepadOverride(GameAction.SaveState, null);
            SetGamepadOverride(GameAction.LoadState, null);
            SetGamepadOverride(GameAction.SaveSlotPrev, null);
            SetGamepadOverride(GameAction.SaveSlotNext, null);
            return;
        }

        SetGamepadOverride(GameAction.SaveState, [new GamepadBinding(GamepadButton.R1, GamepadButton.Select)], pruneIfMatchesDefault: false);
        SetGamepadOverride(GameAction.LoadState, [new GamepadBinding(GamepadButton.L1, GamepadButton.Select)], pruneIfMatchesDefault: false);
        SetGamepadOverride(GameAction.SaveSlotPrev, [new GamepadBinding(GamepadButton.DpadLeft, GamepadButton.Select)], pruneIfMatchesDefault: false);
        SetGamepadOverride(GameAction.SaveSlotNext, [new GamepadBinding(GamepadButton.DpadRight, GamepadButton.Select)], pruneIfMatchesDefault: false);
    }

    public void ClearAllOverrides()
    {
        KeyboardOverrides = null;
        GamepadOverrides = null;
    }

    public void ResetToDefaults()
    {
        SchemaVersion = CurrentSchemaVersion;
        KeyboardMode = KeyboardInputMode.Legacy;
        StringInputPolicy = ModernStringInputPolicy.InputBoxFirst;
        GamepadEnabled = true;
        GamepadLayout = GamepadLayoutPreset.Xbox;
        PointerMode = PointerControlMode.Focus;
        PointerCursor = PointerCursorMode.Auto;
        AnalogDeadzone = DefaultAnalogDeadzone;
        VirtualCursorSpeed = DefaultVirtualCursorSpeed;
        ScrollLinesPerStep = DefaultScrollLinesPerStep;
        MouseWheelScrollLines = DefaultMouseWheelScrollLines;
        FocusWrapAround = true;
        ShowFocusOutline = true;
        BButton = BButtonBehavior.RightClick;
        UseVirtualKeyboardWhenUsingMouse = false;
        KeyboardOverrides = null;
        GamepadOverrides = null;
    }

    /// <summary>
    /// Clamps scalar fields and removes empty/invalid override entries in place.
    /// </summary>
    public InputPreferences Normalize()
    {
        if (SchemaVersion <= 0 || SchemaVersion > CurrentSchemaVersion)
        {
            SchemaVersion = CurrentSchemaVersion;
        }

        if (!Enum.IsDefined(KeyboardMode)) KeyboardMode = KeyboardInputMode.Legacy;
        if (!Enum.IsDefined(StringInputPolicy)) StringInputPolicy = ModernStringInputPolicy.InputBoxFirst;
        if (!Enum.IsDefined(GamepadLayout)) GamepadLayout = GamepadLayoutPreset.Xbox;
        if (!Enum.IsDefined(PointerMode) || PointerMode == PointerControlMode.None) PointerMode = PointerControlMode.Focus;
        if (!Enum.IsDefined(PointerCursor)) PointerCursor = PointerCursorMode.Auto;
        if (!Enum.IsDefined(BButton)) BButton = BButtonBehavior.RightClick;

        AnalogDeadzone = float.IsFinite(AnalogDeadzone)
            ? Math.Clamp(AnalogDeadzone, MinAnalogDeadzone, MaxAnalogDeadzone)
            : DefaultAnalogDeadzone;

        VirtualCursorSpeed = float.IsFinite(VirtualCursorSpeed)
            ? Math.Clamp(VirtualCursorSpeed, MinVirtualCursorSpeed, MaxVirtualCursorSpeed)
            : DefaultVirtualCursorSpeed;

        ScrollLinesPerStep = Math.Clamp(ScrollLinesPerStep, 1, 20);
        MouseWheelScrollLines = Math.Clamp(MouseWheelScrollLines, MinMouseWheelScrollLines, MaxMouseWheelScrollLines);

        if (KeyboardOverrides is not null)
        {
            var cleaned = new Dictionary<GameAction, List<KeyChord>>(KeyboardOverrides.Count);
            foreach ((GameAction action, List<KeyChord>? chords) in KeyboardOverrides)
            {
                if (!Enum.IsDefined(action) || chords is null)
                {
                    continue;
                }

                cleaned[action] = [.. DeduplicateKeyChords(chords)];
            }

            KeyboardOverrides = cleaned.Count > 0 ? cleaned : null;
        }

        if (GamepadOverrides is not null)
        {
            var cleaned = new Dictionary<GameAction, List<GamepadBinding>>(GamepadOverrides.Count);
            foreach ((GameAction action, List<GamepadBinding>? bindings) in GamepadOverrides)
            {
                if (!Enum.IsDefined(action) || bindings is null)
                {
                    continue;
                }

                cleaned[action] = [.. DeduplicateGamepadBindings(bindings)];
            }

            GamepadOverrides = cleaned.Count > 0 ? cleaned : null;
        }

        return this;
    }

    public InputPreferences Clone()
    {
        var copy = new InputPreferences
        {
            SchemaVersion = SchemaVersion,
            KeyboardMode = KeyboardMode,
            StringInputPolicy = StringInputPolicy,
            GamepadEnabled = GamepadEnabled,
            GamepadLayout = GamepadLayout,
            PointerMode = PointerMode,
            PointerCursor = PointerCursor,
            AnalogDeadzone = AnalogDeadzone,
            VirtualCursorSpeed = VirtualCursorSpeed,
            ScrollLinesPerStep = ScrollLinesPerStep,
            MouseWheelScrollLines = MouseWheelScrollLines,
            FocusWrapAround = FocusWrapAround,
            ShowFocusOutline = ShowFocusOutline,
            BButton = BButton,
            UseVirtualKeyboardWhenUsingMouse = UseVirtualKeyboardWhenUsingMouse,
        };

        if (KeyboardOverrides is not null)
        {
            copy.KeyboardOverrides = new Dictionary<GameAction, List<KeyChord>>(KeyboardOverrides.Count);
            foreach ((GameAction action, List<KeyChord>? chords) in KeyboardOverrides)
            {
                if (chords is not null)
                {
                    copy.KeyboardOverrides[action] = [.. chords];
                }
            }
        }

        if (GamepadOverrides is not null)
        {
            copy.GamepadOverrides = new Dictionary<GameAction, List<GamepadBinding>>(GamepadOverrides.Count);
            foreach ((GameAction action, List<GamepadBinding>? bindings) in GamepadOverrides)
            {
                if (bindings is not null)
                {
                    copy.GamepadOverrides[action] = [.. bindings];
                }
            }
        }

        return copy;
    }

    private static KeyChord[] DeduplicateKeyChords(IReadOnlyList<KeyChord> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        var result = new List<KeyChord>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            KeyChord c = source[i];
            if (c.IsEmpty || result.Contains(c))
            {
                continue;
            }

            result.Add(c);
        }

        return result.Count == 0 ? [] : [.. result];
    }

    private static GamepadBinding[] DeduplicateGamepadBindings(IReadOnlyList<GamepadBinding> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        var result = new List<GamepadBinding>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            GamepadBinding b = source[i];
            if (!Enum.IsDefined(b.Button) || (b.Modifier.HasValue && !Enum.IsDefined(b.Modifier.Value)))
            {
                continue;
            }

            var normalized = new GamepadBinding(b.Button, b.Modifier);
            if (!result.Contains(normalized))
            {
                result.Add(normalized);
            }
        }

        return result.Count == 0 ? [] : [.. result];
    }

    private static bool SequenceEquals<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) where T : IEquatable<T>
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (!a[i].Equals(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    // Shared immutable default binding arrays
    private static readonly KeyChord[] DefaultArrowUp = [new("ArrowUp")];
    private static readonly KeyChord[] DefaultArrowDown = [new("ArrowDown")];
    private static readonly KeyChord[] DefaultArrowLeft = [new("ArrowLeft")];
    private static readonly KeyChord[] DefaultArrowRight = [new("ArrowRight")];
    private static readonly KeyChord[] DefaultEnterOnly = [new("Enter")];
    private static readonly KeyChord[] DefaultModernConfirm = [new("KeyZ"), new("Space"), new("Enter")];
    private static readonly KeyChord[] DefaultModernCancel = [new("KeyX"), new("Escape")];
    private static readonly KeyChord[] DefaultPageUp = [new("PageUp")];
    private static readonly KeyChord[] DefaultPageDown = [new("PageDown")];
    private static readonly KeyChord[] DefaultCtrlEnd = [new("End", KeyModifiers.Ctrl)];
    private static readonly KeyChord[] DefaultDesktopUndo = [new("KeyZ", KeyModifiers.Ctrl), new("ArrowLeft", KeyModifiers.Alt)];
    private static readonly KeyChord[] DefaultCliUndo = [new("ArrowLeft", KeyModifiers.Alt)];
    private static readonly KeyChord[] DefaultDesktopSaveState = [new("F2")];
    private static readonly KeyChord[] DefaultDesktopLoadState = [new("F4")];
    private static readonly KeyChord[] DefaultDesktopSaveSlotPrev = [new("F6")];
    private static readonly KeyChord[] DefaultDesktopSaveSlotNext = [new("F7")];
    private static readonly KeyChord[] DefaultWebSaveState = [new("KeyS", KeyModifiers.Alt | KeyModifiers.Shift)];
    private static readonly KeyChord[] DefaultWebLoadState = [new("KeyL", KeyModifiers.Alt | KeyModifiers.Shift)];
    private static readonly KeyChord[] DefaultWebSaveSlotPrev = [new("BracketLeft", KeyModifiers.Alt | KeyModifiers.Shift)];
    private static readonly KeyChord[] DefaultWebSaveSlotNext = [new("BracketRight", KeyModifiers.Alt | KeyModifiers.Shift)];
    private static readonly KeyChord[] DefaultFullscreen = [new("F11")];

    private static readonly GamepadBinding[] DefaultGpDpadUp = [new(GamepadButton.DpadUp)];
    private static readonly GamepadBinding[] DefaultGpDpadDown = [new(GamepadButton.DpadDown)];
    private static readonly GamepadBinding[] DefaultGpDpadLeft = [new(GamepadButton.DpadLeft)];
    private static readonly GamepadBinding[] DefaultGpDpadRight = [new(GamepadButton.DpadRight)];
    private static readonly GamepadBinding[] DefaultGpSouth = [new(GamepadButton.South)];
    private static readonly GamepadBinding[] DefaultGpEast = [new(GamepadButton.East)];
    private static readonly GamepadBinding[] DefaultGpWest = [new(GamepadButton.West)];
    private static readonly GamepadBinding[] DefaultGpNorth = [new(GamepadButton.North)];
    private static readonly GamepadBinding[] DefaultGpFastForward = [new(GamepadButton.R1), new(GamepadButton.R2)];
    private static readonly GamepadBinding[] DefaultGpStart = [new(GamepadButton.Start)];
    private static readonly GamepadBinding[] DefaultGpSelect = [new(GamepadButton.Select)];
    private static readonly GamepadBinding[] DefaultGpL1 = [new(GamepadButton.L1)];
    private static readonly GamepadBinding[] DefaultGpL2 = [new(GamepadButton.L2)];
    private static readonly GamepadBinding[] DefaultGpR3 = [new(GamepadButton.R3)];
}
