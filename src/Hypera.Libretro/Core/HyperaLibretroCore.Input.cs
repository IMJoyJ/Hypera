using System.Globalization;
using System.Text;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Input.State;
using Hypera.Libretro.Input;
using Hypera.Libretro.Native;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Libretro.Core;

public sealed partial class HyperaLibretroCore
{
    private const float AnalogDeadzone = AnalogStickMath.DefaultDeadzone;
    private const float PointerAxisScale = 32767f;

    private bool ProcessAllInputs(EmueraEngine engine)
    {
        bool submitted = false;
        LibretroInputFrame input = LibretroInputFrame.Poll(_host);

        // 1. Drain asynchronous UTF-32 keyboard callback events first.
        while (_pendingKeyEvents.TryDequeue(out KeyEventItem keyEvt))
        {
            if (HandleKeyboardEvent(engine, keyEvt))
            {
                submitted = true;
            }
        }

        // 2. Determine edge triggers for RetroPad buttons.
        uint joy = input.JoypadBits;
        uint pressed = joy & ~_prevJoypadBits;
        _prevJoypadBits = joy;

        bool IsJustPressed(uint id) => (pressed & (1u << (int)id)) != 0;
        bool IsHeld(uint id) => (joy & (1u << (int)id)) != 0;

        // Hold R1/R2 for fast-forward message skip (unless OSK is open).
        _gamepadSkipHeld = !_osk.IsOpen && (IsHeld(LibretroAbi.JoypadR) || IsHeld(LibretroAbi.JoypadR2));

        // Maintain B-button right-click hold-to-skip state; clear when released or when an overlay opens.
        if (!IsHeld(LibretroAbi.JoypadB))
        {
            _bButtonSkipHeld = false;
            _bConsumedByCancel = false;
        }
        else if (_osk.IsOpen || _options.BButton != BButtonBehavior.RightClick)
        {
            _bButtonSkipHeld = false;
        }

        // 3. Mouse wheel & discrete right/middle mouse buttons.
        if (input.MouseWheelUp > 0)
        {
            ScrollBy(engine, input.MouseWheelUp * _options.ScrollLinesPerStep);
        }

        if (input.MouseWheelDown > 0)
        {
            ScrollBy(engine, -input.MouseWheelDown * _options.ScrollLinesPerStep);
        }

        bool mouseRightJustPressed = input.MouseRight && !_prevMouseRight;
        bool isDirectRightClickPrompt = engine.Status == EngineStepStatus.WaitingInput &&
                                        engine.PendingInputRequest is { } pendingRightReq &&
                                        (pendingRightReq.Kind == InputRequestKind.MouseClick || pendingRightReq.MouseExtended);
        _rightButtonSkipHeld = !_osk.IsOpen && input.MouseRight && !isDirectRightClickPrompt;
        _prevMouseRight = input.MouseRight;

        bool mouseMiddleJustPressed = input.MouseMiddle && !_prevMouseMiddle;
        _prevMouseMiddle = input.MouseMiddle;
        _prevMouseLeft = input.MouseLeft;

        // 4. Toggle OSK via Select (suppressed for opening on button-only BINPUT* prompts).
        if (IsJustPressed(LibretroAbi.JoypadSelect))
        {
            if (_osk.IsOpen)
            {
                _osk.Close();
                _visualDirty = true;
            }
            else if (!(engine.Status == EngineStepStatus.WaitingInput && engine.PendingInputRequest is { IsButtonOnly: true }))
            {
                _osk.Open(SelectPreferredOskTab(engine.PendingInputRequest));
                _visualDirty = true;
            }
        }

        // 5. Absolute pointer / touchscreen input.
        if (HandlePointerInput(engine, input, mouseRightJustPressed, mouseMiddleJustPressed))
        {
            submitted = true;
        }

        // 6. If OSK is open, route D-pad & face buttons directly to OSK.
        if (_osk.IsOpen)
        {
            _scrollRepeater.Reset();
            ResetRightStickScroll();
            if (HandleOskGamepadInput(engine, IsHeld, IsJustPressed))
            {
                submitted = true;
            }

            return submitted;
        }

        // 7. Scrollback via L1 / L2 and right analog stick Y.
        bool scrollUpTick = _scrollRepeater.Update(0, IsHeld(LibretroAbi.JoypadL), FrameDurationMs);
        bool scrollDownTick = _scrollRepeater.Update(1, IsHeld(LibretroAbi.JoypadL2), FrameDurationMs);
        if (scrollUpTick)
        {
            ScrollBy(engine, _options.ScrollLinesPerStep);
        }

        if (scrollDownTick)
        {
            ScrollBy(engine, -_options.ScrollLinesPerStep);
        }

        // NormalizeInt16Axis applies a single quadratic deadzone curve (no double-squaring).
        // libretro RETRO_DEVICE_INDEX_ANALOG_RIGHT / RETRO_DEVICE_ID_ANALOG_Y polarity:
        // UP (negative Y) -> positive ScrollOffsetLines (older backlog), DOWN (positive Y) -> negative (toward bottom).
        float rightY = AnalogStickMath.NormalizeInt16Axis(input.RightStickY, AnalogDeadzone, quadraticCurve: true);
        if (rightY != 0f)
        {
            int scrollSign = rightY < 0f ? 1 : -1;
            float deltaLines = (float)(-rightY * InteractiveInputController.RightStickMaxLinesPerSecond * (FrameDurationMs / 1000.0));
            if (scrollSign != _rightStickLastSign)
            {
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
                ScrollBy(engine, wholeLines);
            }
        }
        else
        {
            ResetRightStickScroll();
        }

        // 8. Left analog stick -> seamless virtual cursor mode (radial deadzone + quadratic curve).
        (float leftX, float leftY) = AnalogStickMath.NormalizeInt16Pair(
            input.LeftStickX,
            input.LeftStickY,
            AnalogDeadzone,
            quadraticCurve: true);
        if (leftX != 0f || leftY != 0f)
        {
            if (_controlMode != PointerControlMode.VirtualCursor)
            {
                if (_focusedTarget is { IsVisible: true } prevFocus)
                {
                    _virtualCursorX = prevFocus.ActivationPoint.X;
                    _virtualCursorY = prevFocus.ActivationPoint.Y;
                }

                _controlMode = PointerControlMode.VirtualCursor;
                _focusedTarget = null;
                _focusedTargetScrollOffset = -1;
                _pendingAutoFocus = false;
                _visualDirty = true;
            }

            float speed = _options.CursorSpeedPxPerFrame;
            LogicalViewport vp = engine.Viewport;
            float nextX = Math.Clamp(_virtualCursorX + (leftX * speed), 0f, Math.Max(0f, vp.LogicalWidth - 1f));
            float nextY = Math.Clamp(_virtualCursorY + (leftY * speed), 0f, Math.Max(0f, vp.LogicalHeight - 1f));
            if (MathF.Abs(nextX - _virtualCursorX) >= 0.05f || MathF.Abs(nextY - _virtualCursorY) >= 0.05f)
            {
                _virtualCursorX = nextX;
                _virtualCursorY = nextY;
                UpdatePointerHover(engine, _virtualCursorX, _virtualCursorY, inside: true);
                _visualDirty = true;
            }
        }

        // 9. D-Pad -> seamless spatial focus navigation via ConsoleButtonNavigator.
        bool upTick = _dpadRepeater.Update(0, IsHeld(LibretroAbi.JoypadUp), FrameDurationMs);
        bool downTick = _dpadRepeater.Update(1, IsHeld(LibretroAbi.JoypadDown), FrameDurationMs);
        bool leftTick = _dpadRepeater.Update(2, IsHeld(LibretroAbi.JoypadLeft), FrameDurationMs);
        bool rightTick = _dpadRepeater.Update(3, IsHeld(LibretroAbi.JoypadRight), FrameDurationMs);

        if (upTick) MoveSpatialFocus(engine, NavigationDirection.Up);
        else if (downTick) MoveSpatialFocus(engine, NavigationDirection.Down);
        else if (leftTick) MoveSpatialFocus(engine, NavigationDirection.Left);
        else if (rightTick) MoveSpatialFocus(engine, NavigationDirection.Right);

        // 10. Face buttons (A / B / X / Y / Start).
        if (IsJustPressed(LibretroAbi.JoypadA))
        {
            if (HandleConfirmAction(engine))
            {
                submitted = true;
            }
        }

        if (IsJustPressed(LibretroAbi.JoypadB))
        {
            if (HandleCancelAction(engine))
            {
                submitted = true;
            }
        }

        if (IsJustPressed(LibretroAbi.JoypadX))
        {
            PerformUndo(engine);
        }

        if (IsJustPressed(LibretroAbi.JoypadY))
        {
            ToggleFocusAndCursorMode(engine);
        }

        if (IsJustPressed(LibretroAbi.JoypadStart))
        {
            if (SubmitLineBuffer(engine))
            {
                submitted = true;
            }
        }

        return submitted;
    }

