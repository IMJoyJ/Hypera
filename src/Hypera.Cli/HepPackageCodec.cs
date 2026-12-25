using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.VirtualFs;

namespace Hypera.Cli;

/// <summary>
/// Thin CLI facade over <see cref="HepPackageWriter"/> and <see cref="HepArchiveVfs"/>
/// ensuring 100% binary-identical <c>.hep</c> packages with <c>Hypera.Core</c>.
/// </summary>
public static class HepPackageCodec
{
    public const string EmbeddedModuleVirtualPath = HepPackageWriter.DefaultPrebuiltBytecodePath;

    public static ArchivePackageHeader PackDirectory(
        string sourceDirectory,
        string outputHepPath,
        bool compress = true,
        BytecodeModule? prebuiltModule = null,
        Func<string, bool>? includeFileFilter = null,
        bool includeDotDirectories = false,
        bool compiledOnly = false) =>
        PackDirectory(
            sourceDirectory,
            outputHepPath,
            out _,
            compress,
            prebuiltModule,
            includeFileFilter,
            includeDotDirectories,
            compiledOnly);

    public static ArchivePackageHeader PackDirectory(
        string sourceDirectory,
        string outputHepPath,
        out long prebuiltBytecodeUncompressedBytes,
        bool compress = true,
        BytecodeModule? prebuiltModule = null,
        Func<string, bool>? includeFileFilter = null,
        bool includeDotDirectories = false,
        bool compiledOnly = false,
        IReadOnlyList<(string VirtualPath, byte[] Data)>? extraEntries = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputHepPath);

        ReadOnlyMemory<byte>? prebuiltBytes = null;
        prebuiltBytecodeUncompressedBytes = 0L;
        if (prebuiltModule is not null)
        {
            byte[] raw = BytecodeSerializer.Serialize(
                prebuiltModule,
                options: new BytecodeReadOptions { SoftLimitApprovalCallback = static _ => true });
            if (raw.Length > 0)
            {
                prebuiltBytes = raw;
                prebuiltBytecodeUncompressedBytes = raw.LongLength;
            }
        }

        HepWriteOptions writeOptions = new()
        {
            Compress = compress,
            CompiledOnly = compiledOnly,
            CompiledBytecodeModule = prebuiltBytes.HasValue ? prebuiltModule : null,
            CompilerOptions = prebuiltBytes.HasValue ? prebuiltModule?.CompilerOptions : null,
        };

        return HepPackageWriter.PackDirectoryV2(
            sourceDirectory,
            outputHepPath,
            options: writeOptions,
            prebuiltBytecode: prebuiltBytes,
            prebuiltBytecodeVirtualPath: EmbeddedModuleVirtualPath,
            includeFileFilter: includeFileFilter,
            includeDotDirectories: includeDotDirectories,
            extraEntries: extraEntries).ToSummaryHeader();
    }

    public static void WriteArchive(
        Stream destination,
        IReadOnlyList<(string VirtualPath, byte[] RawBytes)> entries,
        bool compress = true,
        bool includesPrebuiltBytecode = false)
    {
        HepPackageWriter.PackEntries(
            entries,
            destination,
            compress: compress,
            includesPrebuiltBytecode: includesPrebuiltBytecode);
    }

    public static HepArchiveVfs OpenArchiveFile(string hepFilePath) => new(hepFilePath);

    public static HepArchiveVfs OpenArchiveStream(Stream stream, string rootDescription, bool leaveOpen = false) =>
        new(stream, rootDescription, leaveOpen);
}
