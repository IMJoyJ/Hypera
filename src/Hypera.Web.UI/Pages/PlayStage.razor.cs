using System.Diagnostics;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Web.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    [Parameter]
    public Guid AppId { get; set; }

    [SupplyParameterFromQuery(Name = "versionId")]
    public Guid? QueryVersionId { get; set; }

    [SupplyParameterFromQuery(Name = "lang")]
    public string? QueryLanguageCode { get; set; }

    private GameApp? _app;
    private List<GameVersion> _playableVersions = [];
    private RuntimeSessionRenderState? _renderState;
    private List<StageRenderItem> _renderItems = [];
    private Guid _activeSessionId;
    private Guid _activeVersionId;
    private string _activeLanguageCode = string.Empty;
    private string _inputText = string.Empty;
    private string _oneCharText = string.Empty;
    private string? _error;
    private string? _hoveredItemKey;
    private bool _loading = true;
    private bool _busy;
    private bool _faultBannerDismissed;
    private string? _lastObservedFaultMessage;
    private static readonly ScreenFilterPreset[] s_webFilterPresets =
    [
        ScreenFilterPreset.None,
        ScreenFilterPreset.LcdGrid,
        ScreenFilterPreset.CrtScanlines,
        ScreenFilterPreset.WarmPaper,
        ScreenFilterPreset.GreenPhosphor,
        ScreenFilterPreset.AmberPhosphor,
    ];

    private const string ScreenFilterStorageKey = "hypera.displayFilter";

    private const string SideDrawerTrapId = "play-side-drawer";
    private bool _savesDrawerOpen;
    private bool _devToolsDrawerOpen;
    private bool _replayDrawerOpen;
    private bool _pluginsDrawerOpen;
    private bool _sideDrawerTrapActive;
    private ElementReference _sideDrawerRef;
    private Hypera.Runtime.Replay.ReplayMode _replayMode = Hypera.Runtime.Replay.ReplayMode.Idle;
    private ScreenFilterPreset _screenFilterPreset = ScreenFilterPreset.None;
    private bool _screenFilterLoaded;
    private bool _muted;
    private int _masterVolume = 100;

    private ElementReference _wrapperRef;
    private ElementReference _stageRef;
    private ElementReference _inputElRef;
    private int _lastScaledW;
    private int _lastScaledH;
    private bool _lastScaledFullscreen;
    private bool _hooksRegistered;
    private DotNetObjectReference<PlayStage>? _selfRef;

    private readonly Dictionary<string, AssetCacheEntry> _assetCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _registeredFontPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _customCrispFonts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _cachedAudioKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _animationClock = Stopwatch.StartNew();
    private long _sceneSnapshotLocalMs;
    private long _lastAnimatedAssetFetchMs;
    private bool _wasOverlayTransitionActive;

    private Guid _audioSyncedSessionId;
    private long _lastAudioEventSeq;

    private CancellationTokenSource? _timeoutCts;
    private long _timeoutGenId = -1;
    private double? _remainingSeconds;
    private bool _showTimeoutBadge;

    private CancellationTokenSource? _animCts;
    private readonly SemaphoreSlim _stateRefreshGate = new(1, 1);
    private ISessionFrameSubscription? _frameSub;
    private CancellationTokenSource? _frameListenerCts;
    private Guid _subscribedSessionId;
    private long _lastRenderedFrameSeq;
    private Guid _pendingAckSessionId;
    private long _pendingAckFrameSeq;
    private volatile bool _listenerStopped;
    private bool _disposed;

    private bool CanUseDevTools => Ui.IsLocalSingleUser || Ui.IsAdmin;

    private bool HasOpenDrawer =>
        Ui.IsAuthenticated && (
            _savesDrawerOpen ||
            (_pluginsDrawerOpen && PluginManagement.IsSupported && _activeSessionId != Guid.Empty) ||
            (_replayDrawerOpen && _activeSessionId != Guid.Empty) ||
            (_devToolsDrawerOpen && CanUseDevTools && _activeSessionId != Guid.Empty));

    private string ActiveDrawerAriaLabel =>
        _savesDrawerOpen
            ? Ui.T("saves.title")
            : _pluginsDrawerOpen
                ? Ui.T("plugins.title")
                : _replayDrawerOpen
                    ? Ui.T("replay.title")
                    : Ui.T("devtools.title");

    private void ToggleSavesDrawer()
    {
        bool next = !_savesDrawerOpen;
        _savesDrawerOpen = next;
        _pluginsDrawerOpen = false;
        _replayDrawerOpen = false;
        _devToolsDrawerOpen = false;
        StateHasChanged();
    }

    private void TogglePluginsDrawer()
    {
        bool next = !_pluginsDrawerOpen;
        _pluginsDrawerOpen = next;
        _savesDrawerOpen = false;
        _replayDrawerOpen = false;
        _devToolsDrawerOpen = false;
        StateHasChanged();
    }

    private void ToggleReplayDrawer()
    {
        bool next = !_replayDrawerOpen;
        _replayDrawerOpen = next;
        _savesDrawerOpen = false;
        _pluginsDrawerOpen = false;
        _devToolsDrawerOpen = false;
        StateHasChanged();
    }

    private void ToggleDevToolsDrawer()
    {
        bool next = !_devToolsDrawerOpen;
        _devToolsDrawerOpen = next;
        _savesDrawerOpen = false;
        _pluginsDrawerOpen = false;
        _replayDrawerOpen = false;
        StateHasChanged();
    }

    private void CloseAllDrawers()
    {
        if (_savesDrawerOpen || _pluginsDrawerOpen || _replayDrawerOpen || _devToolsDrawerOpen)
        {
            _savesDrawerOpen = false;
            _pluginsDrawerOpen = false;
            _replayDrawerOpen = false;
            _devToolsDrawerOpen = false;
            StateHasChanged();
        }
    }

    private async Task RestartSessionFromPluginsAsync()
    {
        CloseAllDrawers();
        await RestartSessionAsync();
    }

    private string StageBoxClass => _screenFilterPreset switch
    {
        ScreenFilterPreset.LcdGrid => "hypera-stage-box hypera-filter-lcd",
        ScreenFilterPreset.CrtScanlines => "hypera-stage-box hypera-filter-crt",
        ScreenFilterPreset.WarmPaper => "hypera-stage-box hypera-filter-warm-paper",
        ScreenFilterPreset.GreenPhosphor => "hypera-stage-box hypera-filter-green-phosphor",
        ScreenFilterPreset.AmberPhosphor => "hypera-stage-box hypera-filter-amber-phosphor",
        _ => "hypera-stage-box",
    };

    private string GetFilterLabel(ScreenFilterPreset preset) => preset switch
    {
        ScreenFilterPreset.LcdGrid => Ui.T("player.filter.lcdGrid"),
        ScreenFilterPreset.CrtScanlines => Ui.T("player.filter.crtScanlines"),
        ScreenFilterPreset.WarmPaper => Ui.T("player.filter.warmPaper"),
        ScreenFilterPreset.GreenPhosphor => Ui.T("player.filter.greenPhosphor"),
        ScreenFilterPreset.AmberPhosphor => Ui.T("player.filter.amberPhosphor"),
        _ => Ui.T("player.filter.none"),
    };

    private async Task SetScreenFilterPresetAsync(ScreenFilterPreset preset)
    {
        _screenFilterPreset = preset;
        await TryJsVoidAsync("hyperaPlayer.setLocalStorage", ScreenFilterStorageKey, preset.ToString());
        StateHasChanged();
    }

    private async Task OnDevToolsEngineMutatedAsync()
    {
        if (_activeSessionId != Guid.Empty)
        {
            await RefreshRenderStateAsync(_activeSessionId);
        }
    }

    private void OnReplayModeChanged(Hypera.Runtime.Replay.ReplayMode mode)
    {
        _replayMode = mode;
        StateHasChanged();
    }

    private async Task ExportFaultMinimalReproAsync()
    {
        if (_activeSessionId == Guid.Empty || Ui.CurrentUser is null)
        {
            return;
        }

        try
        {
            RuntimeReplayExport export = await SessionManager.ExportSessionMinimalReproAsync(_activeSessionId, Ui.CurrentUser.Id);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            string fileName = $"{export.GameKey}_minimal-repro_{stamp}.hrp";
            using var ms = new MemoryStream(export.HrepBytes, writable: false);
            using var streamRef = new DotNetStreamReference(ms, leaveOpen: false);
            await Js.InvokeVoidAsync("hyperaPlayer.downloadFromStream", fileName, "application/octet-stream", streamRef);
            Snackbar.Add(Ui.T("replay.reproExportedToast", export.Header.InputEventCount.ToString(System.Globalization.CultureInfo.InvariantCulture)), Severity.Success);
        }
        catch (Exception ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
    }

    private string VolumeIcon =>
        _muted || _masterVolume == 0
            ? Icons.Material.Filled.VolumeOff
            : _masterVolume < 50
                ? Icons.Material.Filled.VolumeDown
                : Icons.Material.Filled.VolumeUp;

    private string ActiveBuildLabel
    {
        get
        {
            GameVersion? ver = _playableVersions.FirstOrDefault(v => v.Id == _activeVersionId);
            if (ver is null)
            {
                return _activeLanguageCode;
            }

            return string.IsNullOrWhiteSpace(_activeLanguageCode)
                ? ver.VersionLabel
                : $"{ver.VersionLabel} · {_activeLanguageCode}";
        }
    }

    private bool ShouldShowInputBar
    {
        get
        {
            if (_renderState is null)
            {
                return false;
            }

            if (_renderState.Summary.EngineStatus == EngineStepStatus.Completed)
            {
                return true;
            }

            InputRequest? pending = _renderState.PendingInput;
            if (pending is null)
            {
                return false;
            }

            if (!Ui.IsFullscreen)
            {
                return true;
            }

            // In fullscreen mode, hide the bottom bar during click/any-key/fade pauses to maximize canvas area.
            return pending.Kind is InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString;
        }
    }

    private IEnumerable<string> ActiveVersionLanguages
    {
        get
        {
            GameVersion? ver = _playableVersions.FirstOrDefault(v => v.Id == _activeVersionId);
            return ver is null ? [] : GetPlayableLanguagesFor(ver);
        }
    }

    private static IEnumerable<string> GetPlayableLanguagesFor(GameVersion ver) =>
        ver.Variants
            .Where(static vr => vr.ActiveSubmissionId.HasValue)
            .Select(static vr => vr.LanguageCode)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    protected override async Task OnInitializedAsync()
    {
        Ui.Changed += OnUiChanged;
        HostWindow.FullscreenChanged += OnHostFullscreenChanged;
        Ui.SetPlayStageActive(true);
        Ui.SetFullscreen(HostWindow.IsFullscreen);

        await Ui.InitializeAsync();
        if (!Ui.IsAuthenticated)
        {
            Navigation.NavigateTo($"/login?returnUrl={Uri.EscapeDataString($"/play/{AppId}")}");
            return;
        }

        _app = await CatalogService.GetAppDetailAsync(AppId, Ui.CurrentUser!.Id);
        if (_app is not null)
        {
            _playableVersions = _app.Versions
                .OrderByDescending(static v => v.OrderIndex)
                .Where(static v => v.Variants.Any(static vr => vr.ActiveSubmissionId.HasValue))
                .ToList();
        }

        await InitializeUnifiedInputAsync();
        await StartOrAttachSessionAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_hooksRegistered && !_disposed)
        {
            _hooksRegistered = true;
            _selfRef = DotNetObjectReference.Create(this);
            await TryJsVoidAsync("hyperaPlayer.registerPlayKeyAndFullscreenHooks", _selfRef);
        }

        if (!_screenFilterLoaded && !_disposed)
        {
            _screenFilterLoaded = true;
            try
            {
                string? savedFilter = await Js.InvokeAsync<string?>("hyperaPlayer.getLocalStorage", ScreenFilterStorageKey);
                ScreenFilterPreset parsed = ScreenFilterOptions.ParsePreset(savedFilter);
                if (parsed != ScreenFilterPreset.CustomSksl && parsed != _screenFilterPreset)
                {
                    _screenFilterPreset = parsed;
                    StateHasChanged();
                }
            }
            catch
            {
                // Ignore localStorage unavailability in restricted contexts
            }
        }

        await EnsureSaveStatesInitializedAfterRenderAsync();
        await SyncSideDrawerFocusTrapAsync();
        await SyncUnifiedInputAfterRenderAsync();

        if (!_loading && _renderState is not null && !_disposed)
        {
            LogicalViewport vp = _renderState.Scene.Viewport;
            bool isFs = Ui.IsFullscreen;
            if (vp.LogicalWidth != _lastScaledW || vp.LogicalHeight != _lastScaledH || isFs != _lastScaledFullscreen)
            {
                int padPx = isFs ? 0 : 4;
                try
                {
                    await Js.InvokeVoidAsync("hyperaPlayer.attachStageScaler", _wrapperRef, _stageRef, vp.LogicalWidth, vp.LogicalHeight, padPx);
                    _lastScaledW = vp.LogicalWidth;
                    _lastScaledH = vp.LogicalHeight;
                    _lastScaledFullscreen = isFs;
                }
                catch
                {
                    // Retry on next interactive render if JS interop is not ready yet
                }
            }
        }

        long ackSeq = _pendingAckFrameSeq;
        Guid ackSid = _pendingAckSessionId;
        if (ackSeq > 0 && ackSid != Guid.Empty && Ui.IsAuthenticated && !_disposed)
        {
            _pendingAckFrameSeq = 0;
            _pendingAckSessionId = Guid.Empty;
            try
            {
                await SessionManager.AcknowledgeSessionFrameAsync(ackSid, Ui.CurrentUser!.Id, ackSeq);
            }
            catch
            {
                // Ignore ack errors if session was already evicted or disposed
            }
        }
    }

    private async Task SyncSideDrawerFocusTrapAsync()
    {
        if (_disposed)
        {
            return;
        }

        bool shouldTrap = HasOpenDrawer;
        if (shouldTrap && !_sideDrawerTrapActive && _sideDrawerRef.Context is not null && _selfRef is not null)
        {
            _sideDrawerTrapActive = true;
            await TryJsVoidAsync("hyperaFocus.activateTrap", SideDrawerTrapId, _sideDrawerRef, _selfRef, nameof(OnEscapeShortcutAsync));
        }
        else if (!shouldTrap && _sideDrawerTrapActive)
        {
            _sideDrawerTrapActive = false;
            await TryJsVoidAsync("hyperaFocus.deactivateTrap", SideDrawerTrapId, true);
        }
    }

    [JSInvokable]
    public void OnDocumentFullscreenChanged(bool isFullscreen)
    {
        if (HostWindow is BrowserHostWindowService browserWindow)
        {
            browserWindow.SyncFromBrowser(isFullscreen);
        }
        else if (Ui.IsFullscreen != isFullscreen && !HostWindow.IsFullscreen)
        {
            Ui.SetFullscreen(isFullscreen);
        }
    }

    [JSInvokable]
    public async Task OnFullscreenShortcutAsync()
    {
        await ToggleFullscreenAsync();
    }

    [JSInvokable]
    public async Task OnEscapeShortcutAsync()
    {
        if (HasOpenDrawer)
        {
            CloseAllDrawers();
            return;
        }

        if (Ui.IsFullscreen)
        {
            await SetFullscreenAsync(false);
        }
    }

    private async Task ToggleFullscreenAsync()
    {
        await SetFullscreenAsync(!Ui.IsFullscreen);
    }

    private async Task SetFullscreenAsync(bool fullscreen)
    {
        bool actual = await HostWindow.SetFullscreenAsync(fullscreen);
        Ui.SetFullscreen(actual);
        _lastScaledW = 0; // force re-measure with updated padding & viewport height
        StateHasChanged();
    }

    private void OnHostFullscreenChanged(bool fullscreen)
    {
        Ui.SetFullscreen(fullscreen);
        _lastScaledW = 0;
        _ = InvokeAsync(StateHasChanged);
    }

    private void OnUiChanged() => _ = InvokeAsync(StateHasChanged);

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Ui.Changed -= OnUiChanged;
        HostWindow.FullscreenChanged -= OnHostFullscreenChanged;
        CancelTimeout();
        StopAnimationLoop();
        await StopFrameSubscriptionAsync();

        if (Ui.IsFullscreen || HostWindow.IsFullscreen)
        {
            try
            {
                await HostWindow.SetFullscreenAsync(false);
            }
            catch
            {
                // Ignore window teardown errors
            }
        }

        Ui.SetFullscreen(false);
        Ui.SetPlayStageActive(false);

        await DisposeUnifiedInputAsync();
        await DisposeSaveStatesAsync();
        if (_sideDrawerTrapActive)
        {
            _sideDrawerTrapActive = false;
            await TryJsVoidAsync("hyperaFocus.deactivateTrap", SideDrawerTrapId, false);
        }

        await TryJsVoidAsync("hyperaPlayer.unregisterPlayKeyAndFullscreenHooks");
        await TryJsVoidAsync("hyperaPlayer.detachStageScaler", _wrapperRef);
        await TryJsVoidAsync("hyperaPlayer.stopAllAudio");
        await TryJsVoidAsync("hyperaPlayer.revokeAllAssets");

        _selfRef?.Dispose();
        _selfRef = null;
    }

    internal enum StageItemKind
    {
        Image,
        Shape,
        DivBox,
        Text,
        Button,
    }

    internal sealed record AssetCacheEntry(
        string BlobUrl,
        int Width,
        int Height,
        bool IsAnimated,
        bool IsDynamic,
        long ContentVersion);

    internal sealed record StageRenderItem(
        string Key,
        StageItemKind Kind,
        int LayerGroup,
        int Depth,
        int Order,
        float X,
        float Y,
        float Width,
        float Height,
        bool IsBottomLeftCbg = false,
        string? Text = null,
        uint ColorRgba = 0xC0C0C0FFu,
        uint? FocusColorRgba = null,
        string? FontFamily = null,
        int FontSize = 18,
        FontStyleFlags FontStyle = FontStyleFlags.Regular,
        PixelSamplingMode SamplingMode = PixelSamplingMode.Auto,
        string? AssetKey = null,
        string? HoverAssetKey = null,
        float Opacity = 1f,
        bool FlipX = false,
        bool FlipY = false,
        bool IsInteractiveImage = false,
        HtmlButtonContext? Button = null,
        DivBoxStyle? DivStyle = null,
        string? Tooltip = null,
        LogicalRect? ClipRect = null,
        uint BackgroundRgba = 0u,
        uint OutlineColorRgba = 0u,
        int OutlineWidth = 0,
        float OffsetX = 0f,
        float OffsetY = 0f,
        float Scale = 1f,
        float RotationDegrees = 0f);

    private sealed record LogicalCoordsResult(int X, int Y, bool Inside, bool HasSelection);
}
