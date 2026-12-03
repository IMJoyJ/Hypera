using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Persistence;
using Hypera.Tests.Hosts;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Integration;

public sealed class CliFullPipelineBundleTests
{
    static CliFullPipelineBundleTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void HyperaCli_EndToEnd_BinaryIdenticalHeb_HepV2Pack_AndHyprBndlExecution()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_e2e_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "EraSampleGame");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            Encoding sjis = Encoding.GetEncoding(932);
            File.WriteAllText(
                Path.Combine(gameDir, "CSV", "GameBase.csv"),
                "コード,4242\nバージョン,1000\nタイトル,Hypera E2E Era\n",
                sjis);
            File.WriteAllText(
                Path.Combine(gameDir, "emuera.config"),
                "ウィンドウ幅:320\nウィンドウ高さ:240\n",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "Title.erb"),
                """
                @SYSTEM_TITLE
                PRINTL Hypera E2E Title
                PRINTBUTTON "[Quit]", 999
                INPUT
                QUIT
                """,
                Encoding.UTF8);

            string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
            string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
            string hyperaExe = Path.Combine(cliBinDir, OperatingSystem.IsWindows() ? "hypera.exe" : "hypera");
            string cliHebPath = Path.Combine(workDir, "cli_game.heb");
            string hepPath = Path.Combine(workDir, "era_sample.hep");

            // 1. hypera compile produces byte-identical .heb to Core ErbProjectCompiler + BytecodeSerializer
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "compile", gameDir, "-o", cliHebPath], workDir);
            byte[] cliHebBytes = File.ReadAllBytes(cliHebPath);
            using (var dirVfs = new PhysicalDirectoryVfs(gameDir))
            {
                BytecodeModule coreModule = ErbProjectCompiler.Compile(dirVfs);
                byte[] coreHebBytes = BytecodeSerializer.Serialize(coreModule);
                Assert.Equal(coreHebBytes, cliHebBytes);
            }

            // 2. hypera pack emits valid .hep v2 with embedded bytecode & passing SHA-512 integrity digest
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "pack", gameDir, "-o", hepPath], workDir);
            Assert.True(File.Exists(hepPath));
            using (var hepVfs = new HepArchiveVfs(hepPath))
            {
                Assert.Equal(HepHeaderV2.CurrentVersion, hepVfs.FormatVersion);
                Assert.True(hepVfs.HasPrebuiltBytecode);
                Assert.True(hepVfs.VerifyIntegrityDigest());
                Assert.Equal("Hypera E2E Era", hepVfs.Manifest?.Title);
            }

            // 3. hypera bundle appends 24-byte HYPRBNDL trailer and bundled executable renders PNG frames
            string distDir = Path.Combine(workDir, "Dist");
            string bundleFramesDir = Path.Combine(workDir, "BundleFrames");
            SuiteTestProcessHelper.CopyDirectoryRecursive(cliBinDir, distDir);

            string bundledExe = Path.Combine(distDir, OperatingSystem.IsWindows() ? "EraSampleGame.exe" : "EraSampleGame");
            SuiteTestProcessHelper.RunProcess("dotnet", [hyperaDll, "bundle", hepPath, "--host", hyperaExe, "-o", bundledExe], workDir);
            Assert.True(File.Exists(bundledExe));

            byte[] exeBytes = File.ReadAllBytes(bundledExe);
            Assert.Equal("HYPRBNDL"u8.ToArray(), exeBytes[^8..]);

            string stdout = SuiteTestProcessHelper.RunProcess(
                bundledExe,
                ["--headless-frames", bundleFramesDir, "--input", "999"],
                distDir);
            Assert.Contains("Hypera E2E Title", stdout);
            string[] frames = Directory.GetFiles(bundleFramesDir, "frame_*.png");
            Assert.NotEmpty(frames);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, File.ReadAllBytes(frames[0])[..8]);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }
}
