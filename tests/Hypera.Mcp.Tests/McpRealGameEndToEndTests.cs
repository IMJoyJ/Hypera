using System.Text.Json;
using Hypera.Bytecode;
using Hypera.Runtime;
using Hypera.VirtualFs;
using ModelContextProtocol.Client;
using Xunit;

namespace Hypera.Mcp.Tests;

public sealed class McpRealGameEndToEndTests
{
    private const string EraOcg2HepPath = @"d:\Git\ERAOCGScenes\dist\ERAOCG2.hep";
    private const string EraOcg2SavDir = @"d:\Git\ERAOCGScenes\dist\sav";

    [Fact]
    public async Task Stdio_RealEraOcg2Hep_LoadSave01_Inspect2654_Screenshot_HssRoundTrip_CowUntouched_Transcript()
    {
        if (!File.Exists(EraOcg2HepPath) || !Directory.Exists(EraOcg2SavDir))
        {
            // Guarded for CI environments without local ERAOCG2 game assets.
            return;
        }

        if (HasIncompatibleEmbeddedBytecode(EraOcg2HepPath))
        {
            // Guarded when the local external fixture embeds a legacy pre-v4 .heb module.
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_mcp_eraocg2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        var savBefore = McpStdioTestHarness.CaptureDirectorySnapshot(EraOcg2SavDir);

        try
        {
            string pngPath = Path.Combine(workDir, "eraocg2_slot1.png");
            string hssPath = Path.Combine(workDir, "eraocg2_slot1.hss");
            string transcriptPath = Path.Combine(workDir, "eraocg2_transcript.jsonl");

            var (client, _) = await McpStdioTestHarness.StartStdioClientAsync(ct: cts.Token);
            await using (client)
            {
                // 1. Load ERAOCG2.hep with read-only CoW seed save_dir
                string loadOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = EraOcg2HepPath,
                        ["save_dir"] = EraOcg2SavDir,
                        ["storage_mode"] = "cow",
                        ["auto_advance_wait"] = true,
                        ["auto_skip_animations"] = true,
                        ["include_loc"] = true,
                    },
                    ct: cts.Token);

                string sessionId = McpStdioTestHarness.ExtractSessionId(loadOut);
                Assert.Contains("[META]", loadOut);
                Assert.Contains("loc=@", loadOut);
                Assert.DoesNotContain("sav_mode", loadOut, StringComparison.OrdinalIgnoreCase);

                // 2. Step into Load Menu ("1") -> Load slot 1 (save01.sav)
                string loadMenuOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["value"] = "1",
                    },
                    ct: cts.Token);
                Assert.Contains("[META]", loadMenuOut);

