using Hypera.Input.Models;
using Microsoft.JSInterop;

namespace Hypera.Web.UI.Services;

/// <summary>
/// Provides the active <see cref="HostPlatformPreset"/> so default keyboard shortcuts
/// (<c>F2/F4/F6/F7</c> in MAUI vs <c>Alt+Shift+S/L/[/]</c> in browsers) and browser-reserved key
/// validation warnings resolve accurately without cross-platform preference pollution.
/// </summary>
public interface IHostInputPlatformProvider
{
    HostPlatformPreset PlatformPreset { get; }
}

/// <summary>
/// Default <see cref="IHostInputPlatformProvider"/> reporting <see cref="HostPlatformPreset.Web"/>.
/// </summary>
public sealed class WebHostInputPlatformProvider : IHostInputPlatformProvider
{
    public HostPlatformPreset PlatformPreset => HostPlatformPreset.Web;
}

/// <summary>
/// Fixed-preset <see cref="IHostInputPlatformProvider"/> used by native hosts such as <c>Hypera.Maui</c>.
/// </summary>
public sealed class FixedHostInputPlatformProvider(HostPlatformPreset preset) : IHostInputPlatformProvider
{
    public HostPlatformPreset PlatformPreset { get; } = preset;
}

/// <summary>
/// Represents a local package file selected directly from the host filesystem (bypassing browser upload buffering).
/// </summary>
public sealed record PickedLocalFile(string FullPath, string FileName, long ByteSize);

/// <summary>
/// Platform abstraction for entering and exiting fullscreen mode.
/// Implemented natively in <c>Hypera.Maui</c> (WinUI 3 <c>AppWindow</c> / Android immersive insets)
/// and via the browser Fullscreen API in <c>Hypera.Server</c>.
/// </summary>
public interface IHostWindowService
{
    bool IsFullscreen { get; }

    event Action<bool>? FullscreenChanged;

    Task<bool> SetFullscreenAsync(bool fullscreen);

    Task<bool> ToggleFullscreenAsync();
}

/// <summary>
/// Platform abstraction for native local file and folder pickers.
/// Enabled in <c>Hypera.Maui</c> so single-user desktop/mobile clients can import large <c>.zip</c>,
/// <c>.hep</c>, or unpacked game folders directly from disk without WebView stream limits.
/// </summary>
public interface ILocalFilePickerService
{
    bool SupportsLocalFilePick { get; }

    bool SupportsLocalFolderPick { get; }

    Task<PickedLocalFile?> PickPackageFileAsync(CancellationToken cancellationToken = default);

    Task<string?> PickGameFolderAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Default browser-based fullscreen implementation used by <c>Hypera.Server</c>.
/// </summary>
public sealed class BrowserHostWindowService : IHostWindowService
{
    private readonly IJSRuntime _js;

    public BrowserHostWindowService(IJSRuntime js)
    {
        _js = js;
    }

    public bool IsFullscreen { get; private set; }

    public event Action<bool>? FullscreenChanged;

    public async Task<bool> SetFullscreenAsync(bool fullscreen)
    {
        try
        {
            bool actual = await _js.InvokeAsync<bool>("hyperaPlayer.setDocumentFullscreen", fullscreen);
            UpdateState(actual);
            return actual;
        }
        catch
        {
            // Fall back to CSS-only immersive fullscreen when browser API is blocked or unsupported.
            UpdateState(fullscreen);
            return fullscreen;
        }
    }

    public Task<bool> ToggleFullscreenAsync() => SetFullscreenAsync(!IsFullscreen);

    public void SyncFromBrowser(bool isFullscreen) => UpdateState(isFullscreen);

    private void UpdateState(bool value)
    {
        if (IsFullscreen == value)
        {
            return;
        }

        IsFullscreen = value;
        FullscreenChanged?.Invoke(value);
    }
}

/// <summary>
/// No-op fallback picker used in remote browser (<c>Hypera.Server</c>) sessions where uploads go through <c>MudFileUpload</c>.
/// </summary>
public sealed class NoOpLocalFilePickerService : ILocalFilePickerService
{
    public bool SupportsLocalFilePick => false;

    public bool SupportsLocalFolderPick => false;

    public Task<PickedLocalFile?> PickPackageFileAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<PickedLocalFile?>(null);

    public Task<string?> PickGameFolderAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// Advertises whether the host supports client-side browser WebAssembly execution of server-hosted
/// <c>.hep</c> packages (streaming via HTTP <c>Range</c> + cloud save sync) so <c>Hypera.Web.UI</c>
/// can surface seamless WASM launch actions without coupling to server internals.
/// </summary>
public interface IClientWasmPlayCapability
{
    bool IsAvailable { get; }

    bool PreferClientWasmByDefault { get; }

    string BuildClientPlayUrl(Guid appId, Guid? versionId = null, string? languageCode = null);
}

/// <summary>
/// Default <see cref="IClientWasmPlayCapability"/> used by hosts that already execute locally
/// (<c>Hypera.Maui</c>, <c>Hypera.Web.Wasm</c>) or servers without a hosted WASM runtime bundle.
/// </summary>
public sealed class DisabledClientWasmPlayCapability : IClientWasmPlayCapability
{
    public bool IsAvailable => false;

    public bool PreferClientWasmByDefault => false;

    public string BuildClientPlayUrl(Guid appId, Guid? versionId = null, string? languageCode = null) =>
        $"/play/{appId}";
}
