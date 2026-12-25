using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Hypera.Configuration;
using Hypera.Input.Models;
using Hypera.Rendering;
using Hypera.Views.WinForms;

namespace Hypera.Standalone;

/// <summary>
/// Classic Emuera-inspired standalone desktop window combining a menu bar, full-fidelity Skia
/// <see cref="HyperaSkiaControl"/> viewport, synchronized scrollback bar, and bottom command input bar.
/// </summary>
public sealed partial class MainForm : Form
{
    private readonly StandaloneLaunchOptions _initialOptions;
    private readonly MenuStrip _menuStrip;
    private readonly ToolStripMenuItem _fileMenu;
    private readonly ToolStripMenuItem _openPackageMenuItem;
    private readonly ToolStripMenuItem _openFolderMenuItem;
    private readonly ToolStripMenuItem _restartMenuItem;
    private readonly ToolStripMenuItem _saveLogMenuItem;
    private readonly ToolStripMenuItem _openSaveDirMenuItem;
    private readonly ToolStripMenuItem _exitMenuItem;
    private readonly ToolStripMenuItem _editMenu;
    private readonly ToolStripMenuItem _undoMenuItem;
    private readonly ToolStripMenuItem _copyLogMenuItem;
    private readonly ToolStripMenuItem _clearInputMenuItem;
    private readonly ToolStripMenuItem _pluginsMenuItem;
    private readonly ToolStripMenuItem _settingsMenuItem;
    private readonly ToolStripMenuItem _viewMenu;
    private readonly ToolStripMenuItem _scrollBottomMenuItem;
    private readonly ToolStripMenuItem _resetSizeMenuItem;
    private readonly ToolStripMenuItem _fullscreenMenuItem;
    private readonly ToolStripMenuItem _screenFilterMenu;
    private readonly ToolStripMenuItem _filterNoneMenuItem;
    private readonly ToolStripMenuItem _filterLcdMenuItem;
    private readonly ToolStripMenuItem _filterCrtMenuItem;
    private readonly ToolStripMenuItem _filterWarmPaperMenuItem;
    private readonly ToolStripMenuItem _filterGreenMenuItem;
    private readonly ToolStripMenuItem _filterAmberMenuItem;
    private readonly ToolStripMenuItem _filterCustomSkslMenuItem;
    private readonly ToolStripMenuItem _filterIntensityMenu;
    private readonly ToolStripMenuItem[] _filterIntensityItems;
    private readonly ToolStripMenuItem _filterPixelScaleMenu;
    private readonly ToolStripMenuItem[] _filterPixelScaleItems;
    private readonly ToolStripMenuItem _muteMenuItem;
    private readonly ToolStripMenuItem _debugMenu;
    private readonly ToolStripMenuItem _debugLogMenuItem;
    private readonly ToolStripMenuItem _variableEditorMenuItem;
    private readonly ToolStripMenuItem _runtimeInfoMenuItem;
    private readonly ToolStripMenuItem _helpMenu;
    private readonly ToolStripMenuItem _aboutMenuItem;
    private readonly Panel _viewportHostPanel;
    private readonly HyperaSkiaControl _skiaView;
    private readonly VScrollBar _scrollBar;
    private readonly Panel _loadingOverlayPanel;
    private readonly Panel _loadingCardPanel;
    private readonly Label _loadingTitleLabel;
    private readonly Label _loadingStageLabel;
    private readonly SmoothProgressBar _loadingProgressBar;
    private readonly Label _loadingDetailLabel;
    private readonly System.Windows.Forms.Timer _loadingAnimTimer;
    private readonly Stopwatch _loadingStopwatch = new();
    private readonly Panel _inputBarPanel;
    private readonly ImeAwareTextBox _inputTextBox;
    private readonly NonSelectableButton _submitInputButton;
    private readonly NonSelectableButton _toggleOskButton;
    private readonly Label _inputModeBadgeLabel;
    private readonly ToolTip _inputBarToolTip;
    private readonly Label _statusLabel;
    private readonly List<string> _inputHistory = [];