    private bool HandleOskGamepadInput(
        EmueraEngine engine,
        Func<uint, bool> isHeld,
        Func<uint, bool> isJustPressed)
    {
        bool up = _dpadRepeater.Update(0, isHeld(LibretroAbi.JoypadUp), FrameDurationMs);
        bool down = _dpadRepeater.Update(1, isHeld(LibretroAbi.JoypadDown), FrameDurationMs);
        bool left = _dpadRepeater.Update(2, isHeld(LibretroAbi.JoypadLeft), FrameDurationMs);
        bool right = _dpadRepeater.Update(3, isHeld(LibretroAbi.JoypadRight), FrameDurationMs);

        if (up && _osk.MoveCursor(-1, 0)) _visualDirty = true;
        else if (down && _osk.MoveCursor(1, 0)) _visualDirty = true;
        else if (left && _osk.MoveCursor(0, -1)) _visualDirty = true;
        else if (right && _osk.MoveCursor(0, 1)) _visualDirty = true;

        if (isJustPressed(LibretroAbi.JoypadL) && _osk.PreviousCandidatePage())
        {
            _visualDirty = true;
        }

        if (isJustPressed(LibretroAbi.JoypadR) && _osk.NextCandidatePage())
        {
            _visualDirty = true;
        }

        if (isJustPressed(LibretroAbi.JoypadA))
        {
            return ApplyOskAction(engine, _osk.ActivateSelected());
        }

        if (isJustPressed(LibretroAbi.JoypadY) || isJustPressed(LibretroAbi.JoypadX))
        {
            return ApplyOskAction(engine, _osk.Backspace());
        }

        if (isJustPressed(LibretroAbi.JoypadB))
        {
            _bConsumedByCancel = true;
            _bButtonSkipHeld = false;
            OskAction cancelAction = _osk.Cancel();
            if (cancelAction.Kind is OskActionKind.CompositionChanged or OskActionKind.Cancel)
            {
                _visualDirty = true;
            }

            return false;
        }

        if (isJustPressed(LibretroAbi.JoypadStart))
        {
            string flushed = _osk.FlushComposition();
            return ApplyOskAction(engine, new OskAction(OskActionKind.Submit, flushed.Length > 0 ? flushed : null));
        }

        return false;
    }

    private bool ApplyOskAction(EmueraEngine engine, OskAction action)
    {
        switch (action.Kind)
        {
            case OskActionKind.None:
                return false;

            case OskActionKind.TabChanged:
            case OskActionKind.CompositionChanged:
                _visualDirty = true;
                return false;

            case OskActionKind.InputText:
                if (!string.IsNullOrEmpty(action.Text))
                {
                    if (engine.Status == EngineStepStatus.WaitingInput &&
                        engine.PendingInputRequest is { Kind: InputRequestKind.OneInt or InputRequestKind.OneString } &&
                        action.Text.Length == 1)
                    {
                        _osk.Close();
                        _visualDirty = true;
                        return TrySubmitImmediateText(engine, action.Text);
                    }

                    _inputBuffer.Append(action.Text);
                    _visualDirty = true;
                }

                return false;

            case OskActionKind.Backspace:
                RemoveLastTextElement(_inputBuffer);
                _visualDirty = true;
                return false;

            case OskActionKind.Clear:
                if (_inputBuffer.Length > 0)
                {
                    _inputBuffer.Clear();
                    _visualDirty = true;
                }

                return false;

            case OskActionKind.Cancel:
                _osk.Close();
                _visualDirty = true;
                return false;

            case OskActionKind.Submit:
                if (!string.IsNullOrEmpty(action.Text))
                {
                    _inputBuffer.Append(action.Text);
                }

                bool accepted = SubmitLineBuffer(engine);
                if (accepted)
                {
                    _osk.Close();
                }

                _visualDirty = true;
                return accepted;

            case OskActionKind.OpenNativeIme:
                return TryInvokeNativeImeDialog(engine);

            default:
                return false;
        }
    }

