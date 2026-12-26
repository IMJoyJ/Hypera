using System.Diagnostics;
using System.Globalization;
using Hypera.Input.Models;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Web.UI.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    private const long HoverSyncMinIntervalMs = 50;
    private Guid _lastHoverSyncSessionId;
    private int _lastHoverSyncX = int.MinValue;
    private int _lastHoverSyncY = int.MinValue;
    private bool _lastHoverSyncInside;
    private long _lastHoverSyncTickMs;
    private int _hoverSyncInFlight;

    private static readonly int[] s_timeoutAnnouncementThresholdsSeconds = [60, 30, 15, 10, 5, 3, 2, 1];
    internal static readonly TimeSpan TimeoutAnnouncementThrottle = TimeSpan.FromMilliseconds(400);

    internal static bool ShouldAnnounceTimeout(InputRequestKind kind) =>
        kind != InputRequestKind.TimedWait;

    internal static bool TrySelectTimeoutAnnouncementSeconds(
        double totalSeconds,
        double remainingSeconds,
        ref int lastAnnouncedThresholdSeconds,
        out int thresholdSeconds)
    {
        int selected = -1;
        foreach (int threshold in s_timeoutAnnouncementThresholdsSeconds)
        {
            if (threshold <= totalSeconds && remainingSeconds <= threshold)
            {
                selected = threshold;
            }
        }

        if (selected > 0 && selected < lastAnnouncedThresholdSeconds)
        {
            lastAnnouncedThresholdSeconds = selected;
            thresholdSeconds = selected;
            return true;
        }

        thresholdSeconds = 0;
        return false;
    }

    private void ConfigurePendingTimeout(InputRequest? pending)
    {
        if (pending is null || !pending.TimeoutMilliseconds.HasValue || pending.TimeoutMilliseconds.Value <= 0)
        {
            CancelTimeout();
            return;
        }

        if (_timeoutGenId == pending.GenerationId && _timeoutCts is not null)
        {
            return;
        }

        CancelTimeout();
        _timeoutGenId = pending.GenerationId;
        long totalMs = pending.TimeoutMilliseconds.Value;
        double totalSeconds = totalMs / 1000.0;
        _remainingSeconds = totalSeconds;
        bool showBadge = pending.Kind != InputRequestKind.TimedWait || totalMs >= 1000;
        bool announceTimeout = ShouldAnnounceTimeout(pending.Kind);
        _showTimeoutBadge = showBadge;
        _timeoutCts = new CancellationTokenSource();
        CancellationToken ct = _timeoutCts.Token;
        long genId = pending.GenerationId;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!showBadge)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(totalMs), ct);
                    _remainingSeconds = 0;
                    await InvokeAsync(async () =>
                    {
                        _lastSubmitWasTimeout = true;
                        _userSubmittedSinceLastPrompt = false;
                        await SubmitResponseAsync(new InputResponse(genId, IsTimeout: true));
                    });
                    return;
                }

                var sw = Stopwatch.StartNew();
                int lastDisplayedTenths = (int)Math.Ceiling(totalMs / 100.0);
                int lastAnnouncedThresholdSeconds = int.MaxValue;
                while (true)
                {
                    long leftMs = totalMs - sw.ElapsedMilliseconds;
                    if (leftMs <= 0)
                    {
                        _remainingSeconds = 0;
                        await InvokeAsync(async () =>
                        {
                            _lastSubmitWasTimeout = true;
                            _userSubmittedSinceLastPrompt = false;
                            await SubmitResponseAsync(new InputResponse(genId, IsTimeout: true));
                        });
                        break;
                    }

                    double remainingSeconds = leftMs / 1000.0;
                    _remainingSeconds = remainingSeconds;
                    if (announceTimeout &&
                        !ct.IsCancellationRequested &&
                        TrySelectTimeoutAnnouncementSeconds(totalSeconds, remainingSeconds, ref lastAnnouncedThresholdSeconds, out int thresholdSeconds))
                    {
                        LiveAnnouncer.AnnouncePolite(
                            Ui.T("player.timeoutRemaining", thresholdSeconds.ToString(CultureInfo.InvariantCulture)),
                            throttle: TimeoutAnnouncementThrottle,
                            throttleKey: "playstage.timeout");
                    }

                    int tenths = (int)Math.Ceiling(leftMs / 100.0);
                    if (tenths != lastDisplayedTenths)
                    {
                        lastDisplayedTenths = tenths;
                        await InvokeAsync(StateHasChanged);
                    }

                    long stepMs = Math.Min(leftMs, 100L);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1L, stepMs)), ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by user input or dispose
            }
            catch (ObjectDisposedException)
            {
                // Component circuit disposed
            }
            catch (InvalidOperationException)
            {
                // Blazor dispatcher unavailable after disconnect
            }
        }, ct);
    }

    private void CancelTimeout()
    {
        if (_timeoutCts is not null)
        {
            _timeoutCts.Cancel();
            _timeoutCts.Dispose();
            _timeoutCts = null;
        }

        _timeoutGenId = -1;
        _remainingSeconds = null;
        _showTimeoutBadge = false;
    }

    private async Task SubmitResponseAsync(InputResponse response)
    {
        if (_busy || _renderState is null || !Ui.IsAuthenticated)
        {
            return;
        }

        _busy = true;
        _error = null;
        CancelTimeout();
        try
        {
            using InlineTurnScope inlineTurn = BeginInlineTurn();
            Guid sid = _renderState.Summary.SessionId;
            EnsureFrameSubscription(sid);
            RuntimeSessionRenderState? state = await SessionManager.SubmitInputForRenderAsync(
                sid,
                Ui.CurrentUser!.Id,
                response,
                afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                acknowledgeFrame: false);
            if (state is not null && state.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq))
            {
                await ApplyRenderStateAsync(state, sid);
            }
            else
            {
                ConfigurePendingTimeout(_renderState?.PendingInput);
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }

    private async Task ContinuePromptAsync()
    {
        if (_renderState?.PendingInput is not { } pending)
        {
            return;
        }

        if (pending.Kind == InputRequestKind.TimedWait && !pending.CanSkipWithMessageSkip)
        {
            return;
        }

        await SubmitResponseAsync(new InputResponse(pending.GenerationId, StringValue: string.Empty));
    }

    private async Task OnStageWheelAsync(WheelEventArgs e)
    {
        if (_busy || _renderState is null || !Ui.IsAuthenticated || _renderState.MaxScrollOffsetLines <= 0 || e.DeltaY == 0)
        {
            return;
        }

        int step = Math.Clamp(
            _inputPreferences.MouseWheelScrollLines,
            InputPreferences.MinMouseWheelScrollLines,
            InputPreferences.MaxMouseWheelScrollLines);
        int deltaLines = e.DeltaY < 0 ? step : -step;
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
            }
        }
        catch
        {
            // Ignore scroll failure
        }
    }

    private async Task ScrollToBottomAsync()
    {
        if (_busy || _renderState is null || !Ui.IsAuthenticated)
        {
            return;
        }

        try
        {
            using InlineTurnScope inlineTurn = BeginInlineTurn();
            Guid sid = _renderState.Summary.SessionId;
            int prevOffset = _renderState.ScrollOffsetLines;
            RuntimeSessionRenderState? state = await SessionManager.ScrollSessionForRenderAsync(
                sid,
                Ui.CurrentUser!.Id,
                0,
                scrollToBottom: true,
                afterAudioEventSequence: GetAfterAudioEventSequence(sid),
                acknowledgeFrame: false);
            if (state is not null && (state.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq) || state.ScrollOffsetLines != prevOffset))
            {
                await ApplyRenderStateAsync(state, sid);
            }
        }
        catch
        {
            // Ignore scroll failure
        }
    }

    private Task OnSceneSurfaceButtonClickAsync(PlayStageSceneSurface.StageButtonClickEvent click) =>
        OnButtonClickAsync(click.Item, click.MouseEvent);

    private async Task OnButtonClickAsync(StageRenderItem item, MouseEventArgs e)
    {
        if (_busy || _renderState?.PendingInput is not { } pending || !Ui.IsAuthenticated)
        {
            return;
        }

        LogicalCoordsResult coords = await MapClickCoordsAsync(e);
        if (coords.HasSelection)
        {
            return;
        }

        CloseOskCore();
        _userSubmittedSinceLastPrompt = true;
        _lastSubmitWasTimeout = false;
        _busy = true;
        _error = null;
        CancelTimeout();
        try
        {
            using InlineTurnScope inlineTurn = BeginInlineTurn();
            Guid sid = _renderState.Summary.SessionId;
            Guid uid = Ui.CurrentUser!.Id;
            int mouseBtn = MapMouseButton(e.Button);
            EnsureFrameSubscription(sid);

            long afterAudioSeq = GetAfterAudioEventSequence(sid);
            SessionHitTestRenderResult hitResult = await SessionManager.HitTestAndClickForRenderAsync(
                sid,
                uid,
                coords.X,
                coords.Y,
                mouseBtn,
                submitIfInteractive: true,
                afterAudioEventSequence: afterAudioSeq,
                acknowledgeFrame: false);

            RuntimeSessionRenderState? latestState = hitResult.RenderState;
            if (!hitResult.InputSubmitted && item.Button is { IsButton: true } btn)
            {
                var fallback = new InputResponse(
                    GenerationId: pending.GenerationId,
                    IsTimeout: false,
                    IntValue: btn.IsInteger ? btn.IntValue : null,
                    StringValue: btn.StringValue ?? (btn.IsInteger ? btn.IntValue.ToString(CultureInfo.InvariantCulture) : item.Text),
                    HitTest: hitResult.HitTestSlots);
                latestState = await SessionManager.SubmitInputForRenderAsync(
                    sid,
                    uid,
                    fallback,
                    afterAudioEventSequence: afterAudioSeq,
                    acknowledgeFrame: false);
            }

            if (latestState is not null && latestState.FrameSequence > Volatile.Read(ref _lastRenderedFrameSeq))
            {
                await ApplyRenderStateAsync(latestState, sid);
            }
            else
            {
                ConfigurePendingTimeout(_renderState?.PendingInput);
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }

    private async Task OnStageClickAsync(MouseEventArgs e)
    {
        if (_busy || _renderState?.PendingInput is null || !Ui.IsAuthenticated)
        {
            return;
        }

        LogicalCoordsResult coords = await MapClickCoordsAsync(e);
        if (coords.HasSelection || !coords.Inside)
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
            int mouseBtn = MapMouseButton(e.Button);
            EnsureFrameSubscription(sid);

            SessionHitTestRenderResult hitResult = await SessionManager.HitTestAndClickForRenderAsync(
                sid,
                uid,
                coords.X,
                coords.Y,
                mouseBtn,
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
            StateHasChanged();
        }
    }

    private async Task SubmitTextInputAsync()
    {
        if (_renderState?.PendingInput is not { } pending)
        {
            return;
        }

        CloseOskCore();
        _userSubmittedSinceLastPrompt = true;
        _lastSubmitWasTimeout = false;

        if (pending.Kind == InputRequestKind.IntValue)
        {
            long? parsed = long.TryParse(_inputText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)
                ? n
                : null;
            await SubmitResponseAsync(new InputResponse(pending.GenerationId, IntValue: parsed, StringValue: _inputText));
        }
        else
        {
            await SubmitResponseAsync(new InputResponse(pending.GenerationId, StringValue: _inputText));
        }
    }

    private async Task OnOneCharChangedAsync(string value)
    {
        _oneCharText = value;
        if (string.IsNullOrEmpty(value) || _renderState?.PendingInput is not { } pending)
        {
            return;
        }

        CloseOskCore();
        _userSubmittedSinceLastPrompt = true;
        _lastSubmitWasTimeout = false;
        string ch = value[..1];
        if (pending.Kind == InputRequestKind.OneInt)
        {
            long? parsed = long.TryParse(ch, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : null;
            await SubmitResponseAsync(new InputResponse(pending.GenerationId, IntValue: parsed, StringValue: ch));
        }
        else
        {
            await SubmitResponseAsync(new InputResponse(pending.GenerationId, StringValue: ch));
        }
    }

    private async Task<LogicalCoordsResult> MapClickCoordsAsync(MouseEventArgs e)
    {
        if (_renderState is null)
        {
            return new LogicalCoordsResult(0, 0, false, false);
        }

        LogicalViewport vp = _renderState.Scene.Viewport;
        try
        {
            return await Js.InvokeAsync<LogicalCoordsResult>(
                "hyperaPlayer.getLogicalCoords",
                _stageRef,
                e.ClientX,
                e.ClientY,
                vp.LogicalWidth,
                vp.LogicalHeight);
        }
        catch
        {
            return new LogicalCoordsResult(0, 0, true, false);
        }
    }

    internal static int MapMouseButton(long domButton) => domButton switch
    {
        0 => InputHitTestSlots.MouseButtonLeft,
        1 => InputHitTestSlots.MouseButtonMiddle,
        2 => InputHitTestSlots.MouseButtonRight,
        3 => InputHitTestSlots.MouseButtonX1,
        4 => InputHitTestSlots.MouseButtonX2,
        _ => InputHitTestSlots.MouseButtonLeft,
    };

    [JSInvokable]
    public async Task OnPointerHoverAsync(double logicalX, double logicalY, bool isInsideViewport)
    {
        if (_disposed || _renderState is null || !Ui.IsAuthenticated || Ui.CurrentUser is null)
        {
            return;
        }

        Guid sid = _renderState.Summary.SessionId;
        int ix = isInsideViewport ? (int)Math.Floor(logicalX) : 0;
        int iy = isInsideViewport ? (int)Math.Floor(logicalY) : 0;
        long nowMs = Environment.TickCount64;

        if (sid == _lastHoverSyncSessionId &&
            isInsideViewport == _lastHoverSyncInside &&
            (!isInsideViewport || (ix == _lastHoverSyncX && iy == _lastHoverSyncY)))
        {
            return;
        }

        // Throttle pointer move traffic (allow immediate leave-viewport clear so MOUSEB() resets promptly).
        if (isInsideViewport &&
            sid == _lastHoverSyncSessionId &&
            _lastHoverSyncInside &&
            nowMs - _lastHoverSyncTickMs < HoverSyncMinIntervalMs)
        {
            return;
        }

        if (Interlocked.Exchange(ref _hoverSyncInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            _lastHoverSyncSessionId = sid;
            _lastHoverSyncX = ix;
            _lastHoverSyncY = iy;
            _lastHoverSyncInside = isInsideViewport;
            _lastHoverSyncTickMs = nowMs;

            await SessionManager.UpdatePointerHoverAsync(
                sid,
                Ui.CurrentUser.Id,
                (float)logicalX,
                (float)logicalY,
                isInsideViewport);
        }
        catch
        {
            // Ignore transient/evicted session hover sync failures
        }
        finally
        {
            Volatile.Write(ref _hoverSyncInFlight, 0);
        }
    }

    private async Task ToggleMuteAsync()
    {
        _muted = !_muted;
        await TryJsVoidAsync("hyperaPlayer.setMasterMuted", _muted);
    }

    private async Task OnVolumeChangedAsync(int vol)
    {
        _masterVolume = vol;
        await TryJsVoidAsync("hyperaPlayer.setMasterVolume", vol);
    }

    private async Task TryJsVoidAsync(string identifier, params object?[] args)
    {
        try
        {
            await Js.InvokeVoidAsync(identifier, args);
        }
        catch
        {
            // Ignore when circuit/JS is unavailable
        }
    }
}
