using Hypera.Localization;
using Hypera.Web.UI.Localization;
using Hypera.Web.UI.Services;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class AriaHelpersTests
{
    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public void Bool_ReturnsLiteralLowercaseAriaToken(bool input, string expected)
    {
        Assert.Equal(expected, AriaHelpers.Bool(input));
    }

    [Theory]
    [InlineData("en", "Actions")]
    [InlineData("ja", "操作")]
    [InlineData("zh-CN", "操作")]
    public void CommonActionsLocaleKey_ExistsInSupportedLocales(string localeCode, string expectedText)
    {
        using var localizer = new HyperaLocalizer(loadBuiltIn: true);
        WebUiLocales.RegisterInto(localizer);

        Assert.True(localizer.TryGetExactTemplate("common.actions", localeCode, out string value));
        Assert.Equal(expectedText, value);
    }
}
