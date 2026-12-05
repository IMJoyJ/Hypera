using Hypera.Libretro.Input;
using Hypera.Libretro.Native;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp;

namespace Hypera.Libretro.Core;

public sealed partial class HyperaLibretroCore
{
    public nuint GetSerializeSize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_gameHost is not { Engine: { } engine })
        {
            return 0;
        }

        int context = _host.GetSavestateContext();
        if (context is LibretroAbi.SavestateContextRunaheadSameInstance
                    or LibretroAbi.SavestateContextRunaheadSameBinary
                    or LibretroAbi.SavestateContextRollbackNetplay)
        {
            return 0;
        }

        if (_pendingSaveStateBytes is not null && _pendingSaveStateFrame == _frameIndex)
        {
            return (nuint)_pendingSaveStateBytes.Length;
        }

        byte[] bytes = engine.ExportSaveState(new SaveStateCaptureOptions
        {
            CompressionLevel = _options.SaveStateCompressionLevel,
        });
        _pendingSaveStateBytes = bytes;
        _pendingSaveStateFrame = _frameIndex;
        return (nuint)bytes.Length;
    }

    public bool Serialize(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_gameHost is not { Engine: { } engine })
        {
            return false;
        }

        int context = _host.GetSavestateContext();
        if (context is LibretroAbi.SavestateContextRunaheadSameInstance
                    or LibretroAbi.SavestateContextRunaheadSameBinary
                    or LibretroAbi.SavestateContextRollbackNetplay)
        {
            return false;
        }

        byte[] bytes;
        if (_pendingSaveStateBytes is not null && _pendingSaveStateFrame == _frameIndex)
        {
            bytes = _pendingSaveStateBytes;
            InvalidatePendingSaveState();
        }
        else
        {
            bytes = engine.ExportSaveState(new SaveStateCaptureOptions
            {
                CompressionLevel = _options.SaveStateCompressionLevel,
            });
        }

        if (destination.Length < bytes.Length)
        {
            _host.Log(
                LibretroAbi.LogWarn,
                $"[Hypera] retro_serialize buffer too small: provided {destination.Length} B, need {bytes.Length} B.");
            return false;
        }

        bytes.AsSpan().CopyTo(destination);
        if (destination.Length > bytes.Length)
        {
            destination[bytes.Length..].Clear();
        }

        return true;
    }

    public bool Unserialize(ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_gameHost is not { Engine: { } engine } || source.IsEmpty)
        {
            return false;
        }

        InvalidatePendingSaveState();

        SaveStateRestoreResult result = engine.ImportSaveState(
            source,
            new SaveStateRestoreOptions
            {
                RestoreAudio = true,
            });

        if (!result.Succeeded)
        {
            string reason = result.FailureReason switch
            {
                SaveStateRestoreFailureReason.ModuleFingerprintMismatch => "Save state mismatch: built for a different .hep/.heb version.",
                SaveStateRestoreFailureReason.UnsupportedFormatVersion => "Unsupported .hss save state format version.",
                SaveStateRestoreFailureReason.CorruptPayload or SaveStateRestoreFailureReason.InvalidFormat => "Save state is corrupted or invalid.",
                _ => result.ErrorMessage ?? $"Save state load failed ({result.FailureReason}).",
            };
            _host.Log(LibretroAbi.LogWarn, $"[Hypera] retro_unserialize rejected: {result.FailureReason} — {result.ErrorMessage}");
            _host.ShowOsdMessage(reason, LibretroAbi.LogWarn, 3500, 2);
            return false;
        }

        ClearHoverAndFocusState(engine);
        _inputBuffer.Clear();
        _osk.Close();
        _lastRenderedScene = null;
        _frozenRedrawScene = null;
        _lastObservedFlushSeq = engine.RedrawFlushSequence;
        _trackedGenerationId = -1;
        _autoPopupHandledGeneration = engine.PendingInputRequest?.GenerationId ?? -1;
        _awaitResumeAtMs = 0.0;
        _hasTimeoutDeadline = false;
        _terminalNotified = false;
        _visualDirty = true;

        SyncWaitingInputDeadline(engine, out _);
        if (_controlMode == PointerControlMode.Focus && engine.Status == EngineStepStatus.WaitingInput)
        {
            _pendingAutoFocus = true;
        }

        return true;
    }

    private void InvalidatePendingSaveState()
    {
        _pendingSaveStateBytes = null;
        _pendingSaveStateFrame = -1;
    }

    private ConsoleScene GetOrCaptureCurrentScene(EmueraEngine engine)
    {
        if (_lastRenderedScene is not null)
        {
            return _lastRenderedScene;
        }

        ConsoleScene captured = engine.ConsoleBuffer.CaptureScene(
            hoveredCbgButtonValue: _hoveredCbgButtonValue,
            hoveredButton: _hoveredButton,
            elapsedAnimationMs: engine.ElapsedAnimationMs);
        _lastRenderedScene = captured;
        return captured;
    }

    private void EnsureFrameSurface(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (_frameSurface is not null && _surfaceWidth == width && _surfaceHeight == height)
        {
            return;
        }

        _frameSurface?.Dispose();
        // Little-endian BGRA8888 matches 32-bit XRGB8888 (0xAARRGGBB) expected by libretro.
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _frameSurface = SKSurface.Create(info)
            ?? throw new InvalidOperationException($"Failed to allocate Skia BGRA8888 surface ({width}x{height}).");
        _surfaceWidth = width;
        _surfaceHeight = height;
        _hasSubmittedAnyFrame = false;
        _visualDirty = true;
    }

    private void UpdateGeometryIfChanged(LogicalViewport viewport)
    {
        int w = Math.Max(1, viewport.LogicalWidth);
        int h = Math.Max(1, viewport.LogicalHeight);
        if (w == _lastReportedBaseWidth && h == _lastReportedBaseHeight)
        {
            return;
        }

        _lastReportedBaseWidth = w;
        _lastReportedBaseHeight = h;
        EnsureFrameSurface(w, h);
        _virtualCursorX = Math.Clamp(_virtualCursorX, 0f, Math.Max(0f, w - 1f));
        _virtualCursorY = Math.Clamp(_virtualCursorY, 0f, Math.Max(0f, h - 1f));

        float aspect = (float)w / h;
        if (w > _reportedMaxWidth || h > _reportedMaxHeight)
        {
            _reportedMaxWidth = (uint)Math.Max(w, _reportedMaxWidth);
            _reportedMaxHeight = (uint)Math.Max(h, _reportedMaxHeight);
            _host.SetSystemAvInfo((uint)w, (uint)h, _reportedMaxWidth, _reportedMaxHeight, aspect, TargetFps, AudioSampleRate);
        }
        else
        {
            _host.SetGeometry((uint)w, (uint)h, aspect);
        }
    }

    private unsafe void RenderAndSubmitFrame(EmueraEngine engine)
    {
        LogicalViewport vp = engine.Viewport;
        int w = Math.Max(1, vp.LogicalWidth);
        int h = Math.Max(1, vp.LogicalHeight);
        EnsureFrameSurface(w, h);

        if (!_visualDirty && _hasSubmittedAnyFrame && _host.CanDupe)
        {
            _host.SubmitVideoFrame(null, (uint)w, (uint)h, (nuint)(w * 4));
            return;
        }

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

            if (_pendingAutoFocus && engine.Status == EngineStepStatus.WaitingInput && !_osk.IsOpen)
            {
                _pendingAutoFocus = false;
                IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(
                    scene, engine.Graphics, engine.Sprites, filterOccluded: true);
                ConsoleFocusableTarget? def = ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down);
                ApplyFocusedTarget(engine, def);
                scene = scene with
                {
                    HoveredButton = _hoveredButton,
                    HoveredCbgButtonValue = _hoveredCbgButtonValue,
                    Tooltip = engine.ConsoleBuffer.Tooltip,
                };
                _lastRenderedScene = scene;
            }
        }

        SKCanvas canvas = _frameSurface!.Canvas;
        _compositor!.RenderScene(canvas, w, h, scene, engine.Graphics, engine.Sprites);

        // 1. Optional subtle D-pad focus outline around the currently focused button.
        if (_options.ShowFocusOutline && _controlMode == PointerControlMode.Focus && _focusedTarget is { } focus && !_osk.IsOpen)
        {
            DrawFocusOutline(canvas, focus.Bounds);
        }

        // 2. Scrollback badge when viewing history lines.
        int scrollOffset = engine.ConsoleBuffer.ScrollOffsetLines;
        if (scrollOffset > 0)
        {
            DrawScrollbackBadge(canvas, w, scrollOffset);
        }

        // 3. On-screen keyboard OR compact pending text input strip.
        string? promptHint = BuildPromptHint(engine.PendingInputRequest);
        if (_osk.IsOpen)
        {
            _osk.Render(canvas, w, h, _inputBuffer.ToString(), promptHint, _uiTypeface);
        }
        else if (_inputBuffer.Length > 0)
        {
            OnScreenKeyboard.RenderCompactInputBar(canvas, w, h, _inputBuffer.ToString(), promptHint, _uiTypeface);
        }

        // 4. Software virtual cursor in left-stick VirtualCursor mode.
        if (_controlMode == PointerControlMode.VirtualCursor && !_osk.IsOpen)
        {
            DrawSoftwareCursor(canvas, _virtualCursorX, _virtualCursorY, _cursorInteractive);
        }

        canvas.Flush();

        using SKPixmap pixmap = _frameSurface.PeekPixels();
        _host.SubmitVideoFrame((void*)pixmap.GetPixels(), (uint)pixmap.Width, (uint)pixmap.Height, (nuint)pixmap.RowBytes);

        _hasSubmittedAnyFrame = true;
        _visualDirty = false;
        _lastPaintElapsedMs = _elapsedMs;
        _lastAnimationRedrawMs = _elapsedMs;
    }

    private unsafe void EmitBlankFrame()
    {
        EnsureFrameSurface(DefaultBaseWidth, DefaultBaseHeight);
        if (_hasSubmittedAnyFrame && _host.CanDupe)
        {
            _host.SubmitVideoFrame(null, (uint)_surfaceWidth, (uint)_surfaceHeight, (nuint)(_surfaceWidth * 4));
            return;
        }

        _frameSurface!.Canvas.Clear(SKColors.Black);
        _frameSurface.Canvas.Flush();
        using SKPixmap pixmap = _frameSurface.PeekPixels();
        _host.SubmitVideoFrame((void*)pixmap.GetPixels(), (uint)pixmap.Width, (uint)pixmap.Height, (nuint)pixmap.RowBytes);
        _hasSubmittedAnyFrame = true;
    }

    private static string? BuildPromptHint(InputRequest? req) => req?.Kind switch
    {
        InputRequestKind.IntValue => "INPUT (number)",
        InputRequestKind.OneInt => "ONEINPUT (1 digit)",
        InputRequestKind.StringValue => "INPUTS (text)",
        InputRequestKind.OneString => "ONEINPUTS (1 char)",
        _ => null,
    };

    private static void DrawFocusOutline(SKCanvas canvas, LogicalRect bounds)
    {
        var rect = new SKRect(bounds.X - 2f, bounds.Y - 2f, bounds.Right + 2f, bounds.Bottom + 2f);
        using var shadowPaint = new SKPaint
        {
            Color = new SKColor(0, 0, 0, 175),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3.5f,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, 3f, 3f, shadowPaint);

        using var borderPaint = new SKPaint
        {
            Color = new SKColor(20, 184, 166, 240), // Slate & Teal accent (#14b8a6)
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.75f,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, 3f, 3f, borderPaint);
    }

    private void DrawScrollbackBadge(SKCanvas canvas, int viewportWidth, int scrollOffsetLines)
    {
        string label = $"SCROLL +{scrollOffsetLines}";
        using var font = new SKFont(_uiTypeface, 12f) { Edging = SKFontEdging.Antialias };
        float textW = font.MeasureText(label);
        float padX = 8f;
        float badgeW = textW + (padX * 2f);
        float badgeH = 22f;
        var rect = new SKRect(viewportWidth - badgeW - 8f, 8f, viewportWidth - 8f, 8f + badgeH);

        using var bgPaint = new SKPaint { Color = new SKColor(15, 23, 42, 215), Style = SKPaintStyle.Fill, IsAntialias = true };
        using var strokePaint = new SKPaint { Color = new SKColor(20, 184, 166, 220), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        using var textPaint = new SKPaint { Color = new SKColor(226, 232, 240, 255), IsAntialias = true };

        canvas.DrawRoundRect(rect, 4f, 4f, bgPaint);
        canvas.DrawRoundRect(rect, 4f, 4f, strokePaint);
        canvas.DrawText(label, rect.MidX, rect.MidY + 4f, SKTextAlign.Center, font, textPaint);
    }

    private static void DrawSoftwareCursor(SKCanvas canvas, float x, float y, bool interactive)
    {
        using var builder = new SKPathBuilder();
        builder.MoveTo(x, y);
        builder.LineTo(x, y + 17f);
        builder.LineTo(x + 4.5f, y + 13f);
        builder.LineTo(x + 8f, y + 19.5f);
        builder.LineTo(x + 10.5f, y + 18.2f);
        builder.LineTo(x + 7f, y + 11.8f);
        builder.LineTo(x + 12.5f, y + 11.8f);
        builder.Close();
        using SKPath arrow = builder.Detach();

        using var outlinePaint = new SKPaint
        {
            Color = new SKColor(15, 23, 42, 240),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.5f,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        using var fillPaint = new SKPaint
        {
            Color = interactive ? new SKColor(45, 212, 191, 255) : SKColors.White,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };

        canvas.DrawPath(arrow, outlinePaint);
        canvas.DrawPath(arrow, fillPaint);
    }
}
