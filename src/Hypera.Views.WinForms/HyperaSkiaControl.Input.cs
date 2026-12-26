using System.Globalization;
using System.Windows.Forms;
using Hypera.Input.Models;
using Hypera.Input.State;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Views.WinForms;

public partial class HyperaSkiaControl
{
    /// <summary>
    /// Submits a line of text (from the host input box or canvas buffer) to the waiting engine.
    /// Returns true if accepted by the engine.
    /// </summary>
    public bool SubmitLineInput(string text)
    {
        if (_engine is not { Status: EngineStepStatus.WaitingInput, PendingInputRequest: { } req } engine)
        {
            return false;
        }

        SubmitResponseForKind(engine, req, text ?? string.Empty);
        bool accepted = engine.Status != EngineStepStatus.WaitingInput ||
                        engine.PendingInputRequest?.GenerationId != req.GenerationId;
        if (accepted)
        {
            _inputBuffer.Clear();
            SyncEngineTextBoxFromBuffer();
            OnUserInputAccepted(allowPump: true);
        }
        else
        {
            Invalidate();
            ContentUpdated?.Invoke(this, EventArgs.Empty);
        }

        return accepted;
    }

    /// <summary>
    /// Submits an immediate single-character or any-key input when the engine is awaiting
    /// <c>ONEINPUT</c>, <c>ONEINPUTS</c>, <c>WAIT</c>, or <c>INPUTMOUSEKEY</c>.
    /// </summary>
    public bool TrySubmitImmediateChar(char keyChar)
    {
        if (_engine is not { Status: EngineStepStatus.WaitingInput, PendingInputRequest: { } req } engine)
        {
            return false;
        }

        if (req.Kind is InputRequestKind.OneInt or InputRequestKind.OneString)
        {
            string single = keyChar.ToString();
            SubmitResponseForKind(engine, req, single);
            bool accepted = engine.Status != EngineStepStatus.WaitingInput ||
                            engine.PendingInputRequest?.GenerationId != req.GenerationId;
            if (accepted)
            {
                _inputBuffer.Clear();
                SyncEngineTextBoxFromBuffer();
                OnUserInputAccepted(allowPump: true);
            }
            else
            {
                ClearHoverState();
                ScrollToBottom();
                PumpEngineSlice(fromUserInput: true);
            }

            return true;
        }

        if (req.Kind is InputRequestKind.AnyKey or InputRequestKind.MouseClick)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: keyChar, StringValue: keyChar.ToString()));
            OnUserInputAccepted(allowPump: true);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Submits a raw key-down event when the engine is awaiting <c>AnyKey</c> or <c>INPUTMOUSEKEY</c>.
    /// </summary>
    public bool TrySubmitImmediateKey(Keys keyCode)
    {
        if (_engine is not { Status: EngineStepStatus.WaitingInput, PendingInputRequest: { } req } engine)
        {
            return false;
        }

        if (req.Kind == InputRequestKind.MouseClick)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: (int)keyCode, StringValue: keyCode.ToString()));
            OnUserInputAccepted(allowPump: true);
            return true;
        }

        if (req.Kind == InputRequestKind.AnyKey)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: keyCode.ToString()));
            OnUserInputAccepted(allowPump: true);
            return true;
        }

        return false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        LogicalPoint pt = MapScreenToLogical(e.X, e.Y, out bool inside);

        if (TryHandleOskMouseMove(pt, inside))
        {
            LogicalPointerMoved?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button));
            return;
        }

        if (_engine is { } engine)
        {
            _isFocusDrivenHover = false;
            UpdateHoverState(engine, pt, inside);
            NotifyControllerPointerMove(pt, inside);
        }

        LogicalPointerMoved?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_isFocusDrivenHover && ClearHoverState())
        {
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_focusOnMouseDown)
        {
            Focus();
        }

        LogicalPoint pt = MapScreenToLogical(e.X, e.Y, out bool inside);
        LogicalPointerDown?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button));

        if (IsCapturingBinding)
        {
            return;
        }

        if (TryHandleOskMouseDown(pt, inside, e.Button))
        {
            return;
        }

        if (_engine is { } engine)
        {
            bool rightDown = e.Button == MouseButtons.Right;
            bool isDirectRightClickPrompt = rightDown && IsDirectRightClickPrompt(engine);
            if (rightDown && !isDirectRightClickPrompt)
            {
                _inputCommandScratch.Clear();
                _inputController.HandlePointerClickGameArea(pt.X, pt.Y, isRightClick: true, BuildPromptSnapshot(engine), _inputCommandScratch);
                _inputCommandScratch.Clear();
                engine.IsMouseSkip = true;
                NotifyInputStateChangedIfNeeded();
            }
            else
            {
                NotifyControllerPointerMove(pt, inside);
            }

            if (_autoSubmitEngineInput)
            {
                if (!TrySubmitPointerToEngine(engine, pt, inside, e.Button, allowPump: true) && rightDown && !isDirectRightClickPrompt)
                {
                    // Right-click held while running/awaiting: immediately accelerate current slice without waiting for next timer tick.
                    PumpEngineSlice(fromUserInput: true);
                }
            }
            else if (rightDown && !isDirectRightClickPrompt)
            {
                PumpEngineSlice(fromUserInput: true);
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right)
        {
            _inputCommandScratch.Clear();
            _inputController.HandlePointerRightButtonUp(_inputCommandScratch);
            ExecuteInputCommands(_inputCommandScratch, allowPump: false, out _);
            if (_engine is { } engine && !_inputController.IsMessageSkipActive)
            {
                engine.IsMouseSkip = false;
            }
        }

        LogicalPoint pt = MapScreenToLogical(e.X, e.Y, out bool inside);
        LogicalPointerUp?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button));
    }

    /// <summary>
    /// Accumulates raw Win32/WinForms mouse wheel delta units (120 per standard notch) and scrolls
    /// by <see cref="InputPreferences.MouseWheelScrollLines"/> per whole notch.
    /// </summary>
    public int HandleMouseWheelDelta(int wheelDelta)
    {
        if (wheelDelta == 0)
        {
            return 0;
        }

        if (_mouseWheelDeltaRemainder != 0 && Math.Sign(_mouseWheelDeltaRemainder) != Math.Sign(wheelDelta))
        {
            _mouseWheelDeltaRemainder = 0;
        }

        long total = (long)_mouseWheelDeltaRemainder + wheelDelta;
        int notches = (int)(total / 120L);
        _mouseWheelDeltaRemainder = (int)(total % 120L);
        if (notches == 0)
        {
            return 0;
        }

        int linesPerNotch = Math.Clamp(
            _inputController.Preferences.MouseWheelScrollLines,
            InputPreferences.MinMouseWheelScrollLines,
            InputPreferences.MaxMouseWheelScrollLines);
        int deltaLines = notches * linesPerNotch;
        ScrollBy(deltaLines);
        return deltaLines;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        LogicalPoint pt = MapScreenToLogical(e.X, e.Y, out bool inside);
        HandleMouseWheelDelta(e.Delta);
        LogicalPointerWheel?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button, e.Delta));
    }

    protected override bool IsInputKey(Keys keyData)
    {
        if (keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.PageUp or Keys.PageDown or Keys.Enter or Keys.Return)
        {
            return true;
        }

        Keys bare = keyData & Keys.KeyCode;
        if ((_inputController.Preferences.KeyboardMode == KeyboardInputMode.Modern || _inputController.Osk.IsOpen) &&
            bare is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.PageUp or Keys.PageDown or Keys.Enter or Keys.Return or Keys.Escape or Keys.Home or Keys.End)
        {
            return true;
        }

        if (keyData == (Keys.Alt | Keys.Left) || keyData == (Keys.Control | Keys.End))
        {
            return true;
        }

        return base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        bool isExtended = _lastKeyDownExtended;
        bool isRepeat = _lastKeyDownRepeat;
        _lastKeyDownExtended = false;
        _lastKeyDownRepeat = false;

        base.OnKeyDown(e);

        if (e.Handled || IsCapturingBinding)
        {
            return;
        }

        if (_isImeComposing || WinFormsKeyMapper.IsImeProcessKey(e.KeyCode))
        {
            return;
        }

        if (WinFormsKeyMapper.TryMapToKeyChord(e, out KeyChord chord, isExtended))
        {
            if (_engine is { } engine)
            {
                SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
            }

            InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);
            _inputCommandScratch.Clear();
            bool consumed = _inputController.HandleKeyDown(
                chord,
                prompt,
                _inputCommandScratch,
                isComposing: false,
                isRepeat: isRepeat);

            if (consumed)
            {
                bool isUnsubscribedGlobalHotkey =
                    HostActionRequested is null &&
                    IsGlobalNonUndoKeyboardChord(chord);

                bool anyDispatched = ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out bool needsRepaint);
                if (needsRepaint)
                {
                    Invalidate();
                }

                NotifyInputStateChangedIfNeeded();
                if (anyDispatched || !isUnsubscribedGlobalHotkey)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
            }
            else
            {
                NotifyInputStateChangedIfNeeded();
            }
        }

        switch (e.KeyCode)
        {
            case Keys.PageUp:
                ScrollBy(5);
                e.Handled = true;
                return;
            case Keys.PageDown:
                ScrollBy(-5);
                e.Handled = true;
                return;
            case Keys.End when e.Control:
                ScrollToBottom();
                e.Handled = true;
                return;
            case Keys.Back when _inputBuffer.Length > 0:
                RemoveLastInputChar();
                SyncEngineTextBoxFromBuffer();
                e.Handled = true;
                return;
            case Keys.Enter:
                string line = _inputBuffer.ToString();
                _inputBuffer.Clear();
                SyncEngineTextBoxFromBuffer();
                SubmitTextOrKeyInput(e.KeyCode, line);
                e.Handled = true;
                return;
        }

        if (_autoSubmitEngineInput && TrySubmitImmediateKey(e.KeyCode))
        {
            KeyInputSubmitted?.Invoke(this, new LogicalKeyInputEventArgs(e.KeyCode, e.KeyCode.ToString()));
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        bool isExtended = _lastKeyUpExtended;
        _lastKeyUpExtended = false;

        base.OnKeyUp(e);

        if (!IsCapturingBinding && WinFormsKeyMapper.TryMapToKeyChord(e, out KeyChord chord, isExtended))
        {
            HandleExternalKeyUp(chord);
        }
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (e.Handled || IsCapturingBinding || _isImeComposing || char.IsControl(e.KeyChar))
        {
            return;
        }

        if (_inputController.Osk.IsOpen)
        {
            CloseOsk(focusInputBox: true);
            e.Handled = true;
            return;
        }

        if (_inputController.Preferences.KeyboardMode == KeyboardInputMode.Modern &&
            _inputController.SceneFocus.Kind == SceneFocusKind.ConsoleButton &&
            _engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest.Kind: InputRequestKind.IntValue or InputRequestKind.OneInt or InputRequestKind.StringValue or InputRequestKind.OneString })
        {
            e.Handled = true;
            return;
        }

        if (_autoSubmitEngineInput && TrySubmitImmediateChar(e.KeyChar))
        {
            KeyInputSubmitted?.Invoke(this, new LogicalKeyInputEventArgs(Keys.None, e.KeyChar.ToString()));
            e.Handled = true;
            return;
        }

        _inputBuffer.Append(e.KeyChar);
        SyncEngineTextBoxFromBuffer();
    }

    private bool IsGlobalNonUndoKeyboardChord(KeyChord chord)
    {
        EffectiveInputBindings effective = _inputController.EffectiveBindings;
        return effective.MatchesKeyboard(GameAction.SaveState, chord) ||
               effective.MatchesKeyboard(GameAction.LoadState, chord) ||
               effective.MatchesKeyboard(GameAction.SaveSlotPrev, chord) ||
               effective.MatchesKeyboard(GameAction.SaveSlotNext, chord) ||
               effective.MatchesKeyboard(GameAction.ToggleFullscreen, chord);
    }

    private void UpdateHoverState(EmueraEngine engine, LogicalPoint pt, bool inside, bool allowInvalidate = true)
    {
        if (inside)
        {
            engine.MouseX = (int)MathF.Floor(pt.X);
            engine.MouseY = (int)MathF.Floor(pt.Y);
        }

        if (!inside || !engine.Options.UseMouse)
        {
            if (ClearHoverState() && allowInvalidate)
            {
                Invalidate();
            }

            return;
        }

        ConsoleScene scene = GetOrCaptureCurrentScene(engine);

        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
            scene,
            pt.X,
            pt.Y,
            engine.Graphics,
            engine.Sprites);

        HtmlButtonContext? nextButton = hit.ActiveButton;
        int? nextCbg = hit.ActiveCbgButton?.ButtonValue;
        string? nextTooltip = hit.TooltipText;

        bool buttonChanged = !ReferenceEquals(_hoveredButton, nextButton) || _hoveredCbgButtonValue != nextCbg;
        bool tooltipTextChanged = !string.Equals(engine.ConsoleBuffer.Tooltip.ActiveText, nextTooltip, StringComparison.Ordinal);
        bool tooltipAnchorMoved = !string.IsNullOrEmpty(nextTooltip) &&
                                  (_animationStopwatch.ElapsedMilliseconds - _lastPaintElapsedMs >= 16) &&
                                  (MathF.Abs(engine.ConsoleBuffer.Tooltip.AnchorX - pt.X) >= 4f ||
                                   MathF.Abs(engine.ConsoleBuffer.Tooltip.AnchorY - pt.Y) >= 4f);
        bool tooltipChanged = tooltipTextChanged || tooltipAnchorMoved;

        _hoveredButton = nextButton;
        _hoveredCbgButtonValue = nextCbg;

        engine.HoveredButtonValue = nextButton is not null
            ? nextButton.StringValue
            : nextCbg.HasValue
                ? nextCbg.Value.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

        if (tooltipTextChanged || tooltipAnchorMoved)
        {
            engine.ConsoleBuffer.Tooltip = engine.ConsoleBuffer.Tooltip with
            {
                ActiveText = nextTooltip,
                AnchorX = pt.X,
                AnchorY = pt.Y,
            };
        }

        bool interactive = hit.HasActiveButton || hit.ActiveCbgButton is not null || hit.HasCbgButtonMapHit || hit.HasSrcMapHit;
        Cursor = interactive ? Cursors.Hand : Cursors.Default;

        if ((buttonChanged || tooltipChanged) && allowInvalidate)
        {
            Invalidate();
        }
    }

    private bool ClearHoverState()
    {
        bool changed = _hoveredButton is not null || _hoveredCbgButtonValue.HasValue;
        _hoveredButton = null;
        _hoveredCbgButtonValue = null;

        if (_engine is not null)
        {
            if (!string.IsNullOrEmpty(_engine.HoveredButtonValue))
            {
                _engine.HoveredButtonValue = string.Empty;
                changed = true;
            }

            if (!string.IsNullOrEmpty(_engine.ConsoleBuffer.Tooltip.ActiveText))
            {
                _engine.ConsoleBuffer.Tooltip = _engine.ConsoleBuffer.Tooltip with { ActiveText = null };
                changed = true;
            }
        }

        if (Cursor != Cursors.Default)
        {
            Cursor = Cursors.Default;
        }

        return changed;
    }

    private void SubmitTextOrKeyInput(Keys keyCode, string text)
    {
        if (_autoSubmitEngineInput)
        {
            SubmitLineInput(text);
        }

        KeyInputSubmitted?.Invoke(this, new LogicalKeyInputEventArgs(keyCode, text));
    }

    private static void SubmitResponseForKind(EmueraEngine engine, InputRequest req, string text)
    {
        if (req.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt)
        {
            if (long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed))
            {
                engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: parsed));
            }
            else
            {
                engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: text));
            }
        }
        else
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: text));
        }
    }

    private static bool IsDirectRightClickPrompt(EmueraEngine engine) =>
        engine.Status == EngineStepStatus.WaitingInput &&
        engine.PendingInputRequest is { } req &&
        (req.Kind == InputRequestKind.MouseClick || req.MouseExtended);

    internal static int MapMouseButtonToEmueraBitflag(MouseButtons button) => button switch
    {
        MouseButtons.Left => InputHitTestSlots.MouseButtonLeft,
        MouseButtons.Right => InputHitTestSlots.MouseButtonRight,
        MouseButtons.Middle => InputHitTestSlots.MouseButtonMiddle,
        MouseButtons.XButton1 => InputHitTestSlots.MouseButtonX1,
        MouseButtons.XButton2 => InputHitTestSlots.MouseButtonX2,
        _ => 0,
    };

    private bool TrySubmitPointerToEngine(EmueraEngine engine, LogicalPoint pt, bool inside, MouseButtons button, bool allowPump = true)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        int mouseBtnCode = MapMouseButtonToEmueraBitflag(button);

        if (mouseBtnCode == 0)
        {
            return false;
        }

        // Allow clicking anywhere on the viewport (including letterbox margins) to advance PRINTW / WAIT / skippable TWAIT.
        if (!inside)
        {
            if (req.Kind == InputRequestKind.AnyKey ||
                (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
            {
                engine.SubmitInput(new InputResponse(
                    req.GenerationId,
                    IsTimeout: req.Kind == InputRequestKind.TimedWait));
                OnUserInputAccepted(allowPump);
                return true;
            }

            return false;
        }

        ConsoleScene scene = GetOrCaptureCurrentScene(engine);

        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
            scene,
            pt.X,
            pt.Y,
            engine.Graphics,
            engine.Sprites);
        InputHitTestSlots hitSlots = hit.ToInputHitTestSlots(mouseBtnCode);

        if (req.Kind == InputRequestKind.MouseClick)
        {
            long? intVal = hit.HasActiveButton && hit.ActiveButton!.IsInteger
                ? hit.ActiveButton.IntValue
                : hit.ActiveCbgButton is { IsButton: true } cbg
                    ? cbg.ButtonValue
                    : null;
            string? strVal = hit.HasActiveButton ? hit.ActiveButton!.StringValue : null;
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: intVal, StringValue: strVal, HitTest: hitSlots));
            return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
        }

        if (req.Kind == InputRequestKind.AnyKey ||
            (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
        {
            engine.SubmitInput(new InputResponse(
                req.GenerationId,
                IsTimeout: req.Kind == InputRequestKind.TimedWait,
                HitTest: hitSlots));
            return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
        }

        bool allowedButton = button == MouseButtons.Left ||
                             (req.MouseExtended && InputHitTestSlots.ToMouseExtendedButtonCode(mouseBtnCode, defaultToLeft: false) != 0);
        if (!allowedButton || !req.AllowMouseHitTest)
        {
            return false;
        }

        if (hit.HasActiveButton && hit.ActiveButton is { } activeBtn)
        {
            InputResponse resp = activeBtn.IsInteger
                ? new InputResponse(req.GenerationId, IntValue: activeBtn.IntValue, StringValue: activeBtn.StringValue, HitTest: hitSlots)
                : new InputResponse(req.GenerationId, StringValue: activeBtn.StringValue, HitTest: hitSlots);
            engine.SubmitInput(resp);
            return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
        }

        if (hit.ActiveCbgButton is { IsButton: true } activeCbg)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: activeCbg.ButtonValue, HitTest: hitSlots));
            return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
        }

        if (hit.HasCbgButtonMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.CbgButtonMapColor, HitTest: hitSlots));
            return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
        }

        if (hit.HasSrcMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.SrcMapColor, HitTest: hitSlots));
            return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
        }

        if (req.ActiveButtons is not null)
        {
            foreach (ButtonDescriptor btn in req.ActiveButtons)
            {
                if (btn.Bounds.Width > 0 && btn.Bounds.Height > 0 && btn.Bounds.Contains(pt.X, pt.Y))
                {
                    InputResponse resp = btn.IsIntegerButton
                        ? new InputResponse(req.GenerationId, IntValue: btn.IntValue, HitTest: hitSlots)
                        : new InputResponse(req.GenerationId, StringValue: btn.StringValue, HitTest: hitSlots);
                    engine.SubmitInput(resp);
                    return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
                }
            }
        }

        if (req.MouseExtended)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, HitTest: hitSlots));
            return FinalizePointerSubmission(engine, req.GenerationId, allowPump);
        }

        return false;
    }

    private bool FinalizePointerSubmission(EmueraEngine engine, long generationId, bool allowPump)
    {
        bool accepted = engine.Status != EngineStepStatus.WaitingInput ||
                        engine.PendingInputRequest?.GenerationId != generationId;
        if (!accepted)
        {
            Invalidate();
            ContentUpdated?.Invoke(this, EventArgs.Empty);
            return false;
        }

        OnUserInputAccepted(allowPump);
        return true;
    }
}
