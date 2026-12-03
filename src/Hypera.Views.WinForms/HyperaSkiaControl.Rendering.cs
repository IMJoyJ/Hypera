using System.Globalization;
using System.Windows.Forms;
using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace Hypera.Views.WinForms;

public partial class HyperaSkiaControl
{
    public LogicalPoint MapScreenToLogical(int clientX, int clientY, out bool isInsideViewport)
    {
        int surfaceW = _lastSurfaceWidth > 0 ? _lastSurfaceWidth : Math.Max(1, ClientSize.Width);
        int surfaceH = _lastSurfaceHeight > 0 ? _lastSurfaceHeight : Math.Max(1, ClientSize.Height);
        int clientW = Math.Max(1, ClientSize.Width);
        int clientH = Math.Max(1, ClientSize.Height);

        float scaledX = clientX * ((float)surfaceW / clientW);
        float scaledY = clientY * ((float)surfaceH / clientH);

        LogicalViewport vp = _engine?.Viewport ?? _currentSnapshot?.Viewport ?? LogicalViewport.Default;
        var transform = new ViewportTransform(vp.LogicalWidth, vp.LogicalHeight, surfaceW, surfaceH);
        return transform.ScreenToLogical(scaledX, scaledY, out isInsideViewport);
    }

    protected override void OnPaintSurface(SKPaintSurfaceEventArgs e)
    {
        base.OnPaintSurface(e);
        _lastSurfaceWidth = Math.Max(1, e.Info.Width);
        _lastSurfaceHeight = Math.Max(1, e.Info.Height);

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
                scene = engine.ConsoleBuffer.CaptureScene(
                    hoveredCbgButtonValue: _hoveredCbgButtonValue,
                    hoveredButton: _hoveredButton,
                    elapsedAnimationMs: engine.ElapsedAnimationMs);
                _lastRenderedScene = scene;
                _lastPaintedConsoleVersion = engine.ConsoleBuffer.VisualMutationVersion;
                _lastPaintedGraphicsVersion = engine.Graphics.GlobalMutationVersion;
                _lastPaintedSpriteVersion = engine.Sprites.GlobalMutationVersion;

                // When freshly entering WaitingInput while the cursor is already resting over a button,
                // evaluate hover immediately so the button highlights without requiring mouse jitter.
                if (_pendingHoverRefresh && engine.Status == EngineStepStatus.WaitingInput && engine.Options.UseMouse)
                {
                    _pendingHoverRefresh = false;
                    Point clientPt = PointToClient(MousePosition);
                    if (ClientRectangle.Contains(clientPt))
                    {
                        LogicalPoint logicalPt = MapScreenToLogical(clientPt.X, clientPt.Y, out bool inside);
                        if (inside)
                        {
                            ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(
                                scene,
                                logicalPt.X,
                                logicalPt.Y,
                                engine.Graphics,
                                engine.Sprites);
                            _hoveredButton = hit.ActiveButton;
                            _hoveredCbgButtonValue = hit.ActiveCbgButton?.ButtonValue;
                            engine.HoveredButtonValue = _hoveredButton is not null
                                ? _hoveredButton.StringValue
                                : _hoveredCbgButtonValue.HasValue
                                    ? _hoveredCbgButtonValue.Value.ToString(CultureInfo.InvariantCulture)
                                    : string.Empty;
                            bool interactive = hit.HasActiveButton || hit.ActiveCbgButton is not null || hit.HasCbgButtonMapHit || hit.HasSrcMapHit;
                            Cursor = interactive ? Cursors.Hand : Cursors.Default;
                            scene = scene with
                            {
                                HoveredButton = _hoveredButton,
                                HoveredCbgButtonValue = _hoveredCbgButtonValue,
                            };
                            _lastRenderedScene = scene;
                        }
                    }
                }
            }

            _engineCompositor ??= new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
            _engineCompositor.RenderScene(
                e.Surface.Canvas,
                e.Info.Width,
                e.Info.Height,
                scene,
                engine.Graphics,
                engine.Sprites);
            if (_loopRequested && !_isTicking && engine.CurrentRedrawMode != 0 && !_frameTimer.Enabled &&
                scene.ContainsAnimatedSprites(engine.Sprites))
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
        _fallbackCompositor.RenderSnapshot(e.Surface.Canvas, e.Info.Width, e.Info.Height, renderTarget);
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
