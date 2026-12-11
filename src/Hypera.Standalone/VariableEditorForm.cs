using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;

namespace Hypera.Standalone;

/// <summary>
/// Modeless live Variable Inspector, Editor, and Value Scanner window (<c>Ctrl+Shift+V</c>)
/// backed by <see cref="EngineVariableInspector"/> and <see cref="VariableScanSession"/>.
/// Automatically captures an Undo checkpoint before each write on a best-effort basis.
/// </summary>
public sealed class VariableEditorForm : Form
{
    private const int ElementsPageSize = 200;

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
    private readonly Label _disclaimerLabel;
    private readonly Button _refreshBtn;
    private readonly Button _undoBtn;
    private readonly Label _statusLabel;

    private readonly TabControl _tabs;
    private readonly TabPage _browseTab;
    private readonly TabPage _scannerTab;

    // Tab 1: Browse & Edit
    private readonly Label _scopeLabel;
    private readonly ComboBox _scopeCombo;
    private readonly Label _charaLabel;
    private readonly ComboBox _charaCombo;
    private readonly Label _searchLabel;
    private readonly TextBox _searchBox;
    private readonly CheckBox _nonDefaultCheck;
    private readonly CheckBox _includeReadOnlyCheck;
    private readonly ListView _varListView;
    private readonly Label _elemFilterLabel;
    private readonly TextBox _elemFilterBox;
    private readonly Button _prevPageBtn;
    private readonly Button _nextPageBtn;
    private readonly Label _pageInfoLabel;
    private readonly DataGridView _elemGrid;

    // Tab 2: Value Scanner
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

    public event Action? EngineMutated;
    public event Action? UndoRequested;

    public VariableEditorForm()
    {
        _defaultWindowIcon = StandaloneAppIcon.TryLoadDefault();
        if (_defaultWindowIcon is not null)
        {
            Icon = _defaultWindowIcon;
        }

        StartPosition = FormStartPosition.Manual;
        Size = new Size(1060, 680);
        MinimumSize = new Size(760, 480);
        BackColor = Color.FromArgb(22, 24, 28);
        ForeColor = Color.FromArgb(228, 232, 238);
        ShowInTaskbar = true;

        // 1. Top disclaimer banner + global action buttons
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 52,
            Padding = new Padding(8, 6, 8, 6),
            BackColor = Color.FromArgb(52, 40, 20),
        };

        _undoBtn = CreateButton(Color.FromArgb(148, 92, 30));
        _undoBtn.Dock = DockStyle.Right;
        _undoBtn.Width = 88;
        _undoBtn.Click += (_, _) => OnUndoClick();

        _refreshBtn = CreateButton(Color.FromArgb(44, 96, 128));
        _refreshBtn.Dock = DockStyle.Right;
        _refreshBtn.Width = 88;
        _refreshBtn.Click += (_, _) => RefreshAll();

        _disclaimerLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(254, 226, 150),
            Font = new Font("Segoe UI", 8.75f, FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        headerPanel.Controls.Add(_disclaimerLabel);
        headerPanel.Controls.Add(_refreshBtn);
        headerPanel.Controls.Add(_undoBtn);

        // 2. Bottom status strip
        _statusLabel = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 24,
            Padding = new Padding(8, 3, 8, 3),
            BackColor = Color.FromArgb(30, 34, 42),
            ForeColor = Color.FromArgb(148, 210, 238),
            Font = new Font("Consolas", 9f, FontStyle.Regular),
        };

        // 3. Main TabControl
        _tabs = new TabControl
        {
            Dock = DockStyle.Fill,
        };

        _browseTab = new TabPage { BackColor = Color.FromArgb(22, 24, 28), ForeColor = Color.White };
        _scannerTab = new TabPage { BackColor = Color.FromArgb(22, 24, 28), ForeColor = Color.White };

