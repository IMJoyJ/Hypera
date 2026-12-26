using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class AuthAndCatalogServiceTests
{
    [Fact]
    public async Task FirstUserAutoAdmin_PromotesEvenWhenRegistrationClosed_AndEnforcesRegistrationToggleAndLastAdminGuard()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        // Force AllowOpenRegistration = false in DB BEFORE any user exists: first user MUST still become Admin!
        await using (AsyncServiceScope scope = ws.Services.CreateAsyncScope())
        {
            HyperaDbContext db = scope.ServiceProvider.GetRequiredService<HyperaDbContext>();
            PlatformSettings seeded = await db.PlatformSettings.SingleAsync();
            seeded.AllowOpenRegistration = false;
            await db.SaveChangesAsync();
        }

        Assert.False(await ws.Auth.HasAnyUsersAsync());

        AuthResult first = await ws.Auth.RegisterAsync("founder", "CorrectHorse1!", "zh-CN");
        Assert.True(first.Succeeded);
        Assert.NotNull(first.User);
        Assert.Equal(UserRole.Admin, first.User!.Role);
        Assert.Equal("zh-CN", first.User.UiLanguage);
        Assert.True(await ws.Auth.HasAnyUsersAsync());

        // Second user is blocked because AllowOpenRegistration is currently false
        AuthResult blockedSecond = await ws.Auth.RegisterAsync("alice", "Password123!");
        Assert.False(blockedSecond.Succeeded);
        Assert.Equal("registration_closed", blockedSecond.ErrorCode);

        // Re-enable open registration via Admin
        PlatformSettings current = await ws.Auth.GetSettingsAsync();
        current.AllowOpenRegistration = true;
        await ws.Auth.UpdateSettingsAsync(first.User.Id, current);

        AuthResult second = await ws.Auth.RegisterAsync("alice", "Password123!");
        Assert.True(second.Succeeded);
        Assert.Equal(UserRole.User, second.User!.Role);

        // Case-insensitive duplicate username rejected
        AuthResult dup = await ws.Auth.RegisterAsync("ALICE", "Password123!");
        Assert.False(dup.Succeeded);
        Assert.Equal("username_taken", dup.ErrorCode);

        // PBKDF2 authentication & disabled user rejection
        Assert.True((await ws.Auth.AuthenticateAsync("alice", "Password123!")).Succeeded);
        Assert.False((await ws.Auth.AuthenticateAsync("alice", "WrongPass!")).Succeeded);

        await ws.Auth.SetUserDisabledAsync(first.User.Id, second.User.Id, isDisabled: true);
        AuthResult disabledLogin = await ws.Auth.AuthenticateAsync("alice", "Password123!");
        Assert.False(disabledLogin.Succeeded);
        Assert.Equal("user_disabled", disabledLogin.ErrorCode);

        // Non-admin cannot manage settings or roles
        await ws.Auth.SetUserDisabledAsync(first.User.Id, second.User.Id, isDisabled: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => ws.Auth.SetUserRoleAsync(second.User.Id, second.User.Id, UserRole.Admin));

        // Sole active Admin cannot demote or disable themselves!
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ws.Auth.SetUserRoleAsync(first.User.Id, first.User.Id, UserRole.User));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ws.Auth.SetUserDisabledAsync(first.User.Id, first.User.Id, isDisabled: true));

        // Once a second active Admin exists, the first Admin can be demoted cleanly
        await ws.Auth.SetUserRoleAsync(first.User.Id, second.User.Id, UserRole.Admin);
        await ws.Auth.SetUserRoleAsync(second.User.Id, first.User.Id, UserRole.User);
        AppUser? updatedFirst = await ws.Auth.GetUserByIdAsync(first.User.Id);
        Assert.Equal(UserRole.User, updatedFirst!.Role);
    }

    [Fact]
    public async Task ConcurrentRegistrationBurst_AssignsExactlyOneAutoAdmin()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        Task<AuthResult>[] tasks = Enumerable.Range(1, 8)
            .Select(i => ws.Auth.RegisterAsync($"racer_{i}", "SecretPass99!"))
            .ToArray();

        AuthResult[] results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.Succeeded));
        Assert.Single(results, r => r.User!.Role == UserRole.Admin);
        Assert.Equal(7, results.Count(r => r.User!.Role == UserRole.User));
    }

    [Fact]
    public async Task LocalSingleUserMode_GetOrEnsureLocalAdmin_IsIdempotentAdmin()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin);

        AppUser local1 = await ws.Auth.GetOrEnsureLocalAdminAsync();
        AppUser local2 = await ws.Auth.GetOrEnsureLocalAdminAsync();

        Assert.Equal(local1.Id, local2.Id);
        Assert.Equal(UserRole.Admin, local1.Role);
        Assert.Equal(PlatformHostOptions.LocalAdminDefaultUsername, local1.Username);
    }

    [Fact]
    public async Task CatalogVisibility_HistoricalVersionInsertion_Reordering_AndForkWithZip_WorkEndToEnd()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        AppUser admin = (await ws.Auth.RegisterAsync("admin", "AdminPass1!")).User!;
        AppUser author = (await ws.Auth.RegisterAsync("author", "AuthorPass1!")).User!;
        AppUser bystander = (await ws.Auth.RegisterAsync("bystander", "Bystander1!")).User!;

        // 1. Unapproved app is visible ONLY to creator and Admin
        GameApp app = await ws.Catalog.CreateAppAsync(author.Id, "ChronicleEra", "Original game");
        Assert.False(app.IsPublicPool);

        Assert.Contains(await ws.Catalog.ListVisibleAppsAsync(author.Id), a => a.Id == app.Id);
        Assert.Contains(await ws.Catalog.ListVisibleAppsAsync(admin.Id), a => a.Id == app.Id);
        Assert.DoesNotContain(await ws.Catalog.ListVisibleAppsAsync(bystander.Id), a => a.Id == app.Id);
        Assert.DoesNotContain(await ws.Catalog.ListVisibleAppsAsync(null), a => a.Id == app.Id);
        Assert.Null(await ws.Catalog.GetAppDetailAsync(app.Id, bystander.Id));

        // 2. Historical insertion (NewestHead, BeforeTarget, AfterTarget) maintains dense 0..N-1 OrderIndex
        GameVersion v10 = await ws.Catalog.InsertVersionAsync(author.Id, app.Id, "v1.0", position: VersionInsertPosition.NewestHead);
        GameVersion v20 = await ws.Catalog.InsertVersionAsync(author.Id, app.Id, "v2.0", position: VersionInsertPosition.NewestHead);
        GameVersion v05 = await ws.Catalog.InsertVersionAsync(author.Id, app.Id, "v0.5", position: VersionInsertPosition.BeforeTarget, targetVersionId: v10.Id);
        GameVersion v15 = await ws.Catalog.InsertVersionAsync(author.Id, app.Id, "v1.5", position: VersionInsertPosition.AfterTarget, targetVersionId: v10.Id);

        GameApp detail = (await ws.Catalog.GetAppDetailAsync(app.Id, author.Id))!;
        string[] orderedLabels = detail.Versions.OrderBy(v => v.OrderIndex).Select(v => $"{v.OrderIndex}:{v.VersionLabel}").ToArray();
        Assert.Equal(["0:v0.5", "1:v1.0", "2:v1.5", "3:v2.0"], orderedLabels);

        // 3. ReorderVersionsAsync reassigns dense 0..N-1 cleanly
        await ws.Catalog.ReorderVersionsAsync(admin.Id, app.Id, [v10.Id, v05.Id, v20.Id, v15.Id]);
        GameApp reordered = (await ws.Catalog.GetAppDetailAsync(app.Id, admin.Id))!;
        Assert.Equal(
            ["0:v1.0", "1:v0.5", "2:v2.0", "3:v1.5"],
            reordered.Versions.OrderBy(v => v.OrderIndex).Select(v => $"{v.OrderIndex}:{v.VersionLabel}").ToArray());

        // Restore chronological order
        await ws.Catalog.ReorderVersionsAsync(admin.Id, app.Id, [v05.Id, v10.Id, v15.Id, v20.Id]);

        // 4. Publish v1.0 [ja] so app enters public pool
        using MemoryStream baseZip = PlatformTestWorkspace.CreateMinimalPlayableGameZip("ORIGINAL V1");
        GameLanguageSubmission pubSub = await ws.Pipeline.SubmitZipPackageAsync(
            new PackageUploadRequest(v10.Id, "ja", author.Id, AllowSourceDownload: true, baseZip));
        pubSub = await ws.Pipeline.WaitForCompilationAsync(pubSub.Id);
        Assert.Equal(SubmissionStatus.PendingReview, pubSub.Status);
        await ws.Pipeline.ApproveSubmissionAsync(admin.Id, pubSub.Id);

        // Now visible to everyone, and creator CANNOT unlist/delete once IsPublicPool == true!
        Assert.Contains(await ws.Catalog.ListVisibleAppsAsync(bystander.Id), a => a.Id == app.Id);
        Assert.Contains(await ws.Catalog.ListVisibleAppsAsync(null), a => a.Id == app.Id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => ws.Catalog.UpdateAppMetadataAsync(author.Id, app.Id, "ChronicleEra", "Updated", isUnlistedOrDeleted: true));

        // Admin CAN unlist and re-list
        await ws.Catalog.UpdateAppMetadataAsync(admin.Id, app.Id, "ChronicleEra", "Updated", isUnlistedOrDeleted: true);
        Assert.DoesNotContain(await ws.Catalog.ListVisibleAppsAsync(bystander.Id), a => a.Id == app.Id);
        Assert.Contains(await ws.Catalog.ListVisibleAppsAsync(admin.Id, includeUnlisted: true), a => a.Id == app.Id);
        await ws.Catalog.UpdateAppMetadataAsync(admin.Id, app.Id, "ChronicleEra", "Restored", isUnlistedOrDeleted: false);

        // 5. Fork-with-zip: synchronous invalid/empty zip rolls back orphan GameApp; valid zip creates pending fork!
        using var emptyZip = new MemoryStream([]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ws.Catalog.ForkAppWithPackageAsync(
            bystander.Id,
            app.Id,
            v10.Id,
            "BrokenFork",
            "Should rollback",
            "v1.0-fork",
            "zh-CN",
            allowSourceDownload: true,
            zipArchiveStream: emptyZip));
        Assert.DoesNotContain(await ws.Catalog.ListVisibleAppsAsync(admin.Id, includeUnlisted: true), a => a.Title == "BrokenFork");

        using MemoryStream forkZip = PlatformTestWorkspace.CreateMinimalPlayableGameZip("FORKED EDITION");
        ForkAppResult forkResult = await ws.Catalog.ForkAppWithPackageAsync(
            bystander.Id,
            app.Id,
            v10.Id,
            "ChronicleEra Plus",
            "Expanded fork",
            "v1.0-plus",
            "zh-CN",
            allowSourceDownload: false,
            zipArchiveStream: forkZip);

        Assert.Equal(app.Id, forkResult.App.ForkedFromAppId);
        Assert.Equal(v10.Id, forkResult.App.ForkedFromVersionId);
        Assert.False(forkResult.App.IsPublicPool);

        GameLanguageSubmission forkCompiled = await ws.Pipeline.WaitForCompilationAsync(forkResult.InitialSubmission.Id);
        Assert.Equal(SubmissionStatus.PendingReview, forkCompiled.Status);
        Assert.DoesNotContain(await ws.Catalog.ListVisibleAppsAsync(author.Id), a => a.Id == forkResult.App.Id);

        await ws.Pipeline.ApproveSubmissionAsync(admin.Id, forkCompiled.Id);
        Assert.Contains(await ws.Catalog.ListVisibleAppsAsync(null), a => a.Id == forkResult.App.Id);
    }

    [Fact]
    public async Task RegisterAsync_RejectsPasswordsShorterThanEightChars_WhileLegacyShortPasswordCanStillAuthenticate()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        AuthResult fourChar = await ws.Auth.RegisterAsync("short4", "abcd");
        Assert.False(fourChar.Succeeded);
        Assert.Equal("invalid_password", fourChar.ErrorCode);

        AuthResult sevenChar = await ws.Auth.RegisterAsync("short7", "1234567");
        Assert.False(sevenChar.Succeeded);
        Assert.Equal("invalid_password", sevenChar.ErrorCode);

        AuthResult eightChar = await ws.Auth.RegisterAsync("valid8", "12345678");
        Assert.True(eightChar.Succeeded);
        Assert.NotNull(eightChar.User);

        // Existing legacy user with a 4-character password hash must still be able to authenticate.
        await using (AsyncServiceScope scope = ws.Services.CreateAsyncScope())
        {
            HyperaDbContext db = scope.ServiceProvider.GetRequiredService<HyperaDbContext>();
            var legacyUser = new AppUser
            {
                Id = Guid.NewGuid(),
                Username = "legacy_user",
                PasswordHash = AuthService.HashPassword("abcd"),
                Role = UserRole.User,
                IsDisabled = false,
                UiLanguage = AppUser.DefaultLanguageCode,
                VersionStrategy = VersionResolutionStrategy.KnownLanguagePriority,
                CreatedAtUtc = DateTime.UtcNow,
            };
            legacyUser.SetKnownLanguages([AppUser.DefaultLanguageCode]);
            db.Users.Add(legacyUser);
            await db.SaveChangesAsync();
        }

        AuthResult legacyLogin = await ws.Auth.AuthenticateAsync("legacy_user", "abcd");
        Assert.True(legacyLogin.Succeeded);
        Assert.Equal("legacy_user", legacyLogin.User?.Username);
    }

    [Fact]
    public async Task AuthenticateAsync_TracksFailedAttemptsPerUsername_LocksOutTemporarily_AndResetsAfterExpiryOrSuccess()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        IDbContextFactory<HyperaDbContext> dbFactory = ws.Services.GetRequiredService<IDbContextFactory<HyperaDbContext>>();
        var auth = new AuthService(dbFactory, clock);

        Assert.True((await auth.RegisterAsync("target_user", "StrongPass1!")).Succeeded);
        Assert.True((await auth.RegisterAsync("other_user", "StrongPass2!")).Succeeded);

        for (int i = 0; i < AuthService.MaxFailedLoginAttempts; i++)
        {
            AuthResult failed = await auth.AuthenticateAsync("target_user", "WrongPass!");
            Assert.False(failed.Succeeded);
            Assert.Equal("invalid_credentials", failed.ErrorCode);
        }

        // Subsequent attempt is locked out even with the correct password and different username casing.
        AuthResult locked = await auth.AuthenticateAsync("TARGET_USER", "StrongPass1!");
        Assert.False(locked.Succeeded);
        Assert.Equal("account_locked", locked.ErrorCode);

        // Other usernames remain unaffected by per-username lockout.
        AuthResult otherLogin = await auth.AuthenticateAsync("other_user", "StrongPass2!");
        Assert.True(otherLogin.Succeeded);

        // After the temporary lockout window elapses, valid login succeeds and resets the failure counter.
        clock.Advance(TimeSpan.FromSeconds(65));
        AuthResult recovered = await auth.AuthenticateAsync("target_user", "StrongPass1!");
        Assert.True(recovered.Succeeded);

        // A single failed attempt after recovery does not immediately re-lock.
        AuthResult oneFailure = await auth.AuthenticateAsync("target_user", "WrongPass!");
        Assert.False(oneFailure.Succeeded);
        Assert.Equal("invalid_credentials", oneFailure.ErrorCode);
    }

    [Fact]
    public async Task AuthHttpEndpoints_EnforceLogoutMethodAndCsrf_PasswordMinimum_AndLoginThrottling()
    {
        await using var factory = new IsolatedAuthServerFactory();
        using HttpClient client = factory.CreateCookieClient();

        // 1. 4-character password registration must fail with HTTP 400
        HttpResponseMessage weakRegResp = await client.PostAsJsonAsync(
            "/api/auth/register",
            new { username = "qauser", password = "abcd" });
        Assert.Equal(HttpStatusCode.BadRequest, weakRegResp.StatusCode);
        using (JsonDocument weakDoc = JsonDocument.Parse(await weakRegResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invalid_password", weakDoc.RootElement.GetProperty("errorCode").GetString());
        }

        // Register a valid user so the client holds an authenticated Hypera.Auth session cookie
        HttpResponseMessage validRegResp = await client.PostAsJsonAsync(
            "/api/auth/register",
            new { username = "validuser", password = "ValidPass123!" });
        Assert.Equal(HttpStatusCode.OK, validRegResp.StatusCode);

        // 2. GET /api/auth/logout must return HTTP 405 and must NOT clear Hypera.Auth
        HttpResponseMessage getLogoutResp = await client.GetAsync("/api/auth/logout");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, getLogoutResp.StatusCode);
        AssertDoesNotClearAuthCookie(getLogoutResp);

        // 3. POST /api/auth/logout without a valid antiforgery token must be rejected (HTTP 400) and must NOT clear Hypera.Auth
        using var emptyForm = new FormUrlEncodedContent([]);
        HttpResponseMessage postLogoutNoToken = await client.PostAsync("/api/auth/logout", emptyForm);
        Assert.Equal(HttpStatusCode.BadRequest, postLogoutNoToken.StatusCode);
        AssertDoesNotClearAuthCookie(postLogoutNoToken);

        HttpResponseMessage postLogoutJsonNoToken = await client.PostAsJsonAsync("/api/auth/logout", new { });
        Assert.Equal(HttpStatusCode.BadRequest, postLogoutJsonNoToken.StatusCode);
        AssertDoesNotClearAuthCookie(postLogoutJsonNoToken);

        // 4. POST /api/auth/logout WITH a valid antiforgery token from MainLayout's <AntiforgeryToken /> must succeed
        HttpResponseMessage homeResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);
        string homeHtml = await homeResp.Content.ReadAsStringAsync();
        Match tokenMatch = Regex.Match(
            homeHtml,
            """name="__RequestVerificationToken"[^>]*value="([^"]+)""",
            RegexOptions.IgnoreCase);
        Assert.True(tokenMatch.Success, "Expected MainLayout to render a hidden __RequestVerificationToken input.");
        string antiforgeryToken = WebUtility.HtmlDecode(tokenMatch.Groups[1].Value);

        using var validLogoutForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = antiforgeryToken,
        });
        HttpResponseMessage validLogoutResp = await client.PostAsync("/api/auth/logout", validLogoutForm);
        Assert.Equal(HttpStatusCode.Redirect, validLogoutResp.StatusCode);
        Assert.Equal("/login", validLogoutResp.Headers.Location?.OriginalString);
        Assert.True(
            validLogoutResp.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? logoutCookies) &&
            logoutCookies.Any(c => c.StartsWith("Hypera.Auth=;", StringComparison.Ordinal)),
            "Expected valid POST /api/auth/logout to clear the Hypera.Auth cookie.");

        // 5. 15 consecutive invalid logins must trigger HTTP 429 (via lockout and/or IP rate limiting)
        int tooManyRequestsCount = 0;
        for (int i = 0; i < 15; i++)
        {
            HttpResponseMessage loginResp = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { username = "qauser", password = "wrong" });
            if (loginResp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                tooManyRequestsCount++;
            }
        }

        Assert.True(tooManyRequestsCount > 0, "Expected repeated invalid login attempts to trigger HTTP 429.");
    }

    [Fact]
    public async Task AuthHttpEndpoints_PerIpRateLimiter_Returns429OnRegisterBurst()
    {
        await using var factory = new IsolatedAuthServerFactory(new Dictionary<string, string?>
        {
            ["Hypera:AuthRateLimitPermitLimit"] = "3",
            ["Hypera:AuthRateLimitWindowSeconds"] = "60",
        });
        using HttpClient client = factory.CreateCookieClient();

        HttpStatusCode[] statuses = new HttpStatusCode[4];
        for (int i = 0; i < statuses.Length; i++)
        {
            HttpResponseMessage resp = await client.PostAsJsonAsync(
                "/api/auth/register",
                new { username = $"burst_user_{i}", password = "abcd" });
            statuses[i] = resp.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, statuses[0]);
        Assert.Equal(HttpStatusCode.BadRequest, statuses[1]);
        Assert.Equal(HttpStatusCode.BadRequest, statuses[2]);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[3]);
    }

    [Fact]
    public async Task AuthenticateAsync_FailedLoginTracker_StaysBoundedUnderRandomUsernameSpray()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        IDbContextFactory<HyperaDbContext> dbFactory = ws.Services.GetRequiredService<IDbContextFactory<HyperaDbContext>>();
        var auth = new AuthService(dbFactory, clock);

        Assert.True((await auth.RegisterAsync("locked_victim", "StrongPass1!")).Succeeded);
        for (int i = 0; i < AuthService.MaxFailedLoginAttempts; i++)
        {
            AuthResult fail = await auth.AuthenticateAsync("locked_victim", "WrongPass!");
            Assert.False(fail.Succeeded);
        }

        // Flood with > MaxTrackedFailedUsernames distinct usernames all within the 15-minute window
        int totalSprayCount = AuthService.MaxTrackedFailedUsernames + 2_500;
        for (int i = 0; i < totalSprayCount; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            auth.RecordFailedLoginAttempt($"spray_user_{i}", clock.GetUtcNow());
            Assert.True(
                auth.TrackedFailedLoginCount <= AuthService.MaxTrackedFailedUsernames,
                $"Expected tracked failed usernames ({auth.TrackedFailedLoginCount}) to remain <= {AuthService.MaxTrackedFailedUsernames} at iteration {i}.");
        }

        Assert.True(auth.TrackedFailedLoginCount <= AuthService.MaxTrackedFailedUsernames);

        // Actively locked-out account must still be locked and not evicted by single-attempt spray entries
        AuthResult victimStillLocked = await auth.AuthenticateAsync("locked_victim", "StrongPass1!");
        Assert.False(victimStillLocked.Succeeded);
        Assert.Equal("account_locked", victimStillLocked.ErrorCode);
    }

    [Fact]
    public async Task AuthHttpEndpoints_PerIpRateLimiter_RedirectsBrowserFormsAndReturnsJson429ForApi()
    {
        await using var factory = new IsolatedAuthServerFactory(new Dictionary<string, string?>
        {
            ["Hypera:AuthRateLimitPermitLimit"] = "2",
            ["Hypera:AuthRateLimitWindowSeconds"] = "60",
        });
        using HttpClient client = factory.CreateCookieClient();

        // Exhaust the 2 permits
        for (int i = 0; i < 2; i++)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "nouser",
                ["password"] = "wrongpass",
            });
            HttpResponseMessage resp = await client.PostAsync("/api/auth/login", form);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
            Assert.Equal("/login?error=invalid_credentials", resp.Headers.Location?.OriginalString);
        }

        // Browser HTML form POST to /api/auth/login redirects to /login?error=rate_limited preserving sanitized returnUrl
        using (var loginForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "nouser",
            ["password"] = "wrongpass",
            ["returnUrl"] = "/apps/demo",
        }))
        {
            HttpResponseMessage loginRedirect = await client.PostAsync("/api/auth/login", loginForm);
            Assert.Equal(HttpStatusCode.Redirect, loginRedirect.StatusCode);
            Assert.Equal("/login?error=rate_limited&returnUrl=%2Fapps%2Fdemo", loginRedirect.Headers.Location?.OriginalString);
        }

        // Browser HTML form POST to /api/auth/register redirects to /register?error=rate_limited and strips external returnUrl
        using (var regForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "newuser",
            ["password"] = "ValidPass123!",
            ["returnUrl"] = "https://evil.example/phish",
        }))
        {
            HttpResponseMessage regRedirect = await client.PostAsync("/api/auth/register", regForm);
            Assert.Equal(HttpStatusCode.Redirect, regRedirect.StatusCode);
            Assert.Equal("/register?error=rate_limited", regRedirect.Headers.Location?.OriginalString);
        }

        // JSON API caller receives HTTP 429 JSON + Retry-After
        HttpResponseMessage jsonResp = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "nouser", password = "wrongpass" });
        Assert.Equal(HttpStatusCode.TooManyRequests, jsonResp.StatusCode);
        Assert.True(jsonResp.Headers.Contains("Retry-After"));
        using (JsonDocument doc = JsonDocument.Parse(await jsonResp.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal("rate_limited", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Form caller explicitly requesting Accept: application/json also receives HTTP 429 JSON
        using var acceptJsonReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "nouser",
                ["password"] = "wrongpass",
            }),
        };
        acceptJsonReq.Headers.Accept.ParseAdd("application/json");
        HttpResponseMessage acceptJsonResp = await client.SendAsync(acceptJsonReq);
        Assert.Equal(HttpStatusCode.TooManyRequests, acceptJsonResp.StatusCode);
        using (JsonDocument doc = JsonDocument.Parse(await acceptJsonResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("rate_limited", doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task AuthHttpEndpoints_ForwardedHeaders_RespectsKnownProxiesAndNormalizesIpv4MappedIpv6()
    {
        // 1. By default (opt-in disabled), spoofed X-Forwarded-For headers must be ignored
        await using (var defaultFactory = new IsolatedAuthServerFactory(
            new Dictionary<string, string?>
            {
                ["Hypera:AuthRateLimitPermitLimit"] = "2",
                ["Hypera:AuthRateLimitWindowSeconds"] = "60",
            },
            enableTestPeerIpHeader: true))
        {
            using HttpClient client = defaultFactory.CreateCookieClient();
            for (int i = 0; i < 2; i++)
            {
                using HttpResponseMessage resp = await PostJsonWithProxyHeadersAsync(
                    client,
                    "/api/auth/register",
                    peerIp: "10.0.0.5",
                    forwardedFor: $"198.51.100.{i + 1}");
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            // 3rd request from same peer with a different spoofed X-Forwarded-For is still rate-limited
            using HttpResponseMessage spoofedResp = await PostJsonWithProxyHeadersAsync(
                client,
                "/api/auth/register",
                peerIp: "10.0.0.5",
                forwardedFor: "198.51.100.99");
            Assert.Equal(HttpStatusCode.TooManyRequests, spoofedResp.StatusCode);
        }

        // 2. With KnownProxies configured, distinct client IPs get separate buckets and IPv4-mapped IPv6 shares the IPv4 bucket
        await using (var proxyFactory = new IsolatedAuthServerFactory(
            new Dictionary<string, string?>
            {
                ["Hypera:AuthRateLimitPermitLimit"] = "2",
                ["Hypera:AuthRateLimitWindowSeconds"] = "60",
                ["Hypera:ForwardedHeaders:KnownProxies:0"] = "10.0.0.5",
            },
            enableTestPeerIpHeader: true))
        {
            using HttpClient client = proxyFactory.CreateCookieClient();

            // Two requests from client 203.0.113.10 behind trusted proxy 10.0.0.5 consume its 2 permits
            for (int i = 0; i < 2; i++)
            {
                using HttpResponseMessage resp = await PostJsonWithProxyHeadersAsync(
                    client,
                    "/api/auth/register",
                    peerIp: "10.0.0.5",
                    forwardedFor: "203.0.113.10");
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            // Same client represented as IPv4-mapped IPv6 (::ffff:203.0.113.10) must hit the same rate-limit bucket
            using HttpResponseMessage mappedResp = await PostJsonWithProxyHeadersAsync(
                client,
                "/api/auth/register",
                peerIp: "10.0.0.5",
                forwardedFor: "::ffff:203.0.113.10");
            Assert.Equal(HttpStatusCode.TooManyRequests, mappedResp.StatusCode);

            // A different client behind the same trusted proxy has its own bucket and is NOT rate-limited
            using HttpResponseMessage otherClientResp = await PostJsonWithProxyHeadersAsync(
                client,
                "/api/auth/register",
                peerIp: "10.0.0.5",
                forwardedFor: "203.0.113.11");
            Assert.Equal(HttpStatusCode.BadRequest, otherClientResp.StatusCode);
        }
    }

    [Fact]
    public async Task AuthHttpEndpoints_ForwardedHeaders_FailsClosedOnInvalidProxiesOrExplicitDisable()
    {
        // 1. Unparseable/typo KnownProxies and KnownNetworks must fail closed (ignore X-Forwarded-For even when Enabled=true)
        await using (var invalidProxyFactory = new IsolatedAuthServerFactory(
            new Dictionary<string, string?>
            {
                ["Hypera:AuthRateLimitPermitLimit"] = "2",
                ["Hypera:AuthRateLimitWindowSeconds"] = "60",
                ["Hypera:ForwardedHeaders:Enabled"] = "true",
                ["Hypera:ForwardedHeaders:KnownProxies:0"] = "not-an-ip",
                ["Hypera:ForwardedHeaders:KnownNetworks:0"] = "bad-cidr",
            },
            enableTestPeerIpHeader: true))
        {
            using HttpClient client = invalidProxyFactory.CreateCookieClient();
            for (int i = 0; i < 2; i++)
            {
                using HttpResponseMessage resp = await PostJsonWithProxyHeadersAsync(
                    client,
                    "/api/auth/register",
                    peerIp: "10.0.0.9",
                    forwardedFor: $"198.51.100.{i + 10}");
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            using HttpResponseMessage spoofedResp = await PostJsonWithProxyHeadersAsync(
                client,
                "/api/auth/register",
                peerIp: "10.0.0.9",
                forwardedFor: "198.51.100.99");
            Assert.Equal(HttpStatusCode.TooManyRequests, spoofedResp.StatusCode);
        }

        // 2. Explicit Enabled=false must override configured KnownProxies
        await using (var disabledFactory = new IsolatedAuthServerFactory(
            new Dictionary<string, string?>
            {
                ["Hypera:AuthRateLimitPermitLimit"] = "2",
                ["Hypera:AuthRateLimitWindowSeconds"] = "60",
                ["Hypera:ForwardedHeaders:Enabled"] = "false",
                ["Hypera:ForwardedHeaders:KnownProxies:0"] = "10.0.0.5",
            },
            enableTestPeerIpHeader: true))
        {
            using HttpClient client = disabledFactory.CreateCookieClient();
            for (int i = 0; i < 2; i++)
            {
                using HttpResponseMessage resp = await PostJsonWithProxyHeadersAsync(
                    client,
                    "/api/auth/register",
                    peerIp: "10.0.0.5",
                    forwardedFor: $"198.51.100.{i + 20}");
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            using HttpResponseMessage ignoredResp = await PostJsonWithProxyHeadersAsync(
                client,
                "/api/auth/register",
                peerIp: "10.0.0.5",
                forwardedFor: "198.51.100.88");
            Assert.Equal(HttpStatusCode.TooManyRequests, ignoredResp.StatusCode);
        }

        // 3. Enabled=true with no overrides trusts only loopback (127.0.0.1), not arbitrary peers
        await using (var loopbackOnlyFactory = new IsolatedAuthServerFactory(
            new Dictionary<string, string?>
            {
                ["Hypera:AuthRateLimitPermitLimit"] = "2",
                ["Hypera:AuthRateLimitWindowSeconds"] = "60",
                ["Hypera:ForwardedHeaders:Enabled"] = "true",
            },
            enableTestPeerIpHeader: true))
        {
            using HttpClient client = loopbackOnlyFactory.CreateCookieClient();

            // Non-loopback peer cannot spoof X-Forwarded-For
            for (int i = 0; i < 2; i++)
            {
                using HttpResponseMessage resp = await PostJsonWithProxyHeadersAsync(
                    client,
                    "/api/auth/register",
                    peerIp: "10.0.0.7",
                    forwardedFor: $"203.0.113.{i + 30}");
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            using HttpResponseMessage nonLoopbackSpoofResp = await PostJsonWithProxyHeadersAsync(
                client,
                "/api/auth/register",
                peerIp: "10.0.0.7",
                forwardedFor: "203.0.113.99");
            Assert.Equal(HttpStatusCode.TooManyRequests, nonLoopbackSpoofResp.StatusCode);

            // Loopback peer 127.0.0.1 IS trusted to forward distinct client IPs
            for (int i = 0; i < 3; i++)
            {
                using HttpResponseMessage resp = await PostJsonWithProxyHeadersAsync(
                    client,
                    "/api/auth/register",
                    peerIp: "127.0.0.1",
                    forwardedFor: $"203.0.113.{i + 50}");
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }
        }
    }

    private static Task<HttpResponseMessage> PostJsonWithProxyHeadersAsync(
        HttpClient client,
        string path,
        string peerIp,
        string forwardedFor)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { username = "proxytest", password = "bad" }),
        };
        req.Headers.Add("X-Test-Remote-Ip", peerIp);
        req.Headers.Add("X-Forwarded-For", forwardedFor);
        return client.SendAsync(req);
    }

    private static void AssertDoesNotClearAuthCookie(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies))
        {
            Assert.DoesNotContain(setCookies, c => c.StartsWith("Hypera.Auth=", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CanAccessAppAsync_MatchesGetAppDetailAsyncVisibilityParity_AcrossHostModesAndUserRoles()
    {
        // 1. MultiUserServer mode parity matrix
        await using (PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.MultiUserServer))
        {
            AppUser admin = (await ws.Auth.RegisterAsync("admin_p", "AdminPass1!")).User!;
            AppUser disabledAdmin = (await ws.Auth.RegisterAsync("disabled_admin_p", "AdminPass1!")).User!;
            AppUser author = (await ws.Auth.RegisterAsync("author_p", "AuthorPass1!")).User!;
            AppUser disabledAuthor = (await ws.Auth.RegisterAsync("disabled_author_p", "AuthorPass1!")).User!;
            AppUser bystander = (await ws.Auth.RegisterAsync("bystander_p", "Bystander1!")).User!;
            AppUser disabledBystander = (await ws.Auth.RegisterAsync("disabled_bystander_p", "Bystander1!")).User!;

            await ws.Auth.SetUserRoleAsync(admin.Id, disabledAdmin.Id, UserRole.Admin);

            GameApp privateApp = await ws.Catalog.CreateAppAsync(author.Id, "PrivateApp", "Private draft");
            GameApp publicApp = await ws.Catalog.CreateAppAsync(author.Id, "PublicApp", "Public pool app");
            GameApp unlistedPrivateApp = await ws.Catalog.CreateAppAsync(author.Id, "UnlistedPrivateApp", "Unlisted private");
            GameApp unlistedPublicApp = await ws.Catalog.CreateAppAsync(author.Id, "UnlistedPublicApp", "Unlisted public");
            GameApp disabledAdminPrivateApp = await ws.Catalog.CreateAppAsync(disabledAdmin.Id, "DisabledAdminPrivate", "Owned by disabled admin");
            GameApp disabledAuthorPrivateApp = await ws.Catalog.CreateAppAsync(disabledAuthor.Id, "DisabledAuthorPrivate", "Owned by disabled author");

            // Promote publicApp and unlistedPublicApp to public pool, and mark unlisted apps accordingly
            await using (AsyncServiceScope scope = ws.Services.CreateAsyncScope())
            {
                HyperaDbContext db = scope.ServiceProvider.GetRequiredService<HyperaDbContext>();
                (await db.GameApps.SingleAsync(a => a.Id == publicApp.Id)).IsPublicPool = true;
                (await db.GameApps.SingleAsync(a => a.Id == unlistedPrivateApp.Id)).IsUnlistedOrDeleted = true;
                GameApp up = await db.GameApps.SingleAsync(a => a.Id == unlistedPublicApp.Id);
                up.IsPublicPool = true;
                up.IsUnlistedOrDeleted = true;
                await db.SaveChangesAsync();
            }

            // Disable the disabled test accounts
            await ws.Auth.SetUserDisabledAsync(admin.Id, disabledAdmin.Id, isDisabled: true);
            await ws.Auth.SetUserDisabledAsync(admin.Id, disabledAuthor.Id, isDisabled: true);
            await ws.Auth.SetUserDisabledAsync(admin.Id, disabledBystander.Id, isDisabled: true);

            Guid missingAppId = Guid.NewGuid();
            Guid[] appIds =
            [
                privateApp.Id,
                publicApp.Id,
                unlistedPrivateApp.Id,
                unlistedPublicApp.Id,
                disabledAdminPrivateApp.Id,
                disabledAuthorPrivateApp.Id,
                missingAppId,
            ];

            Guid?[] viewerIds =
            [
                admin.Id,
                disabledAdmin.Id,
                author.Id,
                disabledAuthor.Id,
                bystander.Id,
                disabledBystander.Id,
                null,
                Guid.Empty,
                Guid.NewGuid(),
            ];

            foreach (Guid appId in appIds)
            {
                foreach (Guid? viewerId in viewerIds)
                {
                    bool expected = (await ws.Catalog.GetAppDetailAsync(appId, viewerId)) is not null;
                    bool actual = await ws.Catalog.CanAccessAppAsync(appId, viewerId);
                    Assert.Equal(expected, actual);
                }
            }

            // Spot-check key visibility expectations directly
            Assert.True(await ws.Catalog.CanAccessAppAsync(privateApp.Id, admin.Id));
            Assert.True(await ws.Catalog.CanAccessAppAsync(privateApp.Id, author.Id));
            Assert.False(await ws.Catalog.CanAccessAppAsync(privateApp.Id, bystander.Id));
            Assert.False(await ws.Catalog.CanAccessAppAsync(privateApp.Id, null));
            Assert.False(await ws.Catalog.CanAccessAppAsync(disabledAuthorPrivateApp.Id, disabledAuthor.Id));
            Assert.False(await ws.Catalog.CanAccessAppAsync(disabledAdminPrivateApp.Id, disabledAdmin.Id));
            Assert.True(await ws.Catalog.CanAccessAppAsync(publicApp.Id, bystander.Id));
            Assert.True(await ws.Catalog.CanAccessAppAsync(publicApp.Id, disabledBystander.Id));
            Assert.True(await ws.Catalog.CanAccessAppAsync(publicApp.Id, null));
            Assert.True(await ws.Catalog.CanAccessAppAsync(unlistedPublicApp.Id, admin.Id));
            Assert.False(await ws.Catalog.CanAccessAppAsync(unlistedPublicApp.Id, disabledAdmin.Id));
            Assert.False(await ws.Catalog.CanAccessAppAsync(unlistedPublicApp.Id, author.Id));
            Assert.False(await ws.Catalog.CanAccessAppAsync(unlistedPrivateApp.Id, author.Id));
            Assert.False(await ws.Catalog.CanAccessAppAsync(missingAppId, admin.Id));
        }

        // 2. SingleUserLocalAdmin mode parity matrix
        await using (PlatformTestWorkspace localWs = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin))
        {
            AppUser localAdmin = await localWs.Auth.GetOrEnsureLocalAdminAsync();
            GameApp publicLocalApp = await localWs.Catalog.CreateAppAsync(localAdmin.Id, "LocalPublic", "Local app");
            GameApp unlistedPrivateLocalApp = await localWs.Catalog.CreateAppAsync(localAdmin.Id, "LocalUnlistedPrivate", "Unlisted");

            await using (AsyncServiceScope scope = localWs.Services.CreateAsyncScope())
            {
                HyperaDbContext db = scope.ServiceProvider.GetRequiredService<HyperaDbContext>();
                GameApp row = await db.GameApps.SingleAsync(a => a.Id == unlistedPrivateLocalApp.Id);
                row.IsPublicPool = false;
                row.IsUnlistedOrDeleted = true;
                await db.SaveChangesAsync();
            }

            Guid missingAppId = Guid.NewGuid();
            Guid?[] viewers = [localAdmin.Id, null, Guid.Empty, Guid.NewGuid()];

            foreach (Guid appId in new[] { publicLocalApp.Id, unlistedPrivateLocalApp.Id, missingAppId })
            {
                foreach (Guid? viewerId in viewers)
                {
                    bool expected = (await localWs.Catalog.GetAppDetailAsync(appId, viewerId)) is not null;
                    bool actual = await localWs.Catalog.CanAccessAppAsync(appId, viewerId);
                    Assert.Equal(expected, actual);
                }
            }

            Assert.True(await localWs.Catalog.CanAccessAppAsync(unlistedPrivateLocalApp.Id, null));
            Assert.False(await localWs.Catalog.CanAccessAppAsync(missingAppId, localAdmin.Id));
        }
    }

    [Fact]
    public async Task DeleteAppAsync_AuthorizesCallerBeforeStoppingActiveRuntimeSessions()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        AppUser admin = (await ws.Auth.RegisterAsync("admin", "AdminPass1!")).User!;
        AppUser creator = (await ws.Auth.RegisterAsync("creator", "CreatorPass1!")).User!;
        AppUser outsider = (await ws.Auth.RegisterAsync("outsider", "OutsiderPass1!")).User!;
        AppUser disabledUser = (await ws.Auth.RegisterAsync("disabled", "DisabledPass1!")).User!;
        AppUser victim = (await ws.Auth.RegisterAsync("victim", "VictimPass1!")).User!;

        await ws.Auth.SetUserDisabledAsync(admin.Id, disabledUser.Id, isDisabled: true);

        GameApp app = await ws.Catalog.CreateAppAsync(creator.Id, "PublicPoolSessionApp");
        using MemoryStream zip = PlatformTestWorkspace.CreateMinimalPlayableGameZip("PUBLIC_POOL_SESSION");
        await ws.UploadAndPublishAsync(creator.Id, admin.Id, app.Id, "v1.0", "ja", zip);

        RuntimeSessionSnapshot victimSession = await ws.Sessions.StartSessionAsync(victim.Id, app.Id);
        Assert.NotNull(await ws.Sessions.GetSessionAsync(victimSession.Summary.SessionId, victim.Id));

        // Non-admin creator cannot delete a public-pool app and must not stop active sessions.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ws.Catalog.DeleteAppAsync(creator.Id, app.Id));
        Assert.NotNull(await ws.Sessions.GetSessionAsync(victimSession.Summary.SessionId, victim.Id));

        // Unrelated non-admin user cannot delete the app and must not stop active sessions.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ws.Catalog.DeleteAppAsync(outsider.Id, app.Id));
        Assert.NotNull(await ws.Sessions.GetSessionAsync(victimSession.Summary.SessionId, victim.Id));

        // Disabled user fails EnsureActiveUserAsync before touching sessions.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ws.Catalog.DeleteAppAsync(disabledUser.Id, app.Id));
        Assert.NotNull(await ws.Sessions.GetSessionAsync(victimSession.Summary.SessionId, victim.Id));

        // Unknown actor fails EnsureActiveUserAsync before touching sessions.
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ws.Catalog.DeleteAppAsync(Guid.NewGuid(), app.Id));
        Assert.NotNull(await ws.Sessions.GetSessionAsync(victimSession.Summary.SessionId, victim.Id));

        // Deleting a non-existent app returns cleanly without disturbing active sessions of other apps.
        await ws.Catalog.DeleteAppAsync(admin.Id, Guid.NewGuid());
        Assert.NotNull(await ws.Sessions.GetSessionAsync(victimSession.Summary.SessionId, victim.Id));

        // Authorized admin deletion stops active sessions and removes the app.
        await ws.Catalog.DeleteAppAsync(admin.Id, app.Id);
        Assert.Null(await ws.Sessions.GetSessionAsync(victimSession.Summary.SessionId, victim.Id));
        Assert.Null(await ws.Catalog.GetAppDetailAsync(app.Id, admin.Id));

        // Private app creator can still delete their own private app cleanly.
        GameApp privateApp = await ws.Catalog.CreateAppAsync(creator.Id, "PrivateCreatorApp");
        await ws.Catalog.DeleteAppAsync(creator.Id, privateApp.Id);
        Assert.Null(await ws.Catalog.GetAppDetailAsync(privateApp.Id, creator.Id));
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class IsolatedAuthServerFactory(
        IReadOnlyDictionary<string, string?>? extraConfig = null,
        bool enableTestPeerIpHeader = false)
        : WebApplicationFactory<Program>, IAsyncDisposable
    {
        private readonly string _dataRoot = Path.Combine(
            Path.GetTempPath(),
            "hypera_auth_sec_" + Guid.NewGuid().ToString("N"));

        public HttpClient CreateCookieClient()
        {
            Directory.CreateDirectory(_dataRoot);
            return CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
            });
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_dataRoot);
            builder.UseEnvironment("Testing");
            if (enableTestPeerIpHeader)
            {
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton<IStartupFilter, TestPeerIpStartupFilter>();
                });
            }

            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Hypera:DataRoot"] = _dataRoot,
                };
                if (extraConfig is not null)
                {
                    foreach (KeyValuePair<string, string?> kv in extraConfig)
                    {
                        settings[kv.Key] = kv.Value;
                    }
                }

                config.AddInMemoryCollection(settings);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(_dataRoot))
                    {
                        Directory.Delete(_dataRoot, recursive: true);
                    }

                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(50);
                }
            }
        }
    }

    private sealed class TestPeerIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Remote-Ip", out var values) &&
                        IPAddress.TryParse(values.FirstOrDefault(), out IPAddress? peerIp))
                    {
                        context.Connection.RemoteIpAddress = peerIp;
                    }

                    await nextMiddleware();
                });

                next(app);
            };
        }
    }
}
