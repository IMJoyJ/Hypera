using System.Globalization;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Web.UI.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    private IDisposable? _playActiveScope;
    private bool _lazyOskSubscribed;
    private InputPreferences _inputPreferences = new();
    private EffectiveInputBindings? _effectiveBindings;
    private OskSession? _oskSession;
    private OskTab _lastTextOskTab = OskTab.Lower;

    private ElementReference _focusRingRef;
    private ElementReference _cursorRef;

    private bool _inputJsAttached;
    private bool _inputJsConfigDirty;
    private bool _lastBoundHasStage;
    private bool _lastBoundHasInput;
    private InputRequestKind? _lastBoundPendingKind;
    private bool _lastBoundFullscreen;

    private string _sceneFocusKind = "None";
    private string _lastInputDevice = "KeyboardMouse";
    private string _pointerMode = "Focus";
    private bool _lastAnnouncedShowNavBadge;
    private bool _lastAnnouncedShowInputBoxBadge;
    private bool _lastAnnouncedGamepadDeviceActive;
    private bool _lastSubmitWasTimeout;
    private bool _userSubmittedSinceLastPrompt;
    private bool _messageSkipActive;

    // Cache keys to guarantee FocusableTargets is serialized ONLY when FrameSequence/buttonGen/scroll/session changes.
    private Guid _lastPushedTargetSessionId;
    private long _lastPushedTargetFrameSeq = -1;
    private long _lastPushedTargetButtonGen = -1;
    private int _lastPushedTargetScrollOffset = -1;
    private long _lastPushedStateInputGen = long.MinValue;
    private EngineStepStatus _lastPushedStateStatus = (EngineStepStatus)255;
    private bool _lastPushedStateOskOpen;
    private bool _lastPushedStateIsButtonOnly;
    private bool _lastPushedStateMouseExtended;
    private bool _lastPushedStateCanSkipWithMessageSkip;
    private bool _lastPushedStateCanUndo;
    private bool _lastPushedStateFullscreen;
    private int _lastPushedStateMaxScroll = -1;

    private bool IsValueInputPromptActive =>
        _renderState is { Summary.EngineStatus: EngineStepStatus.WaitingInput, PendingInput.Kind: InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString };

    private bool IsCurrentInputButtonOnly =>
        _renderState is { IsButtonOnlyInput: true };

    private bool IsOskOpen => _oskSession is { IsOpen: true };

    private bool ShouldShowInputModeBadges =>
        _inputPreferences.KeyboardMode == KeyboardInputMode.Modern
        || string.Equals(_lastInputDevice, "Gamepad", StringComparison.Ordinal);

    private bool IsGamepadDeviceActive =>
        string.Equals(_lastInputDevice, "Gamepad", StringComparison.Ordinal);

    private bool ShowNavBadge =>
        IsValueInputPromptActive
        && ShouldShowInputModeBadges
        && string.Equals(_sceneFocusKind, "ConsoleButton", StringComparison.Ordinal);

    private bool ShowInputBoxBadge =>
        IsValueInputPromptActive
        && !IsCurrentInputButtonOnly
        && ShouldShowInputModeBadges
        && string.Equals(_sceneFocusKind, "InputBox", StringComparison.Ordinal);

    private string ResolveActionHotkeyLabel(GameAction action, string fallback) =>
        _effectiveBindings?.GetPrimaryKeyboardDisplayLabel(action) ?? fallback;

    private async Task InitializeUnifiedInputAsync()
    {
        _playActiveScope ??= PlaySessionTracker.BeginPlaySession();
        _oskSession ??= new OskSession(OskCandidateEngine)
        {
            NativeImeAvailable = false,
            CandidatePageSize = 8,
        };
        if (!_lazyOskSubscribed && OskCandidateEngine is ILazyOskCandidateEngine lazyOsk)
        {
            lazyOsk.DictionaryLoaded += OnLazyOskDictionaryLoaded;
            _lazyOskSubscribed = true;
        }

        _lastTextOskTab = SelectDefaultTextOskTab(Ui.UiLanguage);

        if (Ui.IsAuthenticated && Ui.CurrentUser is { } user)
        {
            try
            {
                _inputPreferences = (await AuthService.GetInputPreferencesAsync(user.Id)).Clone().Normalize();
            }
            catch
            {
                _inputPreferences = new InputPreferences();
            }
        }
        else
        {
            _inputPreferences = new InputPreferences();
        }

        _effectiveBindings = _inputPreferences.ResolveEffectiveBindings(InputPlatformProvider.PlatformPreset);
        _pointerMode = _inputPreferences.PointerMode == PointerControlMode.VirtualCursor
            ? "VirtualCursor"
            : "Focus";
        _inputJsConfigDirty = true;
    }

    private static OskTab SelectDefaultTextOskTab(string? localeCode)
    {
        if (string.IsNullOrWhiteSpace(localeCode))
        {
            return OskTab.Lower;
        }

        if (localeCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return OskTab.Pinyin;
        }

        if (localeCode.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            return OskTab.Hiragana;
        }

        return OskTab.Lower;
    }

    private async Task SyncUnifiedInputAfterRenderAsync()
    {
        if (_disposed || _selfRef is null)
        {
            return;
        }

        bool hasStage = _renderState is not null;
        InputRequestKind? pendingKind = _renderState?.PendingInput?.Kind;
        bool hasInput = hasStage
            && !IsCurrentInputButtonOnly
            && ShouldShowInputBar
            && _renderState!.Summary.EngineStatus == EngineStepStatus.WaitingInput
            && pendingKind is InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString;

        object? stageArg = hasStage && _stageRef.Context is not null ? _stageRef : null;
        object? ringArg = hasStage && _focusRingRef.Context is not null ? _focusRingRef : null;
        object? cursorArg = hasStage && _cursorRef.Context is not null ? _cursorRef : null;
        object? inputArg = hasInput && _inputElRef.Context is not null ? _inputElRef : null;

        if (!_inputJsAttached)
        {
            _inputJsAttached = true;
            _inputJsConfigDirty = false;
            _lastBoundHasStage = hasStage;
            _lastBoundHasInput = hasInput;
            _lastBoundPendingKind = pendingKind;
            _lastBoundFullscreen = Ui.IsFullscreen;
            await TryJsVoidAsync(
                "hyperaInput.attach",
                _selfRef,
                stageArg,
                ringArg,
                cursorArg,
                inputArg,
                BuildJsInputConfig());
        }
        else
        {
            if (hasStage != _lastBoundHasStage
                || hasInput != _lastBoundHasInput
                || pendingKind != _lastBoundPendingKind
                || Ui.IsFullscreen != _lastBoundFullscreen)
            {
                _lastBoundHasStage = hasStage;
                _lastBoundHasInput = hasInput;
                _lastBoundPendingKind = pendingKind;
                _lastBoundFullscreen = Ui.IsFullscreen;
                await TryJsVoidAsync("hyperaInput.rebindElements", stageArg, ringArg, cursorArg, inputArg);
            }

            if (_inputJsConfigDirty)
            {
                _inputJsConfigDirty = false;
                await TryJsVoidAsync("hyperaInput.updateConfig", BuildJsInputConfig());
            }
        }

        if (_renderState is null)
        {
            return;
        }

        RuntimeSessionRenderState rs = _renderState;
        Guid sid = rs.Summary.SessionId;
        long frameSeq = rs.FrameSequence;
        long buttonGen = rs.Scene.ActiveButtonGeneration;
        int scrollOffset = rs.ScrollOffsetLines;
        long inputGen = rs.PendingInput?.GenerationId ?? -1;
        EngineStepStatus status = rs.Summary.EngineStatus;
        bool oskOpen = IsOskOpen;
        bool isButtonOnly = rs.IsButtonOnlyInput;
        bool mouseExtended = rs.PendingInput?.MouseExtended == true;
        bool canSkipWithMessageSkip = rs.PendingInput?.CanSkipWithMessageSkip == true;
        bool canUndo = rs.Summary.CanUndo;
        bool isFs = Ui.IsFullscreen;
        int maxScroll = rs.MaxScrollOffsetLines;

        bool targetsChanged = sid != _lastPushedTargetSessionId
            || frameSeq != _lastPushedTargetFrameSeq
            || buttonGen != _lastPushedTargetButtonGen
            || scrollOffset != _lastPushedTargetScrollOffset
            || (frameSeq == 0 && inputGen != _lastPushedStateInputGen);

        bool stateChanged = targetsChanged
            || inputGen != _lastPushedStateInputGen
            || status != _lastPushedStateStatus
            || oskOpen != _lastPushedStateOskOpen
            || isButtonOnly != _lastPushedStateIsButtonOnly
            || mouseExtended != _lastPushedStateMouseExtended
            || canSkipWithMessageSkip != _lastPushedStateCanSkipWithMessageSkip
            || canUndo != _lastPushedStateCanUndo
            || isFs != _lastPushedStateFullscreen
            || maxScroll != _lastPushedStateMaxScroll;

        if (!stateChanged)
        {
            return;
        }

        if (isButtonOnly && oskOpen && _oskSession is not null)
        {
            _oskSession.Close(clearComposition: true);
            oskOpen = false;
        }

        bool timeoutRefresh = _lastSubmitWasTimeout && inputGen != _lastPushedStateInputGen;
        bool userSubmitted = _userSubmittedSinceLastPrompt && inputGen != _lastPushedStateInputGen;
        if (inputGen != _lastPushedStateInputGen)
        {
            _lastSubmitWasTimeout = false;
            _userSubmittedSinceLastPrompt = false;
        }

        _lastPushedStateInputGen = inputGen;
        _lastPushedStateStatus = status;
        _lastPushedStateOskOpen = oskOpen;
        _lastPushedStateIsButtonOnly = isButtonOnly;
        _lastPushedStateMouseExtended = mouseExtended;
        _lastPushedStateCanSkipWithMessageSkip = canSkipWithMessageSkip;
        _lastPushedStateCanUndo = canUndo;
        _lastPushedStateFullscreen = isFs;
        _lastPushedStateMaxScroll = maxScroll;

        IReadOnlyList<FocusableTargetDto>? targetsPayload = null;
        if (targetsChanged)
        {
            _lastPushedTargetSessionId = sid;
            _lastPushedTargetFrameSeq = frameSeq;
            _lastPushedTargetButtonGen = buttonGen;
            _lastPushedTargetScrollOffset = scrollOffset;
            targetsPayload = rs.FocusableTargets;
        }

        LogicalViewport vp = rs.Scene.Viewport;
        var jsState = new JsPromptStatePayload(
            EngineStatus: status.ToString(),
            PendingKind: rs.PendingInput?.Kind.ToString(),
            GenerationId: inputGen,
            HasTimeout: rs.PendingInput?.TimeoutMilliseconds is > 0,
            CanSkipWithMessageSkip: canSkipWithMessageSkip,
            IsButtonOnly: isButtonOnly,
            MouseExtended: mouseExtended,
            IsTimeoutRefresh: timeoutRefresh,
            InputSubmittedSinceLastPrompt: userSubmitted,
            ViewportWidth: vp.LogicalWidth,
            ViewportHeight: vp.LogicalHeight,
            MaxScrollOffsetLines: maxScroll,
            CanUndo: canUndo,
            IsFullscreen: isFs,
            OskOpen: oskOpen);

        await TryJsVoidAsync("hyperaInput.updateState", jsState, targetsPayload);
    }

    private JsInputConfigPayload BuildJsInputConfig()
    {
        EffectiveInputBindings eff = _effectiveBindings
            ?? _inputPreferences.ResolveEffectiveBindings(InputPlatformProvider.PlatformPreset);

        var kbMap = new Dictionary<string, JsKeyChordPayload[]>(GameActionMetadata.AllActions.Count, StringComparer.Ordinal);
        var gpMap = new Dictionary<string, JsGamepadBindingPayload[]>(GameActionMetadata.AllActions.Count, StringComparer.Ordinal);

        foreach (GameAction action in GameActionMetadata.AllActions)
        {
            string name = action.ToString();
            IReadOnlyList<KeyChord> kbList = eff.GetKeyboardBindings(action);
            var kbArr = new JsKeyChordPayload[kbList.Count];
            for (int i = 0; i < kbList.Count; i++)
            {
                KeyChord c = kbList[i];
                kbArr[i] = new JsKeyChordPayload(
                    Code: c.Code,
                    Ctrl: (c.Modifiers & KeyModifiers.Ctrl) != 0,
                    Alt: (c.Modifiers & KeyModifiers.Alt) != 0,
                    Shift: (c.Modifiers & KeyModifiers.Shift) != 0,
                    Meta: (c.Modifiers & KeyModifiers.Meta) != 0,
                    BarePrintable: c.IsBarePrintableKey);
            }

            kbMap[name] = kbArr;

            IReadOnlyList<GamepadBinding> gpList = eff.GetGamepadBindings(action);
            var gpArr = new JsGamepadBindingPayload[gpList.Count];
            for (int i = 0; i < gpList.Count; i++)
            {
                GamepadBinding b = gpList[i];
                gpArr[i] = new JsGamepadBindingPayload(
                    Button: (int)b.Button,
                    Modifier: b.Modifier.HasValue ? (int)b.Modifier.Value : null);
            }

            gpMap[name] = gpArr;
        }

        return new JsInputConfigPayload(
            KeyboardMode: _inputPreferences.KeyboardMode.ToString(),
            StringInputPolicy: _inputPreferences.StringInputPolicy.ToString(),
            GamepadEnabled: _inputPreferences.GamepadEnabled,
            GamepadLayout: _inputPreferences.GamepadLayout.ToString(),
            PointerMode: _inputPreferences.PointerMode.ToString(),
            PointerCursor: _inputPreferences.PointerCursor.ToString(),
            AnalogDeadzone: _inputPreferences.AnalogDeadzone,
            VirtualCursorSpeed: _inputPreferences.VirtualCursorSpeed,
            ScrollLinesPerStep: _inputPreferences.ScrollLinesPerStep,
            MouseWheelScrollLines: _inputPreferences.MouseWheelScrollLines,
            FocusWrapAround: _inputPreferences.FocusWrapAround,
            ShowFocusOutline: _inputPreferences.ShowFocusOutline,
            BButton: _inputPreferences.BButton.ToString(),
            UseVirtualKeyboardWhenUsingMouse: _inputPreferences.UseVirtualKeyboardWhenUsingMouse,
            Keyboard: kbMap,
            Gamepad: gpMap);
    }

    private async Task OpenInputSettingsDialogAsync()
    {
        if (!Ui.IsAuthenticated || _disposed)
        {
            return;
        }

        await SetMessageSkipSafeAsync(false);
        await TryJsVoidAsync("hyperaInput.setPaused", true);
        try
        {
            var parameters = new DialogParameters<InputSettingsDialog>
            {
                { x => x.UserId, Ui.CurrentUser!.Id },
                { x => x.InitialPreferences, _inputPreferences.Clone().Normalize() },
            };
            var options = new DialogOptions
            {
                MaxWidth = MaxWidth.Large,
                FullWidth = true,
                CloseButton = true,
                CloseOnEscapeKey = false, // Allow capturing Escape as a keybind inside dialog
            };

            IDialogReference dialog = await DialogService.ShowAsync<InputSettingsDialog>(
                Ui.T("settings.input.dialogTitle"),
                parameters,
                options);
            DialogResult? result = await dialog.Result;

            if (!_disposed && result is { Canceled: false, Data: InputPreferences saved })
            {
                _inputPreferences = saved.Clone().Normalize();
                _effectiveBindings = _inputPreferences.ResolveEffectiveBindings(InputPlatformProvider.PlatformPreset);
                _inputJsConfigDirty = true;
                StateHasChanged();
            }
        }
        finally
        {
            if (!_disposed)
            {
                await TryJsVoidAsync("hyperaInput.setPaused", false);
            }
        }
    }

    private async Task OnInputBoxMouseClickAsync()
    {
        if (IsCurrentInputButtonOnly || !IsValueInputPromptActive)
        {
            return;
        }

        await TryJsVoidAsync("hyperaInput.notifyInputBoxClicked");
        if (_inputPreferences.UseVirtualKeyboardWhenUsingMouse && !IsOskOpen)
        {
            OpenOskForCurrentPrompt();
            StateHasChanged();
        }
    }

    private void ToggleOskFromButton()
    {
        if (IsCurrentInputButtonOnly || !IsValueInputPromptActive)
        {
            return;
        }

        if (IsOskOpen)
        {
            _oskSession?.Close(clearComposition: true);
        }
        else
        {
            OpenOskForCurrentPrompt();
        }

        StateHasChanged();
    }

    private void OpenOskForCurrentPrompt()
    {
        if (_oskSession is null || IsCurrentInputButtonOnly || !IsValueInputPromptActive)
        {
            return;
        }

        InputRequestKind kind = _renderState!.PendingInput!.Kind;
        OskTab initialTab = kind is InputRequestKind.IntValue or InputRequestKind.OneInt
            ? OskTab.Numpad
            : _lastTextOskTab;
        _oskSession.Open(initialTab);
        WarmLazyOskDictionaryForActiveTab();
    }

    private void WarmLazyOskDictionaryForActiveTab()
    {
        if (OskCandidateEngine is ILazyOskCandidateEngine lazyOsk &&
            _oskSession?.ActiveImeLanguage is OskLanguage lang)
        {
            _ = lazyOsk.EnsureDictionaryLoadedAsync(lang);
        }
    }

    private void OnLazyOskDictionaryLoaded(OskLanguage language)
    {
        if (_disposed || _oskSession is not { IsOpen: true } session || session.ActiveImeLanguage != language)
        {
            return;
        }

        _ = InvokeAsync(() =>
        {
            if (_disposed || _oskSession is not { IsOpen: true } current || current.ActiveImeLanguage != language)
            {
                return;
            }

            current.RefreshCandidates(keepPageAndIndex: false);
            StateHasChanged();
        });
    }

    private void CloseOskCore()
    {
        _oskSession?.Close(clearComposition: true);
    }

    private async Task OnOskKeyClickedAsync((int Row, int Col) pos)
    {
        if (_oskSession is null || !_oskSession.IsOpen)
        {
            return;
        }

        OskAction action = _oskSession.ActivateKey(pos.Row, pos.Col);
        await ApplyOskActionAsync(action);
    }

    private Task OnOskTabSelectedAsync(OskTab tab)
    {
        if (_oskSession is not null && _oskSession.SwitchTab(tab))
        {
            if (tab != OskTab.Numpad)
            {
                _lastTextOskTab = tab;
            }

            WarmLazyOskDictionaryForActiveTab();
            StateHasChanged();
        }

        return Task.CompletedTask;
    }

    private async Task OnOskCandidateSelectedAsync(int index)
    {
        if (_oskSession is null || !_oskSession.IsOpen)
        {
            return;
        }

        OskAction action = _oskSession.SelectCandidate(index);
        await ApplyOskActionAsync(action);
    }

    private Task OnOskPrevCandidatePageAsync()
    {
        if (_oskSession is not null && _oskSession.PreviousCandidatePage())
        {
            StateHasChanged();
        }

        return Task.CompletedTask;
    }

    private Task OnOskNextCandidatePageAsync()
    {
        if (_oskSession is not null && _oskSession.NextCandidatePage())
        {
            StateHasChanged();
        }

        return Task.CompletedTask;
    }

    private Task OnOskToggleRomajiAsync()
    {
        if (_oskSession is not null)
        {
            _oskSession.ToggleRomajiMode();
            StateHasChanged();
        }

        return Task.CompletedTask;
    }

    private Task OnOskCloseRequestedAsync()
    {
        CloseOskCore();
        StateHasChanged();
        return Task.CompletedTask;
    }

    private async Task ApplyOskActionAsync(OskAction action)
    {
        if (_renderState?.PendingInput is not { } pending)
        {
            CloseOskCore();
            StateHasChanged();
            return;
        }

        bool isImmediate = pending.Kind is InputRequestKind.OneInt or InputRequestKind.OneString;

        switch (action.Kind)
        {
            case OskActionKind.InputText:
                if (!string.IsNullOrEmpty(action.Text))
                {
                    if (isImmediate)
                    {
                        CloseOskCore();
                        _userSubmittedSinceLastPrompt = true;
                        _lastSubmitWasTimeout = false;
                        await OnOneCharChangedAsync(action.Text);
                        return;
                    }

                    _inputText += action.Text;
                    await TryJsVoidAsync("hyperaInput.setInputValue", _inputText);
                }

                break;

            case OskActionKind.Backspace:
                if (isImmediate)
                {
                    _oneCharText = RemoveLastTextElement(_oneCharText);
                    await TryJsVoidAsync("hyperaInput.setInputValue", _oneCharText);
                }
                else
                {
                    _inputText = RemoveLastTextElement(_inputText);
                    await TryJsVoidAsync("hyperaInput.setInputValue", _inputText);
                }

                break;

            case OskActionKind.Clear:
                _inputText = string.Empty;
                _oneCharText = string.Empty;
                await TryJsVoidAsync("hyperaInput.setInputValue", string.Empty);
                break;

            case OskActionKind.Submit:
                if (!string.IsNullOrEmpty(action.Text))
                {
                    if (isImmediate)
                    {
                        _oneCharText = action.Text;
                    }
                    else
                    {
                        _inputText += action.Text;
                    }
                }

                CloseOskCore();
                _userSubmittedSinceLastPrompt = true;
                _lastSubmitWasTimeout = false;
                if (isImmediate)
                {
                    await SubmitOneCharBufferOrEmptyAsync();
                }
                else
                {
                    await SubmitTextInputAsync();
                }

                return;

            case OskActionKind.Cancel:
                // OskSession.Cancel() already closed OSK keeping committed _inputText intact.
                break;

            case OskActionKind.TabChanged:
                if (_oskSession is not null && _oskSession.ActiveTab != OskTab.Numpad)
                {
                    _lastTextOskTab = _oskSession.ActiveTab;
                }

                WarmLazyOskDictionaryForActiveTab();
                break;
        }

        StateHasChanged();
    }

    private async Task SubmitOneCharBufferOrEmptyAsync()
    {
        if (!string.IsNullOrEmpty(_oneCharText))
        {
            await OnOneCharChangedAsync(_oneCharText);
            return;
        }

        if (_renderState?.PendingInput is { } pending)
        {
            await SubmitResponseAsync(new InputResponse(pending.GenerationId, StringValue: string.Empty));
        }
    }

    private static string RemoveLastTextElement(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        int[] indices = StringInfo.ParseCombiningCharacters(value);
        if (indices.Length <= 1)
        {
            return string.Empty;
        }

        return value[..indices[^1]];
    }

    private async Task SetMessageSkipSafeAsync(bool enabled)
    {
        if (!enabled && !_messageSkipActive && _activeSessionId == Guid.Empty)
        {
            return;
        }

        _messageSkipActive = enabled;
        if (_activeSessionId == Guid.Empty || !Ui.IsAuthenticated)
        {
            return;
        }

        try
        {
            await SessionManager.SetSessionMessageSkipAsync(_activeSessionId, Ui.CurrentUser!.Id, enabled);
        }
        catch
        {
            // Ignore if session already ended or evicted
        }
    }

    private async Task DisposeUnifiedInputAsync()
    {
        if (_lazyOskSubscribed && OskCandidateEngine is ILazyOskCandidateEngine lazyOsk)
        {
            lazyOsk.DictionaryLoaded -= OnLazyOskDictionaryLoaded;
            _lazyOskSubscribed = false;
        }

        await SetMessageSkipSafeAsync(false);
        await TryJsVoidAsync("hyperaInput.detach");
        _inputJsAttached = false;
        _playActiveScope?.Dispose();
        _playActiveScope = null;
    }

    // =========================================================================
    // [JSInvokable] Edge / Action RPCs from hyperaInput.js (zero 60Hz traffic!)
    // =========================================================================

    [JSInvokable]
    public async Task OnClickLogicalPointAsync(double logicalX, double logicalY, int mouseButton)
    {
        if (_disposed || _busy || _renderState?.PendingInput is null || !Ui.IsAuthenticated)
        {
            return;
        }

        CloseOskCore();
        _busy = true;
        _error = null;
        try
        {
            using InlineTurnScope inlineTurn = BeginInlineTurn();
            Guid sid = _renderState.Summary.SessionId;
            Guid uid = Ui.CurrentUser!.Id;
            EnsureFrameSubscription(sid);

            SessionHitTestRenderResult hitResult = await SessionManager.HitTestAndClickForRenderAsync(
                sid,
                uid,
                (float)logicalX,
                (float)logicalY,
                InputHitTestSlots.NormalizeMouseButton(mouseButton, defaultToLeft: true),
                submitIfInteractive: true,
                afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                acknowledgeFrame: false);

            if (hitResult.InputSubmitted)
            {
                _userSubmittedSinceLastPrompt = true;
                _lastSubmitWasTimeout = false;
                CancelTimeout();
                if (hitResult.RenderState.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq))
                {
                    await ApplyRenderStateAsync(hitResult.RenderState, sid);
                }
                else
                {
                    ConfigurePendingTimeout(_renderState?.PendingInput);
                }
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    }

    [JSInvokable]
    public async Task OnActivateFocusedTargetAsync(
        string targetKey,
        int? preferredScrollOffsetLines,
        double activationX,
        double activationY)
    {
        if (_disposed || _busy || _renderState?.PendingInput is null || !Ui.IsAuthenticated)
        {
            return;
        }

        CloseOskCore();
        _busy = true;
        _error = null;
        try
        {
            using InlineTurnScope inlineTurn = BeginInlineTurn();
            Guid sid = _renderState.Summary.SessionId;
            Guid uid = Ui.CurrentUser!.Id;
            long expectedGenId = _renderState.PendingInput.GenerationId;
            EnsureFrameSubscription(sid);

            float clickX = (float)activationX;
            float clickY = (float)activationY;
            bool scrolled = false;

            if (preferredScrollOffsetLines.HasValue)
            {
                scrolled = await SessionManager.SetSessionScrollOffsetAsync(sid, uid, preferredScrollOffsetLines.Value);
            }

            RuntimeSessionRenderState? freshState = await SessionManager.GetSessionRenderStateAsync(
                sid,
                uid,
                elapsedAnimationMs: 0,
                afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                acknowledgeFrame: false);

            if (freshState is null)
            {
                return;
            }

            if (freshState.PendingInput?.GenerationId != expectedGenId)
            {
                await ApplyRenderStateAsync(freshState, sid);
                return;
            }

            if (!string.IsNullOrEmpty(targetKey))
            {
                FocusableTargetDto? resolved = FindTargetByKey(freshState.FocusableTargets, targetKey);
                if (resolved is { IsVisible: false, PreferredScrollOffsetLines: int serverOffset }
                    && (!preferredScrollOffsetLines.HasValue || serverOffset != preferredScrollOffsetLines.Value))
                {
                    if (await SessionManager.SetSessionScrollOffsetAsync(sid, uid, serverOffset))
                    {
                        scrolled = true;
                        freshState = await SessionManager.GetSessionRenderStateAsync(
                            sid,
                            uid,
                            elapsedAnimationMs: 0,
                            afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                            acknowledgeFrame: false);
                        if (freshState is null)
                        {
                            await RefreshRenderStateAsync(sid);
                            return;
                        }

                        if (freshState.PendingInput?.GenerationId != expectedGenId)
                        {
                            await ApplyRenderStateAsync(freshState, sid);
                            return;
                        }

                        resolved = FindTargetByKey(freshState.FocusableTargets, targetKey);
                    }
                }

                if (resolved is null || !resolved.IsVisible)
                {
                    if (scrolled)
                    {
                        await ApplyRenderStateAsync(freshState, sid);
                    }

                    return;
                }

                clickX = resolved.ActivationX;
                clickY = resolved.ActivationY;
            }

            SessionHitTestRenderResult hitResult = await SessionManager.HitTestAndClickForRenderAsync(
                sid,
                uid,
                clickX,
                clickY,
                mouseButton: InputHitTestSlots.MouseButtonLeft,
                submitIfInteractive: true,
                afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                acknowledgeFrame: false);

            if (hitResult.InputSubmitted)
            {
                _userSubmittedSinceLastPrompt = true;
                _lastSubmitWasTimeout = false;
                CancelTimeout();
                if (hitResult.RenderState.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq))
                {
                    await ApplyRenderStateAsync(hitResult.RenderState, sid);
                }
                else
                {
                    ConfigurePendingTimeout(_renderState?.PendingInput);
                }
            }
            else if (scrolled)
            {
                await ApplyRenderStateAsync(hitResult.RenderState, sid);
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    }

    private static FocusableTargetDto? FindTargetByKey(IReadOnlyList<FocusableTargetDto> targets, string key)
    {
        for (int i = 0; i < targets.Count; i++)
        {
            if (string.Equals(targets[i].Key, key, StringComparison.Ordinal))
            {
                return targets[i];
            }
        }

        return null;
    }

    [JSInvokable]
    public async Task OnSubmitInputBufferAsync(string text)
    {
        if (_disposed || _busy || _renderState?.PendingInput is not { } pending || IsCurrentInputButtonOnly)
        {
            return;
        }

        CloseOskCore();
        _userSubmittedSinceLastPrompt = true;
        _lastSubmitWasTimeout = false;

        if (pending.Kind is InputRequestKind.OneInt or InputRequestKind.OneString)
        {
            _oneCharText = text ?? string.Empty;
            await SubmitOneCharBufferOrEmptyAsync();
        }
        else
        {
            _inputText = text ?? string.Empty;
            await SubmitTextInputAsync();
        }
    }

    [JSInvokable]
    public Task OnSetInputTextAsync(string text)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _inputText = text ?? string.Empty;
        _oneCharText = _inputText.Length > 0 ? _inputText[..1] : string.Empty;
        StateHasChanged();
        return Task.CompletedTask;
    }

    [JSInvokable]
    public async Task OnAppendInputTextAsync(string text, bool submitIfImmediate)
    {
        if (_disposed || string.IsNullOrEmpty(text) || _renderState?.PendingInput is not { } pending || IsCurrentInputButtonOnly)
        {
            return;
        }

        if (submitIfImmediate && pending.Kind is InputRequestKind.OneInt or InputRequestKind.OneString)
        {
            _userSubmittedSinceLastPrompt = true;
            _lastSubmitWasTimeout = false;
            await OnOneCharChangedAsync(text);
            return;
        }

        _inputText += text;
        StateHasChanged();
    }

    [JSInvokable]
    public async Task OnBackspaceInputAsync()
    {
        if (_disposed || _renderState?.PendingInput is not { } pending || IsCurrentInputButtonOnly)
        {
            return;
        }

        if (pending.Kind is InputRequestKind.OneInt or InputRequestKind.OneString)
        {
            _oneCharText = RemoveLastTextElement(_oneCharText);
            await TryJsVoidAsync("hyperaInput.setInputValue", _oneCharText);
        }
        else
        {
            _inputText = RemoveLastTextElement(_inputText);
            await TryJsVoidAsync("hyperaInput.setInputValue", _inputText);
        }

        StateHasChanged();
    }

    [JSInvokable]
    public async Task OnAdvanceWaitAsync(string key)
    {
        if (_disposed || _busy || _renderState?.PendingInput is not { } pending)
        {
            return;
        }

        if (pending.Kind == InputRequestKind.AnyKey ||
            (pending.Kind == InputRequestKind.TimedWait && pending.CanSkipWithMessageSkip))
        {
            _userSubmittedSinceLastPrompt = true;
            _lastSubmitWasTimeout = false;
            await SubmitResponseAsync(new InputResponse(pending.GenerationId, StringValue: key ?? string.Empty));
        }
    }

    [JSInvokable]
    public async Task OnSetMessageSkipAsync(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        await SetMessageSkipSafeAsync(enabled);
    }

    [JSInvokable]
    public async Task OnScrollLinesAsync(int deltaLines)
    {
        if (_disposed || _busy || _renderState is null || !Ui.IsAuthenticated || _renderState.MaxScrollOffsetLines <= 0 || deltaLines == 0)
        {
            return;
        }

        try
        {
            using InlineTurnScope inlineTurn = BeginInlineTurn();
            Guid sid = _renderState.Summary.SessionId;
            int prevOffset = _renderState.ScrollOffsetLines;
            int clampedTarget = (int)Math.Clamp((long)prevOffset + deltaLines, 0L, _renderState.MaxScrollOffsetLines);
            RuntimeSessionRenderState? state = await SessionManager.ScrollSessionForRenderAsync(
                sid,
                Ui.CurrentUser!.Id,
                deltaLines,
                afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                acknowledgeFrame: false);
            if (state is not null && (state.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq) || clampedTarget != prevOffset))
            {
                await ApplyRenderStateAsync(state, sid);
                if (!_disposed)
                {
                    StateHasChanged();
                }
            }
        }
        catch
        {
            // Ignore scroll failure
        }
    }

    [JSInvokable]
    public async Task OnSetScrollOffsetAsync(int scrollOffsetLines)
    {
        if (_disposed || _busy || _renderState is null || !Ui.IsAuthenticated)
        {
            return;
        }

        if (_renderState.MaxScrollOffsetLines <= 0 && _renderState.ScrollOffsetLines <= 0)
        {
            return;
        }

        try
        {
            Guid sid = _renderState.Summary.SessionId;
            int clampedExpected = Math.Clamp(scrollOffsetLines, 0, Math.Max(0, _renderState.MaxScrollOffsetLines));
            bool changed = await SessionManager.SetSessionScrollOffsetAsync(sid, Ui.CurrentUser!.Id, scrollOffsetLines);
            if (changed || (_renderState is not null && _renderState.ScrollOffsetLines != clampedExpected))
            {
                await RefreshRenderStateAsync(sid);
                if (!_disposed)
                {
                    StateHasChanged();
                }
            }
        }
        catch
        {
            // Ignore scroll failure
        }
    }

    [JSInvokable]
    public async Task OnScrollToBottomAsync()
    {
        await ScrollToBottomAsync();
        if (!_disposed)
        {
            StateHasChanged();
        }
    }

    [JSInvokable]
    public async Task OnUndoShortcutAsync()
    {
        if (_disposed || _busy || _renderState is not { Summary.CanUndo: true })
        {
            return;
        }

        CloseOskCore();
        await UndoSessionAsync();
    }

    [JSInvokable]
    public Task OnOpenOskAsync()
    {
        if (!_disposed && !IsCurrentInputButtonOnly && IsValueInputPromptActive)
        {
            OpenOskForCurrentPrompt();
            StateHasChanged();
        }

        return Task.CompletedTask;
    }

    [JSInvokable]
    public Task OnCloseOskAsync(bool fromPhysicalKey)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        // Clears uncommitted composition while preserving committed _inputText buffer!
        CloseOskCore();
        if (fromPhysicalKey && !IsCurrentInputButtonOnly && IsValueInputPromptActive)
        {
            _sceneFocusKind = "InputBox";
            _lastInputDevice = "KeyboardMouse";
            AnnounceInputModeChangesIfNeeded();
        }

        StateHasChanged();
        return Task.CompletedTask;
    }

    [JSInvokable]
    public async Task OnOskCommandAsync(string command, string arg)
    {
        if (_disposed || _oskSession is null || !_oskSession.IsOpen)
        {
            return;
        }

        switch (command)
        {
            case "move":
                bool moved = arg switch
                {
                    "up" => _oskSession.MoveCursor(-1, 0),
                    "down" => _oskSession.MoveCursor(1, 0),
                    "left" => _oskSession.MoveCursor(0, -1),
                    "right" => _oskSession.MoveCursor(0, 1),
                    _ => false,
                };
                if (moved)
                {
                    StateHasChanged();
                }

                break;

            case "activate":
                await ApplyOskActionAsync(_oskSession.ActivateSelected());
                break;

            case "backspace":
                await ApplyOskActionAsync(_oskSession.Backspace());
                break;

            case "prevPage":
                if (_oskSession.PreviousCandidatePage())
                {
                    StateHasChanged();
                }

                break;

            case "nextPage":
                if (_oskSession.NextCandidatePage())
                {
                    StateHasChanged();
                }

                break;

            case "cancel":
                await ApplyOskActionAsync(_oskSession.Cancel());
                break;

            case "submit":
            {
                string flushed = _oskSession.FlushComposition();
                await ApplyOskActionAsync(new OskAction(OskActionKind.Submit, flushed.Length > 0 ? flushed : null));
                break;
            }

            case "close":
                CloseOskCore();
                StateHasChanged();
                break;
        }
    }

    [JSInvokable]
    public Task OnInputStateBadgeChangedAsync(string sceneFocus, string lastDevice, string pointerMode)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        bool changed = !string.Equals(_sceneFocusKind, sceneFocus, StringComparison.Ordinal)
            || !string.Equals(_lastInputDevice, lastDevice, StringComparison.Ordinal)
            || !string.Equals(_pointerMode, pointerMode, StringComparison.Ordinal);

        if (changed)
        {
            _sceneFocusKind = sceneFocus;
            _lastInputDevice = lastDevice;
            _pointerMode = pointerMode;
            AnnounceInputModeChangesIfNeeded();
            StateHasChanged();
        }

        return Task.CompletedTask;
    }

    private void AnnounceInputModeChangesIfNeeded()
    {
        bool showNav = ShowNavBadge;
        bool showInput = ShowInputBoxBadge;
        bool gamepadActive = IsGamepadDeviceActive;

        string? focusAnnouncement = null;
        if (showNav && !_lastAnnouncedShowNavBadge)
        {
            focusAnnouncement = Ui.T("settings.input.badge.navTooltip");
        }
        else if (showInput && !_lastAnnouncedShowInputBoxBadge)
        {
            focusAnnouncement = Ui.T("settings.input.badge.inputTooltip");
        }

        string? gamepadAnnouncement = null;
        if (gamepadActive && !_lastAnnouncedGamepadDeviceActive)
        {
            gamepadAnnouncement = Ui.T("settings.input.badge.padTooltip");
        }

        _lastAnnouncedShowNavBadge = showNav;
        _lastAnnouncedShowInputBoxBadge = showInput;
        _lastAnnouncedGamepadDeviceActive = gamepadActive;

        if (focusAnnouncement is not null && gamepadAnnouncement is not null)
        {
            LiveAnnouncer.AnnouncePolite(CombineModeAnnouncements(gamepadAnnouncement, focusAnnouncement, Ui.UiLanguage));
        }
        else if (focusAnnouncement is not null)
        {
            LiveAnnouncer.AnnouncePolite(focusAnnouncement);
        }
        else if (gamepadAnnouncement is not null)
        {
            LiveAnnouncer.AnnouncePolite(gamepadAnnouncement);
        }
    }

    internal static string CombineModeAnnouncements(string first, string second, string? uiLanguage)
    {
        if (!string.IsNullOrEmpty(uiLanguage))
        {
            if (uiLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            {
                return $"{first}、{second}";
            }

            if (uiLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                return $"{first}，{second}";
            }
        }

        return $"{first}, {second}";
    }

    private sealed record JsKeyChordPayload(
        string Code,
        bool Ctrl,
        bool Alt,
        bool Shift,
        bool Meta,
        bool BarePrintable);

    private sealed record JsGamepadBindingPayload(
        int Button,
        int? Modifier);

    private sealed record JsInputConfigPayload(
        string KeyboardMode,
        string StringInputPolicy,
        bool GamepadEnabled,
        string GamepadLayout,
        string PointerMode,
        string PointerCursor,
        float AnalogDeadzone,
        float VirtualCursorSpeed,
        int ScrollLinesPerStep,
        int MouseWheelScrollLines,
        bool FocusWrapAround,
        bool ShowFocusOutline,
        string BButton,
        bool UseVirtualKeyboardWhenUsingMouse,
        Dictionary<string, JsKeyChordPayload[]> Keyboard,
        Dictionary<string, JsGamepadBindingPayload[]> Gamepad);

    private sealed record JsPromptStatePayload(
        string EngineStatus,
        string? PendingKind,
        long GenerationId,
        bool HasTimeout,
        bool CanSkipWithMessageSkip,
        bool IsButtonOnly,
        bool MouseExtended,
        bool IsTimeoutRefresh,
        bool InputSubmittedSinceLastPrompt,
        int ViewportWidth,
        int ViewportHeight,
        int MaxScrollOffsetLines,
        bool CanUndo,
        bool IsFullscreen,
        bool OskOpen);
}
