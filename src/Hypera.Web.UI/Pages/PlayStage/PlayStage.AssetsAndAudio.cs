using Hypera.Audio;
using Hypera.Platform.Services;
using Microsoft.JSInterop;

namespace Hypera.Web.UI.Pages;

public partial class PlayStage
{
    private async Task RegisterCustomFontsAsync(
        Guid sessionId,
        Guid userId,
        IReadOnlyList<SessionFontDescriptor> customFonts)
    {
        foreach (SessionFontDescriptor font in customFonts)
        {
            if (font.IsCrispTileFont)
            {
                if (!string.IsNullOrWhiteSpace(font.FamilyName))
                {
                    _customCrispFonts.Add(font.FamilyName);
                }

                if (!string.IsNullOrWhiteSpace(font.AliasName))
                {
                    _customCrispFonts.Add(font.AliasName);
                }
            }

            if (!_registeredFontPaths.Add(font.VirtualPath))
            {
                continue;
            }

            try
            {
                SessionAssetPayload? payload = await SessionManager.ReadSessionAssetAsync(sessionId, userId, font.AssetKey);
                if (payload is null || payload.Data.Length == 0)
                {
                    continue;
                }

                var names = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(font.FamilyName))
                {
                    names.Add(font.FamilyName);
                }

                if (!string.IsNullOrWhiteSpace(font.AliasName) &&
                    !names.Contains(font.AliasName, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(font.AliasName);
                }

                if (names.Count == 0)
                {
                    continue;
                }

                using var ms = new MemoryStream(payload.Data, writable: false);
                using var streamRef = new DotNetStreamReference(ms, leaveOpen: true);
                await Js.InvokeAsync<bool>("hyperaPlayer.registerFontAliasesFromStream", names, streamRef);
            }
            catch
            {
                // Ignore font load errors for non-renderable fonts
            }
        }
    }

    private async Task EnsureSceneAssetsLoadedAsync(
        Guid sessionId,
        Guid userId,
        IReadOnlyList<StageRenderItem> items,
        IReadOnlyDictionary<string, long>? dynamicVersions)
    {
        var keysToLoad = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (StageRenderItem item in items)
        {
            if (item.Kind != StageItemKind.Image)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.AssetKey))
            {
                keysToLoad.Add(item.AssetKey);
            }

