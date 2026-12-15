using System.Collections.Concurrent;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Hypera.Configuration;
using Hypera.Input.Models;
using Hypera.Localization;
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

    private readonly record struct WrappingLabelEntry(
        Label Label,
        TabPage OwnerTab,
        TableLayoutPanel? TwoColGrid,
        Control? ScrollStack,
        bool IsBanner);

    private readonly record struct TabWrapCacheKey(
        int Dpi,
        int ClientWidth,
        bool VerticalScrollVisible,
        bool BannerVisible);

    private sealed class FastTabPage(string text) : TabPage(text)
    {
        private bool _firstShowCompleted;

        protected override void SetVisibleCore(bool value)
        {
            if (value && !_firstShowCompleted && !IsDisposed)
            {
                _firstShowCompleted = true;
                List<Control> suspended = SuspendLayoutRecursive(this);
                try
                {
                    base.SetVisibleCore(value);
                }
                finally
                {
                    ResumeLayoutRecursive(suspended, performLayout: true);
                }

                return;
            }

            base.SetVisibleCore(value);
        }
    }

    private ref struct MeasureGraphicsScope
    {
        private InputSettingsForm? _owner;

        public MeasureGraphicsScope(InputSettingsForm owner)
        {
            _owner = owner;
            owner.EnterMeasureScope();
        }

        public void Dispose()
        {
            InputSettingsForm? owner = _owner;
            if (owner is not null)
            {
                _owner = null;
                owner.ExitMeasureScope();
            }
        }
    }

    internal const int DefaultLogicalClientWidth = 1040;
    internal const int DefaultLogicalClientHeight = 760;
    internal const int MinLogicalWidth = 820;
    internal const int MinLogicalHeight = 580;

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
    private static readonly ConcurrentDictionary<string, bool> s_installedFontCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly HyperaSkiaControl _skiaView;
    private readonly Func<InputPreferences, UndoPreference, WindowTitlePreference, (bool Succeeded, string? ErrorMessage)> _onApply;
    private readonly UndoPreference _baseUndoPref;
    private readonly Icon? _windowIcon;
    private string _uiFontFamilyName = string.Empty;
    private Font _bodyFont = null!;
    private Font _bodyBoldFont = null!;
    private Font _headerFont = null!;
    private Font _tabFont = null!;
    private Font _cardTitleFont = null!;
    private Font _optionBoldFont = null!;
    private Font _hintFont = null!;
    private Font _scopeHeaderFont = null!;
    private readonly System.Windows.Forms.Timer _gamepadStatusTimer;
    private readonly List<Action<int>> _dpiMetricUpdaters = [];
    private readonly List<WrappingLabelEntry> _wrappingLabels = [];
    private readonly Dictionary<(Font Font, string Text, int Dpi), Size> _measureCache = [];
    private readonly Dictionary<TabPage, TabWrapCacheKey> _lastWrappedKeyByTab = [];
    private readonly HashSet<TabPage> _laidOutTabs = [];
    private readonly bool _previousCapturingBinding;

    private List<Control>? _buildSuspendedControls;
    private List<Control>? _initialShowSuspended;
    private bool _initialRedrawSuppressed;
    private Graphics? _measureGraphics;
    private int _measureScopeDepth;
    private int _appliedDpi;
    private int _lastBindingsHeaderDpi;
    private bool _bindingsHeaderResizePending = true;
    private bool _isShown;
    private bool _isApplyingWindowSize;
    private bool _hasUserResized;
    private bool _updatingWrappingWidths;
    private Size _sizeBeforeResizeMove;
    private bool _restoredCapturingBinding;
    private bool _revertedOnClose;
    private bool _resourcesDisposed;
    private InputPreferences _workingPrefs;
    private int _workingUndoMaxSteps;
    private WindowTitlePreference _workingWindowTitlePref;
    private string _appliedUiLanguage;
    private string _workingUiLanguage;
    private bool _pendingLanguageRebuild;
    private bool _restoreLanguageComboFocus;
    private bool _syncingControls;
    private bool _hasValidationErrors;
    private CaptureKind _captureKind;
    private GameAction _captureAction;

    private TabControl _tabs = null!;
    private TabPage _bindingsPage = null!;

    // General tab controls
    private ComboBox _languageCombo = null!;
    private RadioButton _titleFollowGameRadio = null!;
    private RadioButton _titleCustomRadio = null!;
    private TextBox _customTitleTextBox = null!;
    private RadioButton _legacyModeRadio = null!;
    private RadioButton _modernModeRadio = null!;
    private CheckBox _oskWithMouseCheck = null!;
    private NumericUpDown _mouseWheelLinesNumeric = null!;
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

    public string SelectedUiLanguage => _workingUiLanguage;

    public InputSettingsForm(
        InputPreferences currentPreferences,
        UndoPreference currentUndoPreference,
        WindowTitlePreference currentWindowTitlePreference,
        HyperaSkiaControl skiaView,
        Func<InputPreferences, UndoPreference, WindowTitlePreference, (bool Succeeded, string? ErrorMessage)> onApply)
    {
        ArgumentNullException.ThrowIfNull(currentPreferences);
        ArgumentNullException.ThrowIfNull(currentUndoPreference);
        ArgumentNullException.ThrowIfNull(currentWindowTitlePreference);
        ArgumentNullException.ThrowIfNull(skiaView);
        ArgumentNullException.ThrowIfNull(onApply);

        StandaloneInputLocalization.ReloadExternalLocales();

        _skiaView = skiaView;
        _onApply = onApply;
        _baseUndoPref = currentUndoPreference;
        _workingPrefs = currentPreferences.Clone().Normalize();
        _workingUndoMaxSteps = Math.Clamp(currentUndoPreference.NormalizedMaxSteps, 0, 100);
        _workingWindowTitlePref = currentWindowTitlePreference.Normalize();
        _appliedUiLanguage = StandaloneInputLocalization.NormalizeLanguageCode(StandaloneInputLocalization.SelectedLanguage);
        _workingUiLanguage = _appliedUiLanguage;

        ApplyUiFontFamily(ResolveUiFontFamily(StandaloneInputLocalization.EffectiveCultureCode));

        // Use AutoScaleMode.None (matching MainForm) with explicit idempotent logical-to-device scaling.
        // WinForms point-based Fonts automatically render at PerMonitorV2 DeviceDpi, while explicit metric
        // updaters scale Form bounds, padding, margins, TrackBar, ComboBox, TabControl, buttons, and
        // DataGridView row/column metrics without double-scaling or hand-coded AutoScaleMode.Dpi quirks.
        int initialDpi = skiaView.IsHandleCreated && skiaView.DeviceDpi > 0
            ? skiaView.DeviceDpi
            : (DeviceDpi > 0 ? DeviceDpi : 96);

        using (BeginMeasureScope())
        {
            var buildSuspended = new List<Control>(128);
            _buildSuspendedControls = buildSuspended;
            SuspendLayout();
            buildSuspended.Add(this);
            try
            {
                AutoScaleMode = AutoScaleMode.None;
                StartPosition = FormStartPosition.CenterParent;
                ShowInTaskbar = false;
                MinimizeBox = false;
                BackColor = BgRoot;
                ForeColor = TextPrimary;
                Font = _bodyFont;
                Text = L("settings.input.dialogTitle");

                _windowIcon = StandaloneAppIcon.TryLoadDefault();
                if (_windowIcon is not null)
                {
                    Icon = _windowIcon;
                }

                BuildLayout();
                ApplyDpiMetrics(initialDpi, force: true);

                Size initialMin = ComputeScaledMinimumOuterSize(initialDpi);
                Size initialClient = ComputeScaledClientSize(initialDpi);
                MinimumSize = initialMin;
                ClientSize = initialClient;

                LoadControlsFromWorkingState();
                RefreshBindingsGridAndValidation(suppressBannerWrapUpdate: true);
                RefreshGamepadConnectionStatus();
            }
            finally
            {
                _buildSuspendedControls = null;
                ResumeLayoutRecursive(buildSuspended, performLayout: false);
            }
        }

        // Ensure host control stays in binding-capture mode while dialog is open (restored on close/dispose).
        _previousCapturingBinding = _skiaView.IsCapturingBinding;
        _skiaView.IsCapturingBinding = true;
        _ = _skiaView.TryEnableDefaultGamepadProvider();
        _skiaView.GamepadBindingCaptured += OnGamepadBindingCaptured;
        _skiaView.InputStateChanged += OnSkiaInputStateChanged;

        _gamepadStatusTimer = new System.Windows.Forms.Timer { Interval = 600 };
        _gamepadStatusTimer.Tick += (_, _) => RefreshGamepadConnectionStatus();
        _gamepadStatusTimer.Start();

        SizeChanged += (_, _) =>
        {
            if (!_isApplyingWindowSize && IsHandleCreated)
            {
                UpdateWrappingLabelWidths(onlyTab: _tabs.SelectedTab);
            }
        };
    }

    internal static float ComputeScaleFactor(int deviceDpi) =>
        deviceDpi > 0 ? MathF.Max(1f, deviceDpi / 96f) : 1f;

    internal static int ScaleLogicalPx(int logicalPx, int deviceDpi) =>
        logicalPx == 0 ? 0 : (int)MathF.Round(logicalPx * ComputeScaleFactor(deviceDpi));

    internal static Padding ScalePadding(int left, int top, int right, int bottom, int deviceDpi) =>
        new(
            ScaleLogicalPx(left, deviceDpi),
            ScaleLogicalPx(top, deviceDpi),
            ScaleLogicalPx(right, deviceDpi),
            ScaleLogicalPx(bottom, deviceDpi));

    internal static Padding ScalePadding(int all, int deviceDpi)
    {
        int px = ScaleLogicalPx(all, deviceDpi);
        return new Padding(px);
    }

    internal static Size ComputeScaledClientSize(int deviceDpi) =>
        new(
            ScaleLogicalPx(DefaultLogicalClientWidth, deviceDpi),
            ScaleLogicalPx(DefaultLogicalClientHeight, deviceDpi));

    internal static Size ComputeScaledMinimumOuterSize(int deviceDpi) =>
        new(
            ScaleLogicalPx(MinLogicalWidth, deviceDpi),
            ScaleLogicalPx(MinLogicalHeight, deviceDpi));

    internal static Size ComputeClampedOuterSize(Size desiredOuter, Rectangle workingArea, double maxFraction = 0.92)
    {
        if (workingArea.Width <= 0 || workingArea.Height <= 0)
        {
            return desiredOuter;
        }

        int maxW = Math.Max(320, (int)Math.Floor(workingArea.Width * maxFraction));
        int maxH = Math.Max(240, (int)Math.Floor(workingArea.Height * maxFraction));
        return new Size(
            Math.Min(desiredOuter.Width, maxW),
            Math.Min(desiredOuter.Height, maxH));
    }

    private int ActiveDpi => _appliedDpi > 0 ? _appliedDpi : (DeviceDpi > 0 ? DeviceDpi : 96);

    private void RegisterDpiMetric(Action<int> updater) => _dpiMetricUpdaters.Add(updater);

    private static readonly string[] s_zhUiFonts = ["Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI"];
    private static readonly string[] s_jaUiFonts = ["Yu Gothic UI", "Meiryo UI", "Meiryo", "Segoe UI"];
    private static readonly string[] s_defaultUiFonts = ["Segoe UI"];

    internal static string ResolveUiFontFamily(string? cultureCode)
    {
        string[] candidates;
        if (!string.IsNullOrEmpty(cultureCode) && cultureCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            candidates = s_zhUiFonts;
        }
        else if (!string.IsNullOrEmpty(cultureCode) && cultureCode.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            candidates = s_jaUiFonts;
        }
        else
        {
            candidates = s_defaultUiFonts;
        }

        for (int i = 0; i < candidates.Length; i++)
        {
            if (IsFontFamilyInstalled(candidates[i]))
            {
                return candidates[i];
            }
        }

        return SystemFonts.MessageBoxFont?.FontFamily.Name ?? "Microsoft Sans Serif";
    }

    private static bool IsFontFamilyInstalled(string familyName) =>
        s_installedFontCache.GetOrAdd(familyName, static name =>
        {
            try
            {
                using var family = new FontFamily(name);
                return family.IsStyleAvailable(FontStyle.Regular);
            }
            catch
            {
                return false;
            }
        });

    private Font[]? ApplyUiFontFamily(string familyName)
    {
        if (string.Equals(_uiFontFamilyName, familyName, StringComparison.OrdinalIgnoreCase) && _bodyFont is not null)
        {
            return null;
        }

        Font[]? oldFonts = _bodyFont is null
            ? null
            : [_bodyFont, _bodyBoldFont, _headerFont, _tabFont, _cardTitleFont, _optionBoldFont, _hintFont, _scopeHeaderFont];

        _uiFontFamilyName = familyName;
        _bodyFont = new Font(familyName, 9.25f, FontStyle.Regular);
        _bodyBoldFont = new Font(familyName, 9.25f, FontStyle.Bold);
        _headerFont = new Font(familyName, 12f, FontStyle.Bold);
        _tabFont = new Font(familyName, 9.5f, FontStyle.Regular);
        _cardTitleFont = new Font(familyName, 9.75f, FontStyle.Bold);
        _optionBoldFont = new Font(familyName, 9.5f, FontStyle.Bold);
        _hintFont = new Font(familyName, 8.5f, FontStyle.Regular);
        _scopeHeaderFont = new Font(familyName, 8.75f, FontStyle.Bold);
        _measureCache.Clear();
        return oldFonts;
    }

    private static void DisposeFontArray(Font[]? fonts)
    {
        if (fonts is null)
        {
            return;
        }

        for (int i = 0; i < fonts.Length; i++)
        {
            fonts[i].Dispose();
        }
    }

    private T SuspendForBuild<T>(T control) where T : Control
    {
        if (_buildSuspendedControls is { } list)
        {
            control.SuspendLayout();
            list.Add(control);
        }

        return control;
    }

    private static List<Control> SuspendLayoutRecursive(Control root)
    {
        var suspended = new List<Control>(128);
        var stack = new Stack<Control>(64);
        stack.Push(root);
        while (stack.Count > 0)
        {
            Control current = stack.Pop();
            if (current.IsDisposed)
            {
                continue;
            }

            current.SuspendLayout();
            suspended.Add(current);

            Control.ControlCollection children = current.Controls;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }

        return suspended;
    }

    private static void ResumeLayoutRecursive(
        List<Control> suspended,
        bool performLayout,
        TabPage? deferOtherTabsThan = null)
    {
        for (int i = suspended.Count - 1; i >= 0; i--)
        {
            Control control = suspended[i];
            if (!control.IsDisposed)
            {
                control.ResumeLayout(performLayout: false);
            }
        }

        if (!performLayout || suspended.Count == 0)
        {
            return;
        }

        Control root = suspended[0];
        if (!root.IsDisposed)
        {
            root.PerformLayout();
        }

        if (deferOtherTabsThan is { IsDisposed: false } activeTab && !ReferenceEquals(activeTab, root))
        {
            activeTab.PerformLayout();
        }
    }

    private MeasureGraphicsScope BeginMeasureScope() => new(this);

    private void EnterMeasureScope()
    {
        if (_measureScopeDepth++ == 0 && _measureGraphics is null)
        {
            _measureGraphics = Graphics.FromHwnd(IntPtr.Zero);
        }
    }

    private void ExitMeasureScope()
    {
        if (_measureScopeDepth <= 0)
        {
            return;
        }

        if (--_measureScopeDepth == 0 && _measureGraphics is not null)
        {
            _measureGraphics.Dispose();
            _measureGraphics = null;
        }
    }

    internal void ApplyDpiMetrics(int deviceDpi, bool force = false)
    {
        int normalizedDpi = deviceDpi > 0 ? deviceDpi : 96;
        if (!force && _appliedDpi == normalizedDpi)
        {
            return;
        }

        _appliedDpi = normalizedDpi;
        _lastWrappedKeyByTab.Clear();
        _laidOutTabs.Clear();
        _bindingsHeaderResizePending = true;

        using MeasureGraphicsScope _ = BeginMeasureScope();
        List<Control> suspended = SuspendLayoutRecursive(this);
        try
        {
            for (int i = 0; i < _dpiMetricUpdaters.Count; i++)
            {
                _dpiMetricUpdaters[i](normalizedDpi);
            }
        }
        finally
        {
            bool shouldLayout = IsHandleCreated && _buildSuspendedControls is null;
            TabPage? activeTab = shouldLayout && _tabs is { IsDisposed: false } ? _tabs.SelectedTab : null;
            ResumeLayoutRecursive(suspended, performLayout: shouldLayout, deferOtherTabsThan: activeTab);
            if (activeTab is not null)
            {
                _laidOutTabs.Add(activeTab);
            }
        }
    }

    private Size MeasureSingleLine(string text, Font font, int targetDpi)
    {
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        string sample = string.IsNullOrEmpty(text) ? "Ag" : text;
        (Font, string, int) key = (font, sample, targetDpi);
        if (_measureCache.TryGetValue(key, out Size cached))
        {
            return cached;
        }

        Graphics? owned = null;
        Graphics g = _measureGraphics ?? (owned = Graphics.FromHwnd(IntPtr.Zero));
        try
        {
            Size measured = TextRenderer.MeasureText(g, sample, font, new Size(int.MaxValue, int.MaxValue), flags);
            float measureDpi = g.DpiY > 0 ? g.DpiY : 96f;
            int effectiveTarget = targetDpi > 0 ? targetDpi : (int)MathF.Round(measureDpi);
            Size result = MathF.Abs(effectiveTarget - measureDpi) > 0.5f
                ? new Size(
                    (int)MathF.Round(measured.Width * (effectiveTarget / measureDpi)),
                    (int)MathF.Round(measured.Height * (effectiveTarget / measureDpi)))
                : measured;
            _measureCache[key] = result;
            return result;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private int ComputeActionRowHeight(int deviceDpi)
    {
        int textH = MeasureSingleLine("Ag", _bodyFont, deviceDpi).Height;
        return Math.Max(ScaleLogicalPx(30, deviceDpi), textH + ScaleLogicalPx(12, deviceDpi));
    }

    private int ComputeScopeRowHeight(int deviceDpi)
    {
        int textH = MeasureSingleLine("Ag", _scopeHeaderFont, deviceDpi).Height;
        return Math.Max(ScaleLogicalPx(26, deviceDpi), textH + ScaleLogicalPx(10, deviceDpi));
    }

    private void ApplyBindingsGridRowHeights(int deviceDpi)
    {
        if (_bindingsGrid is null || _bindingsGrid.IsDisposed)
        {
            return;
        }

        int actionH = ComputeActionRowHeight(deviceDpi);
        int scopeH = ComputeScopeRowHeight(deviceDpi);
        if (_bindingsGrid.RowTemplate.Height != actionH)
        {
            _bindingsGrid.RowTemplate.Height = actionH;
        }

        for (int i = 0; i < _bindingsGrid.Rows.Count; i++)
        {
            DataGridViewRow row = _bindingsGrid.Rows[i];
            int targetH = row.Tag is null ? scopeH : actionH;
            if (row.Height != targetH)
            {
                row.Height = targetH;
            }
        }

        EnsureBindingsHeaderHeight(deviceDpi);
    }

    private void EnsureBindingsHeaderHeight(int deviceDpi)
    {
        if (_bindingsGrid is null || _bindingsGrid.IsDisposed || !_bindingsGrid.IsHandleCreated)
        {
            return;
        }

        if (!_bindingsHeaderResizePending && _lastBindingsHeaderDpi == deviceDpi)
        {
            return;
        }

        if (_tabs is { IsDisposed: false } && !ReferenceEquals(_tabs.SelectedTab, _bindingsPage))
        {
            _bindingsHeaderResizePending = true;
            return;
        }

        _bindingsGrid.AutoResizeColumnHeadersHeight();
        _lastBindingsHeaderDpi = deviceDpi;
        _bindingsHeaderResizePending = false;
    }

    private void ApplyWindowSizeAndClamp(
        int deviceDpi,
        Rectangle workArea,
        bool applyDefaultSize,
        bool centerOverOwner,
        Size? preferredOuterSize = null)
    {
        _isApplyingWindowSize = true;
        try
        {
            Size frameDelta = Size - ClientSize;
            Size scaledClient = ComputeScaledClientSize(deviceDpi);
            Size desiredOuter = applyDefaultSize
                ? new Size(scaledClient.Width + frameDelta.Width, scaledClient.Height + frameDelta.Height)
                : (preferredOuterSize is { Width: > 0, Height: > 0 } preferred ? preferred : Size);
            Size clampedOuter = ComputeClampedOuterSize(desiredOuter, workArea);
            Size scaledMin = ComputeScaledMinimumOuterSize(deviceDpi);
            Size clampedMin = new(
                Math.Min(scaledMin.Width, clampedOuter.Width),
                Math.Min(scaledMin.Height, clampedOuter.Height));

            MinimumSize = clampedMin;
            Size targetSize = new(
                Math.Max(clampedMin.Width, clampedOuter.Width),
                Math.Max(clampedMin.Height, clampedOuter.Height));
            if (Size != targetSize)
            {
                Size = targetSize;
            }

            if (workArea.Width > 0 && workArea.Height > 0)
            {
                int x;
                int y;
                if (centerOverOwner)
                {
                    StartPosition = FormStartPosition.Manual;
                    if (Owner is { IsDisposed: false, Visible: true } owner)
                    {
                        x = owner.Left + (owner.Width - Width) / 2;
                        y = owner.Top + (owner.Height - Height) / 2;
                    }
                    else
                    {
                        x = workArea.Left + (workArea.Width - Width) / 2;
                        y = workArea.Top + (workArea.Height - Height) / 2;
                    }
                }
                else
                {
                    x = Left;
                    y = Top;
                }

                int clampedX = Math.Clamp(x, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
                int clampedY = Math.Clamp(y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
                if (Location.X != clampedX || Location.Y != clampedY)
                {
                    Location = new Point(clampedX, clampedY);
                }
            }
        }
        finally
        {
            _isApplyingWindowSize = false;
        }
    }

    private const int WmSetRedraw = 0x000B;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwFrame = 0x0400;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(nint hWnd, nint lprcUpdate, nint hrgnUpdate, uint flags);

    private void SetRedrawEnabled(bool enabled, bool invalidateAll = false)
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }

        SendMessage(Handle, WmSetRedraw, enabled ? 1 : 0, 0);
        if (enabled && invalidateAll)
        {
            RedrawWindow(Handle, 0, 0, RdwErase | RdwFrame | RdwInvalidate | RdwAllChildren);
        }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && !_isShown && !IsDisposed)
        {
            using MeasureGraphicsScope _ = BeginMeasureScope();
            _initialShowSuspended = SuspendLayoutRecursive(this);
            try
            {
                base.SetVisibleCore(value);
            }
            finally
            {
                ReleaseInitialShowSuspension(performLayout: true);
                if (IsHandleCreated && !IsDisposed)
                {
                    UpdateWrappingLabelWidths(onlyTab: _tabs.SelectedTab);
                }

                if (_initialRedrawSuppressed)
                {
                    _initialRedrawSuppressed = false;
                    SetRedrawEnabled(true, invalidateAll: true);
                }
            }

            return;
        }

        base.SetVisibleCore(value);
    }

    private void ReleaseInitialShowSuspension(bool performLayout)
    {
        List<Control>? suspended = _initialShowSuspended;
        if (suspended is null)
        {
            return;
        }

        _initialShowSuspended = null;
        TabPage? activeTab = _tabs is { IsDisposed: false } ? _tabs.SelectedTab : null;
        ResumeLayoutRecursive(suspended, performLayout: performLayout, deferOtherTabsThan: activeTab);
        if (performLayout && activeTab is not null)
        {
            _laidOutTabs.Add(activeTab);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (DeviceDpi > 0 && DeviceDpi != _appliedDpi)
        {
            ApplyDpiMetrics(DeviceDpi, force: true);
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        int currentDpi = DeviceDpi > 0 ? DeviceDpi : ActiveDpi;
        using MeasureGraphicsScope _ = BeginMeasureScope();
        bool ownedSuspend = _initialShowSuspended is null;
        List<Control>? localSuspended = ownedSuspend ? SuspendLayoutRecursive(this) : null;
        try
        {
            if (!ownedSuspend && IsHandleCreated)
            {
                SetRedrawEnabled(false);
                _initialRedrawSuppressed = true;
            }

            bool dpiChanged = currentDpi != _appliedDpi;
            if (dpiChanged)
            {
                ApplyDpiMetrics(currentDpi);
            }

            Rectangle workArea = (Owner is { IsDisposed: false } ? Screen.FromControl(Owner) : Screen.FromControl(this)).WorkingArea;
            ApplyWindowSizeAndClamp(currentDpi, workArea, applyDefaultSize: true, centerOverOwner: true);
            if (dpiChanged)
            {
                ApplyBindingsGridRowHeights(currentDpi);
            }
            else
            {
                EnsureBindingsHeaderHeight(currentDpi);
            }

            UpdateWrappingLabelWidths(onlyTab: _tabs.SelectedTab);
        }
        finally
        {
            if (ownedSuspend && localSuspended is not null)
            {
                TabPage? activeTab = _tabs is { IsDisposed: false } ? _tabs.SelectedTab : null;
                ResumeLayoutRecursive(localSuspended, performLayout: true, deferOtherTabsThan: activeTab);
                if (activeTab is not null)
                {
                    _laidOutTabs.Add(activeTab);
                }
            }
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _isShown = true;
        int currentDpi = DeviceDpi > 0 ? DeviceDpi : ActiveDpi;
        EnsureBindingsHeaderHeight(currentDpi);
        UpdateWrappingLabelWidths(onlyTab: _tabs.SelectedTab);
    }

    protected override void OnResizeBegin(EventArgs e)
    {
        base.OnResizeBegin(e);
        _sizeBeforeResizeMove = Size;
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        if (_isShown && !_isApplyingWindowSize && Size != _sizeBeforeResizeMove)
        {
            _hasUserResized = true;
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        int newDpi = e.DeviceDpiNew > 0 ? e.DeviceDpiNew : DeviceDpi;
        Rectangle suggested = e.SuggestedRectangle;
        Rectangle targetWorkArea = suggested is { Width: > 0, Height: > 0 }
            ? Screen.FromRectangle(suggested).WorkingArea
            : Screen.FromControl(this).WorkingArea;

        // Relax MinimumSize before base.OnDpiChanged so moving from high DPI to lower DPI is not clamped to old min.
        Size nextMin = ComputeClampedOuterSize(ComputeScaledMinimumOuterSize(newDpi), targetWorkArea);
        if (nextMin.Width < MinimumSize.Width || nextMin.Height < MinimumSize.Height)
        {
            _isApplyingWindowSize = true;
            try
            {
                MinimumSize = new Size(
                    Math.Min(MinimumSize.Width, nextMin.Width),
                    Math.Min(MinimumSize.Height, nextMin.Height));
            }
            finally
            {
                _isApplyingWindowSize = false;
            }
        }

        base.OnDpiChanged(e);
        using MeasureGraphicsScope _ = BeginMeasureScope();
        List<Control> suspended = SuspendLayoutRecursive(this);
        try
        {
            ApplyDpiMetrics(newDpi, force: true);

            Rectangle workArea = Screen.FromControl(this).WorkingArea;
            ApplyWindowSizeAndClamp(
                newDpi,
                workArea,
                applyDefaultSize: !_hasUserResized,
                centerOverOwner: !_isShown,
                preferredOuterSize: _hasUserResized ? suggested.Size : null);
            ApplyBindingsGridRowHeights(newDpi);
        }
        finally
        {
            TabPage? activeTab = _tabs is { IsDisposed: false } ? _tabs.SelectedTab : null;
            ResumeLayoutRecursive(suspended, performLayout: true, deferOtherTabsThan: activeTab);
            if (activeTab is not null)
            {
                _laidOutTabs.Add(activeTab);
            }
        }

        UpdateWrappingLabelWidths(onlyTab: _tabs.SelectedTab);
    }

    private static string L(string key) => StandaloneInputLocalization.Get(key);

    private static string LF(string key, params ReadOnlySpan<string> args) =>
        StandaloneInputLocalization.Format(key, args);

    private void BuildLayout()
    {
        var headerPanel = SuspendForBuild(new Panel
        {
            Dock = DockStyle.Top,
            BackColor = BgFooter,
        });
        headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawLine(pen, 0, headerPanel.Height - 1, headerPanel.Width, headerPanel.Height - 1);
        };
        var headerTitleLabel = new Label
        {
            Dock = DockStyle.Fill,
            Text = L("settings.input.title"),
            Font = _headerFont,
            ForeColor = TextPrimary,
            TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false,
        };
        headerPanel.Controls.Add(headerTitleLabel);
        RegisterDpiMetric(dpi =>
        {
            headerPanel.Padding = ScalePadding(20, 0, 20, 0, dpi);
            int titleH = MeasureSingleLine(headerTitleLabel.Text, _headerFont, dpi).Height;
            headerPanel.Height = Math.Max(ScaleLogicalPx(56, dpi), titleH + ScaleLogicalPx(24, dpi));
        });

        _tabs = SuspendForBuild(new TabControl
        {
            Dock = DockStyle.Fill,
            Font = _tabFont,
        });
        RegisterDpiMetric(dpi =>
        {
            var nextPad = new Point(ScaleLogicalPx(14, dpi), ScaleLogicalPx(6, dpi));
            if (_tabs.Padding != nextPad)
            {
                _tabs.Padding = nextPad;
            }
        });

        var generalPage = SuspendForBuild(new FastTabPage(L("settings.input.section.general"))
        {
            BackColor = BgRoot,
            ForeColor = TextPrimary,
            AutoScroll = true,
            UseVisualStyleBackColor = false,
        });
        RegisterDpiMetric(dpi =>
        {
            generalPage.Padding = ScalePadding(14, 12, 14, 12, dpi);
            generalPage.AutoScrollMargin = new Size(0, ScaleLogicalPx(16, dpi));
        });
        generalPage.Controls.Add(BuildGeneralTabContent(generalPage));

        var gamepadPage = SuspendForBuild(new FastTabPage(L("settings.input.section.gamepad"))
        {
            BackColor = BgRoot,
            ForeColor = TextPrimary,
            AutoScroll = true,
            UseVisualStyleBackColor = false,
        });
        RegisterDpiMetric(dpi =>
        {
            gamepadPage.Padding = ScalePadding(14, 12, 14, 12, dpi);
            gamepadPage.AutoScrollMargin = new Size(0, ScaleLogicalPx(16, dpi));
        });
        gamepadPage.Controls.Add(BuildGamepadTabContent(gamepadPage));

        string bindingsTitle = $"{L("settings.input.binding.columnKeyboard")} / {L("settings.input.binding.columnGamepad")}";
        var bindingsPage = SuspendForBuild(new FastTabPage(bindingsTitle)
        {
            BackColor = BgRoot,
            ForeColor = TextPrimary,
            UseVisualStyleBackColor = false,
        });
        _bindingsPage = bindingsPage;
        RegisterDpiMetric(dpi => bindingsPage.Padding = ScalePadding(12, 10, 12, 10, dpi));
        bindingsPage.Controls.Add(BuildBindingsTabContent(bindingsPage));

        _tabs.TabPages.Add(generalPage);
        _tabs.TabPages.Add(gamepadPage);
        _tabs.TabPages.Add(bindingsPage);
        _tabs.SelectedIndexChanged += (_, _) =>
        {
            if (_buildSuspendedControls is not null)
            {
                return;
            }

            CancelActiveCapture();
            TabPage? selected = _tabs.SelectedTab;
            if (ReferenceEquals(selected, _bindingsPage))
            {
                EnsureBindingsHeaderHeight(ActiveDpi);
            }

            UpdateWrappingLabelWidths(onlyTab: selected, ensureLaidOut: true);
        };

        var tabHost = SuspendForBuild(new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = BgRoot,
        });
        RegisterDpiMetric(dpi => tabHost.Padding = ScalePadding(14, 10, 14, 8, dpi));
        tabHost.Controls.Add(_tabs);

        Panel footerPanel = BuildFooterPanel();

        Controls.Add(tabHost);
        Controls.Add(footerPanel);
        Controls.Add(headerPanel);
    }

    private Control BuildGeneralTabContent(TabPage ownerTab)
    {
        TableLayoutPanel stack = CreateVerticalStack();

        // 0. UI Language card
        Panel languageCard = CreateSectionCard(L("standalone.settings.language.section"), out TableLayoutPanel languageBody);
        TableLayoutPanel languageGrid = CreateTwoColumnFormGrid();
        _languageCombo = CreateComboBox(BuildLanguageChoices(), minLogicalWidth: 300);
        _languageCombo.Anchor = AnchorStyles.Left;
        _languageCombo.SelectedIndexChanged += OnLanguageComboSelectedIndexChanged;
        AddFormRow(languageGrid, L("standalone.settings.language.label"), _languageCombo);
        AddFormHintRow(languageGrid, CreateHintLabel(L("standalone.settings.language.hint"), ownerTab, stack, twoColGrid: languageGrid));
        AddAutoRow(languageBody, languageGrid);
        AddAutoRow(stack, languageCard);

        // 0.5 Window Title (Privacy) card
        Panel windowTitleCard = CreateSectionCard(L("standalone.settings.windowTitle.section"), out TableLayoutPanel windowTitleBody);
        AddAutoRow(windowTitleBody, CreateHintLabel(L("standalone.settings.windowTitle.hint"), ownerTab, stack));

        _titleFollowGameRadio = new RadioButton
        {
            Text = L("standalone.settings.windowTitle.followGame"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = _optionBoldFont,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _titleFollowGameRadio.Margin = ScalePadding(0, 8, 0, 2, dpi));
        _titleFollowGameRadio.CheckedChanged += OnWindowTitleModeRadioChanged;
        AddAutoRow(windowTitleBody, _titleFollowGameRadio);
        AddAutoRow(windowTitleBody, CreateHintLabel(L("standalone.settings.windowTitle.followGameDesc"), ownerTab, stack, leftIndentLogical: 24));

        _titleCustomRadio = new RadioButton
        {
            Text = L("standalone.settings.windowTitle.custom"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = _optionBoldFont,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _titleCustomRadio.Margin = ScalePadding(0, 10, 0, 4, dpi));
        _titleCustomRadio.CheckedChanged += OnWindowTitleModeRadioChanged;
        AddAutoRow(windowTitleBody, _titleCustomRadio);

        _customTitleTextBox = new TextBox
        {
            BackColor = BgInput,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = _bodyFont,
            MaxLength = WindowTitlePreference.MaxCustomTitleLength,
            PlaceholderText = L("standalone.settings.windowTitle.placeholder"),
        };
        RegisterDpiMetric(dpi =>
        {
            _customTitleTextBox.Margin = ScalePadding(24, 2, 0, 4, dpi);
            _customTitleTextBox.Width = ScaleLogicalPx(420, dpi);
        });
        _customTitleTextBox.TextChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingWindowTitlePref = _workingWindowTitlePref with { CustomTitle = _customTitleTextBox.Text };
            }
        };
        AddAutoRow(windowTitleBody, _customTitleTextBox);
        AddAutoRow(windowTitleBody, CreateHintLabel(L("standalone.settings.windowTitle.customDesc"), ownerTab, stack, leftIndentLogical: 24));
        AddAutoRow(stack, windowTitleCard);

        // 1. Keyboard Input Mode card
        Panel modeCard = CreateSectionCard(L("settings.input.mode.label"), out TableLayoutPanel modeBody);
        AddAutoRow(modeBody, CreateHintLabel(L("settings.input.mode.hint"), ownerTab, stack));

        _legacyModeRadio = new RadioButton
        {
            Text = L("settings.input.mode.legacy"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = _optionBoldFont,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _legacyModeRadio.Margin = ScalePadding(0, 8, 0, 2, dpi));
        _legacyModeRadio.CheckedChanged += OnKeyboardModeRadioChanged;
        AddAutoRow(modeBody, _legacyModeRadio);
        AddAutoRow(modeBody, CreateHintLabel(L("settings.input.mode.legacyDesc"), ownerTab, stack, leftIndentLogical: 24));

        _modernModeRadio = new RadioButton
        {
            Text = L("settings.input.mode.modern"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = _optionBoldFont,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _modernModeRadio.Margin = ScalePadding(0, 10, 0, 2, dpi));
        _modernModeRadio.CheckedChanged += OnKeyboardModeRadioChanged;
        AddAutoRow(modeBody, _modernModeRadio);
        AddAutoRow(modeBody, CreateHintLabel(L("settings.input.mode.modernDesc"), ownerTab, stack, leftIndentLogical: 24));
        AddAutoRow(stack, modeCard);

        // 2. On-Screen Keyboard card
        Panel oskCard = CreateSectionCard(L("settings.input.section.osk"), out TableLayoutPanel oskBody);
        _oskWithMouseCheck = new CheckBox
        {
            Text = L("settings.input.osk.useWhenUsingMouse"),
            AutoSize = true,
            ForeColor = TextPrimary,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _oskWithMouseCheck.Margin = ScalePadding(0, 2, 0, 2, dpi));
        _oskWithMouseCheck.CheckedChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingPrefs.UseVirtualKeyboardWhenUsingMouse = _oskWithMouseCheck.Checked;
            }
        };
        AddAutoRow(oskBody, _oskWithMouseCheck);
        AddAutoRow(oskBody, CreateHintLabel(L("settings.input.osk.useWhenUsingMouseHint"), ownerTab, stack, leftIndentLogical: 24));
        AddAutoRow(stack, oskCard);

        // 3. Scrolling card
        Panel scrollCard = CreateSectionCard(L("settings.input.scroll.section"), out TableLayoutPanel scrollBody);
        var scrollRow = SuspendForBuild(new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
        });
        RegisterDpiMetric(dpi => scrollRow.Margin = ScalePadding(0, 2, 0, 4, dpi));
        var scrollLabel = new Label
        {
            Text = L("settings.input.scroll.mouseWheelLines"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Anchor = AnchorStyles.Left,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => scrollLabel.Margin = ScalePadding(0, 2, 12, 2, dpi));
        scrollRow.Controls.Add(scrollLabel);
        _mouseWheelLinesNumeric = CreateNumeric(
            min: InputPreferences.MinMouseWheelScrollLines,
            max: InputPreferences.MaxMouseWheelScrollLines,
            increment: 1m,
            decimals: 0,
            logicalWidth: 92);
        _mouseWheelLinesNumeric.Anchor = AnchorStyles.Left;
        _mouseWheelLinesNumeric.ValueChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingPrefs.MouseWheelScrollLines = Math.Clamp(
                    (int)_mouseWheelLinesNumeric.Value,
                    InputPreferences.MinMouseWheelScrollLines,
                    InputPreferences.MaxMouseWheelScrollLines);
            }
        };
        scrollRow.Controls.Add(_mouseWheelLinesNumeric);
        AddAutoRow(scrollBody, scrollRow);
        AddAutoRow(scrollBody, CreateHintLabel(L("settings.input.scroll.mouseWheelLinesHint"), ownerTab, stack));
        AddAutoRow(stack, scrollCard);

        // 4. Undo History card
        Panel undoCard = CreateSectionCard(L("settings.input.section.undoHistory"), out TableLayoutPanel undoBody);
        var undoRow = SuspendForBuild(new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
        });
        RegisterDpiMetric(dpi => undoRow.Margin = ScalePadding(0, 2, 0, 4, dpi));
        var undoLabel = new Label
        {
            Text = L("settings.input.undo.maxSteps"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Anchor = AnchorStyles.Left,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => undoLabel.Margin = ScalePadding(0, 2, 12, 2, dpi));
        undoRow.Controls.Add(undoLabel);
        _undoMaxStepsNumeric = CreateNumeric(min: 0m, max: 100m, increment: 1m, decimals: 0, logicalWidth: 92);
        _undoMaxStepsNumeric.Anchor = AnchorStyles.Left;
        _undoMaxStepsNumeric.ValueChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingUndoMaxSteps = (int)_undoMaxStepsNumeric.Value;
            }
        };
        undoRow.Controls.Add(_undoMaxStepsNumeric);
        AddAutoRow(undoBody, undoRow);
        AddAutoRow(undoBody, CreateHintLabel(L("settings.input.undo.maxStepsHint"), ownerTab, stack));
        AddAutoRow(stack, undoCard);

        // 5. Import / Export JSON card
        Panel ioCard = CreateSectionCard(L("settings.input.section.importExport"), out TableLayoutPanel ioBody, isLast: true);
        var ioRow = SuspendForBuild(new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
        });
        RegisterDpiMetric(dpi => ioRow.Margin = ScalePadding(0, 2, 0, 2, dpi));
        Button importBtn = CreateFlatButton(L("settings.input.importJson"), BgButton, BorderSubtle, minLogicalWidth: 128);
        importBtn.Click += OnImportJsonClick;
        Button exportBtn = CreateFlatButton(L("settings.input.exportJson"), BgButton, BorderSubtle, minLogicalWidth: 128);
        RegisterDpiMetric(dpi => exportBtn.Margin = ScalePadding(10, 0, 0, 0, dpi));
        exportBtn.Click += OnExportJsonClick;
        ioRow.Controls.Add(importBtn);
        ioRow.Controls.Add(exportBtn);
        AddAutoRow(ioBody, ioRow);
        AddAutoRow(stack, ioCard);

        return stack;
    }

    private Control BuildGamepadTabContent(TabPage ownerTab)
    {
        TableLayoutPanel stack = CreateVerticalStack();

        // 1. Connection & Enable card
        Panel connCard = CreateSectionCard(L("settings.input.section.gamepad"), out TableLayoutPanel connBody);
        _gamepadStatusLabel = new Label
        {
            AutoSize = true,
            ForeColor = TextMuted,
            BackColor = BgInput,
            BorderStyle = BorderStyle.FixedSingle,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi =>
        {
            _gamepadStatusLabel.Padding = ScalePadding(10, 5, 10, 5, dpi);
            _gamepadStatusLabel.Margin = ScalePadding(0, 0, 0, 10, dpi);
        });
        AddAutoRow(connBody, _gamepadStatusLabel);

        _gamepadEnabledCheck = new CheckBox
        {
            Text = L("settings.input.gamepad.enabled"),
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = _optionBoldFont,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _gamepadEnabledCheck.Margin = ScalePadding(0, 0, 0, 2, dpi));
        _gamepadEnabledCheck.CheckedChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingPrefs.GamepadEnabled = _gamepadEnabledCheck.Checked;
            }
        };
        AddAutoRow(connBody, _gamepadEnabledCheck);
        AddAutoRow(connBody, CreateHintLabel(L("settings.input.gamepad.enabledHint"), ownerTab, stack, leftIndentLogical: 24));
        AddAutoRow(stack, connCard);

        // 2. Layout & Quick Presets card
        Panel presetCard = CreateSectionCard(L("settings.input.gamepad.presets"), out TableLayoutPanel presetBody);
        TableLayoutPanel layoutGrid = CreateTwoColumnFormGrid();

        _gamepadLayoutCombo = CreateComboBox(
        [
            new ComboChoice<GamepadLayoutPreset>(GamepadLayoutPreset.Xbox, L("settings.input.gamepad.layoutXbox")),
            new ComboChoice<GamepadLayoutPreset>(GamepadLayoutPreset.Nintendo, L("settings.input.gamepad.layoutNintendo")),
        ]);
        _gamepadLayoutCombo.Anchor = AnchorStyles.Left;
        _gamepadLayoutCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_syncingControls && _gamepadLayoutCombo.SelectedItem is ComboChoice<GamepadLayoutPreset> choice)
            {
                _workingPrefs.ApplyGamepadLayoutPreset(choice.Value, clearFaceButtonOverrides: true);
                RefreshBindingsGridAndValidation();
                SetFooterStatus(LF("settings.input.gamepad.presetApplied", choice.Label), TextTeal);
            }
        };

        var layoutRowFlow = SuspendForBuild(new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        });
        layoutRowFlow.Controls.Add(_gamepadLayoutCombo);
        Button swapBtn = CreateFlatButton(L("settings.input.gamepad.swapConfirmCancel"), BgButton, BorderSubtle, minLogicalWidth: 160);
        swapBtn.Anchor = AnchorStyles.Left;
        RegisterDpiMetric(dpi => swapBtn.Margin = ScalePadding(10, 0, 0, 0, dpi));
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

        AddAutoRow(presetBody, layoutGrid);

        Button saveChordBtn = CreateFlatButton(L("settings.input.gamepad.presetSaveStateChords"), BgButton, BorderTeal, minLogicalWidth: 240);
        RegisterDpiMetric(dpi => saveChordBtn.Margin = ScalePadding(0, 10, 0, 4, dpi));
        saveChordBtn.Click += (_, _) =>
        {
            _workingPrefs.ApplyGamepadSaveStateChordPreset(enabled: true);
            RefreshBindingsGridAndValidation();
            SetFooterStatus(LF("settings.input.gamepad.presetApplied", L("settings.input.gamepad.presetSaveStateChords")), TextTeal);
        };
        AddAutoRow(presetBody, saveChordBtn);
        AddAutoRow(presetBody, CreateHintLabel(L("settings.input.gamepad.presetSaveStateChordsHint"), ownerTab, stack));
        AddAutoRow(stack, presetCard);

        // 3. Pointer, Deadzone & B-Button card
        Panel tuningCard = CreateSectionCard(L("settings.input.gamepad.pointerMode"), out TableLayoutPanel tuningBody, isLast: true);
        TableLayoutPanel tuningGrid = CreateTwoColumnFormGrid();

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

        var deadzoneFlow = SuspendForBuild(new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        });
        _deadzoneTrackBar = new TrackBar
        {
            Minimum = 5,
            Maximum = 60,
            TickFrequency = 5,
            SmallChange = 1,
            LargeChange = 5,
            AutoSize = false,
            Anchor = AnchorStyles.Left,
            BackColor = BgCard,
        };
        RegisterDpiMetric(dpi =>
        {
            _deadzoneTrackBar.Size = new Size(ScaleLogicalPx(230, dpi), ScaleLogicalPx(30, dpi));
            _deadzoneTrackBar.Margin = ScalePadding(0, 0, 10, 0, dpi);
        });
        _deadzoneNumeric = CreateNumeric(min: 0.05m, max: 0.60m, increment: 0.01m, decimals: 2, logicalWidth: 88);
        _deadzoneNumeric.Anchor = AnchorStyles.Left;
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

        _deadzoneHintLabel = CreateHintLabel(string.Empty, ownerTab, stack, twoColGrid: tuningGrid);
        AddFormHintRow(tuningGrid, _deadzoneHintLabel);

        _cursorSpeedNumeric = CreateNumeric(
            min: (decimal)InputPreferences.MinVirtualCursorSpeed,
            max: (decimal)InputPreferences.MaxVirtualCursorSpeed,
            increment: 25m,
            decimals: 0,
            logicalWidth: 104);
        _cursorSpeedNumeric.ValueChanged += (_, _) =>
        {
            if (!_syncingControls)
            {
                _workingPrefs.VirtualCursorSpeed = (float)_cursorSpeedNumeric.Value;
            }
        };
        AddFormRow(tuningGrid, L("settings.input.gamepad.virtualCursorSpeed"), _cursorSpeedNumeric);
        AddFormHintRow(tuningGrid, CreateHintLabel(L("settings.input.gamepad.virtualCursorSpeedHint"), ownerTab, stack, twoColGrid: tuningGrid));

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
        AddFormHintRow(tuningGrid, CreateHintLabel(L("settings.input.gamepad.bButtonHint"), ownerTab, stack, twoColGrid: tuningGrid));

        AddAutoRow(tuningBody, tuningGrid);
        AddAutoRow(stack, tuningCard);

        return stack;
    }

    private Control BuildBindingsTabContent(TabPage ownerTab)
    {
        var root = SuspendForBuild(new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = BgRoot,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        });
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. Live validation banner
        _validationBannerPanel = SuspendForBuild(new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgWarning,
            Visible = false,
        });
        RegisterDpiMetric(dpi =>
        {
            _validationBannerPanel.Padding = ScalePadding(12, 8, 12, 8, dpi);
            _validationBannerPanel.Margin = ScalePadding(0, 0, 0, 8, dpi);
        });
        _validationBannerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_validationBannerBorder, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, _validationBannerPanel.Width - 1, _validationBannerPanel.Height - 1);
        };
        _validationBannerLabel = CreateHintLabel(string.Empty, ownerTab, scrollStack: _validationBannerPanel, isBanner: true);
        _validationBannerLabel.ForeColor = TextWarning;
        _validationBannerLabel.Dock = DockStyle.Top;
        _validationBannerPanel.Controls.Add(_validationBannerLabel);
        root.Controls.Add(_validationBannerPanel, 0, 0);

        // 2. Active capture banner
        _captureBannerPanel = SuspendForBuild(new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgCapture,
            Visible = false,
        });
        RegisterDpiMetric(dpi =>
        {
            _captureBannerPanel.Padding = ScalePadding(12, 7, 12, 7, dpi);
            _captureBannerPanel.Margin = ScalePadding(0, 0, 0, 8, dpi);
        });
        _captureBannerPanel.Paint += (_, e) =>
        {
            float penWidth = MathF.Max(1.5f, ComputeScaleFactor(ActiveDpi));
            using var pen = new Pen(BorderTeal, penWidth);
            e.Graphics.DrawRectangle(pen, 0, 0, _captureBannerPanel.Width - 1, _captureBannerPanel.Height - 1);
        };
        var captureFlow = SuspendForBuild(new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        });
        captureFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        captureFlow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        captureFlow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _captureBannerLabel = new Label
        {
            AutoSize = true,
            ForeColor = TextPrimary,
            Font = _optionBoldFont,
            Anchor = AnchorStyles.Left,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _captureBannerLabel.Margin = ScalePadding(0, 4, 12, 4, dpi));
        Button cancelCaptureBtn = CreateFlatButton(L("settings.input.binding.cancelCapture"), BgButtonDanger, BorderError, minLogicalWidth: 120);
        cancelCaptureBtn.Anchor = AnchorStyles.Right;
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
            Font = _bodyBoldFont,
            SelectionBackColor = BgCard,
            SelectionForeColor = TextPrimary,
        };
        _bindingsGrid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = BgInput,
            ForeColor = TextPrimary,
            Font = _bodyFont,
            SelectionBackColor = Color.FromArgb(19, 78, 74),
            SelectionForeColor = Color.White,
            WrapMode = DataGridViewTriState.False,
        };

        var colAction = new DataGridViewTextBoxColumn
        {
            Name = "colAction",
            HeaderText = L("settings.input.binding.columnAction"),
            FillWeight = 34f,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        };
        var colKeyboard = new DataGridViewTextBoxColumn
        {
            Name = "colKeyboard",
            HeaderText = L("settings.input.binding.columnKeyboard"),
            FillWeight = 28f,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        };
        var colGamepad = new DataGridViewTextBoxColumn
        {
            Name = "colGamepad",
            HeaderText = L("settings.input.binding.columnGamepad"),
            FillWeight = 24f,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        };
        var colState = new DataGridViewTextBoxColumn
        {
            Name = "colState",
            HeaderText = string.Empty,
            FillWeight = 14f,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        };
        _bindingsGrid.Columns.AddRange(colAction, colKeyboard, colGamepad, colState);

        RegisterDpiMetric(dpi =>
        {
            _bindingsGrid.ColumnHeadersDefaultCellStyle.Padding = ScalePadding(8, 7, 8, 7, dpi);
            _bindingsGrid.DefaultCellStyle.Padding = ScalePadding(8, 4, 8, 4, dpi);
            colAction.MinimumWidth = ScaleLogicalPx(190, dpi);
            colKeyboard.MinimumWidth = ScaleLogicalPx(160, dpi);
            colGamepad.MinimumWidth = ScaleLogicalPx(140, dpi);
            colState.MinimumWidth = ScaleLogicalPx(96, dpi);
            ApplyBindingsGridRowHeights(dpi);
        });

        _bindingsGrid.SelectionChanged += (_, _) => UpdateSelectedActionToolbar();
        _bindingsGrid.CellDoubleClick += OnBindingsGridCellDoubleClick;
        root.Controls.Add(_bindingsGrid, 0, 2);

        // 4. Selected action toolbar
        var actionBar = SuspendForBuild(new Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgCard,
        });
        RegisterDpiMetric(dpi =>
        {
            actionBar.Padding = ScalePadding(12, 10, 12, 10, dpi);
            actionBar.Margin = ScalePadding(0, 10, 0, 0, dpi);
        });
        actionBar.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, actionBar.Width - 1, actionBar.Height - 1);
        };
        var barStack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 0,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };
        barStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _selectedActionLabel = new Label
        {
            AutoSize = true,
            ForeColor = TextTeal,
            Font = _bodyBoldFont,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _selectedActionLabel.Margin = ScalePadding(0, 0, 0, 8, dpi));
        AddAutoRow(barStack, _selectedActionLabel);

        string kbRowText = L("settings.input.section.keyboardBindings") + ":";
        string gpRowText = L("settings.input.section.gamepadBindings") + ":";

        var kbFlow = CreateToolbarFlow();
        var kbRowLabel = new Label
        {
            Text = kbRowText,
            AutoSize = true,
            ForeColor = TextMuted,
            Anchor = AnchorStyles.Left,
            UseMnemonic = false,
        };
        kbFlow.Controls.Add(kbRowLabel);
        _kbAddBtn = CreateFlatButton(L("settings.input.binding.add"), BgButtonPrimary, BorderTeal, minLogicalWidth: 104);
        _kbAddBtn.Anchor = AnchorStyles.Left;
        _kbAddBtn.Click += (_, _) => BeginCapture(CaptureKind.Keyboard);
        _kbRemoveBtn = CreateFlatButton(L("settings.input.binding.remove"), BgButton, BorderSubtle, minLogicalWidth: 82);
        _kbRemoveBtn.Anchor = AnchorStyles.Left;
        _kbRemoveBtn.Click += (_, _) => RemoveLastKeyboardBinding();
        _kbClearBtn = CreateFlatButton(L("settings.input.binding.clear"), BgButton, BorderSubtle, minLogicalWidth: 72);
        _kbClearBtn.Anchor = AnchorStyles.Left;
        _kbClearBtn.Click += (_, _) => ClearKeyboardBinding();
        _kbResetBtn = CreateFlatButton(L("settings.input.resetAction"), BgButton, BorderSubtle, minLogicalWidth: 72);
        _kbResetBtn.Anchor = AnchorStyles.Left;
        _kbResetBtn.Click += (_, _) => ResetKeyboardBinding();
        RegisterDpiMetric(dpi =>
        {
            Padding gap = ScalePadding(8, 0, 0, 0, dpi);
            _kbAddBtn.Margin = Padding.Empty;
            _kbRemoveBtn.Margin = gap;
            _kbClearBtn.Margin = gap;
            _kbResetBtn.Margin = gap;
        });
        kbFlow.Controls.AddRange([_kbAddBtn, _kbRemoveBtn, _kbClearBtn, _kbResetBtn]);
        AddAutoRow(barStack, kbFlow);

        var gpFlow = CreateToolbarFlow();
        RegisterDpiMetric(dpi => gpFlow.Margin = ScalePadding(0, 8, 0, 0, dpi));
        var gpRowLabel = new Label
        {
            Text = gpRowText,
            AutoSize = true,
            ForeColor = TextMuted,
            Anchor = AnchorStyles.Left,
            UseMnemonic = false,
        };
        gpFlow.Controls.Add(gpRowLabel);
        _gpAddBtn = CreateFlatButton(L("settings.input.binding.add"), BgButtonPrimary, BorderTeal, minLogicalWidth: 104);
        _gpAddBtn.Anchor = AnchorStyles.Left;
        _gpAddBtn.Click += (_, _) => BeginCapture(CaptureKind.Gamepad);
        _gpRemoveBtn = CreateFlatButton(L("settings.input.binding.remove"), BgButton, BorderSubtle, minLogicalWidth: 82);
        _gpRemoveBtn.Anchor = AnchorStyles.Left;
        _gpRemoveBtn.Click += (_, _) => RemoveLastGamepadBinding();
        _gpClearBtn = CreateFlatButton(L("settings.input.binding.clear"), BgButton, BorderSubtle, minLogicalWidth: 72);
        _gpClearBtn.Anchor = AnchorStyles.Left;
        _gpClearBtn.Click += (_, _) => ClearGamepadBinding();
        _gpResetBtn = CreateFlatButton(L("settings.input.resetAction"), BgButton, BorderSubtle, minLogicalWidth: 72);
        _gpResetBtn.Anchor = AnchorStyles.Left;
        _gpResetBtn.Click += (_, _) => ResetGamepadBinding();
        RegisterDpiMetric(dpi =>
        {
            int labelW = Math.Max(
                ScaleLogicalPx(136, dpi),
                Math.Max(
                    MeasureSingleLine(kbRowText, _bodyFont, dpi).Width,
                    MeasureSingleLine(gpRowText, _bodyFont, dpi).Width) + ScaleLogicalPx(4, dpi));
            Padding labelMargin = ScalePadding(0, 0, 10, 0, dpi);
            kbRowLabel.MinimumSize = new Size(labelW, 0);
            kbRowLabel.Margin = labelMargin;
            gpRowLabel.MinimumSize = new Size(labelW, 0);
            gpRowLabel.Margin = labelMargin;

            Padding gap = ScalePadding(8, 0, 0, 0, dpi);
            _gpAddBtn.Margin = Padding.Empty;
            _gpRemoveBtn.Margin = gap;
            _gpClearBtn.Margin = gap;
            _gpResetBtn.Margin = gap;
        });
        gpFlow.Controls.AddRange([_gpAddBtn, _gpRemoveBtn, _gpClearBtn, _gpResetBtn]);
        AddAutoRow(barStack, gpFlow);

        actionBar.Controls.Add(barStack);
        root.Controls.Add(actionBar, 0, 3);

        return root;
    }

    private Panel BuildFooterPanel()
    {
        var footer = SuspendForBuild(new Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgFooter,
        });
        RegisterDpiMetric(dpi =>
        {
            footer.MinimumSize = new Size(0, ScaleLogicalPx(58, dpi));
            footer.Padding = ScalePadding(16, 12, 16, 12, dpi);
        });
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };

        var grid = SuspendForBuild(new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        });
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        Button resetAllBtn = CreateFlatButton(L("settings.input.resetDefaults"), BgButton, BorderSubtle, minLogicalWidth: 148);
        resetAllBtn.Anchor = AnchorStyles.Left;
        resetAllBtn.Click += OnResetDefaultsClick;

        _footerStatusLabel = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = TextTeal,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi => _footerStatusLabel.Padding = ScalePadding(14, 0, 14, 0, dpi));

        var rightFlow = SuspendForBuild(new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty,
        });
        _saveBtn = CreateFlatButton(L("settings.input.save"), BgButtonPrimary, BorderTeal, minLogicalWidth: 94);
        _saveBtn.Margin = Padding.Empty;
        _saveBtn.Click += OnSaveClick;
        _applyBtn = CreateFlatButton(L("settings.input.apply"), BgButton, BorderSubtle, minLogicalWidth: 94);
        _applyBtn.Click += OnApplyClick;
        Button cancelBtn = CreateFlatButton(L("settings.input.cancel"), BgButton, BorderSubtle, minLogicalWidth: 94);
        cancelBtn.Click += (_, _) =>
        {
            CancelActiveCapture();
            DialogResult = DialogResult.Cancel;
            Close();
        };
        RegisterDpiMetric(dpi =>
        {
            Padding gap = ScalePadding(10, 0, 0, 0, dpi);
            _applyBtn.Margin = gap;
            cancelBtn.Margin = gap;
        });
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
            SelectLanguageComboValue(_languageCombo, _workingUiLanguage);
            _titleFollowGameRadio.Checked = _workingWindowTitlePref.Mode != WindowTitleMode.Custom;
            _titleCustomRadio.Checked = _workingWindowTitlePref.Mode == WindowTitleMode.Custom;
            _customTitleTextBox.Text = _workingWindowTitlePref.CustomTitle;
            UpdateCustomTitleTextBoxState();
            _legacyModeRadio.Checked = _workingPrefs.KeyboardMode == KeyboardInputMode.Legacy;
            _modernModeRadio.Checked = _workingPrefs.KeyboardMode == KeyboardInputMode.Modern;
            _oskWithMouseCheck.Checked = _workingPrefs.UseVirtualKeyboardWhenUsingMouse;
            _mouseWheelLinesNumeric.Value = Math.Clamp(
                _workingPrefs.MouseWheelScrollLines,
                InputPreferences.MinMouseWheelScrollLines,
                InputPreferences.MaxMouseWheelScrollLines);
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

    private void OnWindowTitleModeRadioChanged(object? sender, EventArgs e)
    {
        if (_syncingControls)
        {
            return;
        }

        WindowTitleMode nextMode = _titleCustomRadio.Checked ? WindowTitleMode.Custom : WindowTitleMode.FollowGame;
        _workingWindowTitlePref = _workingWindowTitlePref with { Mode = nextMode };
        UpdateCustomTitleTextBoxState(focusIfCustom: ReferenceEquals(sender, _titleCustomRadio) && _titleCustomRadio.Checked);
    }

    private void UpdateCustomTitleTextBoxState(bool focusIfCustom = false)
    {
        bool customEnabled = _workingWindowTitlePref.Mode == WindowTitleMode.Custom;
        _customTitleTextBox.Enabled = customEnabled;
        _customTitleTextBox.BackColor = customEnabled ? BgInput : BgRoot;
        _customTitleTextBox.ForeColor = customEnabled ? TextPrimary : TextMuted;
        if (focusIfCustom && customEnabled && _customTitleTextBox.CanFocus)
        {
            _customTitleTextBox.Focus();
            _customTitleTextBox.SelectAll();
        }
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
        if (!IsDisposed && !Disposing)
        {
            RefreshGamepadConnectionStatus();
        }
    }

    private void RefreshBindingsGridAndValidation(
        GameAction? preferredSelection = null,
        int? preferredFirstDisplayedRow = null,
        bool suppressBannerWrapUpdate = false)
    {
        GameAction? previouslySelected = preferredSelection ?? GetSelectedAction();
        int firstDisplayed = preferredFirstDisplayedRow ?? _bindingsGrid.FirstDisplayedScrollingRowIndex;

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

            int activeDpi = ActiveDpi;
            int scopeRowHeight = ComputeScopeRowHeight(activeDpi);
            int actionRowHeight = ComputeActionRowHeight(activeDpi);
            _bindingsGrid.RowTemplate.Height = actionRowHeight;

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
                headerRow.DefaultCellStyle.Font = _scopeHeaderFont;
                headerRow.Height = scopeRowHeight;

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
                    row.Height = actionRowHeight;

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

        UpdateValidationBanner(issues, suppressWrapUpdate: suppressBannerWrapUpdate);
        UpdateSelectedActionToolbar();
        _applyBtn.Enabled = !_hasValidationErrors;
        _saveBtn.Enabled = !_hasValidationErrors;
    }

    private void UpdateValidationBanner(IReadOnlyList<BindingValidationIssue> issues, bool suppressWrapUpdate = false)
    {
        if (issues.Count == 0)
        {
            if (_validationBannerPanel.Visible)
            {
                _validationBannerPanel.Visible = false;
                if (_bindingsPage is not null)
                {
                    _lastWrappedKeyByTab.Remove(_bindingsPage);
                }
            }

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
        if (_bindingsPage is not null)
        {
            _lastWrappedKeyByTab.Remove(_bindingsPage);
        }

        if (!suppressWrapUpdate && IsHandleCreated && _tabs is { IsDisposed: false } && ReferenceEquals(_tabs.SelectedTab, _bindingsPage))
        {
            UpdateWrappingLabelWidths(onlyTab: _bindingsPage);
        }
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
        _workingWindowTitlePref = WindowTitlePreference.Default;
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

    private List<ComboChoice<string>> BuildLanguageChoices()
    {
        IReadOnlyList<LocaleInfo> available = StandaloneInputLocalization.GetAvailableLocales();
        var choices = new List<ComboChoice<string>>(available.Count + 2);

        string systemCode = StandaloneInputLocalization.ResolveSystemCultureCode();
        LocaleInfo? systemInfo = StandaloneInputLocalization.GetLocaleInfo(systemCode);
        string autoLabel = systemInfo is not null && !string.IsNullOrWhiteSpace(systemInfo.NativeName)
            ? LF("standalone.settings.language.autoResolved", systemInfo.NativeName)
            : L("standalone.settings.language.auto");
        choices.Add(new ComboChoice<string>(StandaloneInputLocalization.AutoLanguageCode, autoLabel));

        bool foundWorking = _workingUiLanguage.Equals(StandaloneInputLocalization.AutoLanguageCode, StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < available.Count; i++)
        {
            LocaleInfo info = available[i];
            string displayName = !string.IsNullOrWhiteSpace(info.NativeName)
                ? info.NativeName
                : (!string.IsNullOrWhiteSpace(info.EnglishName) ? info.EnglishName : info.Code);
            string label = displayName.Equals(info.Code, StringComparison.OrdinalIgnoreCase)
                ? info.Code
                : $"{displayName} ({info.Code})";
            choices.Add(new ComboChoice<string>(info.Code, label));

            if (info.Code.Equals(_workingUiLanguage, StringComparison.OrdinalIgnoreCase))
            {
                foundWorking = true;
            }
        }

        if (!foundWorking && !string.IsNullOrWhiteSpace(_workingUiLanguage))
        {
            choices.Add(new ComboChoice<string>(_workingUiLanguage, _workingUiLanguage));
        }

        return choices;
    }

    private static void SelectLanguageComboValue(ComboBox combo, string languageCode)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboChoice<string> choice &&
                choice.Value.Equals(languageCode, StringComparison.OrdinalIgnoreCase))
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

    private void OnLanguageComboSelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_syncingControls || _languageCombo.SelectedItem is not ComboChoice<string> choice)
        {
            return;
        }

        string normalized = StandaloneInputLocalization.NormalizeLanguageCode(choice.Value);
        if (string.Equals(_workingUiLanguage, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _workingUiLanguage = normalized;
        bool hadFocus = _languageCombo.Focused || _languageCombo.ContainsFocus;
        StandaloneInputLocalization.SetLanguage(_workingUiLanguage);
        ScheduleLocalizedUiRebuild(restoreLanguageComboFocus: hadFocus);
    }

    private void ScheduleLocalizedUiRebuild(bool restoreLanguageComboFocus)
    {
        _restoreLanguageComboFocus |= restoreLanguageComboFocus;
        if (_pendingLanguageRebuild || IsDisposed)
        {
            return;
        }

        _pendingLanguageRebuild = true;
        if (IsHandleCreated)
        {
            try
            {
                BeginInvoke(ExecuteScheduledLocalizedUiRebuild);
            }
            catch (ObjectDisposedException)
            {
                _pendingLanguageRebuild = false;
            }
            catch (InvalidOperationException)
            {
                _pendingLanguageRebuild = false;
            }
        }
        else
        {
            ExecuteScheduledLocalizedUiRebuild();
        }
    }

    private void ExecuteScheduledLocalizedUiRebuild()
    {
        if (!_pendingLanguageRebuild)
        {
            return;
        }

        bool restoreFocus = _restoreLanguageComboFocus;
        _pendingLanguageRebuild = false;
        _restoreLanguageComboFocus = false;
        if (IsDisposed)
        {
            return;
        }

        RebuildLocalizedUi(restoreLanguageComboFocus: restoreFocus);
    }

    private void RebuildLocalizedUi(
        bool restoreLanguageComboFocus = false,
        string? overrideStatusText = null,
        Color? overrideStatusColor = null)
    {
        if (IsDisposed)
        {
            return;
        }

        _pendingLanguageRebuild = false;
        _restoreLanguageComboFocus = false;

        int activeTabIndex = _tabs is { IsDisposed: false } ? Math.Max(0, _tabs.SelectedIndex) : 0;
        GameAction? selectedAction = _bindingsGrid is { IsDisposed: false } ? GetSelectedAction() : null;
        int firstDisplayedRow = _bindingsGrid is { IsDisposed: false } ? _bindingsGrid.FirstDisplayedScrollingRowIndex : -1;
        Point? activeTabScroll = _tabs is { IsDisposed: false, SelectedTab: { AutoScroll: true } prevTab }
            ? new Point(-prevTab.AutoScrollPosition.X, -prevTab.AutoScrollPosition.Y)
            : null;

        CancelActiveCapture();
        int activeDpi = DeviceDpi > 0 ? DeviceDpi : ActiveDpi;
        string targetFontFamily = ResolveUiFontFamily(StandaloneInputLocalization.EffectiveCultureCode);
        Font[]? oldFonts = null;

        using (BeginMeasureScope())
        {
            bool suppressedRedraw = IsHandleCreated && Visible;
            if (suppressedRedraw)
            {
                SetRedrawEnabled(false);
            }

            var buildSuspended = new List<Control>(128);
            _buildSuspendedControls = buildSuspended;
            SuspendLayout();
            buildSuspended.Add(this);
            try
            {
                var oldControls = new Control[Controls.Count];
                Controls.CopyTo(oldControls, 0);
                Controls.Clear();
                for (int i = 0; i < oldControls.Length; i++)
                {
                    oldControls[i].Dispose();
                }

                oldFonts = ApplyUiFontFamily(targetFontFamily);
                if (oldFonts is not null)
                {
                    Font = _bodyFont;
                    DisposeFontArray(oldFonts);
                    oldFonts = null;
                }

                _dpiMetricUpdaters.Clear();
                _wrappingLabels.Clear();
                _lastWrappedKeyByTab.Clear();
                _laidOutTabs.Clear();
                _lastBindingsHeaderDpi = 0;
                _bindingsHeaderResizePending = true;

                Text = L("settings.input.dialogTitle");
                BuildLayout();
                ApplyDpiMetrics(activeDpi, force: true);
                if (_tabs.TabPages.Count > 0)
                {
                    _tabs.SelectedIndex = Math.Clamp(activeTabIndex, 0, _tabs.TabPages.Count - 1);
                }

                LoadControlsFromWorkingState();
                RefreshBindingsGridAndValidation(
                    preferredSelection: selectedAction,
                    preferredFirstDisplayedRow: firstDisplayedRow,
                    suppressBannerWrapUpdate: true);
                RefreshGamepadConnectionStatus();
                UpdateWrappingLabelWidths(onlyTab: _tabs.SelectedTab);
            }
            finally
            {
                DisposeFontArray(oldFonts);
                _buildSuspendedControls = null;
                TabPage? activeTab = _tabs is { IsDisposed: false } ? _tabs.SelectedTab : null;
                ResumeLayoutRecursive(buildSuspended, performLayout: true, deferOtherTabsThan: activeTab);
                if (activeTab is not null)
                {
                    _laidOutTabs.Add(activeTab);
                }

                EnsureBindingsHeaderHeight(activeDpi);
                UpdateWrappingLabelWidths(onlyTab: _tabs.SelectedTab);

                if (suppressedRedraw)
                {
                    SetRedrawEnabled(true, invalidateAll: true);
                }
            }
        }

        if (activeTabScroll is { } scrollPos && _tabs.SelectedTab is { IsDisposed: false, AutoScroll: true } restoredTab)
        {
            restoredTab.AutoScrollPosition = scrollPos;
        }

        if (overrideStatusText is not null)
        {
            SetFooterStatus(overrideStatusText, overrideStatusColor ?? TextTeal);
        }

        if (restoreLanguageComboFocus && _tabs.SelectedIndex == 0 && _languageCombo is { IsDisposed: false, CanFocus: true })
        {
            _languageCombo.Focus();
        }
    }

    private void RevertUnappliedLanguageIfNeeded()
    {
        if (_revertedOnClose)
        {
            return;
        }

        _revertedOnClose = true;
        string current = StandaloneInputLocalization.NormalizeLanguageCode(StandaloneInputLocalization.SelectedLanguage);
        if (!string.Equals(current, _appliedUiLanguage, StringComparison.OrdinalIgnoreCase))
        {
            StandaloneInputLocalization.SetLanguage(_appliedUiLanguage);
        }
    }

    private void OnApplyClick(object? sender, EventArgs e)
    {
        _ = TryCommitWorkingState(closingAfterCommit: false);
    }

    private void OnSaveClick(object? sender, EventArgs e)
    {
        if (TryCommitWorkingState(closingAfterCommit: true))
        {
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    private bool TryCommitWorkingState(bool closingAfterCommit)
    {
        CancelActiveCapture();
        _workingPrefs.MouseWheelScrollLines = Math.Clamp(
            (int)_mouseWheelLinesNumeric.Value,
            InputPreferences.MinMouseWheelScrollLines,
            InputPreferences.MaxMouseWheelScrollLines);
        if (_hasValidationErrors)
        {
            SetFooterStatus(L("settings.input.validation.hasConflicts"), TextError);
            return false;
        }

        string previousAppliedLanguage = _appliedUiLanguage;
        string previousLiveLanguage = StandaloneInputLocalization.NormalizeLanguageCode(StandaloneInputLocalization.SelectedLanguage);
        string targetLanguage = StandaloneInputLocalization.NormalizeLanguageCode(_workingUiLanguage);
        bool liveChanged = !string.Equals(previousLiveLanguage, targetLanguage, StringComparison.OrdinalIgnoreCase);
        bool needsDialogRebuild = liveChanged || _pendingLanguageRebuild;
        if (liveChanged)
        {
            StandaloneInputLocalization.SetLanguage(targetLanguage);
        }

        UndoPreference updatedUndo = _baseUndoPref with { MaxSteps = Math.Max(0, _workingUndoMaxSteps) };
        WindowTitlePreference updatedWindowTitle = new WindowTitlePreference(
            _titleCustomRadio.Checked ? WindowTitleMode.Custom : WindowTitleMode.FollowGame,
            _customTitleTextBox.Text).Normalize();
        _workingWindowTitlePref = updatedWindowTitle;
        (bool succeeded, string? error) = _onApply(_workingPrefs.Clone().Normalize(), updatedUndo, updatedWindowTitle);
        if (!succeeded)
        {
            if (!string.Equals(
                StandaloneInputLocalization.NormalizeLanguageCode(StandaloneInputLocalization.SelectedLanguage),
                previousAppliedLanguage,
                StringComparison.OrdinalIgnoreCase))
            {
                StandaloneInputLocalization.SetLanguage(previousAppliedLanguage);
                _workingUiLanguage = previousAppliedLanguage;
                RebuildLocalizedUi();
            }

            string msg = LF("settings.input.msg.saveFailed", error ?? string.Empty);
            SetFooterStatus(msg, TextError);
            MessageBox.Show(this, msg, L("settings.input.dialogTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        _appliedUiLanguage = StandaloneInputLocalization.NormalizeLanguageCode(StandaloneInputLocalization.SelectedLanguage);
        _workingUiLanguage = _appliedUiLanguage;
        if (needsDialogRebuild && !closingAfterCommit)
        {
            RebuildLocalizedUi(overrideStatusText: L("settings.input.msg.saved"), overrideStatusColor: TextTeal);
        }
        else
        {
            if (!closingAfterCommit && !string.Equals(_customTitleTextBox.Text, _workingWindowTitlePref.CustomTitle, StringComparison.Ordinal))
            {
                _syncingControls = true;
                try
                {
                    _customTitleTextBox.Text = _workingWindowTitlePref.CustomTitle;
                }
                finally
                {
                    _syncingControls = false;
                }
            }

            SetFooterStatus(L("settings.input.msg.saved"), TextTeal);
        }

        return true;
    }

    private void SetFooterStatus(string text, Color color)
    {
        _footerStatusLabel.ForeColor = color;
        _footerStatusLabel.Text = text;
    }

    private void UpdateWrappingLabelWidths(TabPage? onlyTab = null, bool ensureLaidOut = false)
    {
        if (_updatingWrappingWidths || IsDisposed || _wrappingLabels.Count == 0)
        {
            return;
        }

        _updatingWrappingWidths = true;
        try
        {
            int dpi = ActiveDpi;
            if (onlyTab is not null)
            {
                UpdateWrappingLabelWidthsForTab(onlyTab, dpi, ensureLaidOut);
                return;
            }

            if (_tabs is { IsDisposed: false })
            {
                for (int i = 0; i < _tabs.TabPages.Count; i++)
                {
                    UpdateWrappingLabelWidthsForTab(_tabs.TabPages[i], dpi, ensureLaidOut);
                }
            }
        }
        finally
        {
            _updatingWrappingWidths = false;
        }
    }

    private void UpdateWrappingLabelWidthsForTab(TabPage tab, int dpi, bool ensureLaidOut)
    {
        if (tab.IsDisposed)
        {
            return;
        }

        int minLabelWidth = ScaleLogicalPx(180, dpi);
        int fallbackTabInset = ScaleLogicalPx(42, dpi);
        int tabClientW = tab.ClientSize.Width > 0
            ? tab.ClientSize.Width
            : Math.Max(minLabelWidth, ClientSize.Width - fallbackTabInset);
        bool vScrollVisible = tab.AutoScroll && tab.VerticalScroll.Visible;
        bool bannerVisible = ReferenceEquals(tab, _bindingsPage) &&
            _validationBannerPanel is { IsDisposed: false, Visible: true };
        var cacheKey = new TabWrapCacheKey(dpi, tabClientW, vScrollVisible, bannerVisible);
        bool needsFirstLayout = ensureLaidOut && !_laidOutTabs.Contains(tab);

        if (!needsFirstLayout &&
            _lastWrappedKeyByTab.TryGetValue(tab, out TabWrapCacheKey previousKey) &&
            previousKey == cacheKey)
        {
            return;
        }

        int safetyGap = ScaleLogicalPx(6, dpi);
        int scrollReservePx = Math.Max(SystemInformation.VerticalScrollBarWidth, ScaleLogicalPx(18, dpi));
        int defaultCardPadH = ScaleLogicalPx(32, dpi);
        Dictionary<TableLayoutPanel, int>? gridCol0Cache = null;
        bool anyChanged = false;

        using MeasureGraphicsScope _ = BeginMeasureScope();
        List<Control> suspended = SuspendLayoutRecursive(tab);
        try
        {
            for (int i = 0; i < _wrappingLabels.Count; i++)
            {
                WrappingLabelEntry entry = _wrappingLabels[i];
                if (!ReferenceEquals(entry.OwnerTab, tab))
                {
                    continue;
                }

                Label lbl = entry.Label;
                if (lbl.IsDisposed)
                {
                    continue;
                }

                if (entry.IsBanner && !bannerVisible)
                {
                    continue;
                }

                int available = tabClientW - tab.Padding.Horizontal;
                if (tab.AutoScroll && !vScrollVisible)
                {
                    available -= scrollReservePx;
                }

                if (entry.ScrollStack is { IsDisposed: false } scrollStack)
                {
                    available -= scrollStack.Padding.Horizontal;
                }

                if (!entry.IsBanner)
                {
                    int cardPadH = defaultCardPadH;
                    if (entry.TwoColGrid is { IsDisposed: false } grid)
                    {
                        if (grid.Parent?.Parent is Panel gridCard)
                        {
                            cardPadH = gridCard.Padding.Horizontal;
                        }

                        available -= cardPadH;
                        gridCol0Cache ??= [];
                        if (!gridCol0Cache.TryGetValue(grid, out int col0Width))
                        {
                            col0Width = EstimateTwoColumnLabelWidth(grid, dpi);
                            gridCol0Cache[grid] = col0Width;
                        }

                        available -= col0Width;
                    }
                    else
                    {
                        if (lbl.Parent?.Parent is Panel card)
                        {
                            cardPadH = card.Padding.Horizontal;
                        }

                        available -= cardPadH;
                    }
                }

                int target = Math.Max(minLabelWidth, available - lbl.Margin.Horizontal - safetyGap);
                if (lbl.MaximumSize.Width != target)
                {
                    lbl.MaximumSize = new Size(target, 0);
                    anyChanged = true;
                }
            }
        }
        finally
        {
            bool shouldLayout = IsHandleCreated && (anyChanged || needsFirstLayout);
            ResumeLayoutRecursive(suspended, performLayout: shouldLayout);
            if (shouldLayout)
            {
                _laidOutTabs.Add(tab);
            }
        }

        if (tab.ClientSize.Width > 0)
        {
            _lastWrappedKeyByTab[tab] = cacheKey;
        }
    }

    private int EstimateTwoColumnLabelWidth(TableLayoutPanel grid, int dpi)
    {
        int[] widths = grid.GetColumnWidths();
        if (widths.Length > 0 && widths[0] > 0)
        {
            return widths[0];
        }

        int maxCol0 = 0;
        for (int i = 0; i < grid.Controls.Count; i++)
        {
            Control child = grid.Controls[i];
            if (grid.GetColumn(child) != 0)
            {
                continue;
            }

            int measured = child is Label label
                ? MeasureSingleLine(label.Text, label.Font, dpi).Width
                : child.PreferredSize.Width;
            int total = measured + child.Margin.Horizontal;
            if (total > maxCol0)
            {
                maxCol0 = total;
            }
        }

        return maxCol0 > 0 ? maxCol0 : ScaleLogicalPx(220, dpi);
    }

    private TableLayoutPanel CreateVerticalStack()
    {
        var stack = SuspendForBuild(new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 0,
            BackColor = BgRoot,
            Margin = Padding.Empty,
        });
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        RegisterDpiMetric(dpi => stack.Padding = ScalePadding(0, 0, 8, 8, dpi));
        return stack;
    }

    private Panel CreateSectionCard(string title, out TableLayoutPanel body, bool isLast = false)
    {
        var card = SuspendForBuild(new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgCard,
        });
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderSubtle, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };

        body = SuspendForBuild(new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        });
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var titleLabel = new Label
        {
            Text = title,
            AutoSize = true,
            ForeColor = TextTeal,
            Font = _cardTitleFont,
            UseMnemonic = false,
        };
        body.Controls.Add(titleLabel, 0, 0);

        RegisterDpiMetric(dpi =>
        {
            card.Padding = ScalePadding(16, 12, 16, 12, dpi);
            card.Margin = ScalePadding(0, 0, 0, isLast ? 0 : 12, dpi);
            titleLabel.Margin = ScalePadding(0, 0, 0, 8, dpi);
        });

        card.Controls.Add(body);
        return card;
    }

    private static void AddAutoRow(TableLayoutPanel table, Control control)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(control, 0, row);
    }

    private TableLayoutPanel CreateTwoColumnFormGrid()
    {
        var grid = SuspendForBuild(new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 0,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        });
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        return grid;
    }

    private void AddFormRow(TableLayoutPanel grid, string labelText, Control input)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var lbl = new Label
        {
            Text = labelText,
            AutoSize = true,
            ForeColor = TextPrimary,
            Anchor = AnchorStyles.Left,
            UseMnemonic = false,
        };
        RegisterDpiMetric(dpi =>
        {
            lbl.Margin = ScalePadding(0, 6, 16, 6, dpi);
            input.Margin = ScalePadding(0, 3, 0, 3, dpi);
        });
        grid.Controls.Add(lbl, 0, row);
        grid.Controls.Add(input, 1, row);
    }

    private void AddFormHintRow(TableLayoutPanel grid, Label hintLabel)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        RegisterDpiMetric(dpi => hintLabel.Margin = ScalePadding(0, 0, 0, 8, dpi));
        grid.Controls.Add(hintLabel, 1, row);
    }

    private Label CreateHintLabel(
        string text,
        TabPage ownerTab,
        Control? scrollStack = null,
        TableLayoutPanel? twoColGrid = null,
        int leftIndentLogical = 0,
        bool isBanner = false)
    {
        var lbl = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = TextMuted,
            Font = _hintFont,
            UseMnemonic = false,
        };
        if (twoColGrid is null && !isBanner)
        {
            RegisterDpiMetric(dpi => lbl.Margin = ScalePadding(leftIndentLogical, 0, 0, 2, dpi));
        }

        _wrappingLabels.Add(new WrappingLabelEntry(lbl, ownerTab, twoColGrid, scrollStack, isBanner));
        return lbl;
    }

    private ComboBox CreateComboBox<T>(IEnumerable<ComboChoice<T>> items, int minLogicalWidth = 300)
    {
        var combo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Font = _bodyFont,
        };
        foreach (ComboChoice<T> item in items)
        {
            combo.Items.Add(item);
        }

        RegisterDpiMetric(dpi =>
        {
            int widestItem = 0;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                string? text = combo.Items[i]?.ToString();
                if (!string.IsNullOrEmpty(text))
                {
                    int w = MeasureSingleLine(text, _bodyFont, dpi).Width;
                    if (w > widestItem)
                    {
                        widestItem = w;
                    }
                }
            }

            int padAndArrow = ScaleLogicalPx(42, dpi);
            int contentWidth = widestItem > 0 ? widestItem + padAndArrow : 0;
            int minW = ScaleLogicalPx(minLogicalWidth, dpi);
            int maxW = ScaleLogicalPx(480, dpi);
            int targetW = Math.Clamp(Math.Max(minW, contentWidth), minW, maxW);
            int targetDropDownW = Math.Max(targetW, contentWidth);
            if (combo.Width != targetW)
            {
                combo.Width = targetW;
            }

            if (combo.DropDownWidth != targetDropDownW)
            {
                combo.DropDownWidth = targetDropDownW;
            }
        });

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

    private NumericUpDown CreateNumeric(decimal min, decimal max, decimal increment, int decimals, int logicalWidth)
    {
        var numeric = new NumericUpDown
        {
            Minimum = min,
            Maximum = max,
            Increment = increment,
            DecimalPlaces = decimals,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = _bodyFont,
        };
        RegisterDpiMetric(dpi => numeric.Width = ScaleLogicalPx(logicalWidth, dpi));
        return numeric;
    }

    private Button CreateFlatButton(string text, Color backColor, Color borderColor, int minLogicalWidth)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = false,
            FlatStyle = FlatStyle.Flat,
            BackColor = backColor,
            ForeColor = TextPrimary,
            Font = _bodyFont,
            Cursor = Cursors.Hand,
            UseMnemonic = false,
        };
        btn.FlatAppearance.BorderColor = borderColor;
        btn.FlatAppearance.BorderSize = 1;
        RegisterDpiMetric(dpi =>
        {
            Padding pad = ScalePadding(12, 3, 12, 3, dpi);
            Size textSize = MeasureSingleLine(btn.Text, _bodyFont, dpi);
            int minW = ScaleLogicalPx(minLogicalWidth, dpi);
            int targetW = Math.Max(minW, textSize.Width + pad.Horizontal + ScaleLogicalPx(10, dpi));
            int targetH = Math.Max(ScaleLogicalPx(32, dpi), textSize.Height + ScaleLogicalPx(12, dpi));
            var nextMin = new Size(minW, targetH);
            var nextSize = new Size(targetW, targetH);
            if (btn.Padding != pad) btn.Padding = pad;
            if (btn.MinimumSize != nextMin) btn.MinimumSize = nextMin;
            if (btn.Size != nextSize) btn.Size = nextSize;
        });
        return btn;
    }

    private FlowLayoutPanel CreateToolbarFlow() =>
        SuspendForBuild(new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        });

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
        RevertUnappliedLanguageIfNeeded();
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
            RevertUnappliedLanguageIfNeeded();
            _windowIcon?.Dispose();
        }

        base.Dispose(disposing);

        if (disposing && !_resourcesDisposed)
        {
            _resourcesDisposed = true;
            _measureScopeDepth = 0;
            _measureGraphics?.Dispose();
            _measureGraphics = null;
            _measureCache.Clear();
            _bodyFont.Dispose();
            _bodyBoldFont.Dispose();
            _headerFont.Dispose();
            _tabFont.Dispose();
            _cardTitleFont.Dispose();
            _optionBoldFont.Dispose();
            _hintFont.Dispose();
            _scopeHeaderFont.Dispose();
        }
    }
}
