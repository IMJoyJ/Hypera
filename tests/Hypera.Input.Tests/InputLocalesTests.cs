using System.Reflection;
using System.Text.Json;
using Hypera.Input.Localization;
using Hypera.Localization;
using Xunit;

namespace Hypera.Input.Tests;

public sealed class InputLocalesTests
{
    private static readonly string[] s_locales = ["en", "ja", "zh-CN"];

    [Fact]
    public void EmbeddedPacks_HaveExact142InputKeys_IdenticalOrder_AndZeroOverlapWithCore()
    {
        Assembly inputAsm = typeof(InputLocales).Assembly;
        Assembly coreAsm = typeof(HyperaLocalizer).Assembly;

        Dictionary<string, List<string>> inputKeys = new(StringComparer.Ordinal);
        foreach (string code in s_locales)
        {
            List<string> keys = ReadResourceKeys(inputAsm, $"Hypera.Input.Locales.{code}.json");
            Assert.Equal(142, keys.Count);
            Assert.All(keys, k => Assert.StartsWith("settings.input.", k, StringComparison.Ordinal));
            Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
            inputKeys[code] = keys;

            List<string> coreKeys = ReadResourceKeys(coreAsm, $"Hypera.Localization.Locales.{code}.json");
            Assert.Empty(keys.Intersect(coreKeys, StringComparer.Ordinal));
        }

        Assert.Equal(inputKeys["en"], inputKeys["ja"]);
        Assert.Equal(inputKeys["en"], inputKeys["zh-CN"]);
    }

    [Fact]
    public void RegisterInto_IsIdempotent_AndResolvesAllInputKeysAcrossLocales()
    {
        using var localizer = new HyperaLocalizer(loadBuiltIn: true);
        int changeCount = 0;
        localizer.LocalesChanged += () => changeCount++;

        Assert.False(localizer.TryGetExactTemplate("settings.input.save", "en", out _));

        InputLocales.RegisterInto(localizer);
        Assert.Equal(1, changeCount);

        InputLocales.RegisterInto(localizer);
        Assert.Equal(1, changeCount);

        Assembly inputAsm = typeof(InputLocales).Assembly;
        foreach (string code in s_locales)
        {
            List<string> keys = ReadResourceKeys(inputAsm, $"Hypera.Input.Locales.{code}.json");
            foreach (string key in keys)
            {
                Assert.True(localizer.TryGetExactTemplate(key, code, out string value), $"Missing {key} in {code}");
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty {key} in {code}");
            }
        }

        Assert.Equal("Save", localizer.Get("settings.input.save", "en"));
        Assert.Equal("保存", localizer.Get("settings.input.save", "ja"));
        Assert.Equal("保存", localizer.Get("settings.input.save", "zh-CN"));
        Assert.True(localizer.TryGetExactTemplate("diag.ERA1426", "en", out _));
        Assert.False(localizer.TryGetExactTemplate("settings.input.save", "ko", out _));
    }

    [Fact]
    public void ExternalOverlay_WinsBeforeAndAfterRegisterInto()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_input_loc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "en.json"),
                """
                {
                  "_meta": { "code": "en", "nativeName": "English", "englishName": "English" },
                  "settings.input.save": "Save Custom"
                }
                """);

            // Case 1: RegisterInto before LoadExternalDirectory
            using (var loc1 = new HyperaLocalizer(loadBuiltIn: true))
            {
                InputLocales.RegisterInto(loc1);
                loc1.LoadExternalDirectory(tempDir, enableWatcher: false);
                Assert.Equal("Save Custom", loc1.Get("settings.input.save", "en"));
                Assert.Equal("Cancel", loc1.Get("settings.input.cancel", "en"));
            }

            // Case 2: LoadExternalDirectory before RegisterInto
            using (var loc2 = new HyperaLocalizer(loadBuiltIn: true))
            {
                loc2.LoadExternalDirectory(tempDir, enableWatcher: false);
                InputLocales.RegisterInto(loc2);
                Assert.Equal("Save Custom", loc2.Get("settings.input.save", "en"));
                Assert.Equal("Cancel", loc2.Get("settings.input.cancel", "en"));
            }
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
