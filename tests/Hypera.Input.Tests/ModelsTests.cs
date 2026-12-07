using System.Text.Json;
using Hypera.Input.Models;
using Xunit;

namespace Hypera.Input.Tests;

public sealed class ModelsTests
{
    [Fact]
    public void GameActionMetadata_ContainsAll19ActionsWithCorrectScopes()
    {
        Assert.Equal(19, GameActionMetadata.AllActions.Count);
        Assert.Equal(19, Enum.GetValues<GameAction>().Length);

        Assert.Equal(ActionScope.GameplayNav, GameAction.NavigateUp.GetScope());
        Assert.Equal(ActionScope.GameplayNav, GameAction.ToggleOsk.GetScope());
        Assert.Equal(ActionScope.Scroll, GameAction.ScrollUp.GetScope());
        Assert.Equal(ActionScope.Scroll, GameAction.ScrollToBottom.GetScope());
        Assert.Equal(ActionScope.StateAndHistory, GameAction.Undo.GetScope());
        Assert.Equal(ActionScope.StateAndHistory, GameAction.SaveState.GetScope());
        Assert.Equal(ActionScope.StateAndHistory, GameAction.SaveSlotNext.GetScope());
        Assert.Equal(ActionScope.HostChrome, GameAction.ToggleFullscreen.GetScope());

        Assert.True(GameAction.SaveState.IsGlobalPreemptive());
        Assert.True(GameAction.Undo.IsGlobalPreemptive());
        Assert.True(GameAction.ToggleFullscreen.IsGlobalPreemptive());
        Assert.False(GameAction.Confirm.IsGlobalPreemptive());
        Assert.False(GameAction.ScrollUp.IsGlobalPreemptive());

        Assert.True(GameAction.NavigateLeft.IsNavigation());
        Assert.False(GameAction.Confirm.IsNavigation());
    }

