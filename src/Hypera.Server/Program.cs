using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Hypera.Localization;
using Hypera.Platform;
using Hypera.Platform.Domain;
using Hypera.Server.Auth;
using Hypera.Server.Components;
using Hypera.Server.Endpoints;
using Hypera.Server.Services;
using Hypera.Web.UI;
using Hypera.Web.UI.Localization;
using Hypera.Web.UI.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();

bool hasExplicitUrls =
    !string.IsNullOrWhiteSpace(builder.Configuration["urls"]) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) ||
    builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any();

if (!hasExplicitUrls)
{
    builder.WebHost.UseUrls("http://0.0.0.0:5080");
}

builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.Limits.MaxRequestBodySize = PlatformSettings.DefaultMaxUploadBytes;
});

builder.Services.Configure<FormOptions>(formOptions =>
{
    formOptions.MultipartBodyLengthLimit = PlatformSettings.DefaultMaxUploadBytes;
    formOptions.ValueLengthLimit = int.MaxValue;
});

builder.Services.AddHyperaPlatformCore((sp, options) =>
{
    IConfiguration config = sp.GetRequiredService<IConfiguration>();
    IWebHostEnvironment env = sp.GetRequiredService<IWebHostEnvironment>();

    string configuredDataRoot = config["Hypera:DataRoot"]
        ?? Path.Combine(env.ContentRootPath, "data");

    if (!Path.IsPathRooted(configuredDataRoot))
    {
        configuredDataRoot = Path.Combine(env.ContentRootPath, configuredDataRoot);
    }

    options.HostMode = PlatformHostMode.MultiUserServer;
    options.DataRootDirectory = configuredDataRoot;
    options.MaxUndoSteps = Math.Max(0, config.GetValue("Hypera:MaxUndoSteps", 1));
    options.AutoRollbackOnError = config.GetValue("Hypera:AutoRollbackOnError", true);
    options.MaxDecodeParallelism = config.GetValue("Hypera:MaxDecodeParallelism", 1);
    options.AllowSoftLimitOverride = config.GetValue("Hypera:AllowSoftLimitOverride", false);
    options.MaxHepSingleEntryUncompressedBytes = config.GetValue<long?>("Hypera:MaxHepSingleEntryUncompressedBytes");
    options.MaxBytecodeInstructionCount = config.GetValue<int?>("Hypera:MaxBytecodeInstructionCount");
    options.MaxBytecodeStaticVariableCount = config.GetValue<int?>("Hypera:MaxBytecodeStaticVariableCount");
    options.AllowNativePlugins = config.GetValue("Hypera:AllowNativePlugins", true);
    options.AllowShippedPluginsOnServer = config.GetValue("Hypera:AllowShippedPluginsOnServer", false);
    options.AutoEnableNewPlugins = config.GetValue("Hypera:AutoEnableNewPlugins", true);
    options.StrictPluginConflicts = config.GetValue("Hypera:StrictPluginConflicts", false);
    options.RequireVerifiedPlugins = config.GetValue("Hypera:RequireVerifiedPlugins", false);
    options.PluginTrustBundlePath = config["Hypera:PluginTrustBundlePath"];
    options.PluginTrustServiceUrl = config["Hypera:PluginTrustServiceUrl"]
        ?? Hypera.Platform.Plugins.OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl();
    options.UseOfficialTrustDefaults = config.GetValue("Hypera:UseOfficialTrustDefaults", true);
    options.AllowPluginNetworkOnServer = config.GetValue("Hypera:AllowPluginNetworkOnServer", false);
    string[]? allowedHosts = config.GetSection("Hypera:AllowedServerPluginNetworkHosts").Get<string[]>();
    if (allowedHosts is { Length: > 0 })
    {
        options.AllowedServerPluginNetworkHosts = [.. allowedHosts];
    }

    options.AllowPluginStorage = config.GetValue("Hypera:AllowPluginStorage", true);
    options.MaxPluginRunningTasks = config.GetValue<int?>("Hypera:MaxPluginRunningTasks");
    options.MaxPluginAnswerBytes = config.GetValue<int?>("Hypera:MaxPluginAnswerBytes");
    string[]? rootKeys = config.GetSection("Hypera:PluginTrustRootKeyPaths").Get<string[]>();
    if (rootKeys is { Length: > 0 })
    {
        options.PluginTrustRootKeyPaths = [.. rootKeys];
    }

    string[]? authorKeys = config.GetSection("Hypera:PluginAuthorKeyPaths").Get<string[]>();
    if (authorKeys is { Length: > 0 })
    {
        options.PluginAuthorKeyPaths = [.. authorKeys];
    }
});

