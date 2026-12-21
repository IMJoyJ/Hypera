using System.Drawing;
using System.Windows.Forms;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Rendering;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private void ApplyInitialWindowPreference()
    {
        _isApplyingWindowSettings = true;
        try
        {
            if (_windowPref.HasNormalSize)
            {
                int w = Math.Max(MinimumSize.Width, _windowPref.NormalWidth!.Value);
                int h = Math.Max(MinimumSize.Height, _windowPref.NormalHeight!.Value);
                Size = new Size(w, h);
            }

            if (_windowPref.HasNormalPosition)
            {
                int x = _windowPref.NormalX!.Value;
                int y = _windowPref.NormalY!.Value;
                Rectangle wa = Screen.FromPoint(new Point(x, y)).WorkingArea;
                int clampedX = Math.Clamp(x, wa.Left, Math.Max(wa.Left, wa.Right - Width));
                int clampedY = Math.Clamp(y, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
                StartPosition = FormStartPosition.Manual;
                Location = new Point(clampedX, clampedY);
            }

            if (_desiredMaximized)
            {
                WindowState = FormWindowState.Maximized;
            }
        }
        finally
        {
            _isApplyingWindowSettings = false;
        }
    }

    private void OnFormResize(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized)
        {
            _skiaView.NotifyFocusLost();
            return;
        }

        if (!_isWindowShown || _isApplyingWindowSettings || _isFullscreen)
        {
            return;
        }

        bool isNowMaximized = WindowState == FormWindowState.Maximized;
        if (isNowMaximized != _desiredMaximized)
        {
            _desiredMaximized = isNowMaximized;
            if (!isNowMaximized)
            {
                EnsureClientInsideWorkingArea();
                CaptureNormalBounds();
            }

            PersistWindowPreference();
        }
        else if (!isNowMaximized)
        {
            CaptureNormalBounds();
        }
    }

    private void OnFormMove(object? sender, EventArgs e)
    {
        if (_isWindowShown && !_isApplyingWindowSettings && !_isFullscreen && WindowState == FormWindowState.Normal)
        {
            CaptureNormalBounds();
        }
    }

    private void OnFormResizeEnd(object? sender, EventArgs e)
    {
        if (_isWindowShown && !_isApplyingWindowSettings && !_isFullscreen && WindowState == FormWindowState.Normal)
        {
            CaptureNormalBounds();
            PersistWindowPreference();
        }
    }

    private void CaptureNormalBounds()
    {
        if (WindowState != FormWindowState.Normal || _isFullscreen)
        {
            return;
        }

        Rectangle b = Bounds;
        if (b.Width >= MinimumSize.Width && b.Height >= MinimumSize.Height)
        {
            _windowPref = _windowPref with
            {
                NormalX = b.X,
                NormalY = b.Y,
                NormalWidth = b.Width,
                NormalHeight = b.Height,
            };
            _hasPersistedNormalBounds = true;
        }
    }

    private void PersistWindowPreference(bool? explicitMaximized = null)
    {
        bool saveMaximized = explicitMaximized ?? _desiredMaximized;
        _windowPref = _windowPref with { IsMaximized = saveMaximized };
        WindowStatePreferenceStore.TrySave(_windowPrefPath, _windowPref);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        UpdateInputBarHeight();
        UpdateLoadingOverlayLayout();
        UpdateSaveStateToastLayout();
        EnsureClientInsideWorkingArea();
    }

    private void RefreshWindowTitle()
    {
        if (_isClosing || IsDisposed || Disposing)
        {
            return;
        }

        string appFallback = StandaloneInputLocalization.Get("standalone.app.title");
        string resolvedTitle;
        if (_isLoading || _loadingOverlayPanel is { Visible: true })
        {
            string loadingTitle = !string.IsNullOrEmpty(_currentLoadTargetDisplayName)
                ? StandaloneInputLocalization.Format("standalone.loading.windowTitle", _currentLoadTargetDisplayName)
                : appFallback;
            resolvedTitle = _windowTitlePref.ResolveLoadingTitle(loadingTitle, appFallback);
        }
        else if (_session is { } session)
        {
            resolvedTitle = _windowTitlePref.ResolveTitle(session.GetEffectiveWindowTitle(), appFallback);
        }
        else
        {
            resolvedTitle = _windowTitlePref.ResolveTitle(appFallback, appFallback);
        }

        if (!string.Equals(Text, resolvedTitle, StringComparison.Ordinal))
        {
            Text = resolvedTitle;
        }
    }

    private void ApplySessionWindowSettings(StandaloneGameSession session)
    {
        RefreshWindowTitle();

        // Custom window icon (e.g. resources/icon.webp)
        Icon? nextIcon = session.TryLoadWindowIcon();
        if (nextIcon is not null)
        {
            Icon? old = _customWindowIcon;
            _customWindowIcon = nextIcon;
            Icon = nextIcon;
            old?.Dispose();
        }
        else if (_customWindowIcon is not null)
        {
            Icon? old = _customWindowIcon;
            _customWindowIcon = null;
            if (_defaultWindowIcon is not null)
            {
                Icon = _defaultWindowIcon;
            }
            old.Dispose();
        }

        bool useMenu = session.GetConfigBool(ConfigCode.UseMenu, true);
        _menuStrip.Visible = useMenu;

        // Hypera always renders into an aspect-preserving letterboxed LogicalViewport, so resizing or
        // maximizing the host window never alters logical coordinates or line wrapping (even when a game's
        // legacy Emuera config sets SizableWindow=NO). Keep the window resizable and maximizable at all times.
        MaximizeBox = true;
        if (!_isFullscreen)
        {
            FormBorderStyle = FormBorderStyle.Sizable;
        }
        else
        {
            _savedBorderStyle = FormBorderStyle.Sizable;
        }

        // Style bottom input box to blend with the game's palette and typography
        uint bgRgba = session.Engine.Options.BackColorRgba;
        uint fgRgba = session.Engine.Options.ForeColorRgba;
        Color consoleBg = Color.FromArgb((int)((bgRgba >> 24) & 0xFF), (int)((bgRgba >> 16) & 0xFF), (int)((bgRgba >> 8) & 0xFF));
        Color consoleFg = Color.FromArgb((int)((fgRgba >> 24) & 0xFF), (int)((fgRgba >> 16) & 0xFF), (int)((fgRgba >> 8) & 0xFF));
        _viewportHostPanel.BackColor = consoleBg;
        _skiaView.BackColor = consoleBg;
        _inputTextBox.BackColor = consoleBg;
        _inputTextBox.ForeColor = consoleFg;

        try
        {
            string fontFamily = string.IsNullOrWhiteSpace(session.Engine.Options.FontName)
                ? "MS Gothic"
                : session.Engine.Options.FontName;
            _inputTextBox.Font = new Font(fontFamily, 10.5f, FontStyle.Regular);
        }
        catch
        {
            // Fall back to default font if system font isn't installed for GDI.
        }

        UpdateInputBarHeight();

        string previousPrefPath = _windowPrefPath;
        _windowPrefPath = WindowStatePreferenceStore.ResolveFilePath(
            session.Target.SaveDirectory,
            AppContext.BaseDirectory);
        HyperaHostConfig sessionConfig = WindowStatePreferenceStore.LoadConfig(_windowPrefPath);
        _undoPref = sessionConfig.Undo ?? UndoPreference.Default;
        session.Engine.MaxUndoSteps = _undoPref.NormalizedMaxSteps;

        _inputPref = InputPreferenceStore.Load(_windowPrefPath);
        bool hasExplicitUiLanguage = InputPreferenceStore.TryLoadUiLanguage(_windowPrefPath, out string? sessionUiLanguage);
        if (!string.Equals(previousPrefPath, _windowPrefPath, StringComparison.OrdinalIgnoreCase))
        {
            if (hasExplicitUiLanguage)
            {
                StandaloneInputLocalization.SetLanguage(sessionUiLanguage);
            }

            if (InputPreferenceStore.TryLoadWindowTitle(_windowPrefPath, out WindowTitlePreference? sessionWindowTitle) &&
                sessionWindowTitle is not null)
            {
                _windowTitlePref = sessionWindowTitle;
            }
        }

        if (!hasExplicitUiLanguage)
        {
            string? configLang = GameConfigLanguageMapper.MapToUiLanguage(session.GetConfigString(ConfigCode.EmueraLang));
            if (configLang is not null)
            {
                StandaloneInputLocalization.SetLanguage(configLang);
            }
        }

        RefreshWindowTitle();
        _skiaView.OskOverrideDirectories = InputPreferenceStore.ResolveOskOverrideDirectories(
            session.Target.SaveDirectory,
            AppContext.BaseDirectory);
        _skiaView.InputPreferences = _inputPref;
        ApplyInputPreferencesToUi();

        if (!_isFullscreen)
        {
            _isApplyingWindowSettings = true;
            try
            {
                bool setPos = session.GetConfigBool(ConfigCode.SetWindowPos, false);
                int posX = session.GetConfigInt(ConfigCode.WindowPosX, 0);
                int posY = session.GetConfigInt(ConfigCode.WindowPosY, 0);
                Rectangle targetWorkArea = setPos
                    ? Screen.FromPoint(new Point(posX, posY)).WorkingArea
                    : Screen.FromControl(this).WorkingArea;

                if (_desiredMaximized)
                {
                    if (WindowState != FormWindowState.Maximized)
                    {
                        WindowState = FormWindowState.Maximized;
                    }
                }
                else
                {
                    if (WindowState == FormWindowState.Maximized)
                    {
                        WindowState = FormWindowState.Normal;
                    }

                    if (!_hasPersistedNormalBounds)
                    {
                        FitWindowToLogicalViewport(targetWorkArea);
                        if (setPos)
                        {
                            int clampedX = Math.Clamp(posX, targetWorkArea.Left, Math.Max(targetWorkArea.Left, targetWorkArea.Right - Width));
                            int clampedY = Math.Clamp(posY, targetWorkArea.Top, Math.Max(targetWorkArea.Top, targetWorkArea.Bottom - Height));
                            StartPosition = FormStartPosition.Manual;
                            Location = new Point(clampedX, clampedY);
                        }
                    }

                    EnsureClientInsideWorkingArea(targetWorkArea);
                }
            }
            finally
            {
                _isApplyingWindowSettings = false;
            }
        }

        _muteMenuItem.Checked = session.AudioDriver?.IsMuted == true;
    }

    private void UpdateInputBarHeight()
    {
        float dpiScale = MathF.Max(1f, DeviceDpi / 96f);
        int statusW = (int)MathF.Round(190f * dpiScale);
        if (_statusLabel.Width != statusW)
        {
            _statusLabel.Width = statusW;
        }

        UpdateSaveSlotStatusWidth(dpiScale);

        int actionBtnW = Math.Max(26, (int)MathF.Round(30f * dpiScale));
        if (_submitInputButton.Width != actionBtnW)
        {
            _submitInputButton.Width = actionBtnW;
        }

        if (_toggleOskButton.Width != actionBtnW)
        {
            _toggleOskButton.Width = actionBtnW;
        }

        int badgeMinW = Math.Max(46, (int)MathF.Round(52f * dpiScale));
        Size badgeTextSize = TextRenderer.MeasureText(
            _inputModeBadgeLabel.Text,
            _inputModeBadgeLabel.Font,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        int badgeW = Math.Max(badgeMinW, badgeTextSize.Width + (int)MathF.Round(12f * dpiScale));
        if (_inputModeBadgeLabel.Width != badgeW)
        {
            _inputModeBadgeLabel.Width = badgeW;
        }

        int padX = Math.Max(4, (int)MathF.Round(4f * dpiScale));
        int padY = Math.Max(3, (int)MathF.Round(3f * dpiScale));
        if (_inputBarPanel.Padding.Left != padX || _inputBarPanel.Padding.Top != padY)
        {
            _inputBarPanel.Padding = new Padding(padX, padY, padX, padY);
        }

        int preferred = _inputTextBox.PreferredHeight;
        int targetHeight = Math.Max((int)MathF.Round(28f * dpiScale), preferred + _inputBarPanel.Padding.Vertical + 2);
        if (_inputBarPanel.Height != targetHeight)
        {
            _inputBarPanel.Height = targetHeight;
        }
    }

    private void FitWindowToLogicalViewport(Rectangle? explicitWorkArea = null, bool persistPreference = false)
    {
        if (_session is null || _isFullscreen)
        {
            return;
        }

        bool previousGuard = _isApplyingWindowSettings;
        _isApplyingWindowSettings = true;
        try
        {
            if (WindowState == FormWindowState.Maximized)
            {
                WindowState = FormWindowState.Normal;
            }

            UpdateInputBarHeight();

            LogicalViewport vp = _session.Engine.Viewport;
            int extraWidth = _scrollBar.Width;
            int extraHeight = (_menuStrip.Visible ? _menuStrip.Height : 0) + _inputBarPanel.Height;
            int desiredClientW = vp.LogicalWidth + extraWidth;
            int desiredClientH = vp.LogicalHeight + extraHeight;

            Size frameDelta = Size - ClientSize;
            Rectangle workArea = explicitWorkArea ?? Screen.FromControl(this).WorkingArea;

            int targetW = Math.Min(desiredClientW + frameDelta.Width, workArea.Width);
            int targetH = Math.Min(desiredClientH + frameDelta.Height, workArea.Height);
            Size = new Size(Math.Max(MinimumSize.Width, targetW), Math.Max(MinimumSize.Height, targetH));
            EnsureClientInsideWorkingArea(workArea);
        }
        finally
        {
            _isApplyingWindowSettings = previousGuard;
        }

        if (persistPreference)
        {
            _desiredMaximized = false;
            CaptureNormalBounds();
            PersistWindowPreference(explicitMaximized: false);
        }
    }

    /// <summary>
    /// Guarantees the window and its entire client area (especially the bottom input bar) remain
    /// strictly above the Windows taskbar and inside the monitor's <see cref="Screen.WorkingArea"/>
    /// across all PerMonitorV2 DPI scales and DWM non-client border metrics.
    /// </summary>
    private void EnsureClientInsideWorkingArea(Rectangle? explicitWorkArea = null)
    {
        if (_isFullscreen || WindowState != FormWindowState.Normal)
        {
            return;
        }

        Rectangle workArea = explicitWorkArea ?? Screen.FromRectangle(Bounds).WorkingArea;
        if (workArea.Width <= 0 || workArea.Height <= 0)
        {
            return;
        }

        int newW = Math.Clamp(Width, Math.Min(MinimumSize.Width, workArea.Width), workArea.Width);
        int newH = Math.Clamp(Height, Math.Min(MinimumSize.Height, workArea.Height), workArea.Height);
        if (newW != Width || newH != Height)
        {
            Size = new Size(newW, newH);
        }

        int newX = Math.Clamp(Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
        int newY = Math.Clamp(Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
        if (newX != Left || newY != Top)
        {
            Location = new Point(newX, newY);
        }

        if (!IsHandleCreated)
        {
            return;
        }

        // Verify actual physical screen position of the bottom-right client corner (bottom of _inputBarPanel),
        // keeping a 1px buffer above the Windows taskbar edge.
        Point clientBottomRight = PointToScreen(new Point(ClientSize.Width, ClientSize.Height));
        int bottomOverflow = clientBottomRight.Y - (workArea.Bottom - 1);
        if (bottomOverflow > 0)
        {
            int lift = Math.Min(bottomOverflow, Math.Max(0, Top - workArea.Top));
            if (lift > 0)
            {
                Top -= lift;
                bottomOverflow -= lift;
            }

            if (bottomOverflow > 0)
            {
                Height = Math.Max(Math.Min(MinimumSize.Height, workArea.Height), Height - bottomOverflow);
            }
        }

        int rightOverflow = clientBottomRight.X - workArea.Right;
        if (rightOverflow > 0)
        {
            int shift = Math.Min(rightOverflow, Math.Max(0, Left - workArea.Left));
            if (shift > 0)
            {
                Left -= shift;
                rightOverflow -= shift;
            }

            if (rightOverflow > 0)
            {
                Width = Math.Max(Math.Min(MinimumSize.Width, workArea.Width), Width - rightOverflow);
            }
        }
    }

    private void ToggleFullscreen()
    {
        _isApplyingWindowSettings = true;
        try
        {
            if (!_isFullscreen)
            {
                _savedBorderStyle = FormBorderStyle;
                _savedWindowState = WindowState;
                _savedBounds = Bounds;
                _menuWasVisibleBeforeFullscreen = _menuStrip.Visible;

                _menuStrip.Visible = false;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Maximized;
                _isFullscreen = true;
                _fullscreenMenuItem.Checked = true;
            }
            else
            {
                _isFullscreen = false;
                _fullscreenMenuItem.Checked = false;
                _menuStrip.Visible = _menuWasVisibleBeforeFullscreen;
                FormBorderStyle = _savedBorderStyle;
                WindowState = _savedWindowState;
                if (_savedWindowState == FormWindowState.Normal)
                {
                    Bounds = _savedBounds;
                }
            }
        }
        finally
        {
            _isApplyingWindowSettings = false;
        }
    }
}
