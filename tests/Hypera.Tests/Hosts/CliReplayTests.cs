using System.Text;
using Hypera.Persistence.Replay;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class CliReplayTests
{
    [Fact]
    public void HyperaCli_RunRecordReplay_ThenInfoVerifyPlaySeekAndTrim_EndToEnd()
    {
        string cliBinDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        Assert.True(File.Exists(hyperaDll), $"Expected hypera.dll at '{hyperaDll}'.");

        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_replay_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "Game");
        string hrepPath = Path.Combine(workDir, "session.hrp");
        string trimmedPath = Path.Combine(workDir, "minimal.hrp");
        string framesDir = Path.Combine(workDir, "frames");

        try
        {
            Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
            File.WriteAllText(
                Path.Combine(gameDir, "CSV", "GameBase.csv"),
                "タイトル,CliReplaySample\nコード,4242\nバージョン,1000\n",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                #DIM DYNAMIC I
                #DIM DYNAMIC SUM = 0
                FOR I, 0, 4
                    RANDOMIZE
                    SUM += RAND(1000)
                    PRINTFORML TURN={I}|SUM={SUM}|TIME={GETMILLISECOND()}
                    INPUT
                    SUM += RESULT
                NEXT
                PRINTFORML FINAL={SUM}
                QUIT
                """,
                Encoding.UTF8);

            // 1. Record deterministic .hrp via hypera run --seed --record-replay
            string runOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [
                    hyperaDll, "run", gameDir,
                    "--seed", "424242",
                    "--record-replay", hrepPath,
                    "--keyframe-interval", "2",
                    "--input", "10",
                    "--input", "20",
                    "--input", "30",
                    "--input", "40",
                ],
                workDir);
            Assert.True(File.Exists(hrepPath), $"Expected replay tape at '{hrepPath}'. Output:\n{runOut}");

            ReplayHeader peeked;
            using (var fs = File.OpenRead(hrepPath))
            {
                peeked = ReplayCodec.PeekHeader(fs);
            }

            Assert.Equal("CliReplaySample", peeked.GameTitle);
            Assert.Equal(424242L, peeked.InitialRandomSeed);
            Assert.Equal(4, peeked.InputEventCount);
            Assert.True(peeked.KeyframeCount >= 2);

            // 2. hypera replay info
            string infoOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "replay", "info", hrepPath],
                workDir);
            Assert.Contains("CliReplaySample", infoOut, StringComparison.Ordinal);
            Assert.Contains(".hrp v", infoOut, StringComparison.Ordinal);
            Assert.Contains("424242", infoOut, StringComparison.Ordinal);

            // 3. hypera replay verify
            string verifyOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "replay", "verify", gameDir, hrepPath],
                workDir);
            Assert.Contains("Replay verification PASSED", verifyOut, StringComparison.Ordinal);
            Assert.Contains("digestMatched=True", verifyOut, StringComparison.Ordinal);

            // 4. hypera replay play --seek 2 --headless-frames
            string playOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "replay", "play", gameDir, hrepPath, "--seek", "2", "--headless-frames", framesDir],
                workDir);
            Assert.Contains("Seek landed at input 2/4", playOut, StringComparison.Ordinal);
            string[] pngs = Directory.GetFiles(framesDir, "*.png");
            Assert.NotEmpty(pngs);
            Assert.True(new FileInfo(pngs[0]).Length > 100);

            // 5. hypera replay trim -> verify trimmed minimal repro
            string trimOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "replay", "trim", hrepPath, "-o", trimmedPath, "--tail-inputs", "2"],
                workDir);
            Assert.True(File.Exists(trimmedPath), $"Expected trimmed repro at '{trimmedPath}'. Output:\n{trimOut}");

            string verifyTrimOut = SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "replay", "verify", gameDir, trimmedPath],
                workDir);
            Assert.Contains("Replay verification PASSED", verifyTrimOut, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try
                {
                    Directory.Delete(workDir, recursive: true);
                }
                catch
                {
                }
            }
        }
    }
}
