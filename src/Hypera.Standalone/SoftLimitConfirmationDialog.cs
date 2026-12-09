using System.Drawing;
using System.Windows.Forms;
using Hypera.VirtualFs;

namespace Hypera.Standalone;

internal enum SoftLimitPromptDecision : byte
{
    Cancel = 0,
    AllowOnce = 1,
    RememberForPackage = 2,
}

/// <summary>
/// Dark-themed confirmation dialog presented when a trusted local package exceeds a configurable
/// soft resource cap in <see cref="HepReadOptions"/> or <see cref="Hypera.Bytecode.BytecodeReadOptions"/>.
/// Defaults to Cancel (fail-safe deny).
/// </summary>
internal sealed class SoftLimitConfirmationDialog : Form
{
    private readonly Icon? _defaultWindowIcon;
    private readonly Font _headerFont;
    private readonly Font _bodyFont;
    private readonly Font _monoFont;

    public SoftLimitConfirmationDialog(ResourceLimitPromptContext context, string? fallbackTargetPath = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        Text = StandaloneInputLocalization.Get("standalone.dialog.softLimit.title");
        _defaultWindowIcon = StandaloneAppIcon.TryLoadDefault();
        if (_defaultWindowIcon is not null)
        {
            Icon = _defaultWindowIcon;
        }

        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        Size = new Size(700, 440);
        MinimumSize = new Size(560, 360);
        BackColor = Color.FromArgb(24, 26, 30);
        ForeColor = Color.FromArgb(230, 232, 236);

        _headerFont = new Font("Segoe UI", 11.5f, FontStyle.Bold);
        _bodyFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        _monoFont = new Font("Consolas", 9.5f, FontStyle.Regular);

        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            Padding = new Padding(16, 12, 16, 8),
            BackColor = Color.FromArgb(44, 34, 20),
        };

        var headerLabel = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 26,
            Font = _headerFont,
            ForeColor = Color.FromArgb(255, 208, 120),
            Text = StandaloneInputLocalization.Get("standalone.dialog.softLimit.header"),
        };

        var introLabel = new Label
        {
            Dock = DockStyle.Fill,
            Font = _bodyFont,
            ForeColor = Color.FromArgb(232, 226, 214),
            Text = StandaloneInputLocalization.Get("standalone.dialog.softLimit.bodyIntro"),
        };

        headerPanel.Controls.Add(introLabel);
        headerPanel.Controls.Add(headerLabel);

        string details = StandaloneGameSession.FormatSoftLimitSummary(
            context,
            fallbackTargetPath: fallbackTargetPath,
            localize: true);

        var detailHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 12, 16, 8),
            BackColor = BackColor,
        };

        var detailsBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            BackColor = Color.FromArgb(16, 18, 22),
            ForeColor = Color.FromArgb(228, 232, 238),
            BorderStyle = BorderStyle.FixedSingle,
            Font = _monoFont,
            Text = details,
            TabStop = false,
            SelectionStart = 0,
            SelectionLength = 0,
        };

        var warningLabel = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 40,
            Padding = new Padding(0, 8, 0, 0),
            Font = _bodyFont,
            ForeColor = Color.FromArgb(204, 188, 154),
            Text = StandaloneInputLocalization.Get("standalone.dialog.softLimit.warning"),
        };

        detailHost.Controls.Add(detailsBox);
        detailHost.Controls.Add(warningLabel);

        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 48,
            Padding = new Padding(12, 9, 12, 9),
            BackColor = Color.FromArgb(28, 30, 36),
        };

        var cancelBtn = new Button
        {
            Text = StandaloneInputLocalization.Get("standalone.dialog.softLimit.button.cancel"),
            DialogResult = DialogResult.Cancel,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(96, 30),
            Padding = new Padding(12, 0, 12, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(58, 62, 74),
            ForeColor = Color.White,
            TabIndex = 0,
        };

        var allowOnceBtn = new Button
        {
            Text = StandaloneInputLocalization.Get("standalone.dialog.softLimit.button.allowOnce"),
            DialogResult = DialogResult.OK,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(110, 30),
            Padding = new Padding(12, 0, 12, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(44, 108, 156),
            ForeColor = Color.White,
            TabIndex = 1,
        };

        var rememberBtn = new Button
        {
            Text = StandaloneInputLocalization.Get("standalone.dialog.softLimit.button.remember"),
            DialogResult = DialogResult.Yes,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(168, 30),
            Padding = new Padding(12, 0, 12, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(148, 96, 36),
            ForeColor = Color.White,
            TabIndex = 2,
        };

        buttonPanel.Controls.Add(cancelBtn);
        buttonPanel.Controls.Add(allowOnceBtn);
        buttonPanel.Controls.Add(rememberBtn);

        Controls.Add(detailHost);
        Controls.Add(headerPanel);
        Controls.Add(buttonPanel);

        CancelButton = cancelBtn;
        AcceptButton = cancelBtn;
        ActiveControl = cancelBtn;
    }

    public SoftLimitPromptDecision ShowPrompt(IWin32Window? owner)
    {
        DialogResult result = owner is not null ? ShowDialog(owner) : ShowDialog();
        return result switch
        {
            DialogResult.OK => SoftLimitPromptDecision.AllowOnce,
            DialogResult.Yes => SoftLimitPromptDecision.RememberForPackage,
            _ => SoftLimitPromptDecision.Cancel,
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _defaultWindowIcon?.Dispose();
            _headerFont.Dispose();
            _bodyFont.Dispose();
            _monoFont.Dispose();
        }

        base.Dispose(disposing);
    }
}
