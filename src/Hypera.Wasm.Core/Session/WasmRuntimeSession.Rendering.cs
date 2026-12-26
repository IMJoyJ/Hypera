using System.Globalization;
using System.Runtime.InteropServices;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using SkiaSharp;

namespace Hypera.Wasm.Session;

public sealed partial class WasmRuntimeSession
{
    public RuntimeSessionRenderState CaptureRenderState(
        Guid sessionId,
        Guid userId,
        Guid appId,
        Guid versionId,
        string versionLabel = "local",
        string languageCode = "ja",
        long elapsedAnimationMs = 0,
        long afterAudioEventSequence = 0) =>
        CaptureRenderStateCore(
            sessionId,
            userId,
            appId,
            versionId,
            versionLabel,
            languageCode,
            elapsedAnimationMs,
            afterAudioEventSequence,
            preCapturedScene: null);

    public RuntimeSessionRenderState CaptureRenderState(
        Guid sessionId,
        Guid userId,
        Guid appId,
        Guid versionId,
        ConsoleScene preCapturedScene,
        string versionLabel = "local",
        string languageCode = "ja",
        long afterAudioEventSequence = 0)
    {
        ArgumentNullException.ThrowIfNull(preCapturedScene);
        return CaptureRenderStateCore(
            sessionId,
            userId,
            appId,
            versionId,
            versionLabel,
            languageCode,
            elapsedAnimationMs: 0,
            afterAudioEventSequence,
            preCapturedScene);
    }

    private RuntimeSessionRenderState CaptureRenderStateCore(
        Guid sessionId,
        Guid userId,
        Guid appId,
        Guid versionId,
        string versionLabel,
        string languageCode,
        long elapsedAnimationMs,
        long afterAudioEventSequence,
        ConsoleScene? preCapturedScene)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        EmueraEngine engine = Host.Engine;
        ConsoleScene scene;
        if (preCapturedScene is not null)
        {
            scene = preCapturedScene;
        }
        else
        {
            long effectiveElapsedMs = elapsedAnimationMs > 0 ? elapsedAnimationMs : _animationClock.ElapsedMilliseconds;
            engine.ElapsedAnimationMs = effectiveElapsedMs;
            scene = engine.ConsoleBuffer.CaptureScene(
                elapsedAnimationMs: effectiveElapsedMs,
                includeDynamicAssetVersions: true);
        }

        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        WebAudioStateSnapshot audio = _audioTracker.CaptureState(afterAudioEventSequence);
        InputRequest? pendingInput = engine.PendingInputRequest;
        IReadOnlyList<FocusableTargetDto> focusableTargets = GetOrComputeFocusableTargets(scene, _frameSequence);
        bool isButtonOnly = engine.Status == EngineStepStatus.WaitingInput && pendingInput is { IsButtonOnly: true };

        var summary = new RuntimeSessionSummary(
            SessionId: sessionId,
            UserId: userId,
            AppId: appId,
            VersionId: versionId,
            VersionLabel: versionLabel,
            LanguageCode: languageCode,
            EngineStatus: EffectiveStatus,
            CreatedAtUtc: _createdAtUtc,
            LastActiveAtUtc: DateTime.UtcNow,
            CanUndo: engine.CanUndo,
            UndoCount: engine.UndoCount,
            MaxUndoSteps: engine.MaxUndoSteps);

