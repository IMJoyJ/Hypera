using System.Buffers;
using System.Globalization;
using System.Text;
using Hypera.Persistence;
using Hypera.Platform.Services;
using Hypera.Server.Auth;
using Microsoft.AspNetCore.Http.Features;

namespace Hypera.Server.Endpoints;

internal static class SaveStateEndpoints
{
    public const long MaxSaveStatePayloadBytes = 64L * 1024L * 1024L;
    private const int MaxSummaryLength = 512;

    public static IEndpointRouteBuilder MapSaveStateEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/sessions/{sessionId:guid}/savestate", HandleExportSaveStateAsync)
            .RequireAuthorization();

        endpoints.MapPost("/api/sessions/{sessionId:guid}/savestate", HandleImportSaveStateAsync)
            .RequireAuthorization()
            .DisableAntiforgery();

        return endpoints;
    }

    private static async Task<IResult> HandleExportSaveStateAsync(
        Guid sessionId,
        HttpContext httpContext,
        IRuntimeSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        string? summary = httpContext.Request.Query["summary"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(summary))
        {
            summary = summary.Trim();
            if (summary.Length > MaxSummaryLength)
            {
                summary = summary[..MaxSummaryLength];
            }
        }
        else
        {
            summary = null;
        }

        try
        {
            RuntimeSaveStateExport export = await sessionManager.ExportSaveStateAsync(
                sessionId,
                userId,
                summary,
                cancellationToken);

            IHeaderDictionary headers = httpContext.Response.Headers;
            headers.CacheControl = "no-store";
            headers["X-Hypera-Game-Key"] = export.GameKey;
            headers["X-Hypera-Module-Fingerprint"] = export.Metadata.ModuleFingerprint;
            headers["X-Hypera-Saved-At-Utc"] = export.Metadata.SavedAtUtc.ToString("O", CultureInfo.InvariantCulture);
            headers["X-Hypera-Summary-B64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(export.Metadata.Summary ?? string.Empty));
            headers["X-Hypera-Game-Title-B64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(export.Metadata.GameTitle ?? string.Empty));
            headers["X-Hypera-Format-Version"] = export.Metadata.FormatVersion.ToString(CultureInfo.InvariantCulture);
            headers["X-Hypera-Day-Value"] = export.Metadata.DayValue.ToString(CultureInfo.InvariantCulture);
            headers["X-Hypera-Line-Number"] = export.Metadata.LineNumber.ToString(CultureInfo.InvariantCulture);
            headers["X-Hypera-Uncompressed-Bytes"] = export.Metadata.UncompressedPayloadBytes.ToString(CultureInfo.InvariantCulture);

            return Results.Bytes(export.HssBytes, contentType: "application/octet-stream");
        }
        catch (UnauthorizedAccessException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new
                {
                    succeeded = false,
                    failureKind = "Forbidden",
                    errorMessage = "Cannot access another user's runtime session.",
                },
                statusCode: StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ObjectDisposedException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new
                {
                    succeeded = false,
                    failureKind = "SessionNotFound",
                    errorMessage = "Runtime session was not found or has ended.",
                },
                statusCode: StatusCodes.Status404NotFound);
        }
    }

    private static async Task<IResult> HandleImportSaveStateAsync(
        Guid sessionId,
        HttpContext httpContext,
        IRuntimeSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        if (!TryParsePushUndoQuery(httpContext.Request.Query["pushUndo"].FirstOrDefault(), out bool pushUndo))
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new
                {
                    succeeded = false,
                    failureKind = "InvalidRequest",
                    errorMessage = "Invalid 'pushUndo' query parameter.",
                },
                statusCode: StatusCodes.Status400BadRequest);
        }

        IHttpMaxRequestBodySizeFeature? bodySizeFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
        {
            bodySizeFeature.MaxRequestBodySize = MaxSaveStatePayloadBytes;
        }

        byte[]? hssBytes;
        bool tooLarge;
        try
        {
            (hssBytes, tooLarge) = await ReadBoundedBodyAsync(
                httpContext.Request,
                MaxSaveStatePayloadBytes,
                cancellationToken);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            tooLarge = true;
            hssBytes = null;
        }

        if (tooLarge || hssBytes is null)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new
                {
                    succeeded = false,
                    failureKind = "PayloadTooLarge",
                    errorMessage = $"Save state payload exceeds maximum allowed size ({MaxSaveStatePayloadBytes} bytes).",
                },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        try
        {
            RuntimeSaveStateImportResult result = await sessionManager.ImportSaveStateAsync(
                sessionId,
                userId,
                hssBytes,
                pushUndo,
                cancellationToken);

            httpContext.Response.Headers.CacheControl = "no-store";

            if (!result.Succeeded || result.Snapshot is null)
            {
                int statusCode = result.FailureReason == SaveStateRestoreFailureReason.ModuleFingerprintMismatch
                    ? StatusCodes.Status409Conflict
                    : StatusCodes.Status400BadRequest;

                return Results.Json(
                    new
                    {
                        succeeded = false,
                        failureKind = result.FailureReason.ToString(),
                        errorMessage = result.ErrorMessage ?? "Failed to restore save state.",
                    },
                    statusCode: statusCode);
            }

            RuntimeSessionSnapshot snap = result.Snapshot;
            return Results.Ok(new
            {
                succeeded = true,
                frameSequence = snap.Display.FrameSequence,
                canUndo = snap.Summary.CanUndo,
                undoCount = snap.Summary.UndoCount,
                maxUndoSteps = snap.Summary.MaxUndoSteps,
                engineStatus = snap.Summary.EngineStatus.ToString(),
                gameKey = result.Metadata?.GameKey,
                moduleFingerprint = result.Metadata?.ModuleFingerprint,
                savedAtUtc = result.Metadata?.SavedAtUtc,
                summary = result.Metadata?.Summary,
            });
        }
        catch (UnauthorizedAccessException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new
                {
                    succeeded = false,
                    failureKind = "Forbidden",
                    errorMessage = "Cannot access another user's runtime session.",
                },
                statusCode: StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ObjectDisposedException)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new
                {
                    succeeded = false,
                    failureKind = "SessionNotFound",
                    errorMessage = "Runtime session was not found or has ended.",
                },
                statusCode: StatusCodes.Status404NotFound);
        }
    }

    private static bool TryParsePushUndoQuery(string? rawValue, out bool pushUndo)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            pushUndo = true;
            return true;
        }

        string trimmed = rawValue.Trim();
        if (bool.TryParse(trimmed, out pushUndo))
        {
            return true;
        }

        if (trimmed == "1")
        {
            pushUndo = true;
            return true;
        }

        if (trimmed == "0")
        {
            pushUndo = false;
            return true;
        }

        pushUndo = true;
        return false;
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadBoundedBodyAsync(
        HttpRequest request,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength.HasValue && request.ContentLength.Value > maxBytes)
        {
            return (null, true);
        }

        int initialCapacity = request.ContentLength is > 0 and <= 4 * 1024 * 1024
            ? (int)request.ContentLength.Value
            : 64 * 1024;

        using var ms = new MemoryStream(initialCapacity);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long totalRead = 0;
            while (true)
            {
                int read = await request.Body.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    return (null, true);
                }

                ms.Write(buffer, 0, read);
            }

            return (ms.ToArray(), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
