using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Hypera.Persistence;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private ToolStripMenuItem _saveStateMenu = null!;
    private ToolStripMenuItem _saveStateNowMenuItem = null!;
    private ToolStripMenuItem _loadStateNowMenuItem = null!;
    private ToolStripMenuItem _prevSlotMenuItem = null!;
    private ToolStripMenuItem _nextSlotMenuItem = null!;
    private ToolStripMenuItem _openSaveStatesDirMenuItem = null!;
    private ToolStripMenuItem[] _saveSlotMenuItems = [];
    private Label _saveSlotStatusLabel = null!;
    private ToolTip _saveStateToolTip = null!;
    private Panel _saveStateToastPanel = null!;
    private Label _saveStateToastLabel = null!;
    private System.Windows.Forms.Timer _saveStateToastTimer = null!;
    private Color _saveStateToastAccent = Color.FromArgb(84, 168, 255);
    private IReadOnlyList<SaveStateSlotInfo>? _cachedSaveSlots;
    private bool _saveStateBusy;
    private int _saveSlotRefreshGeneration;

    private ToolStripMenuItem BuildSaveStateMenu()
    {
        _saveStateMenu = new ToolStripMenuItem("&Save State");
        _saveStateMenu.DropDownOpening += OnSaveStateMenuOpening;

        _saveStateNowMenuItem = new ToolStripMenuItem("&Save State", null, OnSaveStateMenuClick)
        {
            ShortcutKeyDisplayString = "F2",
            ShowShortcutKeys = true,
            Enabled = false,
        };
        _loadStateNowMenuItem = new ToolStripMenuItem("&Load State", null, OnLoadStateMenuClick)
        {
            ShortcutKeyDisplayString = "F4",
            ShowShortcutKeys = true,
            Enabled = false,
        };
        _prevSlotMenuItem = new ToolStripMenuItem("&Previous Slot", null, OnPreviousSaveSlotClick)
        {
            ShortcutKeyDisplayString = "F6",
            ShowShortcutKeys = true,
            Enabled = false,
        };
        _nextSlotMenuItem = new ToolStripMenuItem("&Next Slot", null, OnNextSaveSlotClick)
        {
            ShortcutKeyDisplayString = "F7",
            ShowShortcutKeys = true,
            Enabled = false,
        };
        _openSaveStatesDirMenuItem = new ToolStripMenuItem("Open Save States Folder", null, OnOpenSaveStatesDirClick)
        {
            Enabled = false,
        };

        _saveSlotMenuItems = new ToolStripMenuItem[StandaloneSaveStateController.SlotCount];
        _saveStateMenu.DropDownItems.Add(_saveStateNowMenuItem);
        _saveStateMenu.DropDownItems.Add(_loadStateNowMenuItem);
        _saveStateMenu.DropDownItems.Add(new ToolStripSeparator());
        _saveStateMenu.DropDownItems.Add(_prevSlotMenuItem);
        _saveStateMenu.DropDownItems.Add(_nextSlotMenuItem);
        _saveStateMenu.DropDownItems.Add(new ToolStripSeparator());

        for (int i = 0; i < StandaloneSaveStateController.SlotCount; i++)
        {
            int slotIndex = i;
            var slotItem = new ToolStripMenuItem(
                EscapeMenuText(StandaloneSaveStateController.FormatSlotMenuText(new SaveStateSlotInfo(slotIndex, Exists: false))),
                null,
                (_, _) => SelectSaveStateSlot(slotIndex))
            {
                Enabled = false,
                Checked = slotIndex == 0,
            };
            _saveSlotMenuItems[slotIndex] = slotItem;
            _saveStateMenu.DropDownItems.Add(slotItem);
        }

        _saveStateMenu.DropDownItems.Add(new ToolStripSeparator());
        _saveStateMenu.DropDownItems.Add(_openSaveStatesDirMenuItem);
        return _saveStateMenu;
    }

    private void InitializeSaveStateUi()
    {
        _saveStateToolTip = new ToolTip
        {
            InitialDelay = 350,
            ReshowDelay = 150,
            AutoPopDelay = 6000,
        };

        _saveSlotStatusLabel = new Label
        {
            Dock = DockStyle.Right,
            AutoSize = false,
            Width = 64,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(156, 198, 242),
            BackColor = Color.FromArgb(26, 30, 38),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Text = "Slot --",
            Cursor = Cursors.Hand,
            TabStop = false,
            Margin = new Padding(4, 0, 4, 0),
        };
        _saveSlotStatusLabel.Paint += OnSaveSlotBadgePaint;
        _saveSlotStatusLabel.MouseUp += OnSaveSlotBadgeMouseUp;
        _saveStateToolTip.SetToolTip(
            _saveSlotStatusLabel,
            "Active Save State Slot (Click: Next, Right-Click: Previous | F2 Save, F4 Load, F6/F7 Switch)");

        _saveStateToastPanel = new Panel
        {
            BackColor = Color.FromArgb(22, 26, 34),
            Visible = false,
            TabStop = false,
            Cursor = Cursors.Hand,
        };
        _saveStateToastPanel.Paint += OnSaveStateToastPaint;
        _saveStateToastPanel.MouseUp += OnSaveStateToastDismiss;

        _saveStateToastLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false,
            ForeColor = Color.FromArgb(236, 241, 248),
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft,
            TabStop = false,
            Cursor = Cursors.Hand,
        };
        _saveStateToastLabel.MouseUp += OnSaveStateToastDismiss;

        _saveStateToastPanel.Controls.Add(_saveStateToastLabel);
        _viewportHostPanel.Controls.Add(_saveStateToastPanel);
        _viewportHostPanel.Resize += (_, _) => UpdateSaveStateToastLayout();

        _saveStateToastTimer = new System.Windows.Forms.Timer { Interval = 2600 };
        _saveStateToastTimer.Tick += (_, _) => HideSaveStateToast();
    }

    private void DisposeSaveStateUi()
    {
        _saveStateToastTimer.Stop();
        _saveStateToastTimer.Dispose();
        _saveStateToolTip.Dispose();
    }

    private void AttachSaveStateSession(StandaloneGameSession session)
    {
        _saveStateBusy = false;
        _cachedSaveSlots = null;
        UpdateSaveStateSlotBadge();
        UpdateSaveStateMenuAvailability();
        ApplySlotCheckmarks(session.SaveStates.ActiveSlot);
        _ = RefreshSaveStateMenuSlotsAsync(session);
    }

    private void DetachSaveStateSession()
    {
        _saveSlotRefreshGeneration++;
        _saveStateBusy = false;
        _cachedSaveSlots = null;
        HideSaveStateToast();
        UpdateSaveStateSlotBadge();
        UpdateSaveStateMenuAvailability();
    }

    private static bool IsSaveStateHotkey(Keys keyData) =>
        keyData is Keys.F2 or Keys.F4 or Keys.F6 or Keys.F7;

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (TryHandleSaveStateHotkey(keyData))
        {
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    private bool TryHandleSaveStateHotkey(Keys keyData)
    {
        if (!IsSaveStateHotkey(keyData))
        {
            return false;
        }

        if (_isLoading)
        {
            return true;
        }

        if (_session is null)
        {
            return false;
        }

        if (_isMenuOpen)
        {
            foreach (ToolStripItem item in _menuStrip.Items)
            {
                if (item is ToolStripDropDownItem dropDown && dropDown.DropDown.Visible)
                {
                    dropDown.HideDropDown();
                }
            }

            _menuStrip.Capture = false;
            _isMenuOpen = false;
        }

        switch (keyData)
        {
            case Keys.F2:
                _ = PerformSaveStateAsync();
                return true;

            case Keys.F4:
                _ = PerformLoadStateAsync();
                return true;

            case Keys.F6:
                SwitchSaveStateSlot(delta: -1);
                return true;

            case Keys.F7:
                SwitchSaveStateSlot(delta: +1);
                return true;

            default:
                return false;
        }
    }

    private void OnSaveStateMenuOpening(object? sender, EventArgs e)
    {
        UpdateSaveStateMenuAvailability();
        if (_session is { } session)
        {
            ApplySlotCheckmarks(session.SaveStates.ActiveSlot);
            _ = RefreshSaveStateMenuSlotsAsync(session);
        }
    }

    private void OnSaveStateMenuClick(object? sender, EventArgs e) => _ = PerformSaveStateAsync();

    private void OnLoadStateMenuClick(object? sender, EventArgs e) => _ = PerformLoadStateAsync();

    private void OnPreviousSaveSlotClick(object? sender, EventArgs e) => SwitchSaveStateSlot(delta: -1);

    private void OnNextSaveSlotClick(object? sender, EventArgs e) => SwitchSaveStateSlot(delta: +1);

    private void OnOpenSaveStatesDirClick(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        string dir = _session.SaveStates.GameSaveStateDirectory;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo
        {
            FileName = dir,
            UseShellExecute = true,
        });
    }

    private void OnSaveSlotBadgeMouseUp(object? sender, MouseEventArgs e)
    {
        if (_session is not null && !_isLoading)
        {
            if (e.Button == MouseButtons.Right)
            {
                SwitchSaveStateSlot(delta: -1);
            }
            else if (e.Button == MouseButtons.Left)
            {
                SwitchSaveStateSlot(delta: +1);
            }
        }

        FocusInputTextBox();
    }

    private void SwitchSaveStateSlot(int delta)
    {
        if (_isLoading || _session is not { } session)
        {
            return;
        }

        StandaloneSaveStateController controller = session.SaveStates;
        StandaloneSaveStateActionResult result = delta < 0
            ? controller.SelectPreviousSlot()
            : controller.SelectNextSlot();

        ApplySelectedSlotFeedback(session, result);
    }

    private void SelectSaveStateSlot(int slot)
    {
        if (_isLoading || _session is not { } session)
        {
            return;
        }

        StandaloneSaveStateActionResult result = session.SaveStates.SelectSlot(slot);
        ApplySelectedSlotFeedback(session, result);
    }

    private void ApplySelectedSlotFeedback(StandaloneGameSession session, StandaloneSaveStateActionResult result)
    {
        UpdateSaveStateSlotBadge();
        ApplySlotCheckmarks(result.SlotIndex);

        string toastMessage = result.Message;
        if (_cachedSaveSlots is { } slots && (uint)result.SlotIndex < (uint)slots.Count)
        {
            toastMessage = StandaloneSaveStateController.FormatSlotMenuText(slots[result.SlotIndex]);
        }

        ShowSaveStateToast(toastMessage, result.Status);
        FocusInputTextBox();
        _ = RefreshSaveStateMenuSlotsAsync(session);
    }

    private async Task PerformSaveStateAsync()
    {
        if (_isLoading || _saveStateBusy || _session is not { } session)
        {
            return;
        }

        _saveStateBusy = true;
        UpdateSaveStateMenuAvailability();
        try
        {
            StandaloneSaveStateActionResult result = await session.SaveStates.SaveActiveSlotAsync();
            if (IsDisposed || _isLoading || !ReferenceEquals(_session, session))
            {
                return;
            }

            UpdateSaveStateSlotBadge();
            ShowSaveStateToast(result.Message, result.Status);
            _ = RefreshSaveStateMenuSlotsAsync(session);
            FocusInputTextBox();
        }
        catch (Exception ex)
        {
            if (!IsDisposed && ReferenceEquals(_session, session))
            {
                ShowSaveStateToast($"Save state failed: {ex.Message}", StandaloneSaveStateActionStatus.Failed);
            }
        }
        finally
        {
            _saveStateBusy = false;
            if (!IsDisposed)
            {
                UpdateSaveStateMenuAvailability();
            }
        }
    }

    private async Task PerformLoadStateAsync()
    {
        if (_isLoading || _saveStateBusy || _session is not { } session)
        {
            return;
        }

        _saveStateBusy = true;
        UpdateSaveStateMenuAvailability();
        try
        {
            StandaloneSaveStateActionResult result = await session.SaveStates.LoadActiveSlotAsync(pushUndoCheckpoint: true);
            if (IsDisposed || _isLoading || !ReferenceEquals(_session, session))
            {
                return;
            }

            if (result.Succeeded)
            {
                _skiaView.ScrollToBottom();
                _historyCursor = -1;
                _skiaView.Invalidate();
                OnEngineContentUpdated();
                UpdateSaveStateSlotBadge();
                ShowSaveStateToast(result.Message, result.Status);
                _ = RefreshSaveStateMenuSlotsAsync(session);
            }
            else
            {
                ShowSaveStateToast(result.Message, result.Status);
            }

            FocusInputTextBox();
        }
        catch (Exception ex)
        {
            if (!IsDisposed && ReferenceEquals(_session, session))
            {
                ShowSaveStateToast($"Load state failed: {ex.Message}", StandaloneSaveStateActionStatus.Failed);
            }
        }
        finally
        {
            _saveStateBusy = false;
            if (!IsDisposed)
            {
                UpdateSaveStateMenuAvailability();
            }
        }
    }

    private async Task RefreshSaveStateMenuSlotsAsync(StandaloneGameSession session)
    {
        int generation = ++_saveSlotRefreshGeneration;
        IReadOnlyList<SaveStateSlotInfo> slots;
        try
        {
            slots = await session.SaveStates.ListSlotsAsync();
        }
        catch
        {
            return;
        }

        if (IsDisposed || generation != _saveSlotRefreshGeneration || !ReferenceEquals(_session, session))
        {
            return;
        }

        _cachedSaveSlots = slots;
        int activeSlot = session.SaveStates.ActiveSlot;
        for (int i = 0; i < _saveSlotMenuItems.Length && i < slots.Count; i++)
        {
            _saveSlotMenuItems[i].Text = EscapeMenuText(StandaloneSaveStateController.FormatSlotMenuText(slots[i]));
            _saveSlotMenuItems[i].Checked = i == activeSlot;
        }
    }

    private void UpdateSaveStateSlotBadge()
    {
        string text = _session is { } session
            ? StandaloneSaveStateController.FormatSlotBadge(session.SaveStates.ActiveSlot)
            : "Slot --";
        if (!string.Equals(_saveSlotStatusLabel.Text, text, StringComparison.Ordinal))
        {
            _saveSlotStatusLabel.Text = text;
        }
    }

    private void UpdateSaveStateMenuAvailability()
    {
        bool ready = _session is not null && !_isLoading && !_saveStateBusy;
        _saveStateNowMenuItem.Enabled = ready;
        _loadStateNowMenuItem.Enabled = ready;
        _prevSlotMenuItem.Enabled = _session is not null && !_isLoading;
        _nextSlotMenuItem.Enabled = _session is not null && !_isLoading;
        _openSaveStatesDirMenuItem.Enabled = _session is not null && !_isLoading;

        for (int i = 0; i < _saveSlotMenuItems.Length; i++)
        {
            _saveSlotMenuItems[i].Enabled = _session is not null && !_isLoading;
        }
    }

    private void ApplySlotCheckmarks(int activeSlot)
    {
        for (int i = 0; i < _saveSlotMenuItems.Length; i++)
        {
            _saveSlotMenuItems[i].Checked = i == activeSlot;
        }
    }

    private void UpdateSaveSlotStatusWidth(float dpiScale)
    {
        int slotW = (int)MathF.Round(66f * dpiScale);
        if (_saveSlotStatusLabel.Width != slotW)
        {
            _saveSlotStatusLabel.Width = slotW;
        }
    }

    private void ShowSaveStateToast(string message, StandaloneSaveStateActionStatus status)
    {
        if (IsDisposed || _isLoading || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        (_saveStateToastAccent, int durationMs) = status switch
        {
            StandaloneSaveStateActionStatus.Saved => (Color.FromArgb(62, 198, 134), 2600),
            StandaloneSaveStateActionStatus.Loaded => (Color.FromArgb(84, 168, 255), 3200),
            StandaloneSaveStateActionStatus.SlotSwitched => (Color.FromArgb(148, 174, 212), 2000),
            StandaloneSaveStateActionStatus.SlotEmpty => (Color.FromArgb(232, 178, 66), 2600),
            StandaloneSaveStateActionStatus.ModuleFingerprintMismatch or
            StandaloneSaveStateActionStatus.CorruptSlot or
            StandaloneSaveStateActionStatus.Failed => (Color.FromArgb(232, 92, 92), 4500),
            _ => (Color.FromArgb(84, 168, 255), 2600),
        };

        _saveStateToastLabel.Text = message;
        UpdateSaveStateToastLayout();
        _saveStateToastPanel.Visible = true;
        _saveStateToastPanel.BringToFront();
        if (_loadingOverlayPanel.Visible)
        {
            _loadingOverlayPanel.BringToFront();
        }

        _saveStateToastPanel.Invalidate();
        _saveStateToastTimer.Stop();
        _saveStateToastTimer.Interval = durationMs;
        _saveStateToastTimer.Start();
    }

    private void HideSaveStateToast()
    {
        _saveStateToastTimer.Stop();
        if (!IsDisposed && _saveStateToastPanel.Visible)
        {
            _saveStateToastPanel.Visible = false;
        }
    }

    private void UpdateSaveStateToastLayout()
    {
        if (IsDisposed || _saveStateToastPanel is null)
        {
            return;
        }

        int hostW = _viewportHostPanel.ClientSize.Width;
        int hostH = _viewportHostPanel.ClientSize.Height;
        if (hostW <= 0 || hostH <= 0)
        {
            return;
        }

        float dpiScale = MathF.Max(1f, DeviceDpi / 96f);
        int margin = (int)MathF.Round(12f * dpiScale);
        int accentW = Math.Max(3, (int)MathF.Round(4f * dpiScale));
        int padLeft = accentW + (int)MathF.Round(10f * dpiScale);
        int padRight = (int)MathF.Round(12f * dpiScale);
        int padY = (int)MathF.Round(7f * dpiScale);
        int scrollbarReserve = _scrollBar.Visible ? _scrollBar.Width : 0;
        int maxPanelW = Math.Max(160, hostW - scrollbarReserve - (margin * 2));

        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        Size textSize = TextRenderer.MeasureText(
            _saveStateToastLabel.Text,
            _saveStateToastLabel.Font,
            new Size(int.MaxValue, int.MaxValue),
            flags);

        int panelW = Math.Min(maxPanelW, Math.Max((int)MathF.Round(180f * dpiScale), textSize.Width + padLeft + padRight + 8));
        int panelH = Math.Max((int)MathF.Round(30f * dpiScale), textSize.Height + (padY * 2));
        int x = margin;
        int y = Math.Max(margin, hostH - panelH - margin);

        _saveStateToastPanel.Bounds = new Rectangle(x, y, panelW, panelH);
        _saveStateToastLabel.Bounds = new Rectangle(padLeft, padY, Math.Max(20, panelW - padLeft - padRight), Math.Max(14, panelH - (padY * 2)));
    }

    private void OnSaveStateToastDismiss(object? sender, MouseEventArgs e)
    {
        HideSaveStateToast();
        FocusInputTextBox();
    }

    private void OnSaveSlotBadgePaint(object? sender, PaintEventArgs e)
    {
        using var borderPen = new Pen(Color.FromArgb(52, 62, 78), 1f);
        e.Graphics.DrawRectangle(borderPen, 0, 0, _saveSlotStatusLabel.Width - 1, _saveSlotStatusLabel.Height - 1);
    }

    private void OnSaveStateToastPaint(object? sender, PaintEventArgs e)
    {
        float dpiScale = MathF.Max(1f, DeviceDpi / 96f);
        int accentW = Math.Max(3, (int)MathF.Round(4f * dpiScale));
        using (var accentBrush = new SolidBrush(_saveStateToastAccent))
        {
            e.Graphics.FillRectangle(accentBrush, 0, 0, accentW, _saveStateToastPanel.Height);
        }

        using var borderPen = new Pen(Color.FromArgb(64, 76, 96), 1f);
        e.Graphics.DrawRectangle(borderPen, 0, 0, _saveStateToastPanel.Width - 1, _saveStateToastPanel.Height - 1);
    }

    private static string EscapeMenuText(string text) =>
        text.Replace("&", "&&", StringComparison.Ordinal);
}