    private bool ProcessDeferredAutoIme(EmueraEngine engine)
    {
        if (_pendingAutoImeGeneration < 0)
        {
            return false;
        }

        if (engine.Status != EngineStepStatus.WaitingInput ||
            engine.PendingInputRequest is not { } req ||
            req.GenerationId != _pendingAutoImeGeneration ||
            _options.Win32ImeDialog != Win32ImeDialogMode.Auto ||
            !Win32TextInputDialog.IsSupported)
        {
            _pendingAutoImeGeneration = -1;
            _pendingAutoImeDelayFrames = 0;
            return false;
        }

        if (_pendingAutoImeDelayFrames > 0)
        {
            _pendingAutoImeDelayFrames--;
            return false;
        }

        _pendingAutoImeGeneration = -1;
        _pendingAutoImeDelayFrames = 0;
        return TryInvokeNativeImeDialog(engine);
    }

    private bool TryInvokeNativeImeDialog(EmueraEngine engine)
    {
        if (_options.Win32ImeDialog == Win32ImeDialogMode.Disabled)
        {
            return false;
        }

        long targetGen = engine.PendingInputRequest?.GenerationId ?? -1;
        string title = "Hypera — Text Input";
        string prompt = BuildNativeImePrompt(engine);

        string? result = _host.ShowNativeTextInputDialog(title, prompt, _inputBuffer.ToString());

        // Drain any keystrokes or button/pointer transitions queued while the modal dialog ran.
        DrainResidualInputsAfterModal();

        if (result is null)
        {
            _host.Log(LibretroAbi.LogDebug, $"[Hypera] Native IME dialog cancelled for gen={targetGen}.");
            return false;
        }

        _inputBuffer.Clear();
        _inputBuffer.Append(result);
        _visualDirty = true;

        bool accepted = SubmitLineBuffer(engine);
        if (accepted)
        {
            _osk.Close();
        }

        _host.Log(
            LibretroAbi.LogInfo,
            $"[Hypera] Native IME submitted {result.Length} char(s) for gen={targetGen} (accepted={accepted}).");
        return accepted;
    }

    private string BuildNativeImePrompt(EmueraEngine engine)
    {
        string footer = engine.PendingInputRequest?.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt
            ? "(Enter number / Ctrl+V paste)"
            : "(System IME / Ctrl+V paste)";

        try
        {
            ConsoleScene scene = GetOrCaptureCurrentScene(engine);
            var tailLines = new List<string>(3);
            for (int i = scene.VisibleLines.Count - 1; i >= 0 && tailLines.Count < 3; i--)
            {
                string raw = scene.VisibleLines[i].PlainText?.Trim() ?? string.Empty;
                if (raw.Length == 0 || IsSeparatorOnlyLine(raw))
                {
                    continue;
                }

                if (raw.Length > 96)
                {
                    raw = raw[..95] + "…";
                }

                tailLines.Add(raw);
            }

            if (tailLines.Count > 0)
            {
                tailLines.Reverse();
                tailLines.Add(footer);
                return string.Join(Environment.NewLine, tailLines);
            }
        }
        catch
        {
            // Fall back to generic prompt string.
        }

        return engine.PendingInputRequest?.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt
            ? "Enter a number (or paste with Ctrl+V):"
            : "Enter text (system IME / Ctrl+V supported):";
    }

    private static bool IsSeparatorOnlyLine(string text)
    {
        foreach (char c in text)
        {
            if (c is not ('-' or '=' or '_' or '─' or '━' or '―' or '—' or '＝' or '－' or ' '))
            {
                return false;
            }
        }

        return true;
    }

    private void DrainResidualInputsAfterModal()
    {
        while (_pendingKeyEvents.TryDequeue(out _)) { }

        _host.PollInput();
        LibretroInputFrame snapshot = LibretroInputFrame.Poll(_host);
        _prevJoypadBits = snapshot.JoypadBits;
        _prevMouseLeft = snapshot.MouseLeft;
        _prevMouseRight = snapshot.MouseRight;
        _prevMouseMiddle = snapshot.MouseMiddle;
        _pointerTracker.Reset();
        _dpadRepeater.Reset();
        _scrollRepeater.Reset();
        ResetRightStickScroll();
        _bButtonSkipHeld = false;
        _rightButtonSkipHeld = false;
        _touchSkipHeld = false;
        _gamepadSkipHeld = false;
    }

