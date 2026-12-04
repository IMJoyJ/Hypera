using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Hypera.Configuration;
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
    private readonly ToolStripMenuItem _undoMenuItem;
    private readonly ToolStripMenuItem _muteMenuItem;
    private readonly ToolStripMenuItem _fullscreenMenuItem;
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
    private readonly TextBox _inputTextBox;
    private readonly Label _statusLabel;
    private readonly List<string> _inputHistory = [];

    private StandaloneGameSession? _session;
    private DebugConsoleForm? _debugConsoleForm;
    private readonly Icon? _defaultWindowIcon;
    private Icon? _customWindowIcon;
    private CancellationTokenSource? _loadCts;
    private int _loadGeneration;
    private bool _isLoading;
    private bool _isMenuOpen;
    private int _currentLoadPercent;
    private string? _currentLoadDetail;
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
    private UndoPreference _undoPref;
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
        _desiredMaximized = _windowPref.IsMaximized;
        _hasPersistedNormalBounds = _windowPref.HasNormalSize;

        Text = "Hypera Standalone";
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

        var fileMenu = new ToolStripMenuItem("&File");
        var openPackageItem = new ToolStripMenuItem("Open Package / Binary (.hep, .heb, .zip)...", null, OnOpenPackageClick)
        {
            ShortcutKeys = Keys.Control | Keys.O,
        };
        var openFolderItem = new ToolStripMenuItem("Open Game Folder...", null, OnOpenFolderClick)
        {
            ShortcutKeys = Keys.Control | Keys.Shift | Keys.O,
        };
        var restartItem = new ToolStripMenuItem("&Restart Game (BEGIN TITLE)", null, (_, _) => RestartCurrentTarget())
        {
            ShortcutKeys = Keys.Control | Keys.R,
        };
        var saveLogItem = new ToolStripMenuItem("&Save Console Log...", null, OnSaveLogClick)
        {
            ShortcutKeys = Keys.Control | Keys.S,
        };
        var openSaveDirItem = new ToolStripMenuItem("Open Save Directory", null, OnOpenSaveDirectoryClick);
        var exitItem = new ToolStripMenuItem("E&xit", null, (_, _) => Close());
        fileMenu.DropDownItems.AddRange(
        [
            openPackageItem,
            openFolderItem,
            new ToolStripSeparator(),
            restartItem,
            saveLogItem,
            openSaveDirItem,
            new ToolStripSeparator(),
            exitItem,
        ]);

        var editMenu = new ToolStripMenuItem("&Edit");
        _undoMenuItem = new ToolStripMenuItem("&Undo Last Input", null, OnUndoLastInputClick)
        {
            ShortcutKeys = Keys.Alt | Keys.Left,
            Enabled = false,
        };
        var copyLogItem = new ToolStripMenuItem("&Copy Console Text", null, OnCopyConsoleTextClick)
        {
            ShortcutKeys = Keys.Control | Keys.Shift | Keys.C,
        };
        var clearInputItem = new ToolStripMenuItem("Clear Input Box", null, OnClearInputClick);
        editMenu.DropDownItems.AddRange([_undoMenuItem, new ToolStripSeparator(), copyLogItem, clearInputItem]);

        var viewMenu = new ToolStripMenuItem("&View");
        var scrollBottomItem = new ToolStripMenuItem("Scroll to Bottom", null, OnScrollToBottomClick)
        {
            ShortcutKeys = Keys.Control | Keys.End,
        };
        var resetSizeItem = new ToolStripMenuItem("Fit Window to Logical Viewport (1:1)", null, (_, _) => FitWindowToLogicalViewport(persistPreference: true));
        _fullscreenMenuItem = new ToolStripMenuItem("&Fullscreen", null, (_, _) => ToggleFullscreen())
        {
            ShortcutKeys = Keys.F11,
            CheckOnClick = false,
        };
        _muteMenuItem = new ToolStripMenuItem("&Mute Audio", null, (_, _) => ToggleMute())
        {
            ShortcutKeys = Keys.Control | Keys.M,
            CheckOnClick = false,
        };
        viewMenu.DropDownItems.AddRange(
        [
            scrollBottomItem,
            resetSizeItem,
            _fullscreenMenuItem,
            new ToolStripSeparator(),
            _muteMenuItem,
        ]);

        var debugMenu = new ToolStripMenuItem("&Debug");
        var debugLogItem = new ToolStripMenuItem("Open &Debug Console...", null, OnShowDebugLogClick)
        {
            ShortcutKeys = Keys.F12,
        };
        var runtimeInfoItem = new ToolStripMenuItem("Runtime & Package Info...", null, OnShowRuntimeInfoClick);
        debugMenu.DropDownItems.AddRange([debugLogItem, runtimeInfoItem]);

        var helpMenu = new ToolStripMenuItem("&Help");
        var aboutItem = new ToolStripMenuItem("About Hypera Standalone", null, OnShowAboutClick);
        helpMenu.DropDownItems.Add(aboutItem);

        _menuStrip.Items.AddRange([fileMenu, editMenu, BuildSaveStateMenu(), viewMenu, debugMenu, helpMenu]);
        _menuStrip.MenuActivate += (_, _) => _isMenuOpen = true;
        _menuStrip.MenuDeactivate += (_, _) =>
        {
            _isMenuOpen = false;
            BeginInvoke(FocusInputTextBox);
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
        _scrollBar.MouseUp += (_, _) => BeginInvoke(FocusInputTextBox);
        _scrollBar.Scroll += (_, e) =>
        {
            if (e.Type == ScrollEventType.EndScroll)
            {
                BeginInvoke(FocusInputTextBox);
            }
        };

        _skiaView = new HyperaSkiaControl
        {
            Dock = DockStyle.Fill,
            AutoSubmitEngineInput = true,
            FocusOnMouseDown = false,
            BackColor = Color.Black,
        };
        _skiaView.ScrollbackChanged += (_, _) => SyncScrollBarFromView();
        _skiaView.ContentUpdated += (_, _) => OnEngineContentUpdated();
        _skiaView.EngineFaulted += OnEngineFaulted;
        _skiaView.EngineRestartRequested += (_, _) => BeginInvoke(RestartCurrentTarget);
        _skiaView.EngineCompleted += (_, _) => BeginInvoke(Close);
        _skiaView.LogicalPointerUp += (_, _) => FocusInputTextBox();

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
            Text = "Loading Hypera...",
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
            Text = "Preparing runtime...",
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
            Text = "0%  •  0.0s",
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
        _inputBarPanel.MouseUp += (_, _) => FocusInputTextBox();

        _statusLabel = new Label
        {
            Dock = DockStyle.Right,
            AutoSize = false,
            Width = 170,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Color.FromArgb(148, 160, 176),
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
            Text = "Ready",
        };
        _statusLabel.MouseUp += (_, _) => FocusInputTextBox();

        _inputTextBox = new TextBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(12, 12, 16),
            ForeColor = Color.FromArgb(224, 224, 224),
            Font = new Font("MS Gothic", 10.5f, FontStyle.Regular),
            TabIndex = 0,
        };
        _inputTextBox.KeyDown += OnInputTextBoxKeyDown;
        _inputTextBox.KeyPress += OnInputTextBoxKeyPress;
        _inputTextBox.TextChanged += OnInputTextBoxTextChanged;
        _inputTextBox.MouseWheel += OnInputTextBoxMouseWheel;

        _inputBarPanel.Controls.Add(_inputTextBox);
        _inputBarPanel.Controls.Add(_saveSlotStatusLabel);
        _inputBarPanel.Controls.Add(_statusLabel);
        UpdateInputBarHeight();

        // Dock order matters in WinForms: Fill added first, then Top/Bottom
        Controls.Add(_viewportHostPanel);
        Controls.Add(_inputBarPanel);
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

            BeginInvoke(FocusInputTextBox);
        };
        Deactivate += (_, _) =>
        {
            if (_session is not null)
            {
                _session.Engine.IsWindowActive = false;
                _session.Engine.IsMouseSkip = false;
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

    private void OnFormLoad(object? sender, EventArgs e)
    {
        if (_initialOptions.Target.Kind != StandaloneTargetKind.None)
        {
            // Display the loading screen immediately so the window appears on screen without waiting for load I/O
            ShowLoadingOverlay(_initialOptions.Target);
            _inputTextBox.Enabled = false;
            _statusLabel.Text = "Loading...";
        }
        else
        {
            _statusLabel.Text = "No game loaded (Ctrl+O)";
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

    private void FocusInputTextBox()
    {
        if (IsDisposed || !Visible || _isLoading || _isMenuOpen || !_inputTextBox.Enabled || !_inputTextBox.Visible)
        {
            return;
        }

        if (ActiveForm != this)
        {
            return;
        }

        if (!_inputTextBox.Focused)
        {
            _inputTextBox.Focus();
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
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

        _loadingAnimTimer.Stop();
        _loadingAnimTimer.Dispose();
        DisposeSaveStateUi();

        _skiaView.StopLoop();
        _skiaView.Engine = null;
        if (_debugConsoleForm is not null && !_debugConsoleForm.IsDisposed)
        {
            _debugConsoleForm.DetachAndCleanup();
            _debugConsoleForm.Dispose();
            _debugConsoleForm = null;
        }

        _session?.Dispose();
        _session = null;
        _customWindowIcon?.Dispose();
        _customWindowIcon = null;
        _defaultWindowIcon?.Dispose();
    }
}