    [Theory]
    [InlineData("KeyZ", "KeyZ", KeyModifiers.None, "Z")]
    [InlineData("Ctrl+KeyZ", "KeyZ", KeyModifiers.Ctrl, "Ctrl+Z")]
    [InlineData("Control+z", "KeyZ", KeyModifiers.Ctrl, "Ctrl+Z")]
    [InlineData("Shift+Alt+BracketLeft", "BracketLeft", KeyModifiers.Alt | KeyModifiers.Shift, "Alt+Shift+[")]
    [InlineData("Alt+Shift+[", "BracketLeft", KeyModifiers.Alt | KeyModifiers.Shift, "Alt+Shift+[")]
    [InlineData("Alt+Left", "ArrowLeft", KeyModifiers.Alt, "Alt+←")]
    [InlineData("esc", "Escape", KeyModifiers.None, "Esc")]
    [InlineData("f2", "F2", KeyModifiers.None, "F2")]
    [InlineData("Cmd+KeyS", "KeyS", KeyModifiers.Meta, "Meta+S")]
    public void KeyChord_ParseFormatDisplayLabel_RoundTrips(
        string raw,
        string expectedCode,
        KeyModifiers expectedMods,
        string expectedDisplay)
    {
        KeyChord parsed = KeyChord.Parse(raw);
        Assert.Equal(expectedCode, parsed.Code);
        Assert.Equal(expectedMods, parsed.Modifiers);
        Assert.Equal(expectedDisplay, parsed.ToDisplayLabel());

        KeyChord reparsed = KeyChord.Parse(parsed.Format());
        Assert.Equal(parsed, reparsed);
        Assert.Equal(parsed.GetHashCode(), reparsed.GetHashCode());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl+")]
    [InlineData("KeyZ+Ctrl")]
    [InlineData("KeyZ+KeyX")]
    [InlineData("+")]
    [InlineData("Ctrl++KeyZ")]
    public void KeyChord_TryParse_RejectsMalformedStrings(string? raw)
    {
        Assert.False(KeyChord.TryParse(raw, out _));
    }

    [Fact]
    public void KeyChord_IsBarePrintableAndBrowserReserved_AndJsonObjectFallback()
    {
        Assert.True(KeyChord.Parse("KeyA").IsBarePrintableKey);
        Assert.True(KeyChord.Parse("Shift+KeyA").IsBarePrintableKey);
        Assert.True(KeyChord.Parse("Digit5").IsBarePrintableKey);
        Assert.True(KeyChord.Parse("Space").IsBarePrintableKey);
        Assert.True(KeyChord.Parse("Minus").IsBarePrintableKey);
        Assert.False(KeyChord.Parse("Ctrl+KeyA").IsBarePrintableKey);
        Assert.False(KeyChord.Parse("Alt+Shift+KeyS").IsBarePrintableKey);
        Assert.False(KeyChord.Parse("F2").IsBarePrintableKey);
        Assert.False(KeyChord.Parse("Escape").IsBarePrintableKey);
        Assert.False(KeyChord.Parse("ArrowUp").IsBarePrintableKey);

        Assert.True(KeyChord.Parse("F5").IsBrowserReserved);
        Assert.True(KeyChord.Parse("F6").IsBrowserReserved);
        Assert.True(KeyChord.Parse("F7").IsBrowserReserved);
        Assert.True(KeyChord.Parse("F11").IsBrowserReserved);
        Assert.True(KeyChord.Parse("Ctrl+KeyW").IsBrowserReserved);
        Assert.True(KeyChord.Parse("Ctrl+KeyT").IsBrowserReserved);
        Assert.True(KeyChord.Parse("Ctrl+KeyN").IsBrowserReserved);
        Assert.True(KeyChord.Parse("Ctrl+KeyR").IsBrowserReserved);
        Assert.False(KeyChord.Parse("Alt+Shift+KeyS").IsBrowserReserved);
        Assert.False(KeyChord.Parse("F2").IsBrowserReserved);
        Assert.False(KeyChord.Parse("Ctrl+KeyZ").IsBrowserReserved);

        Assert.True(KeyChord.IsModifierOnlyCode("AltLeft"));
        Assert.True(KeyChord.IsModifierOnlyCode("ControlRight"));
        Assert.False(KeyChord.IsModifierOnlyCode("KeyZ"));

        // Object fallback deserialization
        KeyChord fromObj = JsonSerializer.Deserialize(
            """{"code":"KeyS","modifiers":"Alt,Shift"}""",
            InputPreferencesJsonContext.Default.KeyChord);
        Assert.Equal(new KeyChord("KeyS", KeyModifiers.Alt | KeyModifiers.Shift), fromObj);
    }

    [Fact]
    public void GamepadBinding_ParseFormatDisplayAndEquality()
    {
        GamepadBinding single = GamepadBinding.Parse("South");
        Assert.Equal(GamepadButton.South, single.Button);
        Assert.Null(single.Modifier);
        Assert.Equal("South", single.Format());
        Assert.Equal("A", single.ToDisplayLabel(GamepadLayoutPreset.Xbox));
        Assert.Equal("B", single.ToDisplayLabel(GamepadLayoutPreset.Nintendo));

        GamepadBinding chord = GamepadBinding.Parse("Select+R1");
        Assert.Equal(GamepadButton.R1, chord.Button);
        Assert.Equal(GamepadButton.Select, chord.Modifier);
        Assert.Equal("Select+R1", chord.Format());
        Assert.Equal("View+RB", chord.ToDisplayLabel(GamepadLayoutPreset.Xbox));
        Assert.Equal("-+R", chord.ToDisplayLabel(GamepadLayoutPreset.Nintendo));
        Assert.Equal(chord, GamepadBinding.Parse("Back+RB"));

        // Self-modifier is stripped in ctor and rejected by TryParse
        var selfMod = new GamepadBinding(GamepadButton.L1, GamepadButton.L1);
        Assert.Null(selfMod.Modifier);
        Assert.False(GamepadBinding.TryParse("L1+L1", out _));
        Assert.False(GamepadBinding.TryParse("Select+L1+R1", out _));
        Assert.False(GamepadBinding.TryParse("UnknownBtn", out _));

        // Object fallback deserialization
        GamepadBinding fromObj = JsonSerializer.Deserialize(
            """{"button":"R1","modifier":"Select"}""",
            InputPreferencesJsonContext.Default.GamepadBinding);
        Assert.Equal(chord, fromObj);
    }

    [Fact]
    public void InputPreferences_DefaultsAndPlatformPresets_MatchPlanSection3()
    {
        var prefs = new InputPreferences();
        Assert.Equal(1, prefs.SchemaVersion);
        Assert.Equal(KeyboardInputMode.Legacy, prefs.KeyboardMode);
        Assert.True(prefs.GamepadEnabled);
        Assert.Equal(GamepadLayoutPreset.Xbox, prefs.GamepadLayout);
        Assert.Equal(PointerControlMode.Focus, prefs.PointerMode);
        Assert.Equal(PointerCursorMode.Auto, prefs.PointerCursor);
        Assert.Equal(0.22f, prefs.AnalogDeadzone);
        Assert.Equal(650f, prefs.VirtualCursorSpeed);
        Assert.Equal(BButtonBehavior.RightClick, prefs.BButton);
        Assert.False(prefs.UseVirtualKeyboardWhenUsingMouse);
        Assert.Null(prefs.KeyboardOverrides);
        Assert.Null(prefs.GamepadOverrides);

        // Desktop Legacy: nav & cancel unbound on keyboard, save states = F2/F4/F6/F7
        EffectiveInputBindings desktopLegacy = prefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        Assert.Empty(desktopLegacy.GetKeyboardBindings(GameAction.NavigateUp));
        Assert.Empty(desktopLegacy.GetKeyboardBindings(GameAction.CancelOrSkip));
        Assert.Equal([KeyChord.Parse("Enter")], desktopLegacy.GetKeyboardBindings(GameAction.Confirm));
        Assert.Equal([KeyChord.Parse("F2")], desktopLegacy.GetKeyboardBindings(GameAction.SaveState));
        Assert.Equal([KeyChord.Parse("F4")], desktopLegacy.GetKeyboardBindings(GameAction.LoadState));
        Assert.Equal([KeyChord.Parse("F6")], desktopLegacy.GetKeyboardBindings(GameAction.SaveSlotPrev));
        Assert.Equal([KeyChord.Parse("F7")], desktopLegacy.GetKeyboardBindings(GameAction.SaveSlotNext));
        Assert.Equal([KeyChord.Parse("F11")], desktopLegacy.GetKeyboardBindings(GameAction.ToggleFullscreen));
        Assert.Equal([GamepadBinding.Parse("South")], desktopLegacy.GetGamepadBindings(GameAction.Confirm));
        Assert.Equal([GamepadBinding.Parse("East")], desktopLegacy.GetGamepadBindings(GameAction.CancelOrSkip));

        // Web preset: Alt+Shift+S/L/[/]
        EffectiveInputBindings webLegacy = prefs.ResolveEffectiveBindings(HostPlatformPreset.Web);
        Assert.Equal([KeyChord.Parse("Alt+Shift+KeyS")], webLegacy.GetKeyboardBindings(GameAction.SaveState));
        Assert.Equal([KeyChord.Parse("Alt+Shift+KeyL")], webLegacy.GetKeyboardBindings(GameAction.LoadState));
        Assert.Equal([KeyChord.Parse("Alt+Shift+BracketLeft")], webLegacy.GetKeyboardBindings(GameAction.SaveSlotPrev));
        Assert.Equal([KeyChord.Parse("Alt+Shift+BracketRight")], webLegacy.GetKeyboardBindings(GameAction.SaveSlotNext));

        // MAUI Windows & Android keep F2/F4/F6/F7
        Assert.Equal([KeyChord.Parse("F2")], prefs.ResolveEffectiveBindings(HostPlatformPreset.MauiWindows).GetKeyboardBindings(GameAction.SaveState));
        Assert.Equal([KeyChord.Parse("F2")], prefs.ResolveEffectiveBindings(HostPlatformPreset.MauiAndroid).GetKeyboardBindings(GameAction.SaveState));

        // Modern mode + CLI preset
        prefs.KeyboardMode = KeyboardInputMode.Modern;
        EffectiveInputBindings desktopModern = prefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        Assert.Equal([KeyChord.Parse("ArrowUp")], desktopModern.GetKeyboardBindings(GameAction.NavigateUp));
        Assert.Equal([KeyChord.Parse("KeyZ"), KeyChord.Parse("Space"), KeyChord.Parse("Enter")], desktopModern.GetKeyboardBindings(GameAction.Confirm));
        Assert.Equal([KeyChord.Parse("KeyX"), KeyChord.Parse("Escape")], desktopModern.GetKeyboardBindings(GameAction.CancelOrSkip));

        EffectiveInputBindings cliModern = prefs.ResolveEffectiveBindings(HostPlatformPreset.Cli);
        Assert.Equal([KeyChord.Parse("ArrowDown")], cliModern.GetKeyboardBindings(GameAction.NavigateDown));
        Assert.Equal([KeyChord.Parse("Alt+ArrowLeft")], cliModern.GetKeyboardBindings(GameAction.Undo));
        Assert.Empty(cliModern.GetKeyboardBindings(GameAction.SaveState));
        Assert.Empty(cliModern.GetKeyboardBindings(GameAction.ScrollUp));
    }

    [Fact]
    public void InputPreferences_DiffOverrides_NullInherits_EmptyUnbinds_AndStjRoundTrip()
    {
        var prefs = new InputPreferences
        {
            KeyboardMode = KeyboardInputMode.Modern,
            UseVirtualKeyboardWhenUsingMouse = true,
        };

        // Explicitly unbind SaveState, customize Undo, leave LoadState inheriting per platform
        prefs.SetKeyboardOverride(GameAction.SaveState, []);
        prefs.SetKeyboardOverride(GameAction.Undo, [KeyChord.Parse("Ctrl+KeyU")]);
        // Setting identical to Desktop default prunes override
        prefs.SetKeyboardOverride(GameAction.LoadState, [KeyChord.Parse("F4")], HostPlatformPreset.Desktop);
        Assert.False(prefs.KeyboardOverrides!.ContainsKey(GameAction.LoadState));

        prefs.ApplyGamepadLayoutPreset(GamepadLayoutPreset.Nintendo);
        prefs.ApplyGamepadSaveStateChordPreset(enabled: true);

        string json = InputPreferencesSerializer.Serialize(prefs, indented: true);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            Assert.Equal("Modern", doc.RootElement.GetProperty("keyboardMode").GetString());
            Assert.Equal(
                "Select+R1",
                doc.RootElement.GetProperty("gamepadOverrides").GetProperty("saveState")[0].GetString());
        }

        InputPreferences restored = InputPreferencesSerializer.DeserializeOrDefault(json);
        Assert.Equal(KeyboardInputMode.Modern, restored.KeyboardMode);
        Assert.True(restored.UseVirtualKeyboardWhenUsingMouse);
        Assert.Equal(GamepadLayoutPreset.Nintendo, restored.GamepadLayout);

        EffectiveInputBindings effDesktop = restored.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        EffectiveInputBindings effWeb = restored.ResolveEffectiveBindings(HostPlatformPreset.Web);

        Assert.Empty(effDesktop.GetKeyboardBindings(GameAction.SaveState)); // explicit empty = unbound
        Assert.Equal([KeyChord.Parse("Ctrl+KeyU")], effDesktop.GetKeyboardBindings(GameAction.Undo));
        Assert.Equal([KeyChord.Parse("F4")], effDesktop.GetKeyboardBindings(GameAction.LoadState)); // inherited
        Assert.Equal([KeyChord.Parse("Alt+Shift+KeyL")], effWeb.GetKeyboardBindings(GameAction.LoadState)); // no cross-platform pollution!
        Assert.Equal([GamepadBinding.Parse("East")], effDesktop.GetGamepadBindings(GameAction.Confirm));
        Assert.Equal([GamepadBinding.Parse("South")], effDesktop.GetGamepadBindings(GameAction.CancelOrSkip));
        Assert.Equal([GamepadBinding.Parse("Select+R1")], effDesktop.GetGamepadBindings(GameAction.SaveState));
        Assert.Equal([GamepadBinding.Parse("Select+DpadLeft")], effDesktop.GetGamepadBindings(GameAction.SaveSlotPrev));

        // JSON with explicit null override entry falls back to preset default
        InputPreferences withNullEntry = InputPreferencesSerializer.DeserializeOrDefault(
            """{"keyboardOverrides":{"saveState":null,"loadState":[]}}""");
        EffectiveInputBindings effNull = withNullEntry.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        Assert.Equal([KeyChord.Parse("F2")], effNull.GetKeyboardBindings(GameAction.SaveState));
        Assert.Empty(effNull.GetKeyboardBindings(GameAction.LoadState));

        // Corrupt JSON returns default safely
        InputPreferences fallback = InputPreferencesSerializer.DeserializeOrDefault("{not valid json!!");
        Assert.Equal(KeyboardInputMode.Legacy, fallback.KeyboardMode);
        Assert.Equal(0.22f, fallback.AnalogDeadzone);

        // Out-of-range values normalized cleanly
        var wild = new InputPreferences
        {
            SchemaVersion = 999,
            AnalogDeadzone = float.NaN,
            VirtualCursorSpeed = 99999f,
            ScrollLinesPerStep = -5,
        };
        wild.Normalize();
        Assert.Equal(1, wild.SchemaVersion);
        Assert.Equal(InputPreferences.DefaultAnalogDeadzone, wild.AnalogDeadzone);
        Assert.Equal(InputPreferences.MaxVirtualCursorSpeed, wild.VirtualCursorSpeed);
        Assert.Equal(1, wild.ScrollLinesPerStep);
    }

