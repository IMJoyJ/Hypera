using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;
using Hypera.Runtime.Replay;

namespace Hypera.Standalone;

public sealed partial class MainForm
{
    private ToolStripMenuItem _replayRecordMenuItem = null!;
    private ToolStripMenuItem _replayPlayMenuItem = null!;
    private ToolStripMenuItem _replayExportReproMenuItem = null!;

    private FlowLayoutPanel _replayBarPanel = null!;
    private Label _replayStatusLabel = null!;
    private Button _replayStopSaveBtn = null!;
    private Button _replayDiscardBtn = null!;
    private Button _replayPlayPauseBtn = null!;
    private Button _replayStepBtn = null!;
    private ComboBox _replaySpeedCombo = null!;
    private TrackBar _replaySeekBar = null!;
    private Button _replayTakeoverBtn = null!;
    private System.Windows.Forms.Timer _replayPlaybackTimer = null!;

    private ReplayRecorder? _replayRecorder;
    private ReplayPlayer? _replayPlayer;
    private HyperaGameHost? _replayCleanHost;
    private ReplayFaultSummary? _lastFaultSummary;
    private bool _lastFaultWasAutoRolledBack;
    private bool _replayPlayingActive;
    private bool _syncingReplaySeekBar;
    private bool _replayTimerDisposed;

    private ToolStripItem[] BuildReplayDebugMenuItems()
    {
        _replayRecordMenuItem = new ToolStripMenuItem(string.Empty, null, OnToggleReplayRecordClick)
        {
            ShortcutKeys = Keys.Control | Keys.Shift | Keys.R,
        };
        _replayPlayMenuItem = new ToolStripMenuItem(string.Empty, null, OnPlayReplayClick);
        _replayExportReproMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ExportMinimalReproInteractive());