        return new RuntimeSessionRenderState(
            Summary: summary,
            Scene: scene,
            VisibleLineTops: lineTops,
            PendingInput: pendingInput,
            Audio: audio,
            CustomFonts: _customFonts,
            FaultMessage: EffectiveFaultMessage,
            AutoRolledBackOnFault: _lastFaultAutoRolledBack,
            DynamicAssetVersions: scene.DynamicAssetVersions,
            ScrollOffsetLines: engine.ConsoleBuffer.ScrollOffsetLines,
            MaxScrollOffsetLines: engine.ConsoleBuffer.MaxScrollOffsetLines,
            FrameSequence: _frameSequence,
            FocusableTargets: focusableTargets,
            IsButtonOnlyInput: isButtonOnly);
    }

    public SessionAssetPayload? ReadAsset(string assetKey, long elapsedAnimationMs = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return null;
        }

        string trimmed = assetKey.Trim();
        EmueraEngine engine = Host.Engine;

        if (trimmed.StartsWith("g:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("graphics:", StringComparison.OrdinalIgnoreCase))
        {
            int colon = trimmed.IndexOf(':');
            if (int.TryParse(trimmed[(colon + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int gId) &&
                engine.Graphics.TryGetSurface(gId, out GraphicsSurface surface))
            {
                engine.Graphics.TryGetSurfaceVersion(gId, out long surfVer);
                return new SessionAssetPayload(
                    Data: surface.EncodeToPng(),
                    MimeType: "image/png",
                    FileName: $"g_{gId}.png",
                    Width: surface.Width,
                    Height: surface.Height,
                    IsAnimated: false,
                    IsDynamic: true,
                    ContentVersion: surfVer);
            }

            return null;
        }

        if (trimmed.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase))
        {
            string spriteName = trimmed["sprite:".Length..].Trim();
            if (!engine.Sprites.TryResolveFrame(spriteName, engine.Graphics, elapsedAnimationMs, out SpriteResolvedFrame frame))
            {
                return null;
            }

            bool isAnim = engine.Sprites.TryGetDefinition(spriteName, out SpriteDefinition def) && def.IsAnimated;
            engine.Sprites.TryGetAssetVersion(spriteName, engine.Graphics, out long spriteVer, out bool isDyn);
            byte[] png = EncodeSpriteFramePng(frame);
            return new SessionAssetPayload(
                Data: png,
                MimeType: "image/png",
                FileName: $"{spriteName}.png",
                Width: frame.LogicalWidth,
                Height: frame.LogicalHeight,
                IsAnimated: isAnim,
                IsDynamic: isDyn,
                ContentVersion: spriteVer);
        }

        if (trimmed.StartsWith("font:", StringComparison.OrdinalIgnoreCase))
        {
            string query = trimmed["font:".Length..].Trim();
            SessionFontDescriptor? matchedFont = _customFonts.FirstOrDefault(
                f => string.Equals(f.FamilyName, query, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(f.AliasName, query, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(f.VirtualPath, VfsPathNormalizer.Normalize(query), StringComparison.OrdinalIgnoreCase));

            if (matchedFont is not null && engine.FileSystem.FileExists(matchedFont.VirtualPath))
            {
                byte[] bytes = engine.FileSystem.ReadAllBytes(matchedFont.VirtualPath);
                return new SessionAssetPayload(
                    Data: bytes,
                    MimeType: DetectMimeType(matchedFont.VirtualPath),
                    FileName: Path.GetFileName(matchedFont.VirtualPath));
            }

            return null;
        }

        string vfsPath = trimmed.StartsWith("vfs:", StringComparison.OrdinalIgnoreCase)
            ? trimmed["vfs:".Length..].Trim()
            : trimmed;

        string normalized = VfsPathNormalizer.Normalize(vfsPath);
        if (normalized.Length == 0)
        {
            return null;
        }

        if (!engine.FileSystem.FileExists(normalized))
        {
            string underResources = VfsPathNormalizer.Combine("resources", normalized);
            string underSound = VfsPathNormalizer.Combine("sound", normalized);
            if (engine.FileSystem.FileExists(underResources))
            {
                normalized = underResources;
            }
            else if (engine.FileSystem.FileExists(underSound))
            {
                normalized = underSound;
            }
            else
            {
                return null;
            }
        }

        byte[] raw = engine.FileSystem.ReadAllBytes(normalized);
        return new SessionAssetPayload(
            Data: raw,
            MimeType: DetectMimeType(normalized),
            FileName: Path.GetFileName(normalized));
    }

    public byte[] RenderFramePng(int? physicalWidth = null, int? physicalHeight = null, long elapsedAnimationMs = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EmueraEngine engine = Host.Engine;
        long effectiveElapsedMs = elapsedAnimationMs > 0 ? elapsedAnimationMs : _animationClock.ElapsedMilliseconds;
        engine.ElapsedAnimationMs = effectiveElapsedMs;
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene(elapsedAnimationMs: effectiveElapsedMs);
        int width = Math.Max(1, physicalWidth ?? scene.Viewport.LogicalWidth);
        int height = Math.Max(1, physicalHeight ?? scene.Viewport.LogicalHeight);

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
        compositor.RenderScene(canvas, width, height, scene, engine.Graphics, engine.Sprites);
        return ImageCodecDecoder.EncodeToPng(bitmap);
    }

    /// <summary>
    /// Rasterizes the current logical viewport directly into an RGBA8888 unpremultiplied byte buffer
    /// ready for zero-decode HTML5 <c>ImageData</c> / <c>OffscreenCanvas</c> upload.
    /// </summary>
    public (byte[] PixelsRgba, int Width, int Height) RenderFrameRgba(
        int? physicalWidth = null,
        int? physicalHeight = null,
        long elapsedAnimationMs = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EmueraEngine engine = Host.Engine;
        long effectiveElapsedMs = elapsedAnimationMs > 0 ? elapsedAnimationMs : _animationClock.ElapsedMilliseconds;
        engine.ElapsedAnimationMs = effectiveElapsedMs;
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene(elapsedAnimationMs: effectiveElapsedMs);
        int width = Math.Max(1, physicalWidth ?? scene.Viewport.LogicalWidth);
        int height = Math.Max(1, physicalHeight ?? scene.Viewport.LogicalHeight);

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
        compositor.RenderScene(canvas, width, height, scene, engine.Graphics, engine.Sprites);

        byte[] output = new byte[checked(width * height * 4)];
        IntPtr ptr = bitmap.GetPixels();
        if (ptr != IntPtr.Zero)
        {
            Marshal.Copy(ptr, output, 0, output.Length);
        }

        return (output, width, height);
    }

    private IReadOnlyList<FocusableTargetDto> GetOrComputeFocusableTargets(ConsoleScene scene, long frameSeq)
    {
        int scrollOffset = Host.Engine.ConsoleBuffer.ScrollOffsetLines;
        long buttonGen = scene.ActiveButtonGeneration;
        if (frameSeq > 0 &&
            _cachedFocusableFrameSeq == frameSeq &&
            _cachedFocusableButtonGen == buttonGen &&
            _cachedFocusableScrollOffset == scrollOffset)
        {
            return _cachedFocusableTargets;
        }

        EmueraEngine engine = Host.Engine;
        IReadOnlyList<ConsoleFocusableTarget> rawTargets = ConsoleButtonNavigator.CollectActiveTargets(
            engine.ConsoleBuffer,
            scene,
            engine.Graphics,
            engine.Sprites,
            filterOccluded: true);

        IReadOnlyList<FocusableTargetDto> mapped = rawTargets.Count == 0
            ? []
            : MapFocusableTargets(rawTargets);

        _cachedFocusableFrameSeq = frameSeq;
        _cachedFocusableButtonGen = buttonGen;
        _cachedFocusableScrollOffset = scrollOffset;
        _cachedFocusableTargets = mapped;
        return mapped;
    }

    private static FocusableTargetDto[] MapFocusableTargets(IReadOnlyList<ConsoleFocusableTarget> rawTargets)
    {
        var result = new FocusableTargetDto[rawTargets.Count];
        Dictionary<string, int>? htmlOcc = null;

        for (int i = 0; i < rawTargets.Count; i++)
        {
            ConsoleFocusableTarget target = rawTargets[i];
            bool isCbg = target.Kind == FocusableTargetKind.CbgButton;
            int? cbgValue = target.CbgButtonValue;
            string displayValue = target.DisplayValue;

            string key;
            if (isCbg)
            {
                key = string.Create(CultureInfo.InvariantCulture, $"cbg:{cbgValue ?? i}");
            }
            else
            {
                htmlOcc ??= new Dictionary<string, int>(StringComparer.Ordinal);
                htmlOcc.TryGetValue(displayValue, out int occ);
                htmlOcc[displayValue] = occ + 1;
                key = string.Create(CultureInfo.InvariantCulture, $"html:{occ}:{displayValue}");
            }

            LogicalRect bounds = target.Bounds;
            LogicalRect drawBounds = target.EffectiveDrawBounds;
            LogicalPoint activation = target.ActivationPoint;
            result[i] = new FocusableTargetDto(
                Key: key,
                DisplayValue: displayValue,
                Left: bounds.X,
                Top: bounds.Y,
                Width: bounds.Width,
                Height: bounds.Height,
                CenterX: bounds.X + bounds.Width * 0.5f,
                CenterY: bounds.Y + bounds.Height * 0.5f,
                ActivationX: activation.X,
                ActivationY: activation.Y,
                IsCbg: isCbg,
                CbgValue: cbgValue,
                TooltipText: target.TooltipText,
                IsVisible: target.IsVisible,
                PreferredScrollOffsetLines: target.PreferredScrollOffsetLines,
                DrawLeft: drawBounds.X,
                DrawTop: drawBounds.Y,
                DrawWidth: drawBounds.Width,
                DrawHeight: drawBounds.Height);
        }

        return result;
    }

    private static byte[] EncodeSpriteFramePng(SpriteResolvedFrame frame)
    {
        int w = Math.Max(1, frame.SourceRect.Width);
        int h = Math.Max(1, frame.SourceRect.Height);

        if (frame.SourceRect.Left == 0 &&
            frame.SourceRect.Top == 0 &&
            frame.Bitmap.Width == w &&
            frame.Bitmap.Height == h)
        {
            return ImageCodecDecoder.EncodeToPng(frame.Bitmap);
        }

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var cropped = new SKBitmap(info);
        using var canvas = new SKCanvas(cropped);
        canvas.Clear(SKColors.Transparent);

        using SKImage srcImg = SKImage.FromBitmap(frame.Bitmap);
        var src = new SKRect(frame.SourceRect.Left, frame.SourceRect.Top, frame.SourceRect.Right, frame.SourceRect.Bottom);
        var dst = new SKRect(0, 0, w, h);
        canvas.DrawImage(srcImg, src, dst, SkiaFrameCompositor.CrispSampling);
        return ImageCodecDecoder.EncodeToPng(cropped);
    }

    private static IReadOnlyList<SessionFontDescriptor> DiscoverCustomFonts(IVirtualFileSystem vfs)
    {
        if (!vfs.DirectoryExists("font"))
        {
            return [];
        }

        var list = new List<SessionFontDescriptor>();
        foreach (string path in vfs.EnumerateFiles("font", "*.*", recursive: true))
        {
            string ext = VfsPathNormalizer.GetExtension(path);
            if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] data = vfs.ReadAllBytes(path);
            if (data.Length == 0)
            {
                continue;
            }

            string stem = Path.GetFileNameWithoutExtension(path);
            string family = stem;
            using (SKData skData = SKData.CreateCopy(data))
            using (SKTypeface? tf = SKTypeface.FromData(skData))
            {
                if (!string.IsNullOrWhiteSpace(tf?.FamilyName))
                {
                    family = tf.FamilyName;
                }
            }

            string normPath = VfsPathNormalizer.Normalize(path);
            list.Add(new SessionFontDescriptor(
                FamilyName: family,
                AliasName: stem,
                VirtualPath: normPath,
                AssetKey: $"vfs:{normPath}",
                IsCrispTileFont: true));
        }

        return list;
    }

    private static string DetectMimeType(string virtualPath) =>
        VfsPathNormalizer.GetExtension(virtualPath).ToLowerInvariant() switch
        {
            ".ttf" => "font/ttf",
            ".otf" => "font/otf",
            ".ttc" => "font/collection",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".ogg" => "audio/ogg",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".flac" => "audio/flac",
            ".m4a" or ".aac" => "audio/mp4",
            _ => "application/octet-stream",
        };
}
