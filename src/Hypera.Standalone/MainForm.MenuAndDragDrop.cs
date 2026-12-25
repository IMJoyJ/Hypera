using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Hypera.Configuration;
using Hypera.Rendering;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private void OnClearInputClick(object? sender, EventArgs e)
    {
        _inputTextBox.Clear();
        _skiaView.SyncInputBuffer(string.Empty);
    }

    private void OnOpenInputSettingsClick(object? sender, EventArgs e) => OpenInputSettingsDialog();

    private void OnOpenPluginManagerClick(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            MessageBox.Show(
                this,
                StandaloneInputLocalization.Get("standalone.plugins.noSession"),
                StandaloneInputLocalization.Get("standalone.plugins.title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        using var dlg = new PluginManagerForm(_session);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.ReloadRequested)
        {
            RestartCurrentTarget();
        }
    }

    private void OnScrollToBottomClick(object? sender, EventArgs e) => _skiaView.ScrollToBottom();

    private void OnOpenPackageClick(object? sender, EventArgs e) => PromptOpenInitialGame();

    private void OnOpenFolderClick(object? sender, EventArgs e)
    {
        using var fbd = new FolderBrowserDialog
        {
            Description = StandaloneInputLocalization.Get("standalone.dialog.openFolder.description"),
            UseDescriptionForTitle = true,
        };

        if (fbd.ShowDialog(this) == DialogResult.OK)
        {
            StandaloneLaunchTarget target = StandaloneLaunchResolver.ResolveExplicitPath(
                fbd.SelectedPath,
                explicitSaveDir: null,
                useOverlay: _initialOptions.UseOverlay);
            _ = LoadTargetAsync(target, _initialOptions.IsDebugMode);
        }
    }

    private void OnSaveLogClick(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        using var sfd = new SaveFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.dialog.saveLog.title"),
            Filter = StandaloneInputLocalization.Get("standalone.dialog.saveLog.filter"),
            FileName = "emuera.log.txt",
        };

        if (sfd.ShowDialog(this) == DialogResult.OK)
        {
            IReadOnlyList<string> lines = _session.Engine.ConsoleBuffer.GetAllPlainTextLines();
            File.WriteAllLines(sfd.FileName, lines, System.Text.Encoding.UTF8);
        }
    }

    private void OnOpenSaveDirectoryClick(object? sender, EventArgs e)
    {
        string? dir = _session?.Target.SaveDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo
        {
            FileName = dir,
            UseShellExecute = true,
        });
    }

    private void OnCopyConsoleTextClick(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        string allText = string.Join(Environment.NewLine, _session.Engine.ConsoleBuffer.GetAllPlainTextLines());
        if (!string.IsNullOrEmpty(allText))
        {
            Clipboard.SetText(allText);
        }
    }

    private void ToggleMute()
    {
        if (_session?.AudioDriver is null)
        {
            return;
        }

        _session.AudioDriver.IsMuted = !_session.AudioDriver.IsMuted;
        _muteMenuItem.Checked = _session.AudioDriver.IsMuted;
    }

    private void ApplyScreenFilterPreset(ScreenFilterPreset preset, string? customSkslPath = null, bool persist = true)
    {
        _displayFilterPref = _displayFilterPref with
        {
            Preset = preset.ToString(),
            CustomSkslPath = preset == ScreenFilterPreset.CustomSksl ? customSkslPath : _displayFilterPref.CustomSkslPath,
        };
        ApplyCurrentDisplayFilterPreference(persist);
    }

    private void ApplyScreenFilterIntensity(float intensity)
    {
        _displayFilterPref = _displayFilterPref with { Intensity = Math.Clamp(intensity, 0.1f, 1.0f) };
        ApplyCurrentDisplayFilterPreference(persist: true);
    }

    private void ApplyScreenFilterPixelScale(float pixelScale)
    {
        _displayFilterPref = _displayFilterPref with { PixelScale = Math.Clamp(pixelScale, 1.0f, 8.0f) };
        ApplyCurrentDisplayFilterPreference(persist: true);
    }

    private void ApplyCurrentDisplayFilterPreference(bool persist)
    {
        ScreenFilterOptions opts = _displayFilterPref.ToScreenFilterOptions();
        _skiaView.ScreenFilter = opts;
        SyncScreenFilterMenuChecks();

        if (!string.IsNullOrWhiteSpace(_skiaView.ScreenFilterCompileError) && opts.Preset == ScreenFilterPreset.CustomSksl)
        {
            string err = _skiaView.ScreenFilterCompileError;
            _displayFilterPref = _displayFilterPref with { Preset = nameof(ScreenFilterPreset.None) };
            _skiaView.ScreenFilter = _displayFilterPref.ToScreenFilterOptions();
            SyncScreenFilterMenuChecks();
            MessageBox.Show(
                this,
                StandaloneInputLocalization.Format("standalone.dialog.customSksl.errorBody", opts.CustomSkslPath ?? string.Empty, err),
                StandaloneInputLocalization.Get("standalone.dialog.customSksl.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        if (persist)
        {
            WindowStatePreferenceStore.TrySaveDisplayFilter(_windowPrefPath, _displayFilterPref);
        }
    }

    private void SyncScreenFilterMenuChecks()
    {
        ScreenFilterPreset active = ScreenFilterOptions.ParsePreset(_displayFilterPref.Preset);
        _filterNoneMenuItem.Checked = active == ScreenFilterPreset.None;
        _filterLcdMenuItem.Checked = active == ScreenFilterPreset.LcdGrid;
        _filterCrtMenuItem.Checked = active == ScreenFilterPreset.CrtScanlines;
        _filterWarmPaperMenuItem.Checked = active == ScreenFilterPreset.WarmPaper;
        _filterGreenMenuItem.Checked = active == ScreenFilterPreset.GreenPhosphor;
        _filterAmberMenuItem.Checked = active == ScreenFilterPreset.AmberPhosphor;
        _filterCustomSkslMenuItem.Checked = active == ScreenFilterPreset.CustomSksl;

        for (int i = 0; i < _filterIntensityItems.Length; i++)
        {
            float v = (float)_filterIntensityItems[i].Tag!;
            _filterIntensityItems[i].Checked = MathF.Abs(_displayFilterPref.Intensity - v) < 0.05f;
        }

        for (int i = 0; i < _filterPixelScaleItems.Length; i++)
        {
            float v = (float)_filterPixelScaleItems[i].Tag!;
            _filterPixelScaleItems[i].Checked = MathF.Abs(_displayFilterPref.PixelScale - v) < 0.25f;
        }
    }

    private void OnLoadCustomSkslClick(object? sender, EventArgs e)
    {
        using var ofd = new OpenFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.dialog.customSksl.title"),
            Filter = StandaloneInputLocalization.Get("standalone.dialog.customSksl.filter"),
            CheckFileExists = true,
        };

        if (ofd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            string source = File.ReadAllText(ofd.FileName);
            if (!ScreenFilterPipeline.TryValidateSksl(source, out string? error))
            {
                MessageBox.Show(
                    this,
                    StandaloneInputLocalization.Format("standalone.dialog.customSksl.errorBody", ofd.FileName, error ?? string.Empty),
                    StandaloneInputLocalization.Get("standalone.dialog.customSksl.errorTitle"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            ApplyScreenFilterPreset(ScreenFilterPreset.CustomSksl, customSkslPath: ofd.FileName, persist: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                StandaloneInputLocalization.Format("standalone.dialog.customSksl.errorBody", ofd.FileName, ex.Message),
                StandaloneInputLocalization.Get("standalone.dialog.customSksl.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void OnExternalDebugToolMutatedEngine()
    {
        if (IsDisposed || Disposing) return;
        _skiaView.Invalidate();
        OnEngineContentUpdated();
        UpdateUndoMenuState(_session?.Engine);
        if (_variableEditorForm is { Visible: true, IsDisposed: false })
        {
            _variableEditorForm.RefreshAll();
        }
    }

    private void OnShowDebugLogClick(object? sender, EventArgs e)
    {
        if (_debugConsoleForm is null || _debugConsoleForm.IsDisposed)
        {
            int dpi = IsHandleCreated && DeviceDpi > 0 ? DeviceDpi : 96;
            _debugConsoleForm = new DebugConsoleForm(dpi);
            _debugConsoleForm.EngineMutated += OnExternalDebugToolMutatedEngine;
            _debugConsoleForm.UndoRequested += () => OnUndoLastInputClick(this, EventArgs.Empty);
            _debugConsoleForm.OpenVariableEditorRequested += () => OnShowVariableEditorClick(this, EventArgs.Empty);
            PositionToolFormOnScreen(_debugConsoleForm, preferRightOfMain: true);
        }

        _debugConsoleForm.AttachSession(_session);
        if (!_debugConsoleForm.Visible)
        {
            _debugConsoleForm.Show(this);
        }

        _debugConsoleForm.BringToFront();
        _debugConsoleForm.Activate();
    }

    private void OnShowVariableEditorClick(object? sender, EventArgs e)
    {
        if (_variableEditorForm is null || _variableEditorForm.IsDisposed)
        {
            int dpi = IsHandleCreated && DeviceDpi > 0 ? DeviceDpi : 96;
            _variableEditorForm = new VariableEditorForm(dpi);
            _variableEditorForm.EngineMutated += OnExternalDebugToolMutatedEngine;
            _variableEditorForm.UndoRequested += () => OnUndoLastInputClick(this, EventArgs.Empty);
            PositionToolFormOnScreen(_variableEditorForm, preferRightOfMain: false);
        }

        _variableEditorForm.AttachSession(_session);
        if (!_variableEditorForm.Visible)
        {
            _variableEditorForm.Show(this);
        }

        _variableEditorForm.BringToFront();
        _variableEditorForm.Activate();
    }

    private void PositionToolFormOnScreen(Form toolForm, bool preferRightOfMain)
    {
        Rectangle wa = Screen.FromControl(this).WorkingArea;
        int w = Math.Min(toolForm.Width, wa.Width);
        int h = Math.Min(toolForm.Height, wa.Height);
        if (w != toolForm.Width || h != toolForm.Height)
        {
            toolForm.Size = new Size(w, h);
        }

        int desiredX = preferRightOfMain && (Right + 8 + w <= wa.Right)
            ? Right + 8
            : wa.Left + Math.Max(0, (wa.Width - w) / 2);
        int desiredY = wa.Top + Math.Max(0, (wa.Height - h) / 2);
        int x = Math.Clamp(desiredX, wa.Left, Math.Max(wa.Left, wa.Right - w));
        int y = Math.Clamp(desiredY, wa.Top, Math.Max(wa.Top, wa.Bottom - h));
        toolForm.Location = new Point(x, y);
    }

    private void OnShowRuntimeInfoClick(object? sender, EventArgs e)
    {
        string info = _session?.BuildRuntimeInfoText()
            ?? StandaloneInputLocalization.Get("standalone.dialog.runtimeInfo.noSession");
        using var dlg = new DiagnosticsDialog(
            StandaloneInputLocalization.Get("standalone.dialog.runtimeInfo.title"),
            info);
        dlg.ShowDialog(this);
    }

    private void OnShowAboutClick(object? sender, EventArgs e)
    {
        MessageBox.Show(
            this,
            StandaloneInputLocalization.Format("standalone.dialog.about.body", GetVersionString()),
            StandaloneInputLocalization.Get("standalone.dialog.about.title"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private static string GetVersionString()
    {
        string? info = typeof(MainForm).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plusIdx = info.IndexOf('+');
            return plusIdx >= 0 ? info[..plusIdx] : info;
        }

        Version? version = typeof(MainForm).Assembly.GetName().Version;
        return version is not null ? $"{version.Major}.{version.Minor}.{version.Build}" : "1.0.0";
    }

    private void OnFormDragEnter(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
        {
            e.Effect = DragDropEffects.Copy;
        }
    }

    private void OnFormDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
        {
            try
            {
                StandaloneLaunchTarget target = StandaloneLaunchResolver.ResolveExplicitPath(
                    paths[0],
                    explicitSaveDir: null,
                    useOverlay: _initialOptions.UseOverlay);
                _ = LoadTargetAsync(target, _initialOptions.IsDebugMode);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    ex.Message,
                    StandaloneInputLocalization.Get("standalone.dialog.unsupportedDrop.title"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }
}
