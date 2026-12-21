using Microsoft.JSInterop;

namespace Hypera.Web.Wasm.Storage;

/// <summary>
/// Typed JSInterop bridge over <c>wwwroot/hyperaWasmStorage.js</c> providing offline IndexedDB storage
/// for metadata, game packages, user saves, save state slots, and native browser file picking.
/// </summary>
public sealed class BrowserStorageBridge : IAsyncDisposable
{
    private const string ModulePath = "./hyperaWasmStorage.js";

    private readonly IJSRuntime _js;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IJSObjectReference? _module;
    private bool _disposed;

    public BrowserStorageBridge(IJSRuntime js)
    {
        _js = js;
    }

    public async Task<string?> KvGetAsync(string key, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<string?>("kvGet", cancellationToken, key);
    }

    public async Task KvSetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        await mod.InvokeVoidAsync("kvSet", cancellationToken, key, value);
    }

    public async Task KvDeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        await mod.InvokeVoidAsync("kvDelete", cancellationToken, key);
    }

    public async Task<long> PutPackageBytesAsync(string key, string fileName, byte[] bytes, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<long>("putPackageBytes", cancellationToken, key, fileName, bytes);
    }

    public async Task<byte[]?> GetPackageBytesAsync(string key, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<byte[]?>("getPackageBytes", cancellationToken, key);
    }

    public async Task DeletePackageBytesAsync(string key, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        await mod.InvokeVoidAsync("deletePackageBytes", cancellationToken, key);
    }

    public async Task<JsPickedFileDto?> PickLocalPackageFileAsync(CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<JsPickedFileDto?>("pickLocalPackageFile", cancellationToken);
    }

    public async Task<JsSaveFileInfoDto[]> ListSaveFilesAsync(Guid appId, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<JsSaveFileInfoDto[]>("listSaveFiles", cancellationToken, appId.ToString("D")) ?? [];
    }

    public async Task<byte[]?> GetSaveFileBytesAsync(Guid appId, string relativePath, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<byte[]?>("getSaveFileBytes", cancellationToken, appId.ToString("D"), relativePath);
    }

    public async Task<JsSaveFileInfoDto> PutSaveFileBytesAsync(Guid appId, string relativePath, byte[] bytes, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<JsSaveFileInfoDto>("putSaveFileBytes", cancellationToken, appId.ToString("D"), relativePath, bytes);
    }

    public async Task DeleteSaveFileAsync(Guid appId, string relativePath, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        await mod.InvokeVoidAsync("deleteSaveFile", cancellationToken, appId.ToString("D"), relativePath);
    }

    public async Task ClearAppSavesAsync(Guid appId, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        await mod.InvokeVoidAsync("clearAppSaves", cancellationToken, appId.ToString("D"));
    }

    public async Task<JsSaveStateSlotDto[]> ListSaveStateSlotsAsync(Guid userId, Guid appId, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<JsSaveStateSlotDto[]>(
            "listSaveStateSlots",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D")) ?? [];
    }

    public async Task PutSaveStateSlotAsync(
        Guid userId,
        Guid appId,
        int slotIndex,
        byte[] hssBytes,
        JsSaveStateSlotMetaDto meta,
        CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        await mod.InvokeVoidAsync(
            "putSaveStateSlot",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D"),
            slotIndex,
            hssBytes,
            meta);
    }

    public async Task<byte[]?> GetSaveStateSlotBytesAsync(Guid userId, Guid appId, int slotIndex, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<byte[]?>(
            "getSaveStateSlotBytes",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D"),
            slotIndex);
    }

    public async Task<bool> DeleteSaveStateSlotAsync(Guid userId, Guid appId, int slotIndex, CancellationToken cancellationToken = default)
    {
        IJSObjectReference mod = await GetModuleAsync(cancellationToken);
        return await mod.InvokeAsync<bool>(
            "deleteSaveStateSlot",
            cancellationToken,
            userId.ToString("D"),
            appId.ToString("D"),
            slotIndex);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_module is not null)
        {
            try
            {
                await _module.DisposeAsync();
            }
            catch
            {
                // Ignore teardown JS interop errors.
            }

            _module = null;
        }

        _gate.Dispose();
    }

    private async Task<IJSObjectReference> GetModuleAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_module is not null)
        {
            return _module;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _module ??= await _js.InvokeAsync<IJSObjectReference>("import", cancellationToken, ModulePath);
            return _module;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed class JsPickedFileDto
{
    public string FullPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long ByteSize { get; set; }
}

public sealed class JsSaveFileInfoDto
{
    public string RelativePath { get; set; } = string.Empty;
    public long ByteSize { get; set; }
    public string? LastModifiedUtc { get; set; }
}

public sealed class JsSaveStateSlotDto
{
    public int SlotIndex { get; set; }
    public bool Exists { get; set; }
    public string? SavedAtUtc { get; set; }
    public string? Summary { get; set; }
    public long StoredBytes { get; set; }
    public string? GameKey { get; set; }
    public string? ModuleFingerprint { get; set; }
}

public sealed class JsSaveStateSlotMetaDto
{
    public string SavedAtUtc { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string GameKey { get; set; } = string.Empty;
    public string ModuleFingerprint { get; set; } = string.Empty;
}
