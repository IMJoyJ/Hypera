using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Input;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Input.Rendering;
using Hypera.Input.State;
using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp;

namespace Hypera.Views.Wpf;

public partial class HyperaSkiaElement
{
    // Slightly above Win32XInputGamepadProvider's 750ms backoff so DispatcherTimer jitter never skips a probe cycle.
    private const long IdleGamepadProbeIntervalMs = 775L;
    private const double MaxGamepadDeltaMs = 100.0;

    private readonly record struct TargetCacheKey(
        long ConsoleVersion,
        long GraphicsVersion,
        long SpriteVersion,
        int ScrollOffsetLines,
        int ViewportWidth,
        int ViewportHeight,
        long GenerationId);

    private readonly record struct InputUiStateSnapshot(
        SceneFocusKind FocusKind,
        LastInputDevice LastDevice,
        bool IsOskOpen,
        PointerControlMode PointerMode,
        string BadgeText,
        bool IsGamepadConnected);

    private readonly record struct OskVisualStateSnapshot(
        bool IsOpen,
        OskTab ActiveTab,
        int Row,
        int Col,
        bool InCandidateBar,
        int CandidateIndex,
        int CandidatePage,
        string DisplayComposition,
        bool RomajiMode,
        KanaVoicingMode KanaVoicing,
        int PresetPage);

    private readonly List<InputCommand> _inputCommandScratch = new(16);

    private InteractiveInputController _inputController = new(
        preferences: null,
        platform: HostPlatformPreset.Desktop,
        candidateEngine: EmbeddedOskCandidateEngine.Shared);

    private IOskCandidateEngine? _customOskCandidateEngine;
    private IOskCandidateEngine _activeOskCandidateEngine = EmbeddedOskCandidateEngine.Shared;
    private string[]? _oskOverrideDirectories;
    private IGamepadProvider? _gamepadProvider;
    private bool _ownsGamepadProvider;
    private bool _gamepadProviderExplicitlySet;
    private bool _autoEnableDefaultGamepadProvider = true;
    private bool _showScrollBadge = true;

    private Window? _hostWindow;
    private bool _isHostWindowActive;
    private bool _isHandlingHostDeactivate;
    private bool? _explicitWindowActive;
    private bool _isSyncingScrollPrompt;
    private bool _isImeComposing;
    private bool _suppressNextTextInput;
    private bool _suppressHoverCommandCallback;
    private bool _lastSubmitWasTimeout;
    private bool _isFocusDrivenHover;
    private bool _managedImeMode;
    private string _lastObservedEngineTextBoxText = string.Empty;

    private long _lastGamepadPollTimestamp;
    private bool _captureSeeded;
    private uint _capturePrevMask;
    private GamepadButton? _captureFirstButton;
    private bool _captureChordEmitted;

    private bool _hasTargetCache;
    private TargetCacheKey _targetCacheKey;
    private IReadOnlyList<ConsoleFocusableTarget> _cachedTargets = [];
    private InputUiStateSnapshot _lastNotifiedUiState;

