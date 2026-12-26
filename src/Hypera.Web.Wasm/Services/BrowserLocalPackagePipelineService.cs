using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.VirtualFs;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Browser-local <see cref="IPackagePipelineService"/> supporting instant prebuilt <c>.hep</c> import
/// as well as full in-browser strict <see cref="ErbProjectCompiler"/> compilation and <c>.hep</c> v2
/// packaging from uploaded or picked <c>.zip</c> archives, stored offline in IndexedDB.
/// </summary>
public sealed class BrowserLocalPackagePipelineService(
    BrowserLocalStateStore stateStore,
    BrowserStorageBridge bridge,
    ISoftLimitApprovalStore softLimitStore) : IPackagePipelineService
{
    public async Task<GameLanguageSubmission> SubmitZipPackageAsync(
        PackageUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ZipArchiveStream);

        using var ms = new MemoryStream();
        await request.ZipArchiveStream.CopyToAsync(ms, cancellationToken);
        byte[] zipBytes = ms.ToArray();

        return await ImportAndCompileBytesAsync(
            versionId: request.VersionId,
            languageCode: request.LanguageCode,
            uploadedByUserId: request.UploadedByUserId,
            fileBytes: zipBytes,
            isHep: false,
            forceRecompile: true,
            allowSourceDownload: request.AllowSourceDownload,
            compilerOptions: request.CompilerOptions,
            cancellationToken: cancellationToken);
    }

    public async Task<GameLanguageSubmission> SubmitLocalFileAsync(
        LocalPackageFileImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FilePath))
        {
            throw new ArgumentException("Staged package key cannot be empty.", nameof(request));
        }

        byte[]? bytes = await bridge.GetPackageBytesAsync(request.FilePath, cancellationToken);
        if (bytes is null || bytes.Length == 0)
        {
            throw new FileNotFoundException($"Staged browser package '{request.FilePath}' was not found.", request.FilePath);
        }

        bool isHep = LooksLikeHep(bytes) || request.FilePath.EndsWith(".hep", StringComparison.OrdinalIgnoreCase);
        try
        {
            return await ImportAndCompileBytesAsync(
                versionId: request.VersionId,
                languageCode: request.LanguageCode,
                uploadedByUserId: request.UploadedByUserId,
                fileBytes: bytes,
                isHep: isHep,
                forceRecompile: request.ForceRecompile,
                allowSourceDownload: true,
                compilerOptions: request.CompilerOptions,
                cancellationToken: cancellationToken);
        }
        finally
        {
            if (request.FilePath.StartsWith("staged/", StringComparison.Ordinal))
            {
                await bridge.DeletePackageBytesAsync(request.FilePath, cancellationToken);
            }
        }
    }

    public Task<GameLanguageSubmission> SubmitLocalDirectoryAsync(
        LocalDirectoryImportRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Importing unpacked local directories is only available in desktop/native hosts. Please select a .hep or .zip file.");

    public async Task<GameLanguageSubmission> RecompileSubmissionAsync(
        Guid actorUserId,
        Guid submissionId,
        CompilerOptionsOverride? compilerOptions = null,
        CancellationToken cancellationToken = default)
    {
        SubmissionRecord source = await stateStore.ReadAsync(doc =>
            doc.Submissions.FirstOrDefault(s => s.Id == submissionId)
                ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found."),
            cancellationToken);

        string? pkgKey = !string.IsNullOrWhiteSpace(source.SourceZipStoragePath)
            ? source.SourceZipStoragePath
            : source.HepStoragePath;

        if (string.IsNullOrWhiteSpace(pkgKey))
        {
            throw new InvalidOperationException("This submission has no retained source archive or .hep package to recompile.");
        }

        byte[]? bytes = await bridge.GetPackageBytesAsync(pkgKey, cancellationToken);
        if (bytes is null || bytes.Length == 0)
        {
            throw new FileNotFoundException($"Package payload '{pkgKey}' is missing from IndexedDB.", pkgKey);
        }

        return await ImportAndCompileBytesAsync(
            versionId: source.VersionId,
            languageCode: source.LanguageCode,
            uploadedByUserId: actorUserId,
            fileBytes: bytes,
            isHep: LooksLikeHep(bytes),
            forceRecompile: true,
            allowSourceDownload: source.AllowSourceDownload,
            compilerOptions: compilerOptions,
            cancellationToken: cancellationToken);
    }

    public async Task<GameLanguageSubmission> WaitForCompilationAsync(
        Guid submissionId,
        CancellationToken cancellationToken = default)
    {
        GameLanguageSubmission? sub = await GetSubmissionAsync(submissionId, cancellationToken);
        return sub ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");
    }

    public Task<IReadOnlyList<GameLanguageSubmission>> ListSubmissionsForAppAsync(
        Guid appId,
        Guid? viewerUserId = null,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<IReadOnlyList<GameLanguageSubmission>>(doc =>
        {
            AppUser admin = BrowserLocalStateStore.CloneUser(doc.LocalAdmin);
            HashSet<Guid> verIds = doc.Versions.Where(v => v.AppId == appId).Select(v => v.Id).ToHashSet();
            return doc.Submissions
                .Where(s => verIds.Contains(s.VersionId))
                .OrderByDescending(s => s.CreatedAtUtc)
                .Select(s => BrowserLocalStateStore.HydrateSubmission(s, admin))
                .ToList();
        }, cancellationToken);

    public Task<GameLanguageSubmission?> GetSubmissionAsync(
        Guid submissionId,
        CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<GameLanguageSubmission?>(doc =>
        {
            SubmissionRecord? rec = doc.Submissions.FirstOrDefault(s => s.Id == submissionId);
            return rec is null ? null : BrowserLocalStateStore.HydrateSubmission(rec, BrowserLocalStateStore.CloneUser(doc.LocalAdmin));
        }, cancellationToken);

    public Task<IReadOnlyList<GameLanguageSubmission>> ListPendingReviewsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<GameLanguageSubmission>>([]);

    public async Task<GameLanguageSubmission> ApproveSubmissionAsync(
        Guid adminUserId,
        Guid submissionId,
        bool markBinariesTrusted = true,
        CancellationToken cancellationToken = default)
    {
        return await stateStore.MutateAsync(doc =>
        {
            SubmissionRecord sub = doc.Submissions.FirstOrDefault(s => s.Id == submissionId)
                ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");
            ActivateSubmissionLocked(doc, sub);
            return BrowserLocalStateStore.HydrateSubmission(sub, BrowserLocalStateStore.CloneUser(doc.LocalAdmin));
        }, cancellationToken);
    }

    public async Task<GameLanguageSubmission> RejectSubmissionAsync(
        Guid adminUserId,
        Guid submissionId,
        string rejectionReason,
        IReadOnlyCollection<Guid>? highRiskBinaryEntryIds = null,
        CancellationToken cancellationToken = default)
    {
        return await stateStore.MutateAsync(doc =>
        {
            SubmissionRecord sub = doc.Submissions.FirstOrDefault(s => s.Id == submissionId)
                ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found.");
            sub.Status = SubmissionStatus.Rejected;
            sub.IsActivePublished = false;
            sub.RejectionReason = rejectionReason;
            sub.ReviewedByUserId = adminUserId;
            sub.ReviewedAtUtc = DateTime.UtcNow;
            return BrowserLocalStateStore.HydrateSubmission(sub, BrowserLocalStateStore.CloneUser(doc.LocalAdmin));
        }, cancellationToken);
    }

    public async Task<Stream> OpenSourceZipStreamAsync(
        Guid requesterUserId,
        Guid submissionId,
        CancellationToken cancellationToken = default)
    {
        SubmissionRecord sub = await stateStore.ReadAsync(doc =>
            doc.Submissions.FirstOrDefault(s => s.Id == submissionId)
                ?? throw new KeyNotFoundException($"Submission '{submissionId}' was not found."),
            cancellationToken);

        string? key = sub.SourceZipStoragePath ?? sub.HepStoragePath;
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new FileNotFoundException("No downloadable archive is available for this submission.");
        }

        byte[]? bytes = await bridge.GetPackageBytesAsync(key, cancellationToken);
        if (bytes is null)
        {
            throw new FileNotFoundException($"Stored archive '{key}' was not found in IndexedDB.");
        }

        return new MemoryStream(bytes, writable: false);
    }

    private async Task<GameLanguageSubmission> ImportAndCompileBytesAsync(
        Guid versionId,
        string languageCode,
        Guid uploadedByUserId,
        byte[] fileBytes,
        bool isHep,
        bool forceRecompile,
        bool allowSourceDownload,
        CompilerOptionsOverride? compilerOptions,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageCode);
        string normalizedLang = languageCode.Trim();
        Guid submissionId = Guid.NewGuid();
        string? optionsJson = compilerOptions?.ToJson();
        bool includeDotDirs = compilerOptions?.IncludeDotDirectories ?? false;

        string? hepStoragePath = null;
        long hepByteSize = 0;
        string? sourceZipStoragePath = null;
        long sourceZipByteSize = 0;
        string? diagnosticsJson = null;
        SubmissionStatus finalStatus;

        try
        {
            if (isHep && !forceRecompile)
            {
                using var ms = new MemoryStream(fileBytes, writable: false);
                using var hepVfs = new HepArchiveVfs(ms, "import.hep", leaveOpen: true, options: softLimitStore.CreateHepReadOptions());
                ResourceLimitMessageFormatter.ValidatePrebuiltBytecodeHeader(hepVfs, HepPackageWriter.DefaultPrebuiltBytecodePath);

                bool hasBytecode = hepVfs.FileExists(HepPackageWriter.DefaultPrebuiltBytecodePath);
                if (hasBytecode)
                {
                    hepStoragePath = $"packages/{submissionId:N}.hep";
                    hepByteSize = await bridge.PutPackageBytesAsync(hepStoragePath, $"{submissionId:N}.hep", fileBytes, cancellationToken);
                    finalStatus = SubmissionStatus.Published;
                }
                else
                {
                    // Prebuilt bytecode missing inside .hep -> compile & repack into v2 .hep
                    (byte[] compiledHep, string? warnJson) = CompileVfsToHepV2(hepVfs, compilerOptions, includeDotDirs);
                    diagnosticsJson = warnJson;
                    hepStoragePath = $"packages/{submissionId:N}.hep";
                    hepByteSize = await bridge.PutPackageBytesAsync(hepStoragePath, $"{submissionId:N}.hep", compiledHep, cancellationToken);
                    finalStatus = SubmissionStatus.Published;
                }
            }
            else
            {
                if (!isHep)
                {
                    sourceZipStoragePath = $"sources/{submissionId:N}.zip";
                    sourceZipByteSize = await bridge.PutPackageBytesAsync(sourceZipStoragePath, $"{submissionId:N}.zip", fileBytes, cancellationToken);
                }

                using var ms = new MemoryStream(fileBytes, writable: false);
                using IVirtualFileSystem rawVfs = isHep
                    ? new HepArchiveVfs(ms, "recompile.hep", leaveOpen: true, options: softLimitStore.CreateHepReadOptions())
                    : new ZipArchiveVfs(ms, "upload.zip", leaveOpen: true, options: softLimitStore.CreateHepReadOptions());

                IVirtualFileSystem effectiveVfs = UnwrapSingleTopFolderIfNeeded(rawVfs, includeDotDirs);
                (byte[] compiledHep, string? warnJson) = CompileVfsToHepV2(effectiveVfs, compilerOptions, includeDotDirs);
                diagnosticsJson = warnJson;
                hepStoragePath = $"packages/{submissionId:N}.hep";
                hepByteSize = await bridge.PutPackageBytesAsync(hepStoragePath, $"{submissionId:N}.hep", compiledHep, cancellationToken);
                finalStatus = SubmissionStatus.Published;
            }
        }
        catch (EmueraCompileException compileEx)
        {
            diagnosticsJson = SubmissionDiagnosticsSerializer.Serialize(compileEx.Diagnostics);
            finalStatus = SubmissionStatus.CompileFailed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diagnosticsJson = SubmissionDiagnosticsSerializer.Serialize(
            [
                new Diagnostic("ERA0001", DiagnosticSeverity.Error, ex.Message, SourceSpan.SingleLine(0, 1)),
            ]);
            finalStatus = SubmissionStatus.CompileFailed;
        }

        return await stateStore.MutateAsync(doc =>
        {
            VersionRecord version = doc.Versions.FirstOrDefault(v => v.Id == versionId)
                ?? throw new KeyNotFoundException($"Version '{versionId}' was not found.");

            VariantRecord? variant = doc.Variants.FirstOrDefault(v =>
                v.VersionId == versionId &&
                string.Equals(v.LanguageCode, normalizedLang, StringComparison.OrdinalIgnoreCase));

            DateTime now = DateTime.UtcNow;
            if (variant is null)
            {
                variant = new VariantRecord
                {
                    Id = Guid.NewGuid(),
                    VersionId = versionId,
                    LanguageCode = normalizedLang,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                };
                doc.Variants.Add(variant);
            }

            var sub = new SubmissionRecord
            {
                Id = submissionId,
                VariantId = variant.Id,
                VersionId = versionId,
                LanguageCode = variant.LanguageCode,
                UploadedByUserId = uploadedByUserId == Guid.Empty ? doc.LocalAdmin.Id : uploadedByUserId,
                AllowSourceDownload = allowSourceDownload,
                Status = finalStatus,
                IsActivePublished = false,
                DiagnosticsJson = diagnosticsJson,
                CompilerOptionsJson = optionsJson,
                HepStoragePath = hepStoragePath,
                HepByteSize = hepByteSize,
                SourceZipStoragePath = sourceZipStoragePath,
                SourceZipByteSize = sourceZipByteSize,
                CreatedAtUtc = now,
            };

            doc.Submissions.Add(sub);
            if (finalStatus == SubmissionStatus.Published)
            {
                ActivateSubmissionLocked(doc, sub);
            }

            AppRecord? app = doc.Apps.FirstOrDefault(a => a.Id == version.AppId);
            if (app is not null)
            {
                app.UpdatedAtUtc = now;
            }

            return BrowserLocalStateStore.HydrateSubmission(sub, BrowserLocalStateStore.CloneUser(doc.LocalAdmin));
        }, cancellationToken);
    }

    private static (byte[] HepBytes, string? DiagnosticsJson) CompileVfsToHepV2(
        IVirtualFileSystem effectiveVfs,
        CompilerOptionsOverride? overrides,
        bool includeDotDirectories)
    {
        if (!effectiveVfs.EnumerateFiles(string.Empty, "*.erb", recursive: true)
                .Any(f => includeDotDirectories || !HepPackageWriter.HasDotDirectorySegment(f)))
        {
            throw new EmueraCompileException(
            [
                new Diagnostic("ERA0001", DiagnosticSeverity.Error, "No .ERB script files were found in the package.", SourceSpan.SingleLine(0, 1)),
            ]);
        }

        ConfigLoadResult config = ConfigLoader.Default.Load(effectiveVfs);
        CompilerOptions effectiveCompilerOptions = overrides is not null
            ? overrides.ApplyTo(config.CompilerOptions)
            : config.CompilerOptions;
        ConfigLoadResult effectiveConfig = ReferenceEquals(effectiveCompilerOptions, config.CompilerOptions)
            ? config
            : config with { CompilerOptions = effectiveCompilerOptions };

        GameData gameData = CsvGameDataLoader.Default.Load(effectiveVfs, effectiveCompilerOptions);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, effectiveCompilerOptions.IgnoreCase);
        var compiler = new ErbProjectCompiler(effectiveCompilerOptions, external, effectiveConfig, gameData);
        CompilationResult compilation = compiler.CompileProject(effectiveVfs, throwOnError: true);
        string? diagJson = compilation.Diagnostics.Any()
            ? SubmissionDiagnosticsSerializer.Serialize(compilation.Diagnostics)
            : null;

        byte[] prebuiltHeb = BytecodeSerializer.Serialize(
            compilation.Module,
            options: new BytecodeReadOptions
            {
                MaxDecodeParallelism = 1,
                SoftLimitApprovalCallback = static _ => true,
            },
            roundTripVerify: false);
        ReadOnlyMemory<byte>? prebuiltBytes = prebuiltHeb.Length > 0 ? new ReadOnlyMemory<byte>(prebuiltHeb) : null;

        using var outMs = new MemoryStream();
        HepPackageWriter.PackVfsV2(
            effectiveVfs,
            outMs,
            options: new HepWriteOptions
            {
                Compress = true,
                CompiledOnly = false,
                CompiledBytecodeModule = compilation.Module,
                CompilerOptions = effectiveCompilerOptions,
            },
            prebuiltBytecode: prebuiltBytes,
            includeDotDirectories: effectiveCompilerOptions.IncludeDotDirectories);

        return (outMs.ToArray(), diagJson);
    }

    private static void ActivateSubmissionLocked(BrowserStateDocument doc, SubmissionRecord sub)
    {
        DateTime now = DateTime.UtcNow;
        foreach (SubmissionRecord prev in doc.Submissions.Where(s => s.VariantId == sub.VariantId && s.Id != sub.Id && s.IsActivePublished))
        {
            prev.IsActivePublished = false;
            prev.Status = SubmissionStatus.Superseded;
        }

        sub.Status = SubmissionStatus.Published;
        sub.IsActivePublished = true;
        sub.PublishedAtUtc = now;

        VariantRecord? variant = doc.Variants.FirstOrDefault(v => v.Id == sub.VariantId);
        if (variant is not null)
        {
            variant.ActiveSubmissionId = sub.Id;
            variant.UpdatedAtUtc = now;
        }
    }

    private static bool LooksLikeHep(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == (byte)'H' && bytes[1] == (byte)'E' && bytes[2] == (byte)'P' && bytes[3] == (byte)'K';

    private static IVirtualFileSystem UnwrapSingleTopFolderIfNeeded(IVirtualFileSystem rootVfs, bool includeDotDirectories)
    {
        if (rootVfs.DirectoryExists("erb") || rootVfs.DirectoryExists("csv"))
        {
            return rootVfs;
        }

        string? singleTop = null;
        foreach (string file in rootVfs.EnumerateFiles(string.Empty, "*", recursive: true))
        {
            if (!includeDotDirectories && HepPackageWriter.HasDotDirectorySegment(file))
            {
                continue;
            }

            int slash = file.IndexOf('/');
            if (slash <= 0)
            {
                return rootVfs;
            }

            string top = file[..slash];
            if (singleTop is null)
            {
                singleTop = top;
            }
            else if (!string.Equals(singleTop, top, StringComparison.OrdinalIgnoreCase))
            {
                return rootVfs;
            }
        }

        if (!string.IsNullOrEmpty(singleTop) &&
            (rootVfs.DirectoryExists($"{singleTop}/erb") || rootVfs.DirectoryExists($"{singleTop}/csv")))
        {
            return new SubdirectoryVirtualFileSystem(rootVfs, singleTop);
        }

        return rootVfs;
    }

    private sealed class SubdirectoryVirtualFileSystem : IVirtualFileSystem
    {
        private readonly IVirtualFileSystem _inner;
        private readonly string _prefix;
        private readonly string _prefixWithSlash;

        public SubdirectoryVirtualFileSystem(IVirtualFileSystem inner, string subRoot)
        {
            _inner = inner;
            _prefix = VfsPathNormalizer.Normalize(subRoot);
            _prefixWithSlash = _prefix + "/";
            RootDescription = $"{inner.RootDescription}/{_prefix}";
        }

        public string RootDescription { get; }

        public bool FileExists(string virtualPath)
        {
            string norm = VfsPathNormalizer.Normalize(virtualPath);
            return norm.Length > 0 && _inner.FileExists(_prefixWithSlash + norm);
        }

        public bool DirectoryExists(string virtualPath)
        {
            string norm = VfsPathNormalizer.Normalize(virtualPath);
            return norm.Length == 0 ? _inner.DirectoryExists(_prefix) : _inner.DirectoryExists(_prefixWithSlash + norm);
        }

        public Stream OpenRead(string virtualPath) => _inner.OpenRead(ToInnerPath(virtualPath));

        public byte[] ReadAllBytes(string virtualPath) => _inner.ReadAllBytes(ToInnerPath(virtualPath));

        public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null) =>
            _inner.ReadAllText(ToInnerPath(virtualPath), overrideEncoding);

        public IEnumerable<string> EnumerateFiles(
            string directoryVirtualPath = "",
            string searchPattern = "*",
            bool recursive = true)
        {
            string normDir = VfsPathNormalizer.Normalize(directoryVirtualPath);
            string innerDir = normDir.Length == 0 ? _prefix : _prefixWithSlash + normDir;

            foreach (string innerFile in _inner.EnumerateFiles(innerDir, searchPattern, recursive))
            {
                if (innerFile.StartsWith(_prefixWithSlash, StringComparison.OrdinalIgnoreCase))
                {
                    yield return innerFile[_prefixWithSlash.Length..];
                }
            }
        }

        public void Dispose()
        {
        }

        private string ToInnerPath(string virtualPath)
        {
            string norm = VfsPathNormalizer.Normalize(virtualPath);
            if (norm.Length == 0)
            {
                throw new FileNotFoundException("Empty virtual file path.");
            }

            return _prefixWithSlash + norm;
        }
    }
}
