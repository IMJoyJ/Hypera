using System.Globalization;
using System.Text;
using Hypera.Input.Models;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Cli;

internal enum CliFocusMode : byte
{
    None = 0,
    InputBox = 1,
    ConsoleButton = 2,
}

internal enum CliInputStepKind : byte
{
    Continue = 0,
    Submit = 1,
    Undo = 2,
    ValidationError = 3,
}

internal readonly record struct CliInputStepResult(
    CliInputStepKind Kind,
    InputResponse? Response = null,
    string? EchoLabel = null,
    bool IsButtonActivation = false,
    string? Message = null)
{
    public static CliInputStepResult Continue() => new(CliInputStepKind.Continue);

    public static CliInputStepResult Submit(
        InputResponse response,
        string? echoLabel = null,
        bool isButtonActivation = false) =>
        new(CliInputStepKind.Submit, response, echoLabel, isButtonActivation);

    public static CliInputStepResult Undo() => new(CliInputStepKind.Undo);

    public static CliInputStepResult ValidationError(string message) =>
        new(CliInputStepKind.ValidationError, Message: message);
}

/// <summary>
/// Pure, I/O-free state machine and ANSI prompt formatter for <c>Hypera.Cli</c>
/// <see cref="KeyboardInputMode.Modern"/> interactive keyboard navigation.
/// Intentionally omits <c>Ctrl</c> / <see cref="GameAction.FastForwardSkip"/> because standard
/// terminals do not emit bare modifier keydown/keyup transitions.
/// </summary>
internal sealed class CliModernInputSession
{
    private const float RowBandQuantum = 4f;
    private static readonly KeyChord CtrlZChord = new("KeyZ", KeyModifiers.Ctrl);

    private readonly InputPreferences _preferences;
    private readonly StringBuilder _buffer = new();

    private InputRequest? _request;
    private bool _isButtonOnly;
    private IReadOnlyList<ButtonDescriptor> _buttons = [];
    private List<List<int>> _rowBands = [];
    private bool _hasMultiRowBounds;
    private int _cursor;
    private string? _statusNotice;

    private long _trackedGenerationId = -1;
    private bool _lastPromptWasTimedString;
    private bool _lastPromptEndedByTimeout;
    private ButtonDescriptor? _lastFocusedButton;
    private int _lastFocusedIndex = -1;

    public CliModernInputSession(InputPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        _preferences = preferences.Clone().Normalize();
        EffectiveBindings = _preferences.ResolveEffectiveBindings(HostPlatformPreset.Cli);
    }

    public InputPreferences Preferences => _preferences;

    public EffectiveInputBindings EffectiveBindings { get; }

    public CliFocusMode Focus { get; private set; } = CliFocusMode.None;

    public int FocusedButtonIndex { get; private set; } = -1;

    public IReadOnlyList<ButtonDescriptor> Buttons => _buttons;

    public ButtonDescriptor? FocusedButton =>
        Focus == CliFocusMode.ConsoleButton &&
        FocusedButtonIndex >= 0 &&
        FocusedButtonIndex < _buttons.Count
            ? _buttons[FocusedButtonIndex]
            : null;

    public bool IsButtonOnly => _isButtonOnly;

    public string InputBuffer => _buffer.ToString();

    public int CursorIndex => _cursor;

    public string? StatusNotice => _statusNotice;

    public bool IsWaitPrompt =>
        _request is { Kind: InputRequestKind.AnyKey or InputRequestKind.TimedWait or InputRequestKind.MouseClick };

