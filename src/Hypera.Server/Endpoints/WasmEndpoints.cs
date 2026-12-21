using System.Globalization;
using System.Security.Claims;
using Hypera.Platform;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Server.Auth;
using Hypera.Server.Services;
using Hypera.VirtualFs;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Hypera.Server.Endpoints;

/// <summary>
/// Cloud WASM endpoints allowing browsers to stream server-hosted <c>.hep</c> packages over HTTP
/// <c>Range</c> (<c>206 Partial Content</c>), execute games client-side in <c>Hypera.Wasm</c> Web Workers,
/// and sync dirty <c>.sav</c>/<c>.txt</c> user saves back to the server without server VM CPU/RAM load.
/// </summary>
internal static class WasmEndpoints
{
    public static IEndpointRouteBuilder MapWasmEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/wasm/capabilities", HandleCapabilitiesAsync)
            .AllowAnonymous();

        endpoints.MapGet("/api/wasm/launch/{appId:guid}", HandleLaunchManifestAsync)
            .RequireAuthorization();

        endpoints.MapMethods("/api/wasm/packages/{submissionId:guid}", [HttpMethods.Get, HttpMethods.Head], HandleStreamPackageAsync)
            .RequireAuthorization();

        endpoints.MapGet("/api/wasm/saves/{appId:guid}", HandleListSavesAsync)
            .RequireAuthorization();

        endpoints.MapGet("/api/wasm/saves/{appId:guid}/file", HandleGetSaveFileAsync)
            .RequireAuthorization();

        endpoints.MapPut("/api/wasm/saves/{appId:guid}/file", HandlePutSaveFileAsync)
            .RequireAuthorization()
            .DisableAntiforgery();

        endpoints.MapDelete("/api/wasm/saves/{appId:guid}/file", HandleDeleteSaveFileAsync)
            .RequireAuthorization()
            .DisableAntiforgery();

        endpoints.MapGet("/play-wasm/{appId:guid}", HandleWasmPlayPageAsync)
            .RequireAuthorization();

