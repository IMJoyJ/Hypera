namespace Hypera.Input.Models;

public enum BindingValidationSeverity : byte
{
    Warning = 0,
    Error = 1,
}

public enum BindingIssueCode : byte
{
    DuplicateKeyboardInScope = 0,
    DuplicateGamepadInScope = 1,
    BarePrintableGlobalHotkey = 2,
    BrowserReservedKey = 3,
}

/// <summary>
/// Diagnostic item produced by <see cref="InputBindingValidator"/> for settings UI feedback.
/// </summary>
public sealed record BindingValidationIssue(
    BindingValidationSeverity Severity,
    BindingIssueCode Code,
    GameAction Action,
    GameAction? ConflictingAction,
    string BindingDisplay,
    string Message);

/// <summary>
/// Validates resolved keyboard and gamepad bindings for same-scope duplicates,
/// bare printable global hotkeys, and browser-reserved shortcuts.
/// </summary>
public static class InputBindingValidator
{
    public static IReadOnlyList<BindingValidationIssue> Validate(
        InputPreferences preferences,
        HostPlatformPreset platform,
        bool? checkBrowserReserved = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        EffectiveInputBindings effective = preferences.ResolveEffectiveBindings(platform);
        return Validate(effective, checkBrowserReserved ?? platform == HostPlatformPreset.Web);
    }

    public static IReadOnlyList<BindingValidationIssue> Validate(
        EffectiveInputBindings effective,
        bool checkBrowserReserved = false)
    {
        ArgumentNullException.ThrowIfNull(effective);

        var issues = new List<BindingValidationIssue>();
        var kbSeen = new Dictionary<(ActionScope Scope, KeyChord Chord), GameAction>();
        var gpSeen = new Dictionary<(ActionScope Scope, GamepadBinding Binding), GameAction>();

        foreach (GameAction action in GameActionMetadata.AllActions)
        {
            ActionScope scope = action.GetScope();
            bool isGlobal = action.IsGlobalPreemptive();

            IReadOnlyList<KeyChord> chords = effective.GetKeyboardBindings(action);
            for (int i = 0; i < chords.Count; i++)
            {
                KeyChord chord = chords[i];
                if (chord.IsEmpty)
                {
                    continue;
                }

                string label = chord.ToDisplayLabel();

                if (kbSeen.TryGetValue((scope, chord), out GameAction existing))
                {
                    if (!IsAllowedKeyboardOverlap(existing, action))
                    {
                        issues.Add(new BindingValidationIssue(
                            BindingValidationSeverity.Error,
                            BindingIssueCode.DuplicateKeyboardInScope,
                            action,
                            existing,
                            label,
                            $"Keyboard binding '{label}' conflicts with '{existing}' in scope '{scope}'."));
                    }
                }
                else
                {
                    kbSeen[(scope, chord)] = action;
                }

                if (isGlobal && chord.IsBarePrintableKey)
                {
                    issues.Add(new BindingValidationIssue(
                        BindingValidationSeverity.Warning,
                        BindingIssueCode.BarePrintableGlobalHotkey,
                        action,
                        null,
                        label,
                        $"Global hotkey '{label}' on '{action}' is a bare printable key and will be ignored while typing in the input box."));
                }

                if (checkBrowserReserved && chord.IsBrowserReserved)
                {
                    issues.Add(new BindingValidationIssue(
                        BindingValidationSeverity.Warning,
                        BindingIssueCode.BrowserReservedKey,
                        action,
                        null,
                        label,
                        $"Keyboard binding '{label}' on '{action}' may be reserved or intercepted by web browsers."));
                }
            }

            IReadOnlyList<GamepadBinding> bindings = effective.GetGamepadBindings(action);
            for (int i = 0; i < bindings.Count; i++)
            {
                GamepadBinding binding = bindings[i];
                string label = binding.ToDisplayLabel(effective.GamepadLayout);

                if (gpSeen.TryGetValue((scope, binding), out GameAction existing))
                {
                    issues.Add(new BindingValidationIssue(
                        BindingValidationSeverity.Error,
                        BindingIssueCode.DuplicateGamepadInScope,
                        action,
                        existing,
                        label,
                        $"Gamepad binding '{label}' conflicts with '{existing}' in scope '{scope}'."));
                }
                else
                {
                    gpSeen[(scope, binding)] = action;
                }
            }
        }

        return issues;
    }

    public static bool HasErrors(IReadOnlyList<BindingValidationIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);
        for (int i = 0; i < issues.Count; i++)
        {
            if (issues[i].Severity == BindingValidationSeverity.Error)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// On keyboard, <see cref="GameAction.Confirm"/> (active on <c>ConsoleButton</c> and wait prompts)
    /// and <see cref="GameAction.SubmitInput"/> (active in <c>InputBox</c>) intentionally share <c>Enter</c>.
    /// </summary>
    private static bool IsAllowedKeyboardOverlap(GameAction a, GameAction b) =>
        (a == GameAction.Confirm && b == GameAction.SubmitInput) ||
        (a == GameAction.SubmitInput && b == GameAction.Confirm);
}
