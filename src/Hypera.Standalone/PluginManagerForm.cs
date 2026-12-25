using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;

namespace Hypera.Standalone;

/// <summary>
/// Native WinForms management dialog for ordering, enabling/disabling, installing (<c>.hpx</c>),
/// inspecting trust/binding reports, and editing plugin policies for <see cref="StandaloneGameSession"/>.
/// </summary>
public sealed class PluginManagerForm : Form
{
    private sealed record PluginRowModel(
        string Id,
        string Name,
        string Version,
        bool IsShipped,
        string TrustDisplay,
        string StatusDisplay,
        bool Enabled,
        string? UnknownFields);

    private static readonly Color BgRoot = Color.FromArgb(18, 22, 30);
    private static readonly Color BgCard = Color.FromArgb(26, 32, 44);
    private static readonly Color BgInput = Color.FromArgb(14, 18, 26);
    private static readonly Color BgFooter = Color.FromArgb(22, 27, 37);
    private static readonly Color BgButton = Color.FromArgb(42, 51, 68);
    private static readonly Color BgButtonPrimary = Color.FromArgb(13, 148, 136);
    private static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);

    private readonly StandaloneGameSession _session;
    private readonly List<PluginRowModel> _rows = [];
    private readonly List<PluginSettingsEntry> _missingEntries = [];

    private readonly CheckBox _allowPluginsCheck;
    private readonly CheckBox _allowShippedCheck;
    private readonly CheckBox _autoEnableNewCheck;
    private readonly CheckBox _strictConflictsCheck;
    private readonly CheckBox _declareInstructionsCheck;
    private readonly CheckBox _requireVerifiedCheck;

    private readonly ListView _pluginListView;
    private readonly Button _moveUpButton;
    private readonly Button _moveDownButton;
    private readonly Button _installHpxButton;
    private readonly Button _openFolderButton;
    private readonly TextBox _bindingReportTextBox;
    private readonly TextBox _diagnosticsTextBox;
    private readonly Label _reloadHintLabel;
    private readonly Button _saveReloadButton;
    private readonly Button _saveOnlyButton;
    private readonly Button _closeButton;

    private bool _populatingList;

    public bool ReloadRequested { get; private set; }

    public PluginManagerForm(StandaloneGameSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;

        Text = StandaloneInputLocalization.Get("standalone.plugins.title");
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(820, 580);
        Size = new Size(960, 680);
        BackColor = BgRoot;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        ShowInTaskbar = false;

        // 1. Policy bar
        var policyPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = BgCard,
            Padding = new Padding(12, 8, 12, 8),
        };

        StandalonePluginPreferences prefs = session.PluginState.Preferences;
        _allowPluginsCheck = CreatePolicyCheck("standalone.plugins.policy.allowPlugins", prefs.AllowPlugins);
        _allowShippedCheck = CreatePolicyCheck("standalone.plugins.policy.allowShipped", prefs.AllowShipped);
        _autoEnableNewCheck = CreatePolicyCheck("standalone.plugins.policy.autoEnableNew", prefs.AutoEnableNewPlugins);
        _strictConflictsCheck = CreatePolicyCheck("standalone.plugins.policy.strictConflicts", prefs.StrictConflicts);
        _declareInstructionsCheck = CreatePolicyCheck("standalone.plugins.policy.declareInstructions", prefs.DeclarePluginInstructions);
        _requireVerifiedCheck = CreatePolicyCheck("standalone.plugins.policy.requireVerified", prefs.RequireVerified);

        policyPanel.Controls.AddRange(
        [
            _allowPluginsCheck,
            _allowShippedCheck,
            _autoEnableNewCheck,
            _strictConflictsCheck,
            _declareInstructionsCheck,
            _requireVerifiedCheck,
        ]);

        // 2. Main SplitContainer (top: ordered plugin list + action sidebar, bottom: binding & diagnostics tabs)
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterDistance = 300,
            BackColor = BgRoot,
            Padding = new Padding(12, 8, 12, 8),
        };

        var listContainer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = BgRoot,
        };

        _pluginListView = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            GridLines = true,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _pluginListView.Columns.Add(StandaloneInputLocalization.Get("standalone.plugins.col.id"), 190);
        _pluginListView.Columns.Add(StandaloneInputLocalization.Get("standalone.plugins.col.name"), 150);
        _pluginListView.Columns.Add(StandaloneInputLocalization.Get("standalone.plugins.col.version"), 75);
        _pluginListView.Columns.Add(StandaloneInputLocalization.Get("standalone.plugins.col.origin"), 85);
        _pluginListView.Columns.Add(StandaloneInputLocalization.Get("standalone.plugins.col.trust"), 150);
        _pluginListView.Columns.Add(StandaloneInputLocalization.Get("standalone.plugins.col.status"), 115);
        _pluginListView.ItemChecked += OnPluginItemChecked;
        _pluginListView.SelectedIndexChanged += (_, _) => UpdateReorderButtons();

        var sidebarPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 152,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(10, 0, 0, 0),
            BackColor = BgRoot,
        };

        _moveUpButton = CreateActionButton("standalone.plugins.btn.moveUp", 140, (_, _) => MoveSelected(-1));
        _moveDownButton = CreateActionButton("standalone.plugins.btn.moveDown", 140, (_, _) => MoveSelected(+1));
        _installHpxButton = CreateActionButton("standalone.plugins.btn.installHpx", 140, OnInstallHpxClick);
        _openFolderButton = CreateActionButton("standalone.plugins.btn.openFolder", 140, OnOpenPluginsFolderClick);
        sidebarPanel.Controls.AddRange([_moveUpButton, _moveDownButton, _installHpxButton, _openFolderButton]);

        listContainer.Controls.Add(_pluginListView);
        listContainer.Controls.Add(sidebarPanel);
        split.Panel1.Controls.Add(listContainer);

        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
        };

        var bindingTab = new TabPage(StandaloneInputLocalization.Get("standalone.plugins.tab.binding"))
        {
            BackColor = BgRoot,
        };
        _bindingReportTextBox = CreateMonospaceViewer();
        bindingTab.Controls.Add(_bindingReportTextBox);

        var diagnosticsTab = new TabPage(StandaloneInputLocalization.Get("standalone.plugins.tab.diagnostics"))
        {
            BackColor = BgRoot,
        };
        _diagnosticsTextBox = CreateMonospaceViewer();
        diagnosticsTab.Controls.Add(_diagnosticsTextBox);

        tabs.TabPages.Add(bindingTab);
        tabs.TabPages.Add(diagnosticsTab);
        split.Panel2.Controls.Add(tabs);

        // 3. Footer bar
        var footerPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 52,
            BackColor = BgFooter,
            Padding = new Padding(12, 10, 12, 10),
        };

        _reloadHintLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = TextMuted,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = StandaloneInputLocalization.Get("standalone.plugins.hint.reloadRequired"),
        };

        var footerButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = BgFooter,
        };

        _closeButton = CreateActionButton("standalone.plugins.btn.close", 96, (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        });
        _saveOnlyButton = CreateActionButton("standalone.plugins.btn.saveOnly", 112, (_, _) => SaveAndClose(reload: false));
        _saveReloadButton = CreateActionButton("standalone.plugins.btn.saveReload", 168, (_, _) => SaveAndClose(reload: true), primary: true);
        footerButtons.Controls.AddRange([_closeButton, _saveOnlyButton, _saveReloadButton]);

        footerPanel.Controls.Add(_reloadHintLabel);
        footerPanel.Controls.Add(footerButtons);

        // Dock order: Fill first, then Top & Bottom
        Controls.Add(split);
        Controls.Add(policyPanel);
        Controls.Add(footerPanel);

        LoadFromSession();
    }

    private void LoadFromSession()
    {
        _rows.Clear();
        _missingEntries.Clear();

        StandalonePluginSnapshot state = _session.PluginState;
        Dictionary<string, PluginCandidate> byId = state.Catalog.Plugins
            .ToDictionary(static c => c.Package.Id, StringComparer.Ordinal);
        Dictionary<string, PluginBindingState> bindingById = _session.Host.Binding.Plugins
            .ToDictionary(static b => b.Id, static b => b.State, StringComparer.Ordinal);
        HashSet<string> leftOutIds = state.Resolution.LeftOut
            .Select(static l => l.Candidate.Package.Id)
            .ToHashSet(StringComparer.Ordinal);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (PluginSettingsEntry entry in state.Resolution.Settings.Entries)
        {
            seen.Add(entry.Id);
            if (!byId.TryGetValue(entry.Id, out PluginCandidate? candidate))
            {
                _missingEntries.Add(entry);
                continue;
            }

            _rows.Add(BuildRow(candidate, entry.Enabled, entry.UnknownFields, state, bindingById, leftOutIds));
        }

        foreach (PluginCandidate candidate in state.Catalog.Plugins)
        {
            if (seen.Add(candidate.Package.Id))
            {
                _rows.Add(BuildRow(candidate, enabled: false, unknownFields: null, state, bindingById, leftOutIds));
            }
        }

        RefreshListView(selectedIndex: _rows.Count > 0 ? 0 : -1);
        _bindingReportTextBox.Text = _session.Host.Binding.ToText(
            HyperaLocalizer.Default,
            StandaloneInputLocalization.EffectiveCultureCode);
        _diagnosticsTextBox.Text = BuildDiagnosticsText(state);
    }

    private static PluginRowModel BuildRow(
        PluginCandidate candidate,
        bool enabled,
        string? unknownFields,
        StandalonePluginSnapshot state,
        Dictionary<string, PluginBindingState> bindingById,
        HashSet<string> leftOutIds)
    {
        string id = candidate.Package.Id;
        string trustDisplay = state.Resolution.Trust.TryGetValue(id, out PluginTrust? trust)
            ? FormatTrust(trust)
            : PluginTrustState.Unsigned.ToString();

        string statusKey;
        if (!enabled)
        {
            statusKey = "standalone.plugins.status.disabled";
        }
        else if (leftOutIds.Contains(id))
        {
            statusKey = "standalone.plugins.status.leftOut";
        }
        else if (bindingById.TryGetValue(id, out PluginBindingState bindingState))
        {
            statusKey = bindingState switch
            {
                PluginBindingState.Linked => "standalone.plugins.status.linked",
                PluginBindingState.NotNeeded => "standalone.plugins.status.notNeeded",
                _ => "standalone.plugins.status.leftOut",
            };
        }
        else
        {
            statusKey = "standalone.plugins.status.notNeeded";
        }

        return new PluginRowModel(
            Id: id,
            Name: candidate.Package.Manifest.Name,
            Version: candidate.Package.Version.ToString(),
            IsShipped: candidate.IsShipped,
            TrustDisplay: trustDisplay,
            StatusDisplay: StandaloneInputLocalization.Get(statusKey),
            Enabled: enabled,
            UnknownFields: unknownFields);
    }

    private static string FormatTrust(PluginTrust trust)
    {
        string label = trust.Author is { } author
            ? $"{trust.State} ({author.Name})"
            : trust.State.ToString();
        if (!trust.ForeignIds.IsDefaultOrEmpty)
        {
            label += $" [foreign: {string.Join(", ", trust.ForeignIds)}]";
        }

        return label;
    }

    private string BuildDiagnosticsText(StandalonePluginSnapshot state)
    {
        var sb = new StringBuilder();
        string lang = StandaloneInputLocalization.EffectiveCultureCode;

        if (!string.IsNullOrWhiteSpace(state.SettingsLoadWarning))
        {
            sb.AppendLine($"[plugins.json] {state.SettingsLoadWarning}");
        }

        if (!string.IsNullOrWhiteSpace(state.TrustBundleError))
        {
            sb.AppendLine($"[trust-bundle] {state.TrustBundleError}");
        }

        foreach (PluginLoadResult broken in state.Catalog.Broken)
        {
            foreach (Diagnostic problem in broken.Problems)
            {
                sb.AppendLine($"[broken] {broken.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default, lang)}");
            }
        }

        foreach (LeftOutPlugin leftOut in state.Resolution.LeftOut)
        {
            sb.AppendLine($"[left-out] {leftOut.Candidate.Package.Id}: {leftOut.Reason.Code}: {leftOut.Reason.FormatMessage(HyperaLocalizer.Default, lang)}");
        }

        foreach (Diagnostic note in state.Resolution.Notes)
        {
            sb.AppendLine($"[note] {note.Code}: {note.FormatMessage(HyperaLocalizer.Default, lang)}");
        }

        foreach (PluginConflict conflict in _session.Host.Binding.Conflicts)
        {
            sb.AppendLine($"[conflict] {conflict.Target}: winner={conflict.Winner}, loser={conflict.Loser}, declared={conflict.IsDeclared}");
        }

        foreach (CrossStateAccess access in _session.Host.Binding.CrossStateAccess)
        {
            sb.AppendLine($"[cross-state] {access.PluginId} -> {access.State}: {string.Join(", ", access.Variables)}");
        }

        foreach (KeyValuePair<string, PluginTrust> kv in state.Resolution.Trust)
        {
            if (!kv.Value.ForeignIds.IsDefaultOrEmpty)
            {
                sb.AppendLine($"[foreign-ids] {kv.Key} -> {string.Join(", ", kv.Value.ForeignIds)}");
            }
        }

        return sb.Length == 0
            ? StandaloneInputLocalization.Get("standalone.plugins.noDiagnostics")
            : sb.ToString().TrimEnd();
    }

    private void RefreshListView(int selectedIndex)
    {
        _populatingList = true;
        try
        {
            _pluginListView.BeginUpdate();
            _pluginListView.Items.Clear();
            string extOrigin = StandaloneInputLocalization.Get("standalone.plugins.origin.external");
            string shipOrigin = StandaloneInputLocalization.Get("standalone.plugins.origin.shipped");

            foreach (PluginRowModel row in _rows)
            {
                var item = new ListViewItem(row.Id)
                {
                    Checked = row.Enabled,
                };
                item.SubItems.Add(row.Name);
                item.SubItems.Add(row.Version);
                item.SubItems.Add(row.IsShipped ? shipOrigin : extOrigin);
                item.SubItems.Add(row.TrustDisplay);
                item.SubItems.Add(row.StatusDisplay);
                _pluginListView.Items.Add(item);
            }

            if (selectedIndex >= 0 && selectedIndex < _pluginListView.Items.Count)
            {
                _pluginListView.Items[selectedIndex].Selected = true;
                _pluginListView.Items[selectedIndex].Focused = true;
                _pluginListView.EnsureVisible(selectedIndex);
            }
        }
        finally
        {
            _pluginListView.EndUpdate();
            _populatingList = false;
        }

        UpdateReorderButtons();
    }

    private void OnPluginItemChecked(object? sender, ItemCheckedEventArgs e)
    {
        if (_populatingList)
        {
            return;
        }

        int idx = e.Item.Index;
        if (idx >= 0 && idx < _rows.Count)
        {
            _rows[idx] = _rows[idx] with { Enabled = e.Item.Checked };
        }
    }

    private void MoveSelected(int delta)
    {
        if (_pluginListView.SelectedIndices.Count == 0)
        {
            return;
        }

        int idx = _pluginListView.SelectedIndices[0];
        int target = idx + delta;
        if (target < 0 || target >= _rows.Count)
        {
            return;
        }

        (_rows[idx], _rows[target]) = (_rows[target], _rows[idx]);
        RefreshListView(selectedIndex: target);
    }

    private void UpdateReorderButtons()
    {
        int idx = _pluginListView.SelectedIndices.Count > 0 ? _pluginListView.SelectedIndices[0] : -1;
        _moveUpButton.Enabled = idx > 0;
        _moveDownButton.Enabled = idx >= 0 && idx < _rows.Count - 1;
    }

    private void OnInstallHpxClick(object? sender, EventArgs e)
    {
        using var ofd = new OpenFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.plugins.install.title"),
            Filter = StandaloneInputLocalization.Get("standalone.plugins.install.filter"),
            CheckFileExists = true,
            Multiselect = false,
        };

        if (ofd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        PluginLoadResult check = PluginPackage.Open(ofd.FileName);
        if (check.Package is not { } pkg)
        {
            string details = string.Join(
                Environment.NewLine,
                check.Problems.Select(p => $"{p.Code}: {p.FormatMessage(HyperaLocalizer.Default, StandaloneInputLocalization.EffectiveCultureCode)}"));
            MessageBox.Show(
                this,
                details,
                StandaloneInputLocalization.Get("standalone.plugins.install.invalidTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        string destDir = _session.PluginState.LocalPluginsDirectory;
        Directory.CreateDirectory(destDir);
        string destPath = Path.Combine(destDir, $"{pkg.Id}{PluginPackage.Extension}");
        File.Copy(ofd.FileName, destPath, overwrite: true);

        if (_rows.All(r => !string.Equals(r.Id, pkg.Id, StringComparison.Ordinal)))
        {
            _rows.Insert(0, new PluginRowModel(
                Id: pkg.Id,
                Name: pkg.Manifest.Name,
                Version: pkg.Version.ToString(),
                IsShipped: false,
                TrustDisplay: PluginTrust.WithoutTrustData(pkg).State.ToString(),
                StatusDisplay: StandaloneInputLocalization.Get("standalone.plugins.status.notNeeded"),
                Enabled: true,
                UnknownFields: null));
            RefreshListView(selectedIndex: 0);
        }

        MessageBox.Show(
            this,
            StandaloneInputLocalization.Format("standalone.plugins.install.successBody", pkg.Id, pkg.Version.ToString(), destPath),
            StandaloneInputLocalization.Get("standalone.plugins.title"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void OnOpenPluginsFolderClick(object? sender, EventArgs e)
    {
        string dir = _session.PluginState.LocalPluginsDirectory;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo
        {
            FileName = dir,
            UseShellExecute = true,
        });
    }

    private void SaveAndClose(bool reload)
    {
        StandalonePluginSnapshot state = _session.PluginState;
        StandalonePluginPreferences updatedPrefs = state.Preferences with
        {
            AllowPlugins = _allowPluginsCheck.Checked,
            AllowShipped = _allowShippedCheck.Checked,
            AutoEnableNewPlugins = _autoEnableNewCheck.Checked,
            StrictConflicts = _strictConflictsCheck.Checked,
            DeclarePluginInstructions = _declareInstructionsCheck.Checked,
            RequireVerified = _requireVerifiedCheck.Checked,
        };
        StandalonePluginManager.TrySavePreferences(state.PolicyFilePath, updatedPrefs);

        var entries = ImmutableArray.CreateBuilder<PluginSettingsEntry>(_rows.Count + _missingEntries.Count);
        foreach (PluginRowModel row in _rows)
        {
            entries.Add(new PluginSettingsEntry(row.Id, row.Enabled) { UnknownFields = row.UnknownFields });
        }

        foreach (PluginSettingsEntry missing in _missingEntries)
        {
            entries.Add(missing);
        }

        PluginSettings updatedSettings = state.Resolution.Settings with { Entries = entries.ToImmutable() };
        StandalonePluginManager.TrySaveSettings(state.SettingsFilePath, updatedSettings);

        ReloadRequested = reload;
        DialogResult = DialogResult.OK;
        Close();
    }

    private static CheckBox CreatePolicyCheck(string localeKey, bool isChecked) => new()
    {
        Text = StandaloneInputLocalization.Get(localeKey),
        Checked = isChecked,
        AutoSize = true,
        ForeColor = TextPrimary,
        Margin = new Padding(4, 3, 14, 3),
    };

    private static Button CreateActionButton(string localeKey, int width, EventHandler onClick, bool primary = false)
    {
        var btn = new Button
        {
            Text = StandaloneInputLocalization.Get(localeKey),
            Width = width,
            Height = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? BgButtonPrimary : BgButton,
            ForeColor = TextPrimary,
            Cursor = Cursors.Hand,
            Margin = new Padding(4, 0, 0, 6),
        };
        btn.FlatAppearance.BorderColor = primary ? Color.FromArgb(45, 212, 191) : Color.FromArgb(71, 85, 105);
        btn.FlatAppearance.BorderSize = 1;
        btn.Click += onClick;
        return btn;
    }

    private static TextBox CreateMonospaceViewer() => new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        WordWrap = false,
        ScrollBars = ScrollBars.Both,
        BackColor = BgInput,
        ForeColor = TextPrimary,
        Font = new Font("Consolas", 9.5f, FontStyle.Regular),
        BorderStyle = BorderStyle.FixedSingle,
    };
}
