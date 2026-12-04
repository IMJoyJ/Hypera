using System.Globalization;
using System.Windows.Forms;
using Hypera.Runtime;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private void OnEngineContentUpdated()
    {
        if (_session is null)
        {
            return;
        }

        EmueraEngine engine = _session.Engine;

        // Keep WindowTitle synced with runtime WINDOW_TITLE mutations
        string title = _session.GetEffectiveWindowTitle();
        if (!string.Equals(Text, title, StringComparison.Ordinal))
        {
            Text = title;
        }

        // Sync SETTEXTBOX / CLEARTEXTBOX from engine into the WinForms TextBox
        if (!string.Equals(_inputTextBox.Text, engine.TextBoxText, StringComparison.Ordinal))
        {
            _syncingTextBox = true;
            try
            {
                _inputTextBox.Text = engine.TextBoxText;
                _inputTextBox.SelectionStart = _inputTextBox.Text.Length;
            }
            finally
            {
                _syncingTextBox = false;
            }
        }

        SyncScrollBarFromView();
        UpdateStatusBadge(engine);
    }

    private void UpdateStatusBadge(EmueraEngine engine)
    {
        string text = engine.Status switch
        {
            EngineStepStatus.Running or EngineStepStatus.Yielded => "Running...",
            EngineStepStatus.Faulted => "Faulted",
            EngineStepStatus.Completed => "Completed",
            EngineStepStatus.WaitingInput when engine.PendingInputRequest is { } req => FormatWaitingStatus(req),
            _ => "Ready",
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
            _undoMenuItem.Text = "&Undo Last Input";
            return;
        }

        _undoMenuItem.Enabled = engine.CanUndo;
        _undoMenuItem.Text = $"&Undo Last Input ({engine.UndoCount}/{engine.MaxUndoSteps})";
    }

    private string FormatWaitingStatus(InputRequest req)
    {
        long? remMs = _skiaView.RemainingTimeoutMs;
        string timerSuffix = remMs.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $" ({remMs.Value / 1000.0:0.0}s)")
            : string.Empty;

        return req.Kind switch
        {
            InputRequestKind.AnyKey => "WAIT" + timerSuffix,
            InputRequestKind.TimedWait => "TWAIT" + timerSuffix,
            InputRequestKind.MouseClick => "MOUSE/KEY" + timerSuffix,
            InputRequestKind.OneInt => "ONEINPUT" + timerSuffix,
            InputRequestKind.OneString => "ONEINPUTS" + timerSuffix,
            InputRequestKind.StringValue => "INPUTS" + timerSuffix,
            _ => "INPUT" + timerSuffix,
        };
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
        if (_syncingTextBox || _session is null)
        {
            return;
        }

        _session.Engine.TextBoxText = _inputTextBox.Text;
    }

    private void OnInputTextBoxMouseWheel(object? sender, MouseEventArgs e)
    {
        if (_session is null || _isLoading)
        {
            return;
        }

        int linesPerNotch = Math.Max(1, _session.Engine.Options.ScrollHeight);
        int deltaLines = (e.Delta / 120) * linesPerNotch;
        if (deltaLines != 0)
        {
            _skiaView.ScrollBy(deltaLines);
        }

        if (e is HandledMouseEventArgs handled)
        {
            handled.Handled = true;
        }
    }

    private void OnInputTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        switch (e.KeyCode)
        {
            case Keys.Enter:
            {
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
                _inputTextBox.Clear();
                _session.Engine.TextBoxText = string.Empty;
                _syncingTextBox = false;

                _skiaView.SubmitLineInput(submitted);
                e.SuppressKeyPress = true;
                e.Handled = true;
                return;
            }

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

            case Keys.PageUp:
                _skiaView.ScrollBy(5);
                e.Handled = true;
                return;

            case Keys.PageDown:
                _skiaView.ScrollBy(-5);
                e.Handled = true;
                return;
        }

        if (_inputTextBox.TextLength == 0 &&
            _session.Engine is { Status: EngineStepStatus.WaitingInput, PendingInputRequest.Kind: InputRequestKind.AnyKey or InputRequestKind.MouseClick } &&
            e.Modifiers == Keys.None &&
            e.KeyCode is not (Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.F2 or Keys.F4 or Keys.F6 or Keys.F7 or Keys.F11 or Keys.F12))
        {
            if (_skiaView.TrySubmitImmediateKey(e.KeyCode))
            {
                e.SuppressKeyPress = true;
                e.Handled = true;
            }
        }
    }

    private void OnInputTextBoxKeyPress(object? sender, KeyPressEventArgs e)
    {
        if (char.IsControl(e.KeyChar) || _session is null)
        {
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

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsSaveStateHotkey(e.KeyData))
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }

        if (e.Modifiers == Keys.Control &&
            e.KeyCode == Keys.Z &&
            !_isLoading &&
            !(_inputTextBox.Focused && _inputTextBox.TextLength > 0) &&
            _session?.Engine.CanUndo == true)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            PerformManualUndo();
            return;
        }

        _session?.Engine.SetKeyState((int)e.KeyCode, true);

        // If user starts typing while the Skia canvas has focus, route smoothly to the Emuera input box
        if (!_inputTextBox.Focused &&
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
        if (IsSaveStateHotkey(e.KeyData))
        {
            return;
        }

        _session?.Engine.SetKeyState((int)e.KeyCode, false);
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
            _inputTextBox.Clear();
            FocusInputTextBox();
        }
    }

    private void OnEngineFaulted(object? sender, Exception ex)
    {
        if (_session is null)
        {
            return;
        }

        EmueraEngine engine = _session.Engine;
        string details = StandaloneGameSession.FormatRuntimeFault(ex, engine);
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
                _inputTextBox.Clear();
                string banner = "[Auto-Rollback] Engine state has been restored to before your last input. Close this dialog to continue.\r\n\r\n";
                using var dlg = new DiagnosticsDialog(
                    "Hypera Runtime Fault (Auto-Rolled Back)",
                    banner + details,
                    showRestartButton: true);
                if (dlg.ShowDialog(this) == DialogResult.Retry)
                {
                    RestartCurrentTarget();
                }
                else
                {
                    FocusInputTextBox();
                }

                return;
            }

            using var fallbackDlg = new DiagnosticsDialog(
                "Hypera Runtime Fault",
                details,
                showRestartButton: true,
                showUndoButton: canUndo);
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
}