    private bool HandlePointerInput(
        EmueraEngine engine,
        LibretroInputFrame input,
        bool mouseRightJustPressed,
        bool mouseMiddleJustPressed)
    {
        bool submitted = false;
        LogicalViewport vp = engine.Viewport;
        int vpW = Math.Max(1, vp.LogicalWidth);
        int vpH = Math.Max(1, vp.LogicalHeight);

        bool inside = !input.PointerOffscreen && input.PointerHasCoord;
        float logicalX = MapPointerAxis(input.PointerRawX, vpW);
        float logicalY = MapPointerAxis(input.PointerRawY, vpH);

        if (input.PointerOffscreen && _hostPointerInside)
        {
            _hostPointerInside = false;
            if (_controlMode == PointerControlMode.HostPointer &&
                _options.PointerCursor is PointerCursorMode.Auto or PointerCursorMode.Always)
            {
                _visualDirty = true;
            }
        }

        if (inside && _pointerTracker.HasRawMoved(input.PointerRawX, input.PointerRawY))
        {
            bool cursorMoved = MathF.Abs(logicalX - _virtualCursorX) >= 0.5f ||
                               MathF.Abs(logicalY - _virtualCursorY) >= 0.5f ||
                               _controlMode != PointerControlMode.HostPointer ||
                               !_hostPointerInside;
            _controlMode = PointerControlMode.HostPointer;
            _hostPointerInside = true;
            _focusedTarget = null;
            _focusedTargetScrollOffset = -1;
            _pendingAutoFocus = false;
            _virtualCursorX = logicalX;
            _virtualCursorY = logicalY;

            if (!_osk.IsOpen)
            {
                UpdatePointerHover(engine, logicalX, logicalY, inside: true);
            }

            if (cursorMoved && _options.PointerCursor is PointerCursorMode.Auto or PointerCursorMode.Always)
            {
                _visualDirty = true;
            }
        }

        if (mouseRightJustPressed)
        {
            if (_osk.IsOpen)
            {
                _osk.Close();
                _visualDirty = true;
            }
            else
            {
                float rx = inside ? logicalX : _virtualCursorX;
                float ry = inside ? logicalY : _virtualCursorY;
                if (TrySubmitPointerClick(engine, rx, ry, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonRight))
                {
                    submitted = true;
                }
            }
        }

        if (mouseMiddleJustPressed && !_osk.IsOpen)
        {
            float mx = inside ? logicalX : _virtualCursorX;
            float my = inside ? logicalY : _virtualCursorY;
            if (TrySubmitPointerClick(engine, mx, my, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonMiddle))
            {
                submitted = true;
            }
        }

        if (input.PointerPressed && !input.PointerOffscreen)
        {
            _virtualCursorX = logicalX;
            _virtualCursorY = logicalY;
            _controlMode = PointerControlMode.HostPointer;
            _hostPointerInside = true;
            _focusedTarget = null;
            _focusedTargetScrollOffset = -1;

            if (!_pointerTracker.WasPressed)
            {
                _pointerTracker.BeginPress(logicalX, logicalY, input.PointerCount);

                // If clicking directly inside the OSK, handle immediately on press for snappy typing.
                if (_osk.IsOpen)
                {
                    if (SkiaOnScreenKeyboardRenderer.ContainsPoint(_osk, logicalX, logicalY, vpW, vpH))
                    {
                        OskAction oskAction = SkiaOnScreenKeyboardRenderer.HandlePointerClick(_osk, logicalX, logicalY, vpW, vpH, _uiTypeface);
                        if (ApplyOskAction(engine, oskAction))
                        {
                            submitted = true;
                        }

                        _visualDirty = true;
                    }
                    else
                    {
                        _osk.Close();
                        _visualDirty = true;
                    }
                }
            }
            else if (!_osk.IsOpen)
            {
                (bool becameLongPress, float dragDeltaY) = _pointerTracker.ContinuePress(logicalX, logicalY, input.PointerCount, FrameDurationMs);
                if (MathF.Abs(dragDeltaY) > 0.01f)
                {
                    float linePx = Math.Max(8f, vp.LineHeight);
                    _pointerTracker.ScrollPixelAccumulator += dragDeltaY;
                    int lines = (int)(_pointerTracker.ScrollPixelAccumulator / linePx);
                    if (lines != 0)
                    {
                        _pointerTracker.ScrollPixelAccumulator -= lines * linePx;
                        ScrollBy(engine, lines);
                    }
                }

                if (becameLongPress)
                {
                    switch (_options.TouchLongPress)
                    {
                        case TouchLongPressBehavior.MessageSkip:
                            _touchSkipHeld = true;
                            break;
                        case TouchLongPressBehavior.TooltipPreview:
                            UpdatePointerHover(engine, logicalX, logicalY, inside: true);
                            _visualDirty = true;
                            break;
                        case TouchLongPressBehavior.RightClick:
                            if (TrySubmitPointerClick(engine, logicalX, logicalY, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonRight))
                            {
                                submitted = true;
                            }

                            break;
                    }
                }
            }
        }
        else if (_pointerTracker.WasPressed)
        {
            _touchSkipHeld = false;
            float releaseX = _pointerTracker.LastX;
            float releaseY = _pointerTracker.LastY;
            (bool simpleTap, bool twoFingerTap, _) = _pointerTracker.EndPress();

            if (!_osk.IsOpen)
            {
                if (twoFingerTap)
                {
                    if (TrySubmitPointerClick(engine, releaseX, releaseY, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonRight))
                    {
                        submitted = true;
                    }
                }
                else if (simpleTap)
                {
                    if (TrySubmitPointerClick(engine, releaseX, releaseY, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonLeft))
                    {
                        submitted = true;
                    }
                }
            }
        }
        else
        {
            _touchSkipHeld = false;
        }

        return submitted;
    }

