using Hypera.Platform.Plugins;

namespace Hypera.Server.Services;

/// <summary>
/// Background refresh worker keeping the server's cached DSSE plugin trust bundle synchronized with
/// <see cref="OfficialPluginTrustDefaults.DefaultServiceBaseUrl"/> (or an operator-configured self-hosted trust URL)
/// using Section-8 jitter, <c>If-None-Match</c>/<c>304</c>, and exponential backoff.
/// </summary>
public sealed class PluginTrustRefreshHostedService(
    PluginTrustClient trustClient,
    ILogger<PluginTrustRefreshHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(trustClient.ServiceBaseUrl))
        {
            return;
        }

        // Initial non-blocking refresh shortly after startup when NeedsRefresh is true.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            await TryRefreshOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // Section 8: add random jitter up to 10 minutes on background refreshes to avoid thundering herds.
                int jitterSeconds = Random.Shared.Next(0, 600);
                await Task.Delay(TimeSpan.FromSeconds(jitterSeconds), stoppingToken);
                await TryRefreshOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task TryRefreshOnceAsync(CancellationToken ct)
    {
        try
        {
            PluginTrustRefreshResult res = await trustClient.RefreshAsync(force: false, ct);
            if (res.Updated && res.Mark is not null)
            {
                logger.LogInformation(
                    "Updated plugin trust bundle from {Url} to version {Version} (issuer={Issuer}, etag={ETag}).",
                    trustClient.ServiceBaseUrl,
                    res.Mark.Version,
                    res.Mark.Issuer,
                    res.ETag);
            }
            else if (!string.IsNullOrWhiteSpace(res.Warning))
            {
                logger.LogWarning("Plugin trust refresh warning: {Warning}", res.Warning);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Background plugin trust refresh failed; continuing with cached bundle.");
        }
    }
}
