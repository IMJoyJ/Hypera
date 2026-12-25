using System.Buffers.Binary;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Libretro.Core;
using Hypera.Libretro.Native;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Libretro.Tests;

public sealed class HyperaLibretroV4OptionsTests
{
    private const string MinimalErb = """
        @SYSTEM_TITLE
        PRINTL Libretro v4 test title
        PRINTBUTTON "[0] Continue", 0
        INPUT
        JUMP SYSTEM_TITLE
        """;

    [Fact]
    public void CoreOptions_Definitions_ExposeFrozenV4KeysWithSafeDefaults()
    {
        CoreOptionDefinition allowLargeDef = Assert.Single(
            CoreOptions.Definitions,
            static d => d.Key == CoreOptions.KeyAllowLargePackage);
        Assert.Contains("disabled|enabled", allowLargeDef.DescriptionAndValues, StringComparison.Ordinal);

        CoreOptionDefinition decodeParDef = Assert.Single(
            CoreOptions.Definitions,
            static d => d.Key == CoreOptions.KeyDecodeParallelism);
        Assert.Contains("auto|1|2|4", decodeParDef.DescriptionAndValues, StringComparison.Ordinal);

        var defaults = new CoreOptions();
        Assert.False(defaults.AllowLargePackage);
        Assert.Equal(0, defaults.DecodeParallelism);
        Assert.Null(defaults.CreateHepReadOptions().SoftLimitApprovalCallback);
        Assert.Null(defaults.CreateBytecodeReadOptions().SoftLimitApprovalCallback);
        Assert.Equal(0, defaults.CreateBytecodeReadOptions().MaxDecodeParallelism);
    }

    [Theory]
    [InlineData(null, false, null, 0)]
    [InlineData("disabled", false, "auto", 0)]
    [InlineData("DISABLED", false, "AUTO", 0)]
    [InlineData("enabled", true, "1", 1)]
    [InlineData("ENABLED", true, "2", 2)]
    [InlineData("enabled", true, "4", 4)]
    [InlineData("invalid", false, "-3", 0)]
    [InlineData("", false, "not_a_number", 0)]
    public void CoreOptions_RefreshFrom_MapsAllowLargePackageAndDecodeParallelism(
        string? rawAllowLarge,
        bool expectedAllowLarge,
        string? rawParallelism,
        int expectedParallelism)
    {
        var opts = new CoreOptions();
        var vars = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [CoreOptions.KeyAllowLargePackage] = rawAllowLarge,
            [CoreOptions.KeyDecodeParallelism] = rawParallelism,
        };

        opts.RefreshFrom(k => vars.TryGetValue(k, out string? v) ? v : null);

        Assert.Equal(expectedAllowLarge, opts.AllowLargePackage);
        Assert.Equal(expectedParallelism, opts.DecodeParallelism);

        HepReadOptions hepOpts = opts.CreateHepReadOptions();
        BytecodeReadOptions bcOpts = opts.CreateBytecodeReadOptions();
        Assert.Equal(expectedParallelism, bcOpts.MaxDecodeParallelism);

        var dummyCtx = new ResourceLimitPromptContext(
            Kind: ResourceLimitKind.HepSingleEntryUncompressedBytes,
            PackagePath: "sample.hep",
            EntryPath: "game.heb",
            PackageFingerprint: "abc123",
            CompressedBytes: 100,
            UncompressedBytes: 1000,
            CompressionRatio: 10.0,
            LimitBytesOrCount: 512,
            ActualBytesOrCount: 1000,
            UnitLabel: "bytes");

