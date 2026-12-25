using System.IO;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Packager.Tests;

public sealed class PackagerPluginTests
{
    private const string SampleManifest = """
        {
          "schema": 1,
          "id": "demo.greet",
          "version": "1.0.0",
          "name": "Demo Greet",
          "engine": "6.0",
          "instructions": [
            { "name": "DEMO_HELLO", "params": [], "returns": "STR", "handler": "DO_HELLO" }
          ]
        }
        """;

    private const string SampleErb = """
        @DO_HELLO
        #FUNCTIONS
        RETURNF "hello from shipped plugin"
        """;

    [Fact]
    public void CliArgs_ParsesNoPluginsAndIncludePluginsAndRejectsConflict()
    {
        PackagerLaunchOptions def = PackagerCliArgs.Parse(["--cli-pack", "C:\\Game"]);
        Assert.Equal(PackagerLaunchMode.CliPack, def.Mode);
        Assert.True(def.IncludePlugins);

        PackagerLaunchOptions disabled = PackagerCliArgs.Parse(["--cli-pack", "C:\\Game", "--no-plugins"]);
        Assert.Equal(PackagerLaunchMode.CliPack, disabled.Mode);
        Assert.False(disabled.IncludePlugins);

        PackagerLaunchOptions conflict = PackagerCliArgs.Parse(["--cli-pack", "C:\\Game", "--no-plugins", "--include-plugins"]);
        Assert.Equal(PackagerLaunchMode.InvalidCli, conflict.Mode);
        Assert.Contains("--no-plugins", conflict.CliErrorMessage);
    }

    [Fact]
    public void ExecutePack_CompilesShippedPluginFolderIntoHpxAndStripsRawSources()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_packager_plugin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string gameDir = Path.Combine(workDir, "Game");
            WriteFile(gameDir, "ERB/EXT.ERH", "#HPR_FUNCS DEMO_HELLO()\n");
            WriteFile(gameDir, "ERB/TITLE.ERB", "@SYSTEM_TITLE\nPRINTFORML %DEMO_HELLO()%\nQUIT\n");
            WriteFile(gameDir, "plugins/demo.greet/plugin.json", SampleManifest);
            WriteFile(gameDir, "plugins/demo.greet/ERB/GREET.ERB", SampleErb);

            string outHep = Path.Combine(workDir, "game.hep");
            PackResult result = PackagerService.ExecutePack(new PackRequest(
                SourceDirectory: gameDir,
                OutputHepPath: outHep,
                CompiledOnly: true,
                IncludePlugins: true));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(1, result.PackedPluginCount);

            string summaryEn = DiagnosticFormatter.FormatResult(result, "en");
            string summaryZh = DiagnosticFormatter.FormatResult(result, "zh-CN");
            string summaryJa = DiagnosticFormatter.FormatResult(result, "ja");
            Assert.Contains("1 shipped (.hpx)", summaryEn);
            Assert.Contains("1 个 (.hpx)", summaryZh);
            Assert.Contains("1 件 (.hpx)", summaryJa);

            using var archive = new HepArchiveVfs(outHep);
            Assert.True(archive.FileExists("plugins/demo.greet.hpx"));
            Assert.False(archive.FileExists("plugins/demo.greet/plugin.json"));
            Assert.False(archive.FileExists("plugins/demo.greet/ERB/GREET.ERB"));

            // Verify shipped plugin executes end-to-end when scanned from packed .hep
            PluginCatalog catalog = PluginCatalog.Scan([PluginSource.FromPackage(archive)]);
            Assert.Empty(catalog.Broken);
            PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, PluginSettings.Empty, PluginPolicy.Default);
            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(archive, options: new HyperaGameLoadOptions
            {
                AutoStartSystemFlow = true,
                Plugins = resolution.Packages,
                HostEnvironment = new HyperaEnvironment("desktop", PluginsAllowed: true),
            });

            for (int i = 0; i < 64 && host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
            {
                host.Engine.Step(100_000);
            }

            Assert.Null(host.Engine.FaultException);
            Assert.Contains("hello from shipped plugin", string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines()));
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ExecutePack_FailsOnBrokenShippedPlugin_AndSucceedsWhenIncludePluginsIsFalse()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_packager_broken_plugin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string gameDir = Path.Combine(workDir, "Game");
            WriteFile(gameDir, "ERB/TITLE.ERB", "@SYSTEM_TITLE\nPRINTL OK\nQUIT\n");
            WriteFile(gameDir, "plugins/valid.one/plugin.json", SampleManifest);
            WriteFile(gameDir, "plugins/valid.one/ERB/GREET.ERB", SampleErb);
            WriteFile(gameDir, "plugins/broken.draft/ERB/DRAFT.ERB", "@DRAFT\nPRINTL bad\n");

            string failHep = Path.Combine(workDir, "fail.hep");
            PackResult failed = PackagerService.ExecutePack(new PackRequest(
                SourceDirectory: gameDir,
                OutputHepPath: failHep,
                CompiledOnly: true,
                IncludePlugins: true));

            Assert.False(failed.Success);
            Assert.True(failed.ErrorCount > 0);
            Assert.Contains(failed.Diagnostics, static d => d.Code == "HPX1108");
            Assert.False(File.Exists(failHep));

            string okHep = Path.Combine(workDir, "no-plugins.hep");
            PackResult stripped = PackagerService.ExecutePack(new PackRequest(
                SourceDirectory: gameDir,
                OutputHepPath: okHep,
                CompiledOnly: true,
                IncludePlugins: false));

            Assert.True(stripped.Success, stripped.ErrorMessage);
            Assert.Equal(0, stripped.PackedPluginCount);
            using var archive = new HepArchiveVfs(okHep);
            Assert.False(archive.FileExists("plugins/valid.one.hpx"));
            Assert.False(archive.FileExists("plugins/valid.one/plugin.json"));
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        string path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
