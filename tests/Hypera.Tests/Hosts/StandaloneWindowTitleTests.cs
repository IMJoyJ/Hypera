using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hypera.Standalone;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class StandaloneWindowTitleTests
{
    [Fact]
    public void ResolveTitle_FollowGameMode_ShowsGameTitleOrFallback()
    {
        WindowTitlePreference pref = WindowTitlePreference.Default;

        Assert.Equal(WindowTitleMode.FollowGame, pref.Mode);
        Assert.Equal("My Game v1.0", pref.ResolveTitle("My Game v1.0", "Hypera Standalone"));
        Assert.Equal("Hypera Standalone", pref.ResolveTitle("   ", "Hypera Standalone"));
        Assert.Equal("My Game - Loading...", pref.ResolveLoadingTitle("My Game - Loading...", "Hypera Standalone"));
    }

    [Fact]
    public void ResolveTitle_CustomMode_OverridesGameAndLoadingTitles_AndNeverLeaksWhenBlank()
    {
        var custom = new WindowTitlePreference(WindowTitleMode.Custom, "  Quarterly Report \r\n\t Draft  ");

        Assert.Equal("Quarterly Report Draft", custom.ResolveTitle("Sensitive Game Title", "Hypera Standalone"));
        Assert.Equal("Quarterly Report Draft", custom.ResolveLoadingTitle("Sensitive.hep - Loading...", "Hypera Standalone"));

        var blankCustom = new WindowTitlePreference(WindowTitleMode.Custom, "   \r\n  ");
        Assert.Equal("Hypera Standalone", blankCustom.ResolveTitle("Sensitive Game Title", "Hypera Standalone"));
        Assert.Equal("Hypera Standalone", blankCustom.ResolveLoadingTitle("Sensitive.hep - Loading...", "Hypera Standalone"));
    }

    [Fact]
    public void Normalize_SanitizesControlCharsAndCapsLength()
    {
        string oversized = new string('A', WindowTitlePreference.MaxCustomTitleLength + 40);
        var invalidMode = new WindowTitlePreference((WindowTitleMode)99, $"  Hello\u0007\nWorld  ");

        WindowTitlePreference normalizedInvalid = invalidMode.Normalize();
        Assert.Equal(WindowTitleMode.FollowGame, normalizedInvalid.Mode);
        Assert.Equal("Hello World", normalizedInvalid.CustomTitle);

        WindowTitlePreference normalizedLong = new WindowTitlePreference(WindowTitleMode.Custom, oversized).Normalize();
        Assert.Equal(WindowTitlePreference.MaxCustomTitleLength, normalizedLong.CustomTitle.Length);
    }

    [Fact]
    public void JsonRoundTrip_AndFilePersistence_HandleCaseInsensitiveAndMalformedInput()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_title_pref_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string configPath = Path.Combine(tempDir, "config.json");

            // Missing file defaults cleanly
            Assert.False(WindowTitlePreference.TryLoadFromFile(configPath, out _));
            Assert.Equal(WindowTitlePreference.Default, WindowTitlePreference.LoadFromFile(configPath));

            // Write top-level sibling keys + windowTitle
            var root = new JsonObject
            {
                ["uiLanguage"] = "zh-CN",
                [WindowTitlePreference.JsonSectionKey] = WindowTitlePreference.ToJsonObject(
                    new WindowTitlePreference(WindowTitleMode.Custom, "Work Notes")),
            };
            File.WriteAllText(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

            Assert.True(WindowTitlePreference.TryLoadFromFile(configPath, out WindowTitlePreference? loaded));
            Assert.NotNull(loaded);
            Assert.Equal(WindowTitleMode.Custom, loaded!.Mode);
            Assert.Equal("Work Notes", loaded.CustomTitle);

            // Case-insensitive keys + numeric mode
            File.WriteAllText(configPath, """{ "WINDOWTITLE": { "MODE": 1, "CUSTOMTITLE": "Editor" } }""", Encoding.UTF8);
            WindowTitlePreference fromCaseInsensitive = WindowTitlePreference.LoadFromFile(configPath);
            Assert.Equal(WindowTitleMode.Custom, fromCaseInsensitive.Mode);
            Assert.Equal("Editor", fromCaseInsensitive.CustomTitle);

            // Corrupt JSON falls back safely
            File.WriteAllText(configPath, "{ not valid json", Encoding.UTF8);
            Assert.False(WindowTitlePreference.TryLoadFromFile(configPath, out _));
            Assert.Equal(WindowTitlePreference.Default, WindowTitlePreference.LoadFromFile(configPath));
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(tempDir);
        }
    }

    [Theory]
    [InlineData("ja", "ja")]
    [InlineData("ja-JP", "ja")]
    [InlineData("Japanese", "ja")]
    [InlineData("en", "en")]
    [InlineData("en-US", "en")]
    [InlineData("ENGLISH", "en")]
    [InlineData("zh", "zh-CN")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("chinese", "zh-CN")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("fr-FR", null)]
    public void MapGameConfigUiLanguage_NormalizesSupportedCodesAndIgnoresUnknown(string raw, string? expected)
    {
        Assert.Equal(expected, GameConfigLanguageMapper.MapToUiLanguage(raw));
    }
}
