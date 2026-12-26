#pragma warning disable BL0006
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Web.UI;
using Hypera.Web.UI.Components;
using Hypera.Web.UI.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class PlayStageSceneSurfaceTests
{
    [Fact]
    public void PrecomputedStyles_MatchStyleBuilders_ForAllItemKindsAndHoverDimensions()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(640, 360, 16, 16);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        console.SetBackgroundImage("BG_SPR", depth: 10, opacity: 0.5f);
        console.SetBackgroundImageTransform(depth: 10, offsetX: 12, offsetY: -6, scalePercent: 120, rotationDegrees: 15, opacity: 200);
        console.SetTextOutline(0x112233u, width: 2);
        console.SetTextBackground(0x445566u, opacity: 180);
        console.PrintLine("PLAIN_TEXT");
        console.SetTextOutline(0u, width: 0);
        console.SetTextBackground(0u, opacity: 0);
        console.HtmlPrint(
            "<button value='99' title='Btn tip'>[BTN]</button>" +
            "<nonbutton title='Tip text'>[TIP]</nonbutton>" +
            "<font bcolor='#00FFAA'><button value='7' title='Shape btn'><shape type='rect' param='24px,12px' color='#AA2244'/></button></font>" +
            "<shape type='rect' param='14px,8px' color='#334455'/>" +
            "<img src='INLINE_IMG' srcb='INLINE_HOVER' width='40px' height='20px'/>" +
            "<div display='absolute' xpos='10px' ypos='20px' width='80px' height='60px' border='4px' bcolor='#AABBCC' radius='6px' color='#102030'>" +
            "<img src='CLIP_IMG' width='120px' height='50px'/></div>");

        ConsoleScene baseScene = console.CaptureScene();
        ConsoleScene scene = baseScene with
        {
            CbgLayers =
            [
                new CbgLayer(
                    SpriteName: "CBG_DIFF",
                    GraphicsId: null,
                    X: 10,
                    Y: 20,
                    Depth: 5,
                    IsButton: true,
                    HoverSpriteName: "CBG_DIFF_HOVER",
                    Tooltip: "Diff hover"),
                new CbgLayer(
                    SpriteName: "CBG_SAME",
                    GraphicsId: null,
                    X: 30,
                    Y: 40,
                    Depth: 4,
                    IsButton: true,
                    HoverSpriteName: "CBG_SAME_HOVER",
                    Tooltip: "Same hover"),
            ],
        };

        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        List<PlayStage.StageRenderItem> items = PlayStage.BuildRenderItems(scene, lineTops);

        var assetCache = new Dictionary<string, PlayStage.AssetCacheEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["sprite:BG_SPR"] = new("blob:bg", 640, 360, false, false, 1),
            ["sprite:INLINE_IMG"] = new("blob:inline", 40, 20, false, false, 1),
            ["sprite:INLINE_HOVER"] = new("blob:inline-hover", 80, 40, false, false, 1),
            ["sprite:CLIP_IMG"] = new("blob:clip", 120, 50, false, false, 1),
            ["sprite:CBG_DIFF"] = new("blob:cbg-diff", 32, 16, false, false, 1),
            ["sprite:CBG_DIFF_HOVER"] = new("blob:cbg-diff-hover", 64, 48, false, false, 1),
            ["sprite:CBG_SAME"] = new("blob:cbg-same", 24, 24, false, false, 1),
            ["sprite:CBG_SAME_HOVER"] = new("blob:cbg-same-hover", 24, 24, false, false, 1),
        };

        PlayStage.ResolveImageStyles(items, vp, assetCache);

        Assert.Contains(items, i => i.Kind == PlayStage.StageItemKind.Text);
        Assert.Contains(items, i => i.Kind == PlayStage.StageItemKind.Button);
        Assert.Contains(items, i => i.Kind == PlayStage.StageItemKind.Shape);
        Assert.Contains(items, i => i.Kind == PlayStage.StageItemKind.DivBox);
        Assert.Contains(items, i => i.Kind == PlayStage.StageItemKind.Image);

        foreach (PlayStage.StageRenderItem item in items)
        {
            switch (item.Kind)
            {
                case PlayStage.StageItemKind.Text:
                    Assert.Equal(PlayStage.BuildTextClass("hypera-op hypera-op-text", item), item.CssClass);
                    Assert.Equal(PlayStage.BuildTextStyle(item), item.InlineStyle);
                    break;

                case PlayStage.StageItemKind.Button:
                    Assert.Equal(PlayStage.BuildTextClass("hypera-op hypera-op-button", item), item.CssClass);
                    Assert.Equal(PlayStage.BuildTextStyle(item), item.InlineStyle);
                    break;

                case PlayStage.StageItemKind.Shape:
                    Assert.Equal(PlayStage.BuildShapeClass(item), item.CssClass);
                    Assert.Equal(PlayStage.BuildShapeStyle(item), item.InlineStyle);
                    break;

                case PlayStage.StageItemKind.DivBox:
                    Assert.Equal("hypera-op hypera-op-div", item.CssClass);
                    Assert.Equal(PlayStage.BuildDivStyle(item), item.InlineStyle);
                    break;

                case PlayStage.StageItemKind.Image:
                    Assert.Equal(PlayStage.BuildImageClass(item), item.CssClass);
                    PlayStage.AssetCacheEntry normalAsset = assetCache[item.AssetKey!];
                    Assert.Equal(normalAsset.BlobUrl, item.ResolvedAssetUrl);
                    Assert.Equal(PlayStage.BuildImageStyle(item, normalAsset, vp), item.InlineStyle);

                    if (!string.IsNullOrEmpty(item.HoverAssetKey))
                    {
                        PlayStage.AssetCacheEntry hoverAsset = assetCache[item.HoverAssetKey];
                        Assert.Equal(hoverAsset.BlobUrl, item.ResolvedHoverAssetUrl);
                        Assert.Equal(PlayStage.BuildImageStyle(item, hoverAsset, vp), item.HoverInlineStyle);
                    }
                    else
                    {
                        Assert.Null(item.HoverInlineStyle);
                        Assert.Null(item.ResolvedHoverAssetUrl);
                    }

                    break;
            }
        }

        PlayStage.StageRenderItem diffCbg = Assert.Single(items, i => i.AssetKey == "sprite:CBG_DIFF");
        Assert.NotEqual(diffCbg.InlineStyle, diffCbg.HoverInlineStyle);
        Assert.Contains("width:32px;height:16px;", diffCbg.InlineStyle, StringComparison.Ordinal);
        Assert.Contains("width:64px;height:48px;", diffCbg.HoverInlineStyle, StringComparison.Ordinal);

        PlayStage.StageRenderItem sameCbg = Assert.Single(items, i => i.AssetKey == "sprite:CBG_SAME");
        Assert.Same(sameCbg.InlineStyle, sameCbg.HoverInlineStyle);
    }

    [Fact]
    public async Task PlayStageSceneSurface_ZeroRerenders_OnTimeoutTicks_OverlayFadeTicks_AndTextInputKeystrokes()
    {
        await RunWithTempDataRootAsync("hypera_scene_memo_", async dataRoot =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHyperaPlatformCore(opts =>
            {
                opts.HostMode = PlatformHostMode.SingleUserLocalAdmin;
                opts.DataRootDirectory = dataRoot;
            });
            services.AddSingleton<IRuntimeSessionManager>(sp => new InterceptingSessionManager(
                sp.GetRequiredService<RuntimeSessionManager>(),
                transformState: state =>
                {
                    if (state is null)
                    {
                        return null;
                    }

                    // Attach an active 2.5s overlay fade so the 30 Hz animation loop ticks alongside the 10 Hz timeout timer.
                    ConsoleScene withOverlay = state.Scene with
                    {
                        Overlay = new ColorTransition(0x00000010u, 0x000000C8u, StartMs: 0, DurationMs: 2500),
                    };
                    return state with { Scene = withOverlay };
                }));
            services.AddHyperaWebUi();
            services.AddSingleton<IJSRuntime, FakeJsRuntime>();
            services.AddSingleton<NavigationManager, FakeNavigationManager>();

            await using ServiceProvider sp = services.BuildServiceProvider();
            await sp.InitializeHyperaPlatformDatabaseAsync();

            Guid appId = await PublishErbAppAsync(
                sp,
                "MemoizedSurfaceApp",
                """
                @SYSTEM_TITLE
                PRINTL MEMO_SCENE_READY
                PRINTBUTTON "[CHOICE_1]", 1
                PRINTL
                TINPUT 2500, 0, 1
                PRINTL DONE
                QUIT
                """);

            await using var scope = sp.CreateAsyncScope();
            using var renderer = new TrackingTestRenderer(scope.ServiceProvider);

            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            renderer.BatchApplied += () =>
            {
                if (renderer.GetAllText().Contains("MEMO_SCENE_READY", StringComparison.Ordinal) &&
                    renderer.FindElementByClass("hypera-play-input") is not null &&
                    renderer.FindElementByClass("hypera-op-overlay") is not null)
                {
                    readyTcs.TrySetResult();
                }
            };

            PlayStageTestHost? host = null;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                host = await renderer.MountAndRenderAsync<PlayStageTestHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(PlayStageTestHost.AppId)] = appId,
                }));
            });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await readyTcs.Task.WaitAsync(cts.Token);

            // Allow initial post-render settle to finish before measuring ticks.
            await Task.Delay(50, cts.Token);

            int playStageBeforeTicks = renderer.GetRenderCount<PlayStage>();
            int surfaceBeforeTicks = renderer.GetRenderCount<PlayStageSceneSurface>();
            Assert.True(surfaceBeforeTicks >= 1, "Expected PlayStageSceneSurface to have rendered initially.");

            // Wait for multiple 10 Hz countdown ticks and 30 Hz overlay fade ticks.
            await Task.Delay(350, cts.Token);

            int playStageAfterTicks = renderer.GetRenderCount<PlayStage>();
            int surfaceAfterTicks = renderer.GetRenderCount<PlayStageSceneSurface>();

            Assert.True(
                playStageAfterTicks - playStageBeforeTicks >= 3,
                $"Expected multiple PlayStage renders from 10 Hz timeout and 30 Hz overlay ticks, got {playStageAfterTicks - playStageBeforeTicks}.");
            Assert.Equal(surfaceBeforeTicks, surfaceAfterTicks);

            // Now dispatch @oninput keystrokes to the text box and verify zero PlayStageSceneSurface re-renders.
            int playStageBeforeInput = renderer.GetRenderCount<PlayStage>();
            int surfaceBeforeInput = renderer.GetRenderCount<PlayStageSceneSurface>();

            foreach (string typed in new[] { "1", "12", "123" })
            {
                await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    RenderedElementSnapshot? input = renderer.FindElementByClass("hypera-play-input");
                    Assert.NotNull(input);
                    ulong handlerId = input!.GetEventHandlerId("oninput");
                    Assert.True(handlerId != 0, "Expected oninput handler on hypera-play-input.");
                    await renderer.DispatchDomEventAsync(handlerId, new ChangeEventArgs { Value = typed });
                });
            }

            int playStageAfterInput = renderer.GetRenderCount<PlayStage>();
            int surfaceAfterInput = renderer.GetRenderCount<PlayStageSceneSurface>();

            Assert.True(
                playStageAfterInput - playStageBeforeInput >= 3,
                $"Expected PlayStage to re-render for text box keystrokes, got {playStageAfterInput - playStageBeforeInput}.");
            Assert.Equal(surfaceBeforeInput, surfaceAfterInput);

            await DisposeHostAsync(renderer, host);
            renderer.ThrowIfUnhandledException();
        });
    }

    [Fact]
    public async Task PlayStageSceneSurface_HoverImageWithHoverAssetKey_SwapsSrcAndDimensions_WithoutParentPlayStageRender()
    {
        await RunWithTempDataRootAsync("hypera_scene_hover_", async dataRoot =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHyperaPlatformCore(opts =>
            {
                opts.HostMode = PlatformHostMode.SingleUserLocalAdmin;
                opts.DataRootDirectory = dataRoot;
            });
            services.AddHyperaWebUi();
            services.AddSingleton<IJSRuntime, FakeJsRuntime>();
            services.AddSingleton<NavigationManager, FakeNavigationManager>();

            await using ServiceProvider sp = services.BuildServiceProvider();
            await sp.InitializeHyperaPlatformDatabaseAsync();

            Guid appId = await PublishErbAppAsync(
                sp,
                "HoverSurfaceApp",
                """
                @SYSTEM_TITLE
                LOCAL = GCREATE(1, 32, 16)
                LOCAL = GCLEAR(1, 0xFF112233)
                LOCAL = SPRITECREATE("NORMAL_SPR", 1, 0, 0, 32, 16)
                LOCAL = GCREATE(2, 64, 48)
                LOCAL = GCLEAR(2, 0xFF445566)
                LOCAL = SPRITECREATE("HOVER_SPR", 2, 0, 0, 64, 48)
                LOCAL = CBGSETBUTTONSPRITE(10, "NORMAL_SPR", "HOVER_SPR", 10, 20, -1)
                PRINTL HOVER_READY
                INPUT
                QUIT
                """);

            await using var scope = sp.CreateAsyncScope();
            using var renderer = new TrackingTestRenderer(scope.ServiceProvider);

            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            renderer.BatchApplied += () =>
            {
                if (renderer.GetAllText().Contains("HOVER_READY", StringComparison.Ordinal) &&
                    renderer.FindElementByTag("img") is not null)
                {
                    readyTcs.TrySetResult();
                }
            };

            PlayStageTestHost? host = null;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                host = await renderer.MountAndRenderAsync<PlayStageTestHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(PlayStageTestHost.AppId)] = appId,
                }));
            });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await readyTcs.Task.WaitAsync(cts.Token);

            RenderedElementSnapshot? initialImg = renderer.FindElementByTag("img");
            Assert.NotNull(initialImg);
            string normalSrc = initialImg!.GetAttribute("src")!;
            string normalStyle = initialImg.GetAttribute("style")!;
            Assert.False(string.IsNullOrEmpty(normalSrc));
            Assert.Contains("width:32px;height:16px;", normalStyle, StringComparison.Ordinal);

            int playStageBeforeHover = renderer.GetRenderCount<PlayStage>();
            int surfaceBeforeHover = renderer.GetRenderCount<PlayStageSceneSurface>();

            // Hover enter -> swaps src and dimensions, only PlayStageSceneSurface renders.
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                ulong enterHandler = initialImg.GetEventHandlerId("onmouseenter");
                Assert.True(enterHandler != 0, "Expected onmouseenter handler on image.");
                await renderer.DispatchDomEventAsync(enterHandler, new MouseEventArgs());
            });

            Assert.Equal(playStageBeforeHover, renderer.GetRenderCount<PlayStage>());
            Assert.Equal(surfaceBeforeHover + 1, renderer.GetRenderCount<PlayStageSceneSurface>());

            RenderedElementSnapshot? hoveredImg = renderer.FindElementByTag("img");
            Assert.NotNull(hoveredImg);
            string hoverSrc = hoveredImg!.GetAttribute("src")!;
            string hoverStyle = hoveredImg.GetAttribute("style")!;
            Assert.NotEqual(normalSrc, hoverSrc);
            Assert.Contains("width:64px;height:48px;", hoverStyle, StringComparison.Ordinal);

            // Hover leave -> restores normal src and dimensions, still zero parent PlayStage renders.
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                ulong leaveHandler = hoveredImg.GetEventHandlerId("onmouseleave");
                Assert.True(leaveHandler != 0, "Expected onmouseleave handler on image.");
                await renderer.DispatchDomEventAsync(leaveHandler, new MouseEventArgs());
            });

            Assert.Equal(playStageBeforeHover, renderer.GetRenderCount<PlayStage>());
            Assert.Equal(surfaceBeforeHover + 2, renderer.GetRenderCount<PlayStageSceneSurface>());

            RenderedElementSnapshot? restoredImg = renderer.FindElementByTag("img");
            Assert.NotNull(restoredImg);
            Assert.Equal(normalSrc, restoredImg!.GetAttribute("src"));
            Assert.Equal(normalStyle, restoredImg.GetAttribute("style"));

            await DisposeHostAsync(renderer, host);
            renderer.ThrowIfUnhandledException();
        });
    }

    [Fact]
    public async Task PlayStageSceneSurface_AnimatedImageAndButtonClick_UpdateSceneAndForwardInput()
    {
        await RunWithTempDataRootAsync("hypera_scene_anim_", async dataRoot =>
        {
            long animVersion = 0;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHyperaPlatformCore(opts =>
            {
                opts.HostMode = PlatformHostMode.SingleUserLocalAdmin;
                opts.DataRootDirectory = dataRoot;
            });
            services.AddSingleton<IRuntimeSessionManager>(sp => new InterceptingSessionManager(
                sp.GetRequiredService<RuntimeSessionManager>(),
                transformAsset: (key, payload) =>
                {
                    if (payload is not null && key.Contains("ANIM_SPR", StringComparison.OrdinalIgnoreCase))
                    {
                        return payload with
                        {
                            IsAnimated = true,
                            ContentVersion = Interlocked.Increment(ref animVersion),
                        };
                    }

                    return payload;
                }));
            services.AddHyperaWebUi();
            services.AddSingleton<IJSRuntime, FakeJsRuntime>();
            services.AddSingleton<NavigationManager, FakeNavigationManager>();

            await using ServiceProvider sp = services.BuildServiceProvider();
            await sp.InitializeHyperaPlatformDatabaseAsync();

            Guid appId = await PublishErbAppAsync(
                sp,
                "AnimAndClickApp",
                """
                @SYSTEM_TITLE
                LOCAL = GCREATE(1, 16, 16)
                LOCAL = GCLEAR(1, 0xFF224466)
                LOCAL = SPRITECREATE("ANIM_SPR", 1, 0, 0, 16, 16)
                HTML_PRINT "<img src='ANIM_SPR'>"
                PRINTBUTTON "[ADVANCE_BTN]", 77
                PRINTL
                INPUT
                PRINTFORML CLICK_RESULT_{RESULT}
                INPUT
                QUIT
                """);

            await using var scope = sp.CreateAsyncScope();
            using var renderer = new TrackingTestRenderer(scope.ServiceProvider);

            string? initialImgSrc = null;
            var initialReadyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var animatedUpdatedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clickedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            renderer.BatchApplied += () =>
            {
                string text = renderer.GetAllText();
                RenderedElementSnapshot? img = renderer.FindElementByTag("img");
                string? src = img?.GetAttribute("src");

                if (initialImgSrc is null && !string.IsNullOrEmpty(src) && text.Contains("[ADVANCE_BTN]", StringComparison.Ordinal))
                {
                    initialImgSrc = src;
                    initialReadyTcs.TrySetResult();
                }
                else if (initialImgSrc is not null && !string.IsNullOrEmpty(src) && !string.Equals(src, initialImgSrc, StringComparison.Ordinal))
                {
                    animatedUpdatedTcs.TrySetResult(src);
                }

                if (text.Contains("CLICK_RESULT_77", StringComparison.Ordinal))
                {
                    clickedTcs.TrySetResult(text);
                }
            };

            PlayStageTestHost? host = null;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                host = await renderer.MountAndRenderAsync<PlayStageTestHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(PlayStageTestHost.AppId)] = appId,
                }));
            });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await initialReadyTcs.Task.WaitAsync(cts.Token);

            // Animated sprite tick (~100ms) should increment SceneRenderVersion and update the <img> src.
            string nextSrc = await animatedUpdatedTcs.Task.WaitAsync(cts.Token);
            Assert.NotEqual(initialImgSrc, nextSrc);

            // Clicking the button inside PlayStageSceneSurface forwards to PlayStage.OnButtonClickAsync.
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                RenderedElementSnapshot? btn = renderer.FindElementByClass("hypera-op-button");
                Assert.NotNull(btn);
                ulong clickHandler = btn!.GetEventHandlerId("onclick");
                Assert.True(clickHandler != 0, "Expected onclick handler on hypera-op-button.");
                await renderer.DispatchDomEventAsync(clickHandler, new MouseEventArgs { Button = 0 });
            });

            string afterClickText = await clickedTcs.Task.WaitAsync(cts.Token);
            Assert.Contains("CLICK_RESULT_77", afterClickText, StringComparison.Ordinal);

            await DisposeHostAsync(renderer, host);
            renderer.ThrowIfUnhandledException();
        });
    }

    [Fact]
    public async Task RefreshAnimatedAssetsAsync_ExitsCleanlyWithoutThrowing_WhenDisposedOrRenderStateChangesMidFetch()
    {
        await RunWithTempDataRootAsync("hypera_scene_anim_race_", async dataRoot =>
        {
            long animVersion = 0;
            int gateArmed = 0;
            Guid gatedSessionId = Guid.Empty;
            var fetchedKeysAfterGate = new ConcurrentQueue<string>();
            TaskCompletionSource<string>? fetchStartedTcs = null;
            TaskCompletionSource? releaseFetchTcs = null;

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHyperaPlatformCore(opts =>
            {
                opts.HostMode = PlatformHostMode.SingleUserLocalAdmin;
                opts.DataRootDirectory = dataRoot;
            });
            services.AddSingleton<IRuntimeSessionManager>(sp => new InterceptingSessionManager(
                sp.GetRequiredService<RuntimeSessionManager>(),
                transformAsset: (key, payload) =>
                {
                    if (payload is not null && key.Contains("ANIM_SPR", StringComparison.OrdinalIgnoreCase))
                    {
                        return payload with
                        {
                            IsAnimated = true,
                            ContentVersion = Interlocked.Increment(ref animVersion),
                        };
                    }

                    return payload;
                },
                beforeReadAssetAsync: async (sid, key) =>
                {
                    if (Volatile.Read(ref gateArmed) == 0 ||
                        sid != gatedSessionId ||
                        !key.Contains("ANIM_SPR", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    if (Interlocked.CompareExchange(ref gateArmed, 2, 1) == 1)
                    {
                        fetchStartedTcs?.TrySetResult(key);
                        if (releaseFetchTcs is not null)
                        {
                            await releaseFetchTcs.Task;
                        }
                    }
                    else
                    {
                        fetchedKeysAfterGate.Enqueue(key);
                    }
                }));
            services.AddHyperaWebUi();
            services.AddSingleton<IJSRuntime, FakeJsRuntime>();
            services.AddSingleton<NavigationManager, FakeNavigationManager>();

            await using ServiceProvider sp = services.BuildServiceProvider();
            await sp.InitializeHyperaPlatformDatabaseAsync();

            const string twoAnimatedSpritesErb = """
                @SYSTEM_TITLE
                LOCAL = GCREATE(1, 16, 16)
                LOCAL = GCLEAR(1, 0xFF224466)
                LOCAL = SPRITECREATE("ANIM_SPR_1", 1, 0, 0, 16, 16)
                LOCAL = GCREATE(2, 16, 16)
                LOCAL = GCLEAR(2, 0xFF664422)
                LOCAL = SPRITECREATE("ANIM_SPR_2", 2, 0, 0, 16, 16)
                HTML_PRINT "<img src='ANIM_SPR_1'><img src='ANIM_SPR_2'>"
                PRINTL RACE_READY
                INPUT
                QUIT
                """;

            Guid appId1 = await PublishErbAppAsync(sp, "AnimRaceApp1", twoAnimatedSpritesErb);

            FieldInfo renderStateField = typeof(PlayStage).GetField("_renderState", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo lastFetchField = typeof(PlayStage).GetField("_lastAnimatedAssetFetchMs", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo sceneVersionField = typeof(PlayStage).GetField("_sceneRenderVersion", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo stopAnimLoopMethod = typeof(PlayStage).GetMethod("StopAnimationLoop", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo restartSessionMethod = typeof(PlayStage).GetMethod("RestartSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            // Case 1: _renderState becomes null mid-fetch (session evicted/closed/failed).
            {
                await using var scope = sp.CreateAsyncScope();
                using var renderer = new TrackingTestRenderer(scope.ServiceProvider);

                var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                renderer.BatchApplied += () =>
                {
                    if (renderer.GetAllText().Contains("RACE_READY", StringComparison.Ordinal))
                    {
                        readyTcs.TrySetResult();
                    }
                };

                PlayStageTestHost? host = null;
                await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    host = await renderer.MountAndRenderAsync<PlayStageTestHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        [nameof(PlayStageTestHost.AppId)] = appId1,
                    }));
                });

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await readyTcs.Task.WaitAsync(cts.Token);

                PlayStage stage = host!.Stage!;
                await renderer.Dispatcher.InvokeAsync(() => stopAnimLoopMethod.Invoke(stage, null));

                gatedSessionId = ((RuntimeSessionRenderState)renderStateField.GetValue(stage)!).Summary.SessionId;
                fetchStartedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseFetchTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fetchedKeysAfterGate.Clear();
                Volatile.Write(ref gateArmed, 1);

                Task refreshTask = renderer.Dispatcher.InvokeAsync(() =>
                {
                    lastFetchField.SetValue(stage, -1000L);
                    return stage.RefreshAnimatedAssetsAsync();
                });

                string firstKey = await fetchStartedTcs.Task.WaitAsync(cts.Token);
                string firstRawKey = firstKey.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase)
                    ? firstKey["sprite:".Length..]
                    : firstKey;

                long versionBefore = (long)sceneVersionField.GetValue(stage)!;
                await renderer.Dispatcher.InvokeAsync(() => renderStateField.SetValue(stage, null));

                fetchedKeysAfterGate.Clear();
                releaseFetchTcs.TrySetResult();
                await refreshTask.WaitAsync(cts.Token);

                Assert.Equal(versionBefore, (long)sceneVersionField.GetValue(stage)!);
                Assert.DoesNotContain(fetchedKeysAfterGate, k => !k.EndsWith(firstRawKey, StringComparison.OrdinalIgnoreCase));

                Volatile.Write(ref gateArmed, 0);
                await DisposeHostAsync(renderer, host);
                renderer.ThrowIfUnhandledException();
            }

            // Case 2: Session restarts with a different SessionId mid-fetch.
            {
                await using var scope = sp.CreateAsyncScope();
                using var renderer = new TrackingTestRenderer(scope.ServiceProvider);

                var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                renderer.BatchApplied += () =>
                {
                    if (renderer.GetAllText().Contains("RACE_READY", StringComparison.Ordinal))
                    {
                        readyTcs.TrySetResult();
                    }
                };

                PlayStageTestHost? host = null;
                await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    host = await renderer.MountAndRenderAsync<PlayStageTestHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        [nameof(PlayStageTestHost.AppId)] = appId1,
                    }));
                });

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await readyTcs.Task.WaitAsync(cts.Token);

                PlayStage stage = host!.Stage!;
                await renderer.Dispatcher.InvokeAsync(() => stopAnimLoopMethod.Invoke(stage, null));

                Guid oldSessionId = ((RuntimeSessionRenderState)renderStateField.GetValue(stage)!).Summary.SessionId;
                gatedSessionId = oldSessionId;
                fetchStartedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseFetchTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fetchedKeysAfterGate.Clear();
                Volatile.Write(ref gateArmed, 1);

                Task refreshTask = renderer.Dispatcher.InvokeAsync(() =>
                {
                    lastFetchField.SetValue(stage, -1000L);
                    return stage.RefreshAnimatedAssetsAsync();
                });

                string firstKey = await fetchStartedTcs.Task.WaitAsync(cts.Token);
                string firstRawKey = firstKey.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase)
                    ? firstKey["sprite:".Length..]
                    : firstKey;

                // Restart session (new SessionId) while RefreshAnimatedAssetsAsync is suspended mid-fetch.
                await renderer.Dispatcher.InvokeAsync(() => (Task)restartSessionMethod.Invoke(stage, null)!);
                Guid newSessionId = ((RuntimeSessionRenderState)renderStateField.GetValue(stage)!).Summary.SessionId;
                Assert.NotEqual(oldSessionId, newSessionId);

                await renderer.Dispatcher.InvokeAsync(() => stopAnimLoopMethod.Invoke(stage, null));
                long versionAfterRestart = (long)sceneVersionField.GetValue(stage)!;

                fetchedKeysAfterGate.Clear();
                releaseFetchTcs.TrySetResult();
                await refreshTask.WaitAsync(cts.Token);

                Assert.Equal(versionAfterRestart, (long)sceneVersionField.GetValue(stage)!);
                Assert.DoesNotContain(fetchedKeysAfterGate, k => !k.EndsWith(firstRawKey, StringComparison.OrdinalIgnoreCase));

                Volatile.Write(ref gateArmed, 0);
                await DisposeHostAsync(renderer, host);
                renderer.ThrowIfUnhandledException();
            }

            // Case 3: Component is disposed mid-fetch.
            {
                await using var scope = sp.CreateAsyncScope();
                using var renderer = new TrackingTestRenderer(scope.ServiceProvider);

                var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                renderer.BatchApplied += () =>
                {
                    if (renderer.GetAllText().Contains("RACE_READY", StringComparison.Ordinal))
                    {
                        readyTcs.TrySetResult();
                    }
                };

                PlayStageTestHost? host = null;
                await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    host = await renderer.MountAndRenderAsync<PlayStageTestHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        [nameof(PlayStageTestHost.AppId)] = appId1,
                    }));
                });

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await readyTcs.Task.WaitAsync(cts.Token);

                PlayStage stage = host!.Stage!;
                await renderer.Dispatcher.InvokeAsync(() => stopAnimLoopMethod.Invoke(stage, null));

                gatedSessionId = ((RuntimeSessionRenderState)renderStateField.GetValue(stage)!).Summary.SessionId;
                fetchStartedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseFetchTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fetchedKeysAfterGate.Clear();
                Volatile.Write(ref gateArmed, 1);

                Task refreshTask = renderer.Dispatcher.InvokeAsync(() =>
                {
                    lastFetchField.SetValue(stage, -1000L);
                    return stage.RefreshAnimatedAssetsAsync();
                });

                string firstKey = await fetchStartedTcs.Task.WaitAsync(cts.Token);
                string firstRawKey = firstKey.StartsWith("sprite:", StringComparison.OrdinalIgnoreCase)
                    ? firstKey["sprite:".Length..]
                    : firstKey;

                long versionBeforeDispose = (long)sceneVersionField.GetValue(stage)!;
                await DisposeHostAsync(renderer, host);

                fetchedKeysAfterGate.Clear();
                releaseFetchTcs.TrySetResult();
                await refreshTask.WaitAsync(cts.Token);

                Assert.Equal(versionBeforeDispose, (long)sceneVersionField.GetValue(stage)!);
                Assert.DoesNotContain(fetchedKeysAfterGate, k => !k.EndsWith(firstRawKey, StringComparison.OrdinalIgnoreCase));

                Volatile.Write(ref gateArmed, 0);
                renderer.ThrowIfUnhandledException();
            }
        });
    }

    [Fact]
    public async Task PlayStageSceneSurface_RerendersWhenItemsReferenceChanges_EvenWithoutVersionBump()
    {
        var services = new ServiceCollection();
        await using ServiceProvider sp = services.BuildServiceProvider();
        using var renderer = new TrackingTestRenderer(sp);

        var vp = new LogicalViewport(640, 360, 16, 16);
        List<PlayStage.StageRenderItem> firstItems =
        [
            new(
                Key: "t1",
                Kind: PlayStage.StageItemKind.Text,
                LayerGroup: 1,
                Depth: 0,
                Order: 0,
                X: 0,
                Y: 0,
                Width: 100,
                Height: 16,
                Text: "FIRST_ITEMS",
                CssClass: "hypera-op hypera-op-text",
                InlineStyle: "left:0px;top:0px;"),
        ];
        List<PlayStage.StageRenderItem> secondItems =
        [
            new(
                Key: "t2",
                Kind: PlayStage.StageItemKind.Text,
                LayerGroup: 1,
                Depth: 0,
                Order: 0,
                X: 0,
                Y: 0,
                Width: 100,
                Height: 16,
                Text: "SECOND_ITEMS",
                CssClass: "hypera-op hypera-op-text",
                InlineStyle: "left:0px;top:0px;"),
        ];

        SceneSurfaceTestHost? host = null;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            host = await renderer.MountAndRenderAsync<SceneSurfaceTestHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(SceneSurfaceTestHost.Items)] = firstItems,
                [nameof(SceneSurfaceTestHost.Viewport)] = vp,
                [nameof(SceneSurfaceTestHost.SceneRenderVersion)] = 1L,
            }));
        });

        Assert.Contains("FIRST_ITEMS", renderer.GetAllText(), StringComparison.Ordinal);
        int rendersBefore = renderer.GetRenderCount<PlayStageSceneSurface>();

        // Replace Items reference while keeping SceneRenderVersion and Viewport unchanged.
        await renderer.Dispatcher.InvokeAsync(() => host!.UpdateItems(secondItems));

        Assert.Equal(rendersBefore + 1, renderer.GetRenderCount<PlayStageSceneSurface>());
        Assert.Contains("SECOND_ITEMS", renderer.GetAllText(), StringComparison.Ordinal);
        renderer.ThrowIfUnhandledException();
    }

    private static async Task RunWithTempDataRootAsync(string prefix, Func<string, Task> action)
    {
        string dataRoot = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        try
        {
            await action(dataRoot);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(dataRoot))
                    {
                        Directory.Delete(dataRoot, recursive: true);
                    }

                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    await Task.Delay(50);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static async Task<Guid> PublishErbAppAsync(ServiceProvider sp, string title, string erbCode)
    {
        IAuthService auth = sp.GetRequiredService<IAuthService>();
        IAppCatalogService catalog = sp.GetRequiredService<IAppCatalogService>();
        IPackagePipelineService pipeline = sp.GetRequiredService<IPackagePipelineService>();

        AppUser admin = await auth.GetOrEnsureLocalAdminAsync();
        GameApp app = await catalog.CreateAppAsync(admin.Id, title);
        GameVersion ver = await catalog.InsertVersionAsync(admin.Id, app.Id, "v1.0");

        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = $"タイトル,{title}\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] = erbCode,
        });

        GameLanguageSubmission sub = await pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
            VersionId: ver.Id,
            LanguageCode: "ja",
            UploadedByUserId: admin.Id,
            AllowSourceDownload: false,
            ZipArchiveStream: zip));
        sub = await pipeline.WaitForCompilationAsync(sub.Id);
        Assert.Equal(SubmissionStatus.Published, sub.Status);
        return app.Id;
    }

    private static async Task DisposeHostAsync(TrackingTestRenderer renderer, PlayStageTestHost? host)
    {
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        });
    }

    private sealed class PlayStageTestHost : ComponentBase, IAsyncDisposable
    {
        [Parameter]
        public Guid AppId { get; set; }

        private PlayStage? _stage;
        public PlayStage? Stage => _stage;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<MudBlazor.MudPopoverProvider>(0);
            builder.CloseComponent();

            builder.OpenComponent<PlayStage>(1);
            builder.AddAttribute(2, nameof(PlayStage.AppId), AppId);
            builder.AddComponentReferenceCapture(3, c => _stage = (PlayStage)c);
            builder.CloseComponent();
        }

        public async ValueTask DisposeAsync()
        {
            if (_stage is not null)
            {
                await _stage.DisposeAsync();
            }
        }
    }

    private sealed class SceneSurfaceTestHost : ComponentBase
    {
        [Parameter]
        public IReadOnlyList<PlayStage.StageRenderItem> Items { get; set; } = [];

        [Parameter]
        public LogicalViewport Viewport { get; set; }

        [Parameter]
        public long SceneRenderVersion { get; set; }

        public void UpdateItems(IReadOnlyList<PlayStage.StageRenderItem> nextItems)
        {
            Items = nextItems;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<PlayStageSceneSurface>(0);
            builder.AddAttribute(1, nameof(PlayStageSceneSurface.Items), Items);
            builder.AddAttribute(2, nameof(PlayStageSceneSurface.Viewport), Viewport);
            builder.AddAttribute(3, nameof(PlayStageSceneSurface.SceneRenderVersion), SceneRenderVersion);
            builder.CloseComponent();
        }
    }

    private sealed record RenderedElementSnapshot(
        string TagName,
        IReadOnlyDictionary<string, string?> Attributes,
        IReadOnlyDictionary<string, ulong> EventHandlers)
    {
        public string? GetAttribute(string name) =>
            Attributes.TryGetValue(name, out string? value) ? value : null;

        public ulong GetEventHandlerId(string eventName) =>
            EventHandlers.TryGetValue(eventName, out ulong id) ? id : 0;
    }

    private sealed class TrackingTestRenderer : Renderer
    {
        private readonly List<int> _mountedRoots = [];
        private readonly ConcurrentDictionary<int, Type> _componentTypes = new();
        private readonly ConcurrentDictionary<Type, int> _renderCounts = new();
        private ExceptionDispatchInfo? _unhandledException;

        public TrackingTestRenderer(IServiceProvider serviceProvider)
            : base(serviceProvider, NullLoggerFactory.Instance)
        {
        }

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public event Action? BatchApplied;

        public async Task<TComponent> MountAndRenderAsync<TComponent>(ParameterView parameters)
            where TComponent : IComponent
        {
            IComponent instance = InstantiateComponent(typeof(TComponent));
            int rootId = AssignRootComponentId(instance);
            _mountedRoots.Add(rootId);
            _componentTypes[rootId] = typeof(TComponent);
            await RenderRootComponentAsync(rootId, parameters);
            return (TComponent)instance;
        }

        public Task DispatchDomEventAsync(ulong eventHandlerId, EventArgs eventArgs) =>
            DispatchEventAsync(eventHandlerId, new EventFieldInfo { ComponentId = 0, FieldValue = string.Empty }, eventArgs);

        public int GetRenderCount<TComponent>() =>
            _renderCounts.GetValueOrDefault(typeof(TComponent));

        public string GetAllText()
        {
            if (_mountedRoots.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            CollectText(_mountedRoots[0], sb);
            return sb.ToString();
        }

        public RenderedElementSnapshot? FindElementByClass(string cssClassToken) =>
            FindElement(el =>
            {
                string? cls = el.GetAttribute("class");
                return cls is not null && cls.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cssClassToken, StringComparer.Ordinal);
            });

        public RenderedElementSnapshot? FindElementByTag(string tagName) =>
            FindElement(el => string.Equals(el.TagName, tagName, StringComparison.OrdinalIgnoreCase));

        public void ThrowIfUnhandledException() => _unhandledException?.Throw();

        protected override void HandleException(Exception exception)
        {
            _unhandledException ??= ExceptionDispatchInfo.Capture(exception);
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            if (_mountedRoots.Count > 0)
            {
                IndexComponents(_mountedRoots[0]);
            }

            for (int i = 0; i < renderBatch.UpdatedComponents.Count; i++)
            {
                int compId = renderBatch.UpdatedComponents.Array[i].ComponentId;
                if (_componentTypes.TryGetValue(compId, out Type? compType))
                {
                    _renderCounts.AddOrUpdate(compType, 1, static (_, c) => c + 1);
                }
            }

            BatchApplied?.Invoke();
            return Task.CompletedTask;
        }

        private void IndexComponents(int componentId)
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(componentId);
            for (int i = 0; i < frames.Count; i++)
            {
                ref RenderTreeFrame frame = ref frames.Array[i];
                if (frame.FrameType == RenderTreeFrameType.Component)
                {
                    _componentTypes[frame.ComponentId] = frame.ComponentType;
                    IndexComponents(frame.ComponentId);
                }
            }
        }

        private void CollectText(int componentId, StringBuilder sb)
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(componentId);
            for (int i = 0; i < frames.Count; i++)
            {
                ref RenderTreeFrame frame = ref frames.Array[i];
                if (frame.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
                {
                    sb.Append(frame.TextContent);
                }
                else if (frame.FrameType == RenderTreeFrameType.Component)
                {
                    CollectText(frame.ComponentId, sb);
                }
            }
        }

        private RenderedElementSnapshot? FindElement(Func<RenderedElementSnapshot, bool> predicate)
        {
            return _mountedRoots.Count == 0 ? null : FindElementInComponent(_mountedRoots[0], predicate);
        }

        private RenderedElementSnapshot? FindElementInComponent(int componentId, Func<RenderedElementSnapshot, bool> predicate)
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(componentId);
            for (int i = 0; i < frames.Count; i++)
            {
                ref RenderTreeFrame frame = ref frames.Array[i];
                if (frame.FrameType == RenderTreeFrameType.Element)
                {
                    var attrs = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    var handlers = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
                    int endExclusive = Math.Min(frames.Count, i + frame.ElementSubtreeLength);
                    for (int j = i + 1; j < endExclusive; j++)
                    {
                        ref RenderTreeFrame child = ref frames.Array[j];
                        if (child.FrameType != RenderTreeFrameType.Attribute)
                        {
                            break;
                        }

                        if (child.AttributeEventHandlerId != 0)
                        {
                            handlers[child.AttributeName] = child.AttributeEventHandlerId;
                        }
                        else
                        {
                            attrs[child.AttributeName] = child.AttributeValue?.ToString();
                        }
                    }

                    var snapshot = new RenderedElementSnapshot(frame.ElementName, attrs, handlers);
                    if (predicate(snapshot))
                    {
                        return snapshot;
                    }
                }
                else if (frame.FrameType == RenderTreeFrameType.Component)
                {
                    RenderedElementSnapshot? found = FindElementInComponent(frame.ComponentId, predicate);
                    if (found is not null)
                    {
                        return found;
                    }
                }
            }

            return null;
        }
    }

    private sealed class FakeJsRuntime : IJSRuntime
    {
        private int _blobSeq;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (string.Equals(identifier, "hyperaPlayer.registerAssetFromStream", StringComparison.Ordinal))
            {
                string url = $"blob:test/{Interlocked.Increment(ref _blobSeq)}";
                return ValueTask.FromResult((TValue)(object)url);
            }

            if (string.Equals(identifier, "hyperaPlayer.getLogicalCoords", StringComparison.Ordinal))
            {
                throw new JSException("DOM geometry unavailable in headless test renderer.");
            }

            if (typeof(TValue) == typeof(bool))
            {
                return ValueTask.FromResult((TValue)(object)true);
            }

            if (typeof(TValue) == typeof(IJSVoidResult))
            {
                return ValueTask.FromResult<TValue>(default!);
            }

            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class FakeNavigationManager : NavigationManager
    {
        public FakeNavigationManager()
        {
            Initialize("http://localhost/", "http://localhost/");
        }

        protected override void NavigateToCore(string uri, NavigationOptions options) { }
    }

    private sealed class InterceptingSessionManager(
        IRuntimeSessionManager inner,
        Func<RuntimeSessionRenderState?, RuntimeSessionRenderState?>? transformState = null,
        Func<string, SessionAssetPayload?, SessionAssetPayload?>? transformAsset = null,
        Func<Guid, string, Task>? beforeReadAssetAsync = null) : IRuntimeSessionManager
    {
        public Task<RuntimeSessionSnapshot> StartSessionAsync(Guid userId, Guid appId, Guid? explicitVersionId = null, string? explicitLanguageCode = null, CancellationToken cancellationToken = default) =>
            inner.StartSessionAsync(userId, appId, explicitVersionId, explicitLanguageCode, cancellationToken);
        public Task<RuntimeSessionSnapshot> RestartSessionAsync(Guid userId, Guid appId, Guid? explicitVersionId = null, string? explicitLanguageCode = null, CancellationToken cancellationToken = default) =>
            inner.RestartSessionAsync(userId, appId, explicitVersionId, explicitLanguageCode, cancellationToken);
        public Task<RuntimeSessionSnapshot?> GetSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            inner.GetSessionAsync(sessionId, userId, cancellationToken);
        public async Task<RuntimeSessionRenderState?> GetSessionRenderStateAsync(Guid sessionId, Guid userId, long elapsedAnimationMs = 0, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            RuntimeSessionRenderState? state = await inner.GetSessionRenderStateAsync(sessionId, userId, elapsedAnimationMs, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
            return transformState is not null ? transformState(state) : state;
        }
        public ISessionFrameSubscription SubscribeSessionFrames(Guid sessionId, Guid userId, bool requireExplicitAck = false) =>
            inner.SubscribeSessionFrames(sessionId, userId, requireExplicitAck);
        public Task AcknowledgeSessionFrameAsync(Guid sessionId, Guid userId, long frameSequence, CancellationToken cancellationToken = default) =>
            inner.AcknowledgeSessionFrameAsync(sessionId, userId, frameSequence, cancellationToken);
        public async Task<SessionAssetPayload?> ReadSessionAssetAsync(Guid sessionId, Guid userId, string assetKey, long elapsedAnimationMs = 0, CancellationToken cancellationToken = default)
        {
            if (beforeReadAssetAsync is not null)
            {
                await beforeReadAssetAsync(sessionId, assetKey);
            }

            SessionAssetPayload? payload = await inner.ReadSessionAssetAsync(sessionId, userId, assetKey, elapsedAnimationMs, cancellationToken);
            return transformAsset is not null ? transformAsset(assetKey, payload) : payload;
        }
        public Task<SessionHitTestActionResult> HitTestAndClickAsync(Guid sessionId, Guid userId, float logicalX, float logicalY, int mouseButton = 0, bool submitIfInteractive = true, CancellationToken cancellationToken = default) =>
            inner.HitTestAndClickAsync(sessionId, userId, logicalX, logicalY, mouseButton, submitIfInteractive, cancellationToken);
        public async Task<SessionHitTestRenderResult> HitTestAndClickForRenderAsync(Guid sessionId, Guid userId, float logicalX, float logicalY, int mouseButton = 0, bool submitIfInteractive = true, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            SessionHitTestRenderResult result = await inner.HitTestAndClickForRenderAsync(sessionId, userId, logicalX, logicalY, mouseButton, submitIfInteractive, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
            if (transformState is not null && transformState(result.RenderState) is { } transformed)
            {
                return result with { RenderState = transformed };
            }

            return result;
        }

        public Task<bool> UpdatePointerHoverAsync(Guid sessionId, Guid userId, float logicalX, float logicalY, bool isInsideViewport = true, CancellationToken cancellationToken = default) =>
            inner.UpdatePointerHoverAsync(sessionId, userId, logicalX, logicalY, isInsideViewport, cancellationToken);
        public Task<IReadOnlyList<RuntimeSessionSummary>> ListUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default) =>
            inner.ListUserSessionsAsync(userId, cancellationToken);
        public Task<RuntimeSessionSnapshot> SubmitInputAsync(Guid sessionId, Guid userId, InputResponse input, CancellationToken cancellationToken = default) =>
            inner.SubmitInputAsync(sessionId, userId, input, cancellationToken);
        public async Task<RuntimeSessionRenderState?> SubmitInputForRenderAsync(Guid sessionId, Guid userId, InputResponse input, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            RuntimeSessionRenderState? state = await inner.SubmitInputForRenderAsync(sessionId, userId, input, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
            return transformState is not null ? transformState(state) : state;
        }
        public Task<RuntimeSessionSnapshot> UndoSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            inner.UndoSessionAsync(sessionId, userId, cancellationToken);
        public async Task<RuntimeSessionRenderState?> UndoSessionForRenderAsync(Guid sessionId, Guid userId, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            RuntimeSessionRenderState? state = await inner.UndoSessionForRenderAsync(sessionId, userId, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
            return transformState is not null ? transformState(state) : state;
        }
        public Task<RuntimeSaveStateExport> ExportSaveStateAsync(Guid sessionId, Guid userId, string? summary = null, CancellationToken cancellationToken = default) =>
            inner.ExportSaveStateAsync(sessionId, userId, summary, cancellationToken);
        public Task<RuntimeSaveStateImportResult> ImportSaveStateAsync(Guid sessionId, Guid userId, ReadOnlyMemory<byte> hssBytes, bool pushUndo = true, CancellationToken cancellationToken = default) =>
            inner.ImportSaveStateAsync(sessionId, userId, hssBytes, pushUndo, cancellationToken);
        public Task<RuntimeSessionSnapshot> StepYieldedSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            inner.StepYieldedSessionAsync(sessionId, userId, cancellationToken);
        public Task<RuntimeSessionSnapshot> ScrollSessionAsync(Guid sessionId, Guid userId, int deltaLines, bool scrollToBottom = false, CancellationToken cancellationToken = default) =>
            inner.ScrollSessionAsync(sessionId, userId, deltaLines, scrollToBottom, cancellationToken);
        public async Task<RuntimeSessionRenderState?> ScrollSessionForRenderAsync(Guid sessionId, Guid userId, int deltaLines, bool scrollToBottom = false, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            RuntimeSessionRenderState? state = await inner.ScrollSessionForRenderAsync(sessionId, userId, deltaLines, scrollToBottom, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
            return transformState is not null ? transformState(state) : state;
        }
        public Task<bool> SetSessionScrollOffsetAsync(Guid sessionId, Guid userId, int scrollOffsetLines, CancellationToken cancellationToken = default) =>
            inner.SetSessionScrollOffsetAsync(sessionId, userId, scrollOffsetLines, cancellationToken);
        public Task<bool> SetSessionMessageSkipAsync(Guid sessionId, Guid userId, bool enabled, CancellationToken cancellationToken = default) =>
            inner.SetSessionMessageSkipAsync(sessionId, userId, enabled, cancellationToken);
        public Task<byte[]> RenderFramePngAsync(Guid sessionId, Guid userId, int? physicalWidth = null, int? physicalHeight = null, CancellationToken cancellationToken = default) =>
            inner.RenderFramePngAsync(sessionId, userId, physicalWidth, physicalHeight, cancellationToken);
        public Task<IReadOnlyList<Hypera.Runtime.Inspection.CharacterRosterEntry>> GetSessionCharactersAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            inner.GetSessionCharactersAsync(sessionId, userId, cancellationToken);
        public Task<IReadOnlyList<Hypera.Runtime.Inspection.VariableSummaryEntry>> ListSessionVariablesAsync(Guid sessionId, Guid userId, Hypera.Runtime.Inspection.VariableInspectorScope? scopeFilter = null, string? search = null, int? characterIndex = null, bool includeReadOnly = false, bool nonDefaultOnly = false, CancellationToken cancellationToken = default) =>
            inner.ListSessionVariablesAsync(sessionId, userId, scopeFilter, search, characterIndex, includeReadOnly, nonDefaultOnly, cancellationToken);
        public Task<Hypera.Runtime.Inspection.VariableElementsPage?> InspectSessionVariableAsync(Guid sessionId, Guid userId, string variableName, Hypera.Runtime.Inspection.VariableInspectorScope scope = Hypera.Runtime.Inspection.VariableInspectorScope.Global, int? characterIndex = null, string? functionName = null, bool nonDefaultOnly = false, string? filter = null, int offset = 0, int limit = 200, CancellationToken cancellationToken = default) =>
            inner.InspectSessionVariableAsync(sessionId, userId, variableName, scope, characterIndex, functionName, nonDefaultOnly, filter, offset, limit, cancellationToken);
        public Task<Hypera.Runtime.Inspection.VariableMutationResult> SetSessionVariableAsync(Guid sessionId, Guid userId, Hypera.Runtime.Inspection.VariableInspectorScope scope, string variableName, int[] indices, string rawValue, int? characterIndex = null, string? functionName = null, bool captureUndoCheckpoint = true, CancellationToken cancellationToken = default) =>
            inner.SetSessionVariableAsync(sessionId, userId, scope, variableName, indices, rawValue, characterIndex, functionName, captureUndoCheckpoint, cancellationToken);
        public Task<Hypera.Runtime.Inspection.VariableScanResult> ScanSessionVariablesAsync(Guid sessionId, Guid userId, SessionVariableScanAction action, Hypera.Runtime.Inspection.VariableScanQuery? query = null, int maxResults = 500, CancellationToken cancellationToken = default) =>
            inner.ScanSessionVariablesAsync(sessionId, userId, action, query, maxResults, cancellationToken);
        public Task<SideConsoleExecutionResult> ExecuteSessionSideConsoleAsync(Guid sessionId, Guid userId, string code, int maxInstructions = 200_000, bool captureUndoCheckpoint = true, CancellationToken cancellationToken = default) =>
            inner.ExecuteSessionSideConsoleAsync(sessionId, userId, code, maxInstructions, captureUndoCheckpoint, cancellationToken);
        public Task<Hypera.Runtime.Replay.ReplayLiveSnapshot> GetSessionReplayStatusAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            inner.GetSessionReplayStatusAsync(sessionId, userId, cancellationToken);
        public Task<Hypera.Runtime.Replay.ReplayLiveSnapshot> StartSessionReplayRecordingAsync(Guid sessionId, Guid userId, int keyframeInterval = 10, CancellationToken cancellationToken = default) =>
            inner.StartSessionReplayRecordingAsync(sessionId, userId, keyframeInterval, cancellationToken);
        public Task<RuntimeReplayExport?> StopSessionReplayRecordingAsync(Guid sessionId, Guid userId, bool saveTape = true, CancellationToken cancellationToken = default) =>
            inner.StopSessionReplayRecordingAsync(sessionId, userId, saveTape, cancellationToken);
        public Task<RuntimeReplayExport> ExportSessionMinimalReproAsync(Guid sessionId, Guid userId, int maxTrailingInputs = 50, CancellationToken cancellationToken = default) =>
            inner.ExportSessionMinimalReproAsync(sessionId, userId, maxTrailingInputs, cancellationToken);
        public Task<SessionReplayPlaybackResult> StartSessionReplayPlaybackAsync(Guid sessionId, Guid userId, ReadOnlyMemory<byte> hrepBytes, CancellationToken cancellationToken = default) =>
            inner.StartSessionReplayPlaybackAsync(sessionId, userId, hrepBytes, cancellationToken);
        public Task<SessionReplayStepResult> StepSessionReplayAsync(Guid sessionId, Guid userId, int steps = 1, CancellationToken cancellationToken = default) =>
            inner.StepSessionReplayAsync(sessionId, userId, steps, cancellationToken);
        public Task<SessionReplayStepResult> SeekSessionReplayAsync(Guid sessionId, Guid userId, int targetInputIndex, CancellationToken cancellationToken = default) =>
            inner.SeekSessionReplayAsync(sessionId, userId, targetInputIndex, cancellationToken);
        public Task<RuntimeSessionSnapshot> StopSessionReplayPlaybackAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            inner.StopSessionReplayPlaybackAsync(sessionId, userId, cancellationToken);
        public Task<bool> StopSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            inner.StopSessionAsync(sessionId, userId, cancellationToken);
        public Task<int> StopSessionsForAppAsync(Guid appId, CancellationToken cancellationToken = default) =>
            inner.StopSessionsForAppAsync(appId, cancellationToken);
        public Task<int> EvictIdleSessionsAsync(TimeSpan idleTimeout, CancellationToken cancellationToken = default) =>
            inner.EvictIdleSessionsAsync(idleTimeout, cancellationToken);
    }
}
