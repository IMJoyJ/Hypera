using System.Buffers.Binary;
using Hypera.Bytecode;
using Hypera.Mcp.Sessions;
using Hypera.Mcp.Tools;
using Hypera.VirtualFs;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Hypera.Mcp.Tests;

public sealed class PackageLimitsAndV4Tests
{
    private const string MinimalTitleErb = """
        @SYSTEM_TITLE
        PRINTL === V4 LIMITS TITLE ===
        PRINTL [0] Start
        INPUT
        JUMP SYSTEM_TITLE
        """;

    [Fact]
    public void Program_ParseCliOptions_DefaultsToSingleThreadDecodeAndFailSafeDeny()
    {
        McpCliOptions defaults = Program.ParseCliOptions([]);
        Assert.False(defaults.AllowLargePackage);
        Assert.Equal(1, defaults.DecodeParallelism);
        Assert.Equal(McpSessionDefaults.DefaultDecodeParallelism, defaults.DecodeParallelism);

        McpCliOptions explicitAuto = Program.ParseCliOptions(["--allow-large-package", "--decode-parallelism", "0", "--max-sessions", "4"]);
        Assert.True(explicitAuto.AllowLargePackage);
        Assert.Equal(0, explicitAuto.DecodeParallelism);
        Assert.Equal(4, explicitAuto.MaxSessions);

        McpCliOptions eqForm = Program.ParseCliOptions(["--decode-parallelism=4", "--max-sessions=3"]);
        Assert.False(eqForm.AllowLargePackage);
        Assert.Equal(4, eqForm.DecodeParallelism);
        Assert.Equal(3, eqForm.MaxSessions);

        Assert.Throws<ArgumentException>(() => Program.ParseCliOptions(["--decode-parallelism"]));
        Assert.Throws<ArgumentException>(() => Program.ParseCliOptions(["--decode-parallelism", "-1"]));
        Assert.Throws<ArgumentException>(() => Program.ParseCliOptions(["--decode-parallelism=abc"]));
    }

    [Fact]
    public void SharedPackageCache_SoftLimit_FailSafeDenies_DoesNotPoisonCache_AndIsolatesUnapprovedCallers()
    {
        using var tmp = new TempTestDir("hypera_mcp_v4_cache_");
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "game_src", MinimalTitleErb);
        string hepPath = SyntheticGameBuilder.PackToHep(gameDir, tmp.Combine("game.hep"));

        using var cache = new SharedPackageCache(
            baseHepReadOptions: new HepReadOptions { MaxSingleEntryUncompressedBytes = 16 },
            baseBytecodeReadOptions: new BytecodeReadOptions { MaxInstructionCount = 1 });

        Assert.False(cache.DefaultAllowLargePackage);
        Assert.Equal(1, cache.DecodeParallelism);

        // 1. Default call (allowLargePackage = false) fails safe with structured diagnostics.
        McpSessionException denied = Assert.Throws<McpSessionException>(() => cache.Acquire(hepPath));
        Assert.Equal(McpErrorCodes.ResourceLimitExceeded, denied.ErrorCode);
        Assert.Contains("compressed=", denied.Message, StringComparison.Ordinal);
        Assert.Contains("uncompressed=", denied.Message, StringComparison.Ordinal);
        Assert.Contains("ratio=", denied.Message, StringComparison.Ordinal);
        Assert.Contains("limit=", denied.Message, StringComparison.Ordinal);
        Assert.Contains("actual=", denied.Message, StringComparison.Ordinal);
        Assert.Contains("entry=", denied.Message, StringComparison.Ordinal);
        Assert.Contains("fingerprint=", denied.Message, StringComparison.Ordinal);
        Assert.Contains("allowLargePackage=true", denied.Message, StringComparison.Ordinal);
        Assert.Equal(0, cache.CachedEntryCount);