    /// <summary>
    /// Persistent user input preferences. Defaults to <see cref="KeyboardInputMode.Legacy"/>
    /// with <see cref="HostPlatformPreset.Desktop"/> so existing hosts retain identical keyboard behavior.
    /// </summary>
    public InputPreferences InputPreferences
    {
        get => _inputController.Preferences;
        set
        {
            InputPreferences next = value ?? new InputPreferences();
            _inputController.UpdatePreferences(next);

            if (_inputController.Preferences.GamepadEnabled)
            {
                EnsureDefaultGamepadProviderIfNeeded();
            }
            else
            {
                _inputCommandScratch.Clear();
                _inputController.OnGamepadDisconnected(_inputCommandScratch);
                ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out _);
            }

            if (_inputController.Preferences.KeyboardMode == KeyboardInputMode.Legacy)
            {
                if (_managedImeMode)
                {
                    _managedImeMode = false;
                    InputMethod.SetIsInputMethodEnabled(this, true);
                }

                if (_isFocusDrivenHover && _inputController.LastInputDevice != LastInputDevice.Gamepad)
                {
                    _isFocusDrivenHover = false;
                    ClearHoverState();
                }
            }
            else if (_engine is { } engine)
            {
                SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
                ApplyModernImeMode();
            }

            UpdateFrameTimerState();
            InvalidateVisual();
            NotifyInputStateChangedIfNeeded();
        }
    }

    public EffectiveInputBindings EffectiveInputBindings => _inputController.EffectiveBindings;

    /// <summary>
    /// Active gamepad polling backend. When left unassigned and <see cref="AutoEnableDefaultGamepadProvider"/>
    /// is <see langword="true"/>, the element lazily creates a <see cref="Win32XInputGamepadProvider"/>
    /// (owned and disposed by this element) if an XInput DLL is available.
    /// </summary>
    public IGamepadProvider? GamepadProvider
    {
        get => _gamepadProvider;
        set
        {
            if (ReferenceEquals(_gamepadProvider, value))
            {
                _gamepadProviderExplicitlySet = true;
                return;
            }

            ReleaseOwnedGamepadProvider();
            _gamepadProvider = value;
            _ownsGamepadProvider = false;
            _gamepadProviderExplicitlySet = true;
            _lastGamepadPollTimestamp = 0;
            ResetGamepadCaptureState();

            if (_gamepadProvider is not null)
            {
                _gamepadProvider.SetWindowActive(IsGamepadPollingWindowActive());
            }
            else
            {
                _inputCommandScratch.Clear();
                _inputController.OnGamepadDisconnected(_inputCommandScratch);
                ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out _);
            }

            UpdateFrameTimerState();
            NotifyInputStateChangedIfNeeded();
        }
    }

    /// <summary>
    /// Controls whether the element lazily initializes <see cref="Win32XInputGamepadProvider"/> when
    /// <see cref="GamepadProvider"/> has not been explicitly set. Defaults to <see langword="true"/>.
    /// </summary>
    public bool AutoEnableDefaultGamepadProvider
    {
        get => _autoEnableDefaultGamepadProvider;
        set
        {
            _autoEnableDefaultGamepadProvider = value;
            if (value && _inputController.Preferences.GamepadEnabled)
            {
                EnsureDefaultGamepadProviderIfNeeded();
                UpdateFrameTimerState();
            }
        }
    }

    /// <summary>
    /// Optional custom candidate engine for the trilingual Skia OSK.
    /// When <see langword="null"/>, lazily uses <see cref="EmbeddedOskCandidateEngine.Shared"/>
    /// (or an <see cref="EmbeddedOskCandidateEngine"/> configured with <see cref="OskOverrideDirectories"/>).
    /// </summary>
    public IOskCandidateEngine? OskCandidateEngine
    {
        get => _activeOskCandidateEngine;
        set
        {
            _customOskCandidateEngine = value;
            RebuildInputController();
        }
    }

    /// <summary>
    /// Optional external override directories checked before embedded <c>.hime</c> dictionaries
    /// when <see cref="OskCandidateEngine"/> is <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<string>? OskOverrideDirectories
    {
        get => _oskOverrideDirectories;
        set
        {
            _oskOverrideDirectories = value is null || value.Count == 0 ? null : [.. value];
            if (_customOskCandidateEngine is null)
            {
                RebuildInputController();
            }
        }
    }

    /// <summary>
    /// When <see langword="true"/>, suspends all game input and global hotkey dispatch and emits
    /// raw single-button or two-button chord presses via <see cref="GamepadBindingCaptured"/>.
    /// </summary>
    public bool IsCapturingBinding
    {
        get => _inputController.IsCapturingBinding;
        set
        {
            if (_inputController.IsCapturingBinding == value)
            {
                return;
            }

            _inputController.IsCapturingBinding = value;
            ResetGamepadCaptureState();

            if (value)
            {
                NotifyFocusLost();
                EnsureDefaultGamepadProviderIfNeeded();
            }

            SyncGamepadWindowActive();
            UpdateFrameTimerState();
        }
    }

    /// <summary>
    /// Displays the top-right <c>SCROLL +N</c> overlay badge whenever <see cref="ScrollbackOffset"/> &gt; 0.
    /// </summary>
    public bool ShowScrollBadge
    {
        get => _showScrollBadge;
        set
        {
            if (_showScrollBadge == value)
            {
                return;
            }

            _showScrollBadge = value;
            if (ScrollbackOffset > 0)
            {
                InvalidateVisual();
            }
        }
    }

    public InteractiveInputController InputController => _inputController;

    public SceneFocusState SceneFocus => _inputController.SceneFocus;

    public LastInputDevice LastInputDevice => _inputController.LastInputDevice;

    public PointerControlMode PointerControlMode => _inputController.PointerMode;

    public bool IsOskOpen => _inputController.Osk.IsOpen;

    public bool IsImeComposing => _isImeComposing;

    public bool IsGamepadConnected => _gamepadProvider?.IsConnected == true;

    public string? GamepadDeviceName => _gamepadProvider?.DeviceName;

    /// <summary>
    /// Concise status badge token for desktop host input bars (<c>"NAV"</c>, <c>"INPUT"</c>, or <c>"PAD"</c>).
    /// </summary>
    public string ActiveBadgeText
    {
        get
        {
            if (_inputController.LastInputDevice == LastInputDevice.Gamepad)
            {
                return "PAD";
            }

            if (_inputController.Osk.IsOpen || _inputController.SceneFocus.Kind == SceneFocusKind.InputBox)
            {
                return "INPUT";
            }

            if (_inputController.SceneFocus.Kind == SceneFocusKind.ConsoleButton)
            {
                return "NAV";
            }

            return _inputController.Preferences.KeyboardMode == KeyboardInputMode.Modern ? "NAV" : "INPUT";
        }
    }

    public event EventHandler<InputCommand>? HostActionRequested;

    public event EventHandler? InputStateChanged;

    public event EventHandler<GamepadBinding>? GamepadBindingCaptured;

    /// <summary>
    /// Explicitly attempts to create and attach the built-in <see cref="Win32XInputGamepadProvider"/>
    /// if no <see cref="GamepadProvider"/> is currently assigned. Never throws if XInput is unavailable.
    /// </summary>
    public bool TryEnableDefaultGamepadProvider()
    {
        if (_gamepadProvider is not null)
        {
            return true;
        }

        if (_disposed || DesignerProperties.GetIsInDesignMode(this))
        {
            return false;
        }

        try
        {
            Win32XInputGamepadProvider? created = Win32XInputGamepadProvider.TryCreate();
            if (created is null)
            {
                return false;
            }

            _gamepadProvider = created;
            _ownsGamepadProvider = true;
            _gamepadProviderExplicitlySet = false;
            _gamepadProvider.SetWindowActive(IsGamepadPollingWindowActive());
            UpdateFrameTimerState();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Explicitly sets active-window gating for gamepad polling.
    /// </summary>
    public void SetHostWindowActive(bool active)
    {
        _explicitWindowActive = active;
        if (!active && !IsCapturingBinding)
        {
            NotifyFocusLost();
        }

        SyncGamepadWindowActive();
        UpdateFrameTimerState();
    }

    public void OpenOsk(OskTab? initialTab = null)
    {
        if (_disposed || IsCapturingBinding)
        {
            return;
        }

        InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);
        if (prompt.IsButtonOnly)
        {
            return;
        }

        _inputCommandScratch.Clear();
        if (initialTab.HasValue)
        {
            _inputController.Osk.Open(initialTab.Value);
            _inputCommandScratch.Add(InputCommand.OpenOsk(_inputController.Osk.ActiveTab));
        }
        else if (!_inputController.Osk.IsOpen)
        {
            _inputController.HandleOskToggleButtonClicked(prompt, _inputCommandScratch);
        }

        ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out _);
        InvalidateVisual();
        NotifyInputStateChangedIfNeeded();
    }

    public void CloseOsk(bool focusInputBox = true)
    {
        if (_disposed || !_inputController.Osk.IsOpen)
        {
            return;
        }

        InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);
        _inputCommandScratch.Clear();
        if (focusInputBox)
        {
            _inputController.HandleOskToggleButtonClicked(prompt, _inputCommandScratch);
        }
        else
        {
            _inputController.Osk.Close(clearComposition: true);
            _inputCommandScratch.Add(InputCommand.CloseOsk());
        }

        ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out _);
        InvalidateVisual();
        NotifyInputStateChangedIfNeeded();
    }

    public void ToggleOsk()
    {
        if (_disposed || IsCapturingBinding)
        {
            return;
        }

        InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);
        _inputCommandScratch.Clear();
        _inputController.HandleOskToggleButtonClicked(prompt, _inputCommandScratch);
        ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out _);
        InvalidateVisual();
        NotifyInputStateChangedIfNeeded();
    }

    public void NotifyInputBoxClicked(bool isTouch = false)
    {
        if (_disposed || IsCapturingBinding)
        {
            return;
        }

        if (_engine is { } engine)
        {
            SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
        }

        InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);
        _inputCommandScratch.Clear();
        _inputController.HandleInputBoxClicked(prompt, _inputCommandScratch, isTouch);
        ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out bool needsRepaint);
        if (needsRepaint)
        {
            InvalidateVisual();
        }

        NotifyInputStateChangedIfNeeded();
    }

    public void NotifySubmitButtonClicked()
    {
        if (_disposed || IsCapturingBinding)
        {
            return;
        }

        _inputCommandScratch.Clear();
        _inputController.HandleSubmitButtonClicked(_inputCommandScratch);
        ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out bool needsRepaint);
        if (needsRepaint)
        {
            InvalidateVisual();
        }

        NotifyInputStateChangedIfNeeded();
    }

    public void SyncInputBuffer(string? text)
    {
        string normalized = text ?? string.Empty;
        if (BufferEquals(normalized))
        {
            return;
        }

        _inputBuffer.Clear();
        _inputBuffer.Append(normalized);
        if (_engine is not null)
        {
            _lastObservedEngineTextBoxText = _engine.TextBoxText;
        }

        if (_inputController.Osk.IsOpen)
        {
            InvalidateVisual();
        }
    }

    public void NotifyFocusLost()
    {
        _inputCommandScratch.Clear();
        _inputController.OnFocusLost(_inputCommandScratch);
        ExecuteInputCommands(_inputCommandScratch, allowPump: false, out _);
        if (_engine is not null && _engine.IsMouseSkip)
        {
            _engine.IsMouseSkip = false;
        }

        UpdateFrameTimerState();
        NotifyInputStateChangedIfNeeded();
    }

    public bool HandleExternalKeyDown(KeyChord chord, bool isComposing = false, string? typedChar = null, bool isRepeat = false)
    {
        if (_disposed)
        {
            return false;
        }

        if (_engine is { } engine)
        {
            SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
        }

        InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);
        _inputCommandScratch.Clear();
        bool consumed = _inputController.HandleKeyDown(
            chord,
            prompt,
            _inputCommandScratch,
            typedChar: typedChar,
            isComposing: isComposing || _isImeComposing,
            isRepeat: isRepeat);

        if (_inputCommandScratch.Count > 0)
        {
            ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out bool needsRepaint);
            if (needsRepaint)
            {
                InvalidateVisual();
            }
        }

        NotifyInputStateChangedIfNeeded();
        return consumed;
    }

    public void HandleExternalKeyUp(KeyChord chord)
    {
        if (_disposed)
        {
            return;
        }

        _inputCommandScratch.Clear();
        _inputController.HandleKeyUp(chord, _inputCommandScratch);
        if (_inputCommandScratch.Count > 0)
        {
            ExecuteInputCommands(_inputCommandScratch, allowPump: false, out bool needsRepaint);
            if (needsRepaint)
            {
                InvalidateVisual();
            }
        }

        NotifyInputStateChangedIfNeeded();
    }

    private void InitializeInteractiveInput()
    {
        _lastNotifiedUiState = CaptureInputUiState();
        Loaded += OnLoaded;
        TextCompositionManager.AddPreviewTextInputStartHandler(this, OnPreviewTextInputStart);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(this, OnPreviewTextInputUpdate);
        TextCompositionManager.AddPreviewTextInputHandler(this, OnPreviewTextInputCompleted);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        AttachHostWindow(Window.GetWindow(this));
        EnsureDefaultGamepadProviderIfNeeded();
        SyncGamepadWindowActive();
        UpdateFrameTimerState();
    }

    private void OnPreviewTextInputStart(object sender, TextCompositionEventArgs e)
    {
        _isImeComposing = true;
    }

    private void OnPreviewTextInputUpdate(object sender, TextCompositionEventArgs e)
    {
        _isImeComposing = !string.IsNullOrEmpty(e.TextComposition?.CompositionText);
    }

    private void OnPreviewTextInputCompleted(object sender, TextCompositionEventArgs e)
    {
        _isImeComposing = false;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _isImeComposing = false;
        _suppressNextTextInput = false;
        if (IsCapturingBinding)
        {
            return;
        }

        // Preserve gamepad skip/repeaters and right-stick scroll accumulator when focus moves
        // to a sibling control inside the same active host Window.
        bool stayedInActiveHost = _hostWindow is not null &&
                                  !_isHandlingHostDeactivate &&
                                  (_isHostWindowActive || _hostWindow.IsActive) &&
                                  e.NewFocus is DependencyObject next &&
                                  ReferenceEquals(Window.GetWindow(next), _hostWindow);
        if (!stayedInActiveHost)
        {
            NotifyFocusLost();
        }
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        ApplyModernImeMode();
        SyncGamepadWindowActive();
        UpdateFrameTimerState();
    }

    private void AttachHostWindow(Window? window)
    {
        if (ReferenceEquals(_hostWindow, window))
        {
            return;
        }

        DetachHostWindow();
        _hostWindow = window;
        if (_hostWindow is not null)
        {
            _hostWindow.Activated += OnHostWindowActivated;
            _hostWindow.Deactivated += OnHostWindowDeactivated;
            _isHostWindowActive = _hostWindow.IsActive;
        }
        else
        {
            _isHostWindowActive = false;
        }
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= OnHostWindowActivated;
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow = null;
        }

        _isHostWindowActive = false;
    }

    private void OnHostWindowActivated(object? sender, EventArgs e)
    {
        _isHostWindowActive = true;
        SyncGamepadWindowActive();
        UpdateFrameTimerState();
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        _isHandlingHostDeactivate = true;
        try
        {
            _isHostWindowActive = false;
            _isImeComposing = false;
            if (!IsCapturingBinding)
            {
                NotifyFocusLost();
            }

            SyncGamepadWindowActive();
            UpdateFrameTimerState();
        }
        finally
        {
            _isHandlingHostDeactivate = false;
        }
    }

    private bool IsGamepadPollingWindowActive()
    {
        if (_explicitWindowActive.HasValue)
        {
            return _explicitWindowActive.Value;
        }

        if (IsCapturingBinding)
        {
            return _isHostWindowActive || IsAnyWpfWindowActive();
        }

        if (_hostWindow is null || _isHostWindowActive)
        {
            return true;
        }

        if (!_isHandlingHostDeactivate && _hostWindow.IsActive)
        {
            _isHostWindowActive = true;
            return true;
        }

        return false;
    }

    private static bool IsAnyWpfWindowActive()
    {
        Application? app = Application.Current;
        if (app is null)
        {
            return false;
        }

        foreach (Window window in app.Windows)
        {
            if (window.IsActive)
            {
                return true;
            }
        }

        return false;
    }

    private void SyncGamepadWindowActive()
    {
        _gamepadProvider?.SetWindowActive(IsGamepadPollingWindowActive());
    }

    private void EnsureDefaultGamepadProviderIfNeeded()
    {
        if (_disposed ||
            _gamepadProvider is not null ||
            _gamepadProviderExplicitlySet ||
            !_autoEnableDefaultGamepadProvider ||
            !_inputController.Preferences.GamepadEnabled ||
            DesignerProperties.GetIsInDesignMode(this))
        {
            return;
        }

        _ = TryEnableDefaultGamepadProvider();
    }

    private void ReleaseOwnedGamepadProvider()
    {
        if (_ownsGamepadProvider && _gamepadProvider is not null)
        {
            _gamepadProvider.Dispose();
        }

        _ownsGamepadProvider = false;
    }

    private void RebuildInputController()
    {
        InputPreferences prefs = _inputController.Preferences.Clone();
        bool capturing = _inputController.IsCapturingBinding;
        string[] presets = _inputController.Osk.Presets.Count > 0 ? [.. _inputController.Osk.Presets] : [];

        IOskCandidateEngine candidateEngine = _customOskCandidateEngine
            ?? (_oskOverrideDirectories is { Length: > 0 }
                ? new EmbeddedOskCandidateEngine(_oskOverrideDirectories)
                : EmbeddedOskCandidateEngine.Shared);
        _activeOskCandidateEngine = candidateEngine;

        var session = new OskSession(candidateEngine)
        {
            NativeImeAvailable = false,
        };
        if (presets.Length > 0)
        {
            session.SetPresets(presets);
        }

        _inputController = new InteractiveInputController(prefs, HostPlatformPreset.Desktop, candidateEngine, session)
        {
            IsCapturingBinding = capturing,
        };

        if (_engine is { } engine)
        {
            SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
        }

        InvalidateVisual();
        NotifyInputStateChangedIfNeeded();
    }

    private void ResetInputControllerForEngineChange()
    {
        InvalidateTargetCache();
        _lastSubmitWasTimeout = false;
        _isFocusDrivenHover = false;
        _lastObservedEngineTextBoxText = _engine?.TextBoxText ?? string.Empty;

        _inputCommandScratch.Clear();
        _inputController.OnFocusLost(_inputCommandScratch);
        if (_engine is { } engine)
        {
            SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
        }
        else
        {
            _inputController.SyncPrompt(BuildPromptSnapshot(null), _inputCommandScratch);
        }

        ApplyModernImeMode();
        NotifyInputStateChangedIfNeeded();
    }

    private void InvalidateRenderedScene()
    {
        _lastRenderedScene = null;
        _lastRenderedSceneScrollOffset = -1;
        _lastRenderedSceneConsoleVersion = -1;
    }

    private ConsoleScene GetOrCaptureCurrentScene(EmueraEngine engine)
    {
        int currentScroll = engine.ConsoleBuffer.ScrollOffsetLines;
        long currentVersion = engine.ConsoleBuffer.VisualMutationVersion;
        if (_lastRenderedScene is { } cached &&
            _lastRenderedSceneScrollOffset == currentScroll &&
            _lastRenderedSceneConsoleVersion == currentVersion &&
            cached.Viewport == engine.Viewport)
        {
            return cached;
        }

        ConsoleScene captured = engine.ConsoleBuffer.CaptureScene(
            hoveredCbgButtonValue: _hoveredCbgButtonValue,
            hoveredButton: _hoveredButton,
            elapsedAnimationMs: engine.ElapsedAnimationMs);
        _lastRenderedScene = captured;
        _lastRenderedSceneScrollOffset = currentScroll;
        _lastRenderedSceneConsoleVersion = currentVersion;
        return captured;
    }

    private void RefreshFocusAndHoverAfterScroll(EmueraEngine engine)
    {
        if (_isSyncingScrollPrompt)
        {
            return;
        }

        _isSyncingScrollPrompt = true;
        try
        {
            if (engine.Status == EngineStepStatus.WaitingInput)
            {
                _ = SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
                if (_inputController.PointerMode == PointerControlMode.VirtualCursor && !_inputController.Osk.IsOpen)
                {
                    _isFocusDrivenHover = false;
                    UpdateHoverState(
                        engine,
                        new LogicalPoint(_inputController.VirtualCursorX, _inputController.VirtualCursorY),
                        inside: true,
                        allowInvalidate: false);
                }
                else if (!_isFocusDrivenHover)
                {
                    _pendingHoverRefresh = true;
                }
            }
            else if (!_isFocusDrivenHover && ClearHoverState())
            {
                _pendingHoverRefresh = false;
            }
        }
        finally
        {
            _isSyncingScrollPrompt = false;
        }
    }

    private void InvalidateTargetCache()
    {
        _hasTargetCache = false;
        _cachedTargets = [];
    }

    private void SyncBufferFromEngineIfExternallyMutated(EmueraEngine? engine)
    {
        if (engine is null)
        {
            return;
        }

        string engineText = engine.TextBoxText ?? string.Empty;
        if (!string.Equals(engineText, _lastObservedEngineTextBoxText, StringComparison.Ordinal))
        {
            _lastObservedEngineTextBoxText = engineText;
            if (!BufferEquals(engineText))
            {
                _inputBuffer.Clear();
                _inputBuffer.Append(engineText);
            }
        }
    }

    private bool BufferEquals(string value)
    {
        if (_inputBuffer.Length != value.Length)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (_inputBuffer[i] != value[i])
            {
                return false;
            }
        }

        return true;
    }

    private IReadOnlyList<ConsoleFocusableTarget> GetOrCollectFocusableTargets(EmueraEngine engine, InputRequest? req)
    {
        if (engine.Status != EngineStepStatus.WaitingInput ||
            req is not { Kind: InputRequestKind.IntValue or InputRequestKind.OneInt or InputRequestKind.StringValue or InputRequestKind.OneString })
        {
            return [];
        }

        LogicalViewport vp = engine.Viewport;
        var key = new TargetCacheKey(
            engine.ConsoleBuffer.VisualMutationVersion,
            engine.Graphics.GlobalMutationVersion,
            engine.Sprites.GlobalMutationVersion,
            engine.ConsoleBuffer.ScrollOffsetLines,
            vp.LogicalWidth,
            vp.LogicalHeight,
            req.GenerationId);

        if (_hasTargetCache && _targetCacheKey == key)
        {
            return _cachedTargets;
        }

        ConsoleScene scene = GetOrCaptureCurrentScene(engine);

        _cachedTargets = ConsoleButtonNavigator.CollectActiveTargets(
            engine.ConsoleBuffer,
            scene,
            engine.Graphics,
            engine.Sprites,
            filterOccluded: true);
        _targetCacheKey = key;
        _hasTargetCache = true;
        return _cachedTargets;
    }

    private InputPromptSnapshot BuildPromptSnapshot(EmueraEngine? engine)
    {
        if (engine is null)
        {
            LogicalViewport fallbackVp = _currentSnapshot?.Viewport ?? LogicalViewport.Default;
            return new InputPromptSnapshot(
                EngineStepStatus.Completed,
                PendingRequest: null,
                IsButtonOnly: false,
                Targets: [],
                CurrentInputBuffer: _inputBuffer.ToString(),
                ViewportWidth: fallbackVp.LogicalWidth,
                ViewportHeight: fallbackVp.LogicalHeight);
        }

        SyncBufferFromEngineIfExternallyMutated(engine);
        InputRequest? req = engine.PendingInputRequest;
        LogicalViewport vp = engine.Viewport;
        IReadOnlyList<ConsoleFocusableTarget> targets = GetOrCollectFocusableTargets(engine, req);

        return new InputPromptSnapshot(
            engine.Status,
            req,
            IsButtonOnly: req is { IsButtonOnly: true },
            Targets: targets,
            CurrentInputBuffer: _inputBuffer.ToString(),
            ViewportWidth: vp.LogicalWidth,
            ViewportHeight: vp.LogicalHeight);
    }

    private bool SyncInputControllerPrompt(EmueraEngine engine, bool allowPaintInvalidation, bool consumeTimeoutFlag = false)
    {
        bool isTimeoutRefresh = consumeTimeoutFlag && _lastSubmitWasTimeout;
        InputPromptSnapshot prompt = BuildPromptSnapshot(engine);
        if (consumeTimeoutFlag && prompt.IsValueInputPrompt)
        {
            _lastSubmitWasTimeout = false;
        }

        _inputCommandScratch.Clear();
        _inputController.SyncPrompt(prompt, _inputCommandScratch, isTimeoutRefresh: isTimeoutRefresh);

        bool needsRepaint = false;
        if (_inputCommandScratch.Count > 0)
        {
            ExecuteInputCommands(_inputCommandScratch, allowPump: false, out needsRepaint);
        }

        ApplyModernImeMode();
        NotifyInputStateChangedIfNeeded();

        if (allowPaintInvalidation && needsRepaint)
        {
            InvalidateVisual();
        }

        return needsRepaint;
    }

    private long ComputeDesiredGamepadTimerIntervalMs()
    {
        if (_disposed || _gamepadProvider is null || !IsGamepadPollingWindowActive())
        {
            return 0L;
        }

        long activeMs = Math.Max(4L, (long)Math.Round(_activeFrameInterval.TotalMilliseconds));
        if (IsCapturingBinding)
        {
            return _gamepadProvider.IsConnected ? activeMs : IdleGamepadProbeIntervalMs;
        }

        if (!_loopRequested || !_inputController.Preferences.GamepadEnabled)
        {
            return 0L;
        }

        return _gamepadProvider.IsConnected ? activeMs : IdleGamepadProbeIntervalMs;
    }

    private bool PollGamepadSlice(bool allowPump)
    {
        if (_disposed || _gamepadProvider is not { } provider)
        {
            return false;
        }

        bool capturing = IsCapturingBinding;
        if (!capturing && !_inputController.Preferences.GamepadEnabled)
        {
            return false;
        }

        bool windowActive = IsGamepadPollingWindowActive();
        provider.SetWindowActive(windowActive);

        long nowTs = Stopwatch.GetTimestamp();
        double fallbackMs = Math.Max(4.0, _activeFrameInterval.TotalMilliseconds);
        double deltaMs = _lastGamepadPollTimestamp > 0
            ? Math.Clamp((nowTs - _lastGamepadPollTimestamp) * 1000.0 / Stopwatch.Frequency, 0.0, MaxGamepadDeltaMs)
            : fallbackMs;
        _lastGamepadPollTimestamp = nowTs;

        if (!windowActive)
        {
            ResetGamepadCaptureState();
            return false;
        }

        bool polled = provider.TryPoll(out GamepadStateSnapshot snapshot);
        if (!polled)
        {
            snapshot = GamepadStateSnapshot.Neutral;
        }

        if (capturing)
        {
            _inputCommandScratch.Clear();
            _inputController.PollGamepad(snapshot, deltaMs, BuildPromptSnapshot(_engine), _inputCommandScratch);
            ExecuteInputCommands(_inputCommandScratch, allowPump: false, out _);
            ProcessGamepadBindingCapture(snapshot);
            NotifyInputStateChangedIfNeeded();
            return false;
        }

        OskVisualStateSnapshot oskBefore = CaptureOskVisualState();
        InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);

        _inputCommandScratch.Clear();
        _inputController.PollGamepad(snapshot, deltaMs, prompt, _inputCommandScratch);

        bool needsRepaint = false;
        if (_inputCommandScratch.Count > 0)
        {
            ExecuteInputCommands(_inputCommandScratch, allowPump: allowPump, out needsRepaint);
        }

        if (CaptureOskVisualState() != oskBefore)
        {
            needsRepaint = true;
        }

        NotifyInputStateChangedIfNeeded();
        return needsRepaint;
    }

    private void ProcessGamepadBindingCapture(GamepadStateSnapshot snapshot)
    {
        if (!snapshot.IsConnected)
        {
            ResetGamepadCaptureState();
            return;
        }

        uint mask = snapshot.ButtonsMask & 0xFFFFu;
        if (!_captureSeeded)
        {
            _captureSeeded = true;
            _capturePrevMask = mask;
            _captureFirstButton = null;
            _captureChordEmitted = false;
            return;
        }

        uint pressed = mask & ~_capturePrevMask;
        _capturePrevMask = mask;

        if (_captureChordEmitted)
        {
            if (mask == 0u)
            {
                _captureChordEmitted = false;
                _captureFirstButton = null;
            }

            return;
        }

        if (pressed != 0u)
        {
            int firstBit = BitOperations.TrailingZeroCount(pressed);
            if (firstBit < 16)
            {
                var pressedBtn = (GamepadButton)firstBit;
                if (_captureFirstButton is null)
                {
                    uint remaining = pressed & ~(1u << firstBit);
                    if (remaining != 0u)
                    {
                        int secondBit = BitOperations.TrailingZeroCount(remaining);
                        if (secondBit < 16)
                        {
                            _captureChordEmitted = true;
                            GamepadBindingCaptured?.Invoke(this, new GamepadBinding((GamepadButton)secondBit, pressedBtn));
                            return;
                        }
                    }

                    _captureFirstButton = pressedBtn;
                }
                else if (pressedBtn != _captureFirstButton.Value)
                {
                    GamepadButton mod = _captureFirstButton.Value;
                    _captureChordEmitted = true;
                    _captureFirstButton = null;
                    GamepadBindingCaptured?.Invoke(this, new GamepadBinding(pressedBtn, mod));
                    return;
                }
            }
        }

        if (_captureFirstButton is { } pending && (mask & GamepadStateSnapshot.ButtonBit(pending)) == 0u)
        {
            _captureFirstButton = null;
            GamepadBindingCaptured?.Invoke(this, new GamepadBinding(pending));
        }
    }

    private void ResetGamepadCaptureState()
    {
        _captureSeeded = false;
        _capturePrevMask = 0u;
        _captureFirstButton = null;
        _captureChordEmitted = false;
    }

    private bool ShouldUseFocusVisuals() =>
        _inputController.Preferences.KeyboardMode == KeyboardInputMode.Modern ||
        _inputController.LastInputDevice == LastInputDevice.Gamepad;

    private bool ShouldShowFocusOutline() =>
        _inputController.Preferences.ShowFocusOutline &&
        ShouldUseFocusVisuals() &&
        !_inputController.Osk.IsOpen &&
        _inputController.PointerMode == PointerControlMode.Focus &&
        _inputController.SceneFocus.Kind == SceneFocusKind.ConsoleButton &&
        _inputController.SceneFocus.Target is { IsVisible: true };

    private bool ShouldShowSoftwareCursor() => _inputController.Preferences.PointerCursor switch
    {
        PointerCursorMode.Never => false,
        PointerCursorMode.Always => _engine is not null,
        PointerCursorMode.VirtualOnly => _inputController.PointerMode == PointerControlMode.VirtualCursor,
        _ => _inputController.PointerMode == PointerControlMode.VirtualCursor &&
             _inputController.LastInputDevice == LastInputDevice.Gamepad,
    };

    private bool ExecuteInputCommands(List<InputCommand> commands, bool allowPump, out bool needsRepaint)
    {
        needsRepaint = false;
        bool anyHandled = false;
        if (commands.Count == 0)
        {
            return false;
        }

        InputCommand[] batch = commands.ToArray();
        commands.Clear();

        bool wakeEngineForSkip = false;
        bool scrollChangedInBatch = false;

        for (int i = 0; i < batch.Length; i++)
        {
            InputCommand cmd = batch[i];
            switch (cmd.Kind)
            {
                case InputCommandKind.None:
                    break;

                case InputCommandKind.MoveFocus:
                    anyHandled = true;
                    if (_engine is { } moveEng &&
                        ShouldUseFocusVisuals() &&
                        _inputController.SceneFocus is { Kind: SceneFocusKind.ConsoleButton, Target: { } currentTarget } &&
                        ApplyFocusTargetToHover(moveEng, currentTarget))
                    {
                        needsRepaint = true;
                    }

                    break;

                case InputCommandKind.FocusChanged:
                    anyHandled = true;
                    if (_engine is { } focusEng)
                    {
                        if (ShouldUseFocusVisuals() &&
                            cmd.FocusState is { Kind: SceneFocusKind.ConsoleButton, Target: { } target })
                        {
                            _ = ApplyFocusTargetToHover(focusEng, target);
                            needsRepaint = true;
                        }
                        else if (_isFocusDrivenHover)
                        {
                            _isFocusDrivenHover = false;
                            if (ClearHoverState())
                            {
                                needsRepaint = true;
                            }
                        }
                        else if (ShouldUseFocusVisuals())
                        {
                            needsRepaint = true;
                        }
                    }

                    ApplyModernImeMode();
                    break;

                case InputCommandKind.ActivateFocusedButton:
                    anyHandled = true;
                    if (cmd.Target is { } activeTarget && _engine is { } actEng && AutoSubmitEngineInput &&
                        TryActivateFocusedTarget(actEng, activeTarget, allowPump, forceRefreshTarget: scrollChangedInBatch))
                    {
                        needsRepaint = true;
                    }

                    break;

                case InputCommandKind.SubmitInputBuffer:
                    anyHandled = true;
                    if (HostActionRequested is { } submitHandler)
                    {
                        submitHandler.Invoke(this, cmd);
                    }
                    else
                    {
                        string text = _inputBuffer.ToString();
                        _inputBuffer.Clear();
                        SyncEngineTextBoxFromBuffer();
                        if (AutoSubmitEngineInput)
                        {
                            SubmitLineInput(text);
                        }
                    }

                    needsRepaint = true;
                    break;

                case InputCommandKind.ClickLogicalPoint:
                    anyHandled = true;
                    if (_engine is { } clickEng && AutoSubmitEngineInput)
                    {
                        LogicalViewport vp = clickEng.Viewport;
                        bool inside = cmd.LogicalX >= 0f && cmd.LogicalX < vp.LogicalWidth &&
                                      cmd.LogicalY >= 0f && cmd.LogicalY < vp.LogicalHeight;
                        MouseButton btn = cmd.BoolValue ? MouseButton.Right : MouseButton.Left;
                        if (TrySubmitPointerToEngine(clickEng, new LogicalPoint(cmd.LogicalX, cmd.LogicalY), inside, btn, allowPump))
                        {
                            needsRepaint = true;
                        }
                    }

                    break;

                case InputCommandKind.AdvanceWait:
                    anyHandled = true;
                    if (_engine is { } waitEng && AutoSubmitEngineInput && TryAdvanceWaitingPrompt(waitEng, allowPump))
                    {
                        needsRepaint = true;
                    }

                    break;

                case InputCommandKind.SetMessageSkip:
                    anyHandled = true;
                    if (_engine is { } skipEng)
                    {
                        skipEng.IsMouseSkip = cmd.BoolValue;
                        if (cmd.BoolValue)
                        {
                            wakeEngineForSkip = true;
                        }
                    }

                    break;

                case InputCommandKind.Scroll:
                {
                    anyHandled = true;
                    int prevScroll = ScrollbackOffset;
                    ScrollBy(cmd.IntValue);
                    if (ScrollbackOffset != prevScroll)
                    {
                        scrollChangedInBatch = true;
                        needsRepaint = true;
                    }

                    break;
                }

                case InputCommandKind.SetScrollOffset:
                {
                    anyHandled = true;
                    int prevScroll = ScrollbackOffset;
                    ScrollbackOffset = cmd.IntValue;
                    if (ScrollbackOffset != prevScroll)
                    {
                        scrollChangedInBatch = true;
                        needsRepaint = true;
                    }

                    break;
                }

                case InputCommandKind.ScrollToBottom:
                {
                    anyHandled = true;
                    int prevScroll = ScrollbackOffset;
                    ScrollToBottom();
                    if (ScrollbackOffset != prevScroll)
                    {
                        scrollChangedInBatch = true;
                        needsRepaint = true;
                    }

                    break;
                }

                case InputCommandKind.Undo:
                    anyHandled = true;
                    if (HostActionRequested is { } undoHandler)
                    {
                        undoHandler.Invoke(this, cmd);
                    }
                    else
                    {
                        TryUndoEngine();
                    }

                    break;

                case InputCommandKind.SaveState:
                case InputCommandKind.LoadState:
                case InputCommandKind.SaveSlotPrev:
                case InputCommandKind.SaveSlotNext:
                case InputCommandKind.ToggleFullscreen:
                case InputCommandKind.OpenNativeIme:
                    if (HostActionRequested is { } hostHandler)
                    {
                        anyHandled = true;
                        hostHandler.Invoke(this, cmd);
                    }

                    break;

                case InputCommandKind.OpenOsk:
                case InputCommandKind.CloseOsk:
                    anyHandled = true;
                    needsRepaint = true;
                    break;

                case InputCommandKind.FocusTextInput:
                    anyHandled = true;
                    ApplyModernImeMode();
                    HostActionRequested?.Invoke(this, cmd);
                    break;

                case InputCommandKind.ClearInput:
                    anyHandled = true;
                    _inputBuffer.Clear();
                    SyncEngineTextBoxFromBuffer();
                    HostActionRequested?.Invoke(this, cmd);
                    if (_inputController.Osk.IsOpen)
                    {
                        needsRepaint = true;
                    }

                    break;

                case InputCommandKind.BackspaceInput:
                    anyHandled = true;
                    RemoveLastInputChar();
                    SyncEngineTextBoxFromBuffer();
                    HostActionRequested?.Invoke(this, cmd);
                    if (_inputController.Osk.IsOpen)
                    {
                        needsRepaint = true;
                    }

                    break;

                case InputCommandKind.SetInputText:
                    anyHandled = true;
                    _inputBuffer.Clear();
                    if (!string.IsNullOrEmpty(cmd.Text))
                    {
                        _inputBuffer.Append(cmd.Text);
                    }

                    SyncEngineTextBoxFromBuffer();
                    HostActionRequested?.Invoke(this, cmd);
                    if (_inputController.Osk.IsOpen)
                    {
                        needsRepaint = true;
                    }

                    break;

                case InputCommandKind.AppendInputText:
                    anyHandled = true;
                    if (!string.IsNullOrEmpty(cmd.Text))
                    {
                        if (cmd.BoolValue && AutoSubmitEngineInput && _engine is { Status: EngineStepStatus.WaitingInput })
                        {
                            bool submitted = cmd.Text.Length == 1
                                ? TrySubmitImmediateChar(cmd.Text[0])
                                : SubmitLineInput(cmd.Text);
                            if (submitted)
                            {
                                _inputBuffer.Clear();
                                SyncEngineTextBoxFromBuffer();
                                HostActionRequested?.Invoke(this, InputCommand.ClearInput());
                                needsRepaint = true;
                                break;
                            }
                        }

                        _inputBuffer.Append(cmd.Text);
                        SyncEngineTextBoxFromBuffer();
                        HostActionRequested?.Invoke(this, cmd);
                        if (_inputController.Osk.IsOpen)
                        {
                            needsRepaint = true;
                        }
                    }

                    break;

                case InputCommandKind.ToggleFocusCursorMode:
                    anyHandled = true;
                    needsRepaint = true;
                    if (_engine is { } modeEng)
                    {
                        if (cmd.PointerMode == PointerControlMode.VirtualCursor)
                        {
                            _isFocusDrivenHover = false;
                            UpdateHoverState(modeEng, new LogicalPoint(_inputController.VirtualCursorX, _inputController.VirtualCursorY), inside: true);
                        }
                        else if (ShouldUseFocusVisuals() &&
                                 _inputController.SceneFocus is { Kind: SceneFocusKind.ConsoleButton, Target: { } focusTarget })
                        {
                            ApplyFocusTargetToHover(modeEng, focusTarget);
                        }
                    }

                    break;

                case InputCommandKind.MoveVirtualCursor:
                    anyHandled = true;
                    needsRepaint = true;
                    break;

                case InputCommandKind.HoverLogicalPoint:
                    if (!_suppressHoverCommandCallback && _engine is { } hoverEng)
                    {
                        _isFocusDrivenHover = false;
                        UpdateHoverState(hoverEng, new LogicalPoint(cmd.LogicalX, cmd.LogicalY), cmd.BoolValue);
                    }

                    break;
            }
        }

        if (wakeEngineForSkip && allowPump && !_isTicking)
        {
            PumpEngineSlice(fromUserInput: true);
        }

        return anyHandled;
    }

    private bool TryActivateFocusedTarget(
        EmueraEngine engine,
        ConsoleFocusableTarget target,
        bool allowPump,
        bool forceRefreshTarget = false)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        ConsoleFocusableTarget resolvedTarget = target;
        if (forceRefreshTarget || !target.IsVisible)
        {
            IReadOnlyList<ConsoleFocusableTarget> freshTargets = GetOrCollectFocusableTargets(engine, req);
            ConsoleFocusableTarget? liveMatch = null;
            for (int i = 0; i < freshTargets.Count; i++)
            {
                ConsoleFocusableTarget candidate = freshTargets[i];
                if (candidate.Matches(target))
                {
                    liveMatch = candidate;
                    if (candidate.IsVisible)
                    {
                        break;
                    }
                }
            }

            if (liveMatch is not null)
            {
                resolvedTarget = liveMatch;
            }
        }

        ConsoleScene scene = GetOrCaptureCurrentScene(engine);

        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
            scene,
            resolvedTarget.ActivationPoint.X,
            resolvedTarget.ActivationPoint.Y,
            engine.Graphics,
            engine.Sprites);
        InputHitTestSlots hitSlots = hit.ToInputHitTestSlots(mouseButton: InputHitTestSlots.MouseButtonLeft);

        InputResponse? response = null;
        if (resolvedTarget.Kind == FocusableTargetKind.HtmlButton && resolvedTarget.HtmlButton is { } htmlBtn)
        {
            response = htmlBtn.IsInteger
                ? new InputResponse(req.GenerationId, IntValue: htmlBtn.IntValue, StringValue: htmlBtn.StringValue, HitTest: hitSlots)
                : new InputResponse(req.GenerationId, StringValue: htmlBtn.StringValue, HitTest: hitSlots);
        }
        else if (resolvedTarget.Kind == FocusableTargetKind.CbgButton && resolvedTarget.CbgButton is { } cbgBtn)
        {
            response = new InputResponse(req.GenerationId, IntValue: cbgBtn.ButtonValue, HitTest: hitSlots);
        }

        if (response is null)
        {
            return TrySubmitPointerToEngine(engine, resolvedTarget.ActivationPoint, inside: true, MouseButton.Left, allowPump);
        }

        engine.SubmitInput(response);
        bool accepted = engine.Status != EngineStepStatus.WaitingInput ||
                        engine.PendingInputRequest?.GenerationId != req.GenerationId;
        if (!accepted)
        {
            return false;
        }

        OnUserInputAccepted(allowPump);
        return true;
    }

    private bool TryAdvanceWaitingPrompt(EmueraEngine engine, bool allowPump)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return false;
        }

        if (req.Kind == InputRequestKind.AnyKey ||
            (req.Kind == InputRequestKind.TimedWait && req.CanSkipWithMessageSkip))
        {
            engine.SubmitInput(new InputResponse(
                req.GenerationId,
                IsTimeout: req.Kind == InputRequestKind.TimedWait));
            OnUserInputAccepted(allowPump);
            return true;
        }

        if (req.Kind == InputRequestKind.MouseClick)
        {
            LogicalViewport vp = engine.Viewport;
            bool inside = _inputController.VirtualCursorX >= 0f && _inputController.VirtualCursorX < vp.LogicalWidth &&
                          _inputController.VirtualCursorY >= 0f && _inputController.VirtualCursorY < vp.LogicalHeight;
            return TrySubmitPointerToEngine(
                engine,
                new LogicalPoint(_inputController.VirtualCursorX, _inputController.VirtualCursorY),
                inside,
                MouseButton.Left,
                allowPump);
        }

        return false;
    }

    private void OnUserInputAccepted(bool allowPump)
    {
        _lastSubmitWasTimeout = false;
        _inputController.NotifyInputSubmitted();
        InvalidateTargetCache();
        _isFocusDrivenHover = false;
        ClearHoverState();
        ScrollToBottom();
        if (allowPump && !_isTicking)
        {
            PumpEngineSlice(fromUserInput: true);
        }
    }

    private bool ApplyFocusTargetToHover(EmueraEngine engine, ConsoleFocusableTarget target)
    {
        _isFocusDrivenHover = true;
        if (!target.IsVisible)
        {
            return ClearHoverState();
        }

        HtmlButtonContext? nextBtn = target.Kind == FocusableTargetKind.HtmlButton ? target.HtmlButton : null;
        int? nextCbg = target.CbgButtonValue;
        string? nextTooltip = target.TooltipText;

        bool buttonChanged = !ReferenceEquals(_hoveredButton, nextBtn) || _hoveredCbgButtonValue != nextCbg;
        bool tooltipTextChanged = !string.Equals(engine.ConsoleBuffer.Tooltip.ActiveText, nextTooltip, StringComparison.Ordinal);
        bool tooltipAnchorChanged = !string.IsNullOrEmpty(nextTooltip) &&
                                    (MathF.Abs(engine.ConsoleBuffer.Tooltip.AnchorX - target.ActivationPoint.X) >= 0.5f ||
                                     MathF.Abs(engine.ConsoleBuffer.Tooltip.AnchorY - target.ActivationPoint.Y) >= 0.5f);

        _hoveredButton = nextBtn;
        _hoveredCbgButtonValue = nextCbg;

        engine.HoveredButtonValue = nextBtn is not null
            ? nextBtn.StringValue
            : nextCbg.HasValue
                ? nextCbg.Value.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

        if (tooltipTextChanged || tooltipAnchorChanged)
        {
            engine.ConsoleBuffer.Tooltip = engine.ConsoleBuffer.Tooltip with
            {
                ActiveText = nextTooltip,
                AnchorX = target.ActivationPoint.X,
                AnchorY = target.ActivationPoint.Y,
            };
        }

        return buttonChanged || tooltipTextChanged || tooltipAnchorChanged;
    }

    private void RemoveLastInputChar()
    {
        if (_inputBuffer.Length == 0)
        {
            return;
        }

        if (_inputBuffer.Length >= 2 &&
            char.IsLowSurrogate(_inputBuffer[^1]) &&
            char.IsHighSurrogate(_inputBuffer[^2]))
        {
            _inputBuffer.Length -= 2;
        }
        else
        {
            _inputBuffer.Length -= 1;
        }
    }

    private void SyncEngineTextBoxFromBuffer()
    {
        if (_engine is not null)
        {
            string text = _inputBuffer.ToString();
            _engine.TextBoxText = text;
            _lastObservedEngineTextBoxText = text;
        }
    }

    private void ApplyModernImeMode()
    {
        if (_inputController.Preferences.KeyboardMode != KeyboardInputMode.Modern)
        {
            return;
        }

        if (_inputController.SceneFocus.Kind == SceneFocusKind.ConsoleButton || _inputController.Osk.IsOpen)
        {
            if (InputMethod.GetIsInputMethodEnabled(this))
            {
                InputMethod.SetIsInputMethodEnabled(this, false);
                _managedImeMode = true;
            }
        }
        else if (_inputController.SceneFocus.Kind == SceneFocusKind.InputBox)
        {
            bool numeric = _engine?.PendingInputRequest is { Kind: InputRequestKind.IntValue or InputRequestKind.OneInt };
            bool desired = !numeric;
            if (InputMethod.GetIsInputMethodEnabled(this) != desired)
            {
                InputMethod.SetIsInputMethodEnabled(this, desired);
                _managedImeMode = true;
            }
        }
    }

    private SKTypeface ResolveOverlayTypeface(EmueraEngine? engine)
    {
        if (engine is null)
        {
            return SKTypeface.Default;
        }

        bool preferJapanese = _inputController.Osk.ActiveTab is OskTab.Hiragana or OskTab.Katakana;
        int primarySample = preferJapanese ? 'あ' : '拼';
        int secondarySample = preferJapanese ? '拼' : 'あ';

        return engine.Fonts.ResolveCharacterFallback(primarySample)
            ?? engine.Fonts.ResolveCharacterFallback(secondarySample)
            ?? engine.Fonts.ResolveTypeface(engine.Options.FontName);
    }

    private static string? FormatOskPromptHint(InputRequest? req) => req?.Kind switch
    {
        InputRequestKind.IntValue => "INPUT",
        InputRequestKind.OneInt => "ONEINPUT",
        InputRequestKind.StringValue => "INPUTS",
        InputRequestKind.OneString => "ONEINPUTS",
        _ => null,
    };

    private void RenderInputOverlays(SKCanvas canvas, int surfaceWidth, int surfaceHeight, LogicalViewport viewport, EmueraEngine? engine)
    {
        bool showFocus = ShouldShowFocusOutline();
        int scrollOffset = engine?.ConsoleBuffer.ScrollOffsetLines ?? _scrollbackOffset;
        bool showScroll = _showScrollBadge && scrollOffset > 0;
        bool showOsk = _inputController.Osk.IsOpen;
        bool showCursor = ShouldShowSoftwareCursor();

        if (!showFocus && !showScroll && !showOsk && !showCursor)
        {
            return;
        }

        LetterboxRect box = ViewportTransform.ComputeLetterbox(
            viewport.LogicalWidth,
            viewport.LogicalHeight,
            surfaceWidth,
            surfaceHeight);
        if (box.Scale <= 0f)
        {
            return;
        }

        SKTypeface? uiTypeface = (showScroll || showOsk) ? ResolveOverlayTypeface(engine) : null;

        canvas.Save();
        try
        {
            canvas.Translate(box.OffsetX, box.OffsetY);
            canvas.Scale(box.Scale, box.Scale);
            canvas.ClipRect(new SKRect(0f, 0f, viewport.LogicalWidth, viewport.LogicalHeight));

            if (showFocus && _inputController.SceneFocus.Target is { IsVisible: true } focusTarget)
            {
                InputOverlayRenderer.DrawFocusOutline(canvas, focusTarget.EffectiveDrawBounds);
            }

            if (showScroll)
            {
                InputOverlayRenderer.DrawScrollBadge(canvas, viewport.LogicalWidth, scrollOffset, uiTypeface);
            }

            if (showOsk)
            {
                SyncBufferFromEngineIfExternallyMutated(engine);
                SkiaOnScreenKeyboardRenderer.Render(
                    canvas,
                    _inputController.Osk,
                    viewport.LogicalWidth,
                    viewport.LogicalHeight,
                    _inputBuffer.ToString(),
                    FormatOskPromptHint(engine?.PendingInputRequest),
                    uiTypeface);
            }

            if (showCursor)
            {
                bool interactive = _hoveredButton is not null || _hoveredCbgButtonValue.HasValue;
                if (showOsk)
                {
                    OskHitResult oskHit = SkiaOnScreenKeyboardRenderer.HitTest(
                        _inputController.Osk,
                        _inputController.VirtualCursorX,
                        _inputController.VirtualCursorY,
                        viewport.LogicalWidth,
                        viewport.LogicalHeight,
                        uiTypeface);
                    interactive = oskHit.Kind is OskHitKind.Tab or OskHitKind.Candidate or OskHitKind.CandidatePrevPage or OskHitKind.CandidateNextPage or OskHitKind.Key;
                }

                InputOverlayRenderer.DrawSoftwareCursor(
                    canvas,
                    _inputController.VirtualCursorX,
                    _inputController.VirtualCursorY,
                    interactive);
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private bool TryHandleOskMouseMove(LogicalPoint pt, bool inside)
    {
        if (!_inputController.Osk.IsOpen)
        {
            return false;
        }

        LogicalViewport vp = _engine?.Viewport ?? _currentSnapshot?.Viewport ?? LogicalViewport.Default;
        if (!inside || !SkiaOnScreenKeyboardRenderer.ContainsPoint(_inputController.Osk, pt.X, pt.Y, vp.LogicalWidth, vp.LogicalHeight))
        {
            return false;
        }

        bool repaint = ClearHoverState();
        SKTypeface uiTypeface = ResolveOverlayTypeface(_engine);
        OskHitResult hit = SkiaOnScreenKeyboardRenderer.HitTest(_inputController.Osk, pt.X, pt.Y, vp.LogicalWidth, vp.LogicalHeight, uiTypeface);
        bool interactive = hit.Kind is OskHitKind.Tab or OskHitKind.Candidate or OskHitKind.CandidatePrevPage or OskHitKind.CandidateNextPage or OskHitKind.Key;
        Cursor = interactive ? Cursors.Hand : null;

        NotifyControllerPointerMove(pt, inside: true);
        if (repaint)
        {
            InvalidateVisual();
        }

        return true;
    }

    private void NotifyControllerPointerMove(LogicalPoint pt, bool inside)
    {
        bool hadSoftwareCursor = ShouldShowSoftwareCursor();
        ConsoleFocusableTarget? prevTarget = _inputController.SceneFocus.Target;

        _inputCommandScratch.Clear();
        _inputController.HandlePointerMove(pt.X, pt.Y, inside, BuildPromptSnapshot(_engine), _inputCommandScratch);

        _suppressHoverCommandCallback = true;
        try
        {
            ExecuteInputCommands(_inputCommandScratch, allowPump: false, out bool needsRepaint);
            if (needsRepaint || hadSoftwareCursor != ShouldShowSoftwareCursor() || !ReferenceEquals(prevTarget, _inputController.SceneFocus.Target))
            {
                InvalidateVisual();
            }
        }
        finally
        {
            _suppressHoverCommandCallback = false;
        }

        NotifyInputStateChangedIfNeeded();
    }

    private bool TryHandleOskMouseDown(LogicalPoint pt, bool inside, MouseButton button)
    {
        if (!_inputController.Osk.IsOpen)
        {
            return false;
        }

        if (button == MouseButton.Right)
        {
            InputPromptSnapshot prompt = BuildPromptSnapshot(_engine);
            _inputCommandScratch.Clear();
            _inputController.HandlePointerClickGameArea(pt.X, pt.Y, isRightClick: true, prompt, _inputCommandScratch);
            ExecuteInputCommands(_inputCommandScratch, allowPump: false, out _);
            InvalidateVisual();
            NotifyInputStateChangedIfNeeded();
            return true;
        }

        if (button != MouseButton.Left)
        {
            return false;
        }

        LogicalViewport vp = _engine?.Viewport ?? _currentSnapshot?.Viewport ?? LogicalViewport.Default;
        if (!inside || !SkiaOnScreenKeyboardRenderer.ContainsPoint(_inputController.Osk, pt.X, pt.Y, vp.LogicalWidth, vp.LogicalHeight))
        {
            _inputController.Osk.Close(clearComposition: true);
            NotifyControllerPointerMove(pt, inside);
            InvalidateVisual();
            NotifyInputStateChangedIfNeeded();
            return false;
        }

        // Direct OSK click always works even when UseVirtualKeyboardWhenUsingMouse == false.
        NotifyControllerPointerMove(pt, inside: true);
        SKTypeface uiTypeface = ResolveOverlayTypeface(_engine);
        InputPromptSnapshot currentPrompt = BuildPromptSnapshot(_engine);
        OskAction action = SkiaOnScreenKeyboardRenderer.HandlePointerClick(
            _inputController.Osk,
            pt.X,
            pt.Y,
            vp.LogicalWidth,
            vp.LogicalHeight,
            uiTypeface);

        _inputCommandScratch.Clear();
        _inputController.ApplyOskAction(action, currentPrompt, _inputCommandScratch);
        ExecuteInputCommands(_inputCommandScratch, allowPump: !_isTicking, out _);
        InvalidateVisual();
        NotifyInputStateChangedIfNeeded();
        return true;
    }

    private InputUiStateSnapshot CaptureInputUiState() => new(
        _inputController.SceneFocus.Kind,
        _inputController.LastInputDevice,
        _inputController.Osk.IsOpen,
        _inputController.PointerMode,
        ActiveBadgeText,
        _gamepadProvider?.IsConnected == true);

    private OskVisualStateSnapshot CaptureOskVisualState()
    {
        OskSession osk = _inputController.Osk;
        return new OskVisualStateSnapshot(
            osk.IsOpen,
            osk.ActiveTab,
            osk.Row,
            osk.Col,
            osk.InCandidateBar,
            osk.CandidateIndex,
            osk.CandidatePage,
            osk.DisplayComposition,
            osk.RomajiMode,
            osk.KanaVoicing,
            osk.PresetPage);
    }

    private void NotifyInputStateChangedIfNeeded()
    {
        InputUiStateSnapshot current = CaptureInputUiState();
        if (current != _lastNotifiedUiState)
        {
            _lastNotifiedUiState = current;
            InputStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void DisposeInteractiveInput()
    {
        _isImeComposing = false;
        Loaded -= OnLoaded;
        TextCompositionManager.RemovePreviewTextInputStartHandler(this, OnPreviewTextInputStart);
        TextCompositionManager.RemovePreviewTextInputUpdateHandler(this, OnPreviewTextInputUpdate);
        TextCompositionManager.RemovePreviewTextInputHandler(this, OnPreviewTextInputCompleted);
        DetachHostWindow();

        _inputCommandScratch.Clear();
        _inputController.OnFocusLost(_inputCommandScratch);
        if (_engine is not null && _engine.IsMouseSkip)
        {
            _engine.IsMouseSkip = false;
        }

        ReleaseOwnedGamepadProvider();
        _gamepadProvider = null;
    }
}
