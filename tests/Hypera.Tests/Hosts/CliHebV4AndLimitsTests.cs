using System.Buffers.Binary;
using System.Text;
using Hypera.Bytecode;
using Hypera.Cli;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class CliHebV4AndLimitsTests
{
    [Fact]
    public void HyperaCli_PackZeroErbDirectory_EmitsNoGameHebAndIncludesPrebuiltBytecodeFalse()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), "hypera_cli_zero_erb_" + Guid.NewGuid().ToString("N"));
        string gameDir = Path.Combine(workDir, "assets_only");
        Directory.CreateDirectory(Path.Combine(gameDir, "csv"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resources"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "csv", "GameBase.csv"), "タイトル,AssetsOnly\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(gameDir, "resources", "readme.txt"), "asset only", Encoding.UTF8);

            string hepPath = Path.Combine(workDir, "assets_only.hep");
            (int exitCode, string stdout, string stderr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "pack", gameDir, "-o", hepPath],
                workDir);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr), $"Unexpected stderr: {stderr}");
            Assert.Contains("Packed", stdout, StringComparison.Ordinal);

            using var archive = new HepArchiveVfs(hepPath);
            Assert.Equal(HepHeaderV2.CurrentVersion, archive.FormatVersion);
            Assert.False(archive.HasPrebuiltBytecode);
            Assert.False(archive.HeaderV2!.Value.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode));
            Assert.False(archive.FileExists("game.heb"));
            Assert.True(archive.FileExists("resources/readme.txt"));
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_ProfileAndOptInFlags_EmitExpectedHebV4ModuleFlagsAndRejectConflicts()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), "hypera_cli_profiles_" + Guid.NewGuid().ToString("N"));
        string gameDir = Path.Combine(workDir, "game");
        Directory.CreateDirectory(Path.Combine(gameDir, "csv"));
        Directory.CreateDirectory(Path.Combine(gameDir, "erb"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "csv", "GameBase.csv"), "タイトル,ProfileCliTest\n", Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(gameDir, "erb", "Main.erb"),
                """
                @SYSTEM_TITLE
                DEBUGPRINTL Debug trace
                PRINTL Hello Profiles
                QUIT
                """,
                Encoding.UTF8);

            // 1. O0: --profile debug-unoptimized
            string o0Heb = Path.Combine(workDir, "o0.heb");
            (int o0Exit, _, string o0Err) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "compile", gameDir, "-o", o0Heb, "--profile", "debug-unoptimized"],
                workDir);
            Assert.Equal(0, o0Exit);
            Assert.True(string.IsNullOrWhiteSpace(o0Err), $"Unexpected stderr: {o0Err}");

            BytecodeModule o0Mod = BytecodeSerializer.Deserialize(File.ReadAllBytes(o0Heb));
            Assert.Equal(BytecodeModuleHeader.CurrentVersion, o0Mod.Header.Version);
            Assert.Equal(BytecodeOptimizationProfile.DebugUnoptimized, o0Mod.CompilerOptions.OptimizationProfile);
            Assert.False(o0Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsOptimized));
            Assert.False(o0Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsReleaseBuild));
            Assert.False(o0Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));
            Assert.True(o0Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.HasLineSourceMap));

            // 2. O0 alias + shorthand: --debug-unoptimized
            string o0ShortHeb = Path.Combine(workDir, "o0_short.heb");
            SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "compile", gameDir, "-o", o0ShortHeb, "--debug-unoptimized"],
                workDir);
            BytecodeModule o0ShortMod = BytecodeSerializer.Deserialize(File.ReadAllBytes(o0ShortHeb));
            Assert.Equal(BytecodeOptimizationProfile.DebugUnoptimized, o0ShortMod.CompilerOptions.OptimizationProfile);
            Assert.False(o0ShortMod.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));

            // 3. Debug-Optimized (O1): --profile=o1
            string o1Heb = Path.Combine(workDir, "o1.heb");
            SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "compile", gameDir, "-o", o1Heb, "--profile=o1"],
                workDir);
            BytecodeModule o1Mod = BytecodeSerializer.Deserialize(File.ReadAllBytes(o1Heb));
            Assert.Equal(BytecodeModuleHeader.CurrentVersion, o1Mod.Header.Version);
            Assert.Equal(BytecodeOptimizationProfile.DebugOptimized, o1Mod.CompilerOptions.OptimizationProfile);
            Assert.True(o1Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsOptimized));
            Assert.False(o1Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsReleaseBuild));
            Assert.True(o1Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));
            Assert.True(o1Mod.ModuleFlags.HasFlag(BytecodeModuleFlags.HasLineSourceMap));

            // 4. Release + all opt-in flags via pack (CLI flags win over JSON)
            string relHep = Path.Combine(workDir, "release.hep");
            SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [
                    hyperaDll, "pack", gameDir, "-o", relHep,
                    "--compiler-options-json", "{\"OptimizationProfile\":\"DebugUnoptimized\",\"CompactInstructions\":true,\"StripDebugStatements\":false}",
                    "--release",
                    "--strip-debug-statements",
                    "--adce-elide-bounds-checks",
                    "--force-discard-dead-arg-params",
                    "--no-compact-instructions",
                ],
                workDir);

            using (var archive = new HepArchiveVfs(relHep))
            {
                Assert.True(archive.HasPrebuiltBytecode);
                using Stream hebStream = archive.OpenRead("game.heb");
                BytecodeModule relMod = BytecodeSerializer.Deserialize(hebStream);
                Assert.Equal(BytecodeModuleHeader.CurrentVersion, relMod.Header.Version);
                Assert.Equal(BytecodeOptimizationProfile.Release, relMod.CompilerOptions.OptimizationProfile);
                Assert.True(relMod.CompilerOptions.StripDebugStatements);
                Assert.True(relMod.CompilerOptions.AdceElideBoundsChecks);
                Assert.True(relMod.CompilerOptions.ForceDiscardDeadArgParams);
                Assert.Equal(false, relMod.CompilerOptions.CompactInstructions);
                Assert.True(relMod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsReleaseBuild));
                Assert.True(relMod.ModuleFlags.HasFlag(BytecodeModuleFlags.IsOptimized));
                Assert.False(relMod.ModuleFlags.HasFlag(BytecodeModuleFlags.HasLineSourceMap));
                Assert.False(relMod.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));
                Assert.True(relMod.ModuleFlags.HasFlag(BytecodeModuleFlags.DebugStatementsStripped));
            }

            // 5. Run with --allow-large-package --decode-parallelism 1
            string framesDir = Path.Combine(workDir, "frames");
            SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "run", relHep, "--headless-frames", framesDir, "--allow-large-package", "--decode-parallelism", "1"],
                workDir);

            // 6. Conflicting & invalid flags exit with code 2
            string[][] badInvocations =
            [
                [hyperaDll, "compile", gameDir, "-o", o0Heb, "--debug-unoptimized", "--release"],
                [hyperaDll, "compile", gameDir, "-o", o0Heb, "--profile", "debug", "--release"],
                [hyperaDll, "compile", gameDir, "-o", o0Heb, "--profile", "bogus"],
                [hyperaDll, "pack", gameDir, "-o", relHep, "--strip-debug-statements", "--no-strip-debug-statements"],
                [hyperaDll, "pack", gameDir, "-o", relHep, "--adce-elide-bounds-checks", "--no-adce-elide-bounds-checks"],
                [hyperaDll, "pack", gameDir, "-o", relHep, "--force-discard-dead-arg-params", "--no-force-discard-dead-arg-params"],
                [hyperaDll, "pack", gameDir, "-o", relHep, "--compact-instructions", "--no-compact-instructions"],
                [hyperaDll, "run", relHep, "--decode-parallelism", "-1"],
                [hyperaDll, "run", relHep, "--decode-parallelism=notanint"],
            ];
            foreach (string[] badArgs in badInvocations)
            {
                (int badExit, _, string badErr) = SuiteTestProcessHelper.RunProcessCapturingExit("dotnet", badArgs, workDir);
                Assert.Equal(2, badExit);
                Assert.Contains("[hypera]", badErr, StringComparison.Ordinal);
            }
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_PackOnControlCharEntry_ReturnsNonZeroCleanlyAndPreservesExistingHep()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), "hypera_cli_ctrlchar_" + Guid.NewGuid().ToString("N"));
        string gameDir = Path.Combine(workDir, "game");
        string outDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(Path.Combine(gameDir, "erb"));
        Directory.CreateDirectory(outDir);

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "erb", "Main.erb"), "@SYSTEM_TITLE\nPRINTL OK\nQUIT\n", Encoding.UTF8);
            string hepPath = Path.Combine(outDir, "existing.hep");

            // Produce a valid existing .hep archive first.
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "-o", hepPath], workDir);
            byte[] originalBytes = File.ReadAllBytes(hepPath);
            Assert.True(originalBytes.Length >= HepHeaderV2.SizeInBytes + HepTrailerV2.FixedPrefixBytes);

            // C1 control character U+0083 is accepted by NTFS/POSIX filesystems but rejected by VfsPathNormalizer.
            File.WriteAllText(Path.Combine(gameDir, "bad\u0083entry.txt"), "invalid entry", Encoding.UTF8);

            (int exitCode, _, string stderr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "pack", gameDir, "-o", hepPath],
                workDir);

            Assert.Equal(1, exitCode);
            Assert.Contains("[hypera] Invalid data:", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("Unhandled exception.", stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalBytes, File.ReadAllBytes(hepPath));
            Assert.Empty(Directory.GetFiles(outDir, "*.tmp.*"));
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_RunLegacyHebV3_ReturnsNonZeroCleanlyWithRecompileNotice()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), "hypera_cli_v3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            string v3HebPath = Path.Combine(workDir, "legacy.heb");
            byte[] fakeV3 = new byte[BytecodeModuleHeader.SizeInBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(fakeV3.AsSpan(0, 4), BytecodeModuleHeader.ExpectedMagic);
            BinaryPrimitives.WriteUInt16LittleEndian(fakeV3.AsSpan(4, 2), 3); // legacy HEB v3
            File.WriteAllBytes(v3HebPath, fakeV3);

            (int exitCode, _, string stderr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "run", v3HebPath],
                workDir);

            Assert.Equal(1, exitCode);
            Assert.Contains("version 3", stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"HEB v{BytecodeModuleHeader.LowestReadableVersion}", stderr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Unhandled exception.", stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void ResourceLimitPromptHelper_CoversNonInteractiveDeny_AllowFlag_InteractivePromptsAndPersistence()
    {
        string workDir = Path.Combine(Path.GetTempPath(), "hypera_limit_cfg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        string configPath = Path.Combine(workDir, "approved-limits.json");

        try
        {
            const string fingerprintA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            const string fingerprintB = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

            var ctx300MiB = new ResourceLimitPromptContext(
                Kind: ResourceLimitKind.HepSingleEntryUncompressedBytes,
                PackagePath: Path.Combine(workDir, "large.hep"),
                EntryPath: "game.heb",
                PackageFingerprint: fingerprintA,
                CompressedBytes: 30L * 1024 * 1024,
                UncompressedBytes: 300L * 1024 * 1024,
                CompressionRatio: 10.0,
                LimitBytesOrCount: 256L * 1024 * 1024,
                ActualBytesOrCount: 300L * 1024 * 1024,
                UnitLabel: "bytes");

            // 1. Non-interactive fail-safe deny when --allow-large-package is false
            (HepReadOptions nonInteractiveHep, BytecodeReadOptions nonInteractiveHeb) = ResourceLimitPromptHelper.CreateReadOptions(
                allowLargePackage: false,
                decodeParallelism: 1,
                configPath: configPath,
                isInteractive: static () => false);
            Assert.Equal(1, nonInteractiveHeb.MaxDecodeParallelism);
            Assert.False(nonInteractiveHep.SoftLimitApprovalCallback!(ctx300MiB));
            Assert.False(File.Exists(configPath));

            // 2. --allow-large-package bypasses soft limit even when non-interactive; negative parallelism clamped to 1
            (HepReadOptions allowHep, BytecodeReadOptions allowHeb) = ResourceLimitPromptHelper.CreateReadOptions(
                allowLargePackage: true,
                decodeParallelism: -5,
                configPath: configPath,
                isInteractive: static () => false);
            Assert.Equal(1, allowHeb.MaxDecodeParallelism);
            Assert.True(allowHep.SoftLimitApprovalCallback!(ctx300MiB));
            Assert.True(allowHeb.SoftLimitApprovalCallback!(ctx300MiB));

            // 3. Interactive [y] allows once without persisting; next [n] denies
            var promptOut = new StringWriter();
            Func<ResourceLimitPromptContext, bool> onceCb = ResourceLimitPromptHelper.CreateApprovalCallback(
                configPath: configPath,
                isInteractive: static () => true,
                input: new StringReader("y\nn\n"),
                promptOutput: promptOut);
            Assert.True(onceCb(ctx300MiB));
            Assert.False(File.Exists(configPath));
            string renderedPrompt = promptOut.ToString();
            Assert.Contains("game.heb", renderedPrompt, StringComparison.Ordinal);
            Assert.Contains("30.00 MiB", renderedPrompt, StringComparison.Ordinal);
            Assert.Contains("300.00 MiB", renderedPrompt, StringComparison.Ordinal);
            Assert.Contains("10.00x", renderedPrompt, StringComparison.Ordinal);
            Assert.False(onceCb(ctx300MiB));

            // 4. Interactive [a] persists fingerprint + threshold; subsequent non-interactive call auto-approves
            Func<ResourceLimitPromptContext, bool> persistCb = ResourceLimitPromptHelper.CreateApprovalCallback(
                configPath: configPath,
                isInteractive: static () => true,
                input: new StringReader("a\n"),
                promptOutput: new StringWriter());
            Assert.True(persistCb(ctx300MiB));
            Assert.True(File.Exists(configPath));

            Func<ResourceLimitPromptContext, bool> reloadedNonInteractive = ResourceLimitPromptHelper.CreateApprovalCallback(
                configPath: configPath,
                isInteractive: static () => false);
            Assert.True(reloadedNonInteractive(ctx300MiB));

            // Different fingerprint must NOT inherit approval
            var otherPkgCtx = ctx300MiB with { PackageFingerprint = fingerprintB };
            Assert.False(reloadedNonInteractive(otherPkgCtx));

            // Larger exceedance (400 MiB > stored 300 MiB) must NOT auto-approve until upgraded
            var ctx400MiB = ctx300MiB with
            {
                UncompressedBytes = 400L * 1024 * 1024,
                ActualBytesOrCount = 400L * 1024 * 1024,
                CompressionRatio = ResourceLimitPolicy.ComputeCompressionRatio(400L * 1024 * 1024, 30L * 1024 * 1024),
            };
            Assert.False(reloadedNonInteractive(ctx400MiB));

            // Approve [a] at 400 MiB upgrades persisted threshold so future 400 MiB runs auto-approve
            Func<ResourceLimitPromptContext, bool> upgradeCb = ResourceLimitPromptHelper.CreateApprovalCallback(
                configPath: configPath,
                isInteractive: static () => true,
                input: new StringReader("a\n"),
                promptOutput: new StringWriter());
            Assert.True(upgradeCb(ctx400MiB));
            Assert.True(reloadedNonInteractive(ctx400MiB));
            Assert.True(reloadedNonInteractive(ctx300MiB));

            // 5. Fallback to normalized file path when PackageFingerprint is null
            var noFingerprintCtx = ctx300MiB with { PackageFingerprint = null };
            Assert.False(reloadedNonInteractive(noFingerprintCtx));
            Func<ResourceLimitPromptContext, bool> pathPersistCb = ResourceLimitPromptHelper.CreateApprovalCallback(
                configPath: configPath,
                isInteractive: static () => true,
                input: new StringReader("a\n"),
                promptOutput: new StringWriter());
            Assert.True(pathPersistCb(noFingerprintCtx));
            Assert.True(reloadedNonInteractive(noFingerprintCtx));

            // 6. Exception formatting and pack-time soft-limit warnings
            var ex = new ResourceLimitExceededException(ctx300MiB, "exceeded");
            string formatted = ResourceLimitPromptHelper.FormatExceptionMessage(ex);
            Assert.Contains("game.heb", formatted, StringComparison.Ordinal);
            Assert.Contains("30.00 MiB", formatted, StringComparison.Ordinal);
            Assert.Contains("300.00 MiB", formatted, StringComparison.Ordinal);
            Assert.Contains("10.00x", formatted, StringComparison.Ordinal);
            Assert.Contains("--allow-large-package", formatted, StringComparison.Ordinal);

            IReadOnlyList<string> warnings = ResourceLimitPromptHelper.BuildPackSoftLimitWarnings(
                BytecodeModule.Empty,
                uncompressedHebBytes: 512L * 1024,
                compressedHebBytes: 64L * 1024,
                maxSingleEntryUncompressedBytes: 256L * 1024,
                maxInstructionCount: -1,
                maxStaticVariableCount: -1);
            Assert.Equal(3, warnings.Count);
            Assert.All(warnings, w => Assert.Contains("8.00x", w, StringComparison.Ordinal));
            Assert.Empty(ResourceLimitPromptHelper.BuildPackSoftLimitWarnings(
                BytecodeModule.Empty,
                uncompressedHebBytes: 1024,
                compressedHebBytes: 512));
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }
}
