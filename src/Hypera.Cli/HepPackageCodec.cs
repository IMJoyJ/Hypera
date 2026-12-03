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
        bool compiledOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputHepPath);

        ReadOnlyMemory<byte>? prebuiltBytes = prebuiltModule is not null
            ? BytecodeSerializer.Serialize(prebuiltModule)
            : null;

        HepWriteOptions writeOptions = new()
        {
            Compress = compress,
            CompiledOnly = compiledOnly,
            CompiledBytecodeModule = prebuiltModule,
        };

        return HepPackageWriter.PackDirectoryV2(
            sourceDirectory,
            outputHepPath,
            options: writeOptions,
            prebuiltBytecode: prebuiltBytes,
            prebuiltBytecodeVirtualPath: EmbeddedModuleVirtualPath,
            includeFileFilter: includeFileFilter,
            includeDotDirectories: includeDotDirectories).ToSummaryHeader();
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