    /// <summary>
    /// Initializes or refreshes session state for <paramref name="request"/>, applying the finalized
    /// initial focus rules and preserving button focus across <c>TINPUTS</c>/<c>TONEINPUTS</c> timeout refreshes.
    /// </summary>
    public void BeginPrompt(
        InputRequest request,
        bool isButtonOnly = false,
        IReadOnlyList<ButtonDescriptor>? enrichedButtons = null,
        bool isRejectedRetry = false)
    {
        ArgumentNullException.ThrowIfNull(request);

        bool isSameGeneration = request.GenerationId == _trackedGenerationId && _request is not null;
        _request = request;
        _isButtonOnly = isButtonOnly;
        _statusNotice = null;

        if (request.Kind is InputRequestKind.AnyKey or InputRequestKind.TimedWait or InputRequestKind.MouseClick)
        {
            _buttons = [];
            _rowBands = [];
            _hasMultiRowBounds = false;
            _buffer.Clear();
            _cursor = 0;
            Focus = CliFocusMode.None;
            FocusedButtonIndex = -1;
            _trackedGenerationId = request.GenerationId;
            return;
        }

        IReadOnlyList<ButtonDescriptor> sourceButtons = enrichedButtons ?? request.ActiveButtons ?? [];
        _buttons = BuildNavigableButtons(request.Kind, sourceButtons);
        BuildRowBands(_buttons, out _rowBands, out _hasMultiRowBounds);

        if (isSameGeneration && isRejectedRetry)
        {
            _statusNotice = isButtonOnly
                ? "Please select a valid button."
                : request.Kind == InputRequestKind.OneInt
                    ? "Enter a single digit (0-9)."
                    : "Please enter a valid integer.";
            if (isButtonOnly)
            {
                Focus = _buttons.Count > 0 ? CliFocusMode.ConsoleButton : CliFocusMode.None;
                FocusedButtonIndex = _buttons.Count > 0
                    ? Math.Clamp(FocusedButtonIndex, 0, _buttons.Count - 1)
                    : -1;
            }
            else if (Focus == CliFocusMode.ConsoleButton && _buttons.Count == 0)
            {
                Focus = CliFocusMode.InputBox;
                FocusedButtonIndex = -1;
            }

            return;
        }

        _buffer.Clear();
        _cursor = 0;

        bool currentIsTimedString = IsTimedStringPrompt(request);
        bool shouldPreserveTimedFocus =
            !isButtonOnly &&
            _lastPromptEndedByTimeout &&
            _lastPromptWasTimedString &&
            currentIsTimedString &&
            _lastFocusedButton is not null;

        _trackedGenerationId = request.GenerationId;
        _lastPromptEndedByTimeout = false;

        if (isButtonOnly)
        {
            // BINPUT* disables InputBox unconditionally.
            if (_buttons.Count > 0)
            {
                Focus = CliFocusMode.ConsoleButton;
                FocusedButtonIndex = 0;
            }
            else
            {
                Focus = CliFocusMode.None;
                FocusedButtonIndex = -1;
            }
        }
        else if (shouldPreserveTimedFocus &&
                 TryFindMatchingButtonIndex(_buttons, _lastFocusedButton!, _lastFocusedIndex) is int restoredIndex)
        {
            Focus = CliFocusMode.ConsoleButton;
            FocusedButtonIndex = restoredIndex;
        }
        else if (request.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt)
        {
            if (_buttons.Count > 0)
            {
                Focus = CliFocusMode.ConsoleButton;
                FocusedButtonIndex = 0;
            }
            else
            {
                Focus = CliFocusMode.InputBox;
                FocusedButtonIndex = -1;
            }
        }
        else
        {
            // INPUTS / ONEINPUTS / TINPUTS / TONEINPUTS default to InputBoxFirst.
            if (_preferences.StringInputPolicy == ModernStringInputPolicy.ButtonsFirstWhenAvailable &&
                _buttons.Count > 0)
            {
                Focus = CliFocusMode.ConsoleButton;
                FocusedButtonIndex = 0;
            }
            else
            {
                Focus = CliFocusMode.InputBox;
                FocusedButtonIndex = -1;
            }
        }

        _lastPromptWasTimedString = currentIsTimedString;
        if (Focus != CliFocusMode.ConsoleButton)
        {
            _lastFocusedButton = null;
            _lastFocusedIndex = -1;
        }
    }

    /// <summary>
    /// Processes a single terminal key press against the active prompt.
    /// </summary>
    public CliInputStepResult HandleKey(ConsoleKeyInfo keyInfo, bool canUndo)
    {
        if (_request is not { } req)
        {
            return CliInputStepResult.Continue();
        }

        KeyChord chord = CliKeyMapper.ToKeyChord(keyInfo);
        bool isModifierOnly = !chord.IsEmpty && KeyChord.IsModifierOnlyCode(chord.Code);
        _statusNotice = null;

        // Priority 1: Global preemptive Undo (default Alt+ArrowLeft on CLI).
        // Bare printable keys are guarded while editing InputBox; Ctrl+Z yields when InputBox has text.
        if (!chord.IsEmpty &&
            !isModifierOnly &&
            EffectiveBindings.MatchesKeyboard(GameAction.Undo, chord) &&
            !(Focus == CliFocusMode.InputBox && chord.IsBarePrintableKey) &&
            !(Focus == CliFocusMode.InputBox && chord == CtrlZChord && _buffer.Length > 0))
        {
            if (canUndo)
            {
                ClearSavedTimedFocus();
                return CliInputStepResult.Undo();
            }

            _statusNotice = "Nothing to undo";
            return CliInputStepResult.Continue();
        }

        // Priority 2: Wait prompts (AnyKey / TimedWait / MouseClick).
        // Note: FastForwardSkip / bare Ctrl skip is intentionally unsupported on CLI.
        if (IsWaitPrompt)
        {
            if (isModifierOnly || (keyInfo.Key == ConsoleKey.None && keyInfo.KeyChar == '\0'))
            {
                return CliInputStepResult.Continue();
            }

            if (req.Kind == InputRequestKind.TimedWait && !req.CanSkipWithMessageSkip)
            {
                // Respect TWAIT forceNoSkip=1.
                return CliInputStepResult.Continue();
            }

            if (!chord.IsEmpty &&
                (EffectiveBindings.MatchesKeyboard(GameAction.Confirm, chord) ||
                 EffectiveBindings.MatchesKeyboard(GameAction.CancelOrSkip, chord)))
            {
                ClearSavedTimedFocus();
                return CliInputStepResult.Submit(new InputResponse(req.GenerationId, StringValue: string.Empty));
            }

            ClearSavedTimedFocus();
            string waitStr = keyInfo.KeyChar == '\0' ? string.Empty : keyInfo.KeyChar.ToString();
            return CliInputStepResult.Submit(new InputResponse(req.GenerationId, StringValue: waitStr));
        }

        // Priority 3: InputBox focus (disabled for BINPUT*).
        if (Focus == CliFocusMode.InputBox && !_isButtonOnly)
        {
            return HandleInputBoxKey(req, keyInfo, chord);
        }

        // Priority 4: ConsoleButton focus (or None when BINPUT* has no buttons).
        return HandleButtonFocusKey(req, keyInfo, chord);
    }

