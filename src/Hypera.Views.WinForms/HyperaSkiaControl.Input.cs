using System.Globalization;
using System.Windows.Forms;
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
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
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
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (req.Kind is InputRequestKind.AnyKey or InputRequestKind.MouseClick)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: keyChar, StringValue: keyChar.ToString()));
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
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
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (req.Kind == InputRequestKind.AnyKey)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: keyCode.ToString()));
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        return false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        LogicalPoint pt = MapScreenToLogical(e.X, e.Y, out bool inside);
        if (_engine is { } engine)
        {
            UpdateHoverState(engine, pt, inside);
        }

        LogicalPointerMoved?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (ClearHoverState())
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

        if (_engine is { } engine)
        {
            bool rightDown = e.Button == MouseButtons.Right;
            if (rightDown)
            {
                engine.IsMouseSkip = true;
            }

            if (_autoSubmitEngineInput)
            {
                if (!TrySubmitPointerToEngine(engine, pt, inside, e.Button) && rightDown)
                {
                    // Right-click held while running/awaiting: immediately accelerate current slice without waiting for next timer tick.
                    PumpEngineSlice(fromUserInput: true);
                }
            }
            else if (rightDown)
            {
                PumpEngineSlice(fromUserInput: true);
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_engine is { } engine && e.Button == MouseButtons.Right)
        {
            engine.IsMouseSkip = false;
        }

        LogicalPoint pt = MapScreenToLogical(e.X, e.Y, out bool inside);
        LogicalPointerUp?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button));
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        LogicalPoint pt = MapScreenToLogical(e.X, e.Y, out bool inside);
        int linesPerNotch = Math.Max(1, _engine?.Options.ScrollHeight ?? 1);
        int deltaLines = (e.Delta / 120) * linesPerNotch;
        if (deltaLines != 0)
        {
            ScrollBy(deltaLines);
        }

        LogicalPointerWheel?.Invoke(this, new LogicalPointerEventArgs(pt, inside, e.Button, e.Delta));
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.PageUp or Keys.PageDown or Keys.Enter or Keys.Return
            || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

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
                _inputBuffer.Length--;
                e.Handled = true;
                return;
            case Keys.Enter:
                string line = _inputBuffer.ToString();
                _inputBuffer.Clear();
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

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (char.IsControl(e.KeyChar))
        {
            return;
        }

        if (_autoSubmitEngineInput && TrySubmitImmediateChar(e.KeyChar))
        {
            KeyInputSubmitted?.Invoke(this, new LogicalKeyInputEventArgs(Keys.None, e.KeyChar.ToString()));
            e.Handled = true;
            return;
        }

        _inputBuffer.Append(e.KeyChar);
    }

    private void UpdateHoverState(EmueraEngine engine, LogicalPoint pt, bool inside)
    {
        if (inside)
        {
            engine.MouseX = (int)MathF.Floor(pt.X);
            engine.MouseY = (int)MathF.Floor(pt.Y);
        }

        if (!inside || !engine.Options.UseMouse)
        {
            if (ClearHoverState())
            {
                Invalidate();
            }

            return;
        }

        ConsoleScene scene = _lastRenderedScene ?? engine.ConsoleBuffer.CaptureScene(
            hoveredCbgButtonValue: _hoveredCbgButtonValue,
            hoveredButton: _hoveredButton,
            elapsedAnimationMs: engine.ElapsedAnimationMs);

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

        if (buttonChanged || tooltipChanged)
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

    private bool TrySubmitPointerToEngine(EmueraEngine engine, LogicalPoint pt, bool inside, MouseButtons button)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        int mouseBtnCode = button switch
        {
            MouseButtons.Left => 1,
            MouseButtons.Right => 2,
            MouseButtons.Middle => 3,
            _ => 0,
        };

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
                ClearHoverState();
                ScrollToBottom();
                PumpEngineSlice(fromUserInput: true);
                return true;
            }

            return false;
        }

        ConsoleScene scene = _lastRenderedScene ?? engine.ConsoleBuffer.CaptureScene(
            hoveredCbgButtonValue: _hoveredCbgButtonValue,
            hoveredButton: _hoveredButton,
            elapsedAnimationMs: engine.ElapsedAnimationMs);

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
                : hit.HasCbgButtonMapHit ? hit.CbgButtonMapColor : null;
            string? strVal = hit.HasActiveButton ? hit.ActiveButton!.StringValue : null;
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: intVal, StringValue: strVal, HitTest: hitSlots));
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (req.Kind == InputRequestKind.AnyKey ||
            (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
        {
            engine.SubmitInput(new InputResponse(
                req.GenerationId,
                IsTimeout: req.Kind == InputRequestKind.TimedWait,
                HitTest: hitSlots));
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (button != MouseButtons.Left || !req.AllowMouseHitTest)
        {
            return false;
        }

        if (hit.HasActiveButton && hit.ActiveButton is { } activeBtn)
        {
            InputResponse resp = activeBtn.IsInteger
                ? new InputResponse(req.GenerationId, IntValue: activeBtn.IntValue, StringValue: activeBtn.StringValue, HitTest: hitSlots)
                : new InputResponse(req.GenerationId, StringValue: activeBtn.StringValue, HitTest: hitSlots);
            engine.SubmitInput(resp);
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (hit.HasCbgButtonMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.CbgButtonMapColor, HitTest: hitSlots));
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (hit.HasSrcMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.SrcMapColor, HitTest: hitSlots));
            ClearHoverState();
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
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
                    ClearHoverState();
                    ScrollToBottom();
                    PumpEngineSlice(fromUserInput: true);
                    return true;
                }
            }
        }

        return false;
    }
}
