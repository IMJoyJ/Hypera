using System.Net;
using System.Text.RegularExpressions;
using Hypera.Web.UI.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class WebUiDocumentMetadataAndLandmarksTests
{
    private static readonly Regex s_titleElementRegex = new(
        @"<title\b[^>]*>.*?</title>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    [Theory]
    [InlineData(null, "Hypera")]
    [InlineData("", "Hypera")]
    [InlineData("   ", "Hypera")]
    [InlineData("Hypera", "Hypera")]
    [InlineData("  hypera  ", "Hypera")]
    [InlineData("Settings", "Settings - Hypera")]
    [InlineData("  Demo Game  ", "Demo Game - Hypera")]
    public void HyperaPageMeta_FormatTitle_ProducesConsistentTitle(string? input, string expected)
    {
        Assert.Equal(expected, HyperaPageMeta.FormatTitle(input));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/settings")]
    [InlineData("/admin")]
    [InlineData("/login")]
    [InlineData("/register")]
    public async Task ServerRenderedRoutes_IncludeSingleTitleLangSyncSkipLinkAndMainLandmark(string route)
    {
        await using var factory = new IsolatedServerFactory();
        using HttpClient client = factory.CreateTestClient();

        HttpResponseMessage response = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string html = await response.Content.ReadAsStringAsync();
        MatchCollection titleMatches = s_titleElementRegex.Matches(html);
        Assert.Single(titleMatches);
        Assert.Contains(" - Hypera</title>", titleMatches[0].Value, StringComparison.Ordinal);
        Assert.Contains("localStorage.getItem(\"hypera.lang\")", html, StringComparison.Ordinal);
        Assert.Contains("href=\"#hypera-main-content\"", html, StringComparison.Ordinal);
        Assert.Contains("<main id=\"hypera-main-content\"", html, StringComparison.Ordinal);
        Assert.Contains("tabindex=\"-1\"", html, StringComparison.Ordinal);
        Assert.Contains("<h1", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WasmPlayHtml_IncludesTitleZhCnLangSkipLinkMainLandmarkAndH1()
    {
        await using var factory = new IsolatedServerFactory();
        using HttpClient client = factory.CreateTestClient();

        HttpResponseMessage response = await client.GetAsync("/wasm-play.html");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string html = await response.Content.ReadAsStringAsync();
        MatchCollection titleMatches = s_titleElementRegex.Matches(html);
        Assert.Single(titleMatches);
        Assert.Equal("<title>Client WASM - Hypera</title>", titleMatches[0].Value);
        Assert.Contains("<html lang=\"zh-CN\">", html, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage.getItem('hypera.lang')", html, StringComparison.Ordinal);
        Assert.Contains("color: var(--accent-ink, #041E1C);", html, StringComparison.Ordinal);
        Assert.Contains("href=\"#hypera-main-content\"", html, StringComparison.Ordinal);
        Assert.Contains(">跳转到主要内容</a>", html, StringComparison.Ordinal);
        Assert.Contains("<main id=\"hypera-main-content\" tabindex=\"-1\">", html, StringComparison.Ordinal);
        Assert.Contains("<h1 id=\"titleLabel\">", html, StringComparison.Ordinal);
    }

    private sealed class IsolatedServerFactory : WebApplicationFactory<Program>, IAsyncDisposable
    {
        private readonly string _dataRoot = Path.Combine(
            Path.GetTempPath(),
            "hypera_meta_test_" + Guid.NewGuid().ToString("N"));

        public HttpClient CreateTestClient()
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
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hypera:DataRoot"] = _dataRoot,
                });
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
}
