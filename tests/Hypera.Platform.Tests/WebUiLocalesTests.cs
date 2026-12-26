using System.Reflection;
using System.Text.Json;
using Hypera.Input.Localization;
using Hypera.Localization;
using Hypera.Web.UI.Localization;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class WebUiLocalesTests
{
    private static readonly string[] s_locales = ["en", "ja", "zh-CN"];
    private static readonly string[] s_scrollInputKeys =
    [
        "settings.input.scroll.section",
        "settings.input.scroll.mouseWheelLines",
        "settings.input.scroll.mouseWheelLinesHint",
    ];

    [Fact]
    public void RegisterInto_YieldsAllDisjointKeysAcrossLocales_WithZeroDuplicates()
    {
        Assembly coreAsm = typeof(HyperaLocalizer).Assembly;
        Assembly inputAsm = typeof(InputLocales).Assembly;
        Assembly webUiAsm = typeof(WebUiLocales).Assembly;

        using var localizer = new HyperaLocalizer(loadBuiltIn: true);
        int changeCount = 0;
        localizer.LocalesChanged += () => changeCount++;

        Assert.False(localizer.TryGetExactTemplate("app.play", "en", out _));
        Assert.False(localizer.TryGetExactTemplate("settings.input.save", "en", out _));

        WebUiLocales.RegisterInto(localizer);
        int afterFirst = changeCount;
        Assert.True(afterFirst >= 1);

        WebUiLocales.RegisterInto(localizer);
        Assert.Equal(afterFirst, changeCount);

        Dictionary<string, List<string>> coreKeysByLocale = new(StringComparer.Ordinal);
        Dictionary<string, List<string>> webKeysByLocale = new(StringComparer.Ordinal);
        foreach (string code in s_locales)
        {
            List<string> coreKeys = ReadResourceKeys(coreAsm, $"Hypera.Localization.Locales.{code}.json");
            List<string> inputKeys = ReadResourceKeys(inputAsm, $"Hypera.Input.Locales.{code}.json");
            List<string> webKeys = ReadResourceKeys(webUiAsm, $"Hypera.Web.UI.Locales.{code}.json");

            Assert.True(coreKeys.Count >= 300, $"Expected at least 300 core locale keys in {code}, got {coreKeys.Count}.");
            Assert.Equal(145, inputKeys.Count);
            Assert.Equal(470, webKeys.Count);
            coreKeysByLocale[code] = coreKeys;
            webKeysByLocale[code] = webKeys;

            Assert.Contains("auth.tooManyAttempts", webKeys);
            Assert.Contains("nav.skipToMain", webKeys);
            Assert.Contains("player.filter.lcdGrid", webKeys);
            Assert.Contains("devtools.tabSideConsole", webKeys);
            Assert.Contains("replay.exportRepro", webKeys);
            Assert.Contains("plugins.title", webKeys);
            Assert.Contains("common.actions", webKeys);
            Assert.Contains("a11y.moveUp", webKeys);
            Assert.Contains("plugins.enablePlugin", webKeys);
            Assert.Contains("player.volumeSlider", webKeys);
            Assert.Contains("player.waiting", webKeys);

            foreach (string scrollKey in s_scrollInputKeys)
            {
                Assert.Contains(scrollKey, inputKeys);
            }

            Assert.Empty(coreKeys.Intersect(inputKeys, StringComparer.Ordinal));
            Assert.Empty(coreKeys.Intersect(webKeys, StringComparer.Ordinal));
            Assert.Empty(inputKeys.Intersect(webKeys, StringComparer.Ordinal));

            var union = new HashSet<string>(coreKeys, StringComparer.Ordinal);
            union.UnionWith(inputKeys);
            union.UnionWith(webKeys);
            Assert.Equal(coreKeys.Count + inputKeys.Count + webKeys.Count, union.Count);

            foreach (string key in union)
            {
                Assert.True(localizer.TryGetExactTemplate(key, code, out string value), $"Missing {key} in {code}");
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty {key} in {code}");
            }
        }

        Assert.Equal(coreKeysByLocale["en"].Count, coreKeysByLocale["ja"].Count);
        Assert.Equal(coreKeysByLocale["en"].Count, coreKeysByLocale["zh-CN"].Count);
        Assert.Equal(webKeysByLocale["en"], webKeysByLocale["ja"]);
        Assert.Equal(webKeysByLocale["en"], webKeysByLocale["zh-CN"]);
    }

    [Fact]
    public void ExternalOverlay_OverridesWebUiAndInputKeys()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_webui_loc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "en.json"),
                """
                {
                  "_meta": { "code": "en", "nativeName": "English", "englishName": "English" },
                  "app.play": "Launch Now",
                  "settings.input.save": "Commit"
                }
                """);

            using var localizer = new HyperaLocalizer(loadBuiltIn: true);
            WebUiLocales.RegisterInto(localizer);
            localizer.LoadExternalDirectory(tempDir, enableWatcher: false);

            Assert.Equal("Launch Now", localizer.Get("app.play", "en"));
            Assert.Equal("Commit", localizer.Get("settings.input.save", "en"));
            Assert.Equal("Cancel", localizer.Get("app.cancel", "en"));
            Assert.True(localizer.TryGetExactTemplate("diag.ERA1426", "en", out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static List<string> ReadResourceKeys(Assembly assembly, string resourceName)
    {
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);
        using var doc = JsonDocument.Parse(stream);
        var keys = new List<string>();
        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            if (!prop.Name.Equals("_meta", StringComparison.Ordinal))
            {
                Assert.Equal(JsonValueKind.String, prop.Value.ValueKind);
                Assert.False(string.IsNullOrWhiteSpace(prop.Value.GetString()));
                keys.Add(prop.Name);
            }
        }

        return keys;
    }
}