    [Fact]
    public void InputBindingValidator_DetectsConflictsBarePrintableAndBrowserReserved()
    {
        // Defaults must have ZERO errors across all platforms & modes
        var modern = new InputPreferences { KeyboardMode = KeyboardInputMode.Modern };
        foreach (HostPlatformPreset preset in Enum.GetValues<HostPlatformPreset>())
        {
            IReadOnlyList<BindingValidationIssue> defaultIssues = InputBindingValidator.Validate(modern, preset);
            Assert.False(InputBindingValidator.HasErrors(defaultIssues), $"Unexpected error in default preset {preset}");
        }

        // Web default warns about F11 (browser reserved)
        IReadOnlyList<BindingValidationIssue> webDefault = InputBindingValidator.Validate(modern, HostPlatformPreset.Web);
        Assert.Contains(webDefault, i => i.Code == BindingIssueCode.BrowserReservedKey && i.Action == GameAction.ToggleFullscreen);

        // Same-scope keyboard duplicate on Web -> Error (Web SaveState default is Alt+Shift+KeyS)
        var conflicted = modern.Clone();
        conflicted.SetKeyboardOverride(GameAction.LoadState, [KeyChord.Parse("Alt+Shift+KeyS")]);
        // Same-scope gamepad duplicate -> Error
        conflicted.SetGamepadOverride(GameAction.CancelOrSkip, [GamepadBinding.Parse("South")]); // same as Confirm
        // Bare printable global hotkey -> Warning
        conflicted.SetKeyboardOverride(GameAction.SaveSlotPrev, [KeyChord.Parse("KeyS")]);
        // Browser-reserved key on Web -> Warning
        conflicted.SetKeyboardOverride(GameAction.SaveSlotNext, [KeyChord.Parse("Ctrl+KeyW")]);

        IReadOnlyList<BindingValidationIssue> issues = InputBindingValidator.Validate(conflicted, HostPlatformPreset.Web);
        Assert.True(InputBindingValidator.HasErrors(issues));
        Assert.Contains(issues, i => i.Severity == BindingValidationSeverity.Error && i.Code == BindingIssueCode.DuplicateKeyboardInScope);
        Assert.Contains(issues, i => i.Severity == BindingValidationSeverity.Error && i.Code == BindingIssueCode.DuplicateGamepadInScope);
        Assert.Contains(issues, i => i.Severity == BindingValidationSeverity.Warning && i.Code == BindingIssueCode.BarePrintableGlobalHotkey && i.Action == GameAction.SaveSlotPrev);
        Assert.Contains(issues, i => i.Severity == BindingValidationSeverity.Warning && i.Code == BindingIssueCode.BrowserReservedKey && i.Action == GameAction.SaveSlotNext);
    }