                string loadedSlotOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["value"] = "1",
                    },
                    ct: cts.Token);
                Assert.Contains("[META]", loadedSlotOut);

                // 3. Inspect loaded ERAOCG2 state & callstack (read-only, character-save agnostic)
                string inspectOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "inspect_vars",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["expressions"] = new[]
                        {
                            "DAY",
                            "CHARANUM",
                            "MONEY",
                            "GETCHARA(2654)",
                            "CFLAG:(GETCHARA(2654)):好感度",
                            "TALENT:(GETCHARA(2654)):恋慕",
                        },
                        ["include_callstack"] = true,
                    },
                    ct: cts.Token);

                Assert.Contains("[INSPECT]", inspectOut);
                Assert.DoesNotContain("<ERROR:", inspectOut);
                string dayLine = ExtractInspectLine(inspectOut, "DAY");
                string charanumLine = ExtractInspectLine(inspectOut, "CHARANUM");
                string moneyLine = ExtractInspectLine(inspectOut, "MONEY");
                string favLine = ExtractInspectLine(inspectOut, "CFLAG:(GETCHARA(2654)):好感度");
                Assert.DoesNotContain("DAY = 0", dayLine);
                Assert.Contains("[CALLSTACK]", inspectOut);

                // 4. Render Skia screenshot PNG
                string shotOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "screenshot",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["output_path"] = pngPath,
                    },
                    ct: cts.Token);
                Assert.Contains("[SCREENSHOT]", shotOut);
                Assert.DoesNotContain("data:image", shotOut, StringComparison.OrdinalIgnoreCase);
                McpStdioTestHarness.AssertValidPngFile(pngPath);

                // 5. Export .hss snapshot & re-import round-trip
                string exportHssOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "export_snapshot",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["output_path"] = hssPath,
                        ["summary"] = "ERAOCG2 save01 checkpoint",
                    },
                    ct: cts.Token);
                Assert.Contains("[EXPORT_SNAPSHOT]", exportHssOut);
                Assert.True(File.Exists(hssPath) && new FileInfo(hssPath).Length > 0);

                string importHssOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "import_snapshot",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["input_path"] = hssPath,
                        ["push_undo"] = true,
                    },
                    ct: cts.Token);
                Assert.Contains("[IMPORT_SNAPSHOT]", importHssOut);

                string inspectAfterImport = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "inspect_vars",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["expressions"] = new[]
                        {
                            "DAY",
                            "CHARANUM",
                            "MONEY",
                            "CFLAG:(GETCHARA(2654)):好感度",
                        },
                        ["include_callstack"] = false,
                    },
                    ct: cts.Token);
                Assert.Contains(dayLine, inspectAfterImport);
                Assert.Contains(charanumLine, inspectAfterImport);
                Assert.Contains(moneyLine, inspectAfterImport);
                Assert.Contains(favLine, inspectAfterImport);

                // 5b. Wake up ([100] 起床) across 1,571 characters in a single turn under 200M step limit
                string wakeOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["value"] = "100",
                    },
                    ct: cts.Token);
                Assert.DoesNotContain("StepGuardExceeded", wakeOut);
                Assert.Contains("[INPUT]", wakeOut);
                Assert.Contains("[META]", wakeOut);

                // 6. Export transcript JSONL
                string transcriptOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "export_transcript",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["output_path"] = transcriptPath,
                    },
                    ct: cts.Token);
                Assert.Contains("[EXPORT_TRANSCRIPT]", transcriptOut);

                IReadOnlyList<JsonDocument> docs = McpStdioTestHarness.ReadAndValidateTranscriptJsonl(transcriptPath);
                try
                {
                    Assert.Contains(docs, d => d.RootElement.GetProperty("role").GetString() == "game");
                    Assert.Contains(docs, d => d.RootElement.GetProperty("role").GetString() == "assistant");
                    Assert.Contains(docs, d => d.RootElement.GetProperty("type").GetString() == "snapshot");
                    Assert.Contains(docs, d => d.RootElement.GetProperty("type").GetString() == "restore");
                }
                finally
                {
                    foreach (JsonDocument d in docs) d.Dispose();
                }

                // 7. End session cleanly
                string endOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "end_session",
                    new Dictionary<string, object?> { ["session_id"] = sessionId },
                    ct: cts.Token);
                Assert.Contains("[END_SESSION]", endOut);
            }

            // 8. Verify d:\Git\ERAOCGScenes\dist\sav had ZERO files created/deleted/modified!
            McpStdioTestHarness.AssertDirectoryUnchanged(EraOcg2SavDir, savBefore);
        }
        finally
        {
            McpStdioTestHarness.ForceDeleteDirectory(workDir);
        }
    }

    private static bool HasIncompatibleEmbeddedBytecode(string hepPath)
    {
        try
        {
            var peekOptions = new HepReadOptions
            {
                SoftLimitApprovalCallback = static _ => true,
            };
            using var vfs = new HepArchiveVfs(hepPath, options: peekOptions);
            if (!vfs.HasPrebuiltBytecode)
            {
                return false;
            }

            string? hebEntry = vfs.FileExists("game.heb")
                ? "game.heb"
                : vfs.FileExists(HyperaGameHost.LegacyEmbeddedBytecodePath)
                    ? HyperaGameHost.LegacyEmbeddedBytecodePath
                    : vfs.EnumerateFiles(recursive: true)
                        .FirstOrDefault(static p => VfsPathNormalizer.GetExtension(p).Equals(".heb", StringComparison.OrdinalIgnoreCase));
            if (hebEntry is null)
            {
                return false;
            }

            using Stream stream = vfs.OpenRead(hebEntry);
            Span<byte> headerBytes = stackalloc byte[BytecodeModuleHeader.SizeInBytes];
            int totalRead = 0;
            while (totalRead < headerBytes.Length)
            {
                int read = stream.Read(headerBytes[totalRead..]);
                if (read == 0)
                {
                    return true;
                }

                totalRead += read;
            }

            return !BytecodeModuleHeader.TryRead(headerBytes, out BytecodeModuleHeader header)
                || header.Version != BytecodeModuleHeader.CurrentVersion;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    private static string ExtractInspectLine(string inspectOutput, string expression)
    {
        string prefix = expression + " = ";
        foreach (string rawLine in inspectOutput.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return line;
            }
        }

        throw new Xunit.Sdk.XunitException($"Expected inspect line starting with '{prefix}' in:\n{inspectOutput}");
    }
}