    private StandaloneGameSession? _session;
    private DebugConsoleForm? _debugConsoleForm;
    private VariableEditorForm? _variableEditorForm;
    private DisplayFilterPreference _displayFilterPref;
    private readonly Icon? _defaultWindowIcon;
    private Icon? _customWindowIcon;
    private CancellationTokenSource? _loadCts;
    private int _loadGeneration;
    private bool _isLoading;
    private bool _isClosing;
    private bool _inputBarToolTipDisposed;
    private bool _loadingAnimTimerDisposed;
    private bool _isMenuOpen;
    private bool _isSettingsDialogOpen;
    private int _currentLoadPercent;
    private string? _currentLoadDetail;
    private string? _nonSessionStatusKey = "standalone.status.ready";
    private int _historyCursor = -1;
    private bool _syncingScrollBar;
    private bool _syncingTextBox;
    private bool _isFullscreen;
    private FormBorderStyle _savedBorderStyle;
    private FormWindowState _savedWindowState;
    private Rectangle _savedBounds;
    private bool _menuWasVisibleBeforeFullscreen;
    private string _windowPrefPath;
    private WindowStatePreference _windowPref;
    private WindowTitlePreference _windowTitlePref;
    private UndoPreference _undoPref;
    private InputPreferences _inputPref;
    private Color _inputModeBadgeBorder = Color.FromArgb(20, 184, 166);
    private bool _desiredMaximized;
    private bool _hasPersistedNormalBounds;
    private bool _isWindowShown;
    private bool _isApplyingWindowSettings;
    private int _lastScrollMax = -1;
    private int _lastScrollCurrent = -1;

