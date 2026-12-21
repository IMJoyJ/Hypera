using System.Globalization;
using System.IO.Compression;
using Hypera.Platform.Services;
using Hypera.VirtualFs;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Browser IndexedDB-backed <see cref="IUserSaveService"/> storing per-app save files across
/// all versions and language variants of a game with full ZIP export/import support.
/// </summary>
public sealed class BrowserLocalUserSaveService(BrowserStorageBridge bridge) : IUserSaveService
{
    public WritableSaveDirectory GetOrCreateSaveDirectory(
        Guid userId,
        Guid appId,
        IEnumerable<string>? validTextExtensions = null) =>
        throw new NotSupportedException(
            "Direct POSIX WritableSaveDirectory is unavailable in browser WebAssembly; sessions use InMemoryWritableStorage synced with IndexedDB.");

    public async Task<IReadOnlyList<UserSaveFileEntry>> ListSaveFilesAsync(
        Guid userId,
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        JsSaveFileInfoDto[] rows = await bridge.ListSaveFilesAsync(appId, cancellationToken);
        return rows
            .OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(static r => new UserSaveFileEntry(
                RelativePath: r.RelativePath,
                ByteSize: r.ByteSize,
                LastModifiedUtc: ParseUtc(r.LastModifiedUtc)))
            .ToList();
    }

    public async Task<UserSaveFileEntry> ImportSaveFileAsync(
        Guid userId,
        Guid appId,
        string relativePath,
        Stream contentStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contentStream);
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
        using var ms = new MemoryStream();
        await contentStream.CopyToAsync(ms, cancellationToken);
        JsSaveFileInfoDto saved = await bridge.PutSaveFileBytesAsync(appId, normalized, ms.ToArray(), cancellationToken);
        return new UserSaveFileEntry(saved.RelativePath, saved.ByteSize, ParseUtc(saved.LastModifiedUtc));
    }

    public async Task<Stream> OpenSaveFileStreamAsync(
        Guid userId,
        Guid appId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
        byte[]? bytes = await bridge.GetSaveFileBytesAsync(appId, normalized, cancellationToken);
        if (bytes is null)
        {
            throw new FileNotFoundException($"Save file '{normalized}' was not found.", normalized);
        }

        return new MemoryStream(bytes, writable: false);
    }

    public async Task ExportSavesZipAsync(
        Guid userId,
        Guid appId,
        Stream destinationZipStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destinationZipStream);
        JsSaveFileInfoDto[] files = await bridge.ListSaveFilesAsync(appId, cancellationToken);

        using var archive = new ZipArchive(destinationZipStream, ZipArchiveMode.Create, leaveOpen: true);
        foreach (JsSaveFileInfoDto file in files)
        {
            byte[]? bytes = await bridge.GetSaveFileBytesAsync(appId, file.RelativePath, cancellationToken);
            if (bytes is null)
            {
                continue;
            }

            ZipArchiveEntry entry = archive.CreateEntry(file.RelativePath, CompressionLevel.Optimal);
            await using Stream entryStream = entry.Open();
            await entryStream.WriteAsync(bytes, cancellationToken);
        }
    }

    public async Task ImportSavesZipAsync(
        Guid userId,
        Guid appId,
        Stream sourceZipStream,
        bool replaceExisting = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceZipStream);
        using var ms = new MemoryStream();
        await sourceZipStream.CopyToAsync(ms, cancellationToken);
        ms.Position = 0;

        if (replaceExisting)
        {
            await bridge.ClearAppSavesAsync(appId, cancellationToken);
        }

        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/'))
            {
                continue;
            }

            string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(entry.FullName);
            using var entryBuf = new MemoryStream();
            await using Stream src = entry.Open();
            await src.CopyToAsync(entryBuf, cancellationToken);
            await bridge.PutSaveFileBytesAsync(appId, normalized, entryBuf.ToArray(), cancellationToken);
        }
    }

    public Task DeleteSaveFileAsync(
        Guid userId,
        Guid appId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        string normalized = WritableUserStoragePaths.NormalizeConfinedRelativePath(relativePath);
        return bridge.DeleteSaveFileAsync(appId, normalized, cancellationToken);
    }

    public Task ClearAllSavesAsync(Guid userId, Guid appId, CancellationToken cancellationToken = default) =>
        bridge.ClearAppSavesAsync(appId, cancellationToken);

    private static DateTime ParseUtc(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text) &&
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed))
        {
            return parsed;
        }

        return DateTime.UtcNow;
    }
}
