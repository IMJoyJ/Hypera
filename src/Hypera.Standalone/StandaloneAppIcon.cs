using System.Drawing;
using System.Reflection;

namespace Hypera.Standalone;

/// <summary>
/// Loads the embedded Hypera application icon safely under both regular and single-file publishes.
/// </summary>
internal static class StandaloneAppIcon
{
    private const string ResourceName = "Hypera.Standalone.hypera.ico";

    public static Icon? TryLoadDefault()
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            return stream is not null ? new Icon(stream) : null;
        }
        catch
        {
            return null;
        }
    }
}