    public MainForm(StandaloneLaunchOptions initialOptions)
    {
        _initialOptions = initialOptions;
        _windowPrefPath = WindowStatePreferenceStore.ResolveFilePath(
            initialOptions.Target.SaveDirectory,
            AppContext.BaseDirectory);
        HyperaHostConfig hostConfig = WindowStatePreferenceStore.LoadConfig(_windowPrefPath);
        _windowPref = hostConfig.Window ?? WindowStatePreference.Default;
        _undoPref = hostConfig.Undo ?? UndoPreference.Default;
        _displayFilterPref = hostConfig.DisplayFilter ?? DisplayFilterPreference.Default;
        _inputPref = InputPreferenceStore.Load(_windowPrefPath);
        _windowTitlePref = InputPreferenceStore.LoadWindowTitle(_windowPrefPath);
        StandaloneInputLocalization.SetLanguage(InputPreferenceStore.LoadUiLanguage(_windowPrefPath));
        _desiredMaximized = _windowPref.IsMaximized;
        _hasPersistedNormalBounds = _windowPref.HasNormalSize;

        RefreshWindowTitle();
        _defaultWindowIcon = StandaloneAppIcon.TryLoadDefault();
        if (_defaultWindowIcon is not null)
        {
            Icon = _defaultWindowIcon;
        }
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.Black;
        ForeColor = Color.FromArgb(192, 192, 192);
        KeyPreview = true;
        AllowDrop = true;
        MinimumSize = new Size(480, 360);
        Size = new Size(1024, 768);
        ApplyInitialWindowPreference();

        // 1. Top MenuStrip (classic Emuera menu layout)
        _menuStrip = new MenuStrip
        {
            Dock = DockStyle.Top,
            RenderMode = ToolStripRenderMode.System,
        };

        _fileMenu = new ToolStripMenuItem();
        _openPackageMenuItem = new ToolStripMenuItem(string.Empty, null, OnOpenPackageClick)
        {
            ShortcutKeys = Keys.Control | Keys.O,
        };
        _openFolderMenuItem = new ToolStripMenuItem(string.Empty, null, OnOpenFolderClick)
        {
            ShortcutKeys = Keys.Control | Keys.Shift | Keys.O,
        };
        _restartMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => RestartCurrentTarget())
        {
            ShortcutKeys = Keys.Control | Keys.R,
        };
        _saveLogMenuItem = new ToolStripMenuItem(string.Empty, null, OnSaveLogClick)
        {
            ShortcutKeys = Keys.Control | Keys.S,
        };
        _openSaveDirMenuItem = new ToolStripMenuItem(string.Empty, null, OnOpenSaveDirectoryClick);
        _exitMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => Close());
        _fileMenu.DropDownItems.AddRange(
        [
            _openPackageMenuItem,
            _openFolderMenuItem,
            new ToolStripSeparator(),
            _restartMenuItem,
            _saveLogMenuItem,
            _openSaveDirMenuItem,
            new ToolStripSeparator(),
            _exitMenuItem,
        ]);

        _editMenu = new ToolStripMenuItem();
        _undoMenuItem = new ToolStripMenuItem(string.Empty, null, OnUndoLastInputClick)
        {
            ShowShortcutKeys = true,
            Enabled = false,
        };
        _copyLogMenuItem = new ToolStripMenuItem(string.Empty, null, OnCopyConsoleTextClick)
        {
            ShortcutKeys = Keys.Control | Keys.Shift | Keys.C,
        };
        _clearInputMenuItem = new ToolStripMenuItem(string.Empty, null, OnClearInputClick);
        _pluginsMenuItem = new ToolStripMenuItem(string.Empty, null, OnOpenPluginManagerClick);
        _settingsMenuItem = new ToolStripMenuItem(string.Empty, null, OnOpenInputSettingsClick);
        _editMenu.DropDownItems.AddRange(
        [
            _undoMenuItem,
            new ToolStripSeparator(),
            _copyLogMenuItem,
            _clearInputMenuItem,
            new ToolStripSeparator(),
            _pluginsMenuItem,
            _settingsMenuItem,
        ]);

        _viewMenu = new ToolStripMenuItem();
        _scrollBottomMenuItem = new ToolStripMenuItem(string.Empty, null, OnScrollToBottomClick)
        {
            ShowShortcutKeys = true,
        };
        _resetSizeMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => FitWindowToLogicalViewport(persistPreference: true));
        _fullscreenMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ToggleFullscreen())
        {
            ShowShortcutKeys = true,
            CheckOnClick = false,
        };

        _screenFilterMenu = new ToolStripMenuItem();
        _filterNoneMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ApplyScreenFilterPreset(ScreenFilterPreset.None));
        _filterLcdMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ApplyScreenFilterPreset(ScreenFilterPreset.LcdGrid));
        _filterCrtMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ApplyScreenFilterPreset(ScreenFilterPreset.CrtScanlines));
        _filterWarmPaperMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ApplyScreenFilterPreset(ScreenFilterPreset.WarmPaper));
        _filterGreenMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ApplyScreenFilterPreset(ScreenFilterPreset.GreenPhosphor));
        _filterAmberMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ApplyScreenFilterPreset(ScreenFilterPreset.AmberPhosphor));
        _filterCustomSkslMenuItem = new ToolStripMenuItem(string.Empty, null, OnLoadCustomSkslClick);

        _filterIntensityMenu = new ToolStripMenuItem();
        float[] intensityValues = [0.5f, 0.75f, 1.0f];
        _filterIntensityItems = new ToolStripMenuItem[intensityValues.Length];
        for (int i = 0; i < intensityValues.Length; i++)
        {
            float val = intensityValues[i];
            _filterIntensityItems[i] = new ToolStripMenuItem($"{(int)MathF.Round(val * 100f)}%", null, (_, _) => ApplyScreenFilterIntensity(val))
            {
                Tag = val,
            };
            _filterIntensityMenu.DropDownItems.Add(_filterIntensityItems[i]);
        }

        _filterPixelScaleMenu = new ToolStripMenuItem();
        float[] pixelScales = [1.0f, 2.0f, 3.0f, 4.0f];
        _filterPixelScaleItems = new ToolStripMenuItem[pixelScales.Length];
        for (int i = 0; i < pixelScales.Length; i++)
        {
            float val = pixelScales[i];
            _filterPixelScaleItems[i] = new ToolStripMenuItem($"{val:0}x", null, (_, _) => ApplyScreenFilterPixelScale(val))
            {
                Tag = val,
            };
            _filterPixelScaleMenu.DropDownItems.Add(_filterPixelScaleItems[i]);
        }

        _screenFilterMenu.DropDownItems.AddRange(
        [
            _filterNoneMenuItem,
            new ToolStripSeparator(),
            _filterLcdMenuItem,
            _filterCrtMenuItem,
            _filterWarmPaperMenuItem,
            _filterGreenMenuItem,
            _filterAmberMenuItem,
            new ToolStripSeparator(),
            _filterCustomSkslMenuItem,
            new ToolStripSeparator(),
            _filterIntensityMenu,
            _filterPixelScaleMenu,
        ]);

        _muteMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ToggleMute())
        {
            ShortcutKeys = Keys.Control | Keys.M,
            CheckOnClick = false,
        };
        _viewMenu.DropDownItems.AddRange(
        [
            _scrollBottomMenuItem,
            _resetSizeMenuItem,
            _fullscreenMenuItem,
            new ToolStripSeparator(),
            _screenFilterMenu,
            new ToolStripSeparator(),
            _muteMenuItem,
        ]);

        _debugMenu = new ToolStripMenuItem();
        _debugLogMenuItem = new ToolStripMenuItem(string.Empty, null, OnShowDebugLogClick)
        {
            ShortcutKeys = Keys.F12,
        };
        _variableEditorMenuItem = new ToolStripMenuItem(string.Empty, null, OnShowVariableEditorClick)
        {
            ShortcutKeys = Keys.Control | Keys.Shift | Keys.V,
        };
        _runtimeInfoMenuItem = new ToolStripMenuItem(string.Empty, null, OnShowRuntimeInfoClick);
        _debugMenu.DropDownItems.AddRange([_debugLogMenuItem, _variableEditorMenuItem, _runtimeInfoMenuItem]);
        _debugMenu.DropDownItems.AddRange(BuildReplayDebugMenuItems());

        _helpMenu = new ToolStripMenuItem();
        _aboutMenuItem = new ToolStripMenuItem(string.Empty, null, OnShowAboutClick);
        _helpMenu.DropDownItems.Add(_aboutMenuItem);

        _menuStrip.Items.AddRange([_fileMenu, _editMenu, BuildSaveStateMenu(), _viewMenu, _debugMenu, _helpMenu]);
        _menuStrip.MenuActivate += (_, _) =>
        {
            _isMenuOpen = true;
            _skiaView?.NotifyFocusLost();
        };
        _menuStrip.MenuDeactivate += (_, _) =>
        {
            _isMenuOpen = false;
            BeginInvoke(() => SyncFocusForCurrentMode());
        };

        // 2. Center Viewport Panel: Skia canvas + right-edge scrollback bar + startup loading overlay
        _viewportHostPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
        };

        _scrollBar = new VScrollBar
        {
            Dock = DockStyle.Right,
            Minimum = 0,
            Maximum = 0,
            LargeChange = 10,
            SmallChange = 1,
            Enabled = false,
            TabStop = false,
        };
        _scrollBar.ValueChanged += OnScrollBarValueChanged;
        _scrollBar.MouseUp += (_, _) => BeginInvoke(() => SyncFocusForCurrentMode());
        _scrollBar.Scroll += (_, e) =>
        {
            if (e.Type == ScrollEventType.EndScroll)
            {
                BeginInvoke(() => SyncFocusForCurrentMode());
            }
        };

        _skiaView = new HyperaSkiaControl
        {
            Dock = DockStyle.Fill,
            AutoSubmitEngineInput = true,
            FocusOnMouseDown = _inputPref.KeyboardMode == KeyboardInputMode.Modern,
            BackColor = Color.Black,
            OskOverrideDirectories = InputPreferenceStore.ResolveOskOverrideDirectories(
                initialOptions.Target.SaveDirectory,
                AppContext.BaseDirectory),
            InputPreferences = _inputPref,
        };
        _skiaView.ScrollbackChanged += (_, _) => SyncScrollBarFromView();
        _skiaView.ContentUpdated += OnSkiaContentUpdated;
        _skiaView.EngineFaulted += OnEngineFaulted;
        _skiaView.EngineRestartRequested += (_, _) => BeginInvoke(RestartCurrentTarget);
        _skiaView.EngineCompleted += (_, _) => BeginInvoke(Close);
        _skiaView.LogicalPointerUp += (_, _) => SyncFocusForCurrentMode();
        _skiaView.HostActionRequested += OnSkiaHostActionRequested;
        _skiaView.InputStateChanged += OnSkiaInputStateChanged;

        // Dark-themed loading overlay displayed immediately while game bytecode/variables load asynchronously
        _loadingOverlayPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(10, 12, 16),
            Visible = false,
        };
        _loadingOverlayPanel.Resize += (_, _) => UpdateLoadingOverlayLayout();

        _loadingCardPanel = new Panel
        {
            BackColor = Color.FromArgb(18, 21, 28),
        };
        _loadingCardPanel.Paint += (_, pe) =>
        {
            using var borderPen = new Pen(Color.FromArgb(52, 62, 82), 1f);
            pe.Graphics.DrawRectangle(borderPen, 0, 0, _loadingCardPanel.Width - 1, _loadingCardPanel.Height - 1);
        };

        _loadingTitleLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false,
            ForeColor = Color.FromArgb(238, 242, 248),
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 13.5f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            Text = StandaloneInputLocalization.Get("standalone.loading.titleDefault"),
        };

        _loadingStageLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false,
            ForeColor = Color.FromArgb(178, 190, 208),
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 10f, FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft,
            Text = StandaloneInputLocalization.Get("standalone.loading.stage.preparing"),
        };

        _loadingProgressBar = new SmoothProgressBar();

        _loadingDetailLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false,
            ForeColor = Color.FromArgb(132, 146, 168),
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft,
            Text = StandaloneInputLocalization.Format("standalone.loading.detail", "0", "0.0"),
        };

        _loadingCardPanel.Controls.Add(_loadingTitleLabel);
        _loadingCardPanel.Controls.Add(_loadingStageLabel);
        _loadingCardPanel.Controls.Add(_loadingProgressBar);
        _loadingCardPanel.Controls.Add(_loadingDetailLabel);
        _loadingOverlayPanel.Controls.Add(_loadingCardPanel);

        _loadingAnimTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _loadingAnimTimer.Tick += OnLoadingAnimTick;

        _viewportHostPanel.Controls.Add(_skiaView);
        _viewportHostPanel.Controls.Add(_scrollBar);
        _viewportHostPanel.Controls.Add(_loadingOverlayPanel);
        InitializeSaveStateUi();
        _loadingOverlayPanel.BringToFront();

        // 3. Bottom Emuera Input Bar
        _inputBarPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 28,
            Padding = new Padding(4, 3, 4, 3),
            BackColor = Color.FromArgb(18, 18, 22),
        };
        _inputBarPanel.MouseUp += (_, _) => SyncFocusForCurrentMode();

        _inputBarToolTip = new ToolTip
        {
            InitialDelay = 300,
            ReshowDelay = 150,
            AutoPopDelay = 5000,
        };

        _statusLabel = new Label
        {
            Dock = DockStyle.Right,
            AutoSize = false,
            Width = 170,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Color.FromArgb(148, 160, 176),
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
            Text = StandaloneInputLocalization.Get("standalone.status.ready"),
        };
        _statusLabel.MouseUp += (_, _) => SyncFocusForCurrentMode();

        _inputModeBadgeLabel = new Label
        {
            Dock = DockStyle.Right,
            AutoSize = false,
            Width = 52,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(45, 212, 191),
            BackColor = Color.FromArgb(15, 23, 42),
            Font = new Font("Segoe UI", 7.5f, FontStyle.Bold),
            Text = StandaloneInputLocalization.Get("settings.input.badge.input"),
            TabStop = false,
            Visible = false,
            UseMnemonic = false,
        };
        _inputModeBadgeLabel.Paint += OnInputModeBadgePaint;
        _inputModeBadgeLabel.MouseUp += (_, _) => SyncFocusForCurrentMode();

        _toggleOskButton = new NonSelectableButton
        {
            Dock = DockStyle.Right,
            Width = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(26, 30, 38),
            ForeColor = Color.FromArgb(210, 220, 234),
            Font = new Font("Segoe UI Symbol", 9.5f, FontStyle.Regular),
            Text = "\u2328",
            Cursor = Cursors.Hand,
            TabStop = false,
            UseMnemonic = false,
            Padding = Padding.Empty,
        };
        _toggleOskButton.FlatAppearance.BorderColor = Color.FromArgb(52, 62, 78);
        _toggleOskButton.FlatAppearance.BorderSize = 1;
        _toggleOskButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(38, 48, 64);
        _toggleOskButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(20, 118, 110);
        _toggleOskButton.Click += OnToggleOskButtonClick;
        _inputBarToolTip.SetToolTip(_toggleOskButton, StandaloneInputLocalization.Get("settings.input.bar.oskTooltip"));

        _submitInputButton = new NonSelectableButton
        {
            Dock = DockStyle.Right,
            Width = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(22, 48, 52),
            ForeColor = Color.FromArgb(94, 234, 212),
            Font = new Font("Segoe UI Symbol", 9.5f, FontStyle.Bold),
            Text = "\u21B5",
            Cursor = Cursors.Hand,
            TabStop = false,
            UseMnemonic = false,
            Padding = Padding.Empty,
        };
        _submitInputButton.FlatAppearance.BorderColor = Color.FromArgb(20, 148, 136);
        _submitInputButton.FlatAppearance.BorderSize = 1;
        _submitInputButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(19, 78, 74);
        _submitInputButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(13, 148, 136);
        _submitInputButton.Click += OnSubmitInputButtonClick;
        _inputBarToolTip.SetToolTip(_submitInputButton, StandaloneInputLocalization.Get("settings.input.bar.submitTooltip"));

        _inputTextBox = new ImeAwareTextBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(12, 12, 16),
            ForeColor = Color.FromArgb(224, 224, 224),
            Font = new Font("MS Gothic", 10.5f, FontStyle.Regular),
            TabIndex = 0,
        };
        _inputTextBox.KeyDown += OnInputTextBoxKeyDown;
        _inputTextBox.KeyUp += OnInputTextBoxKeyUp;
        _inputTextBox.KeyPress += OnInputTextBoxKeyPress;
        _inputTextBox.TextChanged += OnInputTextBoxTextChanged;
        _inputTextBox.MouseWheel += OnInputTextBoxMouseWheel;
        _inputTextBox.MouseDown += OnInputTextBoxMouseDown;

        // Right-docked controls are ordered innermost-to-outermost: [TextBox] [↵] [⌨] [BADGE] [Slot] [Status]
        _inputBarPanel.Controls.Add(_inputTextBox);
        _inputBarPanel.Controls.Add(_submitInputButton);
        _inputBarPanel.Controls.Add(_toggleOskButton);
        _inputBarPanel.Controls.Add(_inputModeBadgeLabel);
        _inputBarPanel.Controls.Add(_saveSlotStatusLabel);
        _inputBarPanel.Controls.Add(_statusLabel);
        InitializeReplayBar();
        ApplyLocalization();
        ApplyInputPreferencesToUi();
        UpdateInputBarHeight();
        StandaloneInputLocalization.LanguageChanged += OnLanguageChanged;

        // Dock order matters in WinForms: Fill added first, then Top/Bottom
        Controls.Add(_viewportHostPanel);
        Controls.Add(_inputBarPanel);
        Controls.Add(_replayBarPanel);
        Controls.Add(_menuStrip);
        MainMenuStrip = _menuStrip;

        Load += OnFormLoad;
        Shown += OnFormShown;
        Activated += (_, _) =>
        {
            if (_session is not null)
            {
                _session.Engine.IsWindowActive = true;
            }

            BeginInvoke(() => SyncFocusForCurrentMode());
        };
        Deactivate += (_, _) =>
        {
            if (_session is not null)
            {
                _session.Engine.IsWindowActive = false;
                _session.Engine.IsMouseSkip = false;
            }

            if (!_skiaView.IsCapturingBinding)
            {
                _skiaView.NotifyFocusLost();
            }
        };
        KeyDown += OnGlobalKeyDown;
        KeyUp += OnGlobalKeyUp;
        DragEnter += OnFormDragEnter;
        DragDrop += OnFormDragDrop;
        Resize += OnFormResize;
        Move += OnFormMove;
        ResizeEnd += OnFormResizeEnd;
        FormClosing += OnFormClosing;
    }

    private void SetNonSessionStatus(string statusKey)
    {
        _nonSessionStatusKey = statusKey;
        _statusLabel.Text = StandaloneInputLocalization.Get(statusKey);
    }

    private void OnLanguageChanged()
    {
        if (_isClosing || IsDisposed || Disposing)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(ApplyLocalization);
            }
            catch
            {
            }

            return;
        }

        ApplyLocalization();
    }

    private void ApplyLocalization()
    {
        if (_isClosing || IsDisposed || Disposing)
        {
            return;
        }

        RefreshWindowTitle();

        _fileMenu.Text = StandaloneInputLocalization.Get("standalone.menu.file");
        _openPackageMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.file.openPackage");
        _openFolderMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.file.openFolder");
        _restartMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.file.restart");
        _saveLogMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.file.saveLog");
        _openSaveDirMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.file.openSaveDir");
        _exitMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.file.exit");

        _editMenu.Text = StandaloneInputLocalization.Get("standalone.menu.edit");
        _copyLogMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.edit.copyLog");
        _clearInputMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.edit.clearInput");
        _pluginsMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.edit.plugins");
        _settingsMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.edit.settings");

        _viewMenu.Text = StandaloneInputLocalization.Get("standalone.menu.view");
        _scrollBottomMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.scrollBottom");
        _resetSizeMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.fitViewport");
        _fullscreenMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.fullscreen");
        _screenFilterMenu.Text = StandaloneInputLocalization.Get("standalone.menu.view.screenFilter");
        _filterNoneMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.none");
        _filterLcdMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.lcdGrid");
        _filterCrtMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.crtScanlines");
        _filterWarmPaperMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.warmPaper");
        _filterGreenMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.greenPhosphor");
        _filterAmberMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.amberPhosphor");
        _filterCustomSkslMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.customSksl");
        _filterIntensityMenu.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.intensity");
        _filterPixelScaleMenu.Text = StandaloneInputLocalization.Get("standalone.menu.view.filter.pixelScale");
        _muteMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.view.mute");
        SyncScreenFilterMenuChecks();

        _debugMenu.Text = StandaloneInputLocalization.Get("standalone.menu.debug");
        _debugLogMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.debug.console");
        _variableEditorMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.debug.variableEditor");
        _runtimeInfoMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.debug.runtimeInfo");

        _helpMenu.Text = StandaloneInputLocalization.Get("standalone.menu.help");
        _aboutMenuItem.Text = StandaloneInputLocalization.Get("standalone.menu.help.about");

        ApplySaveStateLocalization();
        ApplyReplayLocalization();
        UpdateUndoMenuState(_session?.Engine);

        SetInputBarToolTip(_toggleOskButton, StandaloneInputLocalization.Get("settings.input.bar.oskTooltip"));
        SetInputBarToolTip(_submitInputButton, StandaloneInputLocalization.Get("settings.input.bar.submitTooltip"));
        UpdateConfiguredMenuShortcuts();
        UpdateInputBarControlsState();
        ApplyLoadingOverlayLocalization();

        if (_isLoading)
        {
            _statusLabel.Text = StandaloneInputLocalization.Format(
                "standalone.status.loadingPercent",
                _currentLoadPercent.ToString(CultureInfo.InvariantCulture));
        }
        else if (_session is { } session)
        {
            UpdateStatusBadge(session.Engine);
        }
        else if (_nonSessionStatusKey is { } statusKey)
        {
            _statusLabel.Text = StandaloneInputLocalization.Get(statusKey);
        }

        UpdateInputBarHeight();
    }

    private void OnFormLoad(object? sender, EventArgs e)
    {
        if (_initialOptions.Target.Kind != StandaloneTargetKind.None)
        {
            // Display the loading screen immediately so the window appears on screen without waiting for load I/O
            ShowLoadingOverlay(_initialOptions.Target);
            SetInputBarInteractiveEnabled(false);
            SetNonSessionStatus("standalone.status.loading");
        }
        else
        {
            SetInputBarInteractiveEnabled(false);
            SetNonSessionStatus("standalone.status.noGameLoaded");
        }
    }

    private void OnFormShown(object? sender, EventArgs e)
    {
        _isWindowShown = true;
        UpdateInputBarHeight();
        EnsureClientInsideWorkingArea();

        if (_initialOptions.Target.Kind != StandaloneTargetKind.None)
        {
            _ = LoadTargetAsync(_initialOptions.Target, _initialOptions.IsDebugMode);
        }
        else
        {
            PromptOpenInitialGame();
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.Cancel)
        {
            return;
        }

        _isClosing = true;
        DetachLifecycleEventHandlers();

        bool finalMaximized = _isFullscreen
            ? _savedWindowState == FormWindowState.Maximized
            : WindowState == FormWindowState.Minimized
                ? _desiredMaximized
                : WindowState == FormWindowState.Maximized;
        if (!_isFullscreen && WindowState == FormWindowState.Normal)
        {
            CaptureNormalBounds();
        }

        PersistWindowPreference(explicitMaximized: finalMaximized);

        _loadGeneration++;
        CancellationTokenSource? cts = _loadCts;
        _loadCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        _skiaView.StopLoop();
        _skiaView.Engine = null;

        DisposeLoadingAnimTimer();
        DisposeInputBarToolTip();
        DisposeSaveStateUi();

        if (_debugConsoleForm is not null && !_debugConsoleForm.IsDisposed)
        {
            _debugConsoleForm.DetachAndCleanup();
            _debugConsoleForm.Dispose();
            _debugConsoleForm = null;
        }

        if (_variableEditorForm is not null && !_variableEditorForm.IsDisposed)
        {
            _variableEditorForm.DetachAndCleanup();
            _variableEditorForm.Dispose();
            _variableEditorForm = null;
        }

        _session?.Dispose();
        _session = null;
        _customWindowIcon?.Dispose();
        _customWindowIcon = null;
        _defaultWindowIcon?.Dispose();
    }

    private void DetachLifecycleEventHandlers()
    {
        StandaloneInputLocalization.LanguageChanged -= OnLanguageChanged;
        _skiaView.InputStateChanged -= OnSkiaInputStateChanged;
        _skiaView.HostActionRequested -= OnSkiaHostActionRequested;
        _skiaView.ContentUpdated -= OnSkiaContentUpdated;
    }

    private void DisposeLoadingAnimTimer()
    {
        if (_loadingAnimTimerDisposed)
        {
            return;
        }

        _loadingAnimTimerDisposed = true;
        _loadingAnimTimer.Stop();
        _loadingAnimTimer.Dispose();
    }

    private void DisposeInputBarToolTip()
    {
        if (_inputBarToolTipDisposed)
        {
            return;
        }

        _inputBarToolTipDisposed = true;
        _inputBarToolTip.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _isClosing = true;
            DetachLifecycleEventHandlers();
            DisposeLoadingAnimTimer();
            DisposeInputBarToolTip();
            DisposeSaveStateUi();
            DisposeReplayUi();
        }

        base.Dispose(disposing);
    }
}
