namespace Hypera.Standalone;

/// <summary>
/// Maps upstream <c>EmueraLang</c> (<c>Emueraの表示言語</c>) configuration values to built-in
/// Standalone UI locale codes when the user has not persisted an explicit <c>uiLanguage</c>.
/// </summary>
public static class GameConfigLanguageMapper
{
    public static string? MapToUiLanguage(string? rawEmueraLang)
    {
        if (string.IsNullOrWhiteSpace(rawEmueraLang))
        {
            return null;
        }

        string trimmed = rawEmueraLang.Trim();
        if (trimmed.Equals("ja", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ja-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("jp", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("japanese", StringComparison.OrdinalIgnoreCase))
        {
            return "ja";
        }

        if (trimmed.Equals("en", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("english", StringComparison.OrdinalIgnoreCase))
        {
            return "en";
        }

        if (trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("chinese", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }

        return null;
    }
}
