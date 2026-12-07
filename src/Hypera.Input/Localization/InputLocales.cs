using System.Runtime.CompilerServices;
using Hypera.Localization;

namespace Hypera.Input.Localization;

/// <summary>
/// Registers embedded <c>settings.input.*</c> trilingual locale packs shipped with <c>Hypera.Input</c>
/// into a <see cref="HyperaLocalizer"/> instance idempotently without reflection.
/// </summary>
public static class InputLocales
{
    private const string ResourceMarker = ".Locales.";

    private static readonly Lock s_sync = new();
    private static readonly ConditionalWeakTable<HyperaLocalizer, object> s_registered = new();
    private static readonly object s_marker = new();

    /// <summary>
    /// Merges the embedded <c>Hypera.Input</c> built-in locale resources into <paramref name="localizer"/>
    /// at most once per instance. External directory overlays continue to take precedence.
    /// </summary>
    public static void RegisterInto(HyperaLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);

        lock (s_sync)
        {
            if (s_registered.TryGetValue(localizer, out _))
            {
                return;
            }

            localizer.MergeBuiltInResources(typeof(InputLocales).Assembly, ResourceMarker);
            s_registered.Add(localizer, s_marker);
        }
    }
}
