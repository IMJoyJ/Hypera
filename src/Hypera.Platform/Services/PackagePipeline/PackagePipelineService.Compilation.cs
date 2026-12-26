using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.VirtualFs;
using Microsoft.EntityFrameworkCore;

namespace Hypera.Platform.Services;

public sealed partial class PackagePipelineService
{
    private async Task RunCompileWorkerLoopAsync(CancellationToken shutdownToken)
    {
        try
        {
            await foreach (Guid submissionId in _compileChannel.Reader.ReadAllAsync(shutdownToken).ConfigureAwait(false))
            {
                await ExecuteSingleCompilationJobAsync(submissionId, shutdownToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    private async Task ExecuteSingleCompilationJobAsync(Guid submissionId, CancellationToken cancellationToken)
    {
        string? sourceRelPath = null;
        string? localSourcePath = null;
        string? compilerOptionsJson = null;
        Guid uploaderId = Guid.Empty;
        UserRole uploaderRole = UserRole.User;
        bool isSingleUserLocal = _hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin;

        try
        {
            await using (HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                var meta = await db.GameLanguageSubmissions
                    .AsNoTracking()
                    .Where(s => s.Id == submissionId)
                    .Select(s => new
                    {
                        s.SourceZipStoragePath,
                        s.LocalSourcePath,
                        s.CompilerOptionsJson,
                        s.UploadedByUserId,
                        UploaderRole = s.UploadedByUser != null ? s.UploadedByUser.Role : UserRole.User,
                    })
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (meta is null)
                {
                    return;
                }

                sourceRelPath = meta.SourceZipStoragePath;
                localSourcePath = meta.LocalSourcePath;
                compilerOptionsJson = meta.CompilerOptionsJson;
                uploaderId = meta.UploadedByUserId;
                uploaderRole = meta.UploaderRole;
            }

            string? sourceFullPath = !string.IsNullOrWhiteSpace(sourceRelPath)
                ? ResolveStoragePath(sourceRelPath)
                : null;
            string hepRelPath = $"packages/{submissionId:N}.hep";
            string hepFullPath = ResolveStoragePath(hepRelPath);
            long hepByteSize;
            string? successDiagnosticsJson = null;

            try
            {
                CompilerOptionsOverride? overrides = CompilerOptionsOverride.FromJson(compilerOptionsJson);
                bool includeDotDirectories = overrides?.IncludeDotDirectories ?? false;

                using (IVirtualFileSystem rawVfs = OpenCompilationSourceVfs(sourceFullPath, localSourcePath, includeDotDirectories))
                {
                    IVirtualFileSystem effectiveVfs = UnwrapSingleTopFolderIfNeeded(rawVfs, includeDotDirectories);

                    if (!effectiveVfs.EnumerateFiles(string.Empty, "*.erb", recursive: true)
                            .Any(f => includeDotDirectories || !HepPackageWriter.HasDotDirectorySegment(f)))
                    {
                        throw new EmueraCompileException(
                        [
                            new Diagnostic(
                                "ERA0001",
                                DiagnosticSeverity.Error,
                                "No .ERB script files were found in the uploaded package.",
                                SourceSpan.SingleLine(0, 1)),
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
                    if (compilation.Diagnostics.Any())
                    {
                        successDiagnosticsJson = SubmissionDiagnosticsSerializer.Serialize(compilation.Diagnostics);
                    }

                    byte[] prebuiltHeb = BytecodeSerializer.Serialize(
                        compilation.Module,
                        options: new BytecodeReadOptions
                        {
                            SoftLimitApprovalCallback = isSingleUserLocal ? static _ => true : null,
                        });
                    ReadOnlyMemory<byte>? prebuiltBytes = prebuiltHeb.Length > 0 ? new ReadOnlyMemory<byte>(prebuiltHeb) : null;
                    Directory.CreateDirectory(_hostOptions.GetPackagesDirectory());

                    using var hepStream = new FileStream(hepFullPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                    HepPackageWriter.PackVfsV2(
                        effectiveVfs,
                        hepStream,
                        options: new HepWriteOptions
                        {
                            Compress = true,
                            CompiledOnly = false,
                            CompiledBytecodeModule = compilation.Module,
                            CompilerOptions = effectiveCompilerOptions,
                        },
                        prebuiltBytecode: prebuiltBytes,
                        includeDotDirectories: effectiveCompilerOptions.IncludeDotDirectories);
                    hepByteSize = hepStream.Length;
                }

                // Compilation & .hep packaging succeeded!
                // In SingleUserLocalAdmin mode, bypass all review & binary reputation ledger steps completely.
                bool autoApprove = isSingleUserLocal || uploaderRole == UserRole.Admin;

                await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                    await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                    GameLanguageSubmission submission = await db.GameLanguageSubmissions
                        .Include(s => s.BinaryEntries)
                        .FirstAsync(s => s.Id == submissionId, cancellationToken)
                        .ConfigureAwait(false);

                    submission.HepStoragePath = hepRelPath;
                    submission.HepByteSize = hepByteSize;
                    submission.DiagnosticsJson = successDiagnosticsJson;

                    if (autoApprove)
                    {
                        await ActivateSubmissionInTransactionAsync(
                            db,
                            submission,
                            reviewerId: isSingleUserLocal ? null : uploaderId,
                            markBinariesTrusted: !isSingleUserLocal,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        submission.Status = SubmissionStatus.PendingReview;
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    }

                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _publishGate.Release();
                }
            }
            catch (EmueraCompileException compileEx)
            {
                TryDeleteFileQuietly(hepFullPath);
                if (!isSingleUserLocal)
                {
                    await TryDeleteUnreferencedSourceZipAsync(submissionId, sourceRelPath, sourceFullPath).ConfigureAwait(false);
                }

                string diagJson = SubmissionDiagnosticsSerializer.Serialize(compileEx.Diagnostics);
                await PersistCompileFailureAsync(submissionId, diagJson, clearSourceZipPath: !isSingleUserLocal).ConfigureAwait(false);
            }
            catch (ResourceLimitExceededException limitEx)
            {
                TryDeleteFileQuietly(hepFullPath);
                if (!isSingleUserLocal)
                {
                    await TryDeleteUnreferencedSourceZipAsync(submissionId, sourceRelPath, sourceFullPath).ConfigureAwait(false);
                }

                var limitDiag = new Diagnostic(
                    "ERA0002",
                    DiagnosticSeverity.Error,
                    ResourceLimitMessageFormatter.FormatExceptionSummary(limitEx),
                    SourceSpan.SingleLine(0, 1));
                string diagJson = SubmissionDiagnosticsSerializer.Serialize([limitDiag]);
                await PersistCompileFailureAsync(submissionId, diagJson, clearSourceZipPath: !isSingleUserLocal).ConfigureAwait(false);
            }
            catch (InvalidDataException dataEx)
            {
                TryDeleteFileQuietly(hepFullPath);
                if (!isSingleUserLocal)
                {
                    await TryDeleteUnreferencedSourceZipAsync(submissionId, sourceRelPath, sourceFullPath).ConfigureAwait(false);
                }

                var dataDiag = new Diagnostic(
                    "ERA0003",
                    DiagnosticSeverity.Error,
                    ResourceLimitMessageFormatter.FormatInvalidDataMessage(dataEx),
                    SourceSpan.SingleLine(0, 1));
                string diagJson = SubmissionDiagnosticsSerializer.Serialize([dataDiag]);
                await PersistCompileFailureAsync(submissionId, diagJson, clearSourceZipPath: !isSingleUserLocal).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TryDeleteFileQuietly(hepFullPath);
                if (!isSingleUserLocal)
                {
                    await TryDeleteUnreferencedSourceZipAsync(submissionId, sourceRelPath, sourceFullPath).ConfigureAwait(false);
                }

                var fallbackDiag = new Diagnostic(
                    "ERA0000",
                    DiagnosticSeverity.Error,
                    ex.Message,
                    SourceSpan.SingleLine(0, 1));
                string diagJson = SubmissionDiagnosticsSerializer.Serialize([fallbackDiag]);
                await PersistCompileFailureAsync(submissionId, diagJson, clearSourceZipPath: !isSingleUserLocal).ConfigureAwait(false);
            }

            GameLanguageSubmission? completed = await GetSubmissionAsync(submissionId, CancellationToken.None).ConfigureAwait(false);
            if (completed is not null && _completionWaiters.TryRemove(submissionId, out TaskCompletionSource<GameLanguageSubmission>? tcs))
            {
                tcs.TrySetResult(completed);
            }
        }
        catch (Exception fatalEx)
        {
            if (_completionWaiters.TryRemove(submissionId, out TaskCompletionSource<GameLanguageSubmission>? tcs))
            {
                tcs.TrySetException(fatalEx);
            }
        }
    }

    private IVirtualFileSystem OpenCompilationSourceVfs(
        string? sourceZipFullPath,
        string? localSourcePath,
        bool includeDotDirectories = false)
    {
        if (!string.IsNullOrWhiteSpace(sourceZipFullPath) && File.Exists(sourceZipFullPath))
        {
            string rootDescription = !string.IsNullOrWhiteSpace(localSourcePath)
                ? Path.GetFullPath(localSourcePath)
                : Path.GetFullPath(sourceZipFullPath);
            var fs = new FileStream(sourceZipFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                return new ZipArchiveVfs(
                    fs,
                    rootDescription: rootDescription,
                    leaveOpen: false,
                    options: _softLimitApprovals.CreateHepReadOptions());
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        if (!string.IsNullOrWhiteSpace(localSourcePath))
        {
            if (Directory.Exists(localSourcePath))
            {
                return new PhysicalDirectoryVfs(localSourcePath, includeDotDirectories: includeDotDirectories);
            }

            if (File.Exists(localSourcePath))
            {
                string ext = Path.GetExtension(localSourcePath);
                if (ext.Equals(".hep", StringComparison.OrdinalIgnoreCase))
                {
                    return new HepArchiveVfs(localSourcePath, options: _softLimitApprovals.CreateHepReadOptions());
                }

                if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    return new ZipArchiveVfs(localSourcePath, options: _softLimitApprovals.CreateHepReadOptions());
                }
            }
        }

        throw new FileNotFoundException("Compilation source archive or directory was not found.");
    }

    private async Task TryDeleteUnreferencedSourceZipAsync(Guid currentSubmissionId, string? sourceRelPath, string? sourceFullPath)
    {
        if (string.IsNullOrWhiteSpace(sourceRelPath) || string.IsNullOrWhiteSpace(sourceFullPath))
        {
            return;
        }

        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        bool shared = await db.GameLanguageSubmissions
            .AsNoTracking()
            .AnyAsync(s => s.Id != currentSubmissionId && s.SourceZipStoragePath == sourceRelPath, CancellationToken.None)
            .ConfigureAwait(false);
        if (!shared)
        {
            TryDeleteFileQuietly(sourceFullPath);
        }
    }

    private async Task PersistCompileFailureAsync(Guid submissionId, string diagnosticsJson, bool clearSourceZipPath = true)
    {
        await _publishGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            GameLanguageSubmission? submission = await db.GameLanguageSubmissions
                .FirstOrDefaultAsync(s => s.Id == submissionId, CancellationToken.None)
                .ConfigureAwait(false);

            if (submission is not null)
            {
                submission.Status = SubmissionStatus.CompileFailed;
                submission.IsActivePublished = false;
                submission.DiagnosticsJson = diagnosticsJson;
                if (clearSourceZipPath)
                {
                    submission.SourceZipStoragePath = null;
                    submission.SourceZipByteSize = 0;
                }

                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _publishGate.Release();
        }
    }
}
