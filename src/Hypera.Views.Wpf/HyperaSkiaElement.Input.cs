using System.Windows.Input;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Views.Wpf;

public partial class HyperaSkiaElement
{
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        LogicalPoint pt = MapDipToLogical(e.GetPosition(this), out bool inside);
        if (_engine is { } engine && inside)
        {
            engine.MouseX = (int)MathF.Floor(pt.X);
            engine.MouseY = (int)MathF.Floor(pt.Y);
        }

        LogicalPointerMoved?.Invoke(this, new WpfLogicalPointerEventArgs(pt, inside, null));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        LogicalPoint pt = MapDipToLogical(e.GetPosition(this), out bool inside);
        LogicalPointerDown?.Invoke(this, new WpfLogicalPointerEventArgs(pt, inside, e.ChangedButton));

        if (_engine is { } engine)
        {
            bool rightDown = e.ChangedButton == MouseButton.Right;
            if (rightDown)
            {
                engine.IsMouseSkip = true;
            }

            if (AutoSubmitEngineInput)
            {
                if (!TrySubmitPointerToEngine(engine, pt, inside, e.ChangedButton) && rightDown)
                {
                    PumpEngineSlice(fromUserInput: true);
                }
            }
            else if (rightDown)
            {
                PumpEngineSlice(fromUserInput: true);
            }
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_engine is { } engine && e.ChangedButton == MouseButton.Right)
        {
            engine.IsMouseSkip = false;
        }

        LogicalPoint pt = MapDipToLogical(e.GetPosition(this), out bool inside);
        LogicalPointerUp?.Invoke(this, new WpfLogicalPointerEventArgs(pt, inside, e.ChangedButton));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        LogicalPoint pt = MapDipToLogical(e.GetPosition(this), out bool inside);
        int linesPerNotch = Math.Max(1, _engine?.Options.ScrollHeight ?? 1);
        int deltaLines = (e.Delta / 120) * linesPerNotch;
        if (deltaLines != 0)
        {
            ScrollBy(deltaLines);
        }

        LogicalPointerWheel?.Invoke(this, new WpfLogicalPointerEventArgs(pt, inside, null, e.Delta));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        switch (e.Key)
        {
            case Key.PageUp:
                ScrollBy(5);
                e.Handled = true;
                return;
            case Key.PageDown:
                ScrollBy(-5);
                e.Handled = true;
                return;
            case Key.End when Keyboard.Modifiers.HasFlag(ModifierKeys.Control):
                ScrollToBottom();
                e.Handled = true;
                return;
            case Key.Back when _inputBuffer.Length > 0:
                _inputBuffer.Length--;
                e.Handled = true;
                return;
            case Key.Enter:
                string line = _inputBuffer.ToString();
                _inputBuffer.Clear();
                SubmitTextOrKeyInput(e.Key, line);
                e.Handled = true;
                return;
        }

        if (AutoSubmitEngineInput &&
            _engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest: { Kind: InputRequestKind.AnyKey } req } engine)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: e.Key.ToString()));
            KeyInputSubmitted?.Invoke(this, new WpfLogicalKeyInputEventArgs(e.Key, e.Key.ToString()));
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            e.Handled = true;
        }
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        if (AutoSubmitEngineInput &&
            _engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest: { } req } engine &&
            req.Kind is InputRequestKind.OneInt or InputRequestKind.OneString)
        {
            string single = e.Text[..1];
            SubmitResponseForKind(engine, req, single);
            KeyInputSubmitted?.Invoke(this, new WpfLogicalKeyInputEventArgs(Key.None, single));
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            e.Handled = true;
            return;
        }

        _inputBuffer.Append(e.Text);
    }

    private void SubmitTextOrKeyInput(Key key, string text)
    {
        if (AutoSubmitEngineInput && _engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest: { } req } engine)
        {
            SubmitResponseForKind(engine, req, text);
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
        }

        KeyInputSubmitted?.Invoke(this, new WpfLogicalKeyInputEventArgs(key, text));
    }

    private static void SubmitResponseForKind(EmueraEngine engine, InputRequest req, string text)
    {
        if (req.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt)
        {
            if (long.TryParse(text.Trim(), out long parsed))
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

    private bool TrySubmitPointerToEngine(EmueraEngine engine, LogicalPoint pt, bool inside, MouseButton button)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        int mouseBtnCode = button switch
        {
            MouseButton.Left => 1,
            MouseButton.Right => 2,
            MouseButton.Middle => 3,
            _ => 0,
        };

        if (mouseBtnCode == 0)
        {
            return false;
        }

        if (!inside)
        {
            if (req.Kind == InputRequestKind.AnyKey ||
                (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
            {
                engine.SubmitInput(new InputResponse(
                    req.GenerationId,
                    IsTimeout: req.Kind == InputRequestKind.TimedWait));
                ScrollToBottom();
                PumpEngineSlice(fromUserInput: true);
                return true;
            }

            return false;
        }

        ConsoleScene scene = _lastRenderedScene ?? engine.ConsoleBuffer.CaptureScene(elapsedAnimationMs: engine.ElapsedAnimationMs);
        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(scene, pt.X, pt.Y, engine.Graphics, engine.Sprites);
        InputHitTestSlots hitSlots = hit.ToInputHitTestSlots(mouseButton: mouseBtnCode);

        if (req.Kind == InputRequestKind.MouseClick)
        {
            long? intVal = hit.HasActiveButton && hit.ActiveButton!.IsInteger
                ? hit.ActiveButton.IntValue
                : hit.ActiveCbgButton is { IsButton: true } cbg
                    ? cbg.ButtonValue
                    : hit.HasCbgButtonMapHit ? hit.CbgButtonMapColor : null;
            string? strVal = hit.HasActiveButton ? hit.ActiveButton!.StringValue : null;
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: intVal, StringValue: strVal, HitTest: hitSlots));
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
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (button != MouseButton.Left || !req.AllowMouseHitTest)
        {
            return false;
        }

        if (hit.HasActiveButton && hit.ActiveButton is { } activeBtn)
        {
            InputResponse resp = activeBtn.IsInteger
                ? new InputResponse(req.GenerationId, IntValue: activeBtn.IntValue, StringValue: activeBtn.StringValue, HitTest: hitSlots)
                : new InputResponse(req.GenerationId, StringValue: activeBtn.StringValue, HitTest: hitSlots);
            engine.SubmitInput(resp);
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (hit.ActiveCbgButton is { IsButton: true } activeCbg)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: activeCbg.ButtonValue, HitTest: hitSlots));
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (hit.HasCbgButtonMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.CbgButtonMapColor, HitTest: hitSlots));
            ScrollToBottom();
            PumpEngineSlice(fromUserInput: true);
            return true;
        }

        if (hit.HasSrcMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.SrcMapColor, HitTest: hitSlots));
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
                    ScrollToBottom();
                    PumpEngineSlice(fromUserInput: true);
                    return true;
                }
            }
        }

        return false;
    }
}
