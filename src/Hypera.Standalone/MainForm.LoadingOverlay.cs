using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private void PromptOpenInitialGame()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "Open Hypera Game Package (.hep / .heb / .zip)",
            Filter = "Hypera Packages (*.hep;*.heb;*.zip)|*.hep;*.heb;*.zip|All Files (*.*)|*.*",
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
        _loadingTitleLabel.Text = $"Loading {displayName}";
        _loadingStageLabel.Text = "Opening game package...";
        _loadingProgressBar.Value = 0;
        _loadingProgressBar.IsAnimating = true;
        _loadingStopwatch.Restart();
        RefreshLoadingDetailText();

        Text = $"{displayName} - Loading...";
        _loadingOverlayPanel.Visible = true;
        _loadingOverlayPanel.BringToFront();
        UpdateLoadingOverlayLayout();
        _loadingAnimTimer.Start();
    }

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
        bool stageChanged = !string.Equals(_loadingStageLabel.Text, report.Stage, StringComparison.Ordinal);
        _currentLoadPercent = Math.Max(_currentLoadPercent, Math.Clamp(report.Percent, 0, 100));
        _currentLoadDetail = report.Detail;
        if (stageChanged)
        {
            _loadingStageLabel.Text = report.Stage;
        }

        _loadingProgressBar.Value = _currentLoadPercent;
        _statusLabel.Text = $"Loading {_currentLoadPercent}%";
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
        string elapsed = string.Create(CultureInfo.InvariantCulture, $"{_loadingStopwatch.Elapsed.TotalSeconds:0.0}s");
        _loadingDetailLabel.Text = string.IsNullOrWhiteSpace(_currentLoadDetail)
            ? $"{_currentLoadPercent}%  •  {elapsed}"
            : $"{_currentLoadPercent}%  •  {_currentLoadDetail}  •  {elapsed}";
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
        _statusLabel.Text = "Loading 0%";
        ShowLoadingOverlay(target);

        var progress = new Progress<GameLoadProgress>(report =>
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                UpdateLoadingProgress(report);
            }
        });

        try
        {
            StandaloneGameSession session = await Task.Run(
                () => StandaloneGameSession.Load(
                    target,
                    isDebugMode: isDebugMode,
                    enableHardwareAudio: true,
                    progress: progress,
                    cancellationToken: ct),
                ct);

            if (ct.IsCancellationRequested || loadGeneration != _loadGeneration || IsDisposed)
            {
                session.Dispose();
                return;
            }

            _loadingProgressBar.Value = 100;
            _session = session;
            _debugConsoleForm?.AttachSession(session);
            ApplySessionWindowSettings(session);

            HideLoadingOverlay();
            _isLoading = false;
            AttachSaveStateSession(session);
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
                SetInputBarInteractiveEnabled(false);
                _statusLabel.Text = "Canceled";
            }
        }
        catch (EmueraCompileException compileEx)
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                HideLoadingOverlay();
                _isLoading = false;
                SetInputBarInteractiveEnabled(false);
                string report = StandaloneGameSession.FormatCompileDiagnostics(compileEx);
                _statusLabel.Text = "Compilation failed";
                using var dlg = new DiagnosticsDialog("Hypera Compiler Diagnostics", report);
                dlg.ShowDialog(this);
            }
        }
        catch (Exception ex)
        {
            if (loadGeneration == _loadGeneration && !IsDisposed)
            {
                HideLoadingOverlay();
                _isLoading = false;
                SetInputBarInteractiveEnabled(false);
                _statusLabel.Text = "Load failed";
                using var dlg = new DiagnosticsDialog("Failed to Load Game", ex.ToString());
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