builder.Services.AddSingleton(sp =>
{
    PlatformHostOptions hostOptions = sp.GetRequiredService<PlatformHostOptions>();
    string localesDir = hostOptions.GetLocalesDirectory();
    Directory.CreateDirectory(localesDir);

    var localizer = new HyperaLocalizer(loadBuiltIn: true);
    WebUiLocales.RegisterInto(localizer);
    localizer.LoadExternalDirectory(localesDir, enableWatcher: true);
    return localizer;
});

builder.Services.AddSingleton<ServerWasmHostOptions>();
builder.Services.AddSingleton<IClientWasmPlayCapability>(sp => sp.GetRequiredService<ServerWasmHostOptions>());

builder.Services.AddHyperaWebUi();

int cookieExpirationDays = Math.Clamp(
    builder.Configuration.GetValue("Hypera:AuthCookieExpirationDays", 14),
    1,
    365);

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "Hypera.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromDays(cookieExpirationDays);
        options.LoginPath = "/login";
        options.LogoutPath = "/api/auth/logout";
        options.AccessDeniedPath = "/login";
        options.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = ctx =>
            {
                if (ctx.Request.Path.StartsWithSegments("/api"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                }

                ctx.Response.Redirect(ctx.RedirectUri);
                return Task.CompletedTask;
            },
            OnRedirectToAccessDenied = ctx =>
            {
                if (ctx.Request.Path.StartsWithSegments("/api"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                }

                ctx.Response.Redirect(ctx.RedirectUri);
                return Task.CompletedTask;
            },
            OnValidatePrincipal = HyperaCookieEvents.ValidatePrincipalAsync,
        };
    });

builder.Services.AddAuthorization();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    IConfigurationSection forwardedSection = builder.Configuration.GetSection("Hypera:ForwardedHeaders");
    bool? explicitEnabled = forwardedSection.GetValue<bool?>("Enabled");
    string[]? knownProxies = forwardedSection.GetSection("KnownProxies").Get<string[]>();
    string[]? knownNetworks = forwardedSection.GetSection("KnownNetworks").Get<string[]>();
    bool hasExplicitProxiesOrNetworks =
        (knownProxies is { Length: > 0 }) || (knownNetworks is { Length: > 0 });

    if (explicitEnabled == false || (explicitEnabled is null && !hasExplicitProxiesOrNetworks))
    {
        options.ForwardedHeaders = ForwardedHeaders.None;
        return;
    }

    if (hasExplicitProxiesOrNetworks)
    {
        var parsedProxies = new List<IPAddress>();
        if (knownProxies is not null)
        {
            foreach (string entry in knownProxies)
            {
                if (IPAddress.TryParse(entry?.Trim(), out IPAddress? proxyIp))
                {
                    parsedProxies.Add(proxyIp);
                }
            }
        }

        var parsedNetworks = new List<System.Net.IPNetwork>();
        if (knownNetworks is not null)
        {
            foreach (string entry in knownNetworks)
            {
                if (System.Net.IPNetwork.TryParse(entry?.Trim(), out System.Net.IPNetwork network))
                {
                    parsedNetworks.Add(network);
                }
            }
        }

        if (parsedProxies.Count == 0 && parsedNetworks.Count == 0)
        {
            options.ForwardedHeaders = ForwardedHeaders.None;
            return;
        }

        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (IPAddress proxyIp in parsedProxies)
        {
            options.KnownProxies.Add(proxyIp);
        }

        foreach (System.Net.IPNetwork network in parsedNetworks)
        {
            options.KnownIPNetworks.Add(network);
        }
    }

    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = Math.Clamp(forwardedSection.GetValue("ForwardLimit", 1), 1, 16);
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        HttpRequest request = context.HttpContext.Request;
        bool wantsJson = AuthEndpoints.WantsJsonResponse(request);
        string? formPagePath = null;
        if (!wantsJson)
        {
            if (request.Path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase))
            {
                formPagePath = "/login";
            }
            else if (request.Path.Equals("/api/auth/register", StringComparison.OrdinalIgnoreCase))
            {
                formPagePath = "/register";
            }
        }

        if (formPagePath is not null)
        {
            string? rawReturnUrl = null;
            if (request.HasFormContentType)
            {
                try
                {
                    IFormCollection form = await request.ReadFormAsync(cancellationToken);
                    rawReturnUrl = form["returnUrl"].FirstOrDefault();
                }
                catch (InvalidDataException)
                {
                }
                catch (BadHttpRequestException)
                {
                }
            }

            rawReturnUrl ??= request.Query["returnUrl"].FirstOrDefault();
            string sanitizedReturnUrl = AuthClaimsFactory.SanitizeLocalReturnUrl(rawReturnUrl, "/");
            string redirectUrl = AuthEndpoints.BuildAuthErrorRedirectUrl(formPagePath, "rate_limited", sanitizedReturnUrl);
            context.HttpContext.Response.Redirect(redirectUrl, permanent: false);
            return;
        }

        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            succeeded = false,
            errorCode = "rate_limited",
        }, cancellationToken);
    };

    options.AddPolicy(AuthEndpoints.AuthRateLimitPolicyName, httpContext =>
    {
        IConfiguration config = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        int permitLimit = Math.Clamp(config.GetValue("Hypera:AuthRateLimitPermitLimit", 10), 1, 10_000);
        int windowSeconds = Math.Clamp(config.GetValue("Hypera:AuthRateLimitWindowSeconds", 60), 1, 3600);
        IPAddress? remoteIp = httpContext.Connection.RemoteIpAddress;
        if (remoteIp is { IsIPv4MappedToIPv6: true })
        {
            remoteIp = remoteIp.MapToIPv4();
        }

        string partitionKey = remoteIp?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromSeconds(windowSeconds),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });
});
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, HyperaRevalidatingAuthenticationStateProvider>();

