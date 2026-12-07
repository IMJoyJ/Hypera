using System.Drawing;
using System.Windows.Forms;

namespace Hypera.Standalone;

/// <summary>
/// Scrollable monospace dialog used to display batch compiler diagnostics, runtime faults with
/// ERB call stacks, <c>DEBUGPRINT</c> logs, and runtime package telemetry.
/// </summary>
public sealed class DiagnosticsDialog : Form
{
    private readonly Icon? _defaultWindowIcon;

    public DiagnosticsDialog(
        string title,
        string bodyText,
        bool showRestartButton = false,
        bool showUndoButton = false)
    {
        Text = title;
        _defaultWindowIcon = StandaloneAppIcon.TryLoadDefault();
        if (_defaultWindowIcon is not null)
        {
            Icon = _defaultWindowIcon;
        }
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(860, 560);
        MinimumSize = new Size(520, 320);
        BackColor = Color.FromArgb(24, 26, 30);
        ForeColor = Color.FromArgb(230, 232, 236);

        var textBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            BackColor = Color.FromArgb(16, 18, 22),
            ForeColor = Color.FromArgb(228, 232, 238),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 10f, FontStyle.Regular),
            Text = bodyText,
            SelectionStart = 0,
            SelectionLength = 0,
        };

        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 44,
            Padding = new Padding(8, 7, 8, 7),
            BackColor = Color.FromArgb(28, 30, 36),
        };

        var closeBtn = new Button
        {
            Text = StandaloneInputLocalization.Get("standalone.dialog.button.close"),
            DialogResult = DialogResult.Cancel,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(96, 28),
            Padding = new Padding(10, 0, 10, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(52, 56, 66),
            ForeColor = Color.White,
        };

        var copyBtn = new Button
        {
            Text = StandaloneInputLocalization.Get("standalone.dialog.button.copyAll"),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(96, 28),
            Padding = new Padding(10, 0, 10, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(44, 96, 128),
            ForeColor = Color.White,
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(bodyText);
                copyBtn.Text = StandaloneInputLocalization.Get("standalone.dialog.button.copied");
            }
            catch
            {
                // Ignore clipboard lock contention.
            }
        };

        buttonPanel.Controls.Add(closeBtn);
        buttonPanel.Controls.Add(copyBtn);

        if (showRestartButton)
        {
            var restartBtn = new Button
            {
                Text = StandaloneInputLocalization.Get("standalone.dialog.button.restartGame"),
                DialogResult = DialogResult.Retry,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(116, 28),
                Padding = new Padding(10, 0, 10, 0),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 125, 86),
                ForeColor = Color.White,
            };
            buttonPanel.Controls.Add(restartBtn);
        }

        if (showUndoButton)
        {
            var undoBtn = new Button
            {
                Text = StandaloneInputLocalization.Get("standalone.dialog.button.undoLastInput"),
                DialogResult = DialogResult.Ignore,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(128, 28),
                Padding = new Padding(10, 0, 10, 0),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(148, 96, 36),
                ForeColor = Color.White,
            };
            buttonPanel.Controls.Add(undoBtn);
        }

        Controls.Add(textBox);
        Controls.Add(buttonPanel);
        CancelButton = closeBtn;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _defaultWindowIcon?.Dispose();
        }

        base.Dispose(disposing);
    }
}
