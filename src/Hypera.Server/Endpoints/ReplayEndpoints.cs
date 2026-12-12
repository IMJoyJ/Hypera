using System.Globalization;
using System.Text;
using Hypera.Platform.Services;
using Hypera.Server.Auth;
using Microsoft.AspNetCore.Http.Features;

namespace Hypera.Server.Endpoints;

internal static class ReplayEndpoints
{
    public static IEndpointRouteBuilder MapReplayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/sessions/{sessionId:guid}/replay/repro", HandleExportMinimalReproAsync)
            .RequireAuthorization();

        endpoints.MapPost("/api/sessions/{sessionId:guid}/replay/play", HandleUploadAndStartReplayAsync)
            .RequireAuthorization()
            .DisableAntiforgery();

        return endpoints;
    }

    private static async Task<IResult> HandleExportMinimalReproAsync(
        Guid sessionId,
        HttpContext httpContext,
        IRuntimeSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        int tailInputs = 50;
        if (int.TryParse(httpContext.Request.Query["tailInputs"].FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            tailInputs = Math.Clamp(parsed, 1, 200);
        }

        try
        {
            RuntimeReplayExport export = await sessionManager.ExportSessionMinimalReproAsync(
                sessionId,
                userId,
                tailInputs,
                cancellationToken);

            IHeaderDictionary headers = httpContext.Response.Headers;
            headers.CacheControl = "no-store";
            headers["X-Hypera-Game-Key"] = export.GameKey;
            headers["X-Hypera-Module-Fingerprint"] = export.Header.ModuleFingerprint;
            headers["X-Hypera-Replay-Inputs"] = export.Header.InputEventCount.ToString(CultureInfo.InvariantCulture);
            headers["X-Hypera-Replay-Events"] = export.Header.EventCount.ToString(CultureInfo.InvariantCulture);
            headers["X-Hypera-Replay-Summary-B64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(export.Header.Summary ?? string.Empty));

            string safeFileName = $"{export.GameKey}_repro.hrep";
            return Results.File(export.HrepBytes, "application/octet-stream", safeFileName);
        }
        catch (UnauthorizedAccessException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { succeeded = false, failureKind = "Forbidden", errorMessage = "Cannot access another user's runtime session." }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ObjectDisposedException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { succeeded = false, failureKind = "SessionNotFound", errorMessage = "Runtime session was not found or has ended." }, statusCode: StatusCodes.Status404NotFound);
        }
    }

    private static async Task<IResult> HandleUploadAndStartReplayAsync(
        Guid sessionId,
        HttpContext httpContext,
        IRuntimeSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        IHttpMaxRequestBodySizeFeature? bodySizeFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
        {
            bodySizeFeature.MaxRequestBodySize = RuntimeSessionManager.MaxUploadedReplayBytes;
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            int read = await httpContext.Request.Body.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > RuntimeSessionManager.MaxUploadedReplayBytes)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Json(
                    new { succeeded = false, failureKind = "PayloadTooLarge", errorMessage = "Replay payload exceeds size limit." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            ms.Write(buffer, 0, read);
        }

        try
        {
            SessionReplayPlaybackResult result = await sessionManager.StartSessionReplayPlaybackAsync(
                sessionId,
                userId,
                ms.ToArray(),
                cancellationToken);
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!result.Succeeded)
            {
                return Results.Json(
                    new { succeeded = false, errorMessage = result.ErrorMessage },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Json(new
            {
                succeeded = true,
                totalInputCount = result.Status.TotalInputCount,
                eventCount = result.Status.EventCount,
                keyframeCount = result.Status.KeyframeCount,
            });
        }
        catch (UnauthorizedAccessException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { succeeded = false, failureKind = "Forbidden", errorMessage = "Cannot access another user's runtime session." }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ObjectDisposedException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { succeeded = false, failureKind = "SessionNotFound", errorMessage = "Runtime session was not found or has ended." }, statusCode: StatusCodes.Status404NotFound);
        }
    }
}
