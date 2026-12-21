using Hypera.Web.UI.Services;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Browser-backed <see cref="ILocalFilePickerService"/> that opens a native <c>&lt;input type="file" accept=".hep,.zip"&gt;</c>,
/// streams the chosen file directly into IndexedDB staging, and returns a <see cref="PickedLocalFile"/> token
/// consumed by <see cref="BrowserLocalPackagePipelineService.SubmitLocalFileAsync"/>.
/// </summary>
public sealed class BrowserLocalFilePickerService(BrowserStorageBridge bridge) : ILocalFilePickerService
{
    public bool SupportsLocalFilePick => true;

    public bool SupportsLocalFolderPick => false;

    public async Task<PickedLocalFile?> PickPackageFileAsync(CancellationToken cancellationToken = default)
    {
        JsPickedFileDto? picked = await bridge.PickLocalPackageFileAsync(cancellationToken);
        if (picked is null || string.IsNullOrWhiteSpace(picked.FullPath))
        {
            return null;
        }

        return new PickedLocalFile(picked.FullPath, picked.FileName, picked.ByteSize);
    }

    public Task<string?> PickGameFolderAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}