            if (!string.IsNullOrEmpty(item.HoverAssetKey))
            {
                keysToLoad.Add(item.HoverAssetKey);
            }
        }

        long elapsedMs = GetCurrentSceneElapsedMs();
        foreach (string key in keysToLoad)
        {
            bool isDirectGraphics = key.StartsWith("g:", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("graphics:", StringComparison.OrdinalIgnoreCase);
            long serverVersion = 0;
            bool hasDynamicVer = dynamicVersions is not null && dynamicVersions.TryGetValue(key, out serverVersion);
            bool alreadyCached = _assetCache.TryGetValue(key, out AssetCacheEntry? existing);

            if (alreadyCached && !existing!.IsAnimated)
            {
                if (hasDynamicVer)
                {
                    // Dynamic sprite or graphics surface: only skip fetch if exact content version is unchanged!
                    if (existing.ContentVersion == serverVersion)
                    {
                        continue;
                    }
                }
                else if (!isDirectGraphics && !existing.IsDynamic)
                {
                    // Pure static file-backed sprite
                    continue;
                }
            }

            await FetchAndRegisterAssetAsync(sessionId, userId, key, elapsedMs);
        }
    }

    private async Task<bool> FetchAndRegisterAssetAsync(
        Guid sessionId,
        Guid userId,
        string assetKey,
        long elapsedMs)
    {
        try
        {
            SessionAssetPayload? payload = await SessionManager.ReadSessionAssetAsync(sessionId, userId, assetKey, elapsedMs);
            if (payload is null && assetKey.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase))
            {
                string raw = assetKey["sprite:".Length..];
                payload = await SessionManager.ReadSessionAssetAsync(sessionId, userId, raw, elapsedMs);
            }

            if (payload is null || payload.Data.Length == 0)
            {
                return false;
            }

            using var ms = new MemoryStream(payload.Data, writable: false);
            using var streamRef = new DotNetStreamReference(ms, leaveOpen: true);
            string? blobUrl = await Js.InvokeAsync<string?>(
                "hyperaPlayer.registerAssetFromStream",
                assetKey,
                payload.MimeType,
                streamRef);

            if (!string.IsNullOrEmpty(blobUrl))
            {
                _assetCache[assetKey] = new AssetCacheEntry(
                    blobUrl,
                    payload.Width,
                    payload.Height,
                    payload.IsAnimated,
                    payload.IsDynamic,
                    payload.ContentVersion);
                return true;
            }
        }
        catch
        {
            // Ignore transient JS interop or missing asset errors
        }

        return false;
    }

    private async Task SyncWebAudioAsync(Guid sessionId, Guid userId, WebAudioStateSnapshot audio)
    {
        bool firstSyncForSession = _audioSyncedSessionId != sessionId;
        _audioSyncedSessionId = sessionId;

        if (audio.RecentEvents.Count > 0)
        {
            foreach (WebAudioEvent ev in audio.RecentEvents)
            {
                if (ev.SequenceId <= _lastAudioEventSeq)
                {
                    continue;
                }

                await ApplyAudioEventAsync(sessionId, userId, ev);
            }
        }
        else if (firstSyncForSession)
        {
            if (audio.Bgm.IsPlaying && !string.IsNullOrWhiteSpace(audio.Bgm.VirtualPath))
            {
                string? key = await EnsureAudioAssetCachedAsync(sessionId, userId, audio.Bgm.VirtualPath);
                if (key is not null)
                {
                    await TryJsVoidAsync("hyperaPlayer.playBgmCached", key, audio.Bgm.Volume, audio.Bgm.IsLooping);
                }
            }

            for (int ch = 0; ch < audio.SoundEffects.Count; ch++)
            {
                AudioChannelSnapshot se = audio.SoundEffects[ch];
                if (se.IsPlaying && !string.IsNullOrWhiteSpace(se.VirtualPath))
                {
                    string? key = await EnsureAudioAssetCachedAsync(sessionId, userId, se.VirtualPath);
                    if (key is not null)
                    {
                        await TryJsVoidAsync("hyperaPlayer.playSeCached", ch, key, se.Volume, se.IsLooping);
                    }
                }
            }
        }

        _lastAudioEventSeq = audio.LatestSequenceId;
    }

    private async Task ApplyAudioEventAsync(Guid sessionId, Guid userId, WebAudioEvent ev)
    {
        switch (ev.Kind)
        {
            case WebAudioEventKind.PlayBgm when !string.IsNullOrWhiteSpace(ev.VirtualPath):
            {
                string? key = await EnsureAudioAssetCachedAsync(sessionId, userId, ev.VirtualPath);
                if (key is not null)
                {
                    await TryJsVoidAsync("hyperaPlayer.playBgmCached", key, ev.Volume, ev.IsLooping);
                }

                break;
            }

            case WebAudioEventKind.StopBgm:
                await TryJsVoidAsync("hyperaPlayer.stopBgm");
                break;

            case WebAudioEventKind.SetBgmVolume:
                await TryJsVoidAsync("hyperaPlayer.setBgmVolume", ev.Volume, ev.DurationMs);
                break;

            case WebAudioEventKind.PlaySoundEffect when !string.IsNullOrWhiteSpace(ev.VirtualPath):
            {
                string? key = await EnsureAudioAssetCachedAsync(sessionId, userId, ev.VirtualPath);
                if (key is not null)
                {
                    await TryJsVoidAsync("hyperaPlayer.playSeCached", ev.ChannelIndex, key, ev.Volume, ev.IsLooping);
                }

                break;
            }

            case WebAudioEventKind.PlaySoundEffectData when !string.IsNullOrWhiteSpace(ev.InlineAudioBase64):
            {
                string mime = ev.Format switch
                {
                    AudioContainerFormat.Mp3 => "audio/mpeg",
                    AudioContainerFormat.Ogg => "audio/ogg",
                    AudioContainerFormat.Flac => "audio/flac",
                    AudioContainerFormat.M4a => "audio/mp4",
                    _ => "audio/wav",
                };
                await TryJsVoidAsync("hyperaPlayer.playSeData", ev.ChannelIndex, ev.InlineAudioBase64, mime, ev.Volume);
                break;
            }

            case WebAudioEventKind.StopSoundEffect:
                await TryJsVoidAsync("hyperaPlayer.stopSe", ev.ChannelIndex);
                break;

            case WebAudioEventKind.StopAllSoundEffects:
                await TryJsVoidAsync("hyperaPlayer.stopAllSe");
                break;

            case WebAudioEventKind.SetSoundEffectVolume:
                await TryJsVoidAsync("hyperaPlayer.setSeVolume", ev.ChannelIndex, ev.Volume, ev.DurationMs);
                break;
        }
    }

    private async Task<string?> EnsureAudioAssetCachedAsync(Guid sessionId, Guid userId, string virtualPath)
    {
        string cacheKey = $"audio:{virtualPath}";
        if (_cachedAudioKeys.Contains(cacheKey))
        {
            return cacheKey;
        }

        try
        {
            SessionAssetPayload? payload = await SessionManager.ReadSessionAssetAsync(sessionId, userId, virtualPath);
            if (payload is null || payload.Data.Length == 0)
            {
                return null;
            }

            using var ms = new MemoryStream(payload.Data, writable: false);
            using var streamRef = new DotNetStreamReference(ms, leaveOpen: true);
            string? url = await Js.InvokeAsync<string?>(
                "hyperaPlayer.registerAssetFromStream",
                cacheKey,
                payload.MimeType,
                streamRef);

            if (!string.IsNullOrEmpty(url))
            {
                _cachedAudioKeys.Add(cacheKey);
                return cacheKey;
            }
        }
        catch
        {
            // Ignore audio asset fetch failure
        }

        return null;
    }

    private bool HasVisibleAnimatedAssets()
    {
        for (int i = 0; i < _renderItems.Count; i++)
        {
            StageRenderItem item = _renderItems[i];
            if (item.Kind != StageItemKind.Image)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.AssetKey) &&
                _assetCache.TryGetValue(item.AssetKey, out AssetCacheEntry? asset) &&
                asset.IsAnimated)
            {
                return true;
            }

            if (!string.IsNullOrEmpty(item.HoverAssetKey) &&
                _assetCache.TryGetValue(item.HoverAssetKey, out AssetCacheEntry? hoverAsset) &&
                hoverAsset.IsAnimated)
            {
                return true;
            }
        }

        return false;
    }

    private long GetCurrentSceneElapsedMs() =>
        _renderState is null
            ? _animationClock.ElapsedMilliseconds
            : _renderState.Scene.ElapsedAnimationMs + Math.Max(0L, _animationClock.ElapsedMilliseconds - _sceneSnapshotLocalMs);

    private string? GetActiveOverlayCss() =>
        _renderState is null ? null : FormatOverlayCss(_renderState.Scene, GetCurrentSceneElapsedMs());

    private bool HasActiveOverlayTransition() =>
        _renderState?.Scene.HasActiveTransition(GetCurrentSceneElapsedMs()) == true;

    private void UpdateAnimationLoop()
    {
        bool hasAnimated = HasVisibleAnimatedAssets();
        bool hasTransition = HasActiveOverlayTransition();
        if (!hasAnimated && !hasTransition && !_wasOverlayTransitionActive)
        {
            StopAnimationLoop();
            return;
        }

        if (_animCts is not null || _disposed)
        {
            return;
        }

        _animCts = new CancellationTokenSource();
        CancellationToken ct = _animCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
                while (await timer.WaitForNextTickAsync(ct))
                {
                    await InvokeAsync(RefreshAnimatedAssetsAsync);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on stop/dispose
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

    internal async Task RefreshAnimatedAssetsAsync()
    {
        if (_disposed || _renderState is null || !Ui.IsAuthenticated)
        {
            return;
        }

        var animatedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _renderItems.Count; i++)
        {
            StageRenderItem item = _renderItems[i];
            if (item.Kind != StageItemKind.Image)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.AssetKey) &&
                _assetCache.TryGetValue(item.AssetKey, out AssetCacheEntry? asset) &&
                asset.IsAnimated)
            {
                animatedKeys.Add(item.AssetKey);
            }

            if (!string.IsNullOrEmpty(item.HoverAssetKey) &&
                _assetCache.TryGetValue(item.HoverAssetKey, out AssetCacheEntry? hoverAsset) &&
                hoverAsset.IsAnimated)
            {
                animatedKeys.Add(item.HoverAssetKey);
            }
        }

        bool hasTransition = HasActiveOverlayTransition();
        if (animatedKeys.Count == 0 && !hasTransition && !_wasOverlayTransitionActive)
        {
            StopAnimationLoop();
            return;
        }

        bool needsRender = hasTransition || _wasOverlayTransitionActive;
        long localNow = _animationClock.ElapsedMilliseconds;
        if (animatedKeys.Count > 0 && localNow - _lastAnimatedAssetFetchMs >= 100)
        {
            _lastAnimatedAssetFetchMs = localNow;
            Guid sid = _renderState.Summary.SessionId;
            Guid uid = Ui.CurrentUser!.Id;
            long elapsedMs = GetCurrentSceneElapsedMs();

            bool anyAnimatedAssetUpdated = false;
            foreach (string key in animatedKeys)
            {
                if (_disposed || _renderState is null || _renderState.Summary.SessionId != sid)
                {
                    return;
                }

                if (await FetchAndRegisterAssetAsync(sid, uid, key, elapsedMs))
                {
                    anyAnimatedAssetUpdated = true;
                }
            }

            if (_disposed || _renderState is null || _renderState.Summary.SessionId != sid)
            {
                return;
            }

            if (anyAnimatedAssetUpdated)
            {
                ResolveImageStyles(_renderItems, _renderState.Scene.Viewport, _assetCache);
                _sceneRenderVersion++;
                needsRender = true;
            }
        }

        _wasOverlayTransitionActive = hasTransition;
        if (needsRender)
        {
            StateHasChanged();
        }

        if (animatedKeys.Count == 0 && !hasTransition)
        {
            StopAnimationLoop();
        }
    }

    private void StopAnimationLoop()
    {
        if (_animCts is not null)
        {
            _animCts.Cancel();
            _animCts.Dispose();
            _animCts = null;
        }
    }
}
