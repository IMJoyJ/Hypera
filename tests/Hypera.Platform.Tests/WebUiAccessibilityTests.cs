using System.Reflection;
using System.Text.RegularExpressions;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Localization;
using Hypera.Platform;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Web.UI.Components;
using Hypera.Web.UI.Pages;
using Hypera.Web.UI.Services;
using Hypera.Web.UI.Theming;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class WebUiAccessibilityTests
{
    [Fact]
    public void HyperaIconButton_RequiresAriaLabel_AndRendersAccessibleName()
    {
        PropertyInfo? ariaLabelProp = typeof(HyperaIconButton).GetProperty(nameof(HyperaIconButton.AriaLabel));
        Assert.NotNull(ariaLabelProp);
        Assert.NotNull(ariaLabelProp!.GetCustomAttribute<EditorRequiredAttribute>());
    }

    [Fact]
    public void HyperaLabeledSlider_RequiresAriaLabel()
    {
        PropertyInfo? ariaLabelProp = typeof(HyperaLabeledSlider<int>).GetProperty(nameof(HyperaLabeledSlider<int>.AriaLabel));
        Assert.NotNull(ariaLabelProp);
        Assert.NotNull(ariaLabelProp!.GetCustomAttribute<EditorRequiredAttribute>());
    }

    [Fact]
    public async Task HyperaIconButton_RendersAriaLabel_WithoutTooltip()
    {
        string html = await RenderComponentAsync<HyperaIconButton>(new Dictionary<string, object?>
        {
            [nameof(HyperaIconButton.Icon)] = Icons.Material.Filled.Close,
            [nameof(HyperaIconButton.AriaLabel)] = "Close panel",
            ["tabindex"] = "-1",
            ["data-testid"] = "close-btn",
        });

        Assert.Matches(@"<button\b[^>]*\baria-label=""Close panel""", html);
        Assert.Matches(@"<button\b[^>]*\btabindex=""-1""", html);
        Assert.Matches(@"<button\b[^>]*\bdata-testid=""close-btn""", html);
    }

    [Fact]
    public async Task HyperaIconButton_RendersAriaLabel_WithTooltipAndHref()
    {
        string html = await RenderComponentAsync<HyperaIconButton>(new Dictionary<string, object?>
        {
            [nameof(HyperaIconButton.Icon)] = Icons.Material.Filled.Download,
            [nameof(HyperaIconButton.AriaLabel)] = "Download package",
            [nameof(HyperaIconButton.TooltipText)] = "Download package",
            [nameof(HyperaIconButton.Href)] = "/api/download/1",
        });

        Assert.Matches(@"<a\b[^>]*\baria-label=""Download package""", html);
        Assert.Matches(@"<a\b[^>]*\bhref=""/api/download/1""", html);
    }

    [Fact]
    public async Task HyperaLabeledSlider_IntAndFloat_RenderProgrammaticLabelAndRangeInput()
    {
        string intHtml = await RenderComponentAsync<HyperaLabeledSlider<int>>(new Dictionary<string, object?>
        {
            [nameof(HyperaLabeledSlider<int>.AriaLabel)] = "Playback position",
            [nameof(HyperaLabeledSlider<int>.Value)] = 42,
            [nameof(HyperaLabeledSlider<int>.Min)] = 0,
            [nameof(HyperaLabeledSlider<int>.Max)] = 100,
        });

        Assert.Contains("<label", intHtml);
        Assert.Contains("class=\"hypera-sr-only\"", intHtml);
        Assert.DoesNotContain("position:absolute", intHtml);
        Assert.Contains("Playback position", intHtml);
        Assert.Matches(@"<input\b[^>]*\btype=""range""", intHtml);

        string floatHtml = await RenderComponentAsync<HyperaLabeledSlider<float>>(new Dictionary<string, object?>
        {
            [nameof(HyperaLabeledSlider<float>.AriaLabel)] = "Master volume",
            [nameof(HyperaLabeledSlider<float>.Value)] = 0.5f,
            [nameof(HyperaLabeledSlider<float>.Min)] = 0f,
            [nameof(HyperaLabeledSlider<float>.Max)] = 1f,
            [nameof(HyperaLabeledSlider<float>.Step)] = 0.05f,
        });

        Assert.Contains("<label", floatHtml);
        Assert.Contains("class=\"hypera-sr-only\"", floatHtml);
        Assert.Contains("Master volume", floatHtml);
        Assert.Matches(@"<input\b[^>]*\btype=""range""", floatHtml);
    }

    [Fact]
    public void HyperaTheme_TooltipZIndex_RendersAboveSideDrawers()
    {
        // .hypera-side-drawer uses z-index: 2000 and .hypera-side-drawer-backdrop uses 1990 in hyperaUi.css.
        Assert.True(
            HyperaTheme.Theme.ZIndex.Tooltip > 2000,
            $"Expected HyperaTheme.Theme.ZIndex.Tooltip > 2000 so MudTooltip renders above side drawers, got {HyperaTheme.Theme.ZIndex.Tooltip}.");
        Assert.Equal(2200, HyperaTheme.Theme.ZIndex.Tooltip);
    }

    [Fact]
    public async Task OskOverlay_RomajiToggle_EmitsExplicitAriaPressedBooleanStrings()
    {
        var session = new OskSession();
        session.Open(OskTab.Hiragana);

        string offHtml = await RenderComponentAsync<OskOverlay>(new Dictionary<string, object?>
        {
            [nameof(OskOverlay.Session)] = session,
        });
        Assert.Matches(@"<button\b[^>]*\baria-pressed=""false""", offHtml);

        session.ToggleRomajiMode();
        string onHtml = await RenderComponentAsync<OskOverlay>(new Dictionary<string, object?>
        {
            [nameof(OskOverlay.Session)] = session,
        });
        Assert.Matches(@"<button\b[^>]*\baria-pressed=""true""", onHtml);
    }

    [Fact]
    public async Task LoginPage_RendersUsernameAndCurrentPasswordAutocompleteTokens()
    {
        string html = await RenderComponentAsync<Login>(new Dictionary<string, object?>());

        Assert.Matches(@"<input\b[^>]*\bautocomplete=""username""", html);
        Assert.Matches(@"<input\b[^>]*\bautocomplete=""current-password""", html);
    }

    [Fact]
    public async Task RegisterPage_RendersUsernameAndNewPasswordAutocompleteTokens()
    {
        string html = await RenderComponentAsync<Register>(new Dictionary<string, object?>());

        Assert.Matches(@"<input\b[^>]*\bautocomplete=""username""", html);
        Assert.Matches(@"<input\b[^>]*\bautocomplete=""new-password""", html);
    }

    [Fact]
    public async Task MudTextField_WithUserAttributesAriaLabel_RendersAriaLabelOnInput()
    {
        string html = await RenderComponentAsync<MudTextField<string>>(new Dictionary<string, object?>
        {
            [nameof(MudTextField<string>.Placeholder)] = "Search apps",
            [nameof(MudTextField<string>.UserAttributes)] = new Dictionary<string, object>
            {
                ["aria-label"] = "Search apps",
            },
        });

        Assert.Matches(@"<input\b[^>]*\baria-label=""Search apps""", html);
    }

    [Fact]
    public async Task MudSwitch_WithAriaLabel_RendersAccessibleNameOnCheckboxInput()
    {
        string html = await RenderComponentAsync<MudSwitch<bool>>(new Dictionary<string, object?>
        {
            [nameof(MudSwitch<bool>.Value)] = true,
            ["aria-label"] = "Enable Sample Plugin",
        });

        // Verify whether the checkbox/switch input itself receives aria-label or is wrapped by a <label> with text.
        bool inputHasAriaLabel = Regex.IsMatch(html, @"<input\b[^>]*\baria-label=""Enable Sample Plugin""");
        Assert.True(inputHasAriaLabel, $"Expected <input> to carry aria-label directly, but rendered:\n{html}");
    }

    [Fact]
    public void StaticWasmHostPages_ProvideProgrammaticLabelsForInputs()
    {
        string repoRoot = FindRepoRoot();

        string wasmPlayHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "Hypera.Server", "wwwroot", "wasm-play.html"));
        Assert.Contains("<label for=\"inputBox\"", wasmPlayHtml);
        Assert.Matches(@"<input\b[^>]*\bid=""inputBox""[^>]*\baria-label=""", wasmPlayHtml);
        Assert.Matches(@"<select\b[^>]*\bid=""slotSelect""[^>]*\baria-label=""", wasmPlayHtml);

        string wasmIndexHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "Hypera.Wasm", "wwwroot", "index.html"));
        Assert.Contains("<label for=\"inputBox\"", wasmIndexHtml);
        Assert.Matches(@"<input\b[^>]*\bid=""inputBox""[^>]*\baria-label=""", wasmIndexHtml);
    }

    private static async Task<string> RenderComponentAsync<TComponent>(IDictionary<string, object?> parameters)
        where TComponent : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMudServices(options =>
        {
            options.PopoverOptions.CheckForPopoverProvider = false;
        });
        services.AddSingleton<IJSRuntime, NoOpJsRuntime>();
        services.AddSingleton<NavigationManager, StubNavigationManager>();
        services.AddSingleton(new HyperaLocalizer(loadBuiltIn: true));
        services.AddSingleton(new PlatformHostOptions
        {
            HostMode = PlatformHostMode.MultiUserServer,
        });
        services.AddSingleton<IAuthService, StubAuthService>();
        services.AddScoped<UiSessionState>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ParameterView view = ParameterView.FromDictionary(parameters);
            var output = await renderer.RenderComponentAsync<TComponent>(view);
            return output.ToHtmlString();
        });
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Packages.props")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test base directory.");
    }

    private sealed class NoOpJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager()
        {
            Initialize("http://localhost/", "http://localhost/");
        }

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }

    private sealed class StubAuthService : IAuthService
    {
        public Task<bool> HasAnyUsersAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<AuthResult> RegisterAsync(string username, string password, string? uiLanguage = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AuthResult(false, null, "not_implemented"));

        public Task<AuthResult> AuthenticateAsync(string username, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AuthResult(false, null, "not_implemented"));

        public Task<AppUser> GetOrEnsureLocalAdminAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AppUser?> GetUserByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<AppUser?>(null);

        public Task<IReadOnlyList<AppUser>> ListUsersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AppUser>>([]);

        public Task<AppUser> UpdateUserPreferencesAsync(Guid userId, UserPreferencesUpdate preferences, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<InputPreferences> GetInputPreferencesAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new InputPreferences());

        public Task<InputPreferences> UpdateInputPreferencesAsync(Guid userId, InputPreferences preferences, CancellationToken cancellationToken = default) =>
            Task.FromResult(preferences);

        public Task SetUserRoleAsync(Guid adminUserId, Guid targetUserId, UserRole role, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetUserDisabledAsync(Guid adminUserId, Guid targetUserId, bool isDisabled, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<PlatformSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PlatformSettings());

        public Task<PlatformSettings> UpdateSettingsAsync(Guid adminUserId, PlatformSettings updatedSettings, CancellationToken cancellationToken = default) =>
            Task.FromResult(updatedSettings);
    }
}
