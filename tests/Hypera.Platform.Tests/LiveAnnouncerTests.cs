#pragma warning disable BL0006
using Hypera.Platform.Domain;
using Hypera.Runtime;
using Hypera.Web.UI;
using Hypera.Web.UI.Components;
using Hypera.Web.UI.Layout;
using Hypera.Web.UI.Pages;
using Hypera.Web.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class LiveAnnouncerTests
{
    [Fact]
    public void AddHyperaWebUi_RegistersIHyperaLiveAnnouncerAsScoped()
    {
        var services = new ServiceCollection();
        services.AddHyperaWebUi();

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IHyperaLiveAnnouncer));
        Assert.NotNull(descriptor);
        Assert.Equal(ServiceLifetime.Scoped, descriptor!.Lifetime);

        using ServiceProvider sp = services.BuildServiceProvider();
        using IServiceScope scope1 = sp.CreateScope();
        using IServiceScope scope2 = sp.CreateScope();

        IHyperaLiveAnnouncer a1 = scope1.ServiceProvider.GetRequiredService<IHyperaLiveAnnouncer>();
        IHyperaLiveAnnouncer a2 = scope1.ServiceProvider.GetRequiredService<IHyperaLiveAnnouncer>();
        IHyperaLiveAnnouncer b1 = scope2.ServiceProvider.GetRequiredService<IHyperaLiveAnnouncer>();

        Assert.Same(a1, a2);
        Assert.NotSame(a1, b1);
    }

    [Fact]
    public void Announcer_DeduplicatesConsecutiveIdenticalMessages_AndSeparatesChannels()
    {
        var clock = new ManualTimeProvider();
        using var announcer = new HyperaLiveAnnouncerService(clock, TimeSpan.FromMilliseconds(50));

        int notifications = 0;
        announcer.Changed += () => notifications++;

        announcer.AnnouncePolite("   ");
        announcer.AnnouncePolite(null);
        Assert.Equal(0, notifications);
        Assert.Equal(string.Empty, announcer.PoliteMessage);

        announcer.AnnouncePolite("  Press a key...  ");
        Assert.Equal(1, notifications);
        Assert.Equal("Press a key...", announcer.PoliteMessage);
        Assert.Equal(string.Empty, announcer.AssertiveMessage);

        // Identical polite message without forceRepeat is suppressed
        announcer.AnnouncePolite("Press a key...");
        Assert.Equal(1, notifications);

        // Assertive channel is independent
        announcer.AnnounceAssertive("Runtime fault");
        Assert.Equal(2, notifications);
        Assert.Equal("Press a key...", announcer.PoliteMessage);
        Assert.Equal("Runtime fault", announcer.AssertiveMessage);

        // Identical assertive message without forceRepeat is suppressed
        announcer.AnnounceAssertive("Runtime fault");
        Assert.Equal(2, notifications);
    }

    [Fact]
    public void Announcer_ForceRepeat_ClearsThenReannouncesAfterDelay()
    {
        var clock = new ManualTimeProvider();
        using var announcer = new HyperaLiveAnnouncerService(clock, TimeSpan.FromMilliseconds(50));

        var observedPolite = new List<string>();
        announcer.Changed += () => observedPolite.Add(announcer.PoliteMessage);

        announcer.AnnouncePolite("Press a key...", forceRepeat: true);
        Assert.Equal(["Press a key..."], observedPolite);

        // Repeating the exact same prompt clears first so assistive tech notices the change
        announcer.AnnouncePolite("Press a key...", forceRepeat: true);
        Assert.Equal(["Press a key...", ""], observedPolite);
        Assert.Equal(string.Empty, announcer.PoliteMessage);

        // Advancing time completes the re-announcement
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(["Press a key...", "", "Press a key..."], observedPolite);
        Assert.Equal("Press a key...", announcer.PoliteMessage);
    }

    [Fact]
    public void Announcer_NewMessageCancelsPendingForceRepeatTimer()
    {
        var clock = new ManualTimeProvider();
        using var announcer = new HyperaLiveAnnouncerService(clock, TimeSpan.FromMilliseconds(50));

        announcer.AnnouncePolite("Press a key...", forceRepeat: true);
        announcer.AnnouncePolite("Press a key...", forceRepeat: true);
        Assert.Equal(string.Empty, announcer.PoliteMessage);

        // User cancels before the 50ms re-announce fires
        announcer.AnnouncePolite("Cancel Capture");
        Assert.Equal("Cancel Capture", announcer.PoliteMessage);

        // Advancing past the old timer must NOT overwrite the newer message
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal("Cancel Capture", announcer.PoliteMessage);
    }

    [Fact]
    public void Announcer_ThrottlesRapidUpdatesByKeyAndWindow()
    {
        var clock = new ManualTimeProvider();
        using var announcer = new HyperaLiveAnnouncerService(clock, TimeSpan.FromMilliseconds(50));

        var observed = new List<string>();
        announcer.Changed += () => observed.Add(announcer.PoliteMessage);

        announcer.AnnouncePolite("10s left", throttle: TimeSpan.FromSeconds(1), throttleKey: "timeout");
        clock.Advance(TimeSpan.FromMilliseconds(200));
        announcer.AnnouncePolite("9.8s left", throttle: TimeSpan.FromSeconds(1), throttleKey: "timeout");
        clock.Advance(TimeSpan.FromMilliseconds(700));
        announcer.AnnouncePolite("9.1s left", throttle: TimeSpan.FromSeconds(1), throttleKey: "timeout");

        Assert.Equal(["10s left"], observed);

        clock.Advance(TimeSpan.FromMilliseconds(200)); // 1.1s total elapsed since first announcement
        announcer.AnnouncePolite("5s left", throttle: TimeSpan.FromSeconds(1), throttleKey: "timeout");
        Assert.Equal(["10s left", "5s left"], observed);
    }

    [Fact]
    public void Announcer_Clear_ResetsRequestedChannels()
    {
        var clock = new ManualTimeProvider();
        using var announcer = new HyperaLiveAnnouncerService(clock, TimeSpan.FromMilliseconds(50));

        announcer.AnnouncePolite("Polite");
        announcer.AnnounceAssertive("Assertive");

        announcer.Clear(LiveAnnouncementPoliteness.Polite);
        Assert.Equal(string.Empty, announcer.PoliteMessage);
        Assert.Equal("Assertive", announcer.AssertiveMessage);

        announcer.Clear();
        Assert.Equal(string.Empty, announcer.PoliteMessage);
        Assert.Equal(string.Empty, announcer.AssertiveMessage);
    }

    [Fact]
    public async Task HyperaLiveAnnouncerComponent_RendersPersistentPoliteAndAssertiveRegions_AndUpdatesText()
    {
        var services = new ServiceCollection();
        services.AddHyperaWebUi();
        await using ServiceProvider sp = services.BuildServiceProvider();

        IHyperaLiveAnnouncer announcer = sp.GetRequiredService<IHyperaLiveAnnouncer>();
        using var renderer = new InspectableComponentRenderer(sp);

        int componentId = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            IComponent component = renderer.CreateComponent<HyperaLiveAnnouncer>();
            int id = renderer.AssignRoot(component);
            await renderer.RenderRootAsync(id, ParameterView.Empty);
            return id;
        });

        List<RenderedElement> initialElements = renderer.CaptureElements(componentId);
        RenderedElement polite = Assert.Single(initialElements, e => e.Attributes.TryGetValue("role", out string? r) && r == "status");
        RenderedElement assertive = Assert.Single(initialElements, e => e.Attributes.TryGetValue("role", out string? r) && r == "alert");

        Assert.Equal("hypera-sr-only", polite.Attributes["class"]);
        Assert.Equal("polite", polite.Attributes["aria-live"]);
        Assert.Equal("true", polite.Attributes["aria-atomic"]);
        Assert.Equal(string.Empty, polite.Text);

        Assert.Equal("hypera-sr-only", assertive.Attributes["class"]);
        Assert.Equal("assertive", assertive.Attributes["aria-live"]);
        Assert.Equal("true", assertive.Attributes["aria-atomic"]);
        Assert.Equal(string.Empty, assertive.Text);

        await renderer.Dispatcher.InvokeAsync(() =>
        {
            announcer.AnnouncePolite("Button navigation mode");
            announcer.AnnounceAssertive("Engine fault");
        });

        await renderer.WaitForRenderCountAsync(expectedMinimum: 2);

        List<RenderedElement> updatedElements = renderer.CaptureElements(componentId);
        RenderedElement updatedPolite = Assert.Single(updatedElements, e => e.Attributes.TryGetValue("role", out string? r) && r == "status");
        RenderedElement updatedAssertive = Assert.Single(updatedElements, e => e.Attributes.TryGetValue("role", out string? r) && r == "alert");

        Assert.Equal("Button navigation mode", updatedPolite.Text);
        Assert.Equal("Engine fault", updatedAssertive.Text);
    }

    [Fact]
    public async Task MainLayout_MountsHyperaLiveAnnouncerAtStartup()
    {
        string dataRoot = Path.Combine(Path.GetTempPath(), $"hypera_mainlayout_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHyperaPlatformCore(opts =>
            {
                opts.HostMode = PlatformHostMode.SingleUserLocalAdmin;
                opts.DataRootDirectory = dataRoot;
            });
            services.AddHyperaWebUi();
            services.AddSingleton<IJSRuntime, NoOpJsRuntime>();
            services.AddSingleton<NavigationManager, TestNavigationManager>();
            await using ServiceProvider sp = services.BuildServiceProvider();
            await sp.InitializeHyperaPlatformDatabaseAsync();

            using var renderer = new InspectableComponentRenderer(sp);

            int layoutId = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                IComponent layout = renderer.CreateComponent<MainLayout>();
                int id = renderer.AssignRoot(layout);
                await renderer.RenderRootAsync(id, ParameterView.Empty);
                return id;
            });

            Assert.True(renderer.ContainsComponent<HyperaLiveAnnouncer>(layoutId));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dataRoot))
            {
                try { Directory.Delete(dataRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task InputSettingsEditor_AnnouncesGamepadConnectionChangesAndCaptureCancel()
    {
        string dataRoot = Path.Combine(Path.GetTempPath(), $"hypera_inputeditor_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHyperaPlatformCore(opts =>
            {
                opts.HostMode = PlatformHostMode.SingleUserLocalAdmin;
                opts.DataRootDirectory = dataRoot;
            });
            services.AddHyperaWebUi();
            services.AddSingleton<IJSRuntime, NoOpJsRuntime>();
            services.AddSingleton<NavigationManager, TestNavigationManager>();
            await using ServiceProvider sp = services.BuildServiceProvider();
            await sp.InitializeHyperaPlatformDatabaseAsync();

            IHyperaLiveAnnouncer announcer = sp.GetRequiredService<IHyperaLiveAnnouncer>();
            using var renderer = new InspectableComponentRenderer(sp);

            InputSettingsEditor editor = null!;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                IComponent popover = renderer.CreateComponent<MudBlazor.MudPopoverProvider>();
                int popoverId = renderer.AssignRoot(popover);
                await renderer.RenderRootAsync(popoverId, ParameterView.Empty);

                editor = (InputSettingsEditor)renderer.CreateComponent<InputSettingsEditor>();
                int id = renderer.AssignRoot(editor);
                await renderer.RenderRootAsync(id, ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(InputSettingsEditor.UserId)] = Guid.Empty,
                }));
            });

            await renderer.Dispatcher.InvokeAsync(() => editor.OnGamepadCountChanged(1));
            Assert.Contains("1", announcer.PoliteMessage, StringComparison.Ordinal);

            string afterOne = announcer.PoliteMessage;
            await renderer.Dispatcher.InvokeAsync(() => editor.OnGamepadCountChanged(0));
            Assert.NotEqual(afterOne, announcer.PoliteMessage);
            Assert.False(string.IsNullOrWhiteSpace(announcer.PoliteMessage));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dataRoot))
            {
                try { Directory.Delete(dataRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void PlayStage_TimeoutAnnouncements_OnlyTriggerAtMilestonesWithoutPerTickSpam()
    {
        var announced = new List<int>();
        int lastThreshold = int.MaxValue;

        // Simulate 10.0s down to 0.1s in 0.1s increments (100 ticks)
        for (int tenths = 100; tenths >= 1; tenths--)
        {
            double remaining = tenths / 10.0;
            if (PlayStage.TrySelectTimeoutAnnouncementSeconds(10.0, remaining, ref lastThreshold, out int threshold))
            {
                announced.Add(threshold);
            }
        }

        Assert.Equal([10, 5, 3, 2, 1], announced);

        // Simulate 4.5s timeout: should announce 3, 2, 1 only (never 5 or 10)
        announced.Clear();
        lastThreshold = int.MaxValue;
        for (int tenths = 45; tenths >= 1; tenths--)
        {
            double remaining = tenths / 10.0;
            if (PlayStage.TrySelectTimeoutAnnouncementSeconds(4.5, remaining, ref lastThreshold, out int threshold))
            {
                announced.Add(threshold);
            }
        }

        Assert.Equal([3, 2, 1], announced);
    }

    [Fact]
    public void PlayStage_TimeoutAnnouncements_Consecutive321TicksWithJitter_AreNotDroppedByThrottle()
    {
        var clock = new ManualTimeProvider();
        using var announcer = new HyperaLiveAnnouncerService(clock, TimeSpan.FromMilliseconds(50));

        var observed = new List<string>();
        announcer.Changed += () => observed.Add(announcer.PoliteMessage);

        int lastThreshold = int.MaxValue;
        // Simulate 3 -> 2 -> 1 milestones firing 890ms apart (worst-case 100ms timer jitter)
        double[] remainingSamples = [3.0, 2.0, 1.0];
        for (int i = 0; i < remainingSamples.Length; i++)
        {
            if (i > 0)
            {
                clock.Advance(TimeSpan.FromMilliseconds(890));
            }

            if (PlayStage.TrySelectTimeoutAnnouncementSeconds(5.0, remainingSamples[i], ref lastThreshold, out int threshold))
            {
                announcer.AnnouncePolite(
                    $"{threshold}s",
                    throttle: PlayStage.TimeoutAnnouncementThrottle,
                    throttleKey: "playstage.timeout");
            }
        }

        Assert.Equal(["3s", "2s", "1s"], observed);
        Assert.True(PlayStage.TimeoutAnnouncementThrottle <= TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public void PlayStage_ShouldAnnounceTimeout_SuppressesNonInteractiveTimedWait()
    {
        Assert.False(PlayStage.ShouldAnnounceTimeout(InputRequestKind.TimedWait));
        Assert.True(PlayStage.ShouldAnnounceTimeout(InputRequestKind.IntValue));
        Assert.True(PlayStage.ShouldAnnounceTimeout(InputRequestKind.StringValue));
        Assert.True(PlayStage.ShouldAnnounceTimeout(InputRequestKind.AnyKey));
        Assert.True(PlayStage.ShouldAnnounceTimeout(InputRequestKind.OneInt));
        Assert.True(PlayStage.ShouldAnnounceTimeout(InputRequestKind.OneString));
        Assert.True(PlayStage.ShouldAnnounceTimeout(InputRequestKind.MouseClick));
    }

    [Fact]
    public void PlayStage_CombineModeAnnouncements_UsesLocaleAwareSeparator()
    {
        Assert.Equal("手柄控制中，按钮导航模式", PlayStage.CombineModeAnnouncements("手柄控制中", "按钮导航模式", "zh-CN"));
        Assert.Equal("ゲームパッド操作中、ボタン選択モード", PlayStage.CombineModeAnnouncements("ゲームパッド操作中", "ボタン選択モード", "ja"));
        Assert.Equal("Gamepad active, Button navigation mode", PlayStage.CombineModeAnnouncements("Gamepad active", "Button navigation mode", "en"));
    }

    [Fact]
    public void StaticWasmHtmlPages_IncludeRequiredLiveRegionSemantics()
    {
        string repoRoot = FindRepoRoot();

        string wasmPlayHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "Hypera.Server", "wwwroot", "wasm-play.html"));
        Assert.Contains("id=\"transportPill\" class=\"pill\" role=\"status\" aria-live=\"polite\" aria-atomic=\"true\"", wasmPlayHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"syncPill\" class=\"pill\" role=\"status\" aria-live=\"polite\" aria-atomic=\"true\"", wasmPlayHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"overlayMsg\" role=\"status\" aria-live=\"polite\" aria-atomic=\"true\"", wasmPlayHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"faultBar\" class=\"fault-hidden\" role=\"alert\" aria-live=\"assertive\" aria-atomic=\"true\"", wasmPlayHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("faultBar.style.display", wasmPlayHtml, StringComparison.Ordinal);

        string wasmIndexHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "Hypera.Wasm", "wwwroot", "index.html"));
        Assert.Contains("id=\"statusText\" role=\"status\" aria-live=\"polite\" aria-atomic=\"true\"", wasmIndexHtml, StringComparison.Ordinal);
        Assert.Contains("<span id=\"metaText\"></span>", wasmIndexHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"errorAlert\" class=\"error-hidden\" role=\"alert\" aria-live=\"assertive\" aria-atomic=\"true\"", wasmIndexHtml, StringComparison.Ordinal);
        Assert.Contains("setErrorAlert('');", wasmIndexHtml, StringComparison.Ordinal);
        Assert.Contains("const message = `挂载失败: ${err.message}`;", wasmIndexHtml, StringComparison.Ordinal);
        Assert.Contains("const message = `WASM 初始化失败: ${err.message}`;", wasmIndexHtml, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hypera.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Hypera.slnx repository root.");
    }

    private sealed record RenderedElement(string TagName, Dictionary<string, string> Attributes, string Text);

    private sealed class InspectableComponentRenderer : Renderer
    {
        private readonly object _renderGate = new();
        private int _renderCount;

        public InspectableComponentRenderer(IServiceProvider serviceProvider)
            : base(serviceProvider, NullLoggerFactory.Instance)
        {
        }

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public IComponent CreateComponent<TComponent>() where TComponent : IComponent =>
            InstantiateComponent(typeof(TComponent));

        public int AssignRoot(IComponent component) => AssignRootComponentId(component);

        public Task RenderRootAsync(int componentId, ParameterView parameters) =>
            RenderRootComponentAsync(componentId, parameters);

        public async Task WaitForRenderCountAsync(int expectedMinimum)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                lock (_renderGate)
                {
                    if (_renderCount >= expectedMinimum)
                    {
                        return;
                    }
                }

                await Task.Delay(10);
            }
        }

        public List<RenderedElement> CaptureElements(int componentId)
        {
            var elements = new List<RenderedElement>();
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(componentId);
            for (int i = 0; i < frames.Count; i++)
            {
                ref RenderTreeFrame frame = ref frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Element)
                {
                    continue;
                }

                var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
                string text = string.Empty;
                int subtreeEnd = i + frame.ElementSubtreeLength;
                for (int j = i + 1; j < subtreeEnd && j < frames.Count; j++)
                {
                    ref RenderTreeFrame child = ref frames.Array[j];
                    if (child.FrameType == RenderTreeFrameType.Attribute)
                    {
                        attrs[child.AttributeName] = child.AttributeValue?.ToString() ?? string.Empty;
                    }
                    else if (child.FrameType == RenderTreeFrameType.Text)
                    {
                        text += child.TextContent;
                    }
                }

                elements.Add(new RenderedElement(frame.ElementName, attrs, text));
            }

            return elements;
        }

        public bool ContainsComponent<TComponent>(int rootComponentId) where TComponent : IComponent
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(rootComponentId);
            for (int i = 0; i < frames.Count; i++)
            {
                ref RenderTreeFrame frame = ref frames.Array[i];
                if (frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(TComponent))
                {
                    return true;
                }
            }

            return false;
        }

        protected override void HandleException(Exception exception)
        {
            throw exception;
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            lock (_renderGate)
            {
                _renderCount++;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, GetUtcNow() + dueTime);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> due = [];
            lock (_gate)
            {
                _now += delta;
                for (int i = _timers.Count - 1; i >= 0; i--)
                {
                    ManualTimer t = _timers[i];
                    if (t.Disposed)
                    {
                        _timers.RemoveAt(i);
                    }
                    else if (t.DueAt <= _now)
                    {
                        due.Add(t);
                        _timers.RemoveAt(i);
                    }
                }
            }

            foreach (ManualTimer t in due)
            {
                if (!t.Disposed)
                {
                    t.Fire();
                }
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
        {
            public DateTimeOffset DueAt { get; private set; } = dueAt;

            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Disposed)
                {
                    return false;
                }

                DueAt = owner.GetUtcNow() + dueTime;
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose() => Disposed = true;

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class NoOpJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager()
        {
            Initialize("http://localhost/", "http://localhost/");
        }

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }
}
