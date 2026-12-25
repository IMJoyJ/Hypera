using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Hosts;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Integration;

public sealed class ShowcaseCompatPluginTests
{
    [Fact]
    public void ShowcaseCompatPackAndCinemaPatch_CheckPackLinkWrapAndShareStateCleanly()
    {
        string repoRoot = SuiteTestProcessHelper.FindRepoRoot(AppContext.BaseDirectory)
            ?? throw new DirectoryNotFoundException("Could not locate Hypera repository root.");
        string samplesRoot = Path.Combine(repoRoot, "samples", "plugins");
        string compatPackDir = Path.Combine(samplesRoot, "hypera.compat-pack");
        string cinemaDir = Path.Combine(samplesRoot, "hypera.compat-cinema");

        // 1. Validate both reference plugin folders with zero errors and zero warnings
        PluginLoadResult checkBase = PluginPackage.Check(compatPackDir);
        Assert.NotNull(checkBase.Package);
        Assert.Empty(checkBase.Problems.Where(static d => d.Severity >= Diagnostics.DiagnosticSeverity.Warning));

        PluginLoadResult checkCinema = PluginPackage.Check(cinemaDir);
        Assert.NotNull(checkCinema.Package);
        Assert.Empty(checkCinema.Problems.Where(static d => d.Severity >= Diagnostics.DiagnosticSeverity.Warning));

        // 2. Roundtrip both into deterministic .hpx bytes and link onto a game
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_showcase_compat_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(workDir, "plugins"));
        try
        {
            string baseHpx = Path.Combine(workDir, "plugins", "hypera.compat-pack.hpx");
            string cinemaHpx = Path.Combine(workDir, "plugins", "hypera.compat-cinema.hpx");
            Assert.NotNull(PluginPackageWriter.Pack(compatPackDir, baseHpx).Package);
            Assert.NotNull(PluginPackageWriter.Pack(cinemaDir, cinemaHpx).Package);

            File.WriteAllText(
                Path.Combine(workDir, "ERB", "EXTENSIONS.ERH"),
                """
                #HPR_INSTR COMPAT_FADE_OUT(INT color?, INT ms?)
                #HPR_INSTR COMPAT_FADE_IN(INT ms?)
                #HPR_INSTR COMPAT_SCREEN_FLASH(INT color?, INT ms?)
                #HPR_FUNC COMPAT_FADE_COUNT()
                #HPR_INSTR COMPAT_OUTLINE_SET(INT color, INT width?)
                #HPR_INSTR COMPAT_OUTLINE_RESET()
                #HPR_INSTR COMPAT_TEXT_BG_SET(INT color, INT opacity?)
                #HPR_INSTR COMPAT_TEXT_BG_RESET()
                #HPR_INSTR COMPAT_BG_TRANSFORM(INT depth, INT x, INT y, INT scale?, INT degrees?, INT opacity?)
                #HPR_INSTR COMPAT_BG_RESET(INT depth)
                #HPR_INSTR COMPAT_BGM_FADE(INT volume, INT ms?)
                #HPR_FUNC COMPAT_IS_BGM_PLAYING()
                """);

            File.WriteAllText(
                Path.Combine(workDir, "ERB", "TITLE.ERB"),
                """
                @SYSTEM_TITLE
                COMPAT_OUTLINE_SET 0x112233, 3
                COMPAT_TEXT_BG_SET 0x334455, 180
                PRINTL Styled Headline
                COMPAT_OUTLINE_RESET
                COMPAT_TEXT_BG_RESET
                COMPAT_BG_TRANSFORM 1, 10, 20, 125, 15, 200
                COMPAT_BGM_FADE 50, 200
                COMPAT_FADE_OUT 0x000000
                PRINTFORML FADES={COMPAT_FADE_COUNT()} BGM={COMPAT_IS_BGM_PLAYING()}
                QUIT
                """);

            using var vfs = new PhysicalDirectoryVfs(workDir);
            PluginCatalog catalog = PluginCatalog.Scan([PluginSource.FromPackage(vfs, "plugins")]);
            Assert.Empty(catalog.Broken);

            PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, PluginSettings.Empty, PluginPolicy.Default);
            Assert.Equal(2, resolution.Packages.Length);
            Assert.Empty(resolution.LeftOut);

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
            {
                AutoStartSystemFlow = true,
                Plugins = resolution.Packages,
                PluginPolicy = PluginPolicy.Default,
                HostEnvironment = new HyperaEnvironment("desktop", PluginsAllowed: true),
            });

            for (int i = 0; i < 64 && host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
            {
                host.Engine.Step(200_000);
            }

            Assert.Null(host.Engine.FaultException);
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Status);

            // Verify cinema patch wrapped COMPAT_FADE_OUT -> sepia 0x1A120B (RRGGBBAA 0x1A120BFF) & 600ms duration!
            ColorTransition? overlay = host.Engine.ConsoleBuffer.Overlay;
            Assert.NotNull(overlay);
            Assert.Equal(600, overlay!.DurationMs);
            Assert.Equal(0x1A120BFFu, overlay.ToRgba);

            // Verify shared state counter incremented and audio state queried cleanly
            string text = string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines());
            Assert.Contains("Styled Headline", text);
            Assert.Contains("FADES=1 BGM=0", text);

            // Verify text outline & background style recorded on Styled Headline part (RRGGBBAA)
            ConsoleScene scene = host.Engine.ConsoleBuffer.CaptureScene();
            ConsoleRenderPart styledPart = scene.VisibleLines
                .SelectMany(static l => l.Parts)
                .First(static p => p.Text is not null && p.Text.Contains("Styled Headline", StringComparison.Ordinal));
            Assert.Equal(3, styledPart.OutlineWidth);
            Assert.Equal(0x112233FFu, styledPart.OutlineColorRgba);
            Assert.Equal(0x334455B4u, styledPart.BackgroundRgba);

            // Verify BindingReport recorded both wraps and cross-state sharing
            Assert.Contains(host.Binding.Wraps, static w => w.Target == "COMPAT_FADE_OUT" && w.Plugins.Contains("hypera.compat-cinema"));
            Assert.Contains(host.Binding.CrossStateAccess, static a => a.PluginId == "hypera.compat-cinema" && a.State == "hypera.compat-pack");
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }
}
