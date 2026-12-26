namespace Hypera.Web.UI.Services;

/// <summary>
/// Helpers for formatting ARIA attribute values in Blazor markup.
/// Blazor omits boolean attributes when false and emits an empty attribute value when true;
/// ARIA boolean state attributes (e.g. aria-expanded, aria-pressed, aria-selected) require
/// explicit literal "true" or "false" tokens per WCAG 2.2 SC 4.1.2 (Technique G108).
/// </summary>
public static class AriaHelpers
{
    public static string Bool(bool value) => value ? "true" : "false";
}
