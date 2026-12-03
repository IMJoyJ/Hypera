using System.Windows;
using System.Windows.Media;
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
                scene = engine.ConsoleBuffer.CaptureScene(elapsedAnimationMs: elapsedMs);
                _lastRenderedScene = scene;
            }

            _engineCompositor ??= new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
            _engineCompositor.RenderScene(
                e.Surface.Canvas,
                e.Info.Width,
                e.Info.Height,
                scene,
                engine.Graphics,
                engine.Sprites);
            if (_loopRequested && !_isTicking && engine.CurrentRedrawMode != 0 && !_frameTimer.IsEnabled &&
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
        _compositor.RenderSnapshot(e.Surface.Canvas, e.Info.Width, e.Info.Height, renderTarget);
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
