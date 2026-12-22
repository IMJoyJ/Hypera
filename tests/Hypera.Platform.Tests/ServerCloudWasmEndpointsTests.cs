using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Wasm.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class ServerCloudWasmEndpointsTests
{
    [Fact]
    public async Task CapabilitiesAndStaticRuntimeMount_ReflectConfiguredExecutionMode()
    {
        await using var factory = new IsolatedCloudWasmServerFactory(executionMode: "Hybrid", createMockWasmRuntime: true);
        using HttpClient client = factory.CreateCookieClient();

        using HttpResponseMessage capResp = await client.GetAsync("/api/wasm/capabilities");
        Assert.Equal(HttpStatusCode.OK, capResp.StatusCode);
        using JsonDocument capJson = JsonDocument.Parse(await capResp.Content.ReadAsStringAsync());
        Assert.True(capJson.RootElement.GetProperty("clientWasmAvailable").GetBoolean());
        Assert.Equal("Hybrid", capJson.RootElement.GetProperty("executionMode").GetString());
        Assert.Equal("/wasm-runtime", capJson.RootElement.GetProperty("runtimeBaseUrl").GetString());

        // Mounted static runtime assets (including .wasm and .pdb under _framework/) are served cleanly
        using HttpResponseMessage sdkResp = await client.GetAsync("/wasm-runtime/hypera-wasm.js");
        Assert.Equal(HttpStatusCode.OK, sdkResp.StatusCode);
        Assert.Contains("mock-sdk", await sdkResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using HttpResponseMessage pdbResp = await client.GetAsync("/wasm-runtime/_framework/mock.pdb");
        Assert.Equal(HttpStatusCode.OK, pdbResp.StatusCode);
        Assert.Equal("mock-pdb-bytes", await pdbResp.Content.ReadAsStringAsync());

        using HttpResponseMessage himeResp = await client.GetAsync("/wasm-runtime/ime/zh_pinyin.hime");
        Assert.Equal(HttpStatusCode.OK, himeResp.StatusCode);
        Assert.Equal("HIME_MOCK", await himeResp.Content.ReadAsStringAsync());

        // Also test split dev directory (no explicit WasmRuntimeDirectory) when sibling Hypera.Wasm exists
        await using var devFactory = new IsolatedCloudWasmServerFactory(executionMode: "Hybrid", createMockWasmRuntime: false);
        using HttpClient devClient = devFactory.CreateCookieClient();
        using HttpResponseMessage devCap = await devClient.GetAsync("/api/wasm/capabilities");
        Assert.Equal(HttpStatusCode.OK, devCap.StatusCode);
        using JsonDocument devCapDoc = JsonDocument.Parse(await devCap.Content.ReadAsStringAsync());
        if (devCapDoc.RootElement.GetProperty("clientWasmAvailable").GetBoolean())
        {
            using HttpResponseMessage dotnetJsResp = await devClient.GetAsync("/wasm-runtime/_framework/dotnet.js");
            Assert.Equal(HttpStatusCode.OK, dotnetJsResp.StatusCode);
            string dotnetJs = await dotnetJsResp.Content.ReadAsStringAsync();
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(dotnetJs, @"Hypera\.Wasm\.Core\.[a-z0-9]+\.pdb");
            if (m.Success)
            {
                using HttpResponseMessage devPdbResp = await devClient.GetAsync($"/wasm-runtime/_framework/{m.Value}");
                Assert.Equal(HttpStatusCode.OK, devPdbResp.StatusCode);
                byte[] pdbBytes = await devPdbResp.Content.ReadAsByteArrayAsync();
                Assert.True(pdbBytes.Length > 1024, $"Expected non-empty .pdb bytes, got {pdbBytes.Length}");
            }

            using HttpResponseMessage devHimeResp = await devClient.GetAsync("/wasm-runtime/ime/zh_pinyin.hime");
            Assert.Equal(HttpStatusCode.OK, devHimeResp.StatusCode);
            byte[] himeBytes = await devHimeResp.Content.ReadAsByteArrayAsync();
            Assert.True(himeBytes.Length > 1024);
            Assert.Equal("HIME", Encoding.ASCII.GetString(himeBytes, 0, 4));
        }

        // Register first user (auto-admin) and verify /play-wasm/{id} serves client WASM shell HTML
        await RegisterAndLoginAsync(client, "admin_wasm", "Pass123456!");
        using HttpResponseMessage playPage = await client.GetAsync($"/play-wasm/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.OK, playPage.StatusCode);
        string html = await playPage.Content.ReadAsStringAsync();
        Assert.Contains("HyperaServerCloudClient", html, StringComparison.Ordinal);
        Assert.Contains("/wasm-runtime/hypera-wasm.js", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchPackageRangeAndPrivateVisibility_EnforceAuthAndServeHttp206()
    {
        await using var factory = new IsolatedCloudWasmServerFactory(executionMode: "ClientWasm", createMockWasmRuntime: true);
        using HttpClient anonClient = factory.CreateCookieClient();
        using HttpClient adminClient = factory.CreateCookieClient();
        using HttpClient aliceClient = factory.CreateCookieClient();
        using HttpClient bobClient = factory.CreateCookieClient();

        await RegisterAndLoginAsync(adminClient, "admin_u1", "Pass123456!");
        await RegisterAndLoginAsync(aliceClient, "alice_u2", "Pass123456!");
        await RegisterAndLoginAsync(bobClient, "bob_u3", "Pass123456!");

        // Create a published public app (by admin) and an unpublished private app (by alice)
        (GameApp publicApp, GameLanguageSubmission publicSub) = await SeedCompiledAppAsync(
            factory.Services,
            uploaderUsername: "admin_u1",
            title: "Public Range Game",
            approve: true);
        (GameApp privateApp, GameLanguageSubmission privateSub) = await SeedCompiledAppAsync(
            factory.Services,
            uploaderUsername: "alice_u2",
            title: "Alice Private Draft",
            approve: false);

        // Anonymous requests are rejected with 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync($"/api/wasm/launch/{publicApp.Id:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync($"/api/wasm/packages/{publicSub.Id:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync($"/api/wasm/saves/{publicApp.Id:D}")).StatusCode);

        // Bob can launch and Range-stream the public published package
        using HttpResponseMessage launchResp = await bobClient.GetAsync($"/api/wasm/launch/{publicApp.Id:D}");
        Assert.Equal(HttpStatusCode.OK, launchResp.StatusCode);
        using JsonDocument launchJson = JsonDocument.Parse(await launchResp.Content.ReadAsStringAsync());
        Assert.Equal(publicApp.Id.ToString("D"), launchJson.RootElement.GetProperty("appId").GetString());
        Assert.Equal(publicSub.Id.ToString("D"), launchJson.RootElement.GetProperty("submissionId").GetString());
        string hepUrl = launchJson.RootElement.GetProperty("hepUrl").GetString()!;
        long hepByteSize = launchJson.RootElement.GetProperty("hepByteSize").GetInt64();
        Assert.True(hepByteSize >= 80);

        // HEAD reports Accept-Ranges: bytes and Content-Length
        using var headReq = new HttpRequestMessage(HttpMethod.Head, hepUrl);
        using HttpResponseMessage headResp = await bobClient.SendAsync(headReq);
        Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
        Assert.Contains("bytes", headResp.Headers.AcceptRanges);
        Assert.Equal(hepByteSize, headResp.Content.Headers.ContentLength);
        Assert.NotNull(headResp.Headers.ETag);

        // GET Range: bytes=0-79 returns 206 Partial Content with exact HEPK magic header
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, hepUrl);
        rangeReq.Headers.Range = new RangeHeaderValue(0, 79);
        using HttpResponseMessage rangeResp = await bobClient.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        byte[] headerBytes = await rangeResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(80, headerBytes.Length);
        Assert.Equal("HEPK", Encoding.ASCII.GetString(headerBytes, 0, 4));

        // Bob cannot access Alice's unpublished private submission (.hep -> 403, launch -> 404)
        Assert.Equal(HttpStatusCode.Forbidden, (await bobClient.GetAsync($"/api/wasm/packages/{privateSub.Id:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bobClient.GetAsync($"/api/wasm/launch/{privateApp.Id:D}")).StatusCode);

        // Alice (owner) can still stream her own draft submission
        Assert.Equal(HttpStatusCode.OK, (await aliceClient.GetAsync($"/api/wasm/packages/{privateSub.Id:D}")).StatusCode);
    }

    [Fact]
    public async Task EndToEnd_MountServerHepViaHttpRangeInWasmSession_AndSyncDirtySavesBackToServer()
    {
        await using var factory = new IsolatedCloudWasmServerFactory(executionMode: "Hybrid", createMockWasmRuntime: true);
        using HttpClient userClient = factory.CreateCookieClient();
        await RegisterAndLoginAsync(userClient, "player_e2e", "Pass123456!");

        (GameApp app, _) = await SeedCompiledAppAsync(
            factory.Services,
            uploaderUsername: "player_e2e",
            title: "Cloud Sync Harness",
            approve: true);

        // 1. Resolve launch manifest from Hypera.Server
        using HttpResponseMessage launchResp = await userClient.GetAsync($"/api/wasm/launch/{app.Id:D}");
        Assert.Equal(HttpStatusCode.OK, launchResp.StatusCode);
        using JsonDocument launchDoc = JsonDocument.Parse(await launchResp.Content.ReadAsStringAsync());
        string hepUrl = launchDoc.RootElement.GetProperty("hepUrl").GetString()!;
        long hepLen = launchDoc.RootElement.GetProperty("hepByteSize").GetInt64();

        // 2. Mount the server-hosted .hep inside client-side WasmSessionRegistry via HTTP 206 Range paging
        int rangeRequestCount = 0;
        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepPaged(
            fileLength: hepLen,
            chunkReader: (offset, dest, destOffset, count) =>
            {
                rangeRequestCount++;
                long end = Math.Min(hepLen - 1, offset + count - 1);
                using var req = new HttpRequestMessage(HttpMethod.Get, hepUrl);
                req.Headers.Range = new RangeHeaderValue(offset, end);
                using HttpResponseMessage resp = userClient.SendAsync(req).GetAwaiter().GetResult();
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                byte[] chunk = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                Buffer.BlockCopy(chunk, 0, dest, destOffset, chunk.Length);
                return chunk.Length;
            },
            optionsDto: new WasmMountOptionsDto(FileName: "cloud.hep", RandomSeed: 42),
            pageSize: 4096,
            maxCachedPages: 4);

        Assert.True(rangeRequestCount > 0);
        Assert.Equal("WaitingInput", mounted.EngineStatus);

        // Verify ZERO server-side VM sessions were spawned!
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            IRuntimeSessionManager serverSessions = scope.ServiceProvider.GetRequiredService<IRuntimeSessionManager>();
            IAuthService auth = scope.ServiceProvider.GetRequiredService<IAuthService>();
            AppUser user = (await auth.ListUsersAsync()).Single();
            Assert.Empty(await serverSessions.ListUserSessionsAsync(user.Id));
        }

        // 3. Execute game action [20] in WASM -> triggers SAVETEXT "cloud_from_wasm", "progress.txt"
        WasmStepResultDto stepped = registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 20));
        Assert.Equal("WaitingInput", stepped.EngineStatus);

        IReadOnlyList<WasmDirtySaveChangeDto> dirty = registry.DrainDirtySaveChangesMetadata(mounted.SessionId);
        Assert.Contains(dirty, d => d.RelativePath.EndsWith("progress.txt", StringComparison.OrdinalIgnoreCase) && !d.Deleted);

        // 4. Sync dirty saves back to Hypera.Server via PUT /api/wasm/saves/{appId}/file
        foreach (WasmDirtySaveChangeDto item in dirty)
        {
            byte[] data = registry.ReadSaveFile(mounted.SessionId, item.RelativePath)!;
            using var putContent = new ByteArrayContent(data);
            putContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using HttpResponseMessage putResp = await userClient.PutAsync(
                $"/api/wasm/saves/{app.Id:D}/file?path={Uri.EscapeDataString(item.RelativePath)}",
                putContent);
            Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        }

        // 5. Verify server lists and returns the exact cloud save file
        using HttpResponseMessage listResp = await userClient.GetAsync($"/api/wasm/saves/{app.Id:D}");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        string listBody = await listResp.Content.ReadAsStringAsync();
        Assert.Contains("progress.txt", listBody, StringComparison.OrdinalIgnoreCase);

        using HttpResponseMessage getFileResp = await userClient.GetAsync(
            $"/api/wasm/saves/{app.Id:D}/file?path={Uri.EscapeDataString(dirty[0].RelativePath)}");
        Assert.Equal(HttpStatusCode.OK, getFileResp.StatusCode);
        string downloadedText = Encoding.UTF8.GetString(await getFileResp.Content.ReadAsByteArrayAsync()).TrimStart('\uFEFF');
        Assert.Equal("cloud_from_wasm", downloadedText);

        // 6. Path traversal is strictly rejected (400 Bad Request)
        using var evilContent = new ByteArrayContent(Encoding.UTF8.GetBytes("nope"));
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await userClient.PutAsync($"/api/wasm/saves/{app.Id:D}/file?path=../escape.txt", evilContent)).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await userClient.GetAsync($"/api/wasm/saves/{app.Id:D}/file?path=../escape.txt")).StatusCode);

        // 7. DELETE removes the cloud save cleanly
        using HttpResponseMessage delResp = await userClient.DeleteAsync(
            $"/api/wasm/saves/{app.Id:D}/file?path={Uri.EscapeDataString(dirty[0].RelativePath)}");
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await userClient.GetAsync($"/api/wasm/saves/{app.Id:D}/file?path={Uri.EscapeDataString(dirty[0].RelativePath)}")).StatusCode);
    }

    private static async Task RegisterAndLoginAsync(HttpClient client, string username, string password)
    {
        using var regResp = await client.PostAsJsonAsync("/api/auth/register", new
        {
            username,
            password,
            uiLanguage = "zh-CN",
        });
        Assert.True(regResp.IsSuccessStatusCode, $"Registration failed for {username}: {regResp.StatusCode}");
    }

    private static async Task<(GameApp App, GameLanguageSubmission Submission)> SeedCompiledAppAsync(
        IServiceProvider services,
        string uploaderUsername,
        string title,
        bool approve)
    {
        using IServiceScope scope = services.CreateScope();
        IAuthService auth = scope.ServiceProvider.GetRequiredService<IAuthService>();
        IAppCatalogService catalog = scope.ServiceProvider.GetRequiredService<IAppCatalogService>();
        IPackagePipelineService pipeline = scope.ServiceProvider.GetRequiredService<IPackagePipelineService>();

        IReadOnlyList<AppUser> users = await auth.ListUsersAsync();
        AppUser uploader = users.Single(u => u.Username == uploaderUsername);
        AppUser admin = users.First(u => u.Role == UserRole.Admin);

        GameApp app = await catalog.CreateAppAsync(uploader.Id, title, "Cloud WASM test fixture");
        GameVersion ver = await catalog.InsertVersionAsync(uploader.Id, app.Id, "v1.0");

        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = $"タイトル,{title}\nコード,998811\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] =
                """
                @SYSTEM_TITLE
                PRINTL CLOUD_WASM_READY
                PRINTBUTTON "[20] Save", 20
                PRINTL
                $LOOP
                INPUT
                IF RESULT == 20
                    SAVETEXT "cloud_from_wasm", "progress.txt"
                    PRINTL SAVED_OK
                ENDIF
                GOTO LOOP
                """,
        });

        GameLanguageSubmission sub = await pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
            VersionId: ver.Id,
            LanguageCode: "ja",
            UploadedByUserId: uploader.Id,
            AllowSourceDownload: false,
            ZipArchiveStream: zip));

        sub = await pipeline.WaitForCompilationAsync(sub.Id);
        if (approve && sub.Status == SubmissionStatus.PendingReview)
        {
            sub = await pipeline.ApproveSubmissionAsync(admin.Id, sub.Id, markBinariesTrusted: true);
        }

        return (app, sub);
    }

    private sealed class IsolatedCloudWasmServerFactory(string executionMode, bool createMockWasmRuntime)
        : WebApplicationFactory<Program>, IAsyncDisposable
    {
        public string DataRoot { get; } = Path.Combine(
            Path.GetTempPath(),
            "hypera_cloud_wasm_" + Guid.NewGuid().ToString("N"));

        public string? MockRuntimeDir { get; private set; }

        public HttpClient CreateCookieClient()
        {
            Directory.CreateDirectory(DataRoot);
            return CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
            });
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(DataRoot);
            if (createMockWasmRuntime)
            {
                MockRuntimeDir = Path.Combine(DataRoot, "mock-wasm-runtime");
                Directory.CreateDirectory(Path.Combine(MockRuntimeDir, "_framework"));
                Directory.CreateDirectory(Path.Combine(MockRuntimeDir, "ime"));
                File.WriteAllText(Path.Combine(MockRuntimeDir, "hypera-wasm.js"), "// mock-sdk");
                File.WriteAllText(Path.Combine(MockRuntimeDir, "hypera-worker.js"), "// mock-worker");
                File.WriteAllText(Path.Combine(MockRuntimeDir, "_framework", "mock.pdb"), "mock-pdb-bytes");
                File.WriteAllText(Path.Combine(MockRuntimeDir, "ime", "zh_pinyin.hime"), "HIME_MOCK");
            }

            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hypera:DataRoot"] = DataRoot,
                    ["Hypera:ExecutionMode"] = executionMode,
                    ["Hypera:WasmRuntimeDirectory"] = MockRuntimeDir,
                });
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (Directory.Exists(DataRoot))
                    {
                        Directory.Delete(DataRoot, recursive: true);
                    }

                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(100);
                }
            }
        }
    }
}
