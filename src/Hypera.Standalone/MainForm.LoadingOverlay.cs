using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Runtime;
using Hypera.VirtualFs;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private string? _currentLoadTargetDisplayName;
    private string? _currentLoadRawStage;

    private void PromptOpenInitialGame()
    {
        using var ofd = new OpenFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.dialog.openPackage.title"),
            Filter = StandaloneInputLocalization.Get("standalone.dialog.openPackage.filter"),
            CheckFileExists = true,
        };

        if (ofd.ShowDialog(this) == DialogResult.OK)
        {
            StandaloneLaunchTarget target = StandaloneLaunchResolver.ResolveExplicitPath(
                ofd.FileName,
                explicitSaveDir: null,
                useOverlay: _initialOptions.UseOverlay);
            _ = LoadTargetAsync(target, _initialOptions.IsDebugMode);
        }
    }

    private void ShowLoadingOverlay(StandaloneLaunchTarget target)
    {
        string displayName = Path.GetFileName(target.Path);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = target.Path;
        }

        _currentLoadPercent = 0;
        _currentLoadDetail = displayName;
        _currentLoadTargetDisplayName = displayName;
        _currentLoadRawStage = "Opening game package...";
        _loadingProgressBar.Value = 0;
        _loadingProgressBar.IsAnimating = true;
        _loadingStopwatch.Restart();
        ApplyLoadingOverlayLocalization();

        _loadingOverlayPanel.Visible = true;
        _loadingOverlayPanel.BringToFront();
        UpdateLoadingOverlayLayout();
        _loadingAnimTimer.Start();
    }

    private void ApplyLoadingOverlayLocalization()
    {
        if (!string.IsNullOrEmpty(_currentLoadTargetDisplayName))
        {
            _loadingTitleLabel.Text = StandaloneInputLocalization.Format("standalone.loading.titleTarget", _currentLoadTargetDisplayName);
            if (_isLoading || _loadingOverlayPanel.Visible)
            {
                RefreshWindowTitle();
            }
        }
        else
        {
            _loadingTitleLabel.Text = StandaloneInputLocalization.Get("standalone.loading.titleDefault");
        }

        _loadingStageLabel.Text = string.IsNullOrEmpty(_currentLoadRawStage)
            ? StandaloneInputLocalization.Get("standalone.loading.stage.preparing")
            : LocalizeLoadingStage(_currentLoadRawStage);
        RefreshLoadingDetailText();
        if (_loadingOverlayPanel.Visible)
        {
            UpdateLoadingOverlayLayout();
        }
    }

    private static string LocalizeLoadingStage(string rawStage) => rawStage switch
    {
        "Preparing runtime..." => StandaloneInputLocalization.Get("standalone.loading.stage.preparing"),
        "Opening game package..." => StandaloneInputLocalization.Get("standalone.loading.stage.openingPackage"),
        "Loading embedded bytecode..." => StandaloneInputLocalization.Get("standalone.loading.stage.embeddedBytecode"),
        "Loading precompiled bytecode..." => StandaloneInputLocalization.Get("standalone.loading.stage.precompiledBytecode"),
        "Attaching shared game package..." => StandaloneInputLocalization.Get("standalone.loading.stage.attachingPackage"),
        "Loading configuration..." => StandaloneInputLocalization.Get("standalone.loading.stage.loadingConfig"),
        "Loading CSV & resource metadata..." => StandaloneInputLocalization.Get("standalone.loading.stage.loadingCsv"),
        "Loaded CSV & resource metadata" => StandaloneInputLocalization.Get("standalone.loading.stage.loadedCsv"),
        "Using preloaded bytecode..." => StandaloneInputLocalization.Get("standalone.loading.stage.usingPreloaded"),
        "Reading package bytecode..." => StandaloneInputLocalization.Get("standalone.loading.stage.readingBytecode"),
        "Compiling ERB scripts..." => StandaloneInputLocalization.Get("standalone.loading.stage.compilingErb"),
        "Allocating runtime variables..." => StandaloneInputLocalization.Get("standalone.loading.stage.allocatingVars"),
        "Initializing engine, fonts & sprites..." => StandaloneInputLocalization.Get("standalone.loading.stage.initializingEngine"),
        "Applying game data tables..." => StandaloneInputLocalization.Get("standalone.loading.stage.applyingTables"),
        "Preparing dynamic expression evaluator..." => StandaloneInputLocalization.Get("standalone.loading.stage.preparingEval"),
        "Configuring save storage..." => StandaloneInputLocalization.Get("standalone.loading.stage.configuringStorage"),
        "Starting title sequence..." => StandaloneInputLocalization.Get("standalone.loading.stage.startingTitle"),
        "Ready" => StandaloneInputLocalization.Get("standalone.loading.stage.ready"),
        _ => rawStage,
    };

    private void UpdateLoadingOverlayLayout()
    {
        float dpiScale = MathF.Max(1f, DeviceDpi / 96f);
        int padX = (int)MathF.Round(40f * dpiScale);
        int padY = (int)MathF.Round(30f * dpiScale);
        int gapTitle = (int)MathF.Round(12f * dpiScale);
        int gapStage = (int)MathF.Round(16f * dpiScale);
        int gapBar = (int)MathF.Round(12f * dpiScale);
        int barHeight = Math.Max(14, (int)MathF.Round(18f * dpiScale));

        const TextFormatFlags measureFlags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        Size maxProbe = new(int.MaxValue, int.MaxValue);
        Size titleSize = TextRenderer.MeasureText(_loadingTitleLabel.Text, _loadingTitleLabel.Font, maxProbe, measureFlags);
        Size stageSize = TextRenderer.MeasureText(_loadingStageLabel.Text, _loadingStageLabel.Font, maxProbe, measureFlags);
        Size detailSize = TextRenderer.MeasureText(_loadingDetailLabel.Text, _loadingDetailLabel.Font, maxProbe, measureFlags);

        int hostW = _loadingOverlayPanel.ClientSize.Width > 0 ? _loadingOverlayPanel.ClientSize.Width : ClientSize.Width;
        int hostH = _loadingOverlayPanel.ClientSize.Height > 0 ? _loadingOverlayPanel.ClientSize.Height : ClientSize.Height;
        if (hostW <= 0 || hostH <= 0)
        {
            return;
        }

        int outerMargin = (int)MathF.Round(48f * dpiScale);
        int maxCardW = Math.Max(360, hostW - (outerMargin * 2));
        int minCardW = (int)MathF.Round(680f * dpiScale);
        int ratioCardW = (int)MathF.Round(hostW * 0.56f);
        int contentCardW = Math.Max(titleSize.Width, Math.Max(stageSize.Width, detailSize.Width))
                           + (padX * 2)
                           + (int)MathF.Round(40f * dpiScale);

        int cardW = Math.Min(maxCardW, Math.Max(Math.Max(minCardW, ratioCardW), contentCardW));
        int innerW = Math.Max(200, cardW - (padX * 2));

        int titleH = titleSize.Height + (int)MathF.Round(6f * dpiScale);
        int stageH = stageSize.Height + (int)MathF.Round(4f * dpiScale);
        int detailH = detailSize.Height + (int)MathF.Round(4f * dpiScale);

        int y = padY;
        _loadingTitleLabel.Bounds = new Rectangle(padX, y, innerW, titleH);
        y += titleH + gapTitle;
        _loadingStageLabel.Bounds = new Rectangle(padX, y, innerW, stageH);
        y += stageH + gapStage;
        _loadingProgressBar.Bounds = new Rectangle(padX, y, innerW, barHeight);
        y += barHeight + gapBar;
        _loadingDetailLabel.Bounds = new Rectangle(padX, y, innerW, detailH);
        y += detailH + padY;

        int cardH = y;
        int cardX = Math.Max(0, (hostW - cardW) / 2);
        int cardY = Math.Max(0, (hostH - cardH) / 2);
        _loadingCardPanel.Bounds = new Rectangle(cardX, cardY, cardW, cardH);
        _loadingCardPanel.Invalidate();
    }

    private void HideLoadingOverlay()
    {
        _loadingAnimTimer.Stop();
        _loadingStopwatch.Stop();
        _loadingProgressBar.IsAnimating = false;
        _loadingOverlayPanel.Visible = false;
    }

    private void UpdateLoadingProgress(GameLoadProgress report)
    {
        _currentLoadRawStage = report.Stage;
        string localizedStage = LocalizeLoadingStage(report.Stage);
        bool stageChanged = !string.Equals(_loadingStageLabel.Text, localizedStage, StringComparison.Ordinal);
        _currentLoadPercent = Math.Max(_currentLoadPercent, Math.Clamp(report.Percent, 0, 100));
        _currentLoadDetail = report.Detail;
        if (stageChanged)
        {
            _loadingStageLabel.Text = localizedStage;
        }

        _loadingProgressBar.Value = _currentLoadPercent;
        _statusLabel.Text = StandaloneInputLocalization.Format(
            "standalone.status.loadingPercent",
            _currentLoadPercent.ToString(CultureInfo.InvariantCulture));
        RefreshLoadingDetailText();

        if (stageChanged ||
            TextRenderer.MeasureText(
                _loadingDetailLabel.Text,
                _loadingDetailLabel.Font,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width > _loadingDetailLabel.Width)
        {
            UpdateLoadingOverlayLayout();
        }
    }

    private void OnLoadingAnimTick(object? sender, EventArgs e)
    {
        if (!_loadingOverlayPanel.Visible)
        {
            return;
        }

        _loadingProgressBar.AdvanceShimmer();
        RefreshLoadingDetailText();
    }

    private void RefreshLoadingDetailText()
    {
        string pct = _currentLoadPercent.ToString(CultureInfo.InvariantCulture);
        string elapsed = _loadingStopwatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        _loadingDetailLabel.Text = string.IsNullOrWhiteSpace(_currentLoadDetail)
            ? StandaloneInputLocalization.Format("standalone.loading.detail", pct, elapsed)
            : StandaloneInputLocalization.Format("standalone.loading.detailWithInfo", pct, _currentLoadDetail, elapsed);
    }

    private async Task LoadTargetAsync(StandaloneLaunchTarget target, bool isDebugMode)
    {
        int loadGeneration = ++_loadGeneration;

        CancellationTokenSource? previousCts = _loadCts;
        _loadCts = null;
        if (previousCts is not null)
        {
            try { previousCts.Cancel(); } catch { }
            previousCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CancellationToken ct = cts.Token;

        _isLoading = true;
        _skiaView.StopLoop();
        _skiaView.Engine = null;

        StandaloneGameSession? previous = _session;
        _session = null;
        DetachSaveStateSession();
        previous?.Dispose();

        SetInputBarInteractiveEnabled(false);
        _nonSessionStatusKey = null;
        _statusLabel.Text = StandaloneInputLocalization.Format("standalone.status.loadingPercent", "0");
        ShowLoadingOverlay(target);

        var progress = new Progress<GameLoadProgress>(report =>
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                UpdateLoadingProgress(report);
            }
        });

        string targetConfigPath = WindowStatePreferenceStore.ResolveFilePath(
            target.SaveDirectory,
            AppContext.BaseDirectory);
        string approvalStorePath = PackageSoftLimitApprovalStore.ResolveFilePath(
            targetConfigPath,
            AppContext.BaseDirectory);
        var cacheLock = new Lock();
        var bgPromptLock = new Lock();
        var onceApprovedByKind = new Dictionary<ResourceLimitKind, long>();
        bool userCanceledSoftLimit = false;

        bool ApproveSoftLimit(ResourceLimitPromptContext context)
        {
            if (_initialOptions.AllowLargePackage)
            {
                return true;
            }

            if (ct.IsCancellationRequested || loadGeneration != _loadGeneration || IsDisposed || _isClosing)
            {
                return false;
            }

            if (IsAlreadyApproved(context))
            {
                return true;
            }

            SoftLimitPromptDecision decision;
            if (!InvokeRequired)
            {
                decision = ShowSoftLimitDialogOnUiThread(context);
            }
            else
            {
                lock (bgPromptLock)
                {
                    if (ct.IsCancellationRequested || loadGeneration != _loadGeneration || IsDisposed || _isClosing)
                    {
                        return false;
                    }

                    if (IsAlreadyApproved(context))
                    {
                        return true;
                    }

                    if (!IsHandleCreated)
                    {
                        return false;
                    }

                    try
                    {
                        decision = Invoke(() => ShowSoftLimitDialogOnUiThread(context));
                    }
                    catch (ObjectDisposedException)
                    {
                        return false;
                    }
                    catch (InvalidOperationException)
                    {
                        return false;
                    }
                }
            }

            if (decision == SoftLimitPromptDecision.AllowOnce)
            {
                RecordOnceApproval(context);
                return true;
            }

            if (decision == SoftLimitPromptDecision.RememberForPackage)
            {
                RecordOnceApproval(context);
                _ = PackageSoftLimitApprovalStore.TryRememberApproval(approvalStorePath, context, target.Path);
                return true;
            }

            Volatile.Write(ref userCanceledSoftLimit, true);
            return false;
        }

        bool IsAlreadyApproved(ResourceLimitPromptContext context)
        {
            lock (cacheLock)
            {
                if (onceApprovedByKind.TryGetValue(context.Kind, out long approved) &&
                    approved >= context.ActualBytesOrCount)
                {
                    return true;
                }
            }

            return PackageSoftLimitApprovalStore.IsApproved(approvalStorePath, context, target.Path);
        }

        void RecordOnceApproval(ResourceLimitPromptContext context)
        {
            lock (cacheLock)
            {
                long existing = onceApprovedByKind.TryGetValue(context.Kind, out long current) ? current : 0L;
                onceApprovedByKind[context.Kind] = Math.Max(existing, context.ActualBytesOrCount);
            }
        }

        SoftLimitPromptDecision ShowSoftLimitDialogOnUiThread(ResourceLimitPromptContext context)
        {
            if (ct.IsCancellationRequested || loadGeneration != _loadGeneration || IsDisposed || _isClosing)
            {
                return SoftLimitPromptDecision.Cancel;
            }

            bool wasTimerEnabled = !_loadingAnimTimerDisposed && _loadingAnimTimer.Enabled;
            if (wasTimerEnabled)
            {
                _loadingAnimTimer.Stop();
            }

            try
            {
                using var dlg = new SoftLimitConfirmationDialog(context, fallbackTargetPath: target.Path);
                return dlg.ShowPrompt(this);
            }
            finally
            {
                if (wasTimerEnabled && !_loadingAnimTimerDisposed && !IsDisposed && _loadingOverlayPanel.Visible)
                {
                    _loadingAnimTimer.Start();
                }
            }
        }

        var hepReadOptions = new HepReadOptions
        {
            SoftLimitApprovalCallback = ApproveSoftLimit,
        };
        var bytecodeReadOptions = new BytecodeReadOptions
        {
            SoftLimitApprovalCallback = ApproveSoftLimit,
            MaxDecodeParallelism = _initialOptions.DecodeParallelism,
        };

        try
        {
            StandaloneGameSession session = await Task.Run(
                () => StandaloneGameSession.Load(
                    target,
                    isDebugMode: isDebugMode,
                    enableHardwareAudio: true,
                    progress: progress,
                    cancellationToken: ct,
                    hepReadOptions: hepReadOptions,
                    bytecodeReadOptions: bytecodeReadOptions,
                    pluginOverrides: _initialOptions.PluginOverrides),
                ct);

            if (ct.IsCancellationRequested || loadGeneration != _loadGeneration || IsDisposed)
            {
                session.Dispose();
                return;
            }

            _loadingProgressBar.Value = 100;
            ResetReplaySessionState();
            _session = session;
            _debugConsoleForm?.AttachSession(session);
            _variableEditorForm?.AttachSession(session);
            ApplySessionWindowSettings(session);
            _displayFilterPref = WindowStatePreferenceStore.LoadConfig(_windowPrefPath).DisplayFilter ?? DisplayFilterPreference.Default;
            ApplyCurrentDisplayFilterPreference(persist: false);

            HideLoadingOverlay();
            _isLoading = false;
            AttachSaveStateSession(session);
            ApplyReplayLocalization();
            SetInputBarInteractiveEnabled(true);

            _skiaView.Engine = session.Engine;
            _skiaView.StartLoop();
            SetInputTextBoxFromController(session.Engine.TextBoxText ?? string.Empty);
            OnEngineContentUpdated();
            UpdateInputBarControlsState();
            SyncFocusForCurrentMode();
        }
        catch (OperationCanceledException)
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                HideLoadingOverlay();
                _isLoading = false;
                RefreshWindowTitle();
                SetInputBarInteractiveEnabled(false);
                SetNonSessionStatus("standalone.status.canceled");
            }
        }
        catch (EmueraCompileException compileEx)
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                HideLoadingOverlay();
                _isLoading = false;
                RefreshWindowTitle();
                SetInputBarInteractiveEnabled(false);
                string report = StandaloneGameSession.FormatCompileDiagnostics(compileEx, localize: true);
                SetNonSessionStatus("standalone.status.compileFailed");
                using var dlg = new DiagnosticsDialog(
                    StandaloneInputLocalization.Get("standalone.dialog.compileDiagnostics.title"),
                    report);
                dlg.ShowDialog(this);
            }
        }
        catch (ResourceLimitExceededException limitEx)
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                HideLoadingOverlay();
                _isLoading = false;
                RefreshWindowTitle();
                SetInputBarInteractiveEnabled(false);
                if (Volatile.Read(ref userCanceledSoftLimit))
                {
                    SetNonSessionStatus("standalone.status.canceled");
                }
                else
                {
                    SetNonSessionStatus("standalone.status.softLimitDenied");
                    string summary = StandaloneGameSession.FormatSoftLimitSummary(
                        limitEx.Context,
                        fallbackTargetPath: target.Path,
                        localize: true,
                        includeDeniedHint: true);
                    using var dlg = new DiagnosticsDialog(
                        StandaloneInputLocalization.Get("standalone.dialog.softLimit.deniedTitle"),
                        summary);
                    dlg.ShowDialog(this);
                }
            }
        }
        catch (InvalidDataException dataEx) when (StandaloneGameSession.IsLegacyBytecodeVersionException(dataEx, out _))
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                HideLoadingOverlay();
                _isLoading = false;
                RefreshWindowTitle();
                SetInputBarInteractiveEnabled(false);
                SetNonSessionStatus("standalone.status.loadFailed");
                string message = StandaloneGameSession.FormatLegacyBytecodeError(dataEx, target.Path, localize: true);
                using var dlg = new DiagnosticsDialog(
                    StandaloneInputLocalization.Get("standalone.dialog.legacyBytecode.title"),
                    message);
                dlg.ShowDialog(this);
            }
        }
        catch (Exception ex)
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                HideLoadingOverlay();
                _isLoading = false;
                RefreshWindowTitle();
                SetInputBarInteractiveEnabled(false);
                SetNonSessionStatus("standalone.status.loadFailed");
                using var dlg = new DiagnosticsDialog(
                    StandaloneInputLocalization.Get("standalone.dialog.loadFailed.title"),
                    ex.ToString());
                dlg.ShowDialog(this);
            }
        }
    }

    private void RestartCurrentTarget()
    {
        if (_session is null)
        {
            return;
        }

        _ = LoadTargetAsync(_session.Target, _initialOptions.IsDebugMode);
    }

    /// <summary>
    /// Flicker-free dark-mode progress bar with immediate zero-lag updates and a subtle activity shimmer.
    /// </summary>
    private sealed class SmoothProgressBar : Control
    {
        private int _value;
        private bool _isAnimating;
        private float _shimmerPhase;

        public SmoothProgressBar()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int Value
        {
            get => _value;
            set
            {
                int clamped = Math.Clamp(value, 0, 100);
                if (_value != clamped)
                {
                    _value = clamped;
                    Invalidate();
                }
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool IsAnimating
        {
            get => _isAnimating;
            set
            {
                if (_isAnimating != value)
                {
                    _isAnimating = value;
                    _shimmerPhase = 0f;
                    Invalidate();
                }
            }
        }

        public void AdvanceShimmer()
        {
            if (!_isAnimating)
            {
                return;
            }

            _shimmerPhase += 0.032f;
            if (_shimmerPhase > 1.35f)
            {
                _shimmerPhase = -0.35f;
            }

            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 2 || h <= 2)
            {
                return;
            }

            using (var trackBrush = new SolidBrush(Color.FromArgb(26, 30, 40)))
            {
                g.FillRectangle(trackBrush, 0, 0, w, h);
            }

            int innerW = w - 2;
            int innerH = h - 2;
            int fillW = (int)Math.Round(innerW * (_value / 100.0));
            if (fillW > 0)
            {
                var fillRect = new Rectangle(1, 1, fillW, innerH);
                using var fillBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new Rectangle(1, 1, Math.Max(1, innerW), Math.Max(1, innerH)),
                    Color.FromArgb(46, 114, 232),
                    Color.FromArgb(92, 168, 255),
                    0f);
                g.FillRectangle(fillBrush, fillRect);
            }

            if (_isAnimating && _value < 100)
            {
                int bandW = Math.Max(48, innerW / 4);
                int bandX = 1 + (int)Math.Round(_shimmerPhase * innerW) - (bandW / 2);
                Rectangle clip = new(1, 1, innerW, innerH);
                g.SetClip(clip);
                using var shimmerBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new Rectangle(bandX, 1, bandW, innerH),
                    Color.FromArgb(0, 148, 206, 255),
                    Color.FromArgb(72, 196, 230, 255),
                    0f);
                shimmerBrush.SetSigmaBellShape(0.5f, 1f);
                g.FillRectangle(shimmerBrush, bandX, 1, bandW, innerH);
                g.ResetClip();
            }

            using var borderPen = new Pen(Color.FromArgb(52, 62, 80), 1f);
            g.DrawRectangle(borderPen, 0, 0, w - 1, h - 1);
        }
    }
}