    private bool HandleKeyboardEvent(EmueraEngine engine, KeyEventItem evt)
    {
        if (!evt.Down)
        {
            return false;
        }

        int modBits = ToModifierBits(evt.Modifiers);

        switch (evt.KeyCode)
        {
            case LibretroAbi.KeyPageUp:
                ScrollBy(engine, Math.Max(5, _options.ScrollLinesPerStep * 2));
                return false;

            case LibretroAbi.KeyPageDown:
                ScrollBy(engine, -Math.Max(5, _options.ScrollLinesPerStep * 2));
                return false;

            case LibretroAbi.KeyEnd when (evt.Modifiers & LibretroAbi.ModCtrl) != 0:
                SetScrollOffset(engine, 0);
                return false;

            case LibretroAbi.KeyEscape:
                if (_osk.IsOpen)
                {
                    _osk.Cancel();
                    _visualDirty = true;
                    return false;
                }

                if (_inputBuffer.Length > 0)
                {
                    _inputBuffer.Clear();
                    _visualDirty = true;
                    return false;
                }

                return false;

            case LibretroAbi.KeyBackspace:
                if (_osk.IsOpen && _osk.HasComposition)
                {
                    _osk.Backspace();
                    _visualDirty = true;
                    return false;
                }

                if (_inputBuffer.Length > 0)
                {
                    RemoveLastTextElement(_inputBuffer);
                    _visualDirty = true;
                }

                return false;

            case LibretroAbi.KeyReturn:
            case LibretroAbi.KeyKeypadEnter:
                if (_inputBuffer.Length == 0 && _controlMode == PointerControlMode.Focus && _focusedTarget is not null && !_osk.IsOpen)
                {
                    return HandleConfirmAction(engine);
                }

                if (_osk.IsOpen && _osk.HasComposition)
                {
                    _inputBuffer.Append(_osk.FlushComposition());
                }

                bool accepted = SubmitLineBuffer(engine);
                if (accepted && _osk.IsOpen)
                {
                    _osk.Close();
                }

                return accepted;

            case LibretroAbi.KeyUp when !_osk.IsOpen:
                MoveSpatialFocus(engine, NavigationDirection.Up);
                return false;

            case LibretroAbi.KeyDown when !_osk.IsOpen:
                MoveSpatialFocus(engine, NavigationDirection.Down);
                return false;

            case LibretroAbi.KeyLeft when !_osk.IsOpen && _inputBuffer.Length == 0:
                MoveSpatialFocus(engine, NavigationDirection.Left);
                return false;

            case LibretroAbi.KeyRight when !_osk.IsOpen && _inputBuffer.Length == 0:
                MoveSpatialFocus(engine, NavigationDirection.Right);
                return false;
        }

        // Full UTF-32 codepoint ingestion (supports CJK IME, Steam OSK, and accented Unicode characters).
        if (evt.Character >= 0x20 && evt.Character != 0x7F && Rune.TryCreate(evt.Character, out Rune rune))
        {
            string text = rune.ToString();
            if (!_osk.IsOpen && TrySubmitImmediateText(engine, text, modBits))
            {
                return true;
            }

            _inputBuffer.Append(text);
            _visualDirty = true;
            return false;
        }

        // Fallback for non-character key presses during WAIT / INPUTMOUSEKEY.
        if (evt.KeyCode != LibretroAbi.KeyUnknown &&
            evt.KeyCode is not (LibretroAbi.KeyLeftShift or LibretroAbi.KeyRightShift or
                                LibretroAbi.KeyLeftCtrl or LibretroAbi.KeyRightCtrl or
                                LibretroAbi.KeyLeftAlt or LibretroAbi.KeyRightAlt) &&
            engine.Status == EngineStepStatus.WaitingInput &&
            engine.PendingInputRequest is { Kind: InputRequestKind.AnyKey or InputRequestKind.MouseClick } req)
        {
            var slots = new InputHitTestSlots(false, -1, -1, -1, (int)_virtualCursorX, (int)_virtualCursorY, 0, modBits);
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: evt.KeyCode, StringValue: evt.KeyCode.ToString(CultureInfo.InvariantCulture), HitTest: slots));
            OnInputAccepted(engine);
            return true;
        }

        return false;
    }

    private void MoveSpatialFocus(EmueraEngine engine, NavigationDirection direction)
    {
        ConsoleScene scene = GetOrCaptureCurrentScene(engine);
        IReadOnlyList<ConsoleFocusableTarget> targets = CollectActiveTargets(engine, scene);

        if (targets.Count == 0)
        {
            if (direction == NavigationDirection.Up)
            {
                ScrollBy(engine, _options.ScrollLinesPerStep);
            }
            else if (direction == NavigationDirection.Down)
            {
                ScrollBy(engine, -_options.ScrollLinesPerStep);
            }

            return;
        }

        ConsoleFocusableTarget? next;
        if (_controlMode == PointerControlMode.VirtualCursor)
        {
            next = SceneFocusState.FindNearestToPoint(targets, _virtualCursorX, _virtualCursorY);
        }
        else
        {
            ConsoleFocusableTarget? origin = _focusedTarget;
            if (origin is null && (_hoveredButton is not null || _hoveredCbgButtonValue.HasValue))
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    if (targets[i].MatchesHover(_hoveredButton, _hoveredCbgButtonValue))
                    {
                        origin = targets[i];
                        break;
                    }
                }
            }

            next = ConsoleButtonNavigator.MoveFocus(targets, origin, direction, _options.FocusWrapAround);
            if (next is null && origin is not null)
            {
                next = SceneFocusState.TryRestoreButtonFocus(targets, origin) ?? origin;
            }
        }

        _controlMode = PointerControlMode.Focus;
        _pendingAutoFocus = false;
        next = RevealTargetIfNeeded(engine, next);
        ApplyFocusedTarget(engine, next);
    }

    private void ToggleFocusAndCursorMode(EmueraEngine engine)
    {
        if (_controlMode == PointerControlMode.VirtualCursor)
        {
            ConsoleScene scene = GetOrCaptureCurrentScene(engine);
            IReadOnlyList<ConsoleFocusableTarget> targets = CollectActiveTargets(engine, scene);
            ConsoleFocusableTarget? nearest = SceneFocusState.FindNearestToPoint(targets, _virtualCursorX, _virtualCursorY);
            _controlMode = PointerControlMode.Focus;
            nearest = RevealTargetIfNeeded(engine, nearest);
            ApplyFocusedTarget(engine, nearest);
        }
        else
        {
            if (_focusedTarget is { IsVisible: true } focus)
            {
                _virtualCursorX = focus.ActivationPoint.X;
                _virtualCursorY = focus.ActivationPoint.Y;
            }

            _controlMode = PointerControlMode.VirtualCursor;
            _focusedTarget = null;
            _focusedTargetScrollOffset = -1;
            UpdatePointerHover(engine, _virtualCursorX, _virtualCursorY, inside: true);
            _visualDirty = true;
        }
    }

    private void ApplyFocusedTarget(EmueraEngine engine, ConsoleFocusableTarget? target)
    {
        bool isVisible = target is { IsVisible: true };
        HtmlButtonContext? nextBtn = isVisible && target!.Kind == FocusableTargetKind.HtmlButton ? target.HtmlButton : null;
        int? nextCbg = isVisible && target!.Kind == FocusableTargetKind.CbgButton ? target.CbgButtonValue : null;
        string? nextTooltip = isVisible ? target!.TooltipText : null;

        bool changed = !ReferenceEquals(_hoveredButton, nextBtn) ||
                       _hoveredCbgButtonValue != nextCbg ||
                       !Equals(_focusedTarget, target) ||
                       !string.Equals(engine.ConsoleBuffer.Tooltip.ActiveText, nextTooltip, StringComparison.Ordinal);

        _focusedTarget = target;
        _focusedTargetScrollOffset = target is not null ? engine.ConsoleBuffer.ScrollOffsetLines : -1;
        _hoveredButton = nextBtn;
        _hoveredCbgButtonValue = nextCbg;
        _cursorInteractive = isVisible;

        if (isVisible && target is not null)
        {
            _virtualCursorX = target.ActivationPoint.X;
            _virtualCursorY = target.ActivationPoint.Y;
            engine.MouseX = (int)MathF.Floor(target.ActivationPoint.X);
            engine.MouseY = (int)MathF.Floor(target.ActivationPoint.Y);
            engine.HoveredButtonValue = target.DisplayValue;
            engine.ConsoleBuffer.Tooltip = engine.ConsoleBuffer.Tooltip with
            {
                ActiveText = nextTooltip,
                AnchorX = target.Bounds.X + (target.Bounds.Width * 0.5f),
                AnchorY = target.Bounds.Y,
            };
        }
        else
        {
            engine.HoveredButtonValue = string.Empty;
            engine.ConsoleBuffer.Tooltip = engine.ConsoleBuffer.Tooltip with { ActiveText = null };
        }

        if (changed)
        {
            _lastRenderedScene = null;
            _visualDirty = true;
        }
    }

    private bool HandleConfirmAction(EmueraEngine engine)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        if (req.Kind == InputRequestKind.AnyKey ||
            (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: req.Kind == InputRequestKind.TimedWait));
            OnInputAccepted(engine);
            return true;
        }

        if (_controlMode == PointerControlMode.VirtualCursor)
        {
            return TrySubmitPointerClick(engine, _virtualCursorX, _virtualCursorY, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonLeft);
        }

        if (_focusedTarget is { } focus)
        {
            ConsoleScene curScene = GetOrCaptureCurrentScene(engine);
            IReadOnlyList<ConsoleFocusableTarget> curTargets = CollectActiveTargets(engine, curScene);
            ConsoleFocusableTarget liveFocus = SceneFocusState.TryRestoreButtonFocus(curTargets, focus) ?? focus;

            if (!liveFocus.IsVisible && liveFocus.PreferredScrollOffsetLines is int revealOffset)
            {
                SetScrollOffset(engine, revealOffset, refreshFocusedTarget: false);
                ConsoleScene freshScene = GetOrCaptureCurrentScene(engine);
                IReadOnlyList<ConsoleFocusableTarget> freshTargets = CollectActiveTargets(engine, freshScene);
                liveFocus = SceneFocusState.TryRestoreButtonFocus(freshTargets, liveFocus) ?? liveFocus;
                ApplyFocusedTarget(engine, liveFocus);
            }

            if (TrySubmitPointerClick(engine, liveFocus.ActivationPoint.X, liveFocus.ActivationPoint.Y, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonLeft))
            {
                return true;
            }

            // Direct fallback when the button is active but pixel map shifted.
            if (liveFocus.Kind == FocusableTargetKind.HtmlButton && liveFocus.HtmlButton is { } btn)
            {
                InputResponse resp = btn.IsInteger
                    ? new InputResponse(req.GenerationId, IntValue: btn.IntValue, StringValue: btn.StringValue)
                    : new InputResponse(req.GenerationId, StringValue: btn.StringValue);
                engine.SubmitInput(resp);
                return FinishIfAccepted(engine, req.GenerationId);
            }

            if (liveFocus.Kind == FocusableTargetKind.CbgButton && liveFocus.CbgButton is { } cbg)
            {
                engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: cbg.ButtonValue));
                return FinishIfAccepted(engine, req.GenerationId);
            }
        }

        if (_inputBuffer.Length > 0)
        {
            return SubmitLineBuffer(engine);
        }

        // If no focus yet and buttons exist, focus the first button instead of submitting blank.
        ConsoleScene scene = GetOrCaptureCurrentScene(engine);
        IReadOnlyList<ConsoleFocusableTarget> targets = CollectActiveTargets(engine, scene);
        if (targets.Count > 0)
        {
            _controlMode = PointerControlMode.Focus;
            ConsoleFocusableTarget? def = ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down);
            def = RevealTargetIfNeeded(engine, def);
            ApplyFocusedTarget(engine, def);
            return false;
        }

        if (!req.IsButtonOnly &&
            req.Kind is InputRequestKind.StringValue or InputRequestKind.OneString or InputRequestKind.IntValue or InputRequestKind.OneInt)
        {
            _osk.Open(SelectPreferredOskTab(req));
            _visualDirty = true;
            return false;
        }

        return TrySubmitPointerClick(engine, _virtualCursorX, _virtualCursorY, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonLeft);
    }

    private bool HandleCancelAction(EmueraEngine engine)
    {
        if (_inputBuffer.Length > 0)
        {
            _bConsumedByCancel = true;
            _bButtonSkipHeld = false;
            RemoveLastTextElement(_inputBuffer);
            _visualDirty = true;
            return false;
        }

        if (_controlMode == PointerControlMode.VirtualCursor)
        {
            _bConsumedByCancel = true;
            _bButtonSkipHeld = false;
            _controlMode = PointerControlMode.None;
            ClearHoverAndFocusState(engine);
            _visualDirty = true;
            return false;
        }

        switch (_options.BButton)
        {
            case BButtonBehavior.RightClick:
                if (engine.Status == EngineStepStatus.WaitingInput &&
                    engine.PendingInputRequest is { } pendingB &&
                    (pendingB.Kind == InputRequestKind.MouseClick || pendingB.MouseExtended))
                {
                    return TrySubmitPointerClick(engine, _virtualCursorX, _virtualCursorY, inside: true, mouseButtonCode: InputHitTestSlots.MouseButtonRight);
                }

                if (!_bConsumedByCancel)
                {
                    // Mirror classic Emuera right mouse button: holding B skips consecutive WAIT/PRINTW/AWAIT.
                    _bButtonSkipHeld = true;
                    engine.IsMouseSkip = true;
                }

                return _bButtonSkipHeld;
            case BButtonBehavior.Undo:
                _bConsumedByCancel = true;
                PerformUndo(engine);
                return false;
            default:
                return false;
        }
    }

    private void PerformUndo(EmueraEngine engine)
    {
        if (engine.TryUndo())
        {
            _vmStateEpoch++;
            InvalidatePendingSaveState();
            ClearHoverAndFocusState(engine);
            _inputBuffer.Clear();
            _osk.Close();
            _lastRenderedScene = null;
            _frozenRedrawScene = null;
            _visualDirty = true;
            _host.ShowOsdMessage($"Undo ({engine.UndoCount} left)", LibretroAbi.LogInfo, 1400, 1);
        }
        else
        {
            _host.ShowOsdMessage("Nothing to undo", LibretroAbi.LogInfo, 1200, 0);
        }
    }

    private void SyncAutoOskAndIme(EmueraEngine engine)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return;
        }

        if (_autoPopupHandledGeneration == req.GenerationId)
        {
            return;
        }

        if (req.IsButtonOnly)
        {
            _autoPopupHandledGeneration = req.GenerationId;
            if (_osk.IsOpen)
            {
                _osk.Close();
                _visualDirty = true;
            }

            return;
        }

        bool isStringInput = req.Kind is InputRequestKind.StringValue or InputRequestKind.OneString;
        bool isIntInput = req.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt;
        if (!isStringInput && !isIntInput)
        {
            _autoPopupHandledGeneration = req.GenerationId;
            return;
        }

        _autoPopupHandledGeneration = req.GenerationId;

        if (isStringInput && _options.Win32ImeDialog == Win32ImeDialogMode.Auto && Win32TextInputDialog.IsSupported)
        {
            // Defer modal popup by 3 frames (~50 ms) so even triple-buffered DX11/Vulkan RetroArch
            // presents the prompt screen onto the display before the blocking Win32 dialog appears.
            _pendingAutoImeGeneration = req.GenerationId;
            _pendingAutoImeDelayFrames = 3;
            _visualDirty = true;
            return;
        }

        if (_options.OskAutoPopup == OskAutoPopupMode.Manual)
        {
            return;
        }

        ConsoleScene scene = GetOrCaptureCurrentScene(engine);
        IReadOnlyList<ConsoleFocusableTarget> targets = CollectActiveTargets(engine, scene);

        if (isStringInput && targets.Count == 0)
        {
            _osk.Open(OskTab.Lower);
            _visualDirty = true;
        }
        else if (isIntInput &&
                 _options.OskAutoPopup == OskAutoPopupMode.TextAndEmptyNumber &&
                 targets.Count == 0 &&
                 (req.ActiveButtons is null || req.ActiveButtons.Count == 0))
        {
            _osk.Open(OskTab.Numpad);
            _visualDirty = true;
        }
    }

    private bool SubmitLineBuffer(EmueraEngine engine)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        string text = _inputBuffer.ToString();
        if (req.Kind == InputRequestKind.AnyKey ||
            (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
        {
            _inputBuffer.Clear();
            engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: req.Kind == InputRequestKind.TimedWait, StringValue: text));
            OnInputAccepted(engine);
            return true;
        }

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

        bool accepted = FinishIfAccepted(engine, req.GenerationId);
        if (accepted)
        {
            _inputBuffer.Clear();
        }
        else
        {
            _visualDirty = true;
        }

        return accepted;
    }

    private bool TrySubmitImmediateText(EmueraEngine engine, string text, int modBits = 0)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        var slots = new InputHitTestSlots(false, -1, -1, -1, (int)_virtualCursorX, (int)_virtualCursorY, 0, modBits);
        if (req.Kind == InputRequestKind.OneInt)
        {
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
            {
                engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: val, StringValue: text, HitTest: slots));
            }
            else
            {
                engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: text, HitTest: slots));
            }

            return FinishIfAccepted(engine, req.GenerationId);
        }

        if (req.Kind == InputRequestKind.OneString)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: text, HitTest: slots));
            return FinishIfAccepted(engine, req.GenerationId);
        }

        if (req.Kind is InputRequestKind.AnyKey or InputRequestKind.MouseClick)
        {
            long keyVal = text.Length > 0 ? text[0] : 0;
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: keyVal, StringValue: text, HitTest: slots));
            return FinishIfAccepted(engine, req.GenerationId);
        }

        return false;
    }

    private bool TrySubmitPointerClick(EmueraEngine engine, float logicalX, float logicalY, bool inside, int mouseButtonCode)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        if (!inside)
        {
            if (req.Kind == InputRequestKind.AnyKey ||
                (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
            {
                engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: req.Kind == InputRequestKind.TimedWait));
                OnInputAccepted(engine);
                return true;
            }

            return false;
        }

        ConsoleScene scene = GetOrCaptureCurrentScene(engine);
        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(scene, logicalX, logicalY, engine.Graphics, engine.Sprites);
        int normalizedButton = InputHitTestSlots.NormalizeMouseButton(mouseButtonCode, defaultToLeft: false);
        InputHitTestSlots hitSlots = hit.ToInputHitTestSlots(normalizedButton);

        if (req.Kind == InputRequestKind.MouseClick)
        {
            long? intVal = hit.HasActiveButton && hit.ActiveButton!.IsInteger
                ? hit.ActiveButton.IntValue
                : hit.ActiveCbgButton is { IsButton: true } cbg
                    ? cbg.ButtonValue
                    : null;
            string? strVal = hit.HasActiveButton ? hit.ActiveButton!.StringValue : null;
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: intVal, StringValue: strVal, HitTest: hitSlots));
            return FinishIfAccepted(engine, req.GenerationId);
        }

        if (req.Kind == InputRequestKind.AnyKey ||
            (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IsTimeout: req.Kind == InputRequestKind.TimedWait, HitTest: hitSlots));
            OnInputAccepted(engine);
            return true;
        }

        bool allowedButton = normalizedButton == InputHitTestSlots.MouseButtonLeft ||
                             (req.MouseExtended && InputHitTestSlots.ToMouseExtendedButtonCode(normalizedButton, defaultToLeft: false) != 0);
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
            return FinishIfAccepted(engine, req.GenerationId);
        }

        if (hit.ActiveCbgButton is { IsButton: true } activeCbg)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: activeCbg.ButtonValue, HitTest: hitSlots));
            return FinishIfAccepted(engine, req.GenerationId);
        }

        if (hit.HasCbgButtonMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.CbgButtonMapColor, HitTest: hitSlots));
            return FinishIfAccepted(engine, req.GenerationId);
        }

        if (hit.HasSrcMapHit)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: hit.SrcMapColor, HitTest: hitSlots));
            return FinishIfAccepted(engine, req.GenerationId);
        }

        if (req.ActiveButtons is not null)
        {
            foreach (ButtonDescriptor btn in req.ActiveButtons)
            {
                if (btn.Bounds.Width > 0 && btn.Bounds.Height > 0 && btn.Bounds.Contains(logicalX, logicalY))
                {
                    InputResponse resp = btn.IsIntegerButton
                        ? new InputResponse(req.GenerationId, IntValue: btn.IntValue, HitTest: hitSlots)
                        : new InputResponse(req.GenerationId, StringValue: btn.StringValue, HitTest: hitSlots);
                    engine.SubmitInput(resp);
                    return FinishIfAccepted(engine, req.GenerationId);
                }
            }
        }

        if (req.MouseExtended)
        {
            engine.SubmitInput(new InputResponse(req.GenerationId, HitTest: hitSlots));
            return FinishIfAccepted(engine, req.GenerationId);
        }

        return false;
    }

    private bool FinishIfAccepted(EmueraEngine engine, long expectedGenerationId)
    {
        bool accepted = engine.Status != EngineStepStatus.WaitingInput ||
                        engine.PendingInputRequest?.GenerationId != expectedGenerationId;
        if (accepted)
        {
            OnInputAccepted(engine);
        }

        return accepted;
    }

    private void OnInputAccepted(EmueraEngine engine)
    {
        _vmStateEpoch++;
        InvalidatePendingSaveState();
        ClearHoverAndFocusState(engine);
        engine.ConsoleBuffer.ScrollOffsetLines = 0;
        _lastRenderedScene = null;
        _frozenRedrawScene = null;
        _visualDirty = true;
    }

    private void UpdatePointerHover(EmueraEngine engine, float logicalX, float logicalY, bool inside)
    {
        if (inside)
        {
            engine.MouseX = (int)MathF.Floor(logicalX);
            engine.MouseY = (int)MathF.Floor(logicalY);
        }

        if (!inside || !engine.Options.UseMouse)
        {
            if (ClearHoverAndFocusState(engine))
            {
                _visualDirty = true;
            }

            return;
        }

        ConsoleScene scene = GetOrCaptureCurrentScene(engine);
        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(scene, logicalX, logicalY, engine.Graphics, engine.Sprites);

        HtmlButtonContext? nextButton = hit.ActiveButton;
        int? nextCbg = hit.ActiveCbgButton?.ButtonValue;
        string? nextTooltip = hit.TooltipText;

        bool buttonChanged = !ReferenceEquals(_hoveredButton, nextButton) || _hoveredCbgButtonValue != nextCbg;
        bool tooltipChanged = !string.Equals(engine.ConsoleBuffer.Tooltip.ActiveText, nextTooltip, StringComparison.Ordinal) ||
                              (!string.IsNullOrEmpty(nextTooltip) &&
                               (MathF.Abs(engine.ConsoleBuffer.Tooltip.AnchorX - logicalX) >= 4f ||
                                MathF.Abs(engine.ConsoleBuffer.Tooltip.AnchorY - logicalY) >= 4f));

        _hoveredButton = nextButton;
        _hoveredCbgButtonValue = nextCbg;
        _cursorInteractive = hit.HasActiveButton || hit.ActiveCbgButton is not null || hit.HasCbgButtonMapHit || hit.HasSrcMapHit;

        engine.HoveredButtonValue = nextButton is not null
            ? nextButton.StringValue
            : nextCbg.HasValue
                ? nextCbg.Value.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

        if (tooltipChanged)
        {
            engine.ConsoleBuffer.Tooltip = engine.ConsoleBuffer.Tooltip with
            {
                ActiveText = nextTooltip,
                AnchorX = logicalX,
                AnchorY = logicalY,
            };
        }

        if (buttonChanged || tooltipChanged)
        {
            _lastRenderedScene = null;
            _visualDirty = true;
        }
    }

    private bool ClearHoverAndFocusState(EmueraEngine engine)
    {
        bool changed = _hoveredButton is not null || _hoveredCbgButtonValue.HasValue || _focusedTarget is not null;
        _hoveredButton = null;
        _hoveredCbgButtonValue = null;
        _focusedTarget = null;
        _focusedTargetScrollOffset = -1;
        _cursorInteractive = false;

        if (!string.IsNullOrEmpty(engine.HoveredButtonValue))
        {
            engine.HoveredButtonValue = string.Empty;
            changed = true;
        }

        if (!string.IsNullOrEmpty(engine.ConsoleBuffer.Tooltip.ActiveText))
        {
            engine.ConsoleBuffer.Tooltip = engine.ConsoleBuffer.Tooltip with { ActiveText = null };
            changed = true;
        }

        return changed;
    }

    private static IReadOnlyList<ConsoleFocusableTarget> CollectActiveTargets(EmueraEngine engine, ConsoleScene scene) =>
        ConsoleButtonNavigator.CollectActiveTargets(
            engine.ConsoleBuffer,
            scene,
            engine.Graphics,
            engine.Sprites,
            filterOccluded: true);

    private void ResetRightStickScroll()
    {
        _rightStickScrollAccum = 0f;
        _rightStickLastSign = 0;
    }

    private ConsoleFocusableTarget? RefreshFocusedTargetForCurrentScroll(EmueraEngine engine, ConsoleScene? scene = null)
    {
        if (_controlMode != PointerControlMode.Focus || _focusedTarget is not { } current)
        {
            return _focusedTarget;
        }

        ConsoleScene activeScene = scene ?? GetOrCaptureCurrentScene(engine);
        IReadOnlyList<ConsoleFocusableTarget> targets = CollectActiveTargets(engine, activeScene);
        ConsoleFocusableTarget? refreshed = SceneFocusState.TryRestoreButtonFocus(targets, current);
        if (refreshed is not null)
        {
            ApplyFocusedTarget(engine, refreshed);
            return refreshed;
        }

        _focusedTargetScrollOffset = engine.ConsoleBuffer.ScrollOffsetLines;
        return _focusedTarget;
    }

    private ConsoleFocusableTarget? RevealTargetIfNeeded(EmueraEngine engine, ConsoleFocusableTarget? target)
    {
        if (target is null || target.PreferredScrollOffsetLines is not int revealOffset)
        {
            return target;
        }

        if (SetScrollOffset(engine, revealOffset, refreshFocusedTarget: false))
        {
            ConsoleScene freshScene = GetOrCaptureCurrentScene(engine);
            IReadOnlyList<ConsoleFocusableTarget> freshTargets = CollectActiveTargets(engine, freshScene);
            ConsoleFocusableTarget? resolved = SceneFocusState.TryRestoreButtonFocus(freshTargets, target);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        return target;
    }

    private bool SetScrollOffset(EmueraEngine engine, int scrollOffsetLines, bool refreshFocusedTarget = true)
    {
        int current = engine.ConsoleBuffer.ScrollOffsetLines;
        int clamped = Math.Clamp(scrollOffsetLines, 0, engine.ConsoleBuffer.MaxScrollOffsetLines);
        if (clamped == current)
        {
            return false;
        }

        engine.ConsoleBuffer.ScrollOffsetLines = clamped;
        _lastRenderedScene = null;
        _visualDirty = true;

        if (refreshFocusedTarget)
        {
            RefreshFocusedTargetForCurrentScroll(engine);
        }

        return true;
    }

    private void ScrollBy(EmueraEngine engine, int deltaLines)
    {
        if (deltaLines == 0)
        {
            return;
        }

        SetScrollOffset(engine, engine.ConsoleBuffer.ScrollOffsetLines + deltaLines);
    }

    private static OskTab SelectPreferredOskTab(InputRequest? req) =>
        req?.Kind is InputRequestKind.IntValue or InputRequestKind.OneInt
            ? OskTab.Numpad
            : OskTab.Lower;

    private static float MapPointerAxis(short raw, int dimension)
    {
        // libretro pointer space maps [-0x7fff, +0x7fff] onto [0, dimension - 1].
        float t = Math.Clamp((raw + PointerAxisScale) / (2f * PointerAxisScale), 0f, 1f);
        return t * Math.Max(0, dimension - 1);
    }

    private static int ToModifierBits(ushort modifiers)
    {
        int bits = 0;
        if ((modifiers & LibretroAbi.ModShift) != 0) bits |= InputHitTestSlots.ShiftKeyBit;
        if ((modifiers & LibretroAbi.ModCtrl) != 0) bits |= InputHitTestSlots.ControlKeyBit;
        if ((modifiers & LibretroAbi.ModAlt) != 0) bits |= InputHitTestSlots.AltKeyBit;
        return bits;
    }

    private static void RemoveLastTextElement(StringBuilder sb)
    {
        if (sb.Length == 0)
        {
            return;
        }

        if (sb.Length >= 2 && char.IsLowSurrogate(sb[^1]) && char.IsHighSurrogate(sb[^2]))
        {
            sb.Length -= 2;
        }
        else
        {
            sb.Length -= 1;
        }
    }
}
