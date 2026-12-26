using System.Globalization;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using SkiaSharp;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    public async Task<RuntimeSessionRenderState?> GetSessionRenderStateAsync(
        Guid sessionId,
        Guid userId,
        long elapsedAnimationMs = 0,
        long afterAudioEventSequence = 0,
        bool acknowledgeFrame = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session) || session.IsDisposed)
        {
            return null;
        }

        EnsureSessionOwner(session, userId);

        long frameSeq;
        RuntimeSessionRenderState state;
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.IsDisposed)
            {
                return null;
            }

            session.Touch();
            state = CaptureRenderStateLocked(
                session,
                elapsedAnimationMs: elapsedAnimationMs,
                afterAudioEventSequence: afterAudioEventSequence);
            frameSeq = state.FrameSequence;
        }
        finally
        {
            session.Gate.Release();
        }

        if (acknowledgeFrame && frameSeq > 0)
        {
            session.AcknowledgeFrame(frameSeq);
        }

        return state;
    }

    private static RuntimeSessionRenderState CaptureRenderStateLocked(
        ManagedSession session,
        long elapsedAnimationMs = 0,
        long afterAudioEventSequence = 0,
        ConsoleScene? preCapturedScene = null)
    {
        EmueraEngine engine = session.Host.Engine;
        ConsoleScene scene;
        if (preCapturedScene is not null)
        {
            scene = preCapturedScene;
        }
        else
        {
            long effectiveElapsedMs = elapsedAnimationMs > 0 ? elapsedAnimationMs : session.ElapsedAnimationMs;
            engine.ElapsedAnimationMs = effectiveElapsedMs;
            scene = engine.ConsoleBuffer.CaptureScene(
                elapsedAnimationMs: effectiveElapsedMs,
                includeDynamicAssetVersions: true);
        }

        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        WebAudioStateSnapshot audio = session.AudioTracker.CaptureState(afterAudioEventSequence);
        long frameSeq = session.CurrentPublishedFrameSequence;
        InputRequest? pendingInput = engine.PendingInputRequest;
        IReadOnlyList<FocusableTargetDto> focusableTargets = session.GetOrComputeFocusableTargetsLocked(scene, frameSeq);
        bool isButtonOnlyInput = engine.Status == EngineStepStatus.WaitingInput && pendingInput is { IsButtonOnly: true };

        return new RuntimeSessionRenderState(
            Summary: session.BuildSummary(),
            Scene: scene,
            VisibleLineTops: lineTops,
            PendingInput: pendingInput,
            Audio: audio,
            CustomFonts: session.CustomFonts,
            FaultMessage: session.EffectiveFaultMessage,
            AutoRolledBackOnFault: session.LastFaultAutoRolledBack,
            DynamicAssetVersions: scene.DynamicAssetVersions,
            ScrollOffsetLines: engine.ConsoleBuffer.ScrollOffsetLines,
            MaxScrollOffsetLines: engine.ConsoleBuffer.MaxScrollOffsetLines,
            FrameSequence: frameSeq,
            FocusableTargets: focusableTargets,
            IsButtonOnlyInput: isButtonOnlyInput);
    }

    public ISessionFrameSubscription SubscribeSessionFrames(
        Guid sessionId,
        Guid userId,
        bool requireExplicitAck = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);
        return session.AddFrameSubscription(requireExplicitAck);
    }

    public Task AcknowledgeSessionFrameAsync(
        Guid sessionId,
        Guid userId,
        long frameSequence,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (_sessionsById.TryGetValue(sessionId, out ManagedSession? session) && !session.IsDisposed)
        {
            EnsureSessionOwner(session, userId);
            session.AcknowledgeFrame(frameSequence);
        }

        return Task.CompletedTask;
    }

    public async Task<SessionAssetPayload?> ReadSessionAssetAsync(
        Guid sessionId,
        Guid userId,
        string assetKey,
        long elapsedAnimationMs = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return null;
        }

        if (!_sessionsById.TryGetValue(sessionId, out ManagedSession? session) || session.IsDisposed)
        {
            return null;
        }

        EnsureSessionOwner(session, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.IsDisposed)
            {
                return null;
            }

            session.Touch();
            return ResolveAssetLocked(session, assetKey.Trim(), elapsedAnimationMs);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<byte[]> RenderFramePngAsync(
        Guid sessionId,
        Guid userId,
        int? physicalWidth = null,
        int? physicalHeight = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();

            EmueraEngine engine = session.Host.Engine;
            long effectiveElapsedMs = session.ElapsedAnimationMs;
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
        finally
        {
            session.Gate.Release();
        }
    }

    private static SessionAssetPayload? ResolveAssetLocked(
        ManagedSession session,
        string assetKey,
        long elapsedAnimationMs)
    {
        EmueraEngine engine = session.Host.Engine;

        if (assetKey.StartsWith("g:", StringComparison.OrdinalIgnoreCase) ||
            assetKey.StartsWith("graphics:", StringComparison.OrdinalIgnoreCase))
        {
            int colon = assetKey.IndexOf(':');
            if (int.TryParse(assetKey[(colon + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int gId) &&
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

        if (assetKey.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase))
        {
            string spriteName = assetKey["sprite:".Length..].Trim();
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

        if (assetKey.StartsWith("font:", StringComparison.OrdinalIgnoreCase))
        {
            string query = assetKey["font:".Length..].Trim();
            SessionFontDescriptor? matchedFont = session.CustomFonts.FirstOrDefault(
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

        string vfsPath = assetKey.StartsWith("vfs:", StringComparison.OrdinalIgnoreCase)
            ? assetKey["vfs:".Length..].Trim()
            : assetKey;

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
