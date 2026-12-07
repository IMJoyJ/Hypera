using System.Drawing;
using System.Text;
using System.Windows.Forms;
using Hypera.Runtime;

namespace Hypera.Standalone;

/// <summary>
/// Live, modeless Debug Console window (shortcut <c>F12</c>) displaying real-time engine diagnostics
/// (<c>[INIT]</c>, <c>[FONT]</c>, <c>[VFS]</c>, <c>[GFX]</c>, <c>[FAULT]</c>, <c>[DEBUGPRINT]</c>, <c>[EVAL]</c>),
/// live telemetry, category/text filtering, and an interactive ERB expression evaluator.
/// </summary>
public sealed class DebugConsoleForm : Form
{
    private static readonly string[] s_logCategories = ["ALL", "DEBUGPRINT", "FONT", "VFS", "GFX", "IO", "INIT", "FAULT", "EVAL"];

    private readonly Label _telemetryLabel;
    private readonly Label _catLabel;
    private readonly ComboBox _categoryCombo;
    private readonly Label _filterLabel;
    private readonly TextBox _filterTextBox;
    private readonly Button _copyBtn;
    private readonly Button _saveBtn;
    private readonly Button _clearBtn;
    private readonly TextBox _logTextBox;
    private readonly Label _evalPrompt;
    private readonly Button _evalBtn;
    private readonly TextBox _evalTextBox;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private readonly List<EngineDebugLogEntry> _entries = [];
    private readonly List<string> _evalHistory = [];

    private StandaloneGameSession? _session;
    private readonly Icon? _defaultWindowIcon;
    private int _evalHistoryCursor = -1;
    private bool _updatingCategoryCombo;

    public DebugConsoleForm()
    {
        _defaultWindowIcon = StandaloneAppIcon.TryLoadDefault();
        if (_defaultWindowIcon is not null)
        {
            Icon = _defaultWindowIcon;
        }
        StartPosition = FormStartPosition.Manual;
        Size = new Size(920, 560);
        MinimumSize = new Size(560, 340);
        BackColor = Color.FromArgb(22, 24, 28);
        ForeColor = Color.FromArgb(228, 232, 238);
        ShowInTaskbar = true;

        // 1. Top live telemetry header
        _telemetryLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 26,
            Padding = new Padding(8, 4, 8, 4),
            BackColor = Color.FromArgb(30, 34, 42),
            ForeColor = Color.FromArgb(142, 208, 236),
            Font = new Font("Consolas", 9f, FontStyle.Regular),
        };