    [Fact]
    public void InputPreferences_MouseWheelScrollLines_DefaultsClampCloneResetAndJsonRoundTrip()
    {
        Assert.Equal(3, InputPreferences.DefaultMouseWheelScrollLines);
        Assert.Equal(1, InputPreferences.MinMouseWheelScrollLines);
        Assert.Equal(20, InputPreferences.MaxMouseWheelScrollLines);

        var prefs = new InputPreferences();
        Assert.Equal(3, prefs.MouseWheelScrollLines);

        // Clamp bounds via Normalize()
        prefs.MouseWheelScrollLines = 0;
        Assert.Equal(1, prefs.Normalize().MouseWheelScrollLines);
        prefs.MouseWheelScrollLines = -15;
        Assert.Equal(1, prefs.Normalize().MouseWheelScrollLines);
        prefs.MouseWheelScrollLines = 21;
        Assert.Equal(20, prefs.Normalize().MouseWheelScrollLines);
        prefs.MouseWheelScrollLines = 999;
        Assert.Equal(20, prefs.Normalize().MouseWheelScrollLines);

        // Clone independence & ResetToDefaults
        prefs.MouseWheelScrollLines = 9;
        InputPreferences cloned = prefs.Clone();
        Assert.Equal(9, cloned.MouseWheelScrollLines);
        prefs.ResetToDefaults();
        Assert.Equal(3, prefs.MouseWheelScrollLines);
        Assert.Equal(9, cloned.MouseWheelScrollLines);

        // Source-generated JSON round-trip (compact & indented)
        string compactJson = InputPreferencesSerializer.Serialize(cloned, indented: false);
        string indentedJson = InputPreferencesSerializer.Serialize(cloned, indented: true);
        using (JsonDocument doc = JsonDocument.Parse(compactJson))
        {
            Assert.Equal(9, doc.RootElement.GetProperty("mouseWheelScrollLines").GetInt32());
        }

        Assert.Equal(9, InputPreferencesSerializer.DeserializeOrDefault(compactJson).MouseWheelScrollLines);
        Assert.True(InputPreferencesSerializer.TryDeserialize(indentedJson, out InputPreferences fromIndented));
        Assert.Equal(9, fromIndented.MouseWheelScrollLines);

        // Legacy JSON missing mouseWheelScrollLines defaults to 3
        const string legacyJson = """{"schemaVersion":1,"keyboardMode":"Modern","scrollLinesPerStep":5}""";
        InputPreferences legacy = InputPreferencesSerializer.DeserializeOrDefault(legacyJson);
        Assert.Equal(3, legacy.MouseWheelScrollLines);
        Assert.Equal(5, legacy.ScrollLinesPerStep);
        Assert.True(InputPreferencesSerializer.TryDeserialize(legacyJson, out InputPreferences legacyTry));
        Assert.Equal(3, legacyTry.MouseWheelScrollLines);

        // Out-of-range JSON values clamp into [1..20]
        Assert.Equal(1, InputPreferencesSerializer.DeserializeOrDefault("""{"mouseWheelScrollLines":0}""").MouseWheelScrollLines);
        Assert.Equal(20, InputPreferencesSerializer.DeserializeOrDefault("""{"mouseWheelScrollLines":50}""").MouseWheelScrollLines);
    }
}
