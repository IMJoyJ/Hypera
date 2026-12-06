using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using Hypera.Configuration;
using Hypera.Input.Models;
using Hypera.Views.WinForms;

namespace Hypera.Standalone;

/// <summary>
/// Native PerMonitorV2 DPI-aware dialog for editing <see cref="InputPreferences"/> (keyboard mode,
/// OSK behavior, gamepad settings, all 19 keyboard/gamepad bindings with chord recording and live
/// <see cref="InputBindingValidator"/> diagnostics, JSON import/export) and <see cref="UndoPreference.MaxSteps"/>.
/// </summary>
public sealed class InputSettingsForm : Form
{
    private enum CaptureKind : byte
    {
        None = 0,
        Keyboard = 1,
        Gamepad = 2,
    }

    private sealed record ComboChoice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly Color BgRoot = Color.FromArgb(18, 22, 30);
    private static readonly Color BgCard = Color.FromArgb(26, 32, 44);
    private static readonly Color BgInput = Color.FromArgb(15, 20, 29);
    private static readonly Color BgFooter = Color.FromArgb(22, 27, 37);
    private static readonly Color BgScopeRow = Color.FromArgb(30, 41, 59);
    private static readonly Color BgRowAlt = Color.FromArgb(20, 26, 37);
    private static readonly Color BgButton = Color.FromArgb(42, 51, 68);
    private static readonly Color BgButtonPrimary = Color.FromArgb(13, 148, 136);
    private static readonly Color BgButtonDanger = Color.FromArgb(127, 29, 29);
    private static readonly Color BgCapture = Color.FromArgb(17, 62, 62);
    private static readonly Color BgError = Color.FromArgb(62, 24, 29);
    private static readonly Color BgWarning = Color.FromArgb(58, 44, 18);
    private static readonly Color BorderSubtle = Color.FromArgb(51, 65, 85);
    private static readonly Color BorderTeal = Color.FromArgb(20, 184, 166);
    private static readonly Color BorderError = Color.FromArgb(220, 76, 86);
    private static readonly Color BorderWarning = Color.FromArgb(217, 155, 38);
    private static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);
    private static readonly Color TextTeal = Color.FromArgb(45, 212, 191);
    private static readonly Color TextError = Color.FromArgb(252, 165, 165);
    private static readonly Color TextWarning = Color.FromArgb(253, 224, 128);

    private static readonly ActionScope[] OrderedScopes =
    [
        ActionScope.GameplayNav,
        ActionScope.Scroll,
        ActionScope.StateAndHistory,
        ActionScope.HostChrome,
    ];

    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly HyperaSkiaControl _skiaView;
    private readonly Func<InputPreferences, UndoPreference, (bool Succeeded, string? ErrorMessage)> _onApply;
    private readonly UndoPreference _baseUndoPref;
    private readonly Icon? _windowIcon;
    private readonly System.Windows.Forms.Timer _gamepadStatusTimer;
    private readonly List<Label> _wrappingLabels = [];
    private readonly bool _previousCapturingBinding;

    private bool _restoredCapturingBinding;
    private InputPreferences _workingPrefs;
    private int _workingUndoMaxSteps;
    private bool _syncingControls;
    private bool _hasValidationErrors;
    private CaptureKind _captureKind;
    private GameAction _captureAction;

    // General tab controls
    private RadioButton _legacyModeRadio = null!;
    private RadioButton _modernModeRadio = null!;
    private CheckBox _oskWithMouseCheck = null!;
    private NumericUpDown _undoMaxStepsNumeric = null!;

    // Gamepad tab controls
    private Label _gamepadStatusLabel = null!;
    private CheckBox _gamepadEnabledCheck = null!;
    private ComboBox _gamepadLayoutCombo = null!;
    private ComboBox _pointerModeCombo = null!;
    private ComboBox _pointerCursorCombo = null!;
    private TrackBar _deadzoneTrackBar = null!;
    private NumericUpDown _deadzoneNumeric = null!;
    private Label _deadzoneHintLabel = null!;
    private NumericUpDown _cursorSpeedNumeric = null!;
    private ComboBox _bButtonCombo = null!;

    // Bindings tab controls
    private Panel _validationBannerPanel = null!;
    private Label _validationBannerLabel = null!;
    private Color _validationBannerBorder = BorderWarning;
    private Panel _captureBannerPanel = null!;
    private Label _captureBannerLabel = null!;
    private DataGridView _bindingsGrid = null!;
    private Label _selectedActionLabel = null!;
    private Button _kbAddBtn = null!;
    private Button _kbRemoveBtn = null!;
    private Button _kbClearBtn = null!;
    private Button _kbResetBtn = null!;
    private Button _gpAddBtn = null!;
    private Button _gpRemoveBtn = null!;
    private Button _gpClearBtn = null!;
    private Button _gpResetBtn = null!;

    // Footer controls
    private Label _footerStatusLabel = null!;
    private Button _applyBtn = null!;
    private Button _saveBtn = null!;

    public InputSettingsForm(
        InputPreferences currentPreferences,
        UndoPreference currentUndoPreference,
        HyperaSkiaControl skiaView,
        Func<InputPreferences, UndoPreference, (bool Succeeded, string? ErrorMessage)> onApply)
    {
        ArgumentNullException.ThrowIfNull(currentPreferences);
        ArgumentNullException.ThrowIfNull(currentUndoPreference);
        ArgumentNullException.ThrowIfNull(skiaView);
        ArgumentNullException.ThrowIfNull(onApply);

        _skiaView = skiaView;
        _onApply = onApply;
        _baseUndoPref = currentUndoPreference;
        _workingPrefs = currentPreferences.Clone().Normalize();
        _workingUndoMaxSteps = Math.Clamp(currentUndoPreference.NormalizedMaxSteps, 0, 100);

        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Size = new Size(940, 690);
        MinimumSize = new Size(760, 520);
        BackColor = BgRoot;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.25f, FontStyle.Regular);
        Text = L("settings.input.dialogTitle");

        _windowIcon = StandaloneAppIcon.TryLoadDefault();
        if (_windowIcon is not null)
        {
            Icon = _windowIcon;
        }

        BuildLayout();
        LoadControlsFromWorkingState();
        RefreshBindingsGridAndValidation();
        RefreshGamepadConnectionStatus();

        // Ensure host control stays in binding-capture mode while dialog is open (restored on close/dispose).
        _previousCapturingBinding = _skiaView.IsCapturingBinding;
        _skiaView.IsCapturingBinding = true;
        _ = _skiaView.TryEnableDefaultGamepadProvider();
        _skiaView.GamepadBindingCaptured += OnGamepadBindingCaptured;
        _skiaView.InputStateChanged += OnSkiaInputStateChanged;

        _gamepadStatusTimer = new System.Windows.Forms.Timer { Interval = 600 };
        _gamepadStatusTimer.Tick += (_, _) => RefreshGamepadConnectionStatus();
        _gamepadStatusTimer.Start();

        SizeChanged += (_, _) => UpdateWrappingLabelWidths();
        Shown += (_, _) => UpdateWrappingLabelWidths();
    }

    private static string L(string key) => StandaloneInputLocalization.Get(key);

    private static string LF(string key, params ReadOnlySpan<string> args) =>
        StandaloneInputLocalization.Format(key, args);

    private void BuildLayout()
    {
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 46,
            BackColor = BgFooter,
            Padding = new Padding(16, 0, 16, 0),
        };
        headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawLine(pen, 0, headerPanel.Height - 1, headerPanel.Width, headerPanel.Height - 1);
        };
        headerPanel.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = L("settings.input.title"),
            Font = new Font("Segoe UI", 12f, FontStyle.Bold),
            ForeColor = TextPrimary,
            TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false,
        });

        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Padding = new Point(14, 6),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
        };

        var generalPage = new TabPage(L("settings.input.section.general"))
        {
            BackColor = BgRoot,
            ForeColor = TextPrimary,
            Padding = new Padding(12),
            AutoScroll = true,
            UseVisualStyleBackColor = false,
        };
        generalPage.Controls.Add(BuildGeneralTabContent());

        var gamepadPage = new TabPage(L("settings.input.section.gamepad"))
        {
            BackColor = BgRoot,
            ForeColor = TextPrimary,
            Padding = new Padding(12),
            AutoScroll = true,
            UseVisualStyleBackColor = false,
        };
        gamepadPage.Controls.Add(BuildGamepadTabContent());

        string bindingsTitle = $"{L("settings.input.binding.columnKeyboard")} / {L("settings.input.binding.columnGamepad")}";
        var bindingsPage = new TabPage(bindingsTitle)
        {
            BackColor = BgRoot,
            ForeColor = TextPrimary,
            Padding = new Padding(12),
            UseVisualStyleBackColor = false,
        };
        bindingsPage.Controls.Add(BuildBindingsTabContent());

        tabs.TabPages.Add(generalPage);
        tabs.TabPages.Add(gamepadPage);
        tabs.TabPages.Add(bindingsPage);
        tabs.SelectedIndexChanged += (_, _) =>
        {
            CancelActiveCapture();
            UpdateWrappingLabelWidths();
        };

        var tabHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 8, 10, 6),
            BackColor = BgRoot,
        };
        tabHost.Controls.Add(tabs);

        Panel footerPanel = BuildFooterPanel();

        Controls.Add(tabHost);
        Controls.Add(footerPanel);
        Controls.Add(headerPanel);
    }

    private Control BuildGeneralTabContent()
    {
        var stack = CreateVerticalStack();

        // 1. Keyboard Input Mode card
        Panel modeCard = CreateSectionCard(L("settings.input.mode.label"), out TableLayoutPanel modeBody);
        modeBody.Controls.Add(CreateHintLabel(L("settings.input.mode.hint")), 0, modeBody.RowCount++);

        _legacyModeRadio = new RadioButton
        {
            Text = L("settings.input.mode.legacy"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 8, 0, 2),
            UseMnemonic = false,
        };
        _legacyModeRadio.CheckedChanged += OnKeyboardModeRadioChanged;
        modeBody.Controls.Add(_legacyModeRadio, 0, modeBody.RowCount++);
        modeBody.Controls.Add(CreateHintLabel(L("settings.input.mode.legacyDesc"), leftIndent: 22), 0, modeBody.RowCount++);

        _modernModeRadio = new RadioButton
        {
            Text = L("settings.input.mode.modern"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 10, 0, 2),
            UseMnemonic = false,
        };
        _modernModeRadio.CheckedChanged += OnKeyboardModeRadioChanged;
        modeBody.Controls.Add(_modernModeRadio, 0, modeBody.RowCount++);
        modeBody.Controls.Add(CreateHintLabel(L("settings.input.mode.modernDesc"), leftIndent: 22), 0, modeBody.RowCount++);
        stack.Controls.Add(modeCard, 0, stack.RowCount++);

        // 2. On-Screen Keyboard card
        Panel oskCard = CreateSectionCard(L("settings.input.section.osk"), out TableLayoutPanel oskBody);
        _oskWithMouseCheck = new CheckBox
        {
            Text = L("settings.input.osk.useWhenUsingMouse"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Margin = new Padding(0, 2, 0, 2),
            UseMnemonic = false,
        };
        _oskWithMouseCheck.CheckedChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingPrefs.UseVirtualKeyboardWhenUsingMouse = _oskWithMouseCheck.Checked;
            }
        };
        oskBody.Controls.Add(_oskWithMouseCheck, 0, oskBody.RowCount++);
        oskBody.Controls.Add(CreateHintLabel(L("settings.input.osk.useWhenUsingMouseHint"), leftIndent: 22), 0, oskBody.RowCount++);
        stack.Controls.Add(oskCard, 0, stack.RowCount++);

        // 3. Undo History card
        Panel undoCard = CreateSectionCard(L("settings.input.section.undoHistory"), out TableLayoutPanel undoBody);
        var undoRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 2, 0, 4),
        };
        undoRow.Controls.Add(new Label
        {
            Text = L("settings.input.undo.maxSteps"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 5, 12, 0),
            UseMnemonic = false,
        });
        _undoMaxStepsNumeric = CreateNumeric(min: 0m, max: 100m, increment: 1m, decimals: 0, width: 88);
        _undoMaxStepsNumeric.ValueChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingUndoMaxSteps = (int)_undoMaxStepsNumeric.Value;
            }
        };
        undoRow.Controls.Add(_undoMaxStepsNumeric);
        undoBody.Controls.Add(undoRow, 0, undoBody.RowCount++);
        undoBody.Controls.Add(CreateHintLabel(L("settings.input.undo.maxStepsHint")), 0, undoBody.RowCount++);
        stack.Controls.Add(undoCard, 0, stack.RowCount++);

        // 4. Import / Export JSON card
        Panel ioCard = CreateSectionCard(L("settings.input.section.importExport"), out TableLayoutPanel ioBody);
        var ioRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 2, 0, 2),
        };
        Button importBtn = CreateFlatButton(L("settings.input.importJson"), BgButton, BorderSubtle, minWidth: 120);
        importBtn.Click += OnImportJsonClick;
        Button exportBtn = CreateFlatButton(L("settings.input.exportJson"), BgButton, BorderSubtle, minWidth: 120);
        exportBtn.Margin = new Padding(8, 0, 0, 0);
        exportBtn.Click += OnExportJsonClick;
        ioRow.Controls.Add(importBtn);
        ioRow.Controls.Add(exportBtn);
        ioBody.Controls.Add(ioRow, 0, ioBody.RowCount++);
        stack.Controls.Add(ioCard, 0, stack.RowCount++);

        return stack;
    }

    private Control BuildGamepadTabContent()
    {
        var stack = CreateVerticalStack();

        // 1. Connection & Enable card
        Panel connCard = CreateSectionCard(L("settings.input.section.gamepad"), out TableLayoutPanel connBody);
        _gamepadStatusLabel = new Label
        {
            AutoSize = true,
            ForeColor = TextMuted,
            BackColor = BgInput,
            BorderStyle = BorderStyle.FixedSingle,
            Padding = new Padding(8, 4, 8, 4),
            Margin = new Padding(0, 0, 0, 10),
            UseMnemonic = false,
        };
        connBody.Controls.Add(_gamepadStatusLabel, 0, connBody.RowCount++);

        _gamepadEnabledCheck = new CheckBox
        {
            Text = L("settings.input.gamepad.enabled"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 2),
            UseMnemonic = false,
        };
        _gamepadEnabledCheck.CheckedChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingPrefs.GamepadEnabled = _gamepadEnabledCheck.Checked;
            }
        };
        connBody.Controls.Add(_gamepadEnabledCheck, 0, connBody.RowCount++);
        connBody.Controls.Add(CreateHintLabel(L("settings.input.gamepad.enabledHint"), leftIndent: 22), 0, connBody.RowCount++);
        stack.Controls.Add(connCard, 0, stack.RowCount++);

        // 2. Layout & Quick Presets card
        Panel presetCard = CreateSectionCard(L("settings.input.gamepad.presets"), out TableLayoutPanel presetBody);
        var layoutGrid = CreateTwoColumnFormGrid();

        _gamepadLayoutCombo = CreateComboBox(
        [
            new ComboChoice<GamepadLayoutPreset>(GamepadLayoutPreset.Xbox, L("settings.input.gamepad.layoutXbox")),
            new ComboChoice<GamepadLayoutPreset>(GamepadLayoutPreset.Nintendo, L("settings.input.gamepad.layoutNintendo")),
        ]);
        _gamepadLayoutCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_syncingControls && _gamepadLayoutCombo.SelectedItem is ComboChoice<GamepadLayoutPreset> choice)
            {
                _workingPrefs.ApplyGamepadLayoutPreset(choice.Value, clearFaceButtonOverrides: true);
                RefreshBindingsGridAndValidation();
                SetFooterStatus(LF("settings.input.gamepad.presetApplied", choice.Label), TextTeal);
            }
        };

        var layoutRowFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        layoutRowFlow.Controls.Add(_gamepadLayoutCombo);
        Button swapBtn = CreateFlatButton(L("settings.input.gamepad.swapConfirmCancel"), BgButton, BorderSubtle, minWidth: 140);
        swapBtn.Margin = new Padding(8, 0, 0, 0);
        swapBtn.Click += (_, _) =>
        {
            GamepadLayoutPreset next = _workingPrefs.GamepadLayout == GamepadLayoutPreset.Xbox
                ? GamepadLayoutPreset.Nintendo
                : GamepadLayoutPreset.Xbox;
            _workingPrefs.ApplyGamepadLayoutPreset(next, clearFaceButtonOverrides: true);
            SelectComboValue(_gamepadLayoutCombo, next);
            RefreshBindingsGridAndValidation();
            string label = next == GamepadLayoutPreset.Xbox
                ? L("settings.input.gamepad.layoutXbox")
                : L("settings.input.gamepad.layoutNintendo");
            SetFooterStatus(LF("settings.input.gamepad.presetApplied", label), TextTeal);
        };
        layoutRowFlow.Controls.Add(swapBtn);
        AddFormRow(layoutGrid, L("settings.input.gamepad.layout"), layoutRowFlow);

        presetBody.Controls.Add(layoutGrid, 0, presetBody.RowCount++);

        Button saveChordBtn = CreateFlatButton(L("settings.input.gamepad.presetSaveStateChords"), BgButton, BorderTeal, minWidth: 220);
        saveChordBtn.Margin = new Padding(0, 10, 0, 4);
        saveChordBtn.Click += (_, _) =>
        {
            _workingPrefs.ApplyGamepadSaveStateChordPreset(enabled: true);
            RefreshBindingsGridAndValidation();
            SetFooterStatus(LF("settings.input.gamepad.presetApplied", L("settings.input.gamepad.presetSaveStateChords")), TextTeal);
        };
        presetBody.Controls.Add(saveChordBtn, 0, presetBody.RowCount++);
        presetBody.Controls.Add(CreateHintLabel(L("settings.input.gamepad.presetSaveStateChordsHint")), 0, presetBody.RowCount++);
        stack.Controls.Add(presetCard, 0, stack.RowCount++);

        // 3. Pointer, Deadzone & B-Button card
        Panel tuningCard = CreateSectionCard(L("settings.input.gamepad.pointerMode"), out TableLayoutPanel tuningBody);
        var tuningGrid = CreateTwoColumnFormGrid();

        _pointerModeCombo = CreateComboBox(
        [
            new ComboChoice<PointerControlMode>(PointerControlMode.Focus, L("settings.input.gamepad.pointerModeFocus")),
            new ComboChoice<PointerControlMode>(PointerControlMode.VirtualCursor, L("settings.input.gamepad.pointerModeVirtualCursor")),
        ]);
        _pointerModeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_syncingControls && _pointerModeCombo.SelectedItem is ComboChoice<PointerControlMode> choice)
            {
                _workingPrefs.PointerMode = choice.Value;
            }
        };
        AddFormRow(tuningGrid, L("settings.input.gamepad.pointerMode"), _pointerModeCombo);

        _pointerCursorCombo = CreateComboBox(
        [
            new ComboChoice<PointerCursorMode>(PointerCursorMode.Auto, L("settings.input.gamepad.pointerCursorAuto")),
            new ComboChoice<PointerCursorMode>(PointerCursorMode.Always, L("settings.input.gamepad.pointerCursorAlways")),
            new ComboChoice<PointerCursorMode>(PointerCursorMode.VirtualOnly, L("settings.input.gamepad.pointerCursorVirtualOnly")),
            new ComboChoice<PointerCursorMode>(PointerCursorMode.Never, L("settings.input.gamepad.pointerCursorNever")),
        ]);
        _pointerCursorCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_syncingControls && _pointerCursorCombo.SelectedItem is ComboChoice<PointerCursorMode> choice)
            {
                _workingPrefs.PointerCursor = choice.Value;
            }
        };
        AddFormRow(tuningGrid, L("settings.input.gamepad.pointerCursor"), _pointerCursorCombo);

        var deadzoneFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        _deadzoneTrackBar = new TrackBar
        {
            Minimum = 5,
            Maximum = 60,
            TickFrequency = 5,
            SmallChange = 1,
            LargeChange = 5,
            Width = 220,
            AutoSize = false,
            Height = 28,
            BackColor = BgCard,
            Margin = new Padding(0, 0, 10, 0),
        };
        _deadzoneNumeric = CreateNumeric(min: 0.05m, max: 0.60m, increment: 0.01m, decimals: 2, width: 80);
        _deadzoneTrackBar.ValueChanged += (_, _) =>
        {
            if (_syncingControls) return;
            _syncingControls = true;
            try
            {
                decimal val = _deadzoneTrackBar.Value / 100m;
                _deadzoneNumeric.Value = Math.Clamp(val, _deadzoneNumeric.Minimum, _deadzoneNumeric.Maximum);
                _workingPrefs.AnalogDeadzone = (float)val;
                UpdateDeadzoneHintLabel();
            }
            finally
            {
                _syncingControls = false;
            }
        };
        _deadzoneNumeric.ValueChanged += (_, _) =>
        {
            if (_syncingControls) return;
            _syncingControls = true;
            try
            {
                int trackVal = (int)Math.Round(_deadzoneNumeric.Value * 100m);
                _deadzoneTrackBar.Value = Math.Clamp(trackVal, _deadzoneTrackBar.Minimum, _deadzoneTrackBar.Maximum);
                _workingPrefs.AnalogDeadzone = (float)_deadzoneNumeric.Value;
                UpdateDeadzoneHintLabel();
            }
            finally
            {
                _syncingControls = false;
            }
        };
        deadzoneFlow.Controls.Add(_deadzoneTrackBar);
        deadzoneFlow.Controls.Add(_deadzoneNumeric);
        AddFormRow(tuningGrid, L("settings.input.gamepad.analogDeadzone"), deadzoneFlow);

        _deadzoneHintLabel = CreateHintLabel(string.Empty);
        AddFormHintRow(tuningGrid, _deadzoneHintLabel);

        _cursorSpeedNumeric = CreateNumeric(
            min: (decimal)InputPreferences.MinVirtualCursorSpeed,
            max: (decimal)InputPreferences.MaxVirtualCursorSpeed,
            increment: 25m,
            decimals: 0,
            width: 100);
        _cursorSpeedNumeric.ValueChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingPrefs.VirtualCursorSpeed = (float)_cursorSpeedNumeric.Value;
            }
        };
        AddFormRow(tuningGrid, L("settings.input.gamepad.virtualCursorSpeed"), _cursorSpeedNumeric);
        AddFormHintRow(tuningGrid, CreateHintLabel(L("settings.input.gamepad.virtualCursorSpeedHint")));

        _bButtonCombo = CreateComboBox(
        [
            new ComboChoice<BButtonBehavior>(BButtonBehavior.RightClick, L("settings.input.gamepad.bButtonRightClick")),
            new ComboChoice<BButtonBehavior>(BButtonBehavior.CancelOnly, L("settings.input.gamepad.bButtonCancelOnly")),
            new ComboChoice<BButtonBehavior>(BButtonBehavior.Undo, L("settings.input.gamepad.bButtonUndo")),
            new ComboChoice<BButtonBehavior>(BButtonBehavior.None, L("settings.input.gamepad.bButtonNone")),
        ]);
        _bButtonCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_syncingControls && _bButtonCombo.SelectedItem is ComboChoice<BButtonBehavior> choice)
            {
                _workingPrefs.BButton = choice.Value;
            }
        };
        AddFormRow(tuningGrid, L("settings.input.gamepad.bButtonBehavior"), _bButtonCombo);
        AddFormHintRow(tuningGrid, CreateHintLabel(L("settings.input.gamepad.bButtonHint")));

        tuningBody.Controls.Add(tuningGrid, 0, tuningBody.RowCount++);
        stack.Controls.Add(tuningCard, 0, stack.RowCount++);

        return stack;
    }

    private Control BuildBindingsTabContent()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = BgRoot,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. Live validation banner
        _validationBannerPanel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgWarning,
            Padding = new Padding(10, 7, 10, 7),
            Margin = new Padding(0, 0, 0, 8),
            Visible = false,
        };
        _validationBannerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_validationBannerBorder, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, _validationBannerPanel.Width - 1, _validationBannerPanel.Height - 1);
        };
        _validationBannerLabel = CreateHintLabel(string.Empty);
        _validationBannerLabel.ForeColor = TextWarning;
        _validationBannerLabel.Margin = Padding.Empty;
        _validationBannerPanel.Controls.Add(_validationBannerLabel);
        root.Controls.Add(_validationBannerPanel, 0, 0);

        // 2. Active capture banner
        _captureBannerPanel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgCapture,
            Padding = new Padding(10, 6, 10, 6),
            Margin = new Padding(0, 0, 0, 8),
            Visible = false,
        };
        _captureBannerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderTeal, 1.5f);
            e.Graphics.DrawRectangle(pen, 0, 0, _captureBannerPanel.Width - 1, _captureBannerPanel.Height - 1);
        };
        var captureFlow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        captureFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        captureFlow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _captureBannerLabel = new Label
        {
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 12, 4),
            UseMnemonic = false,
        };
        Button cancelCaptureBtn = CreateFlatButton(L("settings.input.binding.cancelCapture"), BgButtonDanger, BorderError, minWidth: 110);
        cancelCaptureBtn.Click += (_, _) => CancelActiveCapture();
        captureFlow.Controls.Add(_captureBannerLabel, 0, 0);
        captureFlow.Controls.Add(cancelCaptureBtn, 1, 0);
        _captureBannerPanel.Controls.Add(captureFlow);
        root.Controls.Add(_captureBannerPanel, 0, 1);

        // 3. Bindings DataGridView
        _bindingsGrid = new DataGridView
        {
            Dock = DockStyle.Fill,
            BackgroundColor = BgInput,
            GridColor = BorderSubtle,
            BorderStyle = BorderStyle.FixedSingle,
            EnableHeadersVisualStyles = false,
            RowHeadersVisible = false,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            AllowUserToOrderColumns = false,
            ReadOnly = true,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ShowCellToolTips = true,
        };
        _bindingsGrid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = BgCard,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
            Padding = new Padding(6, 6, 6, 6),
            SelectionBackColor = BgCard,
            SelectionForeColor = TextPrimary,
        };
        _bindingsGrid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = BgInput,
            ForeColor = TextPrimary,
            SelectionBackColor = Color.FromArgb(19, 78, 74),
            SelectionForeColor = Color.White,
            Padding = new Padding(6, 4, 6, 4),
            WrapMode = DataGridViewTriState.False,
        };
        _bindingsGrid.RowTemplate.Height = 28;

        _bindingsGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "colAction",
            HeaderText = L("settings.input.binding.columnAction"),
            FillWeight = 34f,
            MinimumWidth = 170,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });
        _bindingsGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "colKeyboard",
            HeaderText = L("settings.input.binding.columnKeyboard"),
            FillWeight = 28f,
            MinimumWidth = 140,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });
        _bindingsGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "colGamepad",
            HeaderText = L("settings.input.binding.columnGamepad"),
            FillWeight = 24f,
            MinimumWidth = 120,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });
        _bindingsGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "colState",
            HeaderText = string.Empty,
            FillWeight = 14f,
            MinimumWidth = 88,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });

        _bindingsGrid.SelectionChanged += (_, _) => UpdateSelectedActionToolbar();
        _bindingsGrid.CellDoubleClick += OnBindingsGridCellDoubleClick;
        root.Controls.Add(_bindingsGrid, 0, 2);

        // 4. Selected action toolbar
        var actionBar = new Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgCard,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 8, 0, 0),
        };
        actionBar.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, actionBar.Width - 1, actionBar.Height - 1);
        };
        var barStack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        barStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _selectedActionLabel = new Label
        {
            AutoSize = true,
            ForeColor = TextTeal,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 6),
            UseMnemonic = false,
        };
        barStack.Controls.Add(_selectedActionLabel, 0, 0);

        var kbFlow = CreateToolbarFlow();
        kbFlow.Controls.Add(new Label
        {
            Text = L("settings.input.section.keyboardBindings") + ":",
            AutoSize = true,
            ForeColor = TextMuted,
            Margin = new Padding(0, 6, 8, 0),
            UseMnemonic = false,
        });
        _kbAddBtn = CreateFlatButton(L("settings.input.binding.add"), BgButtonPrimary, BorderTeal, minWidth: 96);
        _kbAddBtn.Click += (_, _) => BeginCapture(CaptureKind.Keyboard);
        _kbRemoveBtn = CreateFlatButton(L("settings.input.binding.remove"), BgButton, BorderSubtle, minWidth: 76);
        _kbRemoveBtn.Margin = new Padding(6, 0, 0, 0);
        _kbRemoveBtn.Click += (_, _) => RemoveLastKeyboardBinding();
        _kbClearBtn = CreateFlatButton(L("settings.input.binding.clear"), BgButton, BorderSubtle, minWidth: 68);
        _kbClearBtn.Margin = new Padding(6, 0, 0, 0);
        _kbClearBtn.Click += (_, _) => ClearKeyboardBinding();
        _kbResetBtn = CreateFlatButton(L("settings.input.resetAction"), BgButton, BorderSubtle, minWidth: 68);
        _kbResetBtn.Margin = new Padding(6, 0, 0, 0);
        _kbResetBtn.Click += (_, _) => ResetKeyboardBinding();
        kbFlow.Controls.AddRange([_kbAddBtn, _kbRemoveBtn, _kbClearBtn, _kbResetBtn]);
        barStack.Controls.Add(kbFlow, 0, 1);

        var gpFlow = CreateToolbarFlow();
        gpFlow.Margin = new Padding(0, 6, 0, 0);
        gpFlow.Controls.Add(new Label
        {
            Text = L("settings.input.section.gamepadBindings") + ":",
            AutoSize = true,
            ForeColor = TextMuted,
            Margin = new Padding(0, 6, 8, 0),
            UseMnemonic = false,
        });
        _gpAddBtn = CreateFlatButton(L("settings.input.binding.add"), BgButtonPrimary, BorderTeal, minWidth: 96);
        _gpAddBtn.Click += (_, _) => BeginCapture(CaptureKind.Gamepad);
        _gpRemoveBtn = CreateFlatButton(L("settings.input.binding.remove"), BgButton, BorderSubtle, minWidth: 76);
        _gpRemoveBtn.Margin = new Padding(6, 0, 0, 0);
        _gpRemoveBtn.Click += (_, _) => RemoveLastGamepadBinding();
        _gpClearBtn = CreateFlatButton(L("settings.input.binding.clear"), BgButton, BorderSubtle, minWidth: 68);
        _gpClearBtn.Margin = new Padding(6, 0, 0, 0);
        _gpClearBtn.Click += (_, _) => ClearGamepadBinding();
        _gpResetBtn = CreateFlatButton(L("settings.input.resetAction"), BgButton, BorderSubtle, minWidth: 68);
        _gpResetBtn.Margin = new Padding(6, 0, 0, 0);
        _gpResetBtn.Click += (_, _) => ResetGamepadBinding();
        gpFlow.Controls.AddRange([_gpAddBtn, _gpRemoveBtn, _gpClearBtn, _gpResetBtn]);
        barStack.Controls.Add(gpFlow, 0, 2);

        actionBar.Controls.Add(barStack);
        root.Controls.Add(actionBar, 0, 3);

        return root;
    }

    private Panel BuildFooterPanel()
    {
        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 52),
            BackColor = BgFooter,
            Padding = new Padding(12, 10, 12, 10),
        };
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        Button resetAllBtn = CreateFlatButton(L("settings.input.resetDefaults"), BgButton, BorderSubtle, minWidth: 132);
        resetAllBtn.Click += OnResetDefaultsClick;

        _footerStatusLabel = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = TextTeal,
            Padding = new Padding(12, 0, 12, 0),
            UseMnemonic = false,
        };

        var rightFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        _saveBtn = CreateFlatButton(L("settings.input.save"), BgButtonPrimary, BorderTeal, minWidth: 88);
        _saveBtn.Click += OnSaveClick;
        _applyBtn = CreateFlatButton(L("settings.input.apply"), BgButton, BorderSubtle, minWidth: 88);
        _applyBtn.Margin = new Padding(8, 0, 0, 0);
        _applyBtn.Click += OnApplyClick;
        Button cancelBtn = CreateFlatButton(L("settings.input.cancel"), BgButton, BorderSubtle, minWidth: 88);
        cancelBtn.Margin = new Padding(8, 0, 0, 0);
        cancelBtn.Click += (_, _) =>
        {
            CancelActiveCapture();
            DialogResult = DialogResult.Cancel;
            Close();
        };
        rightFlow.Controls.AddRange([_saveBtn, _applyBtn, cancelBtn]);

        grid.Controls.Add(resetAllBtn, 0, 0);
        grid.Controls.Add(_footerStatusLabel, 1, 0);
        grid.Controls.Add(rightFlow, 2, 0);
        footer.Controls.Add(grid);
        return footer;
    }

    private void LoadControlsFromWorkingState()
    {
        _syncingControls = true;
        try
        {
            _legacyModeRadio.Checked = _workingPrefs.KeyboardMode == KeyboardInputMode.Legacy;
            _modernModeRadio.Checked = _workingPrefs.KeyboardMode == KeyboardInputMode.Modern;
            _oskWithMouseCheck.Checked = _workingPrefs.UseVirtualKeyboardWhenUsingMouse;
            _undoMaxStepsNumeric.Value = Math.Clamp(_workingUndoMaxSteps, 0, 100);

            _gamepadEnabledCheck.Checked = _workingPrefs.GamepadEnabled;
            SelectComboValue(_gamepadLayoutCombo, _workingPrefs.GamepadLayout);
            SelectComboValue(_pointerModeCombo, _workingPrefs.PointerMode == PointerControlMode.VirtualCursor
                ? PointerControlMode.VirtualCursor
                : PointerControlMode.Focus);
            SelectComboValue(_pointerCursorCombo, _workingPrefs.PointerCursor);

            decimal dz = Math.Clamp(Math.Round((decimal)_workingPrefs.AnalogDeadzone, 2), _deadzoneNumeric.Minimum, _deadzoneNumeric.Maximum);
            _deadzoneNumeric.Value = dz;
            _deadzoneTrackBar.Value = Math.Clamp((int)Math.Round(dz * 100m), _deadzoneTrackBar.Minimum, _deadzoneTrackBar.Maximum);
            UpdateDeadzoneHintLabel();

            _cursorSpeedNumeric.Value = Math.Clamp(
                Math.Round((decimal)_workingPrefs.VirtualCursorSpeed),
                _cursorSpeedNumeric.Minimum,
                _cursorSpeedNumeric.Maximum);
            SelectComboValue(_bButtonCombo, _workingPrefs.BButton);
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private void UpdateDeadzoneHintLabel()
    {
        string formatted = _deadzoneNumeric.Value.ToString("0.00", CultureInfo.InvariantCulture);
        _deadzoneHintLabel.Text = LF("settings.input.gamepad.analogDeadzoneHint", formatted);
    }

    private void OnKeyboardModeRadioChanged(object? sender, EventArgs e)
    {
        if (_syncingControls)
        {
            return;
        }

        KeyboardInputMode next = _modernModeRadio.Checked ? KeyboardInputMode.Modern : KeyboardInputMode.Legacy;
        if (_workingPrefs.KeyboardMode != next)
        {
            _workingPrefs.KeyboardMode = next;
            RefreshBindingsGridAndValidation();
        }
    }

    private void RefreshGamepadConnectionStatus()
    {
        if (IsDisposed)
        {
            return;
        }

        if (_skiaView.IsGamepadConnected)
        {
            string baseText = LF("settings.input.gamepad.connectedStatus", "1");
            string? devName = _skiaView.GamepadDeviceName;
            _gamepadStatusLabel.Text = string.IsNullOrWhiteSpace(devName) ? baseText : $"{baseText}  —  {devName}";
            _gamepadStatusLabel.ForeColor = TextTeal;
        }
        else
        {
            _gamepadStatusLabel.Text = L("settings.input.gamepad.noneConnected");
            _gamepadStatusLabel.ForeColor = TextMuted;
        }
    }

    private void OnSkiaInputStateChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed)
        {
            RefreshGamepadConnectionStatus();
        }
    }

    private void RefreshBindingsGridAndValidation()
    {
        GameAction? previouslySelected = GetSelectedAction();
        int firstDisplayed = _bindingsGrid.FirstDisplayedScrollingRowIndex;

        EffectiveInputBindings effective = _workingPrefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        IReadOnlyList<BindingValidationIssue> issues = InputBindingValidator.Validate(effective, checkBrowserReserved: false);
        _hasValidationErrors = InputBindingValidator.HasErrors(issues);

        var issuesByAction = new Dictionary<GameAction, List<BindingValidationIssue>>();
        foreach (BindingValidationIssue issue in issues)
        {
            AddIssue(issue.Action, issue);
            if (issue.ConflictingAction is { } other)
            {
                AddIssue(other, issue);
            }
        }

        void AddIssue(GameAction action, BindingValidationIssue issue)
        {
            if (!issuesByAction.TryGetValue(action, out List<BindingValidationIssue>? list))
            {
                list = [];
                issuesByAction[action] = list;
            }

            if (!list.Contains(issue))
            {
                list.Add(issue);
            }
        }

        _bindingsGrid.SuspendLayout();
        try
        {
            _bindingsGrid.Rows.Clear();
            int rowToSelect = -1;
            int actionCounter = 0;

            foreach (ActionScope scope in OrderedScopes)
            {
                int headerIdx = _bindingsGrid.Rows.Add(
                    L($"settings.input.scope.{scope}"),
                    string.Empty,
                    string.Empty,
                    string.Empty);
                DataGridViewRow headerRow = _bindingsGrid.Rows[headerIdx];
                headerRow.Tag = null;
                headerRow.DefaultCellStyle.BackColor = BgScopeRow;
                headerRow.DefaultCellStyle.ForeColor = TextTeal;
                headerRow.DefaultCellStyle.SelectionBackColor = BgScopeRow;
                headerRow.DefaultCellStyle.SelectionForeColor = TextTeal;
                headerRow.DefaultCellStyle.Font = new Font("Segoe UI", 8.75f, FontStyle.Bold);
                headerRow.Height = 25;

                foreach (GameAction action in GameActionMetadata.AllActions)
                {
                    if (action.GetScope() != scope)
                    {
                        continue;
                    }

                    IReadOnlyList<KeyChord> kbList = effective.GetKeyboardBindings(action);
                    IReadOnlyList<GamepadBinding> gpList = effective.GetGamepadBindings(action);
                    string kbDisplay = kbList.Count > 0
                        ? string.Join(", ", kbList.Select(static c => c.ToDisplayLabel()))
                        : L("settings.input.binding.unbound");
                    string gpDisplay = gpList.Count > 0
                        ? string.Join(", ", gpList.Select(b => b.ToDisplayLabel(_workingPrefs.GamepadLayout)))
                        : L("settings.input.binding.unbound");

                    bool isModified =
                        (_workingPrefs.KeyboardOverrides is not null && _workingPrefs.KeyboardOverrides.ContainsKey(action)) ||
                        (_workingPrefs.GamepadOverrides is not null && _workingPrefs.GamepadOverrides.ContainsKey(action));

                    issuesByAction.TryGetValue(action, out List<BindingValidationIssue>? rowIssues);
                    bool rowHasError = rowIssues?.Any(static x => x.Severity == BindingValidationSeverity.Error) == true;
                    bool rowHasWarn = rowIssues?.Any(static x => x.Severity == BindingValidationSeverity.Warning) == true;

                    string statusText = isModified
                        ? L("settings.input.binding.modified")
                        : L("settings.input.binding.default");
                    if (rowHasError)
                    {
                        statusText = "! " + statusText;
                    }
                    else if (rowHasWarn)
                    {
                        statusText = "~ " + statusText;
                    }

                    int rowIdx = _bindingsGrid.Rows.Add(
                        "  " + L($"settings.input.action.{action}"),
                        kbDisplay,
                        gpDisplay,
                        statusText);
                    DataGridViewRow row = _bindingsGrid.Rows[rowIdx];
                    row.Tag = action;

                    Color baseBg = rowHasError ? BgError : rowHasWarn ? BgWarning : (actionCounter % 2 == 1 ? BgRowAlt : BgInput);
                    row.DefaultCellStyle.BackColor = baseBg;
                    if (kbList.Count == 0) row.Cells[1].Style.ForeColor = TextMuted;
                    if (gpList.Count == 0) row.Cells[2].Style.ForeColor = TextMuted;
                    row.Cells[3].Style.ForeColor = rowHasError ? TextError : rowHasWarn ? TextWarning : isModified ? TextTeal : TextMuted;

                    if (rowIssues is { Count: > 0 })
                    {
                        string tip = string.Join(Environment.NewLine, rowIssues.Select(FormatIssueLocalized));
                        for (int c = 0; c < row.Cells.Count; c++)
                        {
                            row.Cells[c].ToolTipText = tip;
                        }
                    }

                    if (previouslySelected == action || (previouslySelected is null && rowToSelect < 0))
                    {
                        rowToSelect = rowIdx;
                    }

                    actionCounter++;
                }
            }

            if (rowToSelect >= 0 && rowToSelect < _bindingsGrid.Rows.Count)
            {
                _bindingsGrid.ClearSelection();
                _bindingsGrid.Rows[rowToSelect].Selected = true;
                _bindingsGrid.CurrentCell = _bindingsGrid.Rows[rowToSelect].Cells[0];
            }

            if (firstDisplayed >= 0 && firstDisplayed < _bindingsGrid.Rows.Count)
            {
                try
                {
                    _bindingsGrid.FirstDisplayedScrollingRowIndex = firstDisplayed;
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        finally
        {
            _bindingsGrid.ResumeLayout();
        }

        UpdateValidationBanner(issues);
        UpdateSelectedActionToolbar();
        _applyBtn.Enabled = !_hasValidationErrors;
        _saveBtn.Enabled = !_hasValidationErrors;
    }

    private void UpdateValidationBanner(IReadOnlyList<BindingValidationIssue> issues)
    {
        if (issues.Count == 0)
        {
            _validationBannerPanel.Visible = false;
            return;
        }

        bool hasErrors = InputBindingValidator.HasErrors(issues);
        _validationBannerPanel.BackColor = hasErrors ? BgError : BgWarning;
        _validationBannerBorder = hasErrors ? BorderError : BorderWarning;
        _validationBannerLabel.ForeColor = hasErrors ? TextError : TextWarning;

        var lines = new List<string>(Math.Min(issues.Count + 1, 5));
        if (hasErrors)
        {
            lines.Add(L("settings.input.validation.hasConflicts"));
        }

        int shown = Math.Min(issues.Count, 3);
        for (int i = 0; i < shown; i++)
        {
            lines.Add("• " + FormatIssueLocalized(issues[i]));
        }

        if (issues.Count > shown)
        {
            lines.Add($"• (+{issues.Count - shown})");
        }

        _validationBannerLabel.Text = string.Join(Environment.NewLine, lines);
        _validationBannerPanel.Visible = true;
        _validationBannerPanel.Invalidate();
        UpdateWrappingLabelWidths();
    }

    private static string FormatIssueLocalized(BindingValidationIssue issue)
    {
        if (issue.Code is BindingIssueCode.DuplicateKeyboardInScope or BindingIssueCode.DuplicateGamepadInScope &&
            issue.ConflictingAction is { } other)
        {
            string otherLabel = L($"settings.input.action.{other}");
            string scopeLabel = L($"settings.input.scope.{issue.Action.GetScope()}");
            return LF("settings.input.validation.conflict", issue.BindingDisplay, otherLabel, scopeLabel);
        }

        if (issue.Code == BindingIssueCode.BarePrintableGlobalHotkey)
        {
            return LF("settings.input.validation.barePrintable", issue.BindingDisplay);
        }

        if (issue.Code == BindingIssueCode.BrowserReservedKey)
        {
            return LF("settings.input.validation.browserReserved", issue.BindingDisplay);
        }

        return issue.Message;
    }

    private GameAction? GetSelectedAction()
    {
        if (_bindingsGrid.SelectedRows.Count > 0 && _bindingsGrid.SelectedRows[0].Tag is GameAction a)
        {
            return a;
        }

        return _bindingsGrid.CurrentRow?.Tag is GameAction cur ? cur : null;
    }

    private void UpdateSelectedActionToolbar()
    {
        GameAction? selected = GetSelectedAction();
        bool hasSelection = selected.HasValue && _captureKind == CaptureKind.None;

        if (selected is { } action)
        {
            EffectiveInputBindings eff = _workingPrefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
            _selectedActionLabel.Text = $"{L($"settings.input.scope.{action.GetScope()}")}  ›  {L($"settings.input.action.{action}")}";
            _kbAddBtn.Enabled = hasSelection;
            _kbRemoveBtn.Enabled = hasSelection && eff.GetKeyboardBindings(action).Count > 0;
            _kbClearBtn.Enabled = hasSelection && eff.GetKeyboardBindings(action).Count > 0;
            _kbResetBtn.Enabled = hasSelection && _workingPrefs.KeyboardOverrides?.ContainsKey(action) == true;

            _gpAddBtn.Enabled = hasSelection;
            _gpRemoveBtn.Enabled = hasSelection && eff.GetGamepadBindings(action).Count > 0;
            _gpClearBtn.Enabled = hasSelection && eff.GetGamepadBindings(action).Count > 0;
            _gpResetBtn.Enabled = hasSelection && _workingPrefs.GamepadOverrides?.ContainsKey(action) == true;
        }
        else
        {
            _selectedActionLabel.Text = "—";
            _kbAddBtn.Enabled = false;
            _kbRemoveBtn.Enabled = false;
            _kbClearBtn.Enabled = false;
            _kbResetBtn.Enabled = false;
            _gpAddBtn.Enabled = false;
            _gpRemoveBtn.Enabled = false;
            _gpClearBtn.Enabled = false;
            _gpResetBtn.Enabled = false;
        }
    }

    private void OnBindingsGridCellDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || _bindingsGrid.Rows[e.RowIndex].Tag is not GameAction)
        {
            return;
        }

        if (e.ColumnIndex == 1)
        {
            BeginCapture(CaptureKind.Keyboard);
        }
        else if (e.ColumnIndex == 2)
        {
            BeginCapture(CaptureKind.Gamepad);
        }
    }

    private void BeginCapture(CaptureKind kind)
    {
        if (GetSelectedAction() is not { } action)
        {
            return;
        }

        _captureKind = kind;
        _captureAction = action;
        string actionName = L($"settings.input.action.{action}");
        string prompt = kind == CaptureKind.Keyboard
            ? L("settings.input.binding.pressKey")
            : L("settings.input.binding.pressGamepad");
        _captureBannerLabel.Text = $"[{actionName}]  {prompt}";
        _captureBannerPanel.Visible = true;
        _captureBannerPanel.Invalidate();
        UpdateSelectedActionToolbar();

        if (kind == CaptureKind.Gamepad)
        {
            _ = _skiaView.TryEnableDefaultGamepadProvider();
        }
    }

    private void CancelActiveCapture()
    {
        if (_captureKind == CaptureKind.None)
        {
            return;
        }

        _captureKind = CaptureKind.None;
        _captureBannerPanel.Visible = false;
        UpdateSelectedActionToolbar();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_captureKind == CaptureKind.Keyboard)
        {
            if (keyData == Keys.Escape)
            {
                CancelActiveCapture();
                return true;
            }

            bool isExtended = (msg.LParam.ToInt64() & (1L << 24)) != 0;
            if (WinFormsKeyMapper.TryMapToKeyChord(keyData, out KeyChord chord, isExtended))
            {
                AddKeyboardChord(_captureAction, chord);
                CancelActiveCapture();
            }

            // Swallow all keys (including modifiers, Tab, Enter, Alt combos, F-keys) while recording.
            return true;
        }

        if (_captureKind == CaptureKind.Gamepad && keyData == Keys.Escape)
        {
            CancelActiveCapture();
            return true;
        }

        if (keyData == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void OnGamepadBindingCaptured(object? sender, GamepadBinding binding)
    {
        if (IsDisposed || _captureKind != CaptureKind.Gamepad)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(() => OnGamepadBindingCaptured(sender, binding));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        AddGamepadBinding(_captureAction, binding);
        CancelActiveCapture();
    }

    private void AddKeyboardChord(GameAction action, KeyChord chord)
    {
        EffectiveInputBindings eff = _workingPrefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        var list = new List<KeyChord>(eff.GetKeyboardBindings(action));
        if (!list.Contains(chord))
        {
            list.Add(chord);
        }

        _workingPrefs.SetKeyboardOverride(action, list, HostPlatformPreset.Desktop);
        RefreshBindingsGridAndValidation();
    }

    private void RemoveLastKeyboardBinding()
    {
        if (GetSelectedAction() is not { } action) return;
        EffectiveInputBindings eff = _workingPrefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        var list = new List<KeyChord>(eff.GetKeyboardBindings(action));
        if (list.Count == 0) return;
        list.RemoveAt(list.Count - 1);
        _workingPrefs.SetKeyboardOverride(action, list, HostPlatformPreset.Desktop);
        RefreshBindingsGridAndValidation();
    }

    private void ClearKeyboardBinding()
    {
        if (GetSelectedAction() is not { } action) return;
        _workingPrefs.SetKeyboardOverride(action, [], HostPlatformPreset.Desktop);
        RefreshBindingsGridAndValidation();
    }

    private void ResetKeyboardBinding()
    {
        if (GetSelectedAction() is not { } action) return;
        _workingPrefs.SetKeyboardOverride(action, null);
        RefreshBindingsGridAndValidation();
    }

    private void AddGamepadBinding(GameAction action, GamepadBinding binding)
    {
        EffectiveInputBindings eff = _workingPrefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        var list = new List<GamepadBinding>(eff.GetGamepadBindings(action));
        if (!list.Contains(binding))
        {
            list.Add(binding);
        }

        _workingPrefs.SetGamepadOverride(action, list, pruneIfMatchesDefault: true);
        RefreshBindingsGridAndValidation();
    }

    private void RemoveLastGamepadBinding()
    {
        if (GetSelectedAction() is not { } action) return;
        EffectiveInputBindings eff = _workingPrefs.ResolveEffectiveBindings(HostPlatformPreset.Desktop);
        var list = new List<GamepadBinding>(eff.GetGamepadBindings(action));
        if (list.Count == 0) return;
        list.RemoveAt(list.Count - 1);
        _workingPrefs.SetGamepadOverride(action, list, pruneIfMatchesDefault: true);
        RefreshBindingsGridAndValidation();
    }

    private void ClearGamepadBinding()
    {
        if (GetSelectedAction() is not { } action) return;
        _workingPrefs.SetGamepadOverride(action, [], pruneIfMatchesDefault: true);
        RefreshBindingsGridAndValidation();
    }

    private void ResetGamepadBinding()
    {
        if (GetSelectedAction() is not { } action) return;
        _workingPrefs.SetGamepadOverride(action, null);
        RefreshBindingsGridAndValidation();
    }

    private void OnResetDefaultsClick(object? sender, EventArgs e)
    {
        CancelActiveCapture();
        DialogResult confirm = MessageBox.Show(
            this,
            L("settings.input.msg.resetConfirm"),
            L("settings.input.resetDefaults"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
        {
            return;
        }

        _workingPrefs.ResetToDefaults();
        _workingUndoMaxSteps = UndoPreference.Default.MaxSteps;
        LoadControlsFromWorkingState();
        RefreshBindingsGridAndValidation();
        SetFooterStatus(L("settings.input.msg.resetDone"), TextTeal);
    }

    private void OnImportJsonClick(object? sender, EventArgs e)
    {
        CancelActiveCapture();
        using var ofd = new OpenFileDialog
        {
            Title = L("settings.input.importJson"),
            Filter = "JSON (*.json)|*.json|All Files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (ofd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            string raw = File.ReadAllText(ofd.FileName, Encoding.UTF8);
            if (!InputPreferencesSerializer.TryDeserialize(raw, out InputPreferences imported))
            {
                MessageBox.Show(this, L("settings.input.msg.importInvalidJson"), L("settings.input.importJson"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _workingPrefs = imported.Normalize();
            LoadControlsFromWorkingState();
            RefreshBindingsGridAndValidation();
            SetFooterStatus(L("settings.input.msg.importSuccess"), TextTeal);
        }
        catch
        {
            MessageBox.Show(this, L("settings.input.msg.importInvalidJson"), L("settings.input.importJson"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnExportJsonClick(object? sender, EventArgs e)
    {
        CancelActiveCapture();
        using var sfd = new SaveFileDialog
        {
            Title = L("settings.input.exportJson"),
            Filter = "JSON (*.json)|*.json|All Files (*.*)|*.*",
            FileName = "hypera-input-settings.json",
        };
        if (sfd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            string json = InputPreferencesSerializer.Serialize(_workingPrefs.Clone().Normalize(), indented: true);
            File.WriteAllText(sfd.FileName, json, s_utf8NoBom);
            SetFooterStatus(L("settings.input.msg.exportSuccess"), TextTeal);
        }
        catch (Exception ex)
        {
            string msg = LF("settings.input.msg.saveFailed", ex.Message);
            MessageBox.Show(this, msg, L("settings.input.exportJson"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnApplyClick(object? sender, EventArgs e)
    {
        _ = TryCommitWorkingState();
    }

    private void OnSaveClick(object? sender, EventArgs e)
    {
        if (TryCommitWorkingState())
        {
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    private bool TryCommitWorkingState()
    {
        CancelActiveCapture();
        if (_hasValidationErrors)
        {
            SetFooterStatus(L("settings.input.validation.hasConflicts"), TextError);
            return false;
        }

        UndoPreference updatedUndo = _baseUndoPref with { MaxSteps = Math.Max(0, _workingUndoMaxSteps) };
        (bool succeeded, string? error) = _onApply(_workingPrefs.Clone().Normalize(), updatedUndo);
        if (!succeeded)
        {
            string msg = LF("settings.input.msg.saveFailed", error ?? string.Empty);
            SetFooterStatus(msg, TextError);
            MessageBox.Show(this, msg, L("settings.input.dialogTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        SetFooterStatus(L("settings.input.msg.saved"), TextTeal);
        return true;
    }

    private void SetFooterStatus(string text, Color color)
    {
        _footerStatusLabel.ForeColor = color;
        _footerStatusLabel.Text = text;
    }

    private void UpdateWrappingLabelWidths()
    {
        int available = Math.Max(320, ClientSize.Width - 110);
        for (int i = 0; i < _wrappingLabels.Count; i++)
        {
            Label lbl = _wrappingLabels[i];
            int target = Math.Max(240, available - lbl.Margin.Horizontal);
            if (lbl.MaximumSize.Width != target)
            {
                lbl.MaximumSize = new Size(target, 0);
            }
        }
    }

    private static TableLayoutPanel CreateVerticalStack()
    {
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 0,
            BackColor = BgRoot,
            Margin = Padding.Empty,
            Padding = new Padding(0, 0, 8, 8),
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        return stack;
    }

    private static Panel CreateSectionCard(string title, out TableLayoutPanel body)
    {
        var card = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgCard,
            Padding = new Padding(14, 12, 14, 12),
            Margin = new Padding(0, 0, 0, 12),
        };
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };

        body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        body.Controls.Add(new Label
        {
            Text = title,
            AutoSize = true,
            ForeColor = TextTeal,
            Font = new Font("Segoe UI", 9.75f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 8),
            UseMnemonic = false,
        }, 0, 0);

        card.Controls.Add(body);
        return card;
    }

    private static TableLayoutPanel CreateTwoColumnFormGrid()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 0,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        return grid;
    }

    private static void AddFormRow(TableLayoutPanel grid, string labelText, Control input)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var lbl = new Label
        {
            Text = labelText,
            AutoSize = true,
            ForeColor = TextPrimary,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 16, 6),
            UseMnemonic = false,
        };
        input.Margin = new Padding(0, 3, 0, 3);
        grid.Controls.Add(lbl, 0, row);
        grid.Controls.Add(input, 1, row);
    }

    private static void AddFormHintRow(TableLayoutPanel grid, Label hintLabel)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        hintLabel.Margin = new Padding(0, 0, 0, 8);
        grid.Controls.Add(hintLabel, 1, row);
    }

    private Label CreateHintLabel(string text, int leftIndent = 0)
    {
        var lbl = new Label
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(720, 0),
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
            Margin = new Padding(leftIndent, 0, 0, 2),
            UseMnemonic = false,
        };
        _wrappingLabels.Add(lbl);
        return lbl;
    }

    private static ComboBox CreateComboBox<T>(IEnumerable<ComboChoice<T>> items)
    {
        var combo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Width = 310,
        };
        foreach (ComboChoice<T> item in items)
        {
            combo.Items.Add(item);
        }

        return combo;
    }

    private static void SelectComboValue<T>(ComboBox combo, T value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboChoice<T> c && EqualityComparer<T>.Default.Equals(c.Value, value))
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private static NumericUpDown CreateNumeric(decimal min, decimal max, decimal increment, int decimals, int width) =>
        new()
        {
            Minimum = min,
            Maximum = max,
            Increment = increment,
            DecimalPlaces = decimals,
            Width = width,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
        };

    private static Button CreateFlatButton(string text, Color backColor, Color borderColor, int minWidth)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(minWidth, 30),
            Padding = new Padding(10, 2, 10, 2),
            FlatStyle = FlatStyle.Flat,
            BackColor = backColor,
            ForeColor = TextPrimary,
            Cursor = Cursors.Hand,
            UseMnemonic = false,
        };
        btn.FlatAppearance.BorderColor = borderColor;
        btn.FlatAppearance.BorderSize = 1;
        return btn;
    }

    private static FlowLayoutPanel CreateToolbarFlow() =>
        new()
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };

    private void RestoreCapturingBindingState()
    {
        if (_restoredCapturingBinding)
        {
            return;
        }

        _restoredCapturingBinding = true;
        if (!_skiaView.IsDisposed)
        {
            _skiaView.IsCapturingBinding = _previousCapturingBinding;
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        CancelActiveCapture();
        _gamepadStatusTimer.Stop();
        _skiaView.GamepadBindingCaptured -= OnGamepadBindingCaptured;
        _skiaView.InputStateChanged -= OnSkiaInputStateChanged;
        RestoreCapturingBindingState();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gamepadStatusTimer.Stop();
            _gamepadStatusTimer.Dispose();
            _skiaView.GamepadBindingCaptured -= OnGamepadBindingCaptured;
            _skiaView.InputStateChanged -= OnSkiaInputStateChanged;
            RestoreCapturingBindingState();
            _windowIcon?.Dispose();
        }

        base.Dispose(disposing);
    }
}
