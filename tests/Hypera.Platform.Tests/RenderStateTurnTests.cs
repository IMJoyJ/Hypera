#pragma warning disable BL0006
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Web.UI;
using Hypera.Web.UI.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;
using Xunit.Abstractions;

namespace Hypera.Platform.Tests;

public sealed class RenderStateTurnTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RenderStateTurnMethods_ReturnAccurateRenderState_AndPreserveLegacySnapshots()
    {
        await using var ws = await PlatformTestWorkspace.CreateAsync();
        (AppUser user, GameApp app) = await CreateScrollableButtonAppAsync(ws);

        RuntimeSessionSnapshot start = await ws.Sessions.StartSessionAsync(user.Id, app.Id);
        Guid sid = start.Summary.SessionId;
        Assert.NotEmpty(start.Display.Operations);

        // 1. ScrollSessionForRenderAsync (scroll up, then scroll to bottom)
        RuntimeSessionRenderState? scrolledUp = await ws.Sessions.ScrollSessionForRenderAsync(
            sid,
            user.Id,
            deltaLines: 5,
            scrollToBottom: false,
            afterAudioEventSequence: 0,
            acknowledgeFrame: false);
        Assert.NotNull(scrolledUp);
        Assert.True(scrolledUp.ScrollOffsetLines > 0);
        Assert.True(scrolledUp.MaxScrollOffsetLines > 0);
        Assert.True(scrolledUp.FrameSequence > start.Display.FrameSequence);
        Assert.Equal(scrolledUp.Scene.VisibleLines.Count, scrolledUp.VisibleLineTops.Count);
        Assert.NotNull(scrolledUp.PendingInput);

        RuntimeSessionRenderState? scrolledBottom = await ws.Sessions.ScrollSessionForRenderAsync(
            sid,
            user.Id,
            deltaLines: 0,
            scrollToBottom: true,
            afterAudioEventSequence: 0,
            acknowledgeFrame: false);
        Assert.NotNull(scrolledBottom);
        Assert.Equal(0, scrolledBottom.ScrollOffsetLines);
        Assert.True(scrolledBottom.FrameSequence > scrolledUp.FrameSequence);

        // 2. HitTestAndClickForRenderAsync on empty area (non-submitting) reuses pre-click scene
        SessionHitTestRenderResult missClick = await ws.Sessions.HitTestAndClickForRenderAsync(
            sid,
            user.Id,
            logicalX: -10f,
            logicalY: -10f,
            mouseButton: 1,
            submitIfInteractive: true,
            afterAudioEventSequence: 0,
            acknowledgeFrame: false);
        Assert.False(missClick.InputSubmitted);
        Assert.Equal(scrolledBottom.FrameSequence, missClick.RenderState.FrameSequence);
        Assert.NotNull(missClick.RenderState.PendingInput);
        Assert.NotEmpty(missClick.RenderState.FocusableTargets);

        // 3. HitTestAndClickForRenderAsync on interactive button (submitting) advances frame
        FocusableTargetDto btnTarget = Assert.Single(missClick.RenderState.FocusableTargets, t => t.DisplayValue == "100");
        SessionHitTestRenderResult hitClick = await ws.Sessions.HitTestAndClickForRenderAsync(
            sid,
            user.Id,
            logicalX: btnTarget.ActivationX,
            logicalY: btnTarget.ActivationY,
            mouseButton: 1,
            submitIfInteractive: true,
            afterAudioEventSequence: 0,
            acknowledgeFrame: false);
        Assert.True(hitClick.InputSubmitted);
        Assert.True(hitClick.RenderState.FrameSequence > missClick.RenderState.FrameSequence);
        Assert.Contains(hitClick.RenderState.Scene.VisibleLines, l => l.PlainText.Contains("CHOSE_100", StringComparison.Ordinal));
        Assert.True(hitClick.RenderState.Summary.CanUndo);

        // 4. UndoSessionForRenderAsync restores previous frame without BuildSnapshot
        RuntimeSessionRenderState? undone = await ws.Sessions.UndoSessionForRenderAsync(
            sid,
            user.Id,
            afterAudioEventSequence: 0,
            acknowledgeFrame: false);
        Assert.NotNull(undone);
        Assert.True(undone.FrameSequence > hitClick.RenderState.FrameSequence);
        Assert.DoesNotContain(undone.Scene.VisibleLines, l => l.PlainText.Contains("CHOSE_100", StringComparison.Ordinal));
        Assert.Contains(undone.Scene.VisibleLines, l => l.PlainText.Contains("MENU_READY", StringComparison.Ordinal));

        // 5. SubmitInputForRenderAsync advances frame cleanly
        RuntimeSessionRenderState? submitted = await ws.Sessions.SubmitInputForRenderAsync(
            sid,
            user.Id,
            new InputResponse(undone.PendingInput!.GenerationId, IntValue: 100),
            afterAudioEventSequence: 0,
            acknowledgeFrame: false);
        Assert.NotNull(submitted);
        Assert.True(submitted.FrameSequence > undone.FrameSequence);
        Assert.Contains(submitted.Scene.VisibleLines, l => l.PlainText.Contains("CHOSE_100", StringComparison.Ordinal));

        // 6. Legacy snapshot methods remain intact and populate Display.Operations
        RuntimeSessionSnapshot legacyUndo = await ws.Sessions.UndoSessionAsync(sid, user.Id);
        Assert.NotEmpty(legacyUndo.Display.Operations);

        RuntimeSessionSnapshot legacyScroll = await ws.Sessions.ScrollSessionAsync(sid, user.Id, deltaLines: 2);
        Assert.NotEmpty(legacyScroll.Display.Operations);

        SessionHitTestActionResult legacyClick = await ws.Sessions.HitTestAndClickAsync(sid, user.Id, -10f, -10f, 1, submitIfInteractive: true);
        Assert.False(legacyClick.InputSubmitted);
        Assert.NotEmpty(legacyClick.Snapshot.Display.Operations);

        RuntimeSessionSnapshot legacySubmit = await ws.Sessions.SubmitInputAsync(
            sid,
            user.Id,
            new InputResponse(legacyClick.Snapshot.Display.PendingInput!.GenerationId, IntValue: 100));
        Assert.NotEmpty(legacySubmit.Display.Operations);
    }

    [Fact]
    public async Task HitTestAndClickForRenderAsync_SystemFlowWaitingInputToWaitingInput_CapturesFreshSceneAndTargets()
    {
        await using var ws = await PlatformTestWorkspace.CreateAsync();
        AppUser user = await ws.Auth.GetOrEnsureLocalAdminAsync();
        GameApp app = await ws.Catalog.CreateAppAsync(user.Id, "SystemFlowOverwriteApp");
        GameVersion ver = await ws.Catalog.InsertVersionAsync(user.Id, app.Id, "v1.0");

        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = "タイトル,SystemFlowOverwriteApp\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] =
                """
                @SYSTEM_TITLE
                SAVEDATA 0, "EXISTING_SLOT_0"
                SAVEGAME
                QUIT
                """,
        });

        GameLanguageSubmission sub = await ws.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
            VersionId: ver.Id,
            LanguageCode: "ja",
            UploadedByUserId: user.Id,
            AllowSourceDownload: false,
            ZipArchiveStream: zip));
        sub = await ws.Pipeline.WaitForCompilationAsync(sub.Id);
        Assert.Equal(SubmissionStatus.Published, sub.Status);

        RuntimeSessionSnapshot start = await ws.Sessions.StartSessionAsync(user.Id, app.Id);
        Guid sid = start.Summary.SessionId;

        RuntimeSessionRenderState? before = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
        Assert.NotNull(before);
        Assert.Equal(EngineStepStatus.WaitingInput, before.Summary.EngineStatus);
        Assert.NotNull(before.PendingInput);
        Assert.DoesNotContain(before.Scene.VisibleLines, l => l.PlainText.Contains("Overwrite existing save data?", StringComparison.Ordinal));

        FocusableTargetDto slot0 = Assert.Single(before.FocusableTargets, t => t.DisplayValue == "0");

        // Clicking an occupied save slot in built-in SAVEGAME transitions WaitingInput -> WaitingInput
        // via SystemFlow.DeliverSystemInput (printing "Overwrite existing save data?" + [0] Yes / [1] No).
        SessionHitTestRenderResult click = await ws.Sessions.HitTestAndClickForRenderAsync(
            sid,
            user.Id,
            logicalX: slot0.ActivationX,
            logicalY: slot0.ActivationY,
            mouseButton: 1,
            submitIfInteractive: true,
            afterAudioEventSequence: 0,
            acknowledgeFrame: false);

        Assert.False(click.InputSubmitted);
        Assert.Equal(EngineStepStatus.WaitingInput, click.RenderState.Summary.EngineStatus);
        Assert.NotNull(click.RenderState.PendingInput);
        Assert.True(
            click.RenderState.FrameSequence > before.FrameSequence ||
            click.RenderState.PendingInput.GenerationId != before.PendingInput.GenerationId,
            "Expected SystemFlow WaitingInput -> WaitingInput click to advance FrameSequence or PendingInput.GenerationId.");

        // Scene must reflect the fresh overwrite confirmation prompt, NOT the stale pre-click scene.
        Assert.Contains(
            click.RenderState.Scene.VisibleLines,
            l => l.PlainText.Contains("Overwrite existing save data?", StringComparison.Ordinal));

        // FocusableTargets must reflect the new [0] Yes / [1] No buttons, not poisoned with the old 20-slot menu.
        Assert.Equal(2, click.RenderState.FocusableTargets.Count);
        Assert.Contains(click.RenderState.FocusableTargets, t => t.DisplayValue == "0");
        Assert.Contains(click.RenderState.FocusableTargets, t => t.DisplayValue == "1");
        Assert.DoesNotContain(click.RenderState.FocusableTargets, t => t.DisplayValue == "100");

        // Subsequent GetSessionRenderStateAsync must also observe the unpoisoned cached FocusableTargets.
        RuntimeSessionRenderState? after = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
        Assert.NotNull(after);
        Assert.Contains(after.Scene.VisibleLines, l => l.PlainText.Contains("Overwrite existing save data?", StringComparison.Ordinal));
        Assert.Equal(2, after.FocusableTargets.Count);
        Assert.Contains(after.FocusableTargets, t => t.DisplayValue == "0");
        Assert.Contains(after.FocusableTargets, t => t.DisplayValue == "1");
        Assert.DoesNotContain(after.FocusableTargets, t => t.DisplayValue == "100");
    }

    [Fact]
    public async Task PlayStage_InteractiveTurns_ApplyInlineRenderState_WithoutFollowUpGetSessionRenderState()
    {
        string dataRoot = Path.Combine(Path.GetTempPath(), $"hypera_playstage_renderturn_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);

        try
        {
            await RunPlayStageInteractiveTurnSpyCoreAsync(dataRoot);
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

    [Fact]
    public async Task Benchmark_RenderStateTurnMethods_ReduceLatencyAndAllocations()
    {
        await using var ws = await PlatformTestWorkspace.CreateAsync();
        (AppUser user, GameApp app) = await CreateScrollableButtonAppAsync(ws);

        RuntimeSessionSnapshot start = await ws.Sessions.StartSessionAsync(user.Id, app.Id);
        Guid sid = start.Summary.SessionId;
        RuntimeSessionRenderState? initial = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
        Assert.NotNull(initial);
        FocusableTargetDto btnTarget = Assert.Single(initial.FocusableTargets, t => t.DisplayValue == "100");

        const int warmup = 20;
        const int iterations = 200;

        // Warmup
        for (int i = 0; i < warmup; i++)
        {
            _ = await ws.Sessions.ScrollSessionAsync(sid, user.Id, deltaLines: 1);
            _ = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
            _ = await ws.Sessions.ScrollSessionForRenderAsync(sid, user.Id, deltaLines: -1, acknowledgeFrame: false);
            _ = await ws.Sessions.HitTestAndClickAsync(sid, user.Id, -10f, -10f, 1, submitIfInteractive: true);
            _ = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
            _ = await ws.Sessions.HitTestAndClickForRenderAsync(sid, user.Id, -10f, -10f, 1, submitIfInteractive: true, acknowledgeFrame: false);
        }

        // 1. Scroll turn (completes synchronously on current thread): Old vs New
        (double oldScrollUs, long oldScrollBytes) = MeasureThreadLocal(iterations, i =>
        {
            int delta = (i & 1) == 0 ? 1 : -1;
            _ = ws.Sessions.ScrollSessionAsync(sid, user.Id, delta).GetAwaiter().GetResult();
            _ = ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false).GetAwaiter().GetResult();
        });
        (double newScrollUs, long newScrollBytes) = MeasureThreadLocal(iterations, i =>
        {
            int delta = (i & 1) == 0 ? 1 : -1;
            _ = ws.Sessions.ScrollSessionForRenderAsync(sid, user.Id, delta, acknowledgeFrame: false).GetAwaiter().GetResult();
        });

        // 2. Undo turn (completes synchronously on current thread when no undo state): Old vs New
        (double oldUndoUs, long oldUndoBytes) = MeasureThreadLocal(iterations, _i =>
        {
            _ = ws.Sessions.UndoSessionAsync(sid, user.Id).GetAwaiter().GetResult();
            _ = ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false).GetAwaiter().GetResult();
        });
        (double newUndoUs, long newUndoBytes) = MeasureThreadLocal(iterations, _i =>
        {
            _ = ws.Sessions.UndoSessionForRenderAsync(sid, user.Id, acknowledgeFrame: false).GetAwaiter().GetResult();
        });

        // 3. Non-submitting HitTest click: Old vs New
        (double oldMissClickUs, long oldMissClickBytes) = await MeasureAsync(iterations, async _i =>
        {
            _ = await ws.Sessions.HitTestAndClickAsync(sid, user.Id, -10f, -10f, 1, submitIfInteractive: true);
            _ = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
        });
        (double newMissClickUs, long newMissClickBytes) = await MeasureAsync(iterations, async _i =>
        {
            _ = await ws.Sessions.HitTestAndClickForRenderAsync(sid, user.Id, -10f, -10f, 1, submitIfInteractive: true, acknowledgeFrame: false);
        });

        // 4. Submit + Undo cycle: Old vs New
        _ = await ws.Sessions.ScrollSessionForRenderAsync(sid, user.Id, 0, scrollToBottom: true, acknowledgeFrame: false);
        (double oldSubmitUndoUs, long oldSubmitUndoBytes) = await MeasureAsync(iterations / 2, async _i =>
        {
            RuntimeSessionRenderState? cur = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
            _ = await ws.Sessions.SubmitInputAsync(sid, user.Id, new InputResponse(cur!.PendingInput!.GenerationId, IntValue: 100));
            _ = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
            _ = await ws.Sessions.UndoSessionAsync(sid, user.Id);
            _ = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
        });
        (double newSubmitUndoUs, long newSubmitUndoBytes) = await MeasureAsync(iterations / 2, async _i =>
        {
            RuntimeSessionRenderState? cur = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
            _ = await ws.Sessions.SubmitInputForRenderAsync(sid, user.Id, new InputResponse(cur!.PendingInput!.GenerationId, IntValue: 100), acknowledgeFrame: false);
            _ = await ws.Sessions.UndoSessionForRenderAsync(sid, user.Id, acknowledgeFrame: false);
        });

        // 5. Submitting HitTest click + Undo: Old vs New
        (double oldHitClickUs, long oldHitClickBytes) = await MeasureAsync(iterations / 2, async _i =>
        {
            SessionHitTestActionResult res = await ws.Sessions.HitTestAndClickAsync(sid, user.Id, btnTarget.ActivationX, btnTarget.ActivationY, 1, submitIfInteractive: true);
            Assert.True(res.InputSubmitted);
            _ = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
            _ = await ws.Sessions.UndoSessionAsync(sid, user.Id);
            _ = await ws.Sessions.GetSessionRenderStateAsync(sid, user.Id, acknowledgeFrame: false);
        });
        (double newHitClickUs, long newHitClickBytes) = await MeasureAsync(iterations / 2, async _i =>
        {
            SessionHitTestRenderResult res = await ws.Sessions.HitTestAndClickForRenderAsync(sid, user.Id, btnTarget.ActivationX, btnTarget.ActivationY, 1, submitIfInteractive: true, acknowledgeFrame: false);
            Assert.True(res.InputSubmitted);
            _ = await ws.Sessions.UndoSessionForRenderAsync(sid, user.Id, acknowledgeFrame: false);
        });

        output.WriteLine($"Scroll turn      | Old: {oldScrollUs:F1} us, {oldScrollBytes:N0} B | New: {newScrollUs:F1} us, {newScrollBytes:N0} B | Delta: {(1.0 - newScrollUs / oldScrollUs) * 100:F1}% time, {(1.0 - (double)newScrollBytes / oldScrollBytes) * 100:F1}% alloc");
        output.WriteLine($"Undo turn        | Old: {oldUndoUs:F1} us, {oldUndoBytes:N0} B | New: {newUndoUs:F1} us, {newUndoBytes:N0} B | Delta: {(1.0 - newUndoUs / oldUndoUs) * 100:F1}% time, {(1.0 - (double)newUndoBytes / oldUndoBytes) * 100:F1}% alloc");
        output.WriteLine($"Miss click turn  | Old: {oldMissClickUs:F1} us, {oldMissClickBytes:N0} B | New: {newMissClickUs:F1} us, {newMissClickBytes:N0} B | Delta: {(1.0 - newMissClickUs / oldMissClickUs) * 100:F1}% time, {(1.0 - (double)newMissClickBytes / oldMissClickBytes) * 100:F1}% alloc");
        output.WriteLine($"Submit+Undo pair | Old: {oldSubmitUndoUs:F1} us, {oldSubmitUndoBytes:N0} B | New: {newSubmitUndoUs:F1} us, {newSubmitUndoBytes:N0} B | Delta: {(1.0 - newSubmitUndoUs / oldSubmitUndoUs) * 100:F1}% time, {(1.0 - (double)newSubmitUndoBytes / oldSubmitUndoBytes) * 100:F1}% alloc");
        output.WriteLine($"HitClick+Undo    | Old: {oldHitClickUs:F1} us, {oldHitClickBytes:N0} B | New: {newHitClickUs:F1} us, {newHitClickBytes:N0} B | Delta: {(1.0 - newHitClickUs / oldHitClickUs) * 100:F1}% time, {(1.0 - (double)newHitClickBytes / oldHitClickBytes) * 100:F1}% alloc");

        // Thread-local allocation assertions are immune to parallel test noise
        Assert.True(newScrollBytes < oldScrollBytes, $"Expected ScrollSessionForRenderAsync ({newScrollBytes} B) to allocate less than legacy ({oldScrollBytes} B).");
        Assert.True(newUndoBytes < oldUndoBytes, $"Expected UndoSessionForRenderAsync ({newUndoBytes} B) to allocate less than legacy ({oldUndoBytes} B).");
    }

    private static (double UsPerOp, long BytesPerOp) MeasureThreadLocal(int count, Action<int> action)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            action(i);
        }

        sw.Stop();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        return (sw.Elapsed.TotalMicroseconds / count, Math.Max(0L, allocAfter - allocBefore) / count);
    }

    private static async Task<(double UsPerOp, long BytesPerOp)> MeasureAsync(int count, Func<int, Task> action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            await action(i);
        }

        sw.Stop();
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        return (sw.Elapsed.TotalMicroseconds / count, Math.Max(0L, allocAfter - allocBefore) / count);
    }

    private static async Task<(AppUser User, GameApp App)> CreateScrollableButtonAppAsync(PlatformTestWorkspace ws)
    {
        AppUser user = await ws.Auth.GetOrEnsureLocalAdminAsync();
        GameApp app = await ws.Catalog.CreateAppAsync(user.Id, "RenderStateTurnApp");
        GameVersion ver = await ws.Catalog.InsertVersionAsync(user.Id, app.Id, "v1.0");

        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = "タイトル,RenderStateTurnApp\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] =
                """
                @SYSTEM_TITLE
                FOR LOCAL, 0, 80
                    PRINTFORML HISTORY_LINE_{LOCAL} WITH SAMPLE TEXT FOR LAYOUT
                NEXT
                PRINTL MENU_READY
                PRINTBUTTON "[100] Choice Alpha", 100
                PRINTL
                INPUT
                IF RESULT == 100
                    PRINTL CHOSE_100
                ELSE
                    PRINTFORML CHOSE_OTHER_{RESULT}
                ENDIF
                INPUT
                QUIT
                """,
        });

        GameLanguageSubmission sub = await ws.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
            VersionId: ver.Id,
            LanguageCode: "ja",
            UploadedByUserId: user.Id,
            AllowSourceDownload: false,
            ZipArchiveStream: zip));
        sub = await ws.Pipeline.WaitForCompilationAsync(sub.Id);
        Assert.Equal(SubmissionStatus.Published, sub.Status);

        return (user, app);
    }

    private static async Task RunPlayStageInteractiveTurnSpyCoreAsync(string dataRoot)
    {
        var callLog = new ConcurrentQueue<string>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHyperaPlatformCore(opts =>
        {
            opts.HostMode = PlatformHostMode.SingleUserLocalAdmin;
            opts.DataRootDirectory = dataRoot;
        });
        services.AddSingleton<IRuntimeSessionManager>(sp => new RecordingSessionManager(sp.GetRequiredService<RuntimeSessionManager>(), callLog));
        services.AddHyperaWebUi();
        services.AddSingleton<IJSRuntime, MinimalFakeJsRuntime>();
        services.AddSingleton<NavigationManager, MinimalFakeNavigationManager>();

        await using ServiceProvider sp = services.BuildServiceProvider();
        await sp.InitializeHyperaPlatformDatabaseAsync();

        IAuthService auth = sp.GetRequiredService<IAuthService>();
        IAppCatalogService catalog = sp.GetRequiredService<IAppCatalogService>();
        IPackagePipelineService pipeline = sp.GetRequiredService<IPackagePipelineService>();
        IRuntimeSessionManager sessions = sp.GetRequiredService<IRuntimeSessionManager>();

        AppUser admin = await auth.GetOrEnsureLocalAdminAsync();
        GameApp app = await catalog.CreateAppAsync(admin.Id, "PlayStageInlineTurnApp");
        GameVersion ver = await catalog.InsertVersionAsync(admin.Id, app.Id, "v1.0");

        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = "タイトル,PlayStageInlineTurnApp\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] =
                """
                @SYSTEM_TITLE
                FOR LOCAL, 0, 80
                    PRINTFORML SCROLL_LINE_{LOCAL}
                NEXT
                PRINTL MENU_READY
                PRINTBUTTON "[100] Choice Alpha", 100
                PRINTL
                INPUT
                PRINTL CHOSE_100
                INPUT
                QUIT
                """,
        });

        GameLanguageSubmission sub = await pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
            VersionId: ver.Id,
            LanguageCode: "ja",
            UploadedByUserId: admin.Id,
            AllowSourceDownload: false,
            ZipArchiveStream: zip));
        sub = await pipeline.WaitForCompilationAsync(sub.Id);
        Assert.Equal(SubmissionStatus.Published, sub.Status);

        await using var scope = sp.CreateAsyncScope();
        using var renderer = new MinimalTestRenderer(scope.ServiceProvider);

        var readyTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.RenderedHtmlUpdated += html =>
        {
            if (html.Contains("MENU_READY", StringComparison.Ordinal))
            {
                readyTcs.TrySetResult(html);
            }
        };

        HostWrapper? host = null;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(HostWrapper.AppId)] = app.Id,
            });
            host = await renderer.MountAndRenderAsync<HostWrapper>(parameters);
        });

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await readyTcs.Task.WaitAsync(timeoutCts.Token);

        Assert.NotNull(host?.Stage);
        PlayStage stage = host!.Stage!;

        // Fetch button coordinates via underlying manager without polluting spy log
        IReadOnlyList<RuntimeSessionSummary> userSessions = await sessions.ListUserSessionsAsync(admin.Id);
        RuntimeSessionSummary active = Assert.Single(userSessions);
        RuntimeSessionManager rawManager = sp.GetRequiredService<RuntimeSessionManager>();
        RuntimeSessionRenderState? rawState = await rawManager.GetSessionRenderStateAsync(active.SessionId, admin.Id, acknowledgeFrame: false);
        Assert.NotNull(rawState);
        FocusableTargetDto btnTarget = Assert.Single(rawState.FocusableTargets, t => t.DisplayValue == "100");

        // Drain initial attach calls
        while (callLog.TryDequeue(out _)) { }

        // 1. Scroll up via PlayStage
        await renderer.Dispatcher.InvokeAsync(() => stage.OnScrollLinesAsync(4));
        // 2. Scroll back to bottom via PlayStage
        await renderer.Dispatcher.InvokeAsync(() => stage.OnScrollToBottomAsync());

        // 3. Click button via PlayStage
        var afterClickTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.RenderedHtmlUpdated += html =>
        {
            if (html.Contains("CHOSE_100", StringComparison.Ordinal))
            {
                afterClickTcs.TrySetResult(html);
            }
        };

        await renderer.Dispatcher.InvokeAsync(() => stage.OnClickLogicalPointAsync(btnTarget.ActivationX, btnTarget.ActivationY, 1));
        string htmlAfterClick = await afterClickTcs.Task.WaitAsync(timeoutCts.Token);
        Assert.Contains("CHOSE_100", htmlAfterClick);

        // 4. Undo via PlayStage
        var afterUndoTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.RenderedHtmlUpdated += html =>
        {
            if (html.Contains("MENU_READY", StringComparison.Ordinal) &&
                !html.Contains("CHOSE_100", StringComparison.Ordinal))
            {
                afterUndoTcs.TrySetResult(html);
            }
        };

        await renderer.Dispatcher.InvokeAsync(() => stage.OnUndoShortcutAsync());
        string htmlAfterUndo = await afterUndoTcs.Task.WaitAsync(timeoutCts.Token);
        Assert.Contains("MENU_READY", htmlAfterUndo);
        Assert.DoesNotContain("CHOSE_100", htmlAfterUndo);

        // Let any queued frame listener ticks settle
        await Task.Delay(50);

        string[] calls = callLog.ToArray();
        Assert.Contains(calls, static c => c == "ScrollSessionForRenderAsync");
        Assert.Contains(calls, static c => c == "HitTestAndClickForRenderAsync");
        Assert.Contains(calls, static c => c == "UndoSessionForRenderAsync");
        Assert.DoesNotContain(calls, static c => c == "GetSessionRenderStateAsync");
        Assert.DoesNotContain(calls, static c => c == "ScrollSessionAsync");
        Assert.DoesNotContain(calls, static c => c == "HitTestAndClickAsync");
        Assert.DoesNotContain(calls, static c => c == "UndoSessionAsync");
        Assert.DoesNotContain(calls, static c => c == "SubmitInputAsync");

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        });

        renderer.ThrowIfUnhandledException();
    }

    private sealed class HostWrapper : ComponentBase, IAsyncDisposable
    {
        [Parameter]
        public Guid AppId { get; set; }

        public PlayStage? Stage { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<MudBlazor.MudPopoverProvider>(0);
            builder.CloseComponent();

            builder.OpenComponent<PlayStage>(1);
            builder.AddAttribute(2, nameof(PlayStage.AppId), AppId);
            builder.AddComponentReferenceCapture(3, c => Stage = (PlayStage)c);
            builder.CloseComponent();
        }

        public ValueTask DisposeAsync() => Stage is not null ? Stage.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class MinimalTestRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        private Exception? _unhandled;

        public event Action<string>? RenderedHtmlUpdated;

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public async Task<TComponent> MountAndRenderAsync<TComponent>(ParameterView parameters)
            where TComponent : IComponent
        {
            TComponent component = (TComponent)InstantiateComponent(typeof(TComponent));
            int id = AssignRootComponentId(component);
            await RenderRootComponentAsync(id, parameters);
            return component;
        }

        public void ThrowIfUnhandledException()
        {
            if (_unhandled is not null)
            {
                ExceptionDispatchInfo.Capture(_unhandled).Throw();
            }
        }

        protected override void HandleException(Exception exception)
        {
            _unhandled ??= exception;
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < renderBatch.UpdatedComponents.Count; i++)
            {
                ref readonly RenderTreeDiff diff = ref renderBatch.UpdatedComponents.Array[i];
                ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(diff.ComponentId);
                for (int f = 0; f < frames.Count; f++)
                {
                    ref readonly RenderTreeFrame frame = ref frames.Array[f];
                    if (frame.FrameType == RenderTreeFrameType.Text && !string.IsNullOrEmpty(frame.TextContent))
                    {
                        sb.Append(frame.TextContent);
                    }
                }
            }

            if (sb.Length > 0)
            {
                RenderedHtmlUpdated?.Invoke(sb.ToString());
            }

            return Task.CompletedTask;
        }
    }

    private sealed class MinimalFakeJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (typeof(TValue) == typeof(string) && identifier == "hyperaPlayer.registerAsset")
            {
                return ValueTask.FromResult((TValue)(object)$"blob:fake/{Guid.NewGuid():N}");
            }

            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class MinimalFakeNavigationManager : NavigationManager
    {
        public MinimalFakeNavigationManager()
        {
            Initialize("http://localhost/", "http://localhost/");
        }

        protected override void NavigateToCore(string uri, NavigationOptions options) { }
    }

    private sealed class RecordingSessionManager(IRuntimeSessionManager inner, ConcurrentQueue<string> log) : IRuntimeSessionManager
    {
        public Task<RuntimeSessionSnapshot> StartSessionAsync(Guid userId, Guid appId, Guid? explicitVersionId = null, string? explicitLanguageCode = null, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(StartSessionAsync));
            return inner.StartSessionAsync(userId, appId, explicitVersionId, explicitLanguageCode, cancellationToken);
        }

        public Task<RuntimeSessionSnapshot> RestartSessionAsync(Guid userId, Guid appId, Guid? explicitVersionId = null, string? explicitLanguageCode = null, CancellationToken cancellationToken = default) => inner.RestartSessionAsync(userId, appId, explicitVersionId, explicitLanguageCode, cancellationToken);
        public Task<RuntimeSessionSnapshot?> GetSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.GetSessionAsync(sessionId, userId, cancellationToken);

        public Task<RuntimeSessionRenderState?> GetSessionRenderStateAsync(Guid sessionId, Guid userId, long elapsedAnimationMs = 0, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(GetSessionRenderStateAsync));
            return inner.GetSessionRenderStateAsync(sessionId, userId, elapsedAnimationMs, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
        }

        public ISessionFrameSubscription SubscribeSessionFrames(Guid sessionId, Guid userId, bool requireExplicitAck = false) => inner.SubscribeSessionFrames(sessionId, userId, requireExplicitAck);
        public Task AcknowledgeSessionFrameAsync(Guid sessionId, Guid userId, long frameSequence, CancellationToken cancellationToken = default) => inner.AcknowledgeSessionFrameAsync(sessionId, userId, frameSequence, cancellationToken);
        public Task<SessionAssetPayload?> ReadSessionAssetAsync(Guid sessionId, Guid userId, string assetKey, long elapsedAnimationMs = 0, CancellationToken cancellationToken = default) => inner.ReadSessionAssetAsync(sessionId, userId, assetKey, elapsedAnimationMs, cancellationToken);

        public Task<SessionHitTestActionResult> HitTestAndClickAsync(Guid sessionId, Guid userId, float logicalX, float logicalY, int mouseButton = 0, bool submitIfInteractive = true, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(HitTestAndClickAsync));
            return inner.HitTestAndClickAsync(sessionId, userId, logicalX, logicalY, mouseButton, submitIfInteractive, cancellationToken);
        }

        public Task<SessionHitTestRenderResult> HitTestAndClickForRenderAsync(Guid sessionId, Guid userId, float logicalX, float logicalY, int mouseButton = 0, bool submitIfInteractive = true, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(HitTestAndClickForRenderAsync));
            return inner.HitTestAndClickForRenderAsync(sessionId, userId, logicalX, logicalY, mouseButton, submitIfInteractive, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
        }

        public Task<bool> UpdatePointerHoverAsync(Guid sessionId, Guid userId, float logicalX, float logicalY, bool isInsideViewport = true, CancellationToken cancellationToken = default) =>
            inner.UpdatePointerHoverAsync(sessionId, userId, logicalX, logicalY, isInsideViewport, cancellationToken);

        public Task<IReadOnlyList<RuntimeSessionSummary>> ListUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default) => inner.ListUserSessionsAsync(userId, cancellationToken);

        public Task<RuntimeSessionSnapshot> SubmitInputAsync(Guid sessionId, Guid userId, InputResponse input, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(SubmitInputAsync));
            return inner.SubmitInputAsync(sessionId, userId, input, cancellationToken);
        }

        public Task<RuntimeSessionRenderState?> SubmitInputForRenderAsync(Guid sessionId, Guid userId, InputResponse input, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(SubmitInputForRenderAsync));
            return inner.SubmitInputForRenderAsync(sessionId, userId, input, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
        }

        public Task<RuntimeSessionSnapshot> UndoSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(UndoSessionAsync));
            return inner.UndoSessionAsync(sessionId, userId, cancellationToken);
        }

        public Task<RuntimeSessionRenderState?> UndoSessionForRenderAsync(Guid sessionId, Guid userId, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(UndoSessionForRenderAsync));
            return inner.UndoSessionForRenderAsync(sessionId, userId, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
        }

        public Task<RuntimeSaveStateExport> ExportSaveStateAsync(Guid sessionId, Guid userId, string? summary = null, CancellationToken cancellationToken = default) => inner.ExportSaveStateAsync(sessionId, userId, summary, cancellationToken);
        public Task<RuntimeSaveStateImportResult> ImportSaveStateAsync(Guid sessionId, Guid userId, ReadOnlyMemory<byte> hssBytes, bool pushUndo = true, CancellationToken cancellationToken = default) => inner.ImportSaveStateAsync(sessionId, userId, hssBytes, pushUndo, cancellationToken);
        public Task<RuntimeSessionSnapshot> StepYieldedSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.StepYieldedSessionAsync(sessionId, userId, cancellationToken);

        public Task<RuntimeSessionSnapshot> ScrollSessionAsync(Guid sessionId, Guid userId, int deltaLines, bool scrollToBottom = false, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(ScrollSessionAsync));
            return inner.ScrollSessionAsync(sessionId, userId, deltaLines, scrollToBottom, cancellationToken);
        }

        public Task<RuntimeSessionRenderState?> ScrollSessionForRenderAsync(Guid sessionId, Guid userId, int deltaLines, bool scrollToBottom = false, long afterAudioEventSequence = 0, bool acknowledgeFrame = true, CancellationToken cancellationToken = default)
        {
            log.Enqueue(nameof(ScrollSessionForRenderAsync));
            return inner.ScrollSessionForRenderAsync(sessionId, userId, deltaLines, scrollToBottom, afterAudioEventSequence, acknowledgeFrame, cancellationToken);
        }

        public Task<bool> SetSessionScrollOffsetAsync(Guid sessionId, Guid userId, int scrollOffsetLines, CancellationToken cancellationToken = default) => inner.SetSessionScrollOffsetAsync(sessionId, userId, scrollOffsetLines, cancellationToken);
        public Task<bool> SetSessionMessageSkipAsync(Guid sessionId, Guid userId, bool enabled, CancellationToken cancellationToken = default) => inner.SetSessionMessageSkipAsync(sessionId, userId, enabled, cancellationToken);
        public Task<byte[]> RenderFramePngAsync(Guid sessionId, Guid userId, int? physicalWidth = null, int? physicalHeight = null, CancellationToken cancellationToken = default) => inner.RenderFramePngAsync(sessionId, userId, physicalWidth, physicalHeight, cancellationToken);
        public Task<IReadOnlyList<Hypera.Runtime.Inspection.CharacterRosterEntry>> GetSessionCharactersAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.GetSessionCharactersAsync(sessionId, userId, cancellationToken);
        public Task<IReadOnlyList<Hypera.Runtime.Inspection.VariableSummaryEntry>> ListSessionVariablesAsync(Guid sessionId, Guid userId, Hypera.Runtime.Inspection.VariableInspectorScope? scopeFilter = null, string? search = null, int? characterIndex = null, bool includeReadOnly = false, bool nonDefaultOnly = false, CancellationToken cancellationToken = default) => inner.ListSessionVariablesAsync(sessionId, userId, scopeFilter, search, characterIndex, includeReadOnly, nonDefaultOnly, cancellationToken);
        public Task<Hypera.Runtime.Inspection.VariableElementsPage?> InspectSessionVariableAsync(Guid sessionId, Guid userId, string variableName, Hypera.Runtime.Inspection.VariableInspectorScope scope = Hypera.Runtime.Inspection.VariableInspectorScope.Global, int? characterIndex = null, string? functionName = null, bool nonDefaultOnly = false, string? filter = null, int offset = 0, int limit = 200, CancellationToken cancellationToken = default) => inner.InspectSessionVariableAsync(sessionId, userId, variableName, scope, characterIndex, functionName, nonDefaultOnly, filter, offset, limit, cancellationToken);
        public Task<Hypera.Runtime.Inspection.VariableMutationResult> SetSessionVariableAsync(Guid sessionId, Guid userId, Hypera.Runtime.Inspection.VariableInspectorScope scope, string variableName, int[] indices, string rawValue, int? characterIndex = null, string? functionName = null, bool captureUndoCheckpoint = true, CancellationToken cancellationToken = default) => inner.SetSessionVariableAsync(sessionId, userId, scope, variableName, indices, rawValue, characterIndex, functionName, captureUndoCheckpoint, cancellationToken);
        public Task<Hypera.Runtime.Inspection.VariableScanResult> ScanSessionVariablesAsync(Guid sessionId, Guid userId, SessionVariableScanAction action, Hypera.Runtime.Inspection.VariableScanQuery? query = null, int maxResults = 500, CancellationToken cancellationToken = default) => inner.ScanSessionVariablesAsync(sessionId, userId, action, query, maxResults, cancellationToken);
        public Task<SideConsoleExecutionResult> ExecuteSessionSideConsoleAsync(Guid sessionId, Guid userId, string code, int maxInstructions = 200_000, bool captureUndoCheckpoint = true, CancellationToken cancellationToken = default) => inner.ExecuteSessionSideConsoleAsync(sessionId, userId, code, maxInstructions, captureUndoCheckpoint, cancellationToken);
        public Task<Hypera.Runtime.Replay.ReplayLiveSnapshot> GetSessionReplayStatusAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.GetSessionReplayStatusAsync(sessionId, userId, cancellationToken);
        public Task<Hypera.Runtime.Replay.ReplayLiveSnapshot> StartSessionReplayRecordingAsync(Guid sessionId, Guid userId, int keyframeInterval = 10, CancellationToken cancellationToken = default) => inner.StartSessionReplayRecordingAsync(sessionId, userId, keyframeInterval, cancellationToken);
        public Task<RuntimeReplayExport?> StopSessionReplayRecordingAsync(Guid sessionId, Guid userId, bool saveTape = true, CancellationToken cancellationToken = default) => inner.StopSessionReplayRecordingAsync(sessionId, userId, saveTape, cancellationToken);
        public Task<RuntimeReplayExport> ExportSessionMinimalReproAsync(Guid sessionId, Guid userId, int maxTrailingInputs = 50, CancellationToken cancellationToken = default) => inner.ExportSessionMinimalReproAsync(sessionId, userId, maxTrailingInputs, cancellationToken);
        public Task<SessionReplayPlaybackResult> StartSessionReplayPlaybackAsync(Guid sessionId, Guid userId, ReadOnlyMemory<byte> hrepBytes, CancellationToken cancellationToken = default) => inner.StartSessionReplayPlaybackAsync(sessionId, userId, hrepBytes, cancellationToken);
        public Task<SessionReplayStepResult> StepSessionReplayAsync(Guid sessionId, Guid userId, int steps = 1, CancellationToken cancellationToken = default) => inner.StepSessionReplayAsync(sessionId, userId, steps, cancellationToken);
        public Task<SessionReplayStepResult> SeekSessionReplayAsync(Guid sessionId, Guid userId, int targetInputIndex, CancellationToken cancellationToken = default) => inner.SeekSessionReplayAsync(sessionId, userId, targetInputIndex, cancellationToken);
        public Task<RuntimeSessionSnapshot> StopSessionReplayPlaybackAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.StopSessionReplayPlaybackAsync(sessionId, userId, cancellationToken);
        public Task<bool> StopSessionAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.StopSessionAsync(sessionId, userId, cancellationToken);
        public Task<int> StopSessionsForAppAsync(Guid appId, CancellationToken cancellationToken = default) => inner.StopSessionsForAppAsync(appId, cancellationToken);
        public Task<int> EvictIdleSessionsAsync(TimeSpan idleTimeout, CancellationToken cancellationToken = default) => inner.EvictIdleSessionsAsync(idleTimeout, cancellationToken);
    }
}
