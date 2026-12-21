using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Hypera.Wasm.Interop;

/// <summary>
/// Synchronous JS host callbacks registered inside the Dedicated Web Worker to serve bounded random-access
/// reads from OPFS (<c>FileSystemSyncAccessHandle</c>) or <c>File</c>/<c>Blob</c> (<c>FileReaderSync</c>)
/// straight into <see cref="Hypera.Wasm.IO.PagedReadOnlyStream"/> cache pages.
/// </summary>
[SupportedOSPlatform("browser")]
internal static partial class HostChunkBridge
{
    [JSImport("globalThis.__hyperaReadChunk")]
    internal static partial int ReadChunk(
        int handleId,
        double offset,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> destination);

    [JSImport("globalThis.__hyperaCloseChunkHandle")]
    internal static partial void CloseChunkHandle(int handleId);
}