        if (expectedAllowLarge)
        {
            Assert.NotNull(hepOpts.SoftLimitApprovalCallback);
            Assert.NotNull(bcOpts.SoftLimitApprovalCallback);
            Assert.True(hepOpts.SoftLimitApprovalCallback!(dummyCtx));
            Assert.True(bcOpts.SoftLimitApprovalCallback!(dummyCtx));
        }
        else
        {
            Assert.Null(hepOpts.SoftLimitApprovalCallback);
            Assert.Null(bcOpts.SoftLimitApprovalCallback);
        }
    }

    [Fact]
    public void LoadGame_SoftLimitExceeded_FailSafeDeniesByDefault_AndSucceedsWhenEnabled()
    {
        using var ws = new V4TempWorkspace();
        string hepPath = ws.CreateHep("soft_limit_game");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);
        core.Initialize();

        var tightHepCaps = new HepReadOptions { MaxSingleEntryUncompressedBytes = 16 };
        var tightBytecodeCaps = new BytecodeReadOptions { MaxInstructionCount = 1 };

        // 1. Default (hypera_allow_large_package = disabled): HEP soft cap fails safe and returns false.
        Assert.False(core.LoadGameWithBaseReadOptions(hepPath, baseHepReadOptions: tightHepCaps));
        Assert.False(core.IsGameLoaded);
        Assert.Contains(
            host.Logs,
            static entry => entry.Level == LibretroAbi.LogError &&
                entry.Message.Contains("compressed=", StringComparison.Ordinal) &&
                entry.Message.Contains("uncompressed=", StringComparison.Ordinal) &&
                entry.Message.Contains("ratio=", StringComparison.Ordinal) &&
                entry.Message.Contains("limit=", StringComparison.Ordinal) &&
                entry.Message.Contains("actual=", StringComparison.Ordinal) &&
                entry.Message.Contains(CoreOptions.KeyAllowLargePackage, StringComparison.Ordinal));
        Assert.Contains(
            host.OsdMessages,
            static osd => osd.Level == LibretroAbi.LogError &&
                osd.Message.Contains(CoreOptions.KeyAllowLargePackage, StringComparison.Ordinal));

        // 2. Default (disabled): HEB bytecode soft cap also fails safe cleanly.
        host.Logs.Clear();
        host.OsdMessages.Clear();
        Assert.False(core.LoadGameWithBaseReadOptions(hepPath, baseBytecodeReadOptions: tightBytecodeCaps));
        Assert.False(core.IsGameLoaded);
        Assert.Contains(
            host.Logs,
            static entry => entry.Level == LibretroAbi.LogError &&
                entry.Message.Contains(nameof(ResourceLimitKind.BytecodeInstructionCount), StringComparison.Ordinal) &&
                entry.Message.Contains(CoreOptions.KeyAllowLargePackage, StringComparison.Ordinal));

        // 3. Enabled via core options + decode parallelism = 2 -> loads cleanly through both caps.
        host.Variables[CoreOptions.KeyAllowLargePackage] = "enabled";
        host.Variables[CoreOptions.KeyDecodeParallelism] = "2";
        Assert.True(core.LoadGameWithBaseReadOptions(
            hepPath,
            baseHepReadOptions: tightHepCaps,
            baseBytecodeReadOptions: tightBytecodeCaps));
        Assert.True(core.IsGameLoaded);
        Assert.Equal(2, core.Options.DecodeParallelism);
        Assert.True(core.Options.AllowLargePackage);
    }

    [Fact]
    public void LoadGame_LegacyHebV3_ReturnsFalseWithFriendlyRecompileHint()
    {
        using var ws = new V4TempWorkspace();
        byte[] legacyV3Bytes = CreateSyntheticLegacyHebV3Header();

        // 1. Standalone legacy .heb v3
        string legacyHebPath = Path.Combine(ws.RootDir, "legacy_v3.heb");
        File.WriteAllBytes(legacyHebPath, legacyV3Bytes);

        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);
        core.Initialize();

        string expectedHeb = $"HEB v{BytecodeModuleHeader.CurrentVersion}";
        Assert.False(core.LoadGame(legacyHebPath));
        Assert.False(core.IsGameLoaded);
        Assert.Contains(
            host.Logs,
            entry => entry.Level == LibretroAbi.LogError &&
                entry.Message.Contains("v3", StringComparison.OrdinalIgnoreCase) &&
                entry.Message.Contains(expectedHeb, StringComparison.OrdinalIgnoreCase) &&
                entry.Message.Contains("recompile", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            host.OsdMessages,
            osd => osd.Level == LibretroAbi.LogError &&
                osd.Message.Contains("HEB v3", StringComparison.OrdinalIgnoreCase) &&
                osd.Message.Contains(expectedHeb, StringComparison.OrdinalIgnoreCase));

        // 2. Compiled-only .hep archive embedding legacy .heb v3 (no ERB source to recompile)
        string legacyHepCompiledOnlyPath = ws.CreateHepWithCustomPrebuilt("legacy_embedded_v3_compiled_only", legacyV3Bytes, includeErbSource: false);
        host.Logs.Clear();
        host.OsdMessages.Clear();

        Assert.False(core.LoadGame(legacyHepCompiledOnlyPath));
        Assert.False(core.IsGameLoaded);
        Assert.Contains(
            host.Logs,
            entry => entry.Level == LibretroAbi.LogError &&
                entry.Message.Contains("v3", StringComparison.OrdinalIgnoreCase) &&
                entry.Message.Contains(expectedHeb, StringComparison.OrdinalIgnoreCase));

        // 3. Source-bearing .hep embedding legacy .heb v3 falls back to compiling ERB source cleanly in v6
        string legacyHepWithSourcePath = ws.CreateHepWithCustomPrebuilt("legacy_embedded_v3_with_src", legacyV3Bytes, includeErbSource: true);
        host.Logs.Clear();
        host.OsdMessages.Clear();
        Assert.True(core.LoadGame(legacyHepWithSourcePath));
        Assert.True(core.IsGameLoaded);
    }

    private static byte[] CreateSyntheticLegacyHebV3Header()
    {
        byte[] header = new byte[BytecodeModuleHeader.SizeInBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), BytecodeModuleHeader.ExpectedMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4, 2), 3); // Legacy HEB v3
        return header;
    }

    private sealed class V4TempWorkspace : IDisposable
    {
        public string RootDir { get; }
        public string SystemDir { get; }
        public string SaveDir { get; }

        public V4TempWorkspace()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            RootDir = Path.Combine(Path.GetTempPath(), $"hypera_libretro_v4_{Guid.NewGuid():N}");
            SystemDir = Path.Combine(RootDir, "system");
            SaveDir = Path.Combine(RootDir, "saves");
            Directory.CreateDirectory(SystemDir);
            Directory.CreateDirectory(SaveDir);
        }

        public FakeLibretroHost CreateHost() => new()
        {
            SystemDirectory = SystemDir,
            SaveDirectory = SaveDir,
        };

        public string CreateHep(string name)
        {
            string gameDir = CreateSourceDir(name);
            string hepPath = Path.Combine(RootDir, $"{name}.hep");
            using var vfs = new PhysicalDirectoryVfs(gameDir);
            BytecodeModule module = ErbProjectCompiler.Compile(vfs);
            byte[] hebBytes = BytecodeSerializer.Serialize(module);
            HepPackageWriter.PackDirectory(gameDir, hepPath, prebuiltBytecode: hebBytes);
            return hepPath;
        }

        public string CreateHepWithCustomPrebuilt(string name, byte[] prebuiltBytes, bool includeErbSource = true)
        {
            string gameDir = CreateSourceDir(name);
            string hepPath = Path.Combine(RootDir, $"{name}.hep");
            Func<string, bool>? filter = includeErbSource
                ? null
                : static rel => !rel.EndsWith(".erb", StringComparison.OrdinalIgnoreCase) &&
                                !rel.EndsWith(".erh", StringComparison.OrdinalIgnoreCase);
            HepPackageWriter.PackDirectory(gameDir, hepPath, prebuiltBytecode: prebuiltBytes, includeFileFilter: filter);
            return hepPath;
        }

        private string CreateSourceDir(string name)
        {
            string gameDir = Path.Combine(RootDir, $"{name}_src");
            string csvDir = Path.Combine(gameDir, "CSV");
            string erbDir = Path.Combine(gameDir, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(
                Path.Combine(csvDir, "GameBase.csv"),
                "コード,4242\r\nバージョン,100\r\nタイトル,Libretro V4 Test\r\n作者,HyperaTests\r\n",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(gameDir, "emuera.config"),
                "ウィンドウ幅:800\r\nウィンドウ高さ:600\r\nフォントサイズ:18\r\n一行の高さ:22\r\n",
                Encoding.UTF8);
            File.WriteAllText(Path.Combine(erbDir, "TITLE.ERB"), MinimalErb, Encoding.UTF8);
            return gameDir;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootDir))
                {
                    Directory.Delete(RootDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
