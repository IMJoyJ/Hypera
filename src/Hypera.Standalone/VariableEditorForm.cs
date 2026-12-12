using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;

namespace Hypera.Standalone;

/// <summary>
/// PerMonitorV2 DPI-aware, modeless live Variable Inspector, Editor, and Value Scanner window
/// (<c>Ctrl+Shift+V</c>) backed by <see cref="EngineVariableInspector"/> and <see cref="VariableScanSession"/>.
/// Automatically captures an Undo checkpoint before each write on a best-effort basis.
/// </summary>
public sealed class VariableEditorForm : Form
{
    private const int ElementsPageSize = 200;
    private const int DefaultLogicalWidth = 1180;
    private const int DefaultLogicalHeight = 740;
    private const int MinLogicalWidth = 780;
    private const int MinLogicalHeight = 520;

    private static readonly Color s_bgRoot = Color.FromArgb(20, 22, 27);
    private static readonly Color s_bgPanel = Color.FromArgb(26, 29, 36);
    private static readonly Color s_bgInput = Color.FromArgb(14, 16, 21);
    private static readonly Color s_bgHeader = Color.FromArgb(32, 36, 46);
    private static readonly Color s_borderDark = Color.FromArgb(46, 52, 66);
    private static readonly Color s_textPrimary = Color.FromArgb(232, 236, 244);
    private static readonly Color s_textSecondary = Color.FromArgb(196, 204, 218);
    private static readonly Color s_textMuted = Color.FromArgb(136, 144, 160);

    private static readonly VariableInspectorScope[] s_scopes =
    [
        VariableInspectorScope.Global,
        VariableInspectorScope.Character,
        VariableInspectorScope.FunctionLocal,
        VariableInspectorScope.FunctionStatic,
    ];

    private static readonly VariableScanMode[] s_scanModes =
    [
        VariableScanMode.ExactInt,
        VariableScanMode.RangeInt,
        VariableScanMode.ExactReal,
        VariableScanMode.ContainsText,
        VariableScanMode.ExactText,
        VariableScanMode.Increased,
        VariableScanMode.Decreased,
        VariableScanMode.Changed,
        VariableScanMode.Unchanged,
    ];

    private readonly Icon? _defaultWindowIcon;
    private readonly TableLayoutPanel _headerPanel;
    private readonly Label _disclaimerLabel;
    private readonly FlowLayoutPanel _headerButtons;
    private readonly Button _refreshBtn;
    private readonly Button _undoBtn;
    private readonly Label _statusLabel;

    private readonly TabControl _tabs;
    private readonly TabPage _browseTab;
    private readonly TabPage _scannerTab;

    // Tab 1: Browse & Edit
    private readonly FlowLayoutPanel _browseTopBar;
    private readonly Label _scopeLabel;
    private readonly ComboBox _scopeCombo;
    private readonly Label _charaLabel;
    private readonly ComboBox _charaCombo;
    private readonly Label _searchLabel;
    private readonly TextBox _searchBox;
    private readonly CheckBox _nonDefaultCheck;
    private readonly CheckBox _includeReadOnlyCheck;
    private readonly DataGridView _varGrid;
    private readonly Splitter _browseSplitter;
    private readonly FlowLayoutPanel _elemToolbar;
    private readonly Label _elemFilterLabel;
    private readonly TextBox _elemFilterBox;
    private readonly Button _prevPageBtn;
    private readonly Button _nextPageBtn;
    private readonly Label _pageInfoLabel;
    private readonly DataGridView _elemGrid;

    // Tab 2: Value Scanner
    private readonly FlowLayoutPanel _scanTopBar;
    private readonly Label _scanModeLabel;
    private readonly ComboBox _scanModeCombo;
    private readonly Label _scanValLabel;
    private readonly TextBox _scanValBox;
    private readonly Label _scanMaxLabel;
    private readonly TextBox _scanMaxBox;
    private readonly Button _scanFirstBtn;
    private readonly Button _scanNextBtn;
    private readonly Button _scanBaselineBtn;
    private readonly Button _scanResetBtn;
    private readonly Label _scanStatusLabel;
    private readonly DataGridView _scanGrid;

    private readonly VariableScanSession _scanner = new();
    private StandaloneGameSession? _session;
    private IReadOnlyList<CharacterRosterEntry> _characters = [];
    private IReadOnlyList<VariableSummaryEntry> _summaries = [];
    private VariableSummaryEntry? _selectedSummary;
    private VariableElementsPage? _currentPage;
    private IReadOnlyList<VariableScanCandidate> _scanCandidates = [];
    private int _currentOffset;
    private bool _suppressUiEvents;
    private int _appliedDpi;
    private bool _hasUserResized;
    private bool _isShown;
    private bool _isApplyingWindowSize;
    private Size _sizeBeforeResize;

    public event Action? EngineMutated;
    public event Action? UndoRequested;

    public VariableEditorForm(int initialDpi = 0)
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
            BackColor = s_bgRoot;
            ForeColor = s_textPrimary;
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            ShowInTaskbar = true;