    /// <summary>
    /// Records that the current prompt expired via timeout so <c>TINPUTS</c>/<c>TONEINPUTS</c>
    /// auto-refresh cycles preserve an active button focus.
    /// </summary>
    public void NotifyTimeout()
    {
        if (_request is { } req && IsTimedStringPrompt(req))
        {
            _lastPromptWasTimedString = true;
            _lastPromptEndedByTimeout = true;
            if (Focus == CliFocusMode.ConsoleButton && FocusedButton is { } btn)
            {
                _lastFocusedButton = btn;
                _lastFocusedIndex = FocusedButtonIndex;
            }
            else
            {
                _lastFocusedButton = null;
                _lastFocusedIndex = -1;
            }
        }
        else
        {
            ClearSavedTimedFocus();
        }
    }

    /// <summary>
    /// Clears generation and timeout tracking after a successful <see cref="EmueraEngine.TryUndo"/>.
    /// </summary>
    public void NotifyUndoSucceeded()
    {
        _trackedGenerationId = -1;
        _request = null;
        _buffer.Clear();
        _cursor = 0;
        _statusNotice = null;
        ClearSavedTimedFocus();
    }

    /// <summary>
    /// Optionally enriches <paramref name="activeButtons"/> with 2D <see cref="LogicalRect"/> bounds
    /// extracted from <paramref name="scene"/> when all active buttons currently lack bounds and match
    /// visible HTML button targets in exact sequence, enabling true 2D row jumps on multi-column menus.
    /// </summary>
    public static IReadOnlyList<ButtonDescriptor> EnrichButtonBounds(
        IReadOnlyList<ButtonDescriptor> activeButtons,
        ConsoleScene? scene)
    {
        ArgumentNullException.ThrowIfNull(activeButtons);
        if (scene is null || activeButtons.Count < 2)
        {
            return activeButtons;
        }

        for (int i = 0; i < activeButtons.Count; i++)
        {
            LogicalRect b = activeButtons[i].Bounds;
            if (b.Width > 0f && b.Height > 0f)
            {
                return activeButtons;
            }
        }

        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(
            scene,
            filterOccluded: false);
        if (targets.Count < activeButtons.Count)
        {
            return activeButtons;
        }

        var enriched = new ButtonDescriptor[activeButtons.Count];
        int targetCursor = 0;
        for (int i = 0; i < activeButtons.Count; i++)
        {
            ButtonDescriptor btn = activeButtons[i];
            string expectedValue = GetCanonicalButtonValue(btn);
            bool matched = false;

            while (targetCursor < targets.Count)
            {
                ConsoleFocusableTarget candidate = targets[targetCursor++];
                if (candidate.Kind != FocusableTargetKind.HtmlButton ||
                    candidate.Bounds.Width <= 0f ||
                    candidate.Bounds.Height <= 0f)
                {
                    continue;
                }

                if (string.Equals(candidate.DisplayValue, expectedValue, StringComparison.Ordinal))
                {
                    enriched[i] = btn with { Bounds = candidate.Bounds };
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                return activeButtons;
            }
        }

        return enriched;
    }

    /// <summary>
    /// Formats a clean, single-line display label for <paramref name="button"/>, sanitizing control chars
    /// and appending the underlying value when the caption does not already include it.
    /// </summary>
    public static string FormatButtonDisplayLabel(ButtonDescriptor button)
    {
        ArgumentNullException.ThrowIfNull(button);
        string valueText = SanitizeSingleLine(GetCanonicalButtonValue(button));
        string caption = SanitizeSingleLine(button.Text).Trim();

        if (string.IsNullOrEmpty(caption))
        {
            return $"[{valueText}]";
        }

        string bracketed = caption.StartsWith('[') && caption.EndsWith(']')
            ? caption
            : $"[{caption}]";

        if (!string.IsNullOrEmpty(valueText) &&
            !caption.Contains(valueText, StringComparison.Ordinal))
        {
            return $"{bracketed} ({valueText})";
        }

        return bracketed;
    }

    /// <summary>
    /// Renders a single-line ANSI (or plain) prompt indicator reflecting the active mode
    /// (<c>[NAV]</c>, <c>[INPUT]</c>, or <c>[WAIT]</c>), highlighted button, input buffer, and cursor column.
    /// </summary>
    public string RenderPrompt(bool enableAnsi, int maxColumns = 80)
    {
        int width = Math.Max(20, maxColumns);
        if (_request is null)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(160);
        if (enableAnsi)
        {
            sb.Append("\r\x1b[2K");
        }

        if (IsWaitPrompt)
        {
            if (_request.Kind == InputRequestKind.TimedWait && !_request.CanSkipWithMessageSkip)
            {
                return string.Empty;
            }

            string waitText = "[WAIT] Press Z/Space/Enter or X/Esc to continue...";
            if (!string.IsNullOrEmpty(_statusNotice))
            {
                waitText = $"[WAIT] {_statusNotice}";
            }

            string clipped = TruncateToColumns(waitText, width - 1);
            if (enableAnsi)
            {
                sb.Append("\x1b[2m").Append(clipped).Append("\x1b[0m");
            }
            else
            {
                sb.Append(clipped);
            }

            return sb.ToString();
        }

        if (Focus == CliFocusMode.ConsoleButton || _isButtonOnly)
        {
            RenderButtonNavPrompt(sb, enableAnsi, width);
            return sb.ToString();
        }

        RenderInputBoxPrompt(sb, enableAnsi, width);
        return sb.ToString();
    }

    private void RenderButtonNavPrompt(StringBuilder sb, bool enableAnsi, int width)
    {
        const string plainBadge = "[NAV]";
        int budget = width - 1;

        if (_buttons.Count == 0 || FocusedButton is not { } btn)
        {
            string emptyMsg = string.IsNullOrEmpty(_statusNotice)
                ? "(no active buttons)"
                : $"({_statusNotice})";
            if (enableAnsi)
            {
                sb.Append("\x1b[1;30;48;2;20;184;166m NAV \x1b[0m \x1b[2m")
                  .Append(TruncateToColumns(emptyMsg, Math.Max(1, budget - 6)))
                  .Append("\x1b[0m");
            }
            else
            {
                sb.Append(TruncateToColumns($"{plainBadge} {emptyMsg}", budget));
            }

            return;
        }

        string counter = string.Create(CultureInfo.InvariantCulture, $"({FocusedButtonIndex + 1}/{_buttons.Count})");
        string label = FormatButtonDisplayLabel(btn);
        string hint = _isButtonOnly
            ? "arrows:move  Z/Space/Enter:ok  [button-only]"
            : "arrows:move  Z/Space/Enter:ok  X/Esc:input";
        if (!string.IsNullOrEmpty(_statusNotice))
        {
            hint = _statusNotice;
        }

        if (!enableAnsi)
        {
            string core = $"{plainBadge} > {label} {counter}";
            if (GetDisplayColumns(core) + 2 + GetDisplayColumns(hint) <= budget)
            {
                sb.Append(core).Append("  ").Append(hint);
            }
            else
            {
                sb.Append(TruncateToColumns(core, budget));
            }

            return;
        }

        // Teal #14b8a6 badge matching InputOverlayRenderer.
        sb.Append("\x1b[1;30;48;2;20;184;166m NAV \x1b[0m ");
        int used = 6; // " NAV " (5) + " " (1)

        int counterCols = GetDisplayColumns(counter) + 1;
        int labelBudget = Math.Max(6, budget - used - counterCols - 4);
        string clippedLabel = TruncateToColumns(label, labelBudget);
        string pill = $" > {clippedLabel} ";
        sb.Append("\x1b[1;38;2;255;255;255;48;2;13;148;136m")
          .Append(pill)
          .Append("\x1b[0m ");
        used += GetDisplayColumns(pill) + 1;

        sb.Append("\x1b[2m").Append(counter).Append("\x1b[0m");
        used += GetDisplayColumns(counter);

        int remaining = budget - used - 2;
        if (remaining >= 10)
        {
            string clippedHint = TruncateToColumns(hint, remaining);
            if (!string.IsNullOrEmpty(_statusNotice))
            {
                sb.Append("  \x1b[38;2;245;158;11m").Append(clippedHint).Append("\x1b[0m");
            }
            else
            {
                sb.Append("  \x1b[2m").Append(clippedHint).Append("\x1b[0m");
            }
        }
    }

    private void RenderInputBoxPrompt(StringBuilder sb, bool enableAnsi, int width)
    {
        int budget = width - 1;
        string rawBuffer = _buffer.ToString();
        string safePrefix = BuildInputPrefix(enableAnsi, out int prefixCols);

        int textBudget = Math.Max(4, budget - prefixCols);
        string visibleText;
        int visibleCursor;
        SliceVisibleInputWindow(rawBuffer, _cursor, textBudget, out visibleText, out visibleCursor);

        sb.Append(safePrefix).Append(visibleText);

        if (enableAnsi && visibleCursor < visibleText.Length)
        {
            int tailCols = GetDisplayColumns(visibleText.AsSpan(visibleCursor));
            if (tailCols > 0)
            {
                sb.Append("\x1b[").Append(tailCols.ToString(CultureInfo.InvariantCulture)).Append('D');
            }
        }
    }

    private string BuildInputPrefix(bool enableAnsi, out int displayCols)
    {
        string tagHint = string.Empty;
        if (!string.IsNullOrEmpty(_statusNotice))
        {
            tagHint = $"({SanitizeSingleLine(_statusNotice)}) ";
        }
        else if (_buttons.Count > 0 && _buffer.Length == 0)
        {
            tagHint = "(Up:btn) ";
        }

        if (!enableAnsi)
        {
            string plain = $"[INPUT] {tagHint}> ";
            displayCols = GetDisplayColumns(plain);
            return plain;
        }

        var prefix = new StringBuilder(96);
        prefix.Append("\x1b[1;30;48;2;148;163;184m INPUT \x1b[0m ");
        displayCols = 8; // " INPUT " (7) + " " (1)

        if (!string.IsNullOrEmpty(tagHint))
        {
            if (!string.IsNullOrEmpty(_statusNotice))
            {
                prefix.Append("\x1b[38;2;245;158;11m").Append(tagHint).Append("\x1b[0m");
            }
            else
            {
                prefix.Append("\x1b[2m").Append(tagHint).Append("\x1b[0m");
            }

            displayCols += GetDisplayColumns(tagHint);
        }

        prefix.Append("\x1b[1m> \x1b[0m");
        displayCols += 2;
        return prefix.ToString();
    }

    private CliInputStepResult HandleButtonFocusKey(InputRequest req, ConsoleKeyInfo keyInfo, KeyChord chord)
    {
        if (!chord.IsEmpty && TryGetNavigationDirection(chord, out NavigationDirection dir))
        {
            MoveButtonFocus(dir);
            return CliInputStepResult.Continue();
        }

        if (!chord.IsEmpty && EffectiveBindings.MatchesKeyboard(GameAction.Confirm, chord))
        {
            if (FocusedButton is { } activeBtn)
            {
                ClearSavedTimedFocus();
                return CliInputStepResult.Submit(
                    CreateButtonResponse(req, activeBtn),
                    echoLabel: FormatButtonDisplayLabel(activeBtn),
                    isButtonActivation: true);
            }

            return CliInputStepResult.Continue();
        }

        if (!chord.IsEmpty && EffectiveBindings.MatchesKeyboard(GameAction.CancelOrSkip, chord))
        {
            if (!_isButtonOnly)
            {
                Focus = CliFocusMode.InputBox;
            }

            return CliInputStepResult.Continue();
        }

        if (req.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt &&
            !_isButtonOnly &&
            CliKeyMapper.TryGetNumericJumpChar(keyInfo, chord, out char numChar))
        {
            Focus = CliFocusMode.InputBox;
            if (req.Kind == InputRequestKind.OneInt && char.IsAsciiDigit(numChar))
            {
                ClearSavedTimedFocus();
                long digitVal = numChar - '0';
                return CliInputStepResult.Submit(
                    new InputResponse(req.GenerationId, IntValue: digitVal),
                    echoLabel: numChar.ToString());
            }

            _buffer.Insert(_cursor, numChar);
            _cursor++;
            return CliInputStepResult.Continue();
        }

        if (!chord.IsEmpty && EffectiveBindings.MatchesKeyboard(GameAction.SubmitInput, chord))
        {
            if (!_isButtonOnly)
            {
                return TrySubmitBuffer(req);
            }

            return CliInputStepResult.Continue();
        }

        return CliInputStepResult.Continue();
    }

    private CliInputStepResult HandleInputBoxKey(InputRequest req, ConsoleKeyInfo keyInfo, KeyChord chord)
    {
        if (!chord.IsEmpty && EffectiveBindings.MatchesKeyboard(GameAction.SubmitInput, chord))
        {
            return TrySubmitBuffer(req);
        }

        if (chord.Modifiers == KeyModifiers.None && string.Equals(chord.Code, "Escape", StringComparison.Ordinal))
        {
            _buffer.Clear();
            _cursor = 0;
            return CliInputStepResult.Continue();
        }

        if (!chord.IsEmpty && EffectiveBindings.MatchesKeyboard(GameAction.NavigateUp, chord))
        {
            if (_buttons.Count > 0)
            {
                Focus = CliFocusMode.ConsoleButton;
                FocusedButtonIndex = FindBottomButtonIndex();
            }

            return CliInputStepResult.Continue();
        }

        if (!chord.IsEmpty && EffectiveBindings.MatchesKeyboard(GameAction.NavigateDown, chord))
        {
            // Explicit no-op in InputBox: stay inside text entry.
            return CliInputStepResult.Continue();
        }

        // Standard single-line text editing keys (unmodified or Shift).
        if ((keyInfo.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0)
        {
            switch (keyInfo.Key)
            {
                case ConsoleKey.LeftArrow:
                    if (_cursor > 0)
                    {
                        _cursor--;
                    }

                    return CliInputStepResult.Continue();

                case ConsoleKey.RightArrow:
                    if (_cursor < _buffer.Length)
                    {
                        _cursor++;
                    }

                    return CliInputStepResult.Continue();

                case ConsoleKey.Home:
                    _cursor = 0;
                    return CliInputStepResult.Continue();

                case ConsoleKey.End:
                    _cursor = _buffer.Length;
                    return CliInputStepResult.Continue();

                case ConsoleKey.Backspace:
                    if (_cursor > 0)
                    {
                        _buffer.Remove(_cursor - 1, 1);
                        _cursor--;
                    }

                    return CliInputStepResult.Continue();

                case ConsoleKey.Delete:
                    if (_cursor < _buffer.Length)
                    {
                        _buffer.Remove(_cursor, 1);
                    }

                    return CliInputStepResult.Continue();
            }
        }

        if (CliKeyMapper.IsPrintableInputChar(keyInfo))
        {
            char ch = keyInfo.KeyChar;
            if (req.Kind == InputRequestKind.OneString)
            {
                ClearSavedTimedFocus();
                string oneStr = ch.ToString();
                return CliInputStepResult.Submit(
                    new InputResponse(req.GenerationId, StringValue: oneStr),
                    echoLabel: oneStr);
            }

            if (req.Kind == InputRequestKind.OneInt)
            {
                if (char.IsAsciiDigit(ch))
                {
                    ClearSavedTimedFocus();
                    long digit = ch - '0';
                    return CliInputStepResult.Submit(
                        new InputResponse(req.GenerationId, IntValue: digit),
                        echoLabel: ch.ToString());
                }

                if (ch == '-' && _buffer.Length == 0)
                {
                    _buffer.Append('-');
                    _cursor = 1;
                    return CliInputStepResult.Continue();
                }

                _statusNotice = "Enter a single digit (0-9).";
                return CliInputStepResult.ValidationError(_statusNotice);
            }

            _buffer.Insert(_cursor, ch);
            _cursor++;
        }

        return CliInputStepResult.Continue();
    }

    private CliInputStepResult TrySubmitBuffer(InputRequest req)
    {
        string raw = _buffer.ToString();
        if (req.Kind == InputRequestKind.IntValue)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                ClearSavedTimedFocus();
                return CliInputStepResult.Submit(new InputResponse(req.GenerationId), echoLabel: string.Empty);
            }

            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
            {
                ClearSavedTimedFocus();
                return CliInputStepResult.Submit(new InputResponse(req.GenerationId, IntValue: val), echoLabel: trimmed);
            }

            _statusNotice = "Please enter a valid integer.";
            return CliInputStepResult.ValidationError(_statusNotice);
        }

        if (req.Kind == InputRequestKind.OneInt)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                ClearSavedTimedFocus();
                return CliInputStepResult.Submit(new InputResponse(req.GenerationId), echoLabel: string.Empty);
            }

            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val) &&
                val is >= 0 and <= 9)
            {
                ClearSavedTimedFocus();
                return CliInputStepResult.Submit(new InputResponse(req.GenerationId, IntValue: val), echoLabel: trimmed);
            }

            _statusNotice = "Enter a single digit (0-9).";
            return CliInputStepResult.ValidationError(_statusNotice);
        }

        if (req.Kind == InputRequestKind.OneString)
        {
            string single = raw.Length > 1 ? raw[..1] : raw;
            ClearSavedTimedFocus();
            return CliInputStepResult.Submit(new InputResponse(req.GenerationId, StringValue: single), echoLabel: single);
        }

        ClearSavedTimedFocus();
        return CliInputStepResult.Submit(new InputResponse(req.GenerationId, StringValue: raw), echoLabel: raw);
    }

    private bool TryGetNavigationDirection(KeyChord chord, out NavigationDirection direction)
    {
        if (EffectiveBindings.MatchesKeyboard(GameAction.NavigateUp, chord))
        {
            direction = NavigationDirection.Up;
            return true;
        }

        if (EffectiveBindings.MatchesKeyboard(GameAction.NavigateDown, chord))
        {
            direction = NavigationDirection.Down;
            return true;
        }

        if (EffectiveBindings.MatchesKeyboard(GameAction.NavigateLeft, chord))
        {
            direction = NavigationDirection.Left;
            return true;
        }

        if (EffectiveBindings.MatchesKeyboard(GameAction.NavigateRight, chord))
        {
            direction = NavigationDirection.Right;
            return true;
        }

        direction = NavigationDirection.Down;
        return false;
    }

    private void MoveButtonFocus(NavigationDirection direction)
    {
        int count = _buttons.Count;
        if (count == 0)
        {
            FocusedButtonIndex = -1;
            return;
        }

        if (FocusedButtonIndex < 0 || FocusedButtonIndex >= count)
        {
            FocusedButtonIndex = direction == NavigationDirection.Up ? FindBottomButtonIndex() : 0;
            Focus = CliFocusMode.ConsoleButton;
            return;
        }

        if (count == 1)
        {
            FocusedButtonIndex = 0;
            return;
        }

        bool wrap = _preferences.FocusWrapAround;
        if (_hasMultiRowBounds && direction is NavigationDirection.Up or NavigationDirection.Down)
        {
            FocusedButtonIndex = MoveVerticalAcrossRows(FocusedButtonIndex, moveDown: direction == NavigationDirection.Down, wrap);
            return;
        }

        int delta = direction is NavigationDirection.Left or NavigationDirection.Up ? -1 : 1;
        int next = FocusedButtonIndex + delta;
        if (wrap)
        {
            next = (next + count) % count;
        }
        else
        {
            next = Math.Clamp(next, 0, count - 1);
        }

        FocusedButtonIndex = next;
    }

    private int MoveVerticalAcrossRows(int currentIndex, bool moveDown, bool wrap)
    {
        int rowIdx = -1;
        for (int r = 0; r < _rowBands.Count; r++)
        {
            if (_rowBands[r].Contains(currentIndex))
            {
                rowIdx = r;
                break;
            }
        }

        if (rowIdx < 0)
        {
            return currentIndex;
        }

        int targetRowIdx = rowIdx + (moveDown ? 1 : -1);
        if (targetRowIdx < 0 || targetRowIdx >= _rowBands.Count)
        {
            if (!wrap)
            {
                return currentIndex;
            }

            targetRowIdx = (targetRowIdx + _rowBands.Count) % _rowBands.Count;
        }

        LogicalRect currBounds = _buttons[currentIndex].Bounds;
        float currCenterX = currBounds.X + (currBounds.Width * 0.5f);

        List<int> targetRow = _rowBands[targetRowIdx];
        int bestIdx = targetRow[0];
        float bestDist = float.PositiveInfinity;
        for (int i = 0; i < targetRow.Count; i++)
        {
            int candIdx = targetRow[i];
            LogicalRect candBounds = _buttons[candIdx].Bounds;
            float candCenterX = candBounds.X + (candBounds.Width * 0.5f);
            float dist = MathF.Abs(candCenterX - currCenterX);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = candIdx;
            }
        }

        return bestIdx;
    }

    private int FindBottomButtonIndex()
    {
        if (_buttons.Count == 0)
        {
            return -1;
        }

        if (_hasMultiRowBounds && _rowBands.Count > 0)
        {
            // Bottom-most row's leftmost button, matching SceneFocusState.FindBottomButton.
            return _rowBands[^1][0];
        }

        return _buttons.Count - 1;
    }

    private void ClearSavedTimedFocus()
    {
        _lastPromptEndedByTimeout = false;
        _lastFocusedButton = null;
        _lastFocusedIndex = -1;
    }

    private static bool IsTimedStringPrompt(InputRequest request) =>
        request.TimeoutMilliseconds.HasValue &&
        request.Kind is InputRequestKind.StringValue or InputRequestKind.OneString;

    private static IReadOnlyList<ButtonDescriptor> BuildNavigableButtons(
        InputRequestKind kind,
        IReadOnlyList<ButtonDescriptor> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        if (kind is InputRequestKind.StringValue or InputRequestKind.OneString)
        {
            return source;
        }

        List<ButtonDescriptor>? filtered = null;
        for (int i = 0; i < source.Count; i++)
        {
            ButtonDescriptor btn = source[i];
            bool validInt = btn.IsIntegerButton || TryParseButtonInt(btn, out _);
            if (!validInt)
            {
                if (filtered is null)
                {
                    filtered = new List<ButtonDescriptor>(source.Count - 1);
                    for (int j = 0; j < i; j++)
                    {
                        filtered.Add(source[j]);
                    }
                }

                continue;
            }

            filtered?.Add(btn);
        }

        return filtered ?? source;
    }

    private static void BuildRowBands(
        IReadOnlyList<ButtonDescriptor> buttons,
        out List<List<int>> rowBands,
        out bool hasMultiRowBounds)
    {
        rowBands = [];
        hasMultiRowBounds = false;
        if (buttons.Count < 2)
        {
            return;
        }

        for (int i = 0; i < buttons.Count; i++)
        {
            LogicalRect b = buttons[i].Bounds;
            if (b.Width <= 0f || b.Height <= 0f)
            {
                return;
            }
        }

        var grouped = new SortedDictionary<int, List<int>>();
        for (int i = 0; i < buttons.Count; i++)
        {
            LogicalRect b = buttons[i].Bounds;
            float centerY = b.Y + (b.Height * 0.5f);
            int band = (int)MathF.Round(centerY / RowBandQuantum);
            if (!grouped.TryGetValue(band, out List<int>? list))
            {
                list = [];
                grouped[band] = list;
            }

            list.Add(i);
        }

        if (grouped.Count < 2)
        {
            return;
        }

        foreach (List<int> row in grouped.Values)
        {
            row.Sort((a, b) =>
            {
                int xCmp = buttons[a].Bounds.X.CompareTo(buttons[b].Bounds.X);
                return xCmp != 0 ? xCmp : a.CompareTo(b);
            });
            rowBands.Add(row);
        }

        hasMultiRowBounds = true;
    }

    private static int? TryFindMatchingButtonIndex(
        IReadOnlyList<ButtonDescriptor> buttons,
        ButtonDescriptor previous,
        int previousIndex)
    {
        if (buttons.Count == 0)
        {
            return null;
        }

        string prevValue = GetCanonicalButtonValue(previous);
        int bestExact = -1;
        int bestExactDist = int.MaxValue;
        int bestValueOnly = -1;
        int bestValueDist = int.MaxValue;

        for (int i = 0; i < buttons.Count; i++)
        {
            ButtonDescriptor cand = buttons[i];
            if (cand.IsIntegerButton != previous.IsIntegerButton)
            {
                continue;
            }

            string candValue = GetCanonicalButtonValue(cand);
            if (!string.Equals(candValue, prevValue, StringComparison.Ordinal))
            {
                continue;
            }

            int dist = previousIndex >= 0 ? Math.Abs(i - previousIndex) : i;
            if (string.Equals(cand.Text, previous.Text, StringComparison.Ordinal))
            {
                if (dist < bestExactDist)
                {
                    bestExactDist = dist;
                    bestExact = i;
                }
            }
            else if (dist < bestValueDist)
            {
                bestValueDist = dist;
                bestValueOnly = i;
            }
        }

        return bestExact >= 0 ? bestExact : (bestValueOnly >= 0 ? bestValueOnly : null);
    }

    private static InputResponse CreateButtonResponse(InputRequest req, ButtonDescriptor btn)
    {
        if (req.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt)
        {
            long intVal = btn.IsIntegerButton
                ? btn.IntValue
                : (TryParseButtonInt(btn, out long parsed) ? parsed : 0L);

            // Allow multi-digit button activation on ONEINPUT/ONEBINPUT when MouseExtended is off
            // so EmueraEngine respects Options.AllowLongInputByMouse instead of truncating to the first digit.
            InputHitTestSlots hit = req.Kind == InputRequestKind.OneInt &&
                                    intVal is < 0 or > 9 &&
                                    !req.MouseExtended
                ? new InputHitTestSlots(false, 0, 0, 0, 0, 0, MouseButton: 1)
                : default;
            return new InputResponse(req.GenerationId, IntValue: intVal, HitTest: hit);
        }

        string strVal = GetCanonicalButtonValue(btn);
        InputHitTestSlots strHit = req.Kind == InputRequestKind.OneString &&
                                   strVal.Length > 1 &&
                                   !req.MouseExtended
            ? new InputHitTestSlots(false, 0, 0, 0, 0, 0, MouseButton: 1)
            : default;
        return new InputResponse(req.GenerationId, StringValue: strVal, HitTest: strHit);
    }

    private static bool TryParseButtonInt(ButtonDescriptor btn, out long value)
    {
        if (btn.IsIntegerButton)
        {
            value = btn.IntValue;
            return true;
        }

        return long.TryParse(btn.StringValue?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static string GetCanonicalButtonValue(ButtonDescriptor btn) =>
        btn.IsIntegerButton
            ? btn.IntValue.ToString(CultureInfo.InvariantCulture)
            : (btn.StringValue ?? string.Empty);

    internal static string SanitizeSingleLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        StringBuilder? sb = null;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsControl(c))
            {
                sb ??= new StringBuilder(text.Length).Append(text, 0, i);
                if (c is '\r' or '\n' or '\t')
                {
                    sb.Append(' ');
                }
            }
            else
            {
                sb?.Append(c);
            }
        }

        return sb is null ? text : sb.ToString();
    }

    internal static int GetDisplayColumns(ReadOnlySpan<char> text)
    {
        int cols = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cols += 2;
                i++;
                continue;
            }

            cols += GetCharDisplayWidth(c);
        }

        return cols;
    }

    private static string TruncateToColumns(string text, int maxCols)
    {
        if (maxCols <= 0 || string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (GetDisplayColumns(text) <= maxCols)
        {
            return text;
        }

        if (maxCols <= 3)
        {
            return new string('.', maxCols);
        }

        int target = maxCols - 3;
        int cols = 0;
        int len = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int charLen = 1;
            int w;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                charLen = 2;
                w = 2;
            }
            else
            {
                w = GetCharDisplayWidth(c);
            }

            if (cols + w > target)
            {
                break;
            }

            cols += w;
            len = i + charLen;
            i += charLen - 1;
        }

        return string.Concat(text.AsSpan(0, len), "...");
    }

    private static void SliceVisibleInputWindow(
        string text,
        int cursor,
        int maxCols,
        out string visible,
        out int visibleCursor)
    {
        cursor = Math.Clamp(cursor, 0, text.Length);
        if (GetDisplayColumns(text) <= maxCols)
        {
            visible = text;
            visibleCursor = cursor;
            return;
        }

        // Scroll left edge forward until the prefix up to cursor fits inside maxCols.
        int start = cursor;
        int cols = 0;
        while (start > 0)
        {
            int prev = start - 1;
            int w;
            if (prev > 0 && char.IsLowSurrogate(text[prev]) && char.IsHighSurrogate(text[prev - 1]))
            {
                prev--;
                w = 2;
            }
            else
            {
                w = GetCharDisplayWidth(text[prev]);
            }

            if (cols + w > maxCols)
            {
                break;
            }

            cols += w;
            start = prev;
        }

        int end = cursor;
        while (end < text.Length)
        {
            int next = end + 1;
            int w;
            if (char.IsHighSurrogate(text[end]) && next < text.Length && char.IsLowSurrogate(text[next]))
            {
                next++;
                w = 2;
            }
            else
            {
                w = GetCharDisplayWidth(text[end]);
            }

            if (cols + w > maxCols)
            {
                break;
            }

            cols += w;
            end = next;
        }

        visible = text[start..end];
        visibleCursor = cursor - start;
    }

    private static int GetCharDisplayWidth(char c)
    {
        if (c == '\0' || char.IsControl(c))
        {
            return 0;
        }

        UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
        if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
        {
            return 0;
        }

        // Common East Asian Wide / Fullwidth ranges (CJK, Kana, Hangul, fullwidth ASCII/punctuation).
        return c switch
        {
            >= '\u1100' and <= '\u115F' => 2,
            >= '\u2E80' and <= '\uA4CF' => 2,
            >= '\uAC00' and <= '\uD7A3' => 2,
            >= '\uF900' and <= '\uFAFF' => 2,
            >= '\uFE10' and <= '\uFE19' => 2,
            >= '\uFE30' and <= '\uFE6F' => 2,
            >= '\uFF00' and <= '\uFF60' => 2,
            >= '\uFFE0' and <= '\uFFE6' => 2,
            _ => 1,
        };
    }
}
