using Hypera.Localization;
using Hypera.Platform.Services;
using Hypera.Web.UI.Localization;
using Hypera.Web.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MudBlazor;
using MudBlazor.Services;

namespace Hypera.Web.UI;

public static class WebUiServiceCollectionExtensions
{
    public static IServiceCollection AddHyperaWebUi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(_ =>
        {
            WebUiLocales.RegisterInto(HyperaLocalizer.Default);
            return HyperaLocalizer.Default;
        });
        services.AddScoped<UiSessionState>();
        services.TryAddScoped<IHyperaLiveAnnouncer, HyperaLiveAnnouncerService>();
        services.TryAddScoped<IHostWindowService, BrowserHostWindowService>();
        services.TryAddScoped<IPlayStageSaveStateClient, WebIndexedDbSaveStateClient>();
        services.TryAddSingleton<ILocalFilePickerService, NoOpLocalFilePickerService>();
        services.TryAddSingleton<IHostInputPlatformProvider, WebHostInputPlatformProvider>();
        services.TryAddSingleton<IClientWasmPlayCapability, DisabledClientWasmPlayCapability>();
        services.TryAddSingleton<IPluginManagementService, NoOpPluginManagementService>();
        services.AddMudServices(config =>
        {
            config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomRight;
            config.SnackbarConfiguration.PreventDuplicates = true;
            config.SnackbarConfiguration.VisibleStateDuration = 3500;
            config.SnackbarConfiguration.ShowTransitionDuration = 150;
            config.SnackbarConfiguration.HideTransitionDuration = 150;
        });

        return services;
    }
}
