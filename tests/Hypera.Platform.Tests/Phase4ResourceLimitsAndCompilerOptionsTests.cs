using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.VirtualFs;
using Hypera.Web.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class Phase4ResourceLimitsAndCompilerOptionsTests
{
    [Fact]
    public void CompilerOptionsOverride_JsonRoundTrip_PreservesOptimizationProfileAndOptInFlags()
    {
        foreach (BytecodeOptimizationProfile profile in Enum.GetValues<BytecodeOptimizationProfile>())
        {
            var original = new CompilerOptionsOverride
            {
                OptimizationProfile = profile,
                StripDebugStatements = true,
                AdceElideBoundsChecks = false,
                ForceDiscardDeadArgParams = true,
                CompactInstructions = profile != BytecodeOptimizationProfile.DebugUnoptimized,
            };

            string? json = original.ToJson();
            Assert.NotNull(json);
            CompilerOptionsOverride? roundTripped = CompilerOptionsOverride.FromJson(json);

            Assert.NotNull(roundTripped);
            Assert.Equal(profile, roundTripped.OptimizationProfile);
            Assert.True(roundTripped.StripDebugStatements);
            Assert.False(roundTripped.AdceElideBoundsChecks);
            Assert.True(roundTripped.ForceDiscardDeadArgParams);
            Assert.Equal(original.CompactInstructions, roundTripped.CompactInstructions);
            Assert.Equal(5, roundTripped.OverrideCount);
            Assert.True(roundTripped.HasAnyOverride);

            CompilerOptions applied = roundTripped.ApplyTo(CompilerOptions.Default);
            Assert.Equal(profile, applied.OptimizationProfile);
            Assert.True(applied.StripDebugStatements);
            Assert.False(applied.AdceElideBoundsChecks);
            Assert.True(applied.ForceDiscardDeadArgParams);
            Assert.Equal(original.CompactInstructions, applied.CompactInstructions);
        }

        // Null fields inherit from base layer during MergeWith
        var baseLayer = new CompilerOptionsOverride
        {
            OptimizationProfile = BytecodeOptimizationProfile.Release,
            StripDebugStatements = true,
            AdceElideBoundsChecks = true,
        };
        var overlay = new CompilerOptionsOverride
        {
            AdceElideBoundsChecks = false,
            ForceDiscardDeadArgParams = true,
            CompactInstructions = false,
        };
        CompilerOptionsOverride merged = baseLayer.MergeWith(overlay);
        Assert.Equal(BytecodeOptimizationProfile.Release, merged.OptimizationProfile);
        Assert.True(merged.StripDebugStatements);
        Assert.False(merged.AdceElideBoundsChecks);
        Assert.True(merged.ForceDiscardDeadArgParams);
        Assert.False(merged.CompactInstructions);
    }

    [Fact]
    public void ApprovedResourceLimitStore_MaxDecodeParallelismAndThresholds_FlowIntoReadOptions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_rl_opts_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var opts = new PlatformHostOptions
            {
                HostMode = PlatformHostMode.MultiUserServer,
                DataRootDirectory = tempDir,
                MaxDecodeParallelism = 1,
                MaxHepSingleEntryUncompressedBytes = 12_345_678L,
                MaxBytecodeInstructionCount = 250_000,
                MaxBytecodeStaticVariableCount = 12_500,
                AllowSoftLimitOverride = false,
            };

            var store = new ApprovedResourceLimitStore(opts);
            HepReadOptions hep = store.CreateHepReadOptions();
            BytecodeReadOptions bc = store.CreateBytecodeReadOptions(verifyBytecode: true);

            Assert.Equal(12_345_678L, hep.MaxSingleEntryUncompressedBytes);
            Assert.Null(hep.SoftLimitApprovalCallback);

            Assert.Equal(250_000, bc.MaxInstructionCount);
            Assert.Equal(12_500, bc.MaxStaticVariableCount);
            Assert.Equal(1, bc.MaxDecodeParallelism);
            Assert.Equal(1, bc.ResolveDecodeParallelism());
            Assert.True(bc.VerifyBytecode);
            Assert.Null(bc.SoftLimitApprovalCallback);

            opts.MaxDecodeParallelism = 0;
            Assert.Equal(0, store.CreateBytecodeReadOptions().MaxDecodeParallelism);
            Assert.Equal(Math.Max(1, Environment.ProcessorCount), store.CreateBytecodeReadOptions().ResolveDecodeParallelism());

            opts.MaxDecodeParallelism = -4;
            Assert.Equal(1, store.CreateBytecodeReadOptions().ResolveDecodeParallelism());

            opts.AllowSoftLimitOverride = true;
            Assert.NotNull(store.CreateHepReadOptions().SoftLimitApprovalCallback);
            Assert.NotNull(store.CreateBytecodeReadOptions().SoftLimitApprovalCallback);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void ApprovedResourceLimitStore_EnforcesMultiUserDeny_AndLocalOneTimeVsPersistedThresholds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_rl_store_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var ctx300 = new ResourceLimitPromptContext(
                Kind: ResourceLimitKind.HepSingleEntryUncompressedBytes,
                PackagePath: Path.Combine(tempDir, "pkg.hep"),
                EntryPath: "game.heb",
                PackageFingerprint: "ABCDEF0123456789",
                CompressedBytes: 30_000_000L,
                UncompressedBytes: 300_000_000L,
                CompressionRatio: 10.0,
                LimitBytesOrCount: 256L * 1024 * 1024,
                ActualBytesOrCount: 300_000_000L,
                UnitLabel: "bytes");

            var ctx280 = ctx300 with { ActualBytesOrCount = 280_000_000L, UncompressedBytes = 280_000_000L };
            var ctx450 = ctx300 with { ActualBytesOrCount = 450_000_000L, UncompressedBytes = 450_000_000L };
            var ctxOtherPkg = ctx300 with { PackageFingerprint = "9999999999999999" };

            // 1. MultiUserServer strictly denies even if ApproveOnce / RememberApproval are invoked
            var serverOpts = new PlatformHostOptions
            {
                HostMode = PlatformHostMode.MultiUserServer,
                DataRootDirectory = tempDir,
                AllowSoftLimitOverride = false,
            };
            var serverStore = new ApprovedResourceLimitStore(serverOpts);
            serverStore.ApproveOnce(ctx300);
            serverStore.RememberApproval(ctx300);
            Assert.False(serverStore.IsApproved(ctx300));
            Assert.False(File.Exists(serverOpts.GetApprovedResourceLimitsFilePath()));

            // Explicit AllowSoftLimitOverride = true permits override
            serverOpts.AllowSoftLimitOverride = true;
            Assert.True(serverStore.IsApproved(ctx300));

            // 2. SingleUserLocalAdmin: ApproveOnce is in-memory only and bounded by ActualBytesOrCount
            var localOpts = new PlatformHostOptions
            {
                HostMode = PlatformHostMode.SingleUserLocalAdmin,
                DataRootDirectory = tempDir,
                AllowSoftLimitOverride = false,
            };
            var localStore = new ApprovedResourceLimitStore(localOpts);
            Assert.False(localStore.IsApproved(ctx300));

            localStore.ApproveOnce(ctx300);
            Assert.True(localStore.IsApproved(ctx300, out bool usedOnce300));
            Assert.True(usedOnce300);
            Assert.True(localStore.IsApproved(ctx280, out bool usedOnce280));
            Assert.True(usedOnce280);
            Assert.False(localStore.IsApproved(ctx450));
            Assert.False(localStore.IsApproved(ctxOtherPkg));
            Assert.False(File.Exists(localOpts.GetApprovedResourceLimitsFilePath()));

            // ClearOneTimeApprovals revokes one-time entry
            string pkgKey = ApprovedResourceLimitStore.ResolvePackageKey(ctx300)!;
            localStore.ClearOneTimeApprovals(pkgKey);
            Assert.False(localStore.IsApproved(ctx300));

            // 3. RememberApproval persists to JSON across new store instances and re-prompts on higher actual
            localStore.RememberApproval(ctx300);
            Assert.True(File.Exists(localOpts.GetApprovedResourceLimitsFilePath()));

            var reloadedStore = new ApprovedResourceLimitStore(localOpts);
            Assert.True(reloadedStore.IsApproved(ctx300, out bool usedOncePersisted));
            Assert.False(usedOncePersisted);
            Assert.True(reloadedStore.IsApproved(ctx280));
            Assert.False(reloadedStore.IsApproved(ctx450)); // Higher threshold MUST re-prompt
            Assert.False(reloadedStore.IsApproved(ctxOtherPkg));

            // Raising approval updates stored ceiling
            reloadedStore.RememberApproval(ctx450);
            var reloadedAgain = new ApprovedResourceLimitStore(localOpts);
            Assert.True(reloadedAgain.IsApproved(ctx450));

            // 4. Corrupt JSON fails closed safely without crashing
            File.WriteAllText(localOpts.GetApprovedResourceLimitsFilePath(), "{ not valid json");
            var corruptStore = new ApprovedResourceLimitStore(localOpts);
            Assert.False(corruptStore.IsApproved(ctx300));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RuntimeSessionManager_MultiUserSoftLimitDenies_AndLocalApprovalRecoversWithoutPoisoningCache()
    {
        // Multi-user server fail-safe deny with AllowSoftLimitOverride = false
        await using (PlatformTestWorkspace serverWs = await PlatformTestWorkspace.CreateAsync(
            PlatformHostMode.MultiUserServer,
            opts =>
            {
                opts.MaxDecodeParallelism = 1;
                opts.MaxBytecodeInstructionCount = 1;
                opts.AllowSoftLimitOverride = false;
            }))
        {
            AuthResult reg = await serverWs.Auth.RegisterAsync("rl_admin", "StrongPass!123");
            GameApp app = await serverWs.Catalog.CreateAppAsync(reg.User!.Id, "TightLimitApp");
            GameVersion ver = await serverWs.Catalog.InsertVersionAsync(reg.User.Id, app.Id, "v1.0");

            using MemoryStream zip = PlatformTestWorkspace.CreateMinimalPlayableGameZip("HELLO LIMIT");
            GameLanguageSubmission sub = await serverWs.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
                VersionId: ver.Id,
                LanguageCode: "ja",
                UploadedByUserId: reg.User.Id,
                AllowSourceDownload: false,
                ZipArchiveStream: zip,
                DeclaredByteLength: zip.Length));
            GameLanguageSubmission done = await serverWs.Pipeline.WaitForCompilationAsync(sub.Id);
            Assert.Equal(SubmissionStatus.Published, done.Status);

            ResourceLimitExceededException ex = await Assert.ThrowsAsync<ResourceLimitExceededException>(() =>
                serverWs.Sessions.StartSessionAsync(reg.User.Id, app.Id));
            Assert.Equal(ResourceLimitKind.BytecodeInstructionCount, ex.Context.Kind);
            Assert.Equal(1L, ex.Context.LimitBytesOrCount);
            Assert.True(ex.Context.ActualBytesOrCount > 1L);
            Assert.Equal(0, serverWs.SessionManager.CachedModuleCount);

            string summary = ResourceLimitMessageFormatter.FormatExceptionSummary(ex);
            Assert.Contains("BytecodeInstructionCount", summary, StringComparison.Ordinal);
            Assert.Contains("ratio:", summary, StringComparison.Ordinal);

            // Flipping AllowSoftLimitOverride = true succeeds on retry (failed Lazy was NOT retained!)
            serverWs.Services.GetRequiredService<PlatformHostOptions>().AllowSoftLimitOverride = true;
            RuntimeSessionSnapshot snap = await serverWs.Sessions.StartSessionAsync(reg.User.Id, app.Id);
            Assert.NotEqual(Guid.Empty, snap.Summary.SessionId);
        }

        // SingleUserLocalAdmin: ApproveOnce works for one launch without caching; RememberApproval persists
        await using (PlatformTestWorkspace localWs = await PlatformTestWorkspace.CreateAsync(
            PlatformHostMode.SingleUserLocalAdmin,
            opts =>
            {
                opts.MaxDecodeParallelism = 0;
                opts.MaxBytecodeInstructionCount = 1;
                opts.AllowSoftLimitOverride = false;
            }))
        {
            AppUser admin = await localWs.Auth.GetOrEnsureLocalAdminAsync();
            GameApp app = await localWs.Catalog.CreateAppAsync(admin.Id, "LocalLimitApp");
            GameVersion ver = await localWs.Catalog.InsertVersionAsync(admin.Id, app.Id, "v1.0");

            using MemoryStream zip = PlatformTestWorkspace.CreateMinimalPlayableGameZip("HELLO LOCAL");
            GameLanguageSubmission sub = await localWs.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
                VersionId: ver.Id,
                LanguageCode: "ja",
                UploadedByUserId: admin.Id,
                AllowSourceDownload: false,
                ZipArchiveStream: zip,
                DeclaredByteLength: zip.Length));
            GameLanguageSubmission done = await localWs.Pipeline.WaitForCompilationAsync(sub.Id);
            Assert.Equal(SubmissionStatus.Published, done.Status);

            ISoftLimitApprovalStore approvals = localWs.Services.GetRequiredService<ISoftLimitApprovalStore>();

            // First launch throws structured ResourceLimitExceededException
            ResourceLimitExceededException firstEx = await Assert.ThrowsAsync<ResourceLimitExceededException>(() =>
                localWs.Sessions.StartSessionAsync(admin.Id, app.Id));
            Assert.Equal(ResourceLimitKind.BytecodeInstructionCount, firstEx.Context.Kind);

            // Allow once -> succeeds and does NOT permanently retain module in shared cache
            approvals.ApproveOnce(firstEx.Context);
            RuntimeSessionSnapshot onceSnap = await localWs.Sessions.StartSessionAsync(admin.Id, app.Id);
            Assert.NotEqual(Guid.Empty, onceSnap.Summary.SessionId);
            Assert.Equal(0, localWs.SessionManager.CachedModuleCount);

            // Clearing one-time approval causes RestartSessionAsync to prompt again
            approvals.ClearOneTimeApprovals();
            await Assert.ThrowsAsync<ResourceLimitExceededException>(() =>
                localWs.Sessions.RestartSessionAsync(admin.Id, app.Id));

            // RememberApproval persists and allows caching
            approvals.RememberApproval(firstEx.Context);
            RuntimeSessionSnapshot rememberedSnap = await localWs.Sessions.RestartSessionAsync(admin.Id, app.Id);
            Assert.NotEqual(Guid.Empty, rememberedSnap.Summary.SessionId);
            Assert.Equal(1, localWs.SessionManager.CachedModuleCount);
        }
    }

    [Fact]
    public async Task LocalHepImport_RejectsLegacyHebV3OnDirectPublish_AndAllowsForceRecompileFromSource()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin);
        AppUser admin = await ws.Auth.GetOrEnsureLocalAdminAsync();
        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "LegacyV3App");
        GameVersion ver = await ws.Catalog.InsertVersionAsync(admin.Id, app.Id, "v1.0");

        string hepPath = Path.Combine(ws.DataRoot, "legacy_v3.hep");
        byte[] fakeV3Heb = new byte[BytecodeModuleHeader.SizeInBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(fakeV3Heb.AsSpan(0, 4), BytecodeModuleHeader.ExpectedMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(fakeV3Heb.AsSpan(4, 2), 3); // legacy v3

        string srcDir = Path.Combine(ws.DataRoot, "v3_src");
        Directory.CreateDirectory(Path.Combine(srcDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(srcDir, "ERB"));
        File.WriteAllText(Path.Combine(srcDir, "CSV", "GameBase.csv"), "タイトル,LegacyV3\nバージョン,1000\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(srcDir, "ERB", "SYSTEM.ERB"), "@SYSTEM_TITLE\nPRINTL RECOMPILED_OK\nQUIT\n", Encoding.UTF8);

        using (var srcVfs = new PhysicalDirectoryVfs(srcDir))
        using (var fs = new FileStream(hepPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            HepPackageWriter.PackVfsV2(srcVfs, fs, prebuiltBytecode: new ReadOnlyMemory<byte>(fakeV3Heb));
        }

        // Direct publish rejects legacy HEB v3 with clear recompile notice
        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ws.Pipeline.SubmitLocalFileAsync(new LocalPackageFileImportRequest(
                VersionId: ver.Id,
                LanguageCode: "ja",
                UploadedByUserId: admin.Id,
                FilePath: hepPath,
                ForceRecompile: false)));
        Assert.Contains("HEB v3", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recompile", ex.Message, StringComparison.OrdinalIgnoreCase);

        // ForceRecompile recompiles embedded .erb into valid HEB v4
        GameLanguageSubmission recompiled = await ws.Pipeline.SubmitLocalFileAsync(new LocalPackageFileImportRequest(
            VersionId: ver.Id,
            LanguageCode: "ja",
            UploadedByUserId: admin.Id,
            FilePath: hepPath,
            ForceRecompile: true));
        GameLanguageSubmission done = await ws.Pipeline.WaitForCompilationAsync(recompiled.Id);
        Assert.Equal(SubmissionStatus.Published, done.Status);
    }

    [Fact]
    public async Task CompilationPipeline_PersistsReleaseInfoDiagnostics_FormattedAcrossLocales()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(PlatformHostMode.SingleUserLocalAdmin);
        AppUser admin = await ws.Auth.GetOrEnsureLocalAdminAsync();
        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "OptInfoDiagApp");
        GameVersion ver = await ws.Catalog.InsertVersionAsync(admin.Id, app.Id, "v1.0");

        using MemoryStream zip = PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = "タイトル,OptInfoDiagApp\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] =
                """
                @SYSTEM_TITLE
                CALL HELPER, 1
                RESULTS:0 '= "FLAG:0"
                LOCAL:0 = GETVAR(RESULTS:0)
                QUIT

                @HELPER(ARG)
                RETURN 0
                """,
        });

        GameLanguageSubmission sub = await ws.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
            VersionId: ver.Id,
            LanguageCode: "ja",
            UploadedByUserId: admin.Id,
            AllowSourceDownload: false,
            ZipArchiveStream: zip,
            DeclaredByteLength: zip.Length,
            CompilerOptions: new CompilerOptionsOverride
            {
                OptimizationProfile = BytecodeOptimizationProfile.Release,
            }));

        GameLanguageSubmission done = await ws.Pipeline.WaitForCompilationAsync(sub.Id);
        Assert.Equal(SubmissionStatus.Published, done.Status);
        Assert.False(string.IsNullOrWhiteSpace(done.DiagnosticsJson));

        HyperaLocalizer localizer = HyperaLocalizer.Default;
        foreach (string lang in new[] { "en", "ja", "zh-CN" })
        {
            IReadOnlyList<LocalizedDiagnosticEntry> formatted = DiagnosticFormatter.ParseAndFormat(done.DiagnosticsJson, localizer, lang);
            LocalizedDiagnosticEntry info = Assert.Single(formatted, static d => d.Code == "ERA1902");
            Assert.Equal(DiagnosticSeverity.Info, info.Severity);
            Assert.Contains("ForceDiscardDeadArgParams", info.FormattedMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PackagePipelineService_ZipSingleEntrySoftLimit_FailsClosedByDefault_AndHonorsOverridesAndApprovals()
    {
        long oversizedBytes = HepReadOptions.Default.MaxSingleEntryUncompressedBytes + (1024L * 1024L);
        string tempZipPath = Path.Combine(Path.GetTempPath(), $"hypera_oversized_entry_{Guid.NewGuid():N}.zip");
        try
        {
            using (var zipFs = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(zipFs, ZipArchiveMode.Create, leaveOpen: false))
            {
                ZipArchiveEntry csvEntry = zip.CreateEntry("CSV/GameBase.csv", CompressionLevel.SmallestSize);
                using (var writer = new StreamWriter(csvEntry.Open(), Encoding.UTF8))
                {
                    writer.Write("タイトル,ZipLimitTestApp\nバージョン,1000\n");
                }

                ZipArchiveEntry erbEntry = zip.CreateEntry("ERB/SYSTEM.ERB", CompressionLevel.SmallestSize);
                using (var writer = new StreamWriter(erbEntry.Open(), Encoding.UTF8))
                {
                    writer.Write("@SYSTEM_TITLE\nPRINTL OK\nQUIT\n");
                }

                ZipArchiveEntry largeEntry = zip.CreateEntry("resources/large.txt", CompressionLevel.SmallestSize);
                using Stream es = largeEntry.Open();
                byte[] spaces = new byte[64 * 1024];
                Array.Fill(spaces, (byte)' ');
                long remaining = oversizedBytes;
                while (remaining > 0)
                {
                    int toWrite = (int)Math.Min(spaces.Length, remaining);
                    es.Write(spaces, 0, toWrite);
                    remaining -= toWrite;
                }
            }

            // 1. MultiUserServer default: unapproved > 256 MiB entry fails closed with ResourceLimitExceededException
            await using (PlatformTestWorkspace serverWs = await PlatformTestWorkspace.CreateAsync(
                PlatformHostMode.MultiUserServer,
                opts => opts.AllowSoftLimitOverride = false))
            {
                AppUser uploader = (await serverWs.Auth.RegisterAsync("zipbomb_uploader", "UploadPass1!")).User!;
                GameApp app = await serverWs.Catalog.CreateAppAsync(uploader.Id, "ZipBombTestApp");
                GameVersion ver = await serverWs.Catalog.InsertVersionAsync(uploader.Id, app.Id, "v1.0");

                await using (var uploadStream = File.OpenRead(tempZipPath))
                {
                    ResourceLimitExceededException ex = await Assert.ThrowsAsync<ResourceLimitExceededException>(
                        () => serverWs.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
                            VersionId: ver.Id,
                            LanguageCode: "en",
                            UploadedByUserId: uploader.Id,
                            AllowSourceDownload: false,
                            ZipArchiveStream: uploadStream,
                            DeclaredByteLength: uploadStream.Length)));

                    Assert.Equal(ResourceLimitKind.HepSingleEntryUncompressedBytes, ex.Context.Kind);
                    Assert.Equal(HepReadOptions.Default.MaxSingleEntryUncompressedBytes, ex.Context.LimitBytesOrCount);
                    Assert.Equal(oversizedBytes, ex.Context.ActualBytesOrCount);
                    Assert.Equal("resources/large.txt", ex.Context.EntryPath);
                }

                // 2. Operator override via PlatformHostOptions.MaxHepSingleEntryUncompressedBytes allows upload
                PlatformHostOptions serverOpts = serverWs.Services.GetRequiredService<PlatformHostOptions>();
                serverOpts.MaxHepSingleEntryUncompressedBytes = oversizedBytes + (1024L * 1024L);
                await using (var uploadStream = File.OpenRead(tempZipPath))
                {
                    GameLanguageSubmission sub = await serverWs.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
                        VersionId: ver.Id,
                        LanguageCode: "en",
                        UploadedByUserId: uploader.Id,
                        AllowSourceDownload: false,
                        ZipArchiveStream: uploadStream,
                        DeclaredByteLength: uploadStream.Length));
                    Assert.NotEqual(Guid.Empty, sub.Id);
                }

                // 3. Operator override via PlatformHostOptions.AllowSoftLimitOverride = true allows upload under default cap
                serverOpts.MaxHepSingleEntryUncompressedBytes = null;
                serverOpts.AllowSoftLimitOverride = true;
                await using (var uploadStream = File.OpenRead(tempZipPath))
                {
                    GameLanguageSubmission sub = await serverWs.Pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
                        VersionId: ver.Id,
                        LanguageCode: "ja",
                        UploadedByUserId: uploader.Id,
                        AllowSourceDownload: false,
                        ZipArchiveStream: uploadStream,
                        DeclaredByteLength: uploadStream.Length));
                    Assert.NotEqual(Guid.Empty, sub.Id);
                }
            }

            // 4. SingleUserLocalAdmin: SubmitLocalFileAsync fails closed until approved via ISoftLimitApprovalStore
            await using (PlatformTestWorkspace localWs = await PlatformTestWorkspace.CreateAsync(
                PlatformHostMode.SingleUserLocalAdmin,
                opts => opts.AllowSoftLimitOverride = false))
            {
                AppUser admin = await localWs.Auth.GetOrEnsureLocalAdminAsync();
                GameApp app = await localWs.Catalog.CreateAppAsync(admin.Id, "LocalZipLimitApp");
                GameVersion ver = await localWs.Catalog.InsertVersionAsync(admin.Id, app.Id, "v1.0");
                ISoftLimitApprovalStore approvals = localWs.Services.GetRequiredService<ISoftLimitApprovalStore>();

                ResourceLimitExceededException localEx = await Assert.ThrowsAsync<ResourceLimitExceededException>(
                    () => localWs.Pipeline.SubmitLocalFileAsync(new LocalPackageFileImportRequest(
                        VersionId: ver.Id,
                        LanguageCode: "ja",
                        UploadedByUserId: admin.Id,
                        FilePath: tempZipPath)));

                Assert.Equal(ResourceLimitKind.HepSingleEntryUncompressedBytes, localEx.Context.Kind);
                Assert.Equal(Path.GetFullPath(tempZipPath), localEx.Context.PackagePath);
                Assert.Equal(oversizedBytes, localEx.Context.ActualBytesOrCount);

                approvals.ApproveOnce(localEx.Context);
                GameLanguageSubmission approvedSub = await localWs.Pipeline.SubmitLocalFileAsync(new LocalPackageFileImportRequest(
                    VersionId: ver.Id,
                    LanguageCode: "ja",
                    UploadedByUserId: admin.Id,
                    FilePath: tempZipPath));
                Assert.NotEqual(Guid.Empty, approvedSub.Id);

                approvals.ClearOneTimeApprovals();
                await Assert.ThrowsAsync<ResourceLimitExceededException>(
                    () => localWs.Pipeline.SubmitLocalFileAsync(new LocalPackageFileImportRequest(
                        VersionId: ver.Id,
                        LanguageCode: "ja",
                        UploadedByUserId: admin.Id,
                        FilePath: tempZipPath)));

                approvals.RememberApproval(localEx.Context);
                GameLanguageSubmission rememberedSub = await localWs.Pipeline.SubmitLocalFileAsync(new LocalPackageFileImportRequest(
                    VersionId: ver.Id,
                    LanguageCode: "ja",
                    UploadedByUserId: admin.Id,
                    FilePath: tempZipPath));
                Assert.NotEqual(Guid.Empty, rememberedSub.Id);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempZipPath))
                {
                    File.Delete(tempZipPath);
                }
            }
            catch (IOException)
            {
                // Ignore transient cleanup lock in temp folder.
            }
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock in temp folder.
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore transient cleanup lock in temp folder.
        }
    }
}
