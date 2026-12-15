using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Hypera.Configuration;
using Hypera.Input.Models;
using Hypera.Input.State;
using Hypera.Runtime;
using Hypera.Views.WinForms;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private void SetInputBarInteractiveEnabled(bool enabled)
    {
        _inputTextBox.Enabled = enabled;
        _submitInputButton.Enabled = enabled;
        UpdateOskButtonVisualState();
    }

    private void ApplyInputPreferencesToUi()
    {
        _skiaView.FocusOnMouseDown = _inputPref.KeyboardMode == KeyboardInputMode.Modern;
        UpdateConfiguredMenuShortcuts();
        UpdateInputBarControlsState();
        SyncFocusForCurrentMode();
    }

    private void UpdateConfiguredMenuShortcuts()
    {
        EffectiveInputBindings effective = _skiaView.EffectiveInputBindings;

        _undoMenuItem.ShortcutKeyDisplayString = WinFormsKeyMapper.FormatShortcutDisplay(effective, GameAction.Undo);
        _saveStateNowMenuItem.ShortcutKeyDisplayString = WinFormsKeyMapper.FormatShortcutDisplay(effective, GameAction.SaveState);
        _loadStateNowMenuItem.ShortcutKeyDisplayString = WinFormsKeyMapper.FormatShortcutDisplay(effective, GameAction.LoadState);
        _prevSlotMenuItem.ShortcutKeyDisplayString = WinFormsKeyMapper.FormatShortcutDisplay(effective, GameAction.SaveSlotPrev);
        _nextSlotMenuItem.ShortcutKeyDisplayString = WinFormsKeyMapper.FormatShortcutDisplay(effective, GameAction.SaveSlotNext);
        _fullscreenMenuItem.ShortcutKeyDisplayString = WinFormsKeyMapper.FormatShortcutDisplay(effective, GameAction.ToggleFullscreen);
        _scrollBottomMenuItem.ShortcutKeyDisplayString = WinFormsKeyMapper.FormatShortcutDisplay(effective, GameAction.ScrollToBottom);

        string saveKey = FormatShortcutOrDash(effective, GameAction.SaveState);
        string loadKey = FormatShortcutOrDash(effective, GameAction.LoadState);
        string prevKey = FormatShortcutOrDash(effective, GameAction.SaveSlotPrev);
        string nextKey = FormatShortcutOrDash(effective, GameAction.SaveSlotNext);
        SetSaveStateToolTip(
            _saveSlotStatusLabel,
            StandaloneInputLocalization.Format("standalone.saveState.tooltip", saveKey, loadKey, prevKey, nextKey));
    }

    private void SetInputBarToolTip(Control control, string text)
    {
        if (_isClosing || _inputBarToolTipDisposed || IsDisposed || Disposing || control.IsDisposed || control.Disposing)
        {
            return;
        }

        if (!string.Equals(_inputBarToolTip.GetToolTip(control), text, StringComparison.Ordinal))
        {
            _inputBarToolTip.SetToolTip(control, text);
        }
    }

    private static string FormatShortcutOrDash(EffectiveInputBindings effective, GameAction action)
    {
        string label = WinFormsKeyMapper.FormatShortcutDisplay(effective, action);
        return string.IsNullOrEmpty(label) ? "--" : label;
    }

    private (bool Succeeded, string? ErrorMessage) ApplyAndPersistInputSettings(
        InputPreferences updatedPrefs,
        UndoPreference updatedUndo,
        WindowTitlePreference updatedWindowTitle)
    {
        InputPreferences normalized = updatedPrefs.Clone().Normalize();
        WindowTitlePreference normalizedTitle = updatedWindowTitle.Normalize();
        string selectedUiLanguage = StandaloneInputLocalization.SelectedLanguage;
        if (!InputPreferenceStore.TrySave(_windowPrefPath, normalized, updatedUndo, selectedUiLanguage, normalizedTitle, out string? error))
        {
            return (false, error);
        }

        _inputPref = normalized;
        _undoPref = updatedUndo;
        _windowTitlePref = normalizedTitle;
        RefreshWindowTitle();

        if (_session is { } session)
        {
            session.Engine.MaxUndoSteps = _undoPref.NormalizedMaxSteps;
            UpdateUndoMenuState(session.Engine);
        }

        _skiaView.InputPreferences = _inputPref;
        ApplyInputPreferencesToUi();
        return (true, null);
    }

    private void OpenInputSettingsDialog()
    {
        if (IsDisposed || _isSettingsDialogOpen)
        {
            return;
        }

        _isSettingsDialogOpen = true;
        _skiaView.NotifyFocusLost();
        if (_session is not null)
        {
            _session.Engine.IsMouseSkip = false;
        }

        _skiaView.IsCapturingBinding = true;
        try
        {
            StandaloneInputLocalization.ReloadExternalLocales();
            using var dialog = new InputSettingsForm(
                _inputPref,
                _undoPref,
                _windowTitlePref,
                _skiaView,
                ApplyAndPersistInputSettings);
            dialog.ShowDialog(this);
        }
        finally
        {
            _skiaView.IsCapturingBinding = false;
            _isSettingsDialogOpen = false;
            if (!IsDisposed)
            {
                UpdateInputBarControlsState();
                BeginInvoke(() => SyncFocusForCurrentMode());
            }
        }
    }

    private bool TryHandleConfiguredGlobalHotkey(ref Message msg, Keys keyData)
    {
        if (_skiaView.IsCapturingBinding || _isSettingsDialogOpen)
        {
            return false;
        }

        if (_inputTextBox.IsImeComposing || _skiaView.IsImeComposing || WinFormsKeyMapper.IsImeProcessKey(keyData))
        {
            return false;
        }

        long lp = msg.LParam.ToInt64();
        bool isExtended = (lp & (1L << 24)) != 0;
        bool isRepeat = (lp & (1L << 30)) != 0;

        if (!WinFormsKeyMapper.TryMapToKeyChord(keyData, out KeyChord chord, isExtended))
        {
            return false;
        }

        EffectiveInputBindings effective = _skiaView.EffectiveInputBindings;
        bool isSaveStateAction =
            effective.MatchesKeyboard(GameAction.SaveState, chord) ||
            effective.MatchesKeyboard(GameAction.LoadState, chord) ||
            effective.MatchesKeyboard(GameAction.SaveSlotPrev, chord) ||
            effective.MatchesKeyboard(GameAction.SaveSlotNext, chord);
        bool isUndoAction = effective.MatchesKeyboard(GameAction.Undo, chord);
        bool isFullscreenAction = effective.MatchesKeyboard(GameAction.ToggleFullscreen, chord);
        bool isScrollBottomAction = effective.MatchesKeyboard(GameAction.ScrollToBottom, chord);

        if (!isSaveStateAction && !isUndoAction && !isFullscreenAction && !isScrollBottomAction)
        {
            return false;
        }

        if (ShouldYieldGlobalHotkeyToTextBox(chord))
        {
            return false;
        }

        if (isScrollBottomAction)
        {
            if (_isLoading || _session is null)
            {
                return false;
            }

            DismissOpenMenuDropdowns();
            _skiaView.ScrollToBottom();
            return true;
        }

        if (isSaveStateAction || isUndoAction)
        {
            if (_isLoading)
            {
                return true;
            }

            if (_session is null)
            {
                return false;
            }
        }

        DismissOpenMenuDropdowns();
        _skiaView.SyncInputBuffer(_inputTextBox.Text);
        return _skiaView.HandleExternalKeyDown(chord, isComposing: false, isRepeat: isRepeat);
    }

    private void OnSkiaHostActionRequested(object? sender, InputCommand cmd)
    {
        if (_isClosing || IsDisposed || Disposing || _isSettingsDialogOpen)
        {
            return;
        }

        switch (cmd.Kind)
        {
            case InputCommandKind.Undo:
                PerformManualUndo();
                break;

            case InputCommandKind.SaveState:
                _ = PerformSaveStateAsync();
                break;

            case InputCommandKind.LoadState:
                _ = PerformLoadStateAsync();
                break;

            case InputCommandKind.SaveSlotPrev:
                SwitchSaveStateSlot(delta: -1);
                break;

            case InputCommandKind.SaveSlotNext:
                SwitchSaveStateSlot(delta: +1);
                break;

            case InputCommandKind.ToggleFullscreen:
                ToggleFullscreen();
                break;

            case InputCommandKind.SubmitInputBuffer:
                SubmitCurrentInputTextBox();
                break;

            case InputCommandKind.FocusTextInput:
            case InputCommandKind.OpenNativeIme:
                SyncFocusForCurrentMode(forceInputBox: true);
                break;

            case InputCommandKind.ClearInput:
                _historyCursor = -1;
                SetInputTextBoxFromController(string.Empty);
                break;

            case InputCommandKind.BackspaceInput:
            case InputCommandKind.SetInputText:
            case InputCommandKind.AppendInputText:
                // HyperaSkiaControl already updated PendingInputText and engine.TextBoxText before raising this event.
                SetInputTextBoxFromController(_skiaView.PendingInputText);
                break;
        }
    }

    private void OnSkiaContentUpdated(object? sender, EventArgs e) => OnEngineContentUpdated();

    private void OnSkiaInputStateChanged(object? sender, EventArgs e) => OnSkiaInputStateChanged();

    private void OnSkiaInputStateChanged()
    {
        if (_isClosing || IsDisposed || Disposing)
        {
            return;
        }

        UpdateInputBarControlsState();
        SyncFocusForCurrentMode();
    }

    private void UpdateInputBarControlsState()
    {
        if (_isClosing || IsDisposed || Disposing)
        {
            return;
        }

        bool showBadge =
            _inputPref.KeyboardMode == KeyboardInputMode.Modern ||
            _skiaView.LastInputDevice == LastInputDevice.Gamepad;

        string badgeToken = _skiaView.ActiveBadgeText;
        (string key, string tooltipKey, Color fg, Color bg, Color border) = badgeToken switch
        {
            "PAD" => (
                "settings.input.badge.pad",
                "settings.input.badge.padTooltip",
                Color.FromArgb(251, 191, 36),
                Color.FromArgb(42, 34, 16),
                Color.FromArgb(180, 128, 30)),
            "NAV" => (
                "settings.input.badge.nav",
                "settings.input.badge.navTooltip",
                Color.FromArgb(45, 212, 191),
                Color.FromArgb(15, 36, 38),
                Color.FromArgb(20, 184, 166)),
            _ => (
                "settings.input.badge.input",
                "settings.input.badge.inputTooltip",
                Color.FromArgb(147, 197, 253),
                Color.FromArgb(20, 32, 50),
                Color.FromArgb(59, 130, 246)),
        };

        string badgeLabel = StandaloneInputLocalization.Get(key);
        bool textChanged = !string.Equals(_inputModeBadgeLabel.Text, badgeLabel, StringComparison.Ordinal);
        if (textChanged)
        {
            _inputModeBadgeLabel.Text = badgeLabel;
        }

        if (_inputModeBadgeLabel.ForeColor != fg) _inputModeBadgeLabel.ForeColor = fg;
        if (_inputModeBadgeLabel.BackColor != bg) _inputModeBadgeLabel.BackColor = bg;
        if (_inputModeBadgeBorder != border)
        {
            _inputModeBadgeBorder = border;
            _inputModeBadgeLabel.Invalidate();
        }

        string tooltipText = StandaloneInputLocalization.Get(tooltipKey);
        SetInputBarToolTip(_inputModeBadgeLabel, tooltipText);

        _inputModeBadgeLabel.Visible = showBadge;

        if (textChanged && showBadge)
        {
            UpdateInputBarHeight();
        }

        UpdateOskButtonVisualState();
    }

    private void UpdateOskButtonVisualState()
    {
        bool isButtonOnly =
            _session?.Engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest.IsButtonOnly: true };
        bool canUseOsk = _session is not null && !_isLoading && !isButtonOnly;
        _toggleOskButton.Enabled = canUseOsk;

        bool oskOpen = _skiaView.IsOskOpen;
        _toggleOskButton.BackColor = oskOpen
            ? Color.FromArgb(15, 118, 110)
            : Color.FromArgb(26, 30, 38);
        _toggleOskButton.ForeColor = oskOpen
            ? Color.White
            : canUseOsk ? Color.FromArgb(210, 220, 234) : Color.FromArgb(96, 106, 122);
        _toggleOskButton.FlatAppearance.BorderColor = oskOpen
            ? Color.FromArgb(45, 212, 191)
            : Color.FromArgb(52, 62, 78);
    }

    private void OnInputModeBadgePaint(object? sender, PaintEventArgs e)
    {
        using var borderPen = new Pen(_inputModeBadgeBorder, 1f);
        e.Graphics.DrawRectangle(borderPen, 0, 0, _inputModeBadgeLabel.Width - 1, _inputModeBadgeLabel.Height - 1);
    }

    private void OnSubmitInputButtonClick(object? sender, EventArgs e)
    {
        if (_session is null || _isLoading || _skiaView.IsCapturingBinding)
        {
            return;
        }

        _skiaView.SyncInputBuffer(_inputTextBox.Text);
        _skiaView.NotifySubmitButtonClicked();
    }

    private void OnToggleOskButtonClick(object? sender, EventArgs e)
    {
        if (_session is null || _isLoading || _skiaView.IsCapturingBinding)
        {
            return;
        }

        _skiaView.SyncInputBuffer(_inputTextBox.Text);
        _skiaView.ToggleOsk();
    }

    private void SyncFocusForCurrentMode(bool forceInputBox = false)
    {
        if (_isClosing || IsDisposed || Disposing || !Visible || _isLoading || _isMenuOpen || _isSettingsDialogOpen || _skiaView.IsCapturingBinding)
        {
            return;
        }

        if (ActiveForm != this)
        {
            return;
        }

        if (_inputPref.KeyboardMode == KeyboardInputMode.Legacy)
        {
            if (_inputTextBox.ImeMode != ImeMode.Inherit)
            {
                _inputTextBox.ImeMode = ImeMode.Inherit;
            }

            if (_inputTextBox.Enabled && _inputTextBox.Visible && !_inputTextBox.Focused)
            {
                _inputTextBox.Focus();
            }

            return;
        }

        // Modern mode: SceneFocus drives focus placement and IME state.
        InputRequest? pending = _session?.Engine is { Status: EngineStepStatus.WaitingInput } eng
            ? eng.PendingInputRequest
            : null;
        bool isButtonOnly = pending is { IsButtonOnly: true };
        bool isNumericPrompt = pending is { Kind: InputRequestKind.IntValue or InputRequestKind.OneInt };

        if (_skiaView.IsOskOpen)
        {
            if (_skiaView.ImeMode != ImeMode.Disable)
            {
                _skiaView.ImeMode = ImeMode.Disable;
            }

            if (_skiaView.CanFocus && !_skiaView.Focused)
            {
                _skiaView.Focus();
            }

            return;
        }

        bool wantInputBox = !isButtonOnly && (forceInputBox || _skiaView.SceneFocus.Kind == SceneFocusKind.InputBox);
        if (wantInputBox)
        {
            ImeMode desiredIme = isNumericPrompt ? ImeMode.Disable : ImeMode.Inherit;
            if (_inputTextBox.ImeMode != desiredIme)
            {
                _inputTextBox.ImeMode = desiredIme;
            }

            if (_inputTextBox.Enabled && _inputTextBox.Visible && !_inputTextBox.Focused)
            {
                _inputTextBox.Focus();
            }
        }
        else
        {
            if (_skiaView.ImeMode != ImeMode.Disable)
            {
                _skiaView.ImeMode = ImeMode.Disable;
            }

            if (_skiaView.CanFocus && !_skiaView.Focused)
            {
                _skiaView.Focus();
            }
        }
    }

    private void SetInputTextBoxFromController(string text)
    {
        if (string.Equals(_inputTextBox.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        _syncingTextBox = true;
        try
        {
            _inputTextBox.Text = text;
            _inputTextBox.SelectionStart = _inputTextBox.Text.Length;
        }
        finally
        {
            _syncingTextBox = false;
        }
    }

    private void SubmitCurrentInputTextBox()
    {
        if (_session is null || _isLoading)
        {
            return;
        }

        string submitted = _inputTextBox.Text;
        if (!string.IsNullOrEmpty(submitted) &&
            (_inputHistory.Count == 0 || !string.Equals(_inputHistory[^1], submitted, StringComparison.Ordinal)))
        {
            _inputHistory.Add(submitted);
            if (_inputHistory.Count > 200)
            {
                _inputHistory.RemoveAt(0);
            }
        }

        _historyCursor = -1;
        _syncingTextBox = true;
        try
        {
            _inputTextBox.Clear();
            _session.Engine.TextBoxText = string.Empty;
        }
        finally
        {
            _syncingTextBox = false;
        }

        _skiaView.SyncInputBuffer(string.Empty);
        _skiaView.SubmitLineInput(submitted);
    }

    private void OnEngineContentUpdated()
    {
        if (_isClosing || IsDisposed || Disposing || _session is null)
        {
            return;
        }

        EmueraEngine engine = _session.Engine;

        // Keep WindowTitle synced with runtime WINDOW_TITLE mutations (respecting privacy override)
        RefreshWindowTitle();

        // Sync SETTEXTBOX / CLEARTEXTBOX from engine into the WinForms TextBox and shared controller buffer
        if (!string.Equals(_inputTextBox.Text, engine.TextBoxText, StringComparison.Ordinal))
        {
            SetInputTextBoxFromController(engine.TextBoxText ?? string.Empty);
            _skiaView.SyncInputBuffer(_inputTextBox.Text);
        }

        SyncScrollBarFromView();
        UpdateStatusBadge(engine);
        UpdateInputBarControlsState();
        if (_replayRecorder is { IsRecording: true })
        {
            UpdateReplayUiState();
        }
    }

    private void UpdateStatusBadge(EmueraEngine engine)
    {
        _nonSessionStatusKey = null;
        string text = engine.Status switch
        {
            EngineStepStatus.Running or EngineStepStatus.Yielded => StandaloneInputLocalization.Get("standalone.status.running"),
            EngineStepStatus.Faulted => StandaloneInputLocalization.Get("standalone.status.faulted"),
            EngineStepStatus.Completed => StandaloneInputLocalization.Get("standalone.status.completed"),
            EngineStepStatus.WaitingInput when engine.PendingInputRequest is { } req => FormatWaitingStatus(req),
            _ => StandaloneInputLocalization.Get("standalone.status.ready"),
        };

        if (!string.Equals(_statusLabel.Text, text, StringComparison.Ordinal))
        {
            _statusLabel.Text = text;
        }

        UpdateUndoMenuState(engine);
    }

    private void UpdateUndoMenuState(EmueraEngine? engine)
    {
        if (engine is null || _isLoading || engine.MaxUndoSteps <= 0)
        {
            _undoMenuItem.Enabled = false;
            _undoMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.edit.undo");
            return;
        }

        _undoMenuItem.Enabled = engine.CanUndo;
        _undoMenuItem.Text = StandaloneInputLocalization.Format(
            "standalone.menu.edit.undoCount",
            engine.UndoCount.ToString(CultureInfo.InvariantCulture),
            engine.MaxUndoSteps.ToString(CultureInfo.InvariantCulture));
    }

    private string FormatWaitingStatus(InputRequest req)
    {
        string baseLabel = req.Kind switch
        {
            InputRequestKind.AnyKey => StandaloneInputLocalization.Get("standalone.status.wait.anyKey"),
            InputRequestKind.TimedWait => StandaloneInputLocalization.Get("standalone.status.wait.timedWait"),
            InputRequestKind.MouseClick => StandaloneInputLocalization.Get("standalone.status.wait.mouseClick"),
            InputRequestKind.OneInt => StandaloneInputLocalization.Get("standalone.status.wait.oneInt"),
            InputRequestKind.OneString => StandaloneInputLocalization.Get("standalone.status.wait.oneString"),
            InputRequestKind.StringValue => StandaloneInputLocalization.Get("standalone.status.wait.stringValue"),
            _ => StandaloneInputLocalization.Get("standalone.status.wait.intValue"),
        };

        long? remMs = _skiaView.RemainingTimeoutMs;
        if (!remMs.HasValue)
        {
            return baseLabel;
        }

        string seconds = (remMs.Value / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        return StandaloneInputLocalization.Format("standalone.status.wait.withTimer", baseLabel, seconds);
    }

    private void SyncScrollBarFromView()
    {
        int maxScroll = _skiaView.MaxScrollbackOffset;
        int currentScroll = Math.Clamp(_skiaView.ScrollbackOffset, 0, maxScroll);
        if (maxScroll == _lastScrollMax && currentScroll == _lastScrollCurrent)
        {
            return;
        }

        _lastScrollMax = maxScroll;
        _lastScrollCurrent = currentScroll;

        _syncingScrollBar = true;
        try
        {
            if (maxScroll <= 0)
            {
                _scrollBar.Enabled = false;
                _scrollBar.Minimum = 0;
                _scrollBar.Maximum = 0;
                _scrollBar.Value = 0;
            }
            else
            {
                int large = Math.Max(1, Math.Min(20, maxScroll));
                _scrollBar.Enabled = true;
                _scrollBar.Minimum = 0;
                _scrollBar.LargeChange = large;
                _scrollBar.Maximum = maxScroll + large - 1;
                // Bottom of scrollbar == ScrollbackOffset 0 (latest lines)
                _scrollBar.Value = Math.Clamp(maxScroll - currentScroll, 0, maxScroll);
            }
        }
        finally
        {
            _syncingScrollBar = false;
        }
    }

    private void OnScrollBarValueChanged(object? sender, EventArgs e)
    {
        if (_syncingScrollBar)
        {
            return;
        }

        int maxScroll = _skiaView.MaxScrollbackOffset;
        int nextOffset = Math.Clamp(maxScroll - _scrollBar.Value, 0, maxScroll);
        _skiaView.ScrollbackOffset = nextOffset;
    }

    private void OnInputTextBoxTextChanged(object? sender, EventArgs e)
    {
        if (_syncingTextBox)
        {
            return;
        }

        _skiaView.SyncInputBuffer(_inputTextBox.Text);
        if (_session is not null)
        {
            _session.Engine.TextBoxText = _inputTextBox.Text;
        }
    }

    private void OnInputTextBoxMouseDown(object? sender, MouseEventArgs e)
    {
        if (_session is null || _isLoading || _skiaView.IsCapturingBinding || e.Button != MouseButtons.Left)
        {
            return;
        }

        _skiaView.SyncInputBuffer(_inputTextBox.Text);
        _skiaView.NotifyInputBoxClicked(isTouch: false);
    }

    private void OnInputTextBoxMouseWheel(object? sender, MouseEventArgs e)
    {
        if (_session is null || _isLoading)
        {
            return;
        }

        _skiaView.HandleMouseWheelDelta(e.Delta);

        if (e is HandledMouseEventArgs handled)
        {
            handled.Handled = true;
        }
    }

    private void OnInputTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        _inputTextBox.ConsumeLastKeyDownFlags(out bool isExtended, out bool isRepeat);

        if (_session is null || _skiaView.IsCapturingBinding || _isSettingsDialogOpen)
        {
            return;
        }

        // IME composition guard: pass all keys straight to the active system IME.
        if (_inputTextBox.IsImeComposing || WinFormsKeyMapper.IsImeProcessKey(e.KeyCode))
        {
            return;
        }

        _skiaView.SyncInputBuffer(_inputTextBox.Text);

        if (WinFormsKeyMapper.TryMapToKeyChord(e, out KeyChord chord, isExtended))
        {
            bool yieldGlobalHotkey = !_skiaView.IsOskOpen && ShouldYieldGlobalHotkeyToTextBox(chord, fromInputTextBox: true);
            if (!yieldGlobalHotkey && _skiaView.HandleExternalKeyDown(chord, isComposing: false, isRepeat: isRepeat))
            {
                e.SuppressKeyPress = true;
                e.Handled = true;
                return;
            }

            // In Legacy mode, still honor re-bound ScrollUp/ScrollDown when non-bare-printable.
            if (_inputPref.KeyboardMode == KeyboardInputMode.Legacy && !chord.IsBarePrintableKey)
            {
                EffectiveInputBindings effective = _skiaView.EffectiveInputBindings;
                if (effective.MatchesKeyboard(GameAction.ScrollUp, chord))
                {
                    _skiaView.ScrollBy(_inputPref.ScrollLinesPerStep);
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    return;
                }

                if (effective.MatchesKeyboard(GameAction.ScrollDown, chord))
                {
                    _skiaView.ScrollBy(-_inputPref.ScrollLinesPerStep);
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    return;
                }
            }
        }

        // In Modern mode, Submit/Clear/Up/Down/Scroll/Wait are already handled by InteractiveInputController above.
        if (_inputPref.KeyboardMode == KeyboardInputMode.Modern)
        {
            return;
        }

        // Legacy keyboard behavior (100% preserved default).
        switch (e.KeyCode)
        {
            case Keys.Enter:
                SubmitCurrentInputTextBox();
                e.SuppressKeyPress = true;
                e.Handled = true;
                return;

            case Keys.Escape:
                _inputTextBox.Clear();
                _historyCursor = -1;
                e.SuppressKeyPress = true;
                e.Handled = true;
                return;

            case Keys.Up when _inputHistory.Count > 0:
                _historyCursor = _historyCursor < 0 ? _inputHistory.Count - 1 : Math.Max(0, _historyCursor - 1);
                _inputTextBox.Text = _inputHistory[_historyCursor];
                _inputTextBox.SelectionStart = _inputTextBox.Text.Length;
                e.Handled = true;
                return;

            case Keys.Down when _inputHistory.Count > 0 && _historyCursor >= 0:
                _historyCursor++;
                if (_historyCursor >= _inputHistory.Count)
                {
                    _historyCursor = -1;
                    _inputTextBox.Clear();
                }
                else
                {
                    _inputTextBox.Text = _inputHistory[_historyCursor];
                    _inputTextBox.SelectionStart = _inputTextBox.Text.Length;
                }

                e.Handled = true;
                return;
        }

        if (_inputTextBox.TextLength == 0 &&
            _session.Engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest.Kind: InputRequestKind.AnyKey or InputRequestKind.MouseClick } &&
            e.Modifiers == Keys.None &&
            !WinFormsKeyMapper.IsModifierKey(e.KeyCode) &&
            e.KeyCode != Keys.F12 &&
            !(WinFormsKeyMapper.TryMapToKeyChord(e, out KeyChord immediateChord, isExtended) &&
              IsConfiguredGlobalHotkey(immediateChord) &&
              !ShouldYieldGlobalHotkeyToTextBox(immediateChord, fromInputTextBox: true)))
        {
            if (_skiaView.TrySubmitImmediateKey(e.KeyCode))
            {
                e.SuppressKeyPress = true;
                e.Handled = true;
            }
        }
    }

    private void OnInputTextBoxKeyUp(object? sender, KeyEventArgs e)
    {
        bool isExtended = _inputTextBox.ConsumeLastKeyUpExtended();
        if (!_skiaView.IsCapturingBinding && WinFormsKeyMapper.TryMapToKeyChord(e, out KeyChord chord, isExtended))
        {
            _skiaView.HandleExternalKeyUp(chord);
        }
    }

    private void OnInputTextBoxKeyPress(object? sender, KeyPressEventArgs e)
    {
        if (e.Handled || _skiaView.IsCapturingBinding || _inputTextBox.IsImeComposing || char.IsControl(e.KeyChar) || _session is null)
        {
            return;
        }

        if (_skiaView.IsOskOpen)
        {
            _skiaView.CloseOsk(focusInputBox: true);
            e.Handled = true;
            return;
        }

        if (_inputPref.KeyboardMode == KeyboardInputMode.Modern &&
            _skiaView.SceneFocus.Kind == SceneFocusKind.ConsoleButton &&
            _session.Engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest.Kind: InputRequestKind.IntValue or InputRequestKind.OneInt or InputRequestKind.StringValue or InputRequestKind.OneString })
        {
            e.Handled = true;
            return;
        }

        if (_inputTextBox.TextLength == 0 &&
            _session.Engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest.Kind: InputRequestKind.OneInt or InputRequestKind.OneString or InputRequestKind.AnyKey })
        {
            if (_skiaView.TrySubmitImmediateChar(e.KeyChar))
            {
                e.Handled = true;
            }
        }
    }

    private bool ShouldYieldGlobalHotkeyToTextBox(KeyChord chord, bool fromInputTextBox = false)
    {
        EffectiveInputBindings effective = _skiaView.EffectiveInputBindings;
        bool isUndo = effective.MatchesKeyboard(GameAction.Undo, chord);
        bool isGlobalOrScrollBottom =
            isUndo ||
            effective.MatchesKeyboard(GameAction.SaveState, chord) ||
            effective.MatchesKeyboard(GameAction.LoadState, chord) ||
            effective.MatchesKeyboard(GameAction.SaveSlotPrev, chord) ||
            effective.MatchesKeyboard(GameAction.SaveSlotNext, chord) ||
            effective.MatchesKeyboard(GameAction.ToggleFullscreen, chord) ||
            effective.MatchesKeyboard(GameAction.ScrollToBottom, chord);
        if (!isGlobalOrScrollBottom)
        {
            return false;
        }

        bool textBoxActive = fromInputTextBox || _inputTextBox.Focused;
        bool isEditingText =
            _skiaView.IsOskOpen ||
            _skiaView.SceneFocus.Kind == SceneFocusKind.InputBox ||
            (textBoxActive && _inputPref.KeyboardMode == KeyboardInputMode.Legacy);
        if (chord.IsBarePrintableKey && isEditingText)
        {
            return true;
        }

        // Ctrl+Z special rule: allow native TextBox undo when editing a non-empty input box with OSK closed.
        // Alt+ArrowLeft always triggers game Undo.
        return isUndo &&
               chord.Modifiers == KeyModifiers.Ctrl &&
               string.Equals(chord.Code, "KeyZ", StringComparison.Ordinal) &&
               !_skiaView.IsOskOpen &&
               _inputTextBox.TextLength > 0 &&
               (_skiaView.SceneFocus.Kind == SceneFocusKind.InputBox ||
                (_inputPref.KeyboardMode == KeyboardInputMode.Legacy && textBoxActive));
    }

    private bool IsConfiguredGlobalHotkey(KeyChord chord)
    {
        EffectiveInputBindings effective = _skiaView.EffectiveInputBindings;
        return effective.MatchesKeyboard(GameAction.Undo, chord) ||
               effective.MatchesKeyboard(GameAction.SaveState, chord) ||
               effective.MatchesKeyboard(GameAction.LoadState, chord) ||
               effective.MatchesKeyboard(GameAction.SaveSlotPrev, chord) ||
               effective.MatchesKeyboard(GameAction.SaveSlotNext, chord) ||
               effective.MatchesKeyboard(GameAction.ToggleFullscreen, chord);
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (_skiaView.IsCapturingBinding || _isSettingsDialogOpen)
        {
            return;
        }

        if (WinFormsKeyMapper.TryMapToKeyChord(e, out KeyChord chord) &&
            !chord.IsBarePrintableKey &&
            IsConfiguredGlobalHotkey(chord))
        {
            return;
        }

        _session?.Engine.SetKeyState((int)e.KeyCode, true);

        // Legacy mode only: if user starts typing while the Skia canvas has focus, route smoothly to the input box.
        if (_inputPref.KeyboardMode == KeyboardInputMode.Legacy &&
            !_skiaView.IsOskOpen &&
            !_inputTextBox.Focused &&
            e.Modifiers == Keys.None &&
            _session?.Engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest.Kind: InputRequestKind.IntValue or InputRequestKind.StringValue } &&
            ((e.KeyCode >= Keys.D0 && e.KeyCode <= Keys.D9) ||
             (e.KeyCode >= Keys.NumPad0 && e.KeyCode <= Keys.NumPad9) ||
             (e.KeyCode >= Keys.A && e.KeyCode <= Keys.Z) ||
             e.KeyCode is Keys.OemMinus or Keys.Subtract))
        {
            _inputTextBox.Focus();
        }
    }

    private void OnGlobalKeyUp(object? sender, KeyEventArgs e)
    {
        if (_skiaView.IsCapturingBinding || _isSettingsDialogOpen)
        {
            return;
        }

        _session?.Engine.SetKeyState((int)e.KeyCode, false);

        // Ensure releasing CancelOrSkip/FastForwardSkip always clears latches even when focus shifted away from _skiaView.
        if (!_skiaView.Focused && !_inputTextBox.Focused && WinFormsKeyMapper.TryMapToKeyChord(e, out KeyChord chord))
        {
            _skiaView.HandleExternalKeyUp(chord);
        }
    }

    private void OnUndoLastInputClick(object? sender, EventArgs e) => PerformManualUndo();

    private void PerformManualUndo()
    {
        if (_isLoading || _session is null || !_session.Engine.CanUndo)
        {
            return;
        }

        if (_skiaView.TryUndoEngine())
        {
            _historyCursor = -1;
            SetInputTextBoxFromController(_session.Engine.TextBoxText ?? string.Empty);
            _skiaView.SyncInputBuffer(_inputTextBox.Text);
            UpdateInputBarControlsState();
            SyncFocusForCurrentMode();
        }
    }

    private void OnEngineFaulted(object? sender, Exception ex)
    {
        if (_session is null)
        {
            return;
        }

        EmueraEngine engine = _session.Engine;
        string details = StandaloneGameSession.FormatRuntimeFault(ex, engine, localize: true);
        Hypera.Persistence.Replay.ReplayFaultSummary faultSummary = Hypera.Runtime.Replay.MinimalReproExporter.CaptureFaultSummary(engine, ex);
        _lastFaultSummary = faultSummary;
        bool canUndo = engine.CanUndo;
        bool autoRollback = _undoPref.AutoRollbackOnError && canUndo;

        BeginInvoke(() =>
        {
            if (IsDisposed || _session is null || !ReferenceEquals(_session.Engine, engine))
            {
                return;
            }

            if (autoRollback && _skiaView.TryUndoEngine())
            {
                _lastFaultWasAutoRolledBack = true;
                SetInputTextBoxFromController(engine.TextBoxText ?? string.Empty);
                _skiaView.SyncInputBuffer(_inputTextBox.Text);
                string banner = StandaloneInputLocalization.Get("standalone.dialog.runtimeFault.rollbackBanner") + "\r\n\r\n";
                using var dlg = new DiagnosticsDialog(
                    StandaloneInputLocalization.Get("standalone.dialog.runtimeFault.titleRollback"),
                    banner + details,
                    showRestartButton: true,
                    onExportMinimalRepro: () => ExportMinimalReproInteractive(faultSummary, wasAutoRolledBack: true));
                if (dlg.ShowDialog(this) == DialogResult.Retry)
                {
                    RestartCurrentTarget();
                }
                else
                {
                    SyncFocusForCurrentMode();
                }

                return;
            }

            _lastFaultWasAutoRolledBack = false;
            using var fallbackDlg = new DiagnosticsDialog(
                StandaloneInputLocalization.Get("standalone.dialog.runtimeFault.title"),
                details,
                showRestartButton: true,
                showUndoButton: canUndo,
                onExportMinimalRepro: () => ExportMinimalReproInteractive(faultSummary, wasAutoRolledBack: false));
            DialogResult res = fallbackDlg.ShowDialog(this);
            if (res == DialogResult.Retry)
            {
                RestartCurrentTarget();
            }
            else if (res == DialogResult.Ignore)
            {
                PerformManualUndo();
            }
        });
    }

    /// <summary>
    /// <see cref="TextBox"/> subclass tracking Win32 IME composition (<c>WM_IME_STARTCOMPOSITION</c> /
    /// <c>WM_IME_ENDCOMPOSITION</c>) and <c>lParam</c> extended/repeat flags without P/Invoke.
    /// </summary>
    private sealed class ImeAwareTextBox : TextBox
    {
        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;
        private const int WmImeStartComposition = 0x010D;
        private const int WmImeEndComposition = 0x010E;

        private bool _lastKeyDownExtended;
        private bool _lastKeyDownRepeat;
        private bool _lastKeyUpExtended;

        public bool IsImeComposing { get; private set; }

        public void ConsumeLastKeyDownFlags(out bool isExtended, out bool isRepeat)
        {
            isExtended = _lastKeyDownExtended;
            isRepeat = _lastKeyDownRepeat;
            _lastKeyDownExtended = false;
            _lastKeyDownRepeat = false;
        }

        public bool ConsumeLastKeyUpExtended()
        {
            bool ext = _lastKeyUpExtended;
            _lastKeyUpExtended = false;
            return ext;
        }

        protected override bool IsInputKey(Keys keyData) =>
            (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Escape or Keys.Enter or Keys.Return
                || base.IsInputKey(keyData);

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WmImeStartComposition:
                    IsImeComposing = true;
                    break;
                case WmImeEndComposition:
                    IsImeComposing = false;
                    break;
                case WmKeyDown:
                case WmSysKeyDown:
                {
                    long lp = m.LParam.ToInt64();
                    _lastKeyDownExtended = (lp & (1L << 24)) != 0;
                    _lastKeyDownRepeat = (lp & (1L << 30)) != 0;
                    break;
                }
                case WmKeyUp:
                case WmSysKeyUp:
                    _lastKeyUpExtended = (m.LParam.ToInt64() & (1L << 24)) != 0;
                    break;
            }

            base.WndProc(ref m);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            IsImeComposing = false;
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            IsImeComposing = false;
            base.OnHandleDestroyed(e);
        }
    }

    /// <summary>
    /// Mouse/touch-only compact button excluded from keyboard tab order and focus stealing.
    /// </summary>
    private sealed class NonSelectableButton : Button
    {
        public NonSelectableButton()
        {
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }
    }
}
