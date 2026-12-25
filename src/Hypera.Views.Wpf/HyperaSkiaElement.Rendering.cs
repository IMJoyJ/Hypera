using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Hypera.Input.Models;
using Hypera.Input.State;
using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace Hypera.Views.Wpf;

public partial class HyperaSkiaElement
{
    public LogicalPoint MapDipToLogical(Point dipPoint, out bool isInsideViewport)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int physW = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
        int physH = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
        float physX = (float)(dipPoint.X * dpi.DpiScaleX);
        float physY = (float)(dipPoint.Y * dpi.DpiScaleY);

        LogicalViewport vp = _engine?.Viewport ?? _currentSnapshot?.Viewport ?? LogicalViewport.Default;
        var transform = new ViewportTransform(vp.LogicalWidth, vp.LogicalHeight, physW, physH);
        return transform.ScreenToLogical(physX, physY, out isInsideViewport);
    }

    protected override void OnPaintSurface(SKPaintSurfaceEventArgs e)
    {
        base.OnPaintSurface(e);

        if (_engine is { } engine)
        {
            long elapsedMs = _animationStopwatch.ElapsedMilliseconds;
            engine.ElapsedAnimationMs = elapsedMs;
            _lastPaintElapsedMs = elapsedMs;

            bool isRedrawFrozen = _frozenRedrawScene is not null &&
                                  engine.CurrentRedrawMode == 0 &&
                                  engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded &&
                                  engine.RedrawFlushSequence == _lastObservedFlushSeq;

            ConsoleScene scene;
            if (isRedrawFrozen)
            {
                scene = _frozenRedrawScene!;
            }
            else
            {
                int bufferScroll = engine.ConsoleBuffer.ScrollOffsetLines;
                scene = engine.ConsoleBuffer.CaptureScene(
                    hoveredCbgButtonValue: _hoveredCbgButtonValue,
                    hoveredButton: _hoveredButton,
                    elapsedAnimationMs: elapsedMs);
                _lastRenderedScene = scene;
                _lastRenderedSceneScrollOffset = bufferScroll;
                _lastRenderedSceneConsoleVersion = engine.ConsoleBuffer.VisualMutationVersion;

                bool scrollChangedExternally = _scrollbackOffset != bufferScroll;
                if (scrollChangedExternally)
                {
                    _scrollbackOffset = bufferScroll;
                    InvalidateTargetCache();
                }

                if (engine.Status == EngineStepStatus.WaitingInput &&
                    !_isSyncingScrollPrompt &&
                    (scrollChangedExternally ||
                     (_inputController.SceneFocus is { Kind: SceneFocusKind.ConsoleButton, Target: not null } &&
                      (!_hasTargetCache || _targetCacheKey.ScrollOffsetLines != bufferScroll))))
                {
                    _isSyncingScrollPrompt = true;
                    try
                    {
                        _ = SyncInputControllerPrompt(engine, allowPaintInvalidation: false);
                    }
                    finally
                    {
                        _isSyncingScrollPrompt = false;
                    }

                    if (!ReferenceEquals(scene.HoveredButton, _hoveredButton) ||
                        scene.HoveredCbgButtonValue != _hoveredCbgButtonValue ||
                        !Equals(scene.Tooltip, engine.ConsoleBuffer.Tooltip))
                    {
                        scene = scene with
                        {
                            HoveredButton = _hoveredButton,
                            HoveredCbgButtonValue = _hoveredCbgButtonValue,
                            Tooltip = engine.ConsoleBuffer.Tooltip,
                        };
                        _lastRenderedScene = scene;
                        _lastRenderedSceneScrollOffset = bufferScroll;
                        _lastRenderedSceneConsoleVersion = engine.ConsoleBuffer.VisualMutationVersion;
                    }
                }

                // When freshly entering WaitingInput or scrolling while the cursor rests over the viewport,
                // evaluate hover immediately so buttons highlight/unhighlight without requiring mouse jitter.
                if (_pendingHoverRefresh && engine.Status == EngineStepStatus.WaitingInput && engine.Options.UseMouse)
                {
                    _pendingHoverRefresh = false;
                    if (_inputController.LastInputDevice != LastInputDevice.Gamepad && !_inputController.Osk.IsOpen)
                    {
                        if (IsMouseOver)
                        {
                            Point dipPt = Mouse.GetPosition(this);
                            LogicalPoint logicalPt = MapDipToLogical(dipPt, out bool inside);
                            if (inside)
                            {
                                ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
                                    scene,
                                    logicalPt.X,
                                    logicalPt.Y,
                                    engine.Graphics,
                                    engine.Sprites);
                                bool interactive = hit.HasActiveButton || hit.ActiveCbgButton is not null || hit.HasCbgButtonMapHit || hit.HasSrcMapHit;
                                if (!_isFocusDrivenHover || hit.HasActiveButton || hit.ActiveCbgButton is not null)
                                {
                                    _hoveredButton = hit.ActiveButton;
                                    _hoveredCbgButtonValue = hit.ActiveCbgButton?.ButtonValue;
                                    _isFocusDrivenHover = false;
                                    engine.HoveredButtonValue = _hoveredButton is not null
                                        ? _hoveredButton.StringValue
                                        : _hoveredCbgButtonValue.HasValue
                                            ? _hoveredCbgButtonValue.Value.ToString(CultureInfo.InvariantCulture)
                                            : string.Empty;
                                    if (!string.Equals(engine.ConsoleBuffer.Tooltip.ActiveText, hit.TooltipText, StringComparison.Ordinal))
                                    {
                                        engine.ConsoleBuffer.Tooltip = engine.ConsoleBuffer.Tooltip with
                                        {
                                            ActiveText = hit.TooltipText,
                                            AnchorX = logicalPt.X,
                                            AnchorY = logicalPt.Y,
                                        };
                                    }

                                    scene = scene with
                                    {
                                        HoveredButton = _hoveredButton,
                                        HoveredCbgButtonValue = _hoveredCbgButtonValue,
                                        Tooltip = engine.ConsoleBuffer.Tooltip,
                                    };
                                    _lastRenderedScene = scene;
                                    _lastRenderedSceneScrollOffset = bufferScroll;
                                    _lastRenderedSceneConsoleVersion = engine.ConsoleBuffer.VisualMutationVersion;
                                }

                                Cursor = interactive ? Cursors.Hand : null;
                            }
                        }
                        else if (!_isFocusDrivenHover && ClearHoverState())
                        {
                            scene = scene with
                            {
                                HoveredButton = null,
                                HoveredCbgButtonValue = null,
                                Tooltip = engine.ConsoleBuffer.Tooltip,
                            };
                            _lastRenderedScene = scene;
                            _lastRenderedSceneScrollOffset = bufferScroll;
                            _lastRenderedSceneConsoleVersion = engine.ConsoleBuffer.VisualMutationVersion;
                        }
                    }
                }
            }

            _engineCompositor ??= new SkiaFrameCompositor(engine.Fonts, engine.Glyphs)
            {
                ScreenFilter = _screenFilter,
            };
            _engineCompositor.RenderScene(
                e.Surface.Canvas,
                e.Info.Width,
                e.Info.Height,
                scene,
                engine.Graphics,
                engine.Sprites);
            RenderInputOverlays(e.Surface.Canvas, e.Info.Width, e.Info.Height, scene.Viewport, engine);
            bool hasActiveTransition = scene.HasActiveTransition(elapsedMs);
            if (hasActiveTransition)
            {
                _wasOverlayTransitionActive = true;
            }

            if (_loopRequested && !_isTicking && engine.CurrentRedrawMode != 0 && !_frameTimer.IsEnabled &&
                (scene.ContainsAnimatedSprites(engine.Sprites) || hasActiveTransition))
            {
                UpdateFrameTimerState();
            }

            return;
        }

        if (_currentSnapshot is null)
        {
            e.Surface.Canvas.Clear(SKColors.Black);
            return;
        }

        DisplaySnapshot renderTarget = ApplyScrollbackOffset(_currentSnapshot, _scrollbackOffset);
        _compositor.RenderSnapshot(e.Surface.Canvas, e.Info.Width, e.Info.Height, renderTarget);
        RenderInputOverlays(e.Surface.Canvas, e.Info.Width, e.Info.Height, renderTarget.Viewport, engine: null);
    }

    private static DisplaySnapshot ApplyScrollbackOffset(DisplaySnapshot snapshot, int scrollbackLines)
    {
        if (scrollbackLines <= 0 || snapshot.Operations.Count == 0)
        {
            return snapshot;
        }

        float dy = scrollbackLines * Math.Max(1, snapshot.Viewport.LineHeight);
        var shifted = new List<DisplayOperation>(snapshot.Operations.Count);
        foreach (DisplayOperation op in snapshot.Operations)
        {
            shifted.Add(op with
            {
                Bounds = new LogicalRect(op.Bounds.X, op.Bounds.Y + dy, op.Bounds.Width, op.Bounds.Height),
            });
        }

        return snapshot with { Operations = shifted };
    }
}