            // 1. Top disclaimer banner + global action buttons (auto-sized & multi-line wrapping)
            _headerPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.FromArgb(54, 41, 20),
            };
            _headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            _headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _headerPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _disclaimerLabel = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = Color.FromArgb(254, 228, 156),
                Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            };

            _headerButtons = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Anchor = AnchorStyles.Right,
                BackColor = Color.Transparent,
            };

            _refreshBtn = CreateButton(Color.FromArgb(44, 96, 128));
            _refreshBtn.Click += (_, _) => RefreshAll();

            _undoBtn = CreateButton(Color.FromArgb(148, 92, 30));
            _undoBtn.Click += (_, _) => OnUndoClick();

            _headerButtons.Controls.Add(_refreshBtn);
            _headerButtons.Controls.Add(_undoBtn);

            _headerPanel.Controls.Add(_disclaimerLabel, 0, 0);
            _headerPanel.Controls.Add(_headerButtons, 1, 0);

            // 2. Bottom full-width status strip (sized from measured DPI font height)
            _statusLabel = new Label
            {
                Dock = DockStyle.Bottom,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = s_bgHeader,
                ForeColor = Color.FromArgb(148, 210, 238),
                Font = new Font("Consolas", 9.25f, FontStyle.Regular),
            };

            // 3. Dark owner-drawn TabControl
            _tabs = new TabControl
            {
                Dock = DockStyle.Fill,
                DrawMode = TabDrawMode.OwnerDrawFixed,
                SizeMode = TabSizeMode.Fixed,
            };
            _tabs.DrawItem += OnDrawTabItem;

            _browseTab = new TabPage { BackColor = s_bgRoot, ForeColor = s_textPrimary };
            _scannerTab = new TabPage { BackColor = s_bgRoot, ForeColor = s_textPrimary };

            // --- Tab 1: Browse & Edit ---
            _browseTopBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = s_bgPanel,
                WrapContents = true,
            };

            _scopeLabel = CreateLabel();
            _scopeCombo = CreateComboBox();
            _scopeCombo.SelectedIndexChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                UpdateCharacterComboEnabled();
                _currentOffset = 0;
                ReloadVariableList();
            };

            _charaLabel = CreateLabel();
            _charaCombo = CreateComboBox();
            _charaCombo.SelectedIndexChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                _currentOffset = 0;
                ReloadVariableList();
            };

            _searchLabel = CreateLabel();
            _searchBox = CreateTextBox();
            _searchBox.TextChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                _currentOffset = 0;
                ReloadVariableList();
            };

            _nonDefaultCheck = new CheckBox
            {
                AutoSize = true,
                Checked = true,
                ForeColor = s_textPrimary,
                Anchor = AnchorStyles.Left,
            };
            _nonDefaultCheck.CheckedChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                _currentOffset = 0;
                ReloadVariableList();
            };

            _includeReadOnlyCheck = new CheckBox
            {
                AutoSize = true,
                Checked = false,
                ForeColor = s_textSecondary,
                Anchor = AnchorStyles.Left,
            };
            _includeReadOnlyCheck.CheckedChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                _currentOffset = 0;
                ReloadVariableList();
            };

            _browseTopBar.Controls.AddRange(
            [
                _scopeLabel, _scopeCombo,
                _charaLabel, _charaCombo,
                _searchLabel, _searchBox,
                _nonDefaultCheck, _includeReadOnlyCheck,
            ]);

            _varGrid = CreateDarkDataGrid(readOnlyGrid: true);
            _varGrid.Dock = DockStyle.Left;
            _varGrid.Columns.Add(CreateReadOnlyColumn("Name", 130));
            _varGrid.Columns.Add(CreateReadOnlyColumn("Type", 54));
            _varGrid.Columns.Add(CreateReadOnlyColumn("Shape", 76));
            _varGrid.Columns.Add(CreateReadOnlyColumn("NonZero", 68));
            _varGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Preview",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                ReadOnly = true,
            });
            _varGrid.SelectionChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                _currentOffset = 0;
                OnVariableSelectionChanged();
            };

            _browseSplitter = new Splitter
            {
                Dock = DockStyle.Left,
                BackColor = Color.FromArgb(48, 56, 70),
            };

            var rightPane = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = s_bgRoot,
            };

            _elemToolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = s_bgPanel,
                WrapContents = true,
            };

            _elemFilterLabel = CreateLabel();
            _elemFilterBox = CreateTextBox();
            _elemFilterBox.TextChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                _currentOffset = 0;
                ReloadSelectedVariableElements();
            };

            _prevPageBtn = CreateButton(Color.FromArgb(52, 60, 74));
            _prevPageBtn.Click += (_, _) =>
            {
                if (_currentOffset >= ElementsPageSize)
                {
                    _currentOffset -= ElementsPageSize;
                    ReloadSelectedVariableElements();
                }
            };

            _nextPageBtn = CreateButton(Color.FromArgb(52, 60, 74));
            _nextPageBtn.Click += (_, _) =>
            {
                if (_currentPage is not null && _currentOffset + ElementsPageSize < _currentPage.TotalMatchingCount)
                {
                    _currentOffset += ElementsPageSize;
                    ReloadSelectedVariableElements();
                }
            };

            _pageInfoLabel = CreateLabel();
            _elemToolbar.Controls.AddRange([_elemFilterLabel, _elemFilterBox, _prevPageBtn, _nextPageBtn, _pageInfoLabel]);

            _elemGrid = CreateDarkDataGrid(readOnlyGrid: false);
            _elemGrid.Dock = DockStyle.Fill;
            _elemGrid.Columns.Add(CreateReadOnlyColumn("Coord", 150));
            _elemGrid.Columns.Add(CreateReadOnlyColumn("Label", 160));
            _elemGrid.Columns.Add(CreateReadOnlyColumn("Type", 64));
            _elemGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Value",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                ReadOnly = false,
            });
            _elemGrid.CellBeginEdit += OnElementCellBeginEdit;
            _elemGrid.CellEndEdit += OnElementCellEndEdit;

            rightPane.Controls.Add(_elemGrid);
            rightPane.Controls.Add(_elemToolbar);

            _browseTab.Controls.Add(rightPane);
            _browseTab.Controls.Add(_browseSplitter);
            _browseTab.Controls.Add(_varGrid);
            _browseTab.Controls.Add(_browseTopBar);

            // --- Tab 2: Value Scanner ---
            _scanTopBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = s_bgPanel,
                WrapContents = true,
            };

            _scanModeLabel = CreateLabel();
            _scanModeCombo = CreateComboBox();
            _scanModeCombo.SelectedIndexChanged += (_, _) => UpdateScanInputsState();

            _scanValLabel = CreateLabel();
            _scanValBox = CreateTextBox();
            _scanValBox.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    RunScan(isNext: _scanner.HasActiveScan);
                    e.SuppressKeyPress = true;
                }
            };

            _scanMaxLabel = CreateLabel();
            _scanMaxBox = CreateTextBox();

            _scanFirstBtn = CreateButton(Color.FromArgb(46, 118, 84));
            _scanFirstBtn.Click += (_, _) => RunScan(isNext: false);

            _scanNextBtn = CreateButton(Color.FromArgb(44, 96, 128));
            _scanNextBtn.Click += (_, _) => RunScan(isNext: true);

            _scanBaselineBtn = CreateButton(Color.FromArgb(92, 74, 134));
            _scanBaselineBtn.Click += (_, _) => RunBaselineCapture();

            _scanResetBtn = CreateButton(Color.FromArgb(96, 54, 54));
            _scanResetBtn.Click += (_, _) => ResetScanner();

            _scanStatusLabel = CreateLabel();
            _scanStatusLabel.ForeColor = Color.FromArgb(148, 210, 238);

            _scanTopBar.Controls.AddRange(
            [
                _scanModeLabel, _scanModeCombo,
                _scanValLabel, _scanValBox,
                _scanMaxLabel, _scanMaxBox,
                _scanFirstBtn, _scanNextBtn, _scanBaselineBtn, _scanResetBtn,
                _scanStatusLabel,
            ]);

            _scanGrid = CreateDarkDataGrid(readOnlyGrid: false);
            _scanGrid.Dock = DockStyle.Fill;
            _scanGrid.Columns.Add(CreateReadOnlyColumn("Coord", 160));
            _scanGrid.Columns.Add(CreateReadOnlyColumn("Chara", 160));
            _scanGrid.Columns.Add(CreateReadOnlyColumn("Label", 150));
            _scanGrid.Columns.Add(CreateReadOnlyColumn("Prev", 110));
            _scanGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Value",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                ReadOnly = false,
            });
            _scanGrid.CellEndEdit += OnScanCellEndEdit;

            _scannerTab.Controls.Add(_scanGrid);
            _scannerTab.Controls.Add(_scanTopBar);

            _tabs.TabPages.Add(_browseTab);
            _tabs.TabPages.Add(_scannerTab);

            Controls.Add(_tabs);
            Controls.Add(_headerPanel);
            Controls.Add(_statusLabel);

            ApplyLocalization();
            ApplyDpiMetrics(dpi, applyWindowSize: true);
        }
        finally
        {
            ResumeLayout(performLayout: true);
        }

        SizeChanged += (_, _) => UpdateDisclaimerWrapWidth();
        StandaloneInputLocalization.LanguageChanged += OnLanguageChanged;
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
            int pad8 = ScalePx(8, dpi);
            int pad6 = ScalePx(6, dpi);
            int pad4 = ScalePx(4, dpi);
            int btnPadH = ScalePx(10, dpi);
            int btnPadV = ScalePx(4, dpi);
            Size btnMin = new(ScalePx(72, dpi), ScalePx(28, dpi));

            _headerPanel.Padding = new Padding(pad8, pad6, pad8, pad6);
            _disclaimerLabel.Margin = new Padding(0, pad4, ScalePx(12, dpi), pad4);
            _headerButtons.Margin = Padding.Empty;

            int statusTextH = TextRenderer.MeasureText("Ag状態", _statusLabel.Font).Height;
            _statusLabel.Padding = new Padding(pad8, 0, pad8, 0);
            _statusLabel.Height = Math.Max(ScalePx(26, dpi), statusTextH + ScalePx(10, dpi));

            // Scale TabControl tab headers cleanly
            _tabs.ItemSize = new Size(ScalePx(165, dpi), ScalePx(32, dpi));
            _tabs.Padding = new Point(ScalePx(12, dpi), ScalePx(4, dpi));

            _browseTopBar.Padding = new Padding(pad8, pad6, pad8, pad6);
            _elemToolbar.Padding = new Padding(pad8, pad6, pad8, pad6);
            _scanTopBar.Padding = new Padding(pad8, pad6, pad8, pad6);

            Padding lblMargin = new(pad4, pad6, pad4, pad4);
            Padding ctrlMargin = new(0, ScalePx(2, dpi), ScalePx(10, dpi), ScalePx(2, dpi));
            Padding checkMargin = new(pad6, pad6, pad6, pad4);
            Padding btnMargin = new(0, ScalePx(2, dpi), pad6, ScalePx(2, dpi));

            foreach (Label lbl in new[] { _scopeLabel, _charaLabel, _searchLabel, _elemFilterLabel, _pageInfoLabel, _scanModeLabel, _scanValLabel, _scanMaxLabel, _scanStatusLabel })
            {
                lbl.Margin = lblMargin;
            }

            _scopeCombo.Width = ScalePx(135, dpi);
            _scopeCombo.Margin = ctrlMargin;
            _charaCombo.Width = ScalePx(210, dpi);
            _charaCombo.Margin = ctrlMargin;
            _searchBox.Width = ScalePx(185, dpi);
            _searchBox.Margin = ctrlMargin;
            _elemFilterBox.Width = ScalePx(180, dpi);
            _elemFilterBox.Margin = ctrlMargin;
            _scanModeCombo.Width = ScalePx(150, dpi);
            _scanModeCombo.Margin = ctrlMargin;
            _scanValBox.Width = ScalePx(140, dpi);
            _scanValBox.Margin = ctrlMargin;
            _scanMaxBox.Width = ScalePx(100, dpi);
            _scanMaxBox.Margin = ctrlMargin;

            _nonDefaultCheck.Margin = checkMargin;
            _includeReadOnlyCheck.Margin = checkMargin;

            foreach (Button btn in new[] { _refreshBtn, _undoBtn, _prevPageBtn, _nextPageBtn, _scanFirstBtn, _scanNextBtn, _scanBaselineBtn, _scanResetBtn })
            {
                btn.Padding = new Padding(btnPadH, btnPadV, btnPadH, btnPadV);
                btn.MinimumSize = btnMin;
                btn.Margin = btnMargin;
            }

            if (!_hasUserResized)
            {
                _varGrid.Width = ScalePx(455, dpi);
            }

            _browseSplitter.Width = ScalePx(6, dpi);
            _browseSplitter.MinSize = ScalePx(240, dpi);
            _browseSplitter.MinExtra = ScalePx(320, dpi);

            ScaleGridMetrics(_varGrid, dpi, [135, 56, 74, 68]);
            ScaleGridMetrics(_elemGrid, dpi, [155, 165, 64]);
            ScaleGridMetrics(_scanGrid, dpi, [160, 165, 145, 110]);

            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int minW = Math.Min(ScalePx(MinLogicalWidth, dpi), Math.Max(420, wa.Width - ScalePx(40, dpi)));
            int minH = Math.Min(ScalePx(MinLogicalHeight, dpi), Math.Max(320, wa.Height - ScalePx(40, dpi)));
            _isApplyingWindowSize = true;
            try
            {
                MinimumSize = new Size(minW, minH);
                if (applyWindowSize && !_hasUserResized)
                {
                    int targetW = Math.Min(ScalePx(DefaultLogicalWidth, dpi), Math.Max(minW, (int)(wa.Width * 0.92)));
                    int targetH = Math.Min(ScalePx(DefaultLogicalHeight, dpi), Math.Max(minH, (int)(wa.Height * 0.90)));
                    Size = new Size(targetW, targetH);
                }
            }
            finally
            {
                _isApplyingWindowSize = false;
            }

            UpdateDisclaimerWrapWidth();
        }
        finally
        {
            ResumeLayout(performLayout: true);
        }
    }

    private static void ScaleGridMetrics(DataGridView grid, int dpi, int[] logicalFixedColumnWidths)
    {
        int rowHeight = ScalePx(28, dpi);
        int headerHeight = ScalePx(32, dpi);
        grid.RowTemplate.Height = rowHeight;
        grid.ColumnHeadersHeight = headerHeight;
        grid.DefaultCellStyle.Padding = new Padding(ScalePx(4, dpi), ScalePx(2, dpi), ScalePx(4, dpi), ScalePx(2, dpi));
        grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(ScalePx(4, dpi), ScalePx(2, dpi), ScalePx(4, dpi), ScalePx(2, dpi));

        for (int i = 0; i < logicalFixedColumnWidths.Length && i < grid.Columns.Count; i++)
        {
            grid.Columns[i].Width = ScalePx(logicalFixedColumnWidths[i], dpi);
        }

        foreach (DataGridViewRow row in grid.Rows)
        {
            row.Height = rowHeight;
        }
    }

    private void UpdateDisclaimerWrapWidth()
    {
        if (IsDisposed || Disposing) return;
        int dpi = _appliedDpi > 0 ? _appliedDpi : 96;
        int buttonsW = _headerButtons.PreferredSize.Width;
        int avail = Math.Max(ScalePx(180, dpi), ClientSize.Width - buttonsW - ScalePx(40, dpi));
        if (_disclaimerLabel.MaximumSize.Width != avail)
        {
            _disclaimerLabel.MaximumSize = new Size(avail, 0);
        }
    }

    private void OnDrawTabItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _tabs.TabPages.Count) return;
        bool selected = e.Index == _tabs.SelectedIndex;
        Color bg = selected ? Color.FromArgb(36, 44, 58) : s_bgPanel;
        Color fg = selected ? Color.White : s_textSecondary;

        using var bgBrush = new SolidBrush(bg);
        e.Graphics.FillRectangle(bgBrush, e.Bounds);

        if (selected)
        {
            int barH = Math.Max(2, ScalePx(3, _appliedDpi > 0 ? _appliedDpi : 96));
            using var accent = new SolidBrush(Color.FromArgb(20, 184, 166));
            e.Graphics.FillRectangle(accent, e.Bounds.X, e.Bounds.Bottom - barH, e.Bounds.Width, barH);
        }

        TextRenderer.DrawText(
            e.Graphics,
            _tabs.TabPages[e.Index].Text,
            Font,
            e.Bounds,
            fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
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
        else
        {
            UpdateDisclaimerWrapWidth();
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

    public void AttachSession(StandaloneGameSession? session)
    {
        if (ReferenceEquals(_session, session))
        {
            RefreshAll();
            return;
        }

        _session = session;
        _scanner.Reset();
        _scanCandidates = [];
        _selectedSummary = null;
        _currentPage = null;
        _currentOffset = 0;
        RefreshAll();
    }

    public void RefreshAll()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        UpdateUndoButtonState();
        ReloadCharacters();
        ReloadVariableList();
        if (_scanner.HasActiveScan && _session is not null)
        {
            VariableScanResult refreshed = _scanner.Refresh(_session.Engine);
            BindScanResults(refreshed);
        }
        else
        {
            _scanGrid.Rows.Clear();
            _scanNextBtn.Enabled = false;
        }
    }

    public void ApplyLocalization()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        _suppressUiEvents = true;
        try
        {
            Text = StandaloneInputLocalization.Get("standalone.varEditor.title");
            _disclaimerLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.disclaimer");
            _refreshBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.refresh");
            _undoBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.undo");
            _browseTab.Text = StandaloneInputLocalization.Get("standalone.varEditor.tabBrowse");
            _scannerTab.Text = StandaloneInputLocalization.Get("standalone.varEditor.tabScanner");

            _scopeLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.scope");
            int prevScope = Math.Max(0, _scopeCombo.SelectedIndex);
            _scopeCombo.Items.Clear();
            _scopeCombo.Items.AddRange(
            [
                StandaloneInputLocalization.Get("standalone.varEditor.scopeGlobal"),
                StandaloneInputLocalization.Get("standalone.varEditor.scopeCharacter"),
                StandaloneInputLocalization.Get("standalone.varEditor.scopeLocal"),
                StandaloneInputLocalization.Get("standalone.varEditor.scopeStatic"),
            ]);
            _scopeCombo.SelectedIndex = Math.Min(prevScope, _scopeCombo.Items.Count - 1);

            _charaLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.character");
            _searchLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.search");
            _elemFilterLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.elementFilter");
            _nonDefaultCheck.Text = StandaloneInputLocalization.Get("standalone.varEditor.nonDefaultOnly");
            _includeReadOnlyCheck.Text = StandaloneInputLocalization.Get("standalone.varEditor.includeReadOnly");
            _prevPageBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.prevPage");
            _nextPageBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.nextPage");

            _varGrid.Columns[0].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colName");
            _varGrid.Columns[1].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colType");
            _varGrid.Columns[2].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colShape");
            _varGrid.Columns[3].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colNonDefault");
            _varGrid.Columns[4].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colPreview");

            _elemGrid.Columns[0].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colCoord");
            _elemGrid.Columns[1].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colLabel");
            _elemGrid.Columns[2].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colType");
            _elemGrid.Columns[3].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colValue");

            _scanModeLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanMode");
            int prevScan = Math.Max(0, _scanModeCombo.SelectedIndex);
            _scanModeCombo.Items.Clear();
            _scanModeCombo.Items.AddRange(
            [
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.exactInt"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.rangeInt"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.exactReal"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.containsText"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.exactText"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.increased"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.decreased"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.changed"),
                StandaloneInputLocalization.Get("standalone.varEditor.scanMode.unchanged"),
            ]);
            _scanModeCombo.SelectedIndex = Math.Min(prevScan, _scanModeCombo.Items.Count - 1);

            _scanValLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanValue");
            _scanMaxLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanMaxValue");
            _scanFirstBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanFirst");
            _scanNextBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanNext");
            _scanBaselineBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanBaseline");
            _scanResetBtn.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanReset");

            _scanGrid.Columns[0].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colCoord");
            _scanGrid.Columns[1].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colChara");
            _scanGrid.Columns[2].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colLabel");
            _scanGrid.Columns[3].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colPrevValue");
            _scanGrid.Columns[4].HeaderText = StandaloneInputLocalization.Get("standalone.varEditor.colValue");
        }
        finally
        {
            _suppressUiEvents = false;
        }

        UpdateCharacterComboEnabled();
        UpdateScanInputsState();
        UpdateUndoButtonState();
        UpdateDisclaimerWrapWidth();
        _tabs.Invalidate();
    }

    private void OnLanguageChanged()
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(ApplyLocalization); } catch { }
            return;
        }

        ApplyLocalization();
    }

    private VariableInspectorScope ActiveScope =>
        _scopeCombo.SelectedIndex >= 0 && _scopeCombo.SelectedIndex < s_scopes.Length
            ? s_scopes[_scopeCombo.SelectedIndex]
            : VariableInspectorScope.Global;

    private int? SelectedCharacterIndex =>
        ActiveScope == VariableInspectorScope.Character &&
        _charaCombo.SelectedIndex >= 0 &&
        _charaCombo.SelectedIndex < _characters.Count
            ? _characters[_charaCombo.SelectedIndex].Index
            : null;

    private void UpdateCharacterComboEnabled()
    {
        bool charaMode = ActiveScope == VariableInspectorScope.Character;
        _charaLabel.ForeColor = charaMode ? s_textSecondary : s_textMuted;
        _charaCombo.Enabled = charaMode && _characters.Count > 0;
    }

    private void UpdateUndoButtonState()
    {
        _undoBtn.Enabled = _session?.Engine.CanUndo == true;
    }

    private void ReloadCharacters()
    {
        _suppressUiEvents = true;
        try
        {
            int prevSelected = _charaCombo.SelectedIndex;
            _charaCombo.Items.Clear();
            _characters = _session is not null ? EngineVariableInspector.GetCharacters(_session.Engine) : [];

            int defaultIdx = 0;
            for (int i = 0; i < _characters.Count; i++)
            {
                CharacterRosterEntry c = _characters[i];
                string role = c.IsTarget ? " [TARGET]" : c.IsMaster ? " [MASTER]" : c.IsAssi ? " [ASSI]" : string.Empty;
                string label = string.IsNullOrWhiteSpace(c.CallName) ? c.Name : c.CallName;
                _charaCombo.Items.Add($"[{c.Index}] {label} (NO.{c.No}){role}");
                if (c.IsTarget) defaultIdx = i;
            }

            if (_charaCombo.Items.Count > 0)
            {
                _charaCombo.SelectedIndex = prevSelected >= 0 && prevSelected < _charaCombo.Items.Count
                    ? prevSelected
                    : defaultIdx;
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }

        UpdateCharacterComboEnabled();
    }

    private void ReloadVariableList()
    {
        string? prevName = _selectedSummary?.Name;
        string? prevFn = _selectedSummary?.FunctionName;

        _suppressUiEvents = true;
        _varGrid.SuspendLayout();
        try
        {
            _varGrid.Rows.Clear();
            if (_session is null)
            {
                _summaries = [];
                _selectedSummary = null;
                _elemGrid.Rows.Clear();
                _pageInfoLabel.Text = string.Empty;
                _statusLabel.Text = StandaloneInputLocalization.Get("standalone.debug.noSession");
                return;
            }

            _summaries = EngineVariableInspector.ListVariables(
                _session.Engine,
                scopeFilter: ActiveScope,
                search: _searchBox.Text,
                characterIndex: SelectedCharacterIndex,
                includeReadOnly: _includeReadOnlyCheck.Checked,
                nonDefaultOnly: _nonDefaultCheck.Checked);

            int rowHeight = ScalePx(28, _appliedDpi > 0 ? _appliedDpi : 96);
            int reselectIndex = -1;
            for (int i = 0; i < _summaries.Count; i++)
            {
                VariableSummaryEntry s = _summaries[i];
                string displayName = s.Scope == VariableInspectorScope.FunctionLocal && !string.IsNullOrEmpty(s.FunctionName)
                    ? $"@{s.FunctionName}::{s.Name}"
                    : s.Name;
                string shape = s.Dimensions.Length == 0 ? "scalar" : string.Join("x", s.Dimensions);
                int rowIdx = _varGrid.Rows.Add(
                    displayName,
                    s.ValueKind.ToString(),
                    shape,
                    s.NonDefaultCount.ToString(CultureInfo.InvariantCulture),
                    s.PreviewValue ?? string.Empty);
                DataGridViewRow row = _varGrid.Rows[rowIdx];
                row.Height = rowHeight;
                row.Tag = s;

                if (prevName is not null &&
                    string.Equals(s.Name, prevName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.FunctionName, prevFn, StringComparison.OrdinalIgnoreCase))
                {
                    reselectIndex = i;
                }
            }

            if (reselectIndex >= 0 && reselectIndex < _varGrid.Rows.Count)
            {
                _varGrid.Rows[reselectIndex].Selected = true;
                _selectedSummary = _summaries[reselectIndex];
            }
            else if (_summaries.Count > 0 && _varGrid.Rows.Count > 0)
            {
                _varGrid.Rows[0].Selected = true;
                _selectedSummary = _summaries[0];
            }
            else
            {
                _selectedSummary = null;
            }
        }
        finally
        {
            _varGrid.ResumeLayout();
            _suppressUiEvents = false;
        }

        ReloadSelectedVariableElements();
    }

    private void OnVariableSelectionChanged()
    {
        if (_varGrid.SelectedRows.Count > 0 && _varGrid.SelectedRows[0].Tag is VariableSummaryEntry s)
        {
            _selectedSummary = s;
        }
        else
        {
            _selectedSummary = null;
        }

        ReloadSelectedVariableElements();
    }

    private void ReloadSelectedVariableElements()
    {
        _elemGrid.Rows.Clear();
        if (_session is null || _selectedSummary is null)
        {
            _currentPage = null;
            _pageInfoLabel.Text = string.Empty;
            _prevPageBtn.Enabled = false;
            _nextPageBtn.Enabled = false;
            return;
        }

        VariableElementsPage? page = EngineVariableInspector.InspectVariable(
            _session.Engine,
            _selectedSummary.Name,
            scope: _selectedSummary.Scope,
            characterIndex: SelectedCharacterIndex,
            functionName: _selectedSummary.FunctionName,
            nonDefaultOnly: _nonDefaultCheck.Checked,
            filter: _elemFilterBox.Text,
            offset: _currentOffset,
            limit: ElementsPageSize);

        _currentPage = page;
        if (page is null)
        {
            _pageInfoLabel.Text = string.Empty;
            _prevPageBtn.Enabled = false;
            _nextPageBtn.Enabled = false;
            return;
        }

        int rowHeight = ScalePx(28, _appliedDpi > 0 ? _appliedDpi : 96);
        foreach (VariableElementEntry elem in page.Entries)
        {
            int rowIdx = _elemGrid.Rows.Add(
                elem.CoordinateDisplay,
                elem.SemanticLabel ?? string.Empty,
                elem.ValueKind.ToString(),
                elem.FormattedValue);
            DataGridViewRow row = _elemGrid.Rows[rowIdx];
            row.Height = rowHeight;
            row.Tag = elem;
            if (elem.IsReadOnly)
            {
                row.DefaultCellStyle.ForeColor = s_textMuted;
            }
        }

        int from = page.Entries.Count == 0 ? 0 : page.Offset + 1;
        int to = page.Offset + page.Entries.Count;
        _pageInfoLabel.Text = StandaloneInputLocalization.Format(
            "standalone.varEditor.pageInfo",
            from.ToString(CultureInfo.InvariantCulture),
            to.ToString(CultureInfo.InvariantCulture),
            page.TotalMatchingCount.ToString(CultureInfo.InvariantCulture));
        _prevPageBtn.Enabled = page.Offset > 0;
        _nextPageBtn.Enabled = page.Offset + page.Entries.Count < page.TotalMatchingCount;
    }

    private void OnElementCellBeginEdit(object? sender, DataGridViewCellCancelEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _elemGrid.Rows.Count) return;
        if (_elemGrid.Rows[e.RowIndex].Tag is VariableElementEntry elem && elem.IsReadOnly)
        {
            e.Cancel = true;
        }
    }

    private void OnElementCellEndEdit(object? sender, DataGridViewCellEventArgs e)
    {
        if (_session is null || e.RowIndex < 0 || e.RowIndex >= _elemGrid.Rows.Count) return;
        if (_elemGrid.Rows[e.RowIndex].Tag is not VariableElementEntry elem || elem.IsReadOnly) return;

        string newRaw = _elemGrid.Rows[e.RowIndex].Cells[3].Value?.ToString() ?? string.Empty;
        if (string.Equals(newRaw, elem.FormattedValue, StringComparison.Ordinal))
        {
            return;
        }

        VariableMutationResult result = EngineVariableInspector.TrySetValue(
            _session.Engine,
            elem.Scope,
            elem.VariableName,
            elem.Indices,
            newRaw,
            characterIndex: elem.CharacterIndex,
            functionName: elem.FunctionName,
            captureUndoCheckpoint: true);

        if (!result.Success)
        {
            _elemGrid.Rows[e.RowIndex].Cells[3].Value = elem.FormattedValue;
            _statusLabel.Text = StandaloneInputLocalization.Format("standalone.varEditor.editFailed", result.ErrorMessage ?? string.Empty);
            return;
        }

        _statusLabel.Text = StandaloneInputLocalization.Format(
            "standalone.varEditor.editSuccess",
            elem.CoordinateDisplay,
            result.PreviousValue ?? string.Empty,
            result.NewValue ?? string.Empty);
        UpdateUndoButtonState();
        EngineMutated?.Invoke();
        ReloadVariableList();
    }

    // =========================================================================
    // Value Scanner Tab Logic
    // =========================================================================

    private VariableScanMode ActiveScanMode =>
        _scanModeCombo.SelectedIndex >= 0 && _scanModeCombo.SelectedIndex < s_scanModes.Length
            ? s_scanModes[_scanModeCombo.SelectedIndex]
            : VariableScanMode.ExactInt;

    private void UpdateScanInputsState()
    {
        VariableScanMode mode = ActiveScanMode;
        bool needsVal = mode is VariableScanMode.ExactInt or VariableScanMode.RangeInt or VariableScanMode.ExactReal
            or VariableScanMode.ContainsText or VariableScanMode.ExactText;
        bool needsMax = mode == VariableScanMode.RangeInt;

        _scanValLabel.ForeColor = needsVal ? s_textSecondary : s_textMuted;
        _scanValBox.Enabled = needsVal;
        _scanMaxLabel.ForeColor = needsMax ? s_textSecondary : s_textMuted;
        _scanMaxBox.Enabled = needsMax;
        _scanNextBtn.Enabled = _scanner.HasActiveScan;
    }

    private void RunBaselineCapture()
    {
        if (_session is null) return;
        VariableScanResult res = _scanner.CaptureBaseline(_session.Engine);
        BindScanResults(res);
    }

    private void ResetScanner()
    {
        _scanner.Reset();
        _scanCandidates = [];
        _scanGrid.Rows.Clear();
        _scanStatusLabel.Text = string.Empty;
        UpdateScanInputsState();
    }

    private void RunScan(bool isNext)
    {
        if (_session is null) return;
        VariableScanMode mode = ActiveScanMode;
        long? intVal = null;
        long? intMax = null;
        double? realVal = null;
        string? textVal = null;

        switch (mode)
        {
            case VariableScanMode.ExactInt:
                if (!TryParseScanInt(_scanValBox.Text, out long iv))
                {
                    _statusLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanInvalidInput");
                    return;
                }

                intVal = iv;
                break;
            case VariableScanMode.RangeInt:
                if (!TryParseScanInt(_scanValBox.Text, out long minV) ||
                    !TryParseScanInt(_scanMaxBox.Text, out long maxV))
                {
                    _statusLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanInvalidInput");
                    return;
                }

                intVal = Math.Min(minV, maxV);
                intMax = Math.Max(minV, maxV);
                break;
            case VariableScanMode.ExactReal:
                if (!TryParseScanReal(_scanValBox.Text, out double rv))
                {
                    _statusLabel.Text = StandaloneInputLocalization.Get("standalone.varEditor.scanInvalidInput");
                    return;
                }

                realVal = rv;
                break;
            case VariableScanMode.ContainsText:
            case VariableScanMode.ExactText:
                textVal = _scanValBox.Text;
                break;
        }

        var query = new VariableScanQuery(
            Mode: mode,
            IntValue: intVal,
            IntMaxValue: intMax,
            RealValue: realVal,
            TextValue: textVal);

        VariableScanResult res = isNext
            ? _scanner.NextScan(_session.Engine, query, maxResults: 500)
            : _scanner.FirstScan(_session.Engine, query, maxResults: 500);
        BindScanResults(res);
    }

    private void BindScanResults(VariableScanResult res)
    {
        _scanCandidates = res.Candidates;
        _scanGrid.Rows.Clear();

        int rowHeight = ScalePx(28, _appliedDpi > 0 ? _appliedDpi : 96);
        int displayCap = Math.Min(res.Candidates.Count, 500);
        for (int i = 0; i < displayCap; i++)
        {
            VariableScanCandidate c = res.Candidates[i];
            int rowIdx = _scanGrid.Rows.Add(
                c.CoordinateDisplay,
                c.CharacterLabel ?? string.Empty,
                c.SemanticLabel ?? string.Empty,
                c.PreviousValue,
                c.CurrentValue);
            DataGridViewRow row = _scanGrid.Rows[rowIdx];
            row.Height = rowHeight;
            row.Tag = c;
        }

        string trunc = res.Truncated ? StandaloneInputLocalization.Get("standalone.varEditor.scanTruncated") : string.Empty;
        _scanStatusLabel.Text = StandaloneInputLocalization.Format(
            "standalone.varEditor.scanStatus",
            res.TotalMatches.ToString(CultureInfo.InvariantCulture),
            trunc);
        UpdateScanInputsState();
    }

    private void OnScanCellEndEdit(object? sender, DataGridViewCellEventArgs e)
    {
        if (_session is null || e.RowIndex < 0 || e.RowIndex >= _scanGrid.Rows.Count) return;
        if (_scanGrid.Rows[e.RowIndex].Tag is not VariableScanCandidate cand) return;

        string newRaw = _scanGrid.Rows[e.RowIndex].Cells[4].Value?.ToString() ?? string.Empty;
        if (string.Equals(newRaw, cand.CurrentValue, StringComparison.Ordinal))
        {
            return;
        }

        VariableMutationResult result = EngineVariableInspector.TrySetValue(
            _session.Engine,
            cand.Scope,
            cand.VariableName,
            cand.Indices,
            newRaw,
            characterIndex: cand.CharacterIndex,
            functionName: cand.FunctionName,
            captureUndoCheckpoint: true);

        if (!result.Success)
        {
            _scanGrid.Rows[e.RowIndex].Cells[4].Value = cand.CurrentValue;
            _statusLabel.Text = StandaloneInputLocalization.Format("standalone.varEditor.editFailed", result.ErrorMessage ?? string.Empty);
            return;
        }

        _statusLabel.Text = StandaloneInputLocalization.Format(
            "standalone.varEditor.editSuccess",
            cand.CoordinateDisplay,
            result.PreviousValue ?? string.Empty,
            result.NewValue ?? string.Empty);
        UpdateUndoButtonState();
        EngineMutated?.Invoke();
        BindScanResults(_scanner.Refresh(_session.Engine));
    }

    private void OnUndoClick()
    {
        if (_session?.Engine.CanUndo != true) return;
        if (UndoRequested is not null)
        {
            UndoRequested.Invoke();
        }
        else
        {
            _session.Engine.TryUndo();
            EngineMutated?.Invoke();
        }

        RefreshAll();
    }

    private static bool TryParseScanInt(string raw, out long value)
    {
        ReadOnlySpan<char> span = (raw ?? string.Empty).AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(span[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        return long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseScanReal(string raw, out double value)
    {
        if (double.TryParse((raw ?? string.Empty).AsSpan().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value))
        {
            return true;
        }

        value = 0.0;
        return false;
    }

    private static Label CreateLabel() => new()
    {
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        ForeColor = s_textSecondary,
    };

    private static ComboBox CreateComboBox() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        BackColor = Color.FromArgb(36, 40, 48),
        ForeColor = Color.White,
        Anchor = AnchorStyles.Left,
    };

    private static TextBox CreateTextBox() => new()
    {
        BackColor = s_bgInput,
        ForeColor = Color.White,
        BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Consolas", 9.25f),
        Anchor = AnchorStyles.Left,
    };

    private static Button CreateButton(Color backColor) => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        FlatStyle = FlatStyle.Flat,
        BackColor = backColor,
        ForeColor = Color.White,
        UseVisualStyleBackColor = false,
        FlatAppearance = { BorderSize = 1, BorderColor = Color.FromArgb(90, 255, 255, 255) },
    };

    private static DataGridView CreateDarkDataGrid(bool readOnlyGrid)
    {
        var grid = new DataGridView
        {
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            ReadOnly = readOnlyGrid,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            BackgroundColor = s_bgInput,
            GridColor = s_borderDark,
            BorderStyle = BorderStyle.FixedSingle,
            EnableHeadersVisualStyles = false,
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
            EditMode = readOnlyGrid ? DataGridViewEditMode.EditProgrammatically : DataGridViewEditMode.EditOnKeystrokeOrF2,
            Font = new Font("Consolas", 9.25f),
        };
        grid.ColumnHeadersDefaultCellStyle.BackColor = s_bgHeader;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = s_textPrimary;
        grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = s_bgHeader;
        grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = s_textPrimary;
        grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        grid.DefaultCellStyle.BackColor = Color.FromArgb(16, 19, 25);
        grid.DefaultCellStyle.ForeColor = s_textPrimary;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(30, 82, 114);
        grid.DefaultCellStyle.SelectionForeColor = Color.White;
        grid.DefaultCellStyle.WrapMode = DataGridViewTriState.False;
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(21, 25, 33);

        if (!readOnlyGrid)
        {
            grid.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex >= 0 && s is DataGridView dgv)
                {
                    int editCol = dgv.Columns.Count - 1;
                    if (!dgv.Columns[editCol].ReadOnly)
                    {
                        dgv.CurrentCell = dgv.Rows[e.RowIndex].Cells[editCol];
                        dgv.BeginEdit(true);
                    }
                }
            };
        }

        return grid;
    }

    private static DataGridViewTextBoxColumn CreateReadOnlyColumn(string name, int width) => new()
    {
        Name = name,
        Width = width,
        ReadOnly = true,
    };

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        DetachAndCleanup();
        base.OnFormClosing(e);
    }

    public void DetachAndCleanup()
    {
        _session = null;
        _scanner.Reset();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StandaloneInputLocalization.LanguageChanged -= OnLanguageChanged;
            DetachAndCleanup();
            _defaultWindowIcon?.Dispose();
        }

        base.Dispose(disposing);
    }
}
