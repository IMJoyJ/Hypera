using System.Runtime.CompilerServices;
using Hypera.Input.Localization;
using Hypera.Localization;

namespace Hypera.Web.UI.Localization;

/// <summary>
/// Registers embedded <c>Hypera.Web.UI</c> and <c>Hypera.Input</c> trilingual locale packs
/// into a <see cref="HyperaLocalizer"/> instance idempotently.
/// </summary>
public static class WebUiLocales
{
    private const string ResourceMarker = ".Locales.";

    private static readonly Lock s_sync = new();
    private static readonly ConditionalWeakTable<HyperaLocalizer, object> s_registered = new();
    private static readonly object s_marker = new();

    /// <summary>
    /// Merges embedded <c>Hypera.Input</c> (<c>settings.input.*</c>) and <c>Hypera.Web.UI</c>
    /// built-in locale resources into <paramref name="localizer"/> at most once per instance.
    /// External directory overlays continue to take precedence.
    /// </summary>
    public static void RegisterInto(HyperaLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);

        InputLocales.RegisterInto(localizer);

        lock (s_sync)
        {
            if (s_registered.TryGetValue(localizer, out _))
            {
                return;
            }

            localizer.MergeBuiltInResources(typeof(WebUiLocales).Assembly, ResourceMarker);
            s_registered.Add(localizer, s_marker);
        }
    }
}