long maxSignalRMessageBytes = Math.Max(
    1024L * 1024L,
    builder.Configuration.GetValue("Hypera:SignalRMaxReceiveMessageBytes", 64L * 1024L * 1024L));

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddHubOptions(hubOptions =>
    {
        hubOptions.MaximumReceiveMessageSize = maxSignalRMessageBytes;
    });

builder.Services.AddHostedService<RuntimeSessionEvictionHostedService>();
builder.Services.AddHostedService<PluginTrustRefreshHostedService>();

WebApplication app = builder.Build();

await app.Services.InitializeHyperaPlatformDatabaseAsync();

if (!string.IsNullOrWhiteSpace(app.Environment.WebRootPath) &&
    Directory.Exists(app.Environment.WebRootPath))
{
    app.UseStaticFiles();
}

ServerWasmHostOptions wasmHostOptions = app.Services.GetRequiredService<ServerWasmHostOptions>();
if (wasmHostOptions.IsAvailable && !string.IsNullOrWhiteSpace(wasmHostOptions.RuntimePhysicalDirectory))
{
    var wasmContentTypes = new FileExtensionContentTypeProvider();
    wasmContentTypes.Mappings[".wasm"] = "application/wasm";
    wasmContentTypes.Mappings[".dat"] = "application/octet-stream";
    wasmContentTypes.Mappings[".blat"] = "application/octet-stream";
    wasmContentTypes.Mappings[".pdb"] = "application/octet-stream";
    wasmContentTypes.Mappings[".dll"] = "application/octet-stream";
    wasmContentTypes.Mappings[".webcil"] = "application/octet-stream";
    wasmContentTypes.Mappings[".symbols"] = "application/octet-stream";
    wasmContentTypes.Mappings[".hime"] = "application/octet-stream";
    wasmContentTypes.Mappings[".mjs"] = "text/javascript";
    wasmContentTypes.Mappings[".ts"] = "text/plain";

    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(wasmHostOptions.RuntimePhysicalDirectory),
        RequestPath = ServerWasmHostOptions.RuntimeRequestPath,
        ContentTypeProvider = wasmContentTypes,
        ServeUnknownFileTypes = false,
    });

    if (!string.IsNullOrWhiteSpace(wasmHostOptions.RuntimeFrameworkDirectory) &&
        Directory.Exists(wasmHostOptions.RuntimeFrameworkDirectory))
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(wasmHostOptions.RuntimeFrameworkDirectory),
            RequestPath = $"{ServerWasmHostOptions.RuntimeRequestPath}/_framework",
            ContentTypeProvider = wasmContentTypes,
            ServeUnknownFileTypes = false,
        });
    }

    if (!string.IsNullOrWhiteSpace(wasmHostOptions.RuntimeImeDirectory) &&
        Directory.Exists(wasmHostOptions.RuntimeImeDirectory))
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(wasmHostOptions.RuntimeImeDirectory),
            RequestPath = $"{ServerWasmHostOptions.RuntimeRequestPath}/ime",
            ContentTypeProvider = wasmContentTypes,
            ServeUnknownFileTypes = false,
        });
    }
}

app.UseForwardedHeaders();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();

app.MapGet("/healthz", (PlatformHostOptions opts) => Results.Ok(new
{
    status = "ok",
    hostMode = opts.HostMode.ToString(),
})).AllowAnonymous();

app.MapAuthEndpoints();
app.MapDownloadEndpoints();
app.MapSaveStateEndpoints();
app.MapReplayEndpoints();
app.MapWasmEndpoints();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddAdditionalAssemblies(typeof(Routes).Assembly);

app.Run();

public partial class Program;
