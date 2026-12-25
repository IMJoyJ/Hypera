using System.Diagnostics;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class StandaloneHostTests
{
    [Fact]
    public void HyperaStandalone_EndToEnd_SideBySideHep_Overlay_HyprBndl_Sqlite_AndDiagnostics()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string cliBinDir = SuiteTestProcessHelper.LocateProjectBinDirectory("Hypera.Cli", "hypera.dll");
        string standaloneBinDir = SuiteTestProcessHelper.LocateProjectBinDirectory("Hypera.Standalone", "Hypera.Standalone.exe");
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        string standaloneExeSrc = Path.Combine(standaloneBinDir, "Hypera.Standalone.exe");

        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_standalone_e2e_{Guid.NewGuid():N}");
        string sourceDir = Path.Combine(workDir, "GameSource");
        string distDir = Path.Combine(workDir, "Dist");
        string bundleDir = Path.Combine(workDir, "BundleDist");
        string brokenDir = Path.Combine(workDir, "BrokenGame");

        try
        {
            Directory.CreateDirectory(Path.Combine(sourceDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(sourceDir, "CSV"));
            Directory.CreateDirectory(Path.Combine(sourceDir, "資料"));

            File.WriteAllText(
                Path.Combine(sourceDir, "CSV", "GameBase.csv"),
                "コード,9001\nバージョン,1000\nタイトル,StandaloneTestGame\n");
            File.WriteAllText(
                Path.Combine(sourceDir, "emuera.config"),
                "ウィンドウ幅:800\nウィンドウ高さ:600\nLOADTEXTとSAVETEXTで使える拡張子:txt\n");
            File.WriteAllText(
                Path.Combine(sourceDir, "資料", "readme_doc.txt"),
                "excluded doc");
            File.WriteAllText(
                Path.Combine(sourceDir, "ERB", "Title.erb"),
                """
                @SYSTEM_TITLE
                PRINTL === StandaloneTestGame ===
                PRINTL [0] Begin Adventure
                PRINTL [1] Quit
                INPUT
                IF RESULT == 0
                    SQL_CONNECTION_OPEN "standalone_db"
                    SQL_EXECUTE_NONQUERY "CREATE TABLE IF NOT EXISTS runlog (id INTEGER PRIMARY KEY, note TEXT)"
                    SQL_EXECUTE_NONQUERY "INSERT OR REPLACE INTO runlog (id, note) VALUES (1, 'SQL_STANDALONE_OK')"
                    STR:0 '= SQL_EXECUTE_SCALAR_STRING("SELECT note FROM runlog WHERE id = 1")
                    CALLF SQL_CLOSE()
                    PRINTFORML Adventure Started! %STR:0%
                    SAVETEXT "saved_from_standalone", "standalone_out.txt"
                    WAIT
                ENDIF
                QUIT
                """);

            // 1. Build a clean distribution folder with renamed MyEraGame.exe + MyEraGame.hep (compiled-only v2)
            SuiteTestProcessHelper.CopyDirectoryRecursive(standaloneBinDir, distDir);
            string renamedExe = Path.Combine(distDir, "MyEraGame.exe");
            File.Copy(Path.Combine(distDir, "Hypera.Standalone.exe"), renamedExe, overwrite: true);

            string sideBySideHep = Path.Combine(distDir, "MyEraGame.hep");
            SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [hyperaDll, "pack", sourceDir, "-o", sideBySideHep, "--compiled-only", "--exclude", "資料"],
                workDir);

            using (var checkVfs = new HepArchiveVfs(sideBySideHep))
            {
                Assert.Equal(HepHeaderV2.CurrentVersion, checkVfs.FormatVersion);
                Assert.True(checkVfs.HeaderV2!.Value.Flags.HasFlag(HepV2Flags.CompiledOnly));
                Assert.True(checkVfs.VerifyIntegrityDigest());
                Assert.True(checkVfs.FileExists("game.heb"));
                Assert.False(checkVfs.FileExists("ERB/Title.erb"));
                Assert.False(checkVfs.FileExists("資料/readme_doc.txt"));
            }

            // 2. Launch MyEraGame.exe with NO path argument -> auto-discovers MyEraGame.hep and runs SQL_*!
            string smokePng1 = Path.Combine(workDir, "smoke1.png");
            string stdout1 = SuiteTestProcessHelper.RunProcess(
                renamedExe,
                ["--headless-smoke", smokePng1, "--input", "0"],
                distDir);
            Assert.Contains("SMOKE_OK TargetKind=HepArchive Prebuilt=True", stdout1);
            Assert.Contains("TITLE=StandaloneTestGame 1.000", stdout1);
            Assert.Contains("Adventure Started! SQL_STANDALONE_OK", stdout1);
            Assert.Contains("Size=800x600", stdout1);
            Assert.True(File.Exists(smokePng1));
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, File.ReadAllBytes(smokePng1)[..4]);

            // Verify SAVETEXT persisted right next to MyEraGame.exe!
            string savedTextPath = Path.Combine(distDir, "standalone_out.txt");
            Assert.True(File.Exists(savedTextPath), "Expected SAVETEXT output next to MyEraGame.exe");
            Assert.Contains("saved_from_standalone", File.ReadAllText(savedTextPath));

            // 3. External overlay: drop an overriding emuera.config next to MyEraGame.exe -> viewport changes to 960x640!
            File.WriteAllText(Path.Combine(distDir, "emuera.config"), "ウィンドウ幅:960\nウィンドウ高さ:640\n");
            string smokePngOverlay = Path.Combine(workDir, "smoke_overlay.png");
            string stdoutOverlay = SuiteTestProcessHelper.RunProcess(renamedExe, ["--headless-smoke", smokePngOverlay], distDir);
            Assert.Contains("Size=960x640", stdoutOverlay);

            // 4. Single-file HYPRBNDL bundle with Hypera.Standalone.exe as host!
            SuiteTestProcessHelper.CopyDirectoryRecursive(standaloneBinDir, bundleDir);
            string bundledExe = Path.Combine(bundleDir, "BundledStandalone.exe");
            SingleFileBundleCodec.PackBundle(sideBySideHep, standaloneExeSrc, bundledExe);
            string smokePngBundle = Path.Combine(workDir, "smoke_bundle.png");
            string stdoutBundle = SuiteTestProcessHelper.RunProcess(bundledExe, ["--headless-smoke", smokePngBundle], bundleDir);
            Assert.Contains("SMOKE_OK TargetKind=EmbeddedBundle Prebuilt=True", stdoutBundle);
            Assert.Contains("StandaloneTestGame", stdoutBundle);
            Assert.True(File.Exists(smokePngBundle));

            // 5. Broken raw ERB folder -> exits with code 1 and prints diagnostics!
            Directory.CreateDirectory(Path.Combine(brokenDir, "ERB"));
            File.WriteAllText(Path.Combine(brokenDir, "emuera.config"), "ロード時に引数を解析する:YES\n");
            File.WriteAllText(Path.Combine(brokenDir, "ERB", "Bad.erb"), "@SYSTEM_TITLE\nA:0 = UNDEFINED_SYMBOL_XYZ\n");
            (int badExit, _, string badStderr) = SuiteTestProcessHelper.RunProcessCapturingExit(
                standaloneExeSrc,
                [brokenDir, "--headless-smoke", Path.Combine(workDir, "never.png")],
                workDir);
            Assert.Equal(1, badExit);
            Assert.Contains("ERA1426", badStderr);
            Assert.Contains("UNDEFINED_SYMBOL_XYZ", badStderr);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaStandalone_SizableWindowDisabledInConfig_PreservesGetConfigParity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string standaloneBinDir = SuiteTestProcessHelper.LocateProjectBinDirectory("Hypera.Standalone", "Hypera.Standalone.exe");
        string standaloneExe = Path.Combine(standaloneBinDir, "Hypera.Standalone.exe");
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_standalone_sizable_{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(Path.Combine(workDir, "CSV"));
            Directory.CreateDirectory(Path.Combine(workDir, "ERB"));
            File.WriteAllText(
                Path.Combine(workDir, "CSV", "GameBase.csv"),
                "コード,9002\nバージョン,1000\nタイトル,FixedWindowConfigGame\n");
            File.WriteAllText(
                Path.Combine(workDir, "CSV", "_default.config"),
                "ウィンドウ幅:800\nウィンドウ高さ:600\nウィンドウの高さを可変にする:NO\n");
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Title.erb"),
                """
                @SYSTEM_TITLE
                PRINTFORML SIZABLE_FLAG={GETCONFIG("ウィンドウの高さを可変にする")}
                QUIT
                """);

            string smokePng = Path.Combine(workDir, "smoke.png");
            string stdout = SuiteTestProcessHelper.RunProcess(standaloneExe, [workDir, "--headless-smoke", smokePng], workDir);
            Assert.Contains("SMOKE_OK", stdout);
            Assert.Contains("SIZABLE_FLAG=0", stdout);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaStandalone_TrilingualLocales_HaveIdenticalKeysAndPhaseAEntries()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Hypera.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        string localesDir = Path.Combine(dir!.FullName, "src", "Hypera.Standalone", "Locales");
        string[] codes = ["en", "ja", "zh-CN"];
        var keySets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (string code in codes)
        {
            string path = Path.Combine(localesDir, $"{code}.json");
            Assert.True(File.Exists(path), $"Missing Standalone locale file: {path}");
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (System.Text.Json.JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != System.Text.Json.JsonValueKind.String)
                {
                    continue;
                }

                Assert.True(keys.Add(prop.Name), $"Duplicate locale key '{prop.Name}' in {code}.json");
                Assert.False(string.IsNullOrWhiteSpace(prop.Value.GetString()), $"Empty locale value for '{prop.Name}' in {code}.json");
            }

            Assert.Contains("standalone.menu.view.filter.lcdGrid", keys);
            Assert.Contains("standalone.menu.debug.variableEditor", keys);
            Assert.Contains("standalone.debug.sideConsolePrompt", keys);
            Assert.Contains("standalone.varEditor.disclaimer", keys);
            Assert.Contains("standalone.settings.windowTitle.section", keys);
            Assert.Contains("standalone.settings.windowTitle.followGame", keys);
            Assert.Contains("standalone.settings.windowTitle.custom", keys);
            Assert.Contains("standalone.settings.windowTitle.placeholder", keys);
            Assert.Contains(".hrp", doc.RootElement.GetProperty("standalone.replay.dialog.filter").GetString());
            Assert.DoesNotContain(".hrep", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
            keySets[code] = keys;
        }

        Assert.True(keySets["en"].SetEquals(keySets["ja"]), "Standalone en.json and ja.json keys differ.");
        Assert.True(keySets["en"].SetEquals(keySets["zh-CN"]), "Standalone en.json and zh-CN.json keys differ.");
    }

    [Fact]
    public void HyperaStandalone_DirectoryTarget_HitsCompileCacheAcrossLaunches()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string standaloneBinDir = SuiteTestProcessHelper.LocateProjectBinDirectory("Hypera.Standalone", "Hypera.Standalone.exe");
        string standaloneExe = Path.Combine(standaloneBinDir, "Hypera.Standalone.exe");
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_standalone_cache_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "Game");
        string cacheDir = Path.Combine(workDir, "Cache");
        try
        {
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
            File.WriteAllText(
                Path.Combine(gameDir, "CSV", "GameBase.csv"),
                "コード,8801\nバージョン,1000\nタイトル,Standalone Cache Test\n");
            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "Title.erb"),
                """
                @SYSTEM_TITLE
                PRINTL CACHE_HELLO_42
                QUIT
                """);

            string RunSmoke(string pngName)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = standaloneExe,
                    WorkingDirectory = workDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add(gameDir);
                psi.ArgumentList.Add("--headless-smoke");
                psi.ArgumentList.Add(Path.Combine(workDir, pngName));
                psi.Environment["HYPERA_COMPILE_CACHE_DIR"] = cacheDir;

                using Process proc = Process.Start(psi)
                    ?? throw new InvalidOperationException("Failed to launch Hypera.Standalone.exe");
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                Assert.True(proc.WaitForExit(30_000), "Hypera.Standalone.exe timed out.");
                Assert.True(proc.ExitCode == 0, $"Exit={proc.ExitCode}\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
                return stdout;
            }

            string firstOut = RunSmoke("smoke1.png");
            Assert.Contains("SMOKE_OK", firstOut, StringComparison.Ordinal);
            Assert.Contains("CompileCache=False", firstOut, StringComparison.Ordinal);
            Assert.Contains("CACHE_HELLO_42", firstOut, StringComparison.Ordinal);
            Assert.Equal(2, Directory.GetFiles(cacheDir, "*.hycc").Length);

            string secondOut = RunSmoke("smoke2.png");
            Assert.Contains("SMOKE_OK", secondOut, StringComparison.Ordinal);
            Assert.Contains("CompileCache=True", secondOut, StringComparison.Ordinal);
            Assert.Contains("CACHE_HELLO_42", secondOut, StringComparison.Ordinal);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HyperaStandalone_NativePlugins_ShippedExternalWrapAndPolicyRoundtrip()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string cliBinDir = SuiteTestProcessHelper.LocateProjectBinDirectory("Hypera.Cli", "hypera.dll");
        string standaloneBinDir = SuiteTestProcessHelper.LocateProjectBinDirectory("Hypera.Standalone", "Hypera.Standalone.exe");
        string hyperaDll = Path.Combine(cliBinDir, "hypera.dll");
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_standalone_plugins_{Guid.NewGuid():N}");
        string sourceDir = Path.Combine(workDir, "GameSource");
        string distDir = Path.Combine(workDir, "Dist");

        try
        {
            Directory.CreateDirectory(Path.Combine(sourceDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(sourceDir, "plugins", "alice.lantern", "ERB"));

            File.WriteAllText(Path.Combine(sourceDir, "ERB", "EXTENSIONS.ERH"), "#HPR_FUNCS MOOD_NAME(INT level)\n");
            File.WriteAllText(
                Path.Combine(sourceDir, "ERB", "Title.erb"),
                """
                @SYSTEM_TITLE
                PRINTFORML HOST=%HPR_ENV_HOST% PLUGINS={HPR_ENV_PLUGINS}
                IF HPR_HASINSTR("MOOD_NAME")
                    PRINTFORML MOOD=%MOOD_NAME(1)%
                ELSE
                    PRINTL MOOD=none
                ENDIF
                QUIT
                """);
            File.WriteAllText(
                Path.Combine(sourceDir, "plugins", "alice.lantern", "plugin.json"),
                """
                {
                  "schema": 1,
                  "id": "alice.lantern",
                  "version": "1.0.0",
                  "name": "Lantern",
                  "engine": "6.0",
                  "instructions": [
                    { "name": "MOOD_NAME", "params": ["INT level"], "returns": "STR", "handler": "LANTERN_MOOD" }
                  ]
                }
                """);
            File.WriteAllText(
                Path.Combine(sourceDir, "plugins", "alice.lantern", "ERB", "LANTERN.ERB"),
                """
                @LANTERN_MOOD(ARG)
                #FUNCTIONS
                RETURNF ARG > 0 ? "at ease" # "gloomy"
                """);

            SuiteTestProcessHelper.CopyDirectoryRecursive(standaloneBinDir, distDir);
            string exePath = Path.Combine(distDir, "PluginGame.exe");
            File.Copy(Path.Combine(distDir, "Hypera.Standalone.exe"), exePath, overwrite: true);
            string hepPath = Path.Combine(distDir, "PluginGame.hep");

            SuiteTestProcessHelper.RunProcess(
                "dotnet", [hyperaDll, "pack", sourceDir, "--compiled-only", "-o", hepPath], workDir);

            // 1. Run with shipped .hpx plugin only (auto-discovers PluginGame.hep & creates plugins.json)
            string out1 = SuiteTestProcessHelper.RunProcess(
                exePath,
                ["--headless-smoke", Path.Combine(workDir, "s1.png"), "--no-global-plugins"],
                distDir);
            Assert.Contains("SMOKE_OK TargetKind=HepArchive Prebuilt=True", out1);
            Assert.Contains("NativePlugins=1", out1);
            Assert.Contains("PLUGINS Active=1 Broken=0 LeftOut=0 Ids=alice.lantern", out1);
            Assert.Contains("HOST=desktop PLUGINS=1", out1);
            Assert.Contains("MOOD=at ease", out1);
            string settingsPath = Path.Combine(distDir, "plugins.json");
            Assert.True(File.Exists(settingsPath), "Expected Standalone to persist plugins.json upon discovering plugins.");

            // 2. Drop external wrap plugin bob.candle into <SaveDirectory>/plugins -> wraps shipped alice.lantern!
            string candleDir = Path.Combine(distDir, "plugins", "bob.candle");
            Directory.CreateDirectory(Path.Combine(candleDir, "ERB"));
            File.WriteAllText(
                Path.Combine(candleDir, "plugin.json"),
                """
                {
                  "schema": 1,
                  "id": "bob.candle",
                  "version": "1.0.0",
                  "name": "Candle",
                  "engine": "6.1",
                  "requires": { "alice.lantern": "1.0" },
                  "wraps": [
                    { "target": "MOOD_NAME", "handler": "CANDLE_MOOD" }
                  ]
                }
                """);
            File.WriteAllText(
                Path.Combine(candleDir, "ERB", "CANDLE.ERB"),
                """
                @CANDLE_MOOD(LEVEL)
                #FUNCTIONS
                #DIM LEVEL
                HPR_CALL_BASE LEVEL
                RETURNF RESULTS + " by candlelight"
                """);

            string out2 = SuiteTestProcessHelper.RunProcess(
                exePath,
                ["--headless-smoke", Path.Combine(workDir, "s2.png"), "--no-global-plugins"],
                distDir);
            Assert.Contains("NativePlugins=2", out2);
            Assert.Contains("MOOD=at ease by candlelight", out2);

            // 3. Disable bob.candle in plugins.json -> cleanly falls back to shipped alice.lantern
            File.WriteAllText(
                settingsPath,
                """
                {
                  "plugins": [
                    { "id": "bob.candle", "enabled": false },
                    { "id": "alice.lantern", "enabled": true }
                  ]
                }
                """);
            string out3 = SuiteTestProcessHelper.RunProcess(
                exePath,
                ["--headless-smoke", Path.Combine(workDir, "s3.png"), "--no-global-plugins"],
                distDir);
            Assert.Contains("NativePlugins=1", out3);
            Assert.Contains("MOOD=at ease", out3);
            Assert.DoesNotContain("by candlelight", out3);

            // 4. Disable all plugins via --no-plugins -> HPR_ENV_PLUGINS=0 and MOOD=none
            string out4 = SuiteTestProcessHelper.RunProcess(
                exePath,
                ["--headless-smoke", Path.Combine(workDir, "s4.png"), "--no-global-plugins", "--no-plugins"],
                distDir);
            Assert.Contains("NativePlugins=0", out4);
            Assert.Contains("HOST=desktop PLUGINS=0", out4);
            Assert.Contains("MOOD=none", out4);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }
}
