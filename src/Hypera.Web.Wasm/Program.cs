using System.Text;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Localization;
using Hypera.Platform;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Web.UI;
using Hypera.Web.UI.Localization;
using Hypera.Web.UI.Services;
using Hypera.Web.Wasm;
using Hypera.Web.Wasm.Services;
using Hypera.Web.Wasm.Storage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

WebAssemblyHostBuilder builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddSingleton(new PlatformHostOptions
{
    HostMode = PlatformHostMode.SingleUserLocalAdmin,
    DataRootDirectory = "indexeddb://hypera-web-wasm",
    MaxDecodeParallelism = 1,
    AllowSoftLimitOverride = false,
});

builder.Services.AddSingleton(_ =>
{
    var localizer = new HyperaLocalizer(loadBuiltIn: true);
    WebUiLocales.RegisterInto(localizer);
    return localizer;
});

builder.Services.AddSingleton<BrowserStorageBridge>();
builder.Services.AddSingleton<BrowserLocalStateStore>();
builder.Services.AddSingleton<ISoftLimitApprovalStore, BrowserSoftLimitApprovalStore>();
builder.Services.AddSingleton<IPlaySessionActiveTracker, PlaySessionActiveTracker>();

builder.Services.AddSingleton<IAuthService, BrowserLocalAuthService>();
builder.Services.AddSingleton<IAppCatalogService, BrowserLocalCatalogService>();
builder.Services.AddSingleton<IVersionResolutionService, BrowserLocalVersionResolutionService>();
builder.Services.AddSingleton<IPackagePipelineService, BrowserLocalPackagePipelineService>();
builder.Services.AddSingleton<IUserSaveService, BrowserLocalUserSaveService>();
builder.Services.AddSingleton<IBinaryReputationService, BrowserLocalBinaryReputationService>();
builder.Services.AddSingleton<BrowserLocalPluginManagementService>();
builder.Services.AddSingleton<IPluginManagementService>(sp => sp.GetRequiredService<BrowserLocalPluginManagementService>());
builder.Services.AddSingleton<IRuntimeSessionManager, BrowserLocalRuntimeSessionManager>();

builder.Services.AddScoped<IPlayStageSaveStateClient, BrowserLocalSaveStateClient>();
builder.Services.AddScoped<ILocalFilePickerService, BrowserLocalFilePickerService>();
builder.Services.AddSingleton<IHostInputPlatformProvider>(_ =>
    new FixedHostInputPlatformProvider(HostPlatformPreset.Web));
builder.Services.AddSingleton<IOskCandidateEngine>(_ =>
    new BrowserLazyOskCandidateEngine(new Uri(builder.HostEnvironment.BaseAddress)));

builder.Services.AddHyperaWebUi();
builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, BrowserLocalAuthStateProvider>();

await builder.Build().RunAsync();