        // 2. Filter & action toolbar
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            Padding = new Padding(6, 5, 6, 4),
            BackColor = Color.FromArgb(26, 28, 34),
            WrapContents = false,
        };

        _catLabel = new Label
        {
            AutoSize = true,
            Padding = new Padding(2, 5, 2, 0),
            ForeColor = Color.FromArgb(190, 196, 208),
        };

        _categoryCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 128,
            BackColor = Color.FromArgb(36, 40, 48),
            ForeColor = Color.White,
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
            Padding = new Padding(8, 5, 2, 0),
            ForeColor = Color.FromArgb(190, 196, 208),
        };

        _filterTextBox = new TextBox
        {
            Width = 220,
            BackColor = Color.FromArgb(16, 18, 22),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _filterTextBox.TextChanged += (_, _) => RebuildLogDisplay();

        _copyBtn = CreateToolButton(Color.FromArgb(44, 96, 128));
        _copyBtn.Click += OnCopyAllClick;

        _saveBtn = CreateToolButton(Color.FromArgb(52, 72, 92));
        _saveBtn.Click += OnSaveLogClick;

        _clearBtn = CreateToolButton(Color.FromArgb(92, 54, 54));
        _clearBtn.Click += OnClearLogClick;

        toolbar.Controls.AddRange([_catLabel, _categoryCombo, _filterLabel, _filterTextBox, _copyBtn, _saveBtn, _clearBtn]);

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

        // 4. Bottom interactive ERB expression evaluator bar
        var evalPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 32,
            Padding = new Padding(6, 4, 6, 4),
            BackColor = Color.FromArgb(26, 28, 34),
        };

        _evalPrompt = new Label
        {
            Dock = DockStyle.Left,
            Width = 56,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(118, 220, 164),
            Font = new Font("Consolas", 9.5f, FontStyle.Bold),
        };

        _evalBtn = new Button
        {
            Dock = DockStyle.Right,
            Width = 68,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(46, 118, 84),
            ForeColor = Color.White,
        };
        _evalBtn.Click += (_, _) => ExecuteEvalExpression();

        _evalTextBox = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(14, 16, 20),
            ForeColor = Color.FromArgb(236, 240, 246),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9.5f, FontStyle.Regular),
        };
        _evalTextBox.KeyDown += OnEvalKeyDown;

        evalPanel.Controls.Add(_evalTextBox);
        evalPanel.Controls.Add(_evalPrompt);
        evalPanel.Controls.Add(_evalBtn);

        Controls.Add(_logTextBox);
        Controls.Add(evalPanel);
        Controls.Add(toolbar);
        Controls.Add(_telemetryLabel);

        ApplyLocalization();
        StandaloneInputLocalization.LanguageChanged += OnLanguageChanged;

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _refreshTimer.Tick += (_, _) => UpdateTelemetry();
        _refreshTimer.Start();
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
        _copyBtn.Text = StandaloneInputLocalization.Get("standalone.debug.copyAll");
        _saveBtn.Text = StandaloneInputLocalization.Get("standalone.debug.save");
        _clearBtn.Text = StandaloneInputLocalization.Get("standalone.debug.clear");
        _evalPrompt.Text = StandaloneInputLocalization.Get("standalone.debug.evalPrompt");
        Size promptSize = TextRenderer.MeasureText(_evalPrompt.Text, _evalPrompt.Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        _evalPrompt.Width = Math.Max(56, promptSize.Width + 10);
        _evalBtn.Text = StandaloneInputLocalization.Get("standalone.debug.evalRun");
        Size runSize = TextRenderer.MeasureText(_evalBtn.Text, _evalBtn.Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        _evalBtn.Width = Math.Max(68, runSize.Width + 20);
        _evalTextBox.PlaceholderText = StandaloneInputLocalization.Get("standalone.debug.evalPlaceholder");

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
            _telemetryLabel.Text = StandaloneInputLocalization.Get("standalone.debug.noSession");
            return;
        }

        EmueraEngine e = _session.Engine;
        string topFrame = e.CallStack.Count > 0
            ? $"@{e.CallStack[^1].FunctionName}"
            : StandaloneInputLocalization.Get("standalone.debug.telemetryIdle");
        int charCount = e.Characters?.Count ?? 0;
        _telemetryLabel.Text = StandaloneInputLocalization.Format(
            "standalone.debug.telemetry",
            e.Status.ToString(),
            topFrame,
            e.Fonts.CustomFontCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            e.Sprites.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            charCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            e.ConsoleBuffer.LineCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void OnEvalKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            ExecuteEvalExpression();
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Up && _evalHistory.Count > 0)
        {
            _evalHistoryCursor = _evalHistoryCursor < 0 ? _evalHistory.Count - 1 : Math.Max(0, _evalHistoryCursor - 1);
            _evalTextBox.Text = _evalHistory[_evalHistoryCursor];
            _evalTextBox.SelectionStart = _evalTextBox.TextLength;
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Down && _evalHistory.Count > 0 && _evalHistoryCursor >= 0)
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

            e.Handled = true;
        }
    }

    private void ExecuteEvalExpression()
    {
        string expr = _evalTextBox.Text.Trim();
        if (expr.Length == 0 || _session is null)
        {
            return;
        }

        if (_evalHistory.Count == 0 || !string.Equals(_evalHistory[^1], expr, StringComparison.Ordinal))
        {
            _evalHistory.Add(expr);
        }

        _evalHistoryCursor = -1;
        _evalTextBox.Clear();

        bool ok = _session.Engine.TryEvaluateDebugExpression(expr, out string result);
        _session.Engine.RecordDiagnostic(
            "EVAL",
            ok ? $"{expr}  =>  {result}" : $"{expr}  =>  {result}",
            includeCallerLocation: false);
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
            MinimumSize = new Size(74, 24),
            Padding = new Padding(8, 0, 8, 0),
            Margin = new Padding(6, 0, 0, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = backColor,
            ForeColor = Color.White,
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
