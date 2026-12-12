using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using Hypera.Runtime;

namespace Hypera.Standalone;

/// <summary>
/// PerMonitorV2 DPI-aware, modeless Debug Console &amp; Side Console window (shortcut <c>F12</c>) displaying
/// real-time engine diagnostics (<c>[INIT]</c>, <c>[FONT]</c>, <c>[VFS]</c>, <c>[GFX]</c>, <c>[FAULT]</c>,
/// <c>[DEBUGPRINT]</c>, <c>[EVAL]</c>, <c>[INSPECT]</c>), live telemetry, filtering, and a multi-line ERB Side Console.
/// </summary>
public sealed class DebugConsoleForm : Form
{
    private const int DefaultLogicalWidth = 1080;
    private const int DefaultLogicalHeight = 680;
    private const int MinLogicalWidth = 680;
    private const int MinLogicalHeight = 440;

    private static readonly string[] s_logCategories = ["ALL", "DEBUGPRINT", "FONT", "VFS", "GFX", "IO", "INIT", "FAULT", "EVAL", "INSPECT"];

    private readonly Label _telemetryLabel;
    private readonly FlowLayoutPanel _toolbar;
    private readonly Label _catLabel;
    private readonly ComboBox _categoryCombo;
    private readonly Label _filterLabel;
    private readonly TextBox _filterTextBox;
    private readonly Button _varEditorBtn;
    private readonly Button _undoBtn;
    private readonly Button _copyBtn;
    private readonly Button _saveBtn;
    private readonly Button _clearBtn;
    private readonly TextBox _logTextBox;
    private readonly Splitter _splitter;
    private readonly Panel _sideConsolePanel;
    private readonly TableLayoutPanel _evalHeaderPanel;
    private readonly Label _evalPrompt;
    private readonly CheckBox _autoUndoCheck;
    private readonly Button _evalBtn;
    private readonly TextBox _evalTextBox;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private readonly List<EngineDebugLogEntry> _entries = [];
    private readonly List<string> _evalHistory = [];

    private StandaloneGameSession? _session;
    private readonly Icon? _defaultWindowIcon;
    private int _evalHistoryCursor = -1;
    private bool _updatingCategoryCombo;
    private int _appliedDpi;
    private bool _hasUserResized;
    private bool _isShown;
    private bool _isApplyingWindowSize;
    private Size _sizeBeforeResize;

    public event Action? EngineMutated;
    public event Action? UndoRequested;
    public event Action? OpenVariableEditorRequested;

    public DebugConsoleForm(int initialDpi = 0)
    {
        int dpi = initialDpi > 0 ? initialDpi : (DeviceDpi > 0 ? DeviceDpi : 96);

        SuspendLayout();
        try
        {
            AutoScaleMode = AutoScaleMode.None;
            _defaultWindowIcon = StandaloneAppIcon.TryLoadDefault();
            if (_defaultWindowIcon is not null)
            {
                Icon = _defaultWindowIcon;
            }

            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(22, 24, 28);
            ForeColor = Color.FromArgb(228, 232, 238);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            ShowInTaskbar = true;

            // 1. Top live telemetry header (full-width bar sized from measured DPI font height)
            _telemetryLabel = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = Color.FromArgb(30, 34, 42),
                ForeColor = Color.FromArgb(142, 208, 236),
                Font = new Font("Consolas", 9.5f, FontStyle.Regular),
            };

            // 2. Wrapping, auto-sized filter & action toolbar (never clips or pushes buttons off-screen)
            _toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.FromArgb(26, 28, 34),
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
            };