        return
        [
            new ToolStripSeparator(),
            _replayRecordMenuItem,
            _replayPlayMenuItem,
            _replayExportReproMenuItem,
        ];
    }

    private void InitializeReplayBar()
    {
        _replayBarPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(8, 5, 8, 5),
            BackColor = Color.FromArgb(24, 28, 36),
            Visible = false,
        };

        _replayStatusLabel = new Label
        {
            AutoSize = true,
            UseMnemonic = false,
            ForeColor = Color.FromArgb(236, 240, 246),
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Margin = new Padding(2, 6, 12, 4),
        };

        _replayStopSaveBtn = CreateReplayBarButton(Color.FromArgb(164, 52, 52), (_, _) => StopReplayRecordingAndSave());
        _replayDiscardBtn = CreateReplayBarButton(Color.FromArgb(62, 68, 78), (_, _) => DiscardReplayRecording());
        _replayPlayPauseBtn = CreateReplayBarButton(Color.FromArgb(32, 118, 124), (_, _) => ToggleReplayPlayPause());
        _replayStepBtn = CreateReplayBarButton(Color.FromArgb(52, 86, 128), (_, _) => StepReplayOnce());

        _replaySpeedCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(36, 40, 50),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            Width = ScaleReplayPx(76),
            Margin = new Padding(4, 3, 6, 3),
        };
        _replaySpeedCombo.Items.AddRange(["0.5x", "1x", "2x", "4x", "Max"]);
        _replaySpeedCombo.SelectedIndex = 1;
        _replaySpeedCombo.SelectedIndexChanged += (_, _) => UpdateReplayTimerInterval();

        _replaySeekBar = new TrackBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = 0,
            TickStyle = TickStyle.None,
            AutoSize = false,
            Width = ScaleReplayPx(220),
            Height = ScaleReplayPx(28),
            BackColor = Color.FromArgb(24, 28, 36),
            Margin = new Padding(4, 3, 6, 3),
        };
        _replaySeekBar.MouseUp += (_, _) => CommitReplaySeekFromBar();
        _replaySeekBar.KeyUp += (_, _) => CommitReplaySeekFromBar();

        _replayTakeoverBtn = CreateReplayBarButton(Color.FromArgb(46, 125, 86), (_, _) => StopReplayAndTakeOverLive());

        _replayBarPanel.Controls.AddRange(
        [
            _replayStatusLabel,
            _replayStopSaveBtn,
            _replayDiscardBtn,
            _replayPlayPauseBtn,
            _replayStepBtn,
            _replaySpeedCombo,
            _replaySeekBar,
            _replayTakeoverBtn,
        ]);

        _replayPlaybackTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _replayPlaybackTimer.Tick += OnReplayPlaybackTick;
        HandleCreated += (_, _) => ApplyReplayBarDpiMetrics();
        DpiChanged += (_, _) => ApplyReplayBarDpiMetrics();
    }

    private void ApplyReplayBarDpiMetrics()
    {
        if (_replayBarPanel is null || IsDisposed || Disposing)
        {
            return;
        }

        int btnMinW = ScaleReplayPx(68);
        int btnMinH = ScaleReplayPx(28);
        foreach (Control c in _replayBarPanel.Controls)
        {
            if (c is Button btn)
            {
                btn.MinimumSize = new Size(btnMinW, btnMinH);
                btn.Padding = new Padding(ScaleReplayPx(8), ScaleReplayPx(2), ScaleReplayPx(8), ScaleReplayPx(2));
            }
        }

        _replaySpeedCombo.Width = ScaleReplayPx(84);
        _replaySeekBar.Size = new Size(ScaleReplayPx(220), ScaleReplayPx(30));
    }

    private Button CreateReplayBarButton(Color backColor, EventHandler onClick)
    {
        var btn = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(ScaleReplayPx(68), ScaleReplayPx(28)),
            Padding = new Padding(8, 2, 8, 2),
            Margin = new Padding(3, 2, 3, 2),
            FlatStyle = FlatStyle.Flat,
            BackColor = backColor,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            TabStop = false,
        };
        btn.FlatAppearance.BorderColor = Color.FromArgb(80, 92, 110);
        btn.Click += onClick;
        return btn;
    }

    private int ScaleReplayPx(int px96)
    {
        int dpi = IsHandleCreated && DeviceDpi > 0 ? DeviceDpi : 96;
        return Math.Max(1, (int)MathF.Round(px96 * (dpi / 96f)));
    }

    private void ApplyReplayLocalization()
    {
        if (_replayRecordMenuItem is null || _replayBarPanel is null)
        {
            return;
        }

        _replayRecordMenuItem.Text = _replayRecorder is { IsRecording: true }
            ? StandaloneInputLocalization.Get("standalone.replay.menu.stopRecord")
            : StandaloneInputLocalization.Get("standalone.replay.menu.startRecord");
        _replayRecordMenuItem.Checked = _replayRecorder is { IsRecording: true };
        _replayPlayMenuItem.Text = StandaloneInputLocalization.Get("standalone.replay.menu.play");
        _replayExportReproMenuItem.Text = StandaloneInputLocalization.Get("standalone.replay.menu.exportRepro");

        _replayStopSaveBtn.Text = StandaloneInputLocalization.Get("standalone.replay.bar.stopAndSave");
        _replayDiscardBtn.Text = StandaloneInputLocalization.Get("standalone.replay.bar.discard");
        _replayPlayPauseBtn.Text = _replayPlayingActive
            ? StandaloneInputLocalization.Get("standalone.replay.bar.pause")
            : StandaloneInputLocalization.Get("standalone.replay.bar.play");
        _replayStepBtn.Text = StandaloneInputLocalization.Get("standalone.replay.bar.step");
        _replayTakeoverBtn.Text = StandaloneInputLocalization.Get("standalone.replay.bar.takeover");

        UpdateReplayUiState();
    }

    private void ResetReplaySessionState()
    {
        if (!_replayTimerDisposed && _replayPlaybackTimer is not null)
        {
            _replayPlaybackTimer.Stop();
        }

        _replayPlayingActive = false;
        _replayRecorder?.Dispose();
        _replayRecorder = null;
        _replayPlayer?.Dispose();
        _replayPlayer = null;
        _replayCleanHost?.Dispose();
        _replayCleanHost = null;
        _lastFaultSummary = null;
        _lastFaultWasAutoRolledBack = false;
        UpdateReplayUiState();
    }

    private void OnToggleReplayRecordClick(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        if (_replayRecorder is { IsRecording: true })
        {
            StopReplayRecordingAndSave();
            return;
        }

        if (_replayPlayer is not null)
        {
            StopReplayAndTakeOverLive();
        }

        try
        {
            _replayRecorder = new ReplayRecorder(
                _session.Engine,
                new ReplayRecordingOptions
                {
                    CaptureFromCurrentState = !_session.Engine.IsAtCleanInitialState,
                    KeyframeIntervalInputs = 10,
                });
            ApplyReplayLocalization();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void StopReplayRecordingAndSave()
    {
        if (_replayRecorder is null)
        {
            return;
        }

        ReplayRecorder recorder = _replayRecorder;
        recorder.Stop();
        ReplayTape tape = recorder.BuildTape(_lastFaultSummary);
        recorder.Dispose();
        _replayRecorder = null;
        ApplyReplayLocalization();

        using var sfd = new SaveFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.replay.dialog.saveTitle"),
            Filter = StandaloneInputLocalization.Get("standalone.replay.dialog.filter"),
            DefaultExt = "hrep",
            FileName = BuildDefaultReplayFileName("replay"),
        };

        if (sfd.ShowDialog(this) == DialogResult.OK)
        {
            try
            {
                using var fs = new FileStream(sfd.FileName, FileMode.Create, FileAccess.Write, FileShare.None);
                ReplayCodec.Serialize(tape, fs);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    ex.Message,
                    StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }

    private void DiscardReplayRecording()
    {
        _replayRecorder?.Dispose();
        _replayRecorder = null;
        ApplyReplayLocalization();
    }

    private void OnPlayReplayClick(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        using var ofd = new OpenFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.replay.dialog.openTitle"),
            Filter = StandaloneInputLocalization.Get("standalone.replay.dialog.filter"),
            CheckFileExists = true,
        };

        if (ofd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            ReplayTape tape;
            using (var fs = new FileStream(ofd.FileName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                tape = ReplayCodec.Deserialize(fs);
            }

            StartReplayPlayback(tape);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void StartReplayPlayback(ReplayTape tape)
    {
        if (_session is null)
        {
            return;
        }

        if (_replayRecorder is not null)
        {
            _replayRecorder.Dispose();
            _replayRecorder = null;
        }

        _replayPlayer?.Dispose();
        _replayPlayer = null;
        _replayCleanHost?.Dispose();
        _replayCleanHost = null;

        EmueraEngine targetEngine = _session.Engine;
        Func<long, INondeterministicBoundary, EmueraEngine>? cleanFactory = null;
        if (!tape.Header.StartsFromSnapshot)
        {
            SharedGamePackage shared = _session.Host.CreateSharedPackage();
            cleanFactory = (seed, boundary) => CreateCleanReplayEngine(shared, seed, boundary);
            targetEngine = cleanFactory(tape.Header.InitialRandomSeed, SystemNondeterministicBoundary.Default);
        }

        var player = new ReplayPlayer(targetEngine, tape);
        ReplayStepResult init = player.Initialize(cleanFactory);
        if (!init.Succeeded)
        {
            player.Dispose();
            _replayCleanHost?.Dispose();
            _replayCleanHost = null;
            if (!ReferenceEquals(_skiaView.Engine, _session.Engine))
            {
                _skiaView.Engine = _session.Engine;
            }

            MessageBox.Show(
                this,
                init.Divergence?.Message ?? StandaloneInputLocalization.Get("standalone.replay.dialog.initFailed"),
                StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        _replayPlayer = player;
        _skiaView.AutoSubmitEngineInput = false;
        _skiaView.Engine = player.Engine;
        SetInputBarInteractiveEnabled(false);

        _replayPlayingActive = true;
        UpdateReplayTimerInterval();
        _replayPlaybackTimer.Start();
        ApplyReplayLocalization();
        RefreshReplayDisplay();
    }

    private EmueraEngine CreateCleanReplayEngine(SharedGamePackage shared, long seed, INondeterministicBoundary boundary)
    {
        if (_session is null)
        {
            throw new InvalidOperationException("No active game session.");
        }

        _replayCleanHost?.Dispose();
        _replayCleanHost = HyperaGameHost.LoadFromVfs(
            _session.Host.FileSystem,
            ownsVfs: false,
            new HyperaGameLoadOptions
            {
                SharedPackage = shared,
                SaveDirectory = _session.Target.SaveDirectory,
                AudioBackend = _session.AudioMixer,
                DatabaseBackendFactory = new Hypera.Database.Sqlite.SqliteDatabaseBackendFactory(),
                RandomSeed = seed,
                Boundary = boundary,
                AutoStartSystemFlow = false,
            });
        _replayCleanHost.Engine.AlwaysCaptureDebugPrint = true;
        return _replayCleanHost.Engine;
    }

    private void ToggleReplayPlayPause()
    {
        if (_replayPlayer is null)
        {
            return;
        }

        _replayPlayingActive = !_replayPlayingActive;
        if (_replayPlayingActive)
        {
            UpdateReplayTimerInterval();
            _replayPlaybackTimer.Start();
        }
        else
        {
            _replayPlaybackTimer.Stop();
        }

        ApplyReplayLocalization();
    }

    private void StepReplayOnce()
    {
        if (_replayPlayer is null)
        {
            return;
        }

        _replayPlayingActive = false;
        _replayPlaybackTimer.Stop();
        ExecuteReplayStep();
        ApplyReplayLocalization();
    }

    private void OnReplayPlaybackTick(object? sender, EventArgs e)
    {
        if (!_replayPlayingActive || _replayPlayer is null || IsDisposed || _isClosing)
        {
            _replayPlaybackTimer.Stop();
            return;
        }

        int burst = _replaySpeedCombo.SelectedIndex == 4 ? 8 : 1;
        for (int i = 0; i < burst; i++)
        {
            if (!ExecuteReplayStep())
            {
                break;
            }
        }
    }

    private bool ExecuteReplayStep()
    {
        if (_replayPlayer is null)
        {
            return false;
        }

        ReplayStepResult res = _replayPlayer.StepNextInput();
        RefreshReplayDisplay();
        UpdateReplayUiState();

        if (!res.Succeeded)
        {
            _replayPlayingActive = false;
            _replayPlaybackTimer.Stop();
            ApplyReplayLocalization();
            MessageBox.Show(
                this,
                res.Divergence?.Message ?? StandaloneInputLocalization.Get("standalone.replay.dialog.diverged"),
                StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return false;
        }

        if (res.IsCompleted)
        {
            _replayPlayingActive = false;
            _replayPlaybackTimer.Stop();
            ApplyReplayLocalization();
            return false;
        }

        return true;
    }

    private void CommitReplaySeekFromBar()
    {
        if (_syncingReplaySeekBar || _replayPlayer is null || _session is null)
        {
            return;
        }

        int target = _replaySeekBar.Value;
        bool wasPlaying = _replayPlayingActive;
        _replayPlayingActive = false;
        _replayPlaybackTimer.Stop();

        Func<long, INondeterministicBoundary, EmueraEngine>? cleanFactory = null;
        if (!_replayPlayer.Tape.Header.StartsFromSnapshot)
        {
            SharedGamePackage shared = _session.Host.CreateSharedPackage();
            cleanFactory = (seed, boundary) => CreateCleanReplayEngine(shared, seed, boundary);
        }

        ReplaySeekResult seek = _replayPlayer.SeekToInputIndex(target, cleanFactory);
        _skiaView.Engine = _replayPlayer.Engine;
        RefreshReplayDisplay();
        UpdateReplayUiState();

        if (!seek.Succeeded)
        {
            MessageBox.Show(
                this,
                seek.Divergence?.Message ?? StandaloneInputLocalization.Get("standalone.replay.dialog.diverged"),
                StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            ApplyReplayLocalization();
            return;
        }

        if (wasPlaying && !_replayPlayer.IsAtEnd)
        {
            _replayPlayingActive = true;
            _replayPlaybackTimer.Start();
        }

        ApplyReplayLocalization();
    }

    private void StopReplayAndTakeOverLive()
    {
        if (_replayPlayer is null || _session is null)
        {
            return;
        }

        _replayPlayingActive = false;
        _replayPlaybackTimer.Stop();

        EmueraEngine replayEngine = _replayPlayer.Engine;
        _replayPlayer.DetachAndResumeLive();
        _replayPlayer.Dispose();
        _replayPlayer = null;

        // If playback ran inside a separate clean host, import its state back into the primary session engine
        // so Undo, Debug Console, Variable Editor, and SaveState slots stay bound to _session.Engine.
        if (!ReferenceEquals(replayEngine, _session.Engine))
        {
            try
            {
                byte[] handoffHss = replayEngine.ExportSaveState(new SaveStateCaptureOptions { Summary = "Replay takeover" });
                _session.Engine.ImportSaveState(handoffHss, new SaveStateRestoreOptions { PushUndoCheckpoint = false });
            }
            catch
            {
                // Fall back safely if takeover snapshot fails.
            }

            _replayCleanHost?.Dispose();
            _replayCleanHost = null;
        }

        _skiaView.Engine = _session.Engine;
        _skiaView.AutoSubmitEngineInput = true;
        SetInputBarInteractiveEnabled(true);
        ApplyReplayLocalization();
        RefreshReplayDisplay();
        SyncFocusForCurrentMode();
    }

    private void ExportMinimalReproInteractive(ReplayFaultSummary? explicitFault = null, bool? wasAutoRolledBack = null)
    {
        if (_session is null)
        {
            return;
        }

        ReplayTape tape;
        try
        {
            ReplayFaultSummary? fault = explicitFault ?? _lastFaultSummary;
            if (_replayRecorder is not null)
            {
                tape = MinimalReproExporter.ExportFromRecorder(_replayRecorder, maxTrailingInputs: 50, overrideFault: fault);
            }
            else
            {
                bool includeLastInput = (wasAutoRolledBack ?? _lastFaultWasAutoRolledBack) &&
                                        _session.Engine.Status == EngineStepStatus.WaitingInput &&
                                        _session.Engine.LastAcceptedInput is not null;
                tape = MinimalReproExporter.ExportFromEngineState(
                    _session.Engine,
                    faultSummary: fault,
                    includeLastAcceptedInput: includeLastInput);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        using var sfd = new SaveFileDialog
        {
            Title = StandaloneInputLocalization.Get("standalone.replay.dialog.saveReproTitle"),
            Filter = StandaloneInputLocalization.Get("standalone.replay.dialog.filter"),
            DefaultExt = "hrep",
            FileName = BuildDefaultReplayFileName("minimal-repro"),
        };

        if (sfd.ShowDialog(this) == DialogResult.OK)
        {
            try
            {
                using var fs = new FileStream(sfd.FileName, FileMode.Create, FileAccess.Write, FileShare.None);
                ReplayCodec.Serialize(tape, fs);
                MessageBox.Show(
                    this,
                    StandaloneInputLocalization.Format(
                        "standalone.replay.dialog.savedReproBody",
                        sfd.FileName,
                        tape.Header.InputEventCount.ToString(CultureInfo.InvariantCulture),
                        new FileInfo(sfd.FileName).Length.ToString("N0", CultureInfo.InvariantCulture)),
                    StandaloneInputLocalization.Get("standalone.replay.dialog.saveReproTitle"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    ex.Message,
                    StandaloneInputLocalization.Get("standalone.replay.dialog.errorTitle"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }

    private void UpdateReplayTimerInterval()
    {
        if (_replayTimerDisposed || _replayPlaybackTimer is null)
        {
            return;
        }

        _replayPlaybackTimer.Interval = _replaySpeedCombo.SelectedIndex switch
        {
            0 => 500, // 0.5x
            1 => 220, // 1x
            2 => 100, // 2x
            3 => 45,  // 4x
            _ => 16,  // Max
        };
    }

    private void UpdateReplayUiState()
    {
        if (_replayBarPanel is null || IsDisposed || Disposing)
        {
            return;
        }

        bool hasSession = _session is not null;
        _replayRecordMenuItem.Enabled = hasSession;
        _replayPlayMenuItem.Enabled = hasSession;
        _replayExportReproMenuItem.Enabled = hasSession;

        if (_replayRecorder is { IsRecording: true } rec)
        {
            _replayBarPanel.Visible = true;
            _replayStatusLabel.ForeColor = Color.FromArgb(255, 118, 118);
            _replayStatusLabel.Text = StandaloneInputLocalization.Format(
                "standalone.replay.bar.recordingStatus",
                rec.InputEventCount.ToString(CultureInfo.InvariantCulture),
                rec.EventCount.ToString(CultureInfo.InvariantCulture),
                rec.KeyframeCount.ToString(CultureInfo.InvariantCulture));
            _replayStopSaveBtn.Visible = true;
            _replayDiscardBtn.Visible = true;
            _replayPlayPauseBtn.Visible = false;
            _replayStepBtn.Visible = false;
            _replaySpeedCombo.Visible = false;
            _replaySeekBar.Visible = false;
            _replayTakeoverBtn.Visible = false;
            return;
        }

        if (_replayPlayer is { } player)
        {
            _replayBarPanel.Visible = true;
            _replayStatusLabel.ForeColor = Color.FromArgb(94, 234, 212);
            _replayStatusLabel.Text = StandaloneInputLocalization.Format(
                "standalone.replay.bar.playingStatus",
                player.CurrentInputIndex.ToString(CultureInfo.InvariantCulture),
                player.TotalInputCount.ToString(CultureInfo.InvariantCulture));
            _replayStopSaveBtn.Visible = false;
            _replayDiscardBtn.Visible = false;
            _replayPlayPauseBtn.Visible = true;
            _replayStepBtn.Visible = true;
            _replaySpeedCombo.Visible = true;
            _replaySeekBar.Visible = true;
            _replayTakeoverBtn.Visible = true;

            _syncingReplaySeekBar = true;
            try
            {
                int max = Math.Max(1, player.TotalInputCount);
                if (_replaySeekBar.Maximum != max)
                {
                    _replaySeekBar.Maximum = max;
                }

                _replaySeekBar.Value = Math.Clamp(player.CurrentInputIndex, 0, max);
                _replaySeekBar.Enabled = player.TotalInputCount > 0;
            }
            finally
            {
                _syncingReplaySeekBar = false;
            }

            return;
        }

        _replayBarPanel.Visible = false;
    }

    private void RefreshReplayDisplay()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        _skiaView.Invalidate();
        OnEngineContentUpdated();
        SyncScrollBarFromView();
    }

    private string BuildDefaultReplayFileName(string prefix)
    {
        string gameKey = _session?.Engine.ComputeGameKey() ?? "hypera";
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"{gameKey}_{prefix}_{stamp}.hrep";
    }

    private void DisposeReplayUi()
    {
        if (!_replayTimerDisposed && _replayPlaybackTimer is not null)
        {
            _replayTimerDisposed = true;
            _replayPlaybackTimer.Stop();
            _replayPlaybackTimer.Dispose();
        }

        _replayRecorder?.Dispose();
        _replayRecorder = null;
        _replayPlayer?.Dispose();
        _replayPlayer = null;
        _replayCleanHost?.Dispose();
        _replayCleanHost = null;
    }
}
