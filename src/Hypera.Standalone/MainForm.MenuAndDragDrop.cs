using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private void OnClearInputClick(object? sender, EventArgs e)
    {
        _inputTextBox.Clear();
        _skiaView.SyncInputBuffer(string.Empty);
    }

    private void OnOpenInputSettingsClick(object? sender, EventArgs e) => OpenInputSettingsDialog();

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

    private void OnShowDebugLogClick(object? sender, EventArgs e)
    {
        if (_debugConsoleForm is null || _debugConsoleForm.IsDisposed)
        {
            _debugConsoleForm = new DebugConsoleForm();
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int x = Math.Clamp(Right + 8, wa.Left, Math.Max(wa.Left, wa.Right - _debugConsoleForm.Width));
            int y = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - _debugConsoleForm.Height));
            _debugConsoleForm.Location = new Point(x, y);
        }

        _debugConsoleForm.AttachSession(_session);
        if (!_debugConsoleForm.Visible)
        {
            _debugConsoleForm.Show(this);
        }

        _debugConsoleForm.BringToFront();
        _debugConsoleForm.Activate();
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
