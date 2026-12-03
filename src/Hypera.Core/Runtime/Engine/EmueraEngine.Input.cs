using System.Globalization;
using Hypera.Bytecode;
using Hypera.Rendering;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    // -------------------------------------------------------------------------
    // Input Suspension & Validation (INPUT / ONEINPUT / TINPUT / BINPUT / INPUTMOUSEKEY)
    // -------------------------------------------------------------------------

    internal bool BeginScriptWaitInputFromInsn(CallFrame frame, Instruction insn)
    {
        var kind = (InputRequestKind)(insn.Aux & 0xFF);
        var flags = (WaitInputFlags)(insn.Aux & 0xFF00);
        if (IsSkipDisplay && kind == InputRequestKind.AnyKey && (flags & WaitInputFlags.CanSkipWithMessageSkip) != 0)
        {
            return false;
        }

        bool hasDef = (flags & WaitInputFlags.HasDefault) != 0;
        bool hasTimeout = (flags & WaitInputFlags.HasTimeout) != 0;
        bool hasTimeoutMsg = (flags & WaitInputFlags.HasTimeoutMessage) != 0;

        long defInt = hasDef && kind is InputRequestKind.IntValue or InputRequestKind.OneInt && insn.B < frame.IntRegisters.Length
            ? frame.IntRegisters[insn.B]
            : 0L;
        string defStr = hasDef && kind is InputRequestKind.StringValue or InputRequestKind.OneString && insn.B < frame.StrRegisters.Length
            ? frame.StrRegisters[insn.B]
            : string.Empty;
        long? timeoutMs = hasTimeout
            ? (insn.C < frame.IntRegisters.Length && frame.IntRegisters[insn.C] > 0 ? frame.IntRegisters[insn.C] : insn.Immediate > 0 ? insn.Immediate : null)
            : null;
        string? timeoutMsg = hasTimeoutMsg && insn.D < frame.StrRegisters.Length ? frame.StrRegisters[insn.D] : null;
        int? targetReg = insn.A < frame.IntRegisters.Length || insn.A < frame.StrRegisters.Length ? insn.A : null;

        return IssueScriptInput(kind, flags, hasDef, defInt, defStr, timeoutMs, timeoutMsg, targetReg);
    }

    internal bool IssueAnyKeyWait(bool canSkipWithMessageSkip = true, bool flushPendingLine = true) =>
        IssueScriptInput(
            InputRequestKind.AnyKey,
            canSkipWithMessageSkip ? WaitInputFlags.CanSkipWithMessageSkip : WaitInputFlags.None,
            flushPendingLine: flushPendingLine);

    internal bool IssueTimedWait(long durationMs, bool forceNoSkip)
    {
        if (IsSkipDisplay && !forceNoSkip)
        {
            return false;
        }

        WaitInputFlags flags = WaitInputFlags.HasTimeout |
                               (forceNoSkip ? WaitInputFlags.None : WaitInputFlags.CanSkipWithMessageSkip);
        return IssueScriptInput(InputRequestKind.TimedWait, flags, timeoutMs: Math.Max(0L, durationMs));
    }

    internal void IssueSystemInputRequest(InputRequestKind kind)
    {
        // Match EmueraConsole.callEmueraProgram: PrintFlush(false) commits any non-empty pending line before pausing.
        FlushPendingLine();
        _inputGeneration++;
        _pendingScriptInputMeta = null;
        PendingInputRequest = new InputRequest(
            _inputGeneration,
            kind,
            AllowMouseHitTest: Options.UseMouse,
            ActiveButtons: SnapshotActiveButtonsForGeneration());
        Status = EngineStepStatus.WaitingInput;
        NotifyRedrawFlush();
        EmitSnapshotInternal(DisplayFrameReason.WaitingInput);
    }

    internal bool IssueScriptInput(
        InputRequestKind kind,
        WaitInputFlags flags,
        bool hasDef = false,
        long defInt = 0L,
        string defStr = "",
        long? timeoutMs = null,
        string? timeoutMsg = null,
        int? targetReg = null,
        bool displayTime = false,
        bool flushPendingLine = true,
        bool noFocus = false,
        bool mouseExtended = false,
        bool skipWithDefault = false)
    {
        SystemFlow.NotifyWaitOccurredInScript();

        // Match EmueraConsole.callEmueraProgram: PrintFlush(false) commits any non-empty pending line
        // whenever execution pauses for WAIT / TWAIT / INPUT* / BINPUT* / ONEINPUT* / TINPUT* / INPUTMOUSEKEY
        // (except PRINT*N / NoNewLineWait, which explicitly holds the pending line open across the wait).
        if (flushPendingLine)
        {
            FlushPendingLine();
        }

        // EM+EE skip-with-default fast path (TINPUT* arg 6 / INPUT*, ONEINPUT*, BINPUT* arg 3).
        // Must run BEFORE SnapshotActiveButtonsForGeneration, BINPUT scanning, countdown rendering,
        // generation increment, or PendingInputRequest allocation.
        if (skipWithDefault &&
            (IsSkipDisplay || IsMessageSkip || IsMouseSkip) &&
            kind is InputRequestKind.IntValue or InputRequestKind.OneInt or InputRequestKind.StringValue or InputRequestKind.OneString)
        {
            ApplySkipDefaultScriptInput(kind, defInt, defStr, mouseExtended, targetReg);
            return false;
        }

        IReadOnlyList<ButtonDescriptor> activeButtons = SnapshotActiveButtonsForGeneration();

        // BINPUT / BINPUTS / ONEBINPUT / ONEBINPUTS active button inventory check!
        if ((flags & WaitInputFlags.ButtonInventoryOnly) != 0)
        {
            bool requireIntButtons = kind is InputRequestKind.IntValue or InputRequestKind.OneInt;
            var matchingButtons = new List<ButtonDescriptor>(activeButtons.Count);
            foreach (ButtonDescriptor btn in activeButtons)
            {
                if (!requireIntButtons || btn.IsIntegerButton)
                {
                    matchingButtons.Add(btn);
                }
            }

            if (matchingButtons.Count == 0)
            {
                if (!hasDef)
                {
                    throw new InvalidOperationException("BINPUT/ONEBINPUT executed when zero matching active buttons exist in the current generation.");
                }

                if (FastVariables is not null)
                {
                    if (requireIntButtons) FastVariables.Result = defInt;
                    else FastVariables.Results = defStr;
                }

                return false;
            }

            activeButtons = matchingButtons;
        }

        // FLOWINPUT / FLOWINPUTS auto-feed handling
        if (kind is InputRequestKind.IntValue or InputRequestKind.OneInt && FlowInputEnabled)
        {
            if (FastVariables is not null)
            {
                FastVariables.Result = FlowInputDefaultInt;
            }

            if (targetReg.HasValue && _callStack.Count > 0 && targetReg.Value < _callStack[^1].IntRegisters.Length)
            {
                _callStack[^1].IntRegisters[targetReg.Value] = FlowInputDefaultInt;
            }

            return false;
        }

        if (kind is InputRequestKind.StringValue or InputRequestKind.OneString && FlowInputStringEnabled)
        {
            if (FastVariables is not null)
            {
                FastVariables.Results = FlowInputDefaultStr;
            }

            if (targetReg.HasValue && _callStack.Count > 0 && targetReg.Value < _callStack[^1].StrRegisters.Length)
            {
                _callStack[^1].StrRegisters[targetReg.Value] = FlowInputDefaultStr;
            }

            return false;
        }

        if (displayTime && timeoutMs is long tMs && !IsSkipDisplay)
        {
            long tenths = Math.Max(0L, tMs) / 100L;
            PrintSingleLine(string.Create(CultureInfo.InvariantCulture, $"残り {tenths / 10.0:0.0}"));
        }

        _inputGeneration++;
        _pendingScriptInputMeta = new PendingScriptInputMeta(
            kind,
            flags,
            hasDef,
            defInt,
            defStr ?? string.Empty,
            targetReg,
            timeoutMsg,
            displayTime,
            noFocus,
            mouseExtended,
            skipWithDefault);
        PendingInputRequest = new InputRequest(
            _inputGeneration,
            kind,
            TimeoutMilliseconds: timeoutMs,
            TimeoutMessage: timeoutMsg,
            AllowMouseHitTest: Options.UseMouse && (flags & WaitInputFlags.DisableMouseHitTest) == 0,
            ActiveButtons: activeButtons,
            CanSkipWithMessageSkip: (flags & WaitInputFlags.CanSkipWithMessageSkip) != 0,
            DisplayTime: displayTime,
            NoFocus: noFocus,
            MouseExtended: mouseExtended,
            SkipWithDefault: skipWithDefault);
        Status = EngineStepStatus.WaitingInput;
        NotifyRedrawFlush();
        EmitSnapshotInternal(DisplayFrameReason.WaitingInput);
        return true;
    }

    private bool TryProcessScriptInput(InputResponse response, PendingScriptInputMeta meta)
    {
        if (response.HitTest.LogicalX != 0 || response.HitTest.LogicalY != 0 || response.HitTest.MouseButton != 0 || response.HitTest.HasHitColor)
        {
            MouseX = response.HitTest.LogicalX;
            MouseY = response.HitTest.LogicalY;
        }

        if (FastVariables is null && Variables is null)
        {
            return true;
        }

        VariableStore? vars = FastVariables;

        // 1. Primitive INPUTMOUSEKEY: populates RESULT:0..6 + RESULTS
        if ((meta.Flags & WaitInputFlags.PrimitiveMouseKey) != 0 || meta.Kind == InputRequestKind.MouseClick)
        {
            if (vars is not null)
            {
                Span<long> res = vars.ResultSpan;
                res[..Math.Min(7, res.Length)].Clear();
                if (response.IsTimeout)
                {
                    res[0] = 4L;
                    vars.Results = string.Empty;
                }
                else if (response.HitTest.MouseButton != 0 || response.HitTest.HasHitColor)
                {
                    res[0] = 1L;
                    res[1] = response.HitTest.MouseButton != 0 ? response.HitTest.MouseButton : 1L;
                    res[2] = response.HitTest.LogicalX;
                    res[3] = response.HitTest.LogicalY;
                    res[4] = response.HitTest.HasHitColor ? response.HitTest.Result3PrimaryColor : 0L;
                    res[5] = response.IntValue ?? 0L;
                    res[6] = response.HitTest.Result6HoverOrAuxColor;
                    vars.Results = response.StringValue ?? string.Empty;
                }
                else
                {
                    res[0] = 3L;
                    res[1] = response.IntValue ?? (response.StringValue is { Length: > 0 } s ? s[0] : 0L);
                    vars.Results = response.StringValue ?? string.Empty;
                }
            }

            return true;
        }

        if (meta.Kind is InputRequestKind.AnyKey or InputRequestKind.TimedWait)
        {
            return true;
        }

        bool isMouseInput = response.HitTest.MouseButton != 0 || response.HitTest.HasHitColor;
        bool isMouseExtendedClick = meta.MouseExtended && !response.IsTimeout && isMouseInput;
        bool isOneInput = meta.Kind is InputRequestKind.OneInt or InputRequestKind.OneString;
        bool isIntInput = meta.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt;
        bool isButtonOnly = (meta.Flags & WaitInputFlags.ButtonInventoryOnly) != 0;

        if (isIntInput)
        {
            long resolvedInt;
            if (response.IsTimeout)
            {
                resolvedInt = meta.DefaultInt;
            }
            else if (TryExtractIntInput(response, isOneInput, isMouseInput, Options.AllowLongInputByMouse, Options.LanguageCodePage, out long parsed))
            {
                resolvedInt = parsed;
            }
            else if (meta.HasDefault && ((string.IsNullOrEmpty(response.StringValue) && response.IntValue is null) || (isMouseExtendedClick && !isButtonOnly)))
            {
                resolvedInt = meta.DefaultInt;
            }
            else
            {
                return false; // Reject invalid non-integer input; stay suspended in WaitingInput!
            }

            if (isButtonOnly && !response.IsTimeout && !MatchesActiveIntButton(resolvedInt))
            {
                return false; // BINPUT / ONEBINPUT rejects values not in active button inventory!
            }

            WriteResultSlot(0, resolvedInt);
            if (isMouseExtendedClick)
            {
                ApplyMouseExtendedSlots(response.HitTest, ExtractClickedButtonValue(response));
            }

            if (meta.TargetRegister is int dstIntReg && _callStack.Count > 0 && dstIntReg < _callStack[^1].IntRegisters.Length)
            {
                _callStack[^1].IntRegisters[dstIntReg] = resolvedInt;
            }

            ApplyTimedInputDisplayUpdate(meta, response.IsTimeout, resolvedInt.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        else
        {
            if (isMouseExtendedClick)
            {
                string clickedButtonStr = ExtractClickedButtonValue(response);
                if (isButtonOnly && !MatchesActiveStrButton(clickedButtonStr))
                {
                    return false; // BINPUTS / ONEBINPUTS rejects clicks not in active button inventory!
                }

                WriteResultsSlot(0, string.Empty);
                ApplyMouseExtendedSlots(response.HitTest, clickedButtonStr);

                if (meta.TargetRegister is int dstExtStrReg && _callStack.Count > 0 && dstExtStrReg < _callStack[^1].StrRegisters.Length)
                {
                    _callStack[^1].StrRegisters[dstExtStrReg] = string.Empty;
                }

                ApplyTimedInputDisplayUpdate(meta, isTimeout: false, string.Empty);
                return true;
            }

            string resolvedStr;
            if (response.IsTimeout)
            {
                resolvedStr = meta.DefaultStr;
            }
            else
            {
                string raw = response.StringValue ?? (response.IntValue.HasValue ? response.IntValue.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);
                if (raw.Length == 0 && meta.HasDefault)
                {
                    resolvedStr = meta.DefaultStr;
                }
                else if (isOneInput && raw.Length > 1 && !(isMouseInput && Options.AllowLongInputByMouse))
                {
                    resolvedStr = raw[..1];
                }
                else
                {
                    resolvedStr = raw;
                }
            }

            if (isButtonOnly && !response.IsTimeout && !MatchesActiveStrButton(resolvedStr))
            {
                return false; // BINPUTS / ONEBINPUTS rejects strings not in active button inventory!
            }

            if ((meta.Flags & WaitInputFlags.AnyValue) != 0 && vars is not null && EastAsianStringOps.IsNumeric(resolvedStr))
            {
                vars.Result = EastAsianStringOps.ParseEmueraInt(resolvedStr, Options.LanguageCodePage);
            }

            WriteResultsSlot(0, resolvedStr);

            if (meta.TargetRegister is int dstStrReg && _callStack.Count > 0 && dstStrReg < _callStack[^1].StrRegisters.Length)
            {
                _callStack[^1].StrRegisters[dstStrReg] = resolvedStr;
            }

            ApplyTimedInputDisplayUpdate(meta, response.IsTimeout, resolvedStr);
            return true;
        }
    }

    private void ApplySkipDefaultScriptInput(
        InputRequestKind kind,
        long defInt,
        string defStr,
        bool mouseExtended,
        int? targetReg)
    {
        bool isIntInput = kind is InputRequestKind.IntValue or InputRequestKind.OneInt;
        int targetSlotIndex = mouseExtended ? 1 : 0;

        if (FastVariables is not null)
        {
            FastVariables.LastInputWasTimeout = false;
        }

        if (isIntInput)
        {
            WriteResultSlot(targetSlotIndex, defInt);
            if (targetReg is int dstIntReg && _callStack.Count > 0 && dstIntReg < _callStack[^1].IntRegisters.Length)
            {
                _callStack[^1].IntRegisters[dstIntReg] = defInt;
            }
        }
        else
        {
            string normalizedDef = defStr ?? string.Empty;
            WriteResultsSlot(targetSlotIndex, normalizedDef);
            if (targetReg is int dstStrReg && _callStack.Count > 0 && dstStrReg < _callStack[^1].StrRegisters.Length)
            {
                _callStack[^1].StrRegisters[dstStrReg] = normalizedDef;
            }
        }
    }

    private void ApplyMouseExtendedSlots(InputHitTestSlots hitTest, string clickedButtonValue)
    {
        long mouseBtn = hitTest.MouseButton != 0 ? hitTest.MouseButton : 1L;
        long modifierBits = hitTest.ModifierKeyBits & InputHitTestSlots.ModifierKeyMask;
        WriteResultSlot(1, mouseBtn);
        WriteResultSlot(2, modifierBits);
        WriteResultsSlot(1, clickedButtonValue);
    }

    private static string ExtractClickedButtonValue(InputResponse response) =>
        response.StringValue ?? (response.IntValue.HasValue ? response.IntValue.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);

    private void WriteResultSlot(int index, long value)
    {
        if (FastVariables is not null)
        {
            Span<long> res = FastVariables.ResultSpan;
            if ((uint)index < (uint)res.Length)
            {
                res[index] = value;
            }
        }
        else if (Variables is not null && Variables.TryResolveSlot("RESULT", out int rSlot))
        {
            Variables.SetInt(rSlot, value, [index]);
        }
    }

    private void WriteResultsSlot(int index, string value)
    {
        string normalized = value ?? string.Empty;
        if (FastVariables is not null)
        {
            Span<string> ress = FastVariables.ResultsSpan;
            if ((uint)index < (uint)ress.Length)
            {
                ress[index] = normalized;
            }
        }
        else if (Variables is not null && Variables.TryResolveSlot("RESULTS", out int rsSlot))
        {
            Variables.SetStr(rsSlot, normalized, [index]);
        }
    }

    /// <summary>
    /// Updates the live countdown line for <c>TINPUT</c> / <c>TINPUTS</c> when <c>DisplayTime</c> is enabled.
    /// </summary>
    public bool UpdateTimedInputCountdown(long remainingMs)
    {
        if (Status != EngineStepStatus.WaitingInput || _pendingScriptInputMeta is not { DisplayTime: true } || IsSkipDisplay)
        {
            return false;
        }

        long tenths = Math.Max(0L, remainingMs) / 100L;
        string text = string.Create(CultureInfo.InvariantCulture, $"残り {tenths / 10.0:0.0}");
        if (string.Equals(ConsoleBuffer.LastCommittedPlainText, text, StringComparison.Ordinal))
        {
            return false;
        }

        ConsoleBuffer.ClearLine(1);
        SyncLineCount();
        PrintSingleLine(text);
        return true;
    }

    private void ApplyTimedInputDisplayUpdate(PendingScriptInputMeta meta, bool isTimeout, string submittedText)
    {
        if (IsSkipDisplay)
        {
            return;
        }

        if (isTimeout)
        {
            if (meta.DisplayTime)
            {
                ConsoleBuffer.ClearLine(1);
                SyncLineCount();
                PrintSingleLine(meta.TimeoutMessage ?? string.Empty);
            }
            else if (meta.TimeoutMessage is not null)
            {
                // Match EmueraConsole.endTimer(): non-null TimeUpMes (including "") prints a single logical line
                // so idioms like "TINPUT 1,0,0,\"\"" + "CLEARLINE 1" (@BREAK_BUTTON) clear only the timeout line.
                PrintSingleLine(meta.TimeoutMessage);
            }
        }
        else if (meta.DisplayTime)
        {
            ConsoleBuffer.ClearLine(1);
            SyncLineCount();
            PrintSingleLine(submittedText);
        }
    }

    private static bool TryExtractIntInput(
        InputResponse response,
        bool isOneInput,
        bool isMouseInput,
        bool allowLongByMouse,
        int codePage,
        out long value)
    {
        bool allowMultiDigit = !isOneInput || (isMouseInput && allowLongByMouse);
        if (response.IntValue is long directInt)
        {
            if (allowMultiDigit || directInt is >= 0 and <= 9)
            {
                value = directInt;
                return true;
            }

            string digits = directInt.ToString(CultureInfo.InvariantCulture);
            if (digits.Length > 0 && char.IsAsciiDigit(digits[0]))
            {
                value = digits[0] - '0';
                return true;
            }

            value = 0L;
            return false;
        }

        if (!string.IsNullOrEmpty(response.StringValue))
        {
            string s = response.StringValue.Trim();
            if (!allowMultiDigit)
            {
                if (s.Length > 0 && char.IsAsciiDigit(s[0]))
                {
                    value = s[0] - '0';
                    return true;
                }

                value = 0L;
                return false;
            }

            if (EastAsianStringOps.IsNumeric(s))
            {
                value = EastAsianStringOps.ParseEmueraInt(s, codePage);
                return true;
            }
        }

        value = 0L;
        return false;
    }

    private bool MatchesActiveIntButton(long candidate)
    {
        IReadOnlyList<ButtonDescriptor>? buttons = PendingInputRequest?.ActiveButtons;
        if (buttons is null)
        {
            return false;
        }

        for (int i = 0; i < buttons.Count; i++)
        {
            if (buttons[i].IsIntegerButton && buttons[i].IntValue == candidate)
            {
                return true;
            }
        }

        return false;
    }

    private bool MatchesActiveStrButton(string candidate)
    {
        IReadOnlyList<ButtonDescriptor>? buttons = PendingInputRequest?.ActiveButtons;
        if (buttons is null)
        {
            return false;
        }

        for (int i = 0; i < buttons.Count; i++)
        {
            ButtonDescriptor b = buttons[i];
            string bStr = b.StringValue ?? (b.IsIntegerButton ? b.IntValue.ToString(CultureInfo.InvariantCulture) : string.Empty);
            if (string.Equals(bStr, candidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyHitTestColorSlots(VariableStore vars, InputHitTestSlots hit)
    {
        if (!hit.HasHitColor)
        {
            return;
        }

        Span<long> res = vars.ResultSpan;
        if (res.Length > 6)
        {
            res[3] = hit.Result3PrimaryColor;
            res[4] = hit.Result4SecondaryColor;
            res[6] = hit.Result6HoverOrAuxColor;
        }
    }

    internal void AdvanceButtonGeneration()
    {
        _buttonGeneration++;
        _currentCycleButtons.Clear();
        ConsoleBuffer.AdvanceButtonGeneration();
    }

    private IReadOnlyList<ButtonDescriptor> SnapshotActiveButtonsForGeneration()
    {
        ConsoleBuffer.FlushPendingAutoButtons();
        return _currentCycleButtons.Count == 0 ? [] : [.. _currentCycleButtons];
    }
}
