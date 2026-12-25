using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Hypera.Rendering;

namespace Hypera.Wasm.Interop;

/// <summary>
/// Browser Dedicated Worker <see cref="IGlyphRasterizer"/> backed by synchronous <c>OffscreenCanvas</c> 2D
/// text rendering in <c>hypera-worker.js</c>, filling in characters missing from embedded/game fonts
/// using the user's browser/OS font stack without blocking or crossing to the UI thread.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserCanvasGlyphRasterizer : IGlyphRasterizer
{
    public static BrowserCanvasGlyphRasterizer Instance { get; } = new();

    private BrowserCanvasGlyphRasterizer()
    {
    }

    public GlyphMask? Rasterize(GlyphRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Cells.Length == 0 || run.Offsets.Length < run.Cells.Length + 1 || run.FontSize <= 0f)
        {
            return null;
        }

        string joinedCells = string.Join('\0', run.Cells);
        double[] offsets = new double[run.Offsets.Length];
        for (int i = 0; i < run.Offsets.Length; i++)
        {
            offsets[i] = run.Offsets[i];
        }

        byte[]? packed = RasterizeGlyphRun(
            joinedCells,
            offsets,
            run.FontFamily ?? string.Empty,
            run.FontSize,
            (int)run.Style,
            run.OutlineWidth);

        if (packed is null || packed.Length < 16)
        {
            return null;
        }

        ReadOnlySpan<byte> span = packed;
        int width = BinaryPrimitives.ReadInt32LittleEndian(span[0..4]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(span[4..8]);
        int originX = BinaryPrimitives.ReadInt32LittleEndian(span[8..12]);
        int originY = BinaryPrimitives.ReadInt32LittleEndian(span[12..16]);

        long expectedAlpha = (long)width * height;
        if (width <= 0 || height <= 0 || expectedAlpha <= 0 || packed.Length - 16 < expectedAlpha)
        {
            return null;
        }

        byte[] alpha = new byte[expectedAlpha];
        Buffer.BlockCopy(packed, 16, alpha, 0, (int)expectedAlpha);
        return new GlyphMask(width, height, originX, originY, alpha);
    }

    [JSImport("globalThis.__hyperaRasterizeGlyphRun")]
    private static partial byte[]? RasterizeGlyphRun(
        string cellsJoined,
        double[] offsets,
        string fontFamily,
        double fontSize,
        int styleFlags,
        double outlineWidth);
}
