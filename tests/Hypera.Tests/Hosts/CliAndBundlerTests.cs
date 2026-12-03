using System.Buffers.Binary;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class CliAndBundlerTests
{
    [Fact]
    public void HyperaCli_CompilePackHeadlessRenderAndSingleFileBundleRoundtrip()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        string hyperaExe = Path.Combine(cliBinDir, OperatingSystem.IsWindows() ? "hypera.exe" : "hypera");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");
        Assert.True(File.Exists(hyperaExe), $"Expected host binary at '{hyperaExe}'.");

        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_test_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "Game");
        string erbDir = Path.Combine(gameDir, "ERB");
        string framesDir = Path.Combine(workDir, "frames");
        string bundleFramesDir = Path.Combine(workDir, "bundle_frames");
        string hebBundleFramesDir = Path.Combine(workDir, "heb_bundle_frames");
        Directory.CreateDirectory(erbDir);

        try
        {
            File.WriteAllText(
                Path.Combine(erbDir, "Title.erb"),
                """
                @SYSTEM_TITLE
                PRINTL Hello Hypera World
                PRINTBUTTON "[Start Game]", 1
                WAIT
                QUIT
                """);

            string hebPath = Path.Combine(workDir, "game.heb");
            string hepPath = Path.Combine(workDir, "game.hep");

            // 0. hypera --version prints dynamic assembly version (semver)
            string versionOut = SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "--version"], workDir).Trim();
            Assert.Matches(@"^hypera \d+\.\d+\.\d+", versionOut);

            // 1. hypera compile <dir> -o <out.heb>
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "compile", gameDir, "-o", hebPath], workDir);
            Assert.True(File.Exists(hebPath));
            byte[] hebHeader = File.ReadAllBytes(hebPath)[..BytecodeModuleHeader.SizeInBytes];
            Assert.True(BytecodeModuleHeader.TryRead(hebHeader, out BytecodeModuleHeader parsedHeb));
            Assert.Equal(BytecodeModuleHeader.ExpectedMagic, parsedHeb.Magic);
            Assert.True(parsedHeb.FunctionCount >= 1);

            // 2. hypera pack <dir> -o <out.hep> (emits .hep v2 with Zstd + manifest + SHA-512 trailer)
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "-o", hepPath], workDir);
            Assert.True(File.Exists(hepPath));
            byte[] hepHeader = File.ReadAllBytes(hepPath)[..HepHeaderV2.SizeInBytes];
            Assert.True(HepHeaderV2.TryRead(hepHeader, out HepHeaderV2 parsedHep));
            Assert.Equal(HepHeaderV2.ExpectedMagic, parsedHep.Magic);
            Assert.Equal(HepHeaderV2.CurrentVersion, parsedHep.Version);
            Assert.True(parsedHep.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode));
            Assert.True(parsedHep.Flags.HasFlag(HepV2Flags.HasManifest));

            using (var vfsCheck = new HepArchiveVfs(hepPath))
            {
                Assert.Equal(HepHeaderV2.CurrentVersion, vfsCheck.FormatVersion);
                Assert.True(vfsCheck.HasPrebuiltBytecode);
                Assert.True(vfsCheck.VerifyIntegrityDigest());
                Assert.NotNull(vfsCheck.Manifest);
            }

            // 3. hypera run <out.hep> --headless-frames <framesDir>
            string ansiStdout = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "run", hepPath, "--headless-frames", framesDir, "--input", "1"],
                workDir);
            Assert.Contains("\x1b[", ansiStdout); // TrueColor ANSI escapes emitted
            Assert.Contains("Hello Hypera World", ansiStdout);
            string[] dumpedPngs = Directory.GetFiles(framesDir, "frame_*.png");
            Assert.NotEmpty(dumpedPngs);
            byte[] pngMagic = File.ReadAllBytes(dumpedPngs[0])[..8];
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngMagic);

            // 4. hypera bundle <out.hep> --host <hypera.exe> -o <Game.exe>
            string bundleDir = Path.Combine(workDir, "Dist");
            SuiteTestProcessHelper.CopyDirectoryRecursive(cliBinDir, bundleDir);

            string bundledExeName = OperatingSystem.IsWindows() ? "Game.exe" : "Game";
            string bundledExePath = Path.Combine(bundleDir, bundledExeName);
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "bundle", hepPath, "--host", hyperaExe, "-o", bundledExePath], workDir);
            Assert.True(File.Exists(bundledExePath));

            // Verify exact 24-byte YU-RIS style HYPRBNDL trailer
            byte[] bundledBytes = File.ReadAllBytes(bundledExePath);
            byte[] hostBytes = File.ReadAllBytes(hyperaExe);
            byte[] hepBytes = File.ReadAllBytes(hepPath);
            Assert.Equal(hostBytes.Length + hepBytes.Length + 24, bundledBytes.Length);

            ReadOnlySpan<byte> trailer = bundledBytes.AsSpan(bundledBytes.Length - 24, 24);
            long payloadOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer[0..8]);
            long payloadLength = BinaryPrimitives.ReadInt64LittleEndian(trailer[8..16]);
            Assert.Equal(hostBytes.LongLength, payloadOffset);
            Assert.Equal(hepBytes.LongLength, payloadLength);
            Assert.Equal("HYPRBNDL"u8.ToArray(), trailer[16..24].ToArray());

            // 5. Execute renamed Game.exe directly and verify Program.Main auto-detects HYPRBNDL .hep trailer!
            string stdout = SuiteTestProcessHelper.RunProcess(
                bundledExePath,
                ["--headless-frames", bundleFramesDir, "--input", "1"],
                bundleDir);
            Assert.Contains("Hello Hypera World", stdout);
            Assert.Contains("[Start Game]", stdout);
            Assert.NotEmpty(Directory.GetFiles(bundleFramesDir, "frame_*.png"));

            // 6. Also verify HYPRBNDL roundtrip with direct .heb payload!
            string bundledHebExePath = Path.Combine(bundleDir, OperatingSystem.IsWindows() ? "GameHeb.exe" : "GameHeb");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "bundle", hebPath, "--host", hyperaExe, "-o", bundledHebExePath], workDir);
            string hebStdout = SuiteTestProcessHelper.RunProcess(
                bundledHebExePath,
                ["--headless-frames", hebBundleFramesDir, "--input", "1"],
                bundleDir);
            Assert.Contains("Hello Hypera World", hebStdout);
            Assert.NotEmpty(Directory.GetFiles(hebBundleFramesDir, "frame_*.png"));
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_CompilePackAndRun_PrintAllDiagnosticsSortedWithSummaryAndExitCodeOne()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_diag_test_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "Game");
        string erbDir = Path.Combine(gameDir, "ERB");
        Directory.CreateDirectory(erbDir);

        try
        {
            File.WriteAllText(
                Path.Combine(gameDir, "emuera.config"),
                "ロード時に引数を解析する:YES\n");

            File.WriteAllText(
                Path.Combine(erbDir, "A_Errors.erb"),
                """
                @SYSTEM_TITLE
                CALL B_WARNINGS_AND_ERRORS
                A:0 = UNKNOWN_IN_A
                """);

            File.WriteAllText(
                Path.Combine(erbDir, "B_Errors.erb"),
                """
                @B_WARNINGS_AND_ERRORS
                A:1 == 1
                A:2 = UNKNOWN_IN_B_FIRST
                A:3 = UNKNOWN_IN_B_SECOND
                """);

            string hebOut = Path.Combine(workDir, "should_not_exist.heb");
            string hepOut = Path.Combine(workDir, "should_not_exist.hep");

            // 1. hypera compile prints ALL diagnostics + summary to stderr and exits with code 1
            (int compileExit, _, string compileStderr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "compile", gameDir, "-o", hebOut],
                workDir);
            Assert.Equal(1, compileExit);
            Assert.False(File.Exists(hebOut));
            AssertContainsAllOrderedDiagnostics(compileStderr);

            // 2. hypera pack also catches EmueraCompileException and prints batch diagnostics
            (int packExit, _, string packStderr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "pack", gameDir, "-o", hepOut],
                workDir);
            Assert.Equal(1, packExit);
            Assert.False(File.Exists(hepOut));
            AssertContainsAllOrderedDiagnostics(packStderr);

            // 3. hypera run also catches EmueraCompileException and prints batch diagnostics
            (int runExit, _, string runStderr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                "dotnet",
                [hyperaDll, "run", gameDir],
                workDir);
            Assert.Equal(1, runExit);
            AssertContainsAllOrderedDiagnostics(runStderr);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_CompileAndPack_HonorFunctionNotFoundSkiaRealReduceArgAndJsonOverrides()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_opts_test_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "Game");
        string erbDir = Path.Combine(gameDir, "ERB");
        Directory.CreateDirectory(erbDir);

        try
        {
            File.WriteAllText(
                Path.Combine(erbDir, "Defs.erh"),
                """
                #DIM CONST REDUCE_VAL = GETCONFIG("ロード時に引数を解析する")
                #DIMS CONST FNW_STR = GETCONFIGS("関数が見つからない警告の扱い")
                """);
            File.WriteAllText(
                Path.Combine(erbDir, "Title.erb"),
                """
                @SYSTEM_TITLE
                #DIMF DYNAMIC R = 3.25
                PRINTFORML REDUCE=%TOSTR(REDUCE_VAL)% FNW=%FNW_STR%
                IF 0
                    CALL MISSING_CLI_TARGET
                ENDIF
                QUIT
                """);

            string hebPath = Path.Combine(workDir, "opts.heb");
            string hepPath = Path.Combine(workDir, "opts.hep");

            string compileStdout = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [
                    hyperaDll, "compile", gameDir,
                    "-o", hebPath,
                    "--skia-real",
                    "--reduce-arg-on-load", "yes",
                    "--function-not-found", "display",
                    "--compati-error-line",
                    "--compiler-options-json", "{\"CompatiCallEvent\":true}",
                ],
                workDir);
            Assert.Contains("1 warning(s)", compileStdout, StringComparison.Ordinal);

            BytecodeModule hebMod = BytecodeSerializer.Deserialize(File.ReadAllBytes(hebPath));
            Assert.True(hebMod.CompilerOptions.SkiaRealNumericProfile);
            Assert.Equal(ReduceArgumentOnLoadFlag.YES, hebMod.CompilerOptions.ReduceArgumentOnLoad);
            Assert.Equal(DisplayWarningFlag.DISPLAY, hebMod.CompilerOptions.FunctionNotFoundWarning);
            Assert.True(hebMod.CompilerOptions.CompatiErrorLine);
            Assert.True(hebMod.CompilerOptions.CompatiCallEvent);

            SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [
                    hyperaDll, "pack", gameDir,
                    "-o", hepPath,
                    "--compiled-only",
                    "--skia-real",
                    "--function-not-found=once",
                    "--reduce-arg-on-load=once",
                ],
                workDir);

            using var hep = new HepArchiveVfs(hepPath);
            Assert.Equal(HepHeaderV2.CurrentVersion, hep.FormatVersion);
            Assert.True(hep.HeaderV2!.Value.Flags.HasFlag(HepV2Flags.CompiledOnly));
            Assert.True(hep.Manifest?.CompiledOnly);
            Assert.True(hep.VerifyIntegrityDigest());

            BytecodeModule hepMod = BytecodeSerializer.Deserialize(hep.ReadAllBytes("game.heb"));
            Assert.True(hepMod.CompilerOptions.SkiaRealNumericProfile);
            Assert.Equal(ReduceArgumentOnLoadFlag.ONCE, hepMod.CompilerOptions.ReduceArgumentOnLoad);
            Assert.Equal(DisplayWarningFlag.ONCE, hepMod.CompilerOptions.FunctionNotFoundWarning);

            // Verify runtime execution of folded GETCONFIG / GETCONFIGS values
            string runStdout = SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "run", hebPath], workDir);
            Assert.Contains("REDUCE=0 FNW=DISPLAY", runStdout, StringComparison.Ordinal);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaCli_Run_ExecutesEeSqliteBuiltinsViaWiredSqliteDatabaseBackend()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_sql_test_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "SqlGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "Title.erb"),
                """
                @SYSTEM_TITLE
                SQL_CONNECTION_OPEN "cli_suite_db"
                SQL_EXECUTE_NONQUERY "CREATE TABLE IF NOT EXISTS kv (k TEXT PRIMARY KEY, v INTEGER)"
                SQL_EXECUTE_NONQUERY "INSERT OR REPLACE INTO kv (k, v) VALUES ('answer', 42)"
                A:0 = SQL_EXECUTE_SCALAR_LONG("SELECT v FROM kv WHERE k = 'answer'")
                STR:0 '= SQL_EXECUTE_SCALAR_STRING("SELECT k FROM kv WHERE v = 42")
                CALLF SQL_CLOSE()
                PRINTFORML SQL_CLI_OK:%STR:0%=%TOSTR(A:0)%
                QUIT
                """);

            string dirOut = SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "run", gameDir], workDir);
            Assert.Contains("SQL_CLI_OK:answer=42", dirOut, StringComparison.Ordinal);

            string hepPath = Path.Combine(workDir, "sql_game.hep");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "-o", hepPath], workDir);
            string hepOut = SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "run", hepPath], workDir);
            Assert.Contains("SQL_CLI_OK:answer=42", hepOut, StringComparison.Ordinal);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    private static void AssertContainsAllOrderedDiagnostics(string stderr)
    {
        Assert.Contains("ERA1426", stderr);
        Assert.Contains("ERA1555", stderr);
        Assert.Contains("UNKNOWN_IN_A", stderr);
        Assert.Contains("UNKNOWN_IN_B_FIRST", stderr);
        Assert.Contains("UNKNOWN_IN_B_SECOND", stderr);
        Assert.Contains("[hypera] Compilation failed: 3 error(s), 1 warning(s) across 2 file(s).", stderr);

        // Severity ordering: errors sorted before warning; file ordering: A_Errors before B_Errors
        int idxA = stderr.IndexOf("UNKNOWN_IN_A", StringComparison.Ordinal);
        int idxB1 = stderr.IndexOf("UNKNOWN_IN_B_FIRST", StringComparison.Ordinal);
        int idxB2 = stderr.IndexOf("UNKNOWN_IN_B_SECOND", StringComparison.Ordinal);
        int idxWarn = stderr.IndexOf("ERA1555", StringComparison.Ordinal);

        Assert.True(idxA >= 0 && idxB1 > idxA && idxB2 > idxB1 && idxWarn > idxB2,
            $"Unexpected diagnostic ordering in stderr:\n{stderr}");
    }
}