        // --- Browse Tab Controls ---
        var browseTopBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 40,
            Padding = new Padding(6, 6, 6, 4),
            BackColor = Color.FromArgb(26, 28, 34),
            WrapContents = false,
            AutoScroll = true,
        };

        _scopeLabel = CreateLabel();
        _scopeCombo = CreateComboBox(132);
        _scopeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            UpdateCharacterComboEnabled();
            _currentOffset = 0;
            ReloadVariableList();
        };

        _charaLabel = CreateLabel();
        _charaCombo = CreateComboBox(190);
        _charaCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            _currentOffset = 0;
            ReloadVariableList();
        };

        _searchLabel = CreateLabel();
        _searchBox = CreateTextBox(175);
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
            ForeColor = Color.FromArgb(215, 222, 232),
            Margin = new Padding(8, 5, 4, 0),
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
            ForeColor = Color.FromArgb(190, 196, 208),
            Margin = new Padding(6, 5, 4, 0),
        };
        _includeReadOnlyCheck.CheckedChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            _currentOffset = 0;
            ReloadVariableList();
        };

        browseTopBar.Controls.AddRange(
        [
            _scopeLabel, _scopeCombo,
            _charaLabel, _charaCombo,
            _searchLabel, _searchBox,
            _nonDefaultCheck, _includeReadOnlyCheck,
        ]);

        _varListView = new ListView
        {
            Dock = DockStyle.Left,
            Width = 390,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = false,
            BackColor = Color.FromArgb(16, 18, 22),
            ForeColor = Color.FromArgb(230, 234, 240),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9f),
        };
        _varListView.Columns.Add("", 125);
        _varListView.Columns.Add("", 52);
        _varListView.Columns.Add("", 68);
        _varListView.Columns.Add("", 62);
        _varListView.Columns.Add("", 90);
        _varListView.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            _currentOffset = 0;
            OnVariableSelectionChanged();
        };

        var browseSplitter = new Splitter
        {
            Dock = DockStyle.Left,
            Width = 5,
            MinSize = 200,
            MinExtra = 260,
            BackColor = Color.FromArgb(44, 50, 62),
        };

        var rightPane = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(22, 24, 28),
        };

        var elemToolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            Padding = new Padding(6, 5, 6, 4),
            BackColor = Color.FromArgb(26, 28, 34),
            WrapContents = false,
        };

        _elemFilterLabel = CreateLabel();
        _elemFilterBox = CreateTextBox(180);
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
        elemToolbar.Controls.AddRange([_elemFilterLabel, _elemFilterBox, _prevPageBtn, _nextPageBtn, _pageInfoLabel]);

        _elemGrid = CreateDarkDataGrid();
        _elemGrid.Columns.Add(CreateReadOnlyColumn("Coord", 145));
        _elemGrid.Columns.Add(CreateReadOnlyColumn("Label", 150));
        _elemGrid.Columns.Add(CreateReadOnlyColumn("Type", 62));
        _elemGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Value",
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            ReadOnly = false,
        });
        _elemGrid.CellBeginEdit += OnElementCellBeginEdit;
        _elemGrid.CellEndEdit += OnElementCellEndEdit;

        rightPane.Controls.Add(_elemGrid);
        rightPane.Controls.Add(elemToolbar);

        _browseTab.Controls.Add(rightPane);
        _browseTab.Controls.Add(browseSplitter);
        _browseTab.Controls.Add(_varListView);
        _browseTab.Controls.Add(browseTopBar);

        // --- Scanner Tab Controls ---
        var scanTopBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 74,
            Padding = new Padding(6, 6, 6, 4),
            BackColor = Color.FromArgb(26, 28, 34),
            WrapContents = true,
        };

        _scanModeLabel = CreateLabel();
        _scanModeCombo = CreateComboBox(145);
        _scanModeCombo.SelectedIndexChanged += (_, _) => UpdateScanInputsState();

        _scanValLabel = CreateLabel();
        _scanValBox = CreateTextBox(140);
        _scanValBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                RunScan(isNext: _scanner.HasActiveScan);
                e.SuppressKeyPress = true;
            }
        };

        _scanMaxLabel = CreateLabel();
        _scanMaxBox = CreateTextBox(100);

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

        scanTopBar.Controls.AddRange(
        [
            _scanModeLabel, _scanModeCombo,
            _scanValLabel, _scanValBox,
            _scanMaxLabel, _scanMaxBox,
            _scanFirstBtn, _scanNextBtn, _scanBaselineBtn, _scanResetBtn,
            _scanStatusLabel,
        ]);

        _scanGrid = CreateDarkDataGrid();
        _scanGrid.Columns.Add(CreateReadOnlyColumn("Coord", 155));
        _scanGrid.Columns.Add(CreateReadOnlyColumn("Chara", 150));
        _scanGrid.Columns.Add(CreateReadOnlyColumn("Label", 140));
        _scanGrid.Columns.Add(CreateReadOnlyColumn("Prev", 110));
        _scanGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Value",
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            ReadOnly = false,
        });
        _scanGrid.CellEndEdit += OnScanCellEndEdit;

        _scannerTab.Controls.Add(_scanGrid);
        _scannerTab.Controls.Add(scanTopBar);

        _tabs.TabPages.Add(_browseTab);
        _tabs.TabPages.Add(_scannerTab);

        Controls.Add(_tabs);
        Controls.Add(headerPanel);
        Controls.Add(_statusLabel);

        ApplyLocalization();
        StandaloneInputLocalization.LanguageChanged += OnLanguageChanged;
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

            _varListView.Columns[0].Text = StandaloneInputLocalization.Get("standalone.varEditor.colName");
            _varListView.Columns[1].Text = StandaloneInputLocalization.Get("standalone.varEditor.colType");
            _varListView.Columns[2].Text = StandaloneInputLocalization.Get("standalone.varEditor.colShape");
            _varListView.Columns[3].Text = StandaloneInputLocalization.Get("standalone.varEditor.colNonDefault");
            _varListView.Columns[4].Text = StandaloneInputLocalization.Get("standalone.varEditor.colPreview");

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
        _charaLabel.Enabled = charaMode;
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

        _varListView.BeginUpdate();
        _suppressUiEvents = true;
        try
        {
            _varListView.Items.Clear();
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

            int reselectIndex = -1;
            for (int i = 0; i < _summaries.Count; i++)
            {
                VariableSummaryEntry s = _summaries[i];
                string displayName = s.Scope == VariableInspectorScope.FunctionLocal && !string.IsNullOrEmpty(s.FunctionName)
                    ? $"@{s.FunctionName}::{s.Name}"
                    : s.Name;
                string shape = s.Dimensions.Length == 0 ? "scalar" : string.Join("x", s.Dimensions);
                var item = new ListViewItem(displayName);
                item.SubItems.Add(s.ValueKind.ToString());
                item.SubItems.Add(shape);
                item.SubItems.Add(s.NonDefaultCount.ToString(CultureInfo.InvariantCulture));
                item.SubItems.Add(s.PreviewValue ?? string.Empty);
                item.Tag = s;
                _varListView.Items.Add(item);

                if (prevName is not null &&
                    string.Equals(s.Name, prevName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.FunctionName, prevFn, StringComparison.OrdinalIgnoreCase))
                {
                    reselectIndex = i;
                }
            }

            if (reselectIndex >= 0)
            {
                _varListView.Items[reselectIndex].Selected = true;
                _selectedSummary = _summaries[reselectIndex];
            }
            else if (_summaries.Count > 0)
            {
                _varListView.Items[0].Selected = true;
                _selectedSummary = _summaries[0];
            }
            else
            {
                _selectedSummary = null;
            }
        }
        finally
        {
            _suppressUiEvents = false;
            _varListView.EndUpdate();
        }

        ReloadSelectedVariableElements();
    }

    private void OnVariableSelectionChanged()
    {
        if (_varListView.SelectedItems.Count > 0 && _varListView.SelectedItems[0].Tag is VariableSummaryEntry s)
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

        foreach (VariableElementEntry elem in page.Entries)
        {
            int rowIdx = _elemGrid.Rows.Add(
                elem.CoordinateDisplay,
                elem.SemanticLabel ?? string.Empty,
                elem.ValueKind.ToString(),
                elem.FormattedValue);
            DataGridViewRow row = _elemGrid.Rows[rowIdx];
            row.Tag = elem;
            if (elem.IsReadOnly)
            {
                row.DefaultCellStyle.ForeColor = Color.FromArgb(140, 148, 160);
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

        _scanValLabel.Enabled = needsVal;
        _scanValBox.Enabled = needsVal;
        _scanMaxLabel.Enabled = needsMax;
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
            _scanGrid.Rows[rowIdx].Tag = c;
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
        Padding = new Padding(4, 6, 2, 0),
        ForeColor = Color.FromArgb(196, 204, 216),
    };

    private static ComboBox CreateComboBox(int width) => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = width,
        BackColor = Color.FromArgb(36, 40, 48),
        ForeColor = Color.White,
        Margin = new Padding(2, 2, 6, 2),
    };

    private static TextBox CreateTextBox(int width) => new()
    {
        Width = width,
        BackColor = Color.FromArgb(14, 16, 20),
        ForeColor = Color.White,
        BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Consolas", 9f),
        Margin = new Padding(2, 3, 6, 2),
    };

    private static Button CreateButton(Color backColor) => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(72, 25),
        Padding = new Padding(8, 0, 8, 0),
        Margin = new Padding(4, 2, 2, 2),
        FlatStyle = FlatStyle.Flat,
        BackColor = backColor,
        ForeColor = Color.White,
    };

    private static DataGridView CreateDarkDataGrid()
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            BackgroundColor = Color.FromArgb(14, 16, 20),
            GridColor = Color.FromArgb(38, 42, 52),
            BorderStyle = BorderStyle.FixedSingle,
            EnableHeadersVisualStyles = false,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
            Font = new Font("Consolas", 9.25f),
        };
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(30, 34, 42);
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(224, 230, 240);
        grid.DefaultCellStyle.BackColor = Color.FromArgb(16, 18, 24);
        grid.DefaultCellStyle.ForeColor = Color.FromArgb(232, 236, 244);
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(38, 78, 108);
        grid.DefaultCellStyle.SelectionForeColor = Color.White;
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(20, 23, 30);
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