        // 2. Retrying the exact same path with allowLargePackage = true succeeds (cache was not poisoned).
        using (SharedPackageLease approvedLease = cache.Acquire(hepPath, allowLargePackage: true))
        {
            Assert.NotNull(approvedLease.Package);
            Assert.True(approvedLease.Package.LoadedFromPrebuiltBytecode);
            Assert.Equal(1, cache.CachedEntryCount);

            // 3. An unapproved caller MUST NOT silently reuse the approved slot.
            McpSessionException stillDenied = Assert.Throws<McpSessionException>(
                () => cache.Acquire(hepPath, allowLargePackage: false));
            Assert.Equal(McpErrorCodes.ResourceLimitExceeded, stillDenied.ErrorCode);
        }
    }

    [Fact]
    public async Task LoadHepTool_SoftLimit_DeniesByDefault_AndSucceedsWithAllowLargePackageTrue()
    {
        using var tmp = new TempTestDir("hypera_mcp_v4_tool_");
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "tool_src", MinimalTitleErb);
        string hepPath = SyntheticGameBuilder.PackToHep(gameDir, tmp.Combine("tool_game.hep"));

        using var cache = new SharedPackageCache(
            baseHepReadOptions: new HepReadOptions { MaxSingleEntryUncompressedBytes = 16 },
            baseBytecodeReadOptions: new BytecodeReadOptions { MaxInstructionCount = 1 });
        await using var manager = new McpSessionManager(packageCache: cache);
        var tools = new GameSessionTools(manager);

        // 1. Fail-safe deny when allowLargePackage is omitted / false.
        CallToolResult denied = await tools.LoadHepAsync(hepPath);
        Assert.True(denied.IsError);
        string deniedText = ExtractToolText(denied);
        Assert.Contains($"[ERROR code={McpErrorCodes.ResourceLimitExceeded}]", deniedText, StringComparison.Ordinal);
        Assert.Contains("compressed=", deniedText, StringComparison.Ordinal);
        Assert.Contains("uncompressed=", deniedText, StringComparison.Ordinal);
        Assert.Contains("ratio=", deniedText, StringComparison.Ordinal);
        Assert.Contains("limit=", deniedText, StringComparison.Ordinal);
        Assert.Contains("actual=", deniedText, StringComparison.Ordinal);
        Assert.Equal(0, manager.ActiveSessionCount);

        // 2. Retry with allowLargePackage = true succeeds and boots cleanly.
        CallToolResult allowed = await tools.LoadHepAsync(hepPath, allowLargePackage: true);
        Assert.False(allowed.IsError);
        string allowedText = ExtractToolText(allowed);
        Assert.Contains("=== V4 LIMITS TITLE ===", allowedText, StringComparison.Ordinal);
        Assert.Contains("[META] session=", allowedText, StringComparison.Ordinal);
        Assert.Equal(1, manager.ActiveSessionCount);

        // 3. Server-level --allow-large-package (defaultAllowLargePackage = true) allows even when tool param is false.
        using var serverOverrideCache = new SharedPackageCache(
            defaultAllowLargePackage: true,
            baseHepReadOptions: new HepReadOptions { MaxSingleEntryUncompressedBytes = 16 },
            baseBytecodeReadOptions: new BytecodeReadOptions { MaxInstructionCount = 1 });
        await using var overrideManager = new McpSessionManager(packageCache: serverOverrideCache);
        var overrideTools = new GameSessionTools(overrideManager);

        CallToolResult serverAllowed = await overrideTools.LoadHepAsync(hepPath, allowLargePackage: false);
        Assert.False(serverAllowed.IsError);
        Assert.Equal(1, overrideManager.ActiveSessionCount);
    }

    [Fact]
    public async Task LoadHepTool_LegacyHebV3_ReturnsFriendlyStructuredError()
    {
        using var tmp = new TempTestDir("hypera_mcp_v4_legacy_");
        byte[] legacyV3Bytes = CreateSyntheticLegacyHebV3Header();

        // 1. Standalone legacy .heb v3
        string legacyHebPath = tmp.Combine("legacy_v3.heb");
        File.WriteAllBytes(legacyHebPath, legacyV3Bytes);

        // 2. Compiled-only .hep embedding legacy .heb v3 (no ERB source to fall back to)
        string gameDir = SyntheticGameBuilder.CreateGameDirectory(tmp, "legacy_src", MinimalTitleErb);
        string legacyHepCompiledOnlyPath = tmp.Combine("legacy_v3_compiled_only.hep");
        HepPackageWriter.PackDirectory(
            gameDir,
            legacyHepCompiledOnlyPath,
            prebuiltBytecode: legacyV3Bytes,
            includeFileFilter: static rel => !rel.EndsWith(".erb", StringComparison.OrdinalIgnoreCase) &&
                                             !rel.EndsWith(".erh", StringComparison.OrdinalIgnoreCase));

        // 3. Source-bearing .hep embedding legacy .heb v3 (v6 auto-recompiles from source)
        string legacyHepWithSourcePath = tmp.Combine("legacy_v3_with_src.hep");
        HepPackageWriter.PackDirectory(gameDir, legacyHepWithSourcePath, prebuiltBytecode: legacyV3Bytes);

        await using var manager = new McpSessionManager();
        var tools = new GameSessionTools(manager);

        string expectedVer = $"expected=v{BytecodeModuleHeader.CurrentVersion}";
        CallToolResult hebResult = await tools.LoadHepAsync(legacyHebPath);
        Assert.True(hebResult.IsError);
        string hebText = ExtractToolText(hebResult);
        Assert.Contains($"[ERROR code={McpErrorCodes.LegacyBytecodeVersion}]", hebText, StringComparison.Ordinal);
        Assert.Contains("found=v3", hebText, StringComparison.Ordinal);
        Assert.Contains(expectedVer, hebText, StringComparison.Ordinal);
        Assert.Contains("Recompile", hebText, StringComparison.OrdinalIgnoreCase);

        CallToolResult hepResult = await tools.LoadHepAsync(legacyHepCompiledOnlyPath);
        Assert.True(hepResult.IsError);
        string hepText = ExtractToolText(hepResult);
        Assert.Contains($"[ERROR code={McpErrorCodes.LegacyBytecodeVersion}]", hepText, StringComparison.Ordinal);
        Assert.Contains("found=v3", hepText, StringComparison.Ordinal);
        Assert.Contains(expectedVer, hepText, StringComparison.Ordinal);
        Assert.Contains("Recompile", hepText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, manager.ActiveSessionCount);

        CallToolResult fallbackResult = await tools.LoadHepAsync(legacyHepWithSourcePath);
        Assert.False(fallbackResult.IsError);
        Assert.Equal(1, manager.ActiveSessionCount);
    }

    private static byte[] CreateSyntheticLegacyHebV3Header()
    {
        byte[] header = new byte[BytecodeModuleHeader.SizeInBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), BytecodeModuleHeader.ExpectedMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4, 2), 3); // Legacy HEB v3
        return header;
    }

    private static string ExtractToolText(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(static b => b.Text));
}