        return endpoints;
    }

    private static async Task<IResult> HandleCapabilitiesAsync(
        ServerWasmHostOptions wasmOptions,
        IAuthService authService,
        CancellationToken cancellationToken)
    {
        PlatformSettings settings = await authService.GetSettingsAsync(cancellationToken);
        return Results.Ok(new
        {
            clientWasmAvailable = wasmOptions.IsAvailable,
            executionMode = wasmOptions.ExecutionMode.ToString(),
            runtimeBaseUrl = ServerWasmHostOptions.RuntimeRequestPath,
            maxSaveQuotaBytes = settings.MaxSaveQuotaBytesPerApp,
        });
    }

    private static async Task<IResult> HandleLaunchManifestAsync(
        Guid appId,
        HttpContext httpContext,
        IAppCatalogService catalogService,
        IVersionResolutionService versionResolution,
        IAuthService authService,
        PlatformHostOptions hostOptions,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        GameApp? app = await catalogService.GetAppDetailAsync(appId, userId, cancellationToken);
        if (app is null)
        {
            return Results.Json(new { errorMessage = "Application not found or inaccessible." }, statusCode: StatusCodes.Status404NotFound);
        }

        Guid? explicitVersionId = null;
        string? rawVersionId = httpContext.Request.Query["versionId"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawVersionId) && Guid.TryParse(rawVersionId, out Guid parsedVerId))
        {
            explicitVersionId = parsedVerId;
        }

        string? explicitLang = httpContext.Request.Query["lang"].FirstOrDefault()
            ?? httpContext.Request.Query["languageCode"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(explicitLang))
        {
            explicitLang = explicitLang.Trim();
        }

        ResolvedLaunchTarget? target = ResolveExplicitOrDefaultTarget(app, explicitVersionId, explicitLang);
        if (target is null && !explicitVersionId.HasValue && string.IsNullOrWhiteSpace(explicitLang))
        {
            target = await versionResolution.ResolveLaunchTargetAsync(appId, userId, cancellationToken);
        }

        if (target is null || string.IsNullOrWhiteSpace(target.HepStoragePath))
        {
            return Results.Json(new { errorMessage = "No published build is available for this application." }, statusCode: StatusCodes.Status404NotFound);
        }

        if (!TryResolveConfinedFilePath(hostOptions, target.HepStoragePath, out string physicalPath) ||
            !File.Exists(physicalPath))
        {
            return Results.Json(new { errorMessage = "Package file is missing on server storage." }, statusCode: StatusCodes.Status404NotFound);
        }

        long byteSize = new FileInfo(physicalPath).Length;
        string etag = BuildPackageETag(target.SubmissionId, byteSize);

        await versionResolution.RecordLaunchAsync(userId, appId, target.VersionId, target.LanguageCode, cancellationToken);
        PlatformSettings settings = await authService.GetSettingsAsync(cancellationToken);

        bool isAdmin = httpContext.User.IsInRole(UserRole.Admin.ToString());
        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            appId = app.Id,
            appTitle = app.Title,
            versionId = target.VersionId,
            versionLabel = target.VersionLabel,
            languageCode = target.LanguageCode,
            submissionId = target.SubmissionId,
            hepUrl = $"/api/wasm/packages/{target.SubmissionId:D}",
            hepByteSize = byteSize,
            etag,
            stepInstructionBudget = settings.MaxStepInstructionsPerTurn,
            maxUndoSteps = settings.MaxUndoSteps ?? hostOptions.MaxUndoSteps,
            autoRollbackOnError = settings.AutoRollbackOnError ?? hostOptions.AutoRollbackOnError,
            maxSaveQuotaBytes = settings.MaxSaveQuotaBytesPerApp,
            isAdmin,
        });
    }

    private static async Task<IResult> HandleStreamPackageAsync(
        Guid submissionId,
        HttpContext httpContext,
        IDbContextFactory<HyperaDbContext> dbFactory,
        PlatformHostOptions hostOptions,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        bool isAdmin = httpContext.User.IsInRole(UserRole.Admin.ToString());

        await using HyperaDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var info = await db.GameLanguageSubmissions
            .AsNoTracking()
            .Where(s => s.Id == submissionId)
            .Select(s => new
            {
                s.Id,
                s.Status,
                s.HepStoragePath,
                s.UploadedByUserId,
                AppIsPublic = s.Version != null && s.Version.App != null && s.Version.App.IsPublicPool,
                AppUnlisted = s.Version != null && s.Version.App != null && s.Version.App.IsUnlistedOrDeleted,
                AppCreatorId = s.Version != null && s.Version.App != null ? s.Version.App.CreatedByUserId : Guid.Empty,
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (info is null || string.IsNullOrWhiteSpace(info.HepStoragePath))
        {
            return Results.NotFound();
        }

        bool isPublishedPublic = info.Status == SubmissionStatus.Published && info.AppIsPublic && !info.AppUnlisted;
        bool isOwnerOrAdmin = isAdmin || info.UploadedByUserId == userId || info.AppCreatorId == userId;
        if (!isPublishedPublic && !isOwnerOrAdmin)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!TryResolveConfinedFilePath(hostOptions, info.HepStoragePath, out string physicalPath) ||
            !File.Exists(physicalPath))
        {
            return Results.NotFound();
        }

        var fileInfo = new FileInfo(physicalPath);
        string etagRaw = BuildPackageETag(submissionId, fileInfo.Length);
        var etag = new EntityTagHeaderValue(etagRaw);

        httpContext.Response.Headers.CacheControl = "private, max-age=3600";
        return Results.File(
            path: physicalPath,
            contentType: "application/octet-stream",
            lastModified: new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero),
            entityTag: etag,
            enableRangeProcessing: true);
    }

    private static async Task<IResult> HandleListSavesAsync(
        Guid appId,
        HttpContext httpContext,
        IAppCatalogService catalogService,
        IUserSaveService saveService,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        GameApp? app = await catalogService.GetAppDetailAsync(appId, userId, cancellationToken);
        if (app is null)
        {
            return Results.NotFound();
        }

        IReadOnlyList<UserSaveFileEntry> files = await saveService.ListSaveFilesAsync(userId, appId, cancellationToken);
        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(files.Select(static f => new
        {
            relativePath = f.RelativePath,
            byteSize = f.ByteSize,
            lastModifiedUtc = f.LastModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
        }));
    }

    private static async Task<IResult> HandleGetSaveFileAsync(
        Guid appId,
        HttpContext httpContext,
        IAppCatalogService catalogService,
        IUserSaveService saveService,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        string? relativePath = httpContext.Request.Query["path"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Results.BadRequest(new { errorMessage = "Missing 'path' query parameter." });
        }

        GameApp? app = await catalogService.GetAppDetailAsync(appId, userId, cancellationToken);
        if (app is null)
        {
            return Results.NotFound();
        }

        try
        {
            string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
            Stream stream = await saveService.OpenSaveFileStreamAsync(userId, appId, normalized, cancellationToken);
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.File(stream, contentType: "application/octet-stream");
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Results.BadRequest(new { errorMessage = ex.Message });
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> HandlePutSaveFileAsync(
        Guid appId,
        HttpContext httpContext,
        IAppCatalogService catalogService,
        IAuthService authService,
        IUserSaveService saveService,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        string? relativePath = httpContext.Request.Query["path"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Results.BadRequest(new { errorMessage = "Missing 'path' query parameter." });
        }

        GameApp? app = await catalogService.GetAppDetailAsync(appId, userId, cancellationToken);
        if (app is null)
        {
            return Results.NotFound();
        }

        PlatformSettings settings = await authService.GetSettingsAsync(cancellationToken);
        long maxBytes = Math.Max(1024 * 1024, settings.MaxSaveQuotaBytesPerApp);
        IHttpMaxRequestBodySizeFeature? bodyLimit = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
        {
            bodyLimit.MaxRequestBodySize = maxBytes;
        }

        string normalized;
        try
        {
            // Validate path strictly before reading request body
            normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Results.BadRequest(new { errorMessage = ex.Message });
        }

        try
        {
            UserSaveFileEntry saved = await saveService.ImportSaveFileAsync(
                userId,
                appId,
                normalized,
                httpContext.Request.Body,
                cancellationToken);
            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                relativePath = saved.RelativePath,
                byteSize = saved.ByteSize,
                lastModifiedUtc = saved.LastModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
            });
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.Json(new { errorMessage = "Save file exceeds allowed size." }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { errorMessage = ex.Message }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException)
        {
            return Results.BadRequest(new { errorMessage = ex.Message });
        }
    }

    private static async Task<IResult> HandleDeleteSaveFileAsync(
        Guid appId,
        HttpContext httpContext,
        IAppCatalogService catalogService,
        IUserSaveService saveService,
        CancellationToken cancellationToken)
    {
        if (!AuthClaimsFactory.TryGetUserId(httpContext.User, out Guid userId))
        {
            return Results.Unauthorized();
        }

        string? relativePath = httpContext.Request.Query["path"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Results.BadRequest(new { errorMessage = "Missing 'path' query parameter." });
        }

        GameApp? app = await catalogService.GetAppDetailAsync(appId, userId, cancellationToken);
        if (app is null)
        {
            return Results.NotFound();
        }

        try
        {
            string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
            await saveService.DeleteSaveFileAsync(userId, appId, normalized, cancellationToken);
            return Results.NoContent();
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Results.BadRequest(new { errorMessage = ex.Message });
        }
    }

    private static IResult HandleWasmPlayPageAsync(
        Guid appId,
        HttpContext httpContext,
        IWebHostEnvironment env,
        ServerWasmHostOptions wasmOptions)
    {
        if (!wasmOptions.IsAvailable)
        {
            string qs = httpContext.Request.QueryString.HasValue ? httpContext.Request.QueryString.Value! : string.Empty;
            return Results.Redirect($"/play/{appId:D}{qs}");
        }

        string htmlPath = Path.Combine(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"), "wasm-play.html");
        if (!File.Exists(htmlPath))
        {
            return Results.NotFound("Client WASM player shell (wwwroot/wasm-play.html) was not found.");
        }

        httpContext.Response.Headers.CacheControl = "no-cache";
        return Results.File(htmlPath, contentType: "text/html; charset=utf-8");
    }

    private static ResolvedLaunchTarget? ResolveExplicitOrDefaultTarget(
        GameApp app,
        Guid? explicitVersionId,
        string? explicitLang)
    {
        if (!explicitVersionId.HasValue && string.IsNullOrWhiteSpace(explicitLang))
        {
            return null;
        }

        IEnumerable<GameVersion> versions = app.Versions.OrderByDescending(static v => v.OrderIndex);
        if (explicitVersionId.HasValue)
        {
            versions = versions.Where(v => v.Id == explicitVersionId.Value);
        }

        foreach (GameVersion ver in versions)
        {
            IEnumerable<GameLanguageVariant> variants = ver.Variants;
            if (!string.IsNullOrWhiteSpace(explicitLang))
            {
                variants = variants.Where(v => string.Equals(v.LanguageCode, explicitLang, StringComparison.OrdinalIgnoreCase));
            }

            foreach (GameLanguageVariant variant in variants)
            {
                GameLanguageSubmission? active = variant.ActiveSubmission;
                if (active is { Status: SubmissionStatus.Published } && !string.IsNullOrWhiteSpace(active.HepStoragePath))
                {
                    return new ResolvedLaunchTarget(
                        AppId: app.Id,
                        VersionId: ver.Id,
                        VersionLabel: ver.VersionLabel,
                        VersionOrderIndex: ver.OrderIndex,
                        VariantId: variant.Id,
                        SubmissionId: active.Id,
                        LanguageCode: variant.LanguageCode,
                        IsAutoDefault: false,
                        HepStoragePath: active.HepStoragePath!);
                }
            }
        }

        return null;
    }

    private static string BuildPackageETag(Guid submissionId, long byteSize) =>
        $"\"hep-{submissionId:N}-{byteSize}\"";

    private static bool TryResolveConfinedFilePath(PlatformHostOptions hostOptions, string relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        string normalized = VfsPathNormalizer.Normalize(relativePath);
        if (normalized.Length == 0 || normalized.Split('/').Any(static s => s is "." or ".."))
        {
            return false;
        }

        string root = hostOptions.GetResolvedDataRoot();
        string candidate = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }
}