            _catLabel = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                ForeColor = Color.FromArgb(204, 210, 222),
            };

            _categoryCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Color.FromArgb(36, 40, 48),
                ForeColor = Color.White,
                Anchor = AnchorStyles.Left,
            };
            _categoryCombo.Items.AddRange(s_logCategories);
            _categoryCombo.SelectedIndex = 0;
            _categoryCombo.SelectedIndexChanged += (_, _) =>
            {
                if (!_updatingCategoryCombo)
                {
                    RebuildLogDisplay();
                }
            };

            _filterLabel = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                ForeColor = Color.FromArgb(204, 210, 222),
            };

            _filterTextBox = new TextBox
            {
                BackColor = Color.FromArgb(16, 18, 22),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Anchor = AnchorStyles.Left,
            };
            _filterTextBox.TextChanged += (_, _) => RebuildLogDisplay();

            _varEditorBtn = CreateToolButton(Color.FromArgb(88, 72, 134));
            _varEditorBtn.Click += (_, _) => OpenVariableEditorRequested?.Invoke();

            _undoBtn = CreateToolButton(Color.FromArgb(148, 92, 30));
            _undoBtn.Enabled = false;
            _undoBtn.Click += (_, _) =>
            {
                if (_session?.Engine.CanUndo == true)
                {
                    if (UndoRequested is not null)
                    {
                        UndoRequested.Invoke();
                    }
                    else
                    {
                        _session.Engine.TryUndo();
                        EngineMutated?.Invoke();
                    }

                    UpdateTelemetry();
                }
            };

            _copyBtn = CreateToolButton(Color.FromArgb(44, 96, 128));
            _copyBtn.Click += OnCopyAllClick;

            _saveBtn = CreateToolButton(Color.FromArgb(52, 72, 92));
            _saveBtn.Click += OnSaveLogClick;

            _clearBtn = CreateToolButton(Color.FromArgb(92, 54, 54));
            _clearBtn.Click += OnClearLogClick;

            _toolbar.Controls.AddRange([_catLabel, _categoryCombo, _filterLabel, _filterTextBox, _varEditorBtn, _undoBtn, _copyBtn, _saveBtn, _clearBtn]);

            // 3. Center scrollable monospace log output
            _logTextBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BackColor = Color.FromArgb(14, 16, 20),
                ForeColor = Color.FromArgb(224, 228, 236),
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 9.5f, FontStyle.Regular),
            };

            _splitter = new Splitter
            {
                Dock = DockStyle.Bottom,
                BackColor = Color.FromArgb(48, 56, 70),
            };

            // 4. Bottom Side Console panel (auto-sized header row + resizable multi-line ERB editor)
            _sideConsolePanel = new Panel
            {
                Dock = DockStyle.Bottom,
                BackColor = Color.FromArgb(20, 22, 28),
            };

            _evalHeaderPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = Color.FromArgb(26, 28, 34),
            };
            _evalHeaderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            _evalHeaderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _evalHeaderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _evalHeaderPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _evalPrompt = new Label
            {
                AutoSize = true,
                AutoEllipsis = true,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = Color.FromArgb(118, 220, 164),
                Font = new Font("Consolas", 9.25f, FontStyle.Bold),
            };

            _autoUndoCheck = new CheckBox
            {
                AutoSize = true,
                Checked = true,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = Color.FromArgb(214, 222, 234),
            };

            _evalBtn = CreateToolButton(Color.FromArgb(46, 118, 84));
            _evalBtn.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            _evalBtn.Click += (_, _) => ExecuteEvalExpression();

            _evalHeaderPanel.Controls.Add(_evalPrompt, 0, 0);
            _evalHeaderPanel.Controls.Add(_autoUndoCheck, 1, 0);
            _evalHeaderPanel.Controls.Add(_evalBtn, 2, 0);

            _evalTextBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                AcceptsReturn = true,
                AcceptsTab = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = false,
                BackColor = Color.FromArgb(14, 16, 20),
                ForeColor = Color.FromArgb(236, 240, 246),
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 9.5f, FontStyle.Regular),
            };
            _evalTextBox.KeyDown += OnEvalKeyDown;

            _sideConsolePanel.Controls.Add(_evalTextBox);
            _sideConsolePanel.Controls.Add(_evalHeaderPanel);

            Controls.Add(_logTextBox);
            Controls.Add(_splitter);
            Controls.Add(_sideConsolePanel);
            Controls.Add(_toolbar);
            Controls.Add(_telemetryLabel);

            ApplyLocalization();
            ApplyDpiMetrics(dpi, applyWindowSize: true);
        }
        finally
        {
            ResumeLayout(performLayout: true);
        }

        StandaloneInputLocalization.LanguageChanged += OnLanguageChanged;

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _refreshTimer.Tick += (_, _) => UpdateTelemetry();
        _refreshTimer.Start();
    }

    private static int ScalePx(int logicalPx, int dpi) =>
        Math.Max(1, (int)Math.Round(logicalPx * (dpi / 96.0)));

    private void ApplyDpiMetrics(int dpi, bool applyWindowSize)
    {
        if (dpi <= 0) dpi = 96;
        _appliedDpi = dpi;

        SuspendLayout();
        try
        {
            int telemetryTextH = TextRenderer.MeasureText("Ag状態", _telemetryLabel.Font).Height;
            _telemetryLabel.Padding = new Padding(ScalePx(10, dpi), 0, ScalePx(10, dpi), 0);
            _telemetryLabel.Height = Math.Max(ScalePx(28, dpi), telemetryTextH + ScalePx(12, dpi));

            _toolbar.Padding = new Padding(ScalePx(8, dpi), ScalePx(6, dpi), ScalePx(8, dpi), ScalePx(6, dpi));
            int padTop = ScalePx(4, dpi);
            int gap = ScalePx(6, dpi);
            _catLabel.Margin = new Padding(0, padTop, ScalePx(4, dpi), padTop);
            _categoryCombo.Width = ScalePx(136, dpi);
            _categoryCombo.Margin = new Padding(0, ScalePx(2, dpi), gap * 2, ScalePx(2, dpi));
            _filterLabel.Margin = new Padding(0, padTop, ScalePx(4, dpi), padTop);
            _filterTextBox.Width = ScalePx(210, dpi);
            _filterTextBox.Margin = new Padding(0, ScalePx(3, dpi), gap * 2, ScalePx(3, dpi));

            int btnPadH = ScalePx(10, dpi);
            int btnPadV = ScalePx(4, dpi);
            Size btnMin = new(ScalePx(72, dpi), ScalePx(28, dpi));
            Padding btnMargin = new(0, ScalePx(2, dpi), gap, ScalePx(2, dpi));
            foreach (Button btn in new[] { _varEditorBtn, _undoBtn, _copyBtn, _saveBtn, _clearBtn })
            {
                btn.Padding = new Padding(btnPadH, btnPadV, btnPadH, btnPadV);
                btn.MinimumSize = btnMin;
                btn.Margin = btnMargin;
            }

            _splitter.Height = ScalePx(6, dpi);
            _splitter.MinExtra = ScalePx(140, dpi);
            _splitter.MinSize = ScalePx(110, dpi);

            if (!_hasUserResized)
            {
                _sideConsolePanel.Height = ScalePx(195, dpi);
            }

            _evalHeaderPanel.Padding = new Padding(ScalePx(8, dpi), ScalePx(5, dpi), ScalePx(8, dpi), ScalePx(5, dpi));
            _evalPrompt.Margin = new Padding(0, ScalePx(4, dpi), ScalePx(10, dpi), ScalePx(4, dpi));
            _autoUndoCheck.Margin = new Padding(0, ScalePx(4, dpi), ScalePx(10, dpi), ScalePx(4, dpi));
            _evalBtn.Padding = new Padding(ScalePx(14, dpi), btnPadV, ScalePx(14, dpi), btnPadV);
            _evalBtn.MinimumSize = new Size(ScalePx(80, dpi), ScalePx(28, dpi));
            _evalBtn.Margin = new Padding(0, ScalePx(1, dpi), 0, ScalePx(1, dpi));

            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int minW = Math.Min(ScalePx(MinLogicalWidth, dpi), Math.Max(320, wa.Width - ScalePx(40, dpi)));
            int minH = Math.Min(ScalePx(MinLogicalHeight, dpi), Math.Max(260, wa.Height - ScalePx(40, dpi)));
            _isApplyingWindowSize = true;
            try
            {
                MinimumSize = new Size(minW, minH);
                if (applyWindowSize && !_hasUserResized)
                {
                    int targetW = Math.Min(ScalePx(DefaultLogicalWidth, dpi), Math.Max(minW, (int)(wa.Width * 0.90)));
                    int targetH = Math.Min(ScalePx(DefaultLogicalHeight, dpi), Math.Max(minH, (int)(wa.Height * 0.88)));
                    Size = new Size(targetW, targetH);
                }
            }
            finally
            {
                _isApplyingWindowSize = false;
            }
        }
        finally
        {
            ResumeLayout(performLayout: true);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (DeviceDpi > 0 && DeviceDpi != _appliedDpi)
        {
            ApplyDpiMetrics(DeviceDpi, applyWindowSize: !_hasUserResized);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _isShown = true;
        if (DeviceDpi > 0 && DeviceDpi != _appliedDpi)
        {
            ApplyDpiMetrics(DeviceDpi, applyWindowSize: !_hasUserResized);
        }
    }

    protected override void OnResizeBegin(EventArgs e)
    {
        base.OnResizeBegin(e);
        _sizeBeforeResize = Size;
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        if (_isShown && !_isApplyingWindowSize && Size != _sizeBeforeResize)
        {
            _hasUserResized = true;
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        int newDpi = e.DeviceDpiNew > 0 ? e.DeviceDpiNew : DeviceDpi;
        _isApplyingWindowSize = true;
        try
        {
            MinimumSize = Size.Empty;
        }
        finally
        {
            _isApplyingWindowSize = false;
        }

        base.OnDpiChanged(e);
        ApplyDpiMetrics(newDpi, applyWindowSize: !_hasUserResized);
    }

    public void ApplyLocalization()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        Text = StandaloneInputLocalization.Get("standalone.debug.title");
        _catLabel.Text = StandaloneInputLocalization.Get("standalone.debug.category");
        _filterLabel.Text = StandaloneInputLocalization.Get("standalone.debug.filter");
        _varEditorBtn.Text = StandaloneInputLocalization.Get("standalone.debug.openVarEditor");
        _undoBtn.Text = StandaloneInputLocalization.Get("standalone.debug.undo");
        _copyBtn.Text = StandaloneInputLocalization.Get("standalone.debug.copyAll");
        _saveBtn.Text = StandaloneInputLocalization.Get("standalone.debug.save");
        _clearBtn.Text = StandaloneInputLocalization.Get("standalone.debug.clear");
        _evalPrompt.Text = StandaloneInputLocalization.Get("standalone.debug.sideConsolePrompt");
        _autoUndoCheck.Text = StandaloneInputLocalization.Get("standalone.debug.autoUndo");
        _evalBtn.Text = StandaloneInputLocalization.Get("standalone.debug.evalRun");
        _evalTextBox.PlaceholderText = StandaloneInputLocalization.Get("standalone.debug.evalPlaceholderMulti");

        string allLabel = StandaloneInputLocalization.Get("standalone.debug.categoryAll");
        if (_categoryCombo.Items.Count > 0 && !string.Equals(_categoryCombo.Items[0]?.ToString(), allLabel, StringComparison.Ordinal))
        {
            int selected = _categoryCombo.SelectedIndex;
            _updatingCategoryCombo = true;
            try
            {
                _categoryCombo.Items[0] = allLabel;
                _categoryCombo.SelectedIndex = selected >= 0 ? selected : 0;
            }
            finally
            {
                _updatingCategoryCombo = false;
            }
        }

        UpdateTelemetry();
    }

    private void OnLanguageChanged()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(ApplyLocalization);
            }
            catch
            {
            }

            return;
        }

        ApplyLocalization();
    }

    public void AttachSession(StandaloneGameSession? session)
    {
        if (ReferenceEquals(_session, session))
        {
            return;
        }

        if (_session is not null)
        {
            _session.Engine.DebugEntryLogged -= OnEngineDebugEntryLogged;
        }

        _session = session;
        _entries.Clear();

        if (_session is not null)
        {
            _entries.AddRange(_session.Engine.TraceLog);
            _session.Engine.DebugEntryLogged += OnEngineDebugEntryLogged;
        }

        RebuildLogDisplay();
        UpdateTelemetry();
    }

    private void OnEngineDebugEntryLogged(EngineDebugLogEntry entry)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(() => AppendEntryOnUiThread(entry));
            }
            catch
            {
                // Window closing concurrently.
            }

            return;
        }

        AppendEntryOnUiThread(entry);
    }

    private void AppendEntryOnUiThread(EngineDebugLogEntry entry)
    {
        if (IsDisposed)
        {
            return;
        }

        if (_entries.Count >= 4000)
        {
            _entries.RemoveRange(0, 1000);
            _entries.Add(entry);
            RebuildLogDisplay();
            return;
        }

        _entries.Add(entry);
        if (MatchesFilter(entry))
        {
            _logTextBox.AppendText(entry.FormatLine() + Environment.NewLine);
        }
    }

    private bool MatchesFilter(EngineDebugLogEntry entry)
    {
        int selectedIndex = _categoryCombo.SelectedIndex;
        string selectedCat = selectedIndex > 0 && selectedIndex < s_logCategories.Length
            ? s_logCategories[selectedIndex]
            : "ALL";
        if (!selectedCat.Equals("ALL", StringComparison.OrdinalIgnoreCase) &&
            !entry.Category.Equals(selectedCat, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string needle = _filterTextBox.Text.Trim();
        if (needle.Length > 0 &&
            !entry.Message.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
            !(entry.SourceLocation?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        return true;
    }

    private void RebuildLogDisplay()
    {
        var sb = new StringBuilder(_entries.Count * 80);
        foreach (EngineDebugLogEntry entry in _entries)
        {
            if (MatchesFilter(entry))
            {
                sb.AppendLine(entry.FormatLine());
            }
        }

        _logTextBox.Text = sb.ToString();
        _logTextBox.SelectionStart = _logTextBox.TextLength;
        _logTextBox.ScrollToCaret();
    }

    private void UpdateTelemetry()
    {
        if (_session is null)
        {
            _undoBtn.Enabled = false;
            _telemetryLabel.Text = StandaloneInputLocalization.Get("standalone.debug.noSession");
            return;
        }

        EmueraEngine e = _session.Engine;
        _undoBtn.Enabled = e.CanUndo;
        string topFrame = e.CallStack.Count > 0
            ? $"@{e.CallStack[^1].FunctionName}"
            : StandaloneInputLocalization.Get("standalone.debug.telemetryIdle");
        int charCount = e.Characters?.Count ?? 0;
        _telemetryLabel.Text = StandaloneInputLocalization.Format(
            "standalone.debug.telemetry",
            e.Status.ToString(),
            topFrame,
            e.Fonts.CustomFontCount.ToString(CultureInfo.InvariantCulture),
            e.Sprites.Count.ToString(CultureInfo.InvariantCulture),
            charCount.ToString(CultureInfo.InvariantCulture),
            e.ConsoleBuffer.LineCount.ToString(CultureInfo.InvariantCulture),
            _entries.Count.ToString(CultureInfo.InvariantCulture));
    }

    private void OnEvalKeyDown(object? sender, KeyEventArgs e)
    {
        bool isMultiLine = _evalTextBox.Text.Contains('\n');
        if (e.KeyCode == Keys.Enter && (e.Control || (!e.Shift && !isMultiLine)))
        {
            ExecuteEvalExpression();
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Up && _evalHistory.Count > 0 && (e.Control || !isMultiLine))
        {
            _evalHistoryCursor = _evalHistoryCursor < 0 ? _evalHistory.Count - 1 : Math.Max(0, _evalHistoryCursor - 1);
            _evalTextBox.Text = _evalHistory[_evalHistoryCursor];
            _evalTextBox.SelectionStart = _evalTextBox.TextLength;
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Down && _evalHistory.Count > 0 && _evalHistoryCursor >= 0 && (e.Control || !isMultiLine))
        {
            _evalHistoryCursor++;
            if (_evalHistoryCursor >= _evalHistory.Count)
            {
                _evalHistoryCursor = -1;
                _evalTextBox.Clear();
            }
            else
            {
                _evalTextBox.Text = _evalHistory[_evalHistoryCursor];
                _evalTextBox.SelectionStart = _evalTextBox.TextLength;
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }
    }

    private void ExecuteEvalExpression()
    {
        string code = _evalTextBox.Text.Trim();
        if (code.Length == 0 || _session is null)
        {
            return;
        }

        if (_evalHistory.Count == 0 || !string.Equals(_evalHistory[^1], code, StringComparison.Ordinal))
        {
            _evalHistory.Add(code);
        }

        _evalHistoryCursor = -1;
        _evalTextBox.Clear();

        SideConsoleExecutionResult res = _session.Engine.ExecuteSideConsole(
            code,
            maxInstructions: 200_000,
            captureUndoCheckpoint: _autoUndoCheck.Checked);

        if (res.ExecutedAsBlock)
        {
            if (res.Success)
            {
                string summary = string.IsNullOrWhiteSpace(res.OutputText)
                    ? "[OK] Block completed."
                    : $"[OK] Block output:{Environment.NewLine}{res.OutputText}";
                _session.Engine.RecordDiagnostic("EVAL", summary, includeCallerLocation: false);
            }
            else if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
            {
                _session.Engine.RecordDiagnostic("EVAL", $"[ERR] {res.ErrorMessage}", includeCallerLocation: false);
            }
        }
        else if (!res.Success && !string.IsNullOrWhiteSpace(res.ErrorMessage))
        {
            _session.Engine.RecordDiagnostic("EVAL", $"[ERR] {res.ErrorMessage}", includeCallerLocation: false);
        }

        UpdateTelemetry();
        EngineMutated?.Invoke();
    }

    private void OnCopyAllClick(object? sender, EventArgs e)
    {
        if (!string.IsNullOrEmpty(_logTextBox.Text))
        {
            try { Clipboard.SetText(_logTextBox.Text); } catch { }
        }
    }

    private void OnClearLogClick(object? sender, EventArgs e)
    {
        _session?.Engine.ClearDebugLog();
        _entries.Clear();
        _logTextBox.Clear();
    }

    private void OnSaveLogClick(object? sender, EventArgs e)
    {
        using var sfd = new SaveFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.debug.saveLog.title"),
            Filter = StandaloneInputLocalization.Get("standalone.debug.saveLog.filter"),
            FileName = "hypera_debug.log",
        };

        if (sfd.ShowDialog(this) == DialogResult.OK)
        {
            File.WriteAllText(sfd.FileName, _logTextBox.Text, Encoding.UTF8);
        }
    }

    private static Button CreateToolButton(Color backColor) =>
        new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlatStyle = FlatStyle.Flat,
            BackColor = backColor,
            ForeColor = Color.White,
            UseVisualStyleBackColor = false,
            FlatAppearance = { BorderSize = 1, BorderColor = Color.FromArgb(90, 255, 255, 255) },
        };

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            // Hide instead of destroying so F12 re-opens cleanly at the same screen location.
            e.Cancel = true;
            Hide();
            return;
        }

        DetachAndCleanup();
        base.OnFormClosing(e);
    }

    public void DetachAndCleanup()
    {
        _refreshTimer.Stop();
        if (_session is not null)
        {
            _session.Engine.DebugEntryLogged -= OnEngineDebugEntryLogged;
            _session = null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StandaloneInputLocalization.LanguageChanged -= OnLanguageChanged;
            DetachAndCleanup();
            _refreshTimer.Dispose();
            _defaultWindowIcon?.Dispose();
        }

        base.Dispose(disposing);
    }
}
