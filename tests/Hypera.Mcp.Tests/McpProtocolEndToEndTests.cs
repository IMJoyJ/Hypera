using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using Xunit;

namespace Hypera.Mcp.Tests;

public sealed class McpProtocolEndToEndTests
{
    private static readonly string[] RequiredToolNames =
    [
        "load_hep",
        "input",
        "get_screen",
        "screenshot",
        "list_sessions",
        "end_session",
        "inspect_vars",
        "snapshot",
        "restore",
        "export_snapshot",
        "import_snapshot",
        "export_transcript",
        "list_session_files",
        "export_session_file",
    ];

    [Fact]
    public async Task Stdio_ToolsList_ExposesAllTools_WithZeroStdoutCorruption()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        // 1. Raw stdout byte-level verification: EVERY stdout line must be strict JSON-RPC 2.0.
        IReadOnlyList<string> rawLines = await McpStdioTestHarness.ProbeRawStdioHandshakeLinesAsync(cts.Token);
        Assert.True(rawLines.Count >= 2);
        foreach (string line in rawLines)
        {
            Assert.StartsWith("{", line.TrimStart());
            using JsonDocument doc = JsonDocument.Parse(line);
            Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
        }

        // 2. Official ModelContextProtocol.Client verification over StdioClientTransport.
        var (client, _) = await McpStdioTestHarness.StartStdioClientAsync(ct: cts.Token);
        await using (client)
        {
            IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            HashSet<string> actualNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

            foreach (string required in RequiredToolNames)
            {
                Assert.True(
                    actualNames.Contains(required),
                    $"Missing required MCP tool '{required}'. Exposed tools: {string.Join(", ", actualNames.OrderBy(n => n))}");
            }

            foreach (McpClientTool tool in tools)
            {
                Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"Tool '{tool.Name}' has empty description.");
                Assert.Equal(JsonValueKind.Object, tool.JsonSchema.ValueKind);
            }
        }
    }

    [Fact]
    public async Task Stdio_SyntheticGame_FullLifecycle_AutoAdvance_AnimSkip_Timeout_Snapshots_Screenshot_Transcript()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_mcp_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string hepPath = McpStdioTestHarness.BuildSyntheticGameHep(workDir);
            string hssPath = Path.Combine(workDir, "branch_a.hss");
            string pngPath = Path.Combine(workDir, "capture.png");
            string transcriptPath = Path.Combine(workDir, "transcript.jsonl");

            var (client, _) = await McpStdioTestHarness.StartStdioClientAsync(ct: cts.Token);
            await using (client)
            {
                // 1. load_hep: WAIT auto-advance + INPUTMOUSEKEY 80 animation skip + [META] footer
                string loadOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = hepPath,
                        ["auto_advance_wait"] = true,
                        ["auto_skip_animations"] = true,
                        ["include_loc"] = true,
                    },
                    ct: cts.Token);

                string sessionId = McpStdioTestHarness.ExtractSessionId(loadOut);
                Assert.Contains("Booting synthetic QA suite...", loadOut);
                Assert.Contains("Animation finished cleanly.", loadOut);
                Assert.True(
                    loadOut.Contains("[MAIN HUB] (FLAG10=10, DAY=1, STR0=INIT_STATE)", StringComparison.Ordinal),
                    $"Unexpected loadOut:\n{loadOut}");
                Assert.Contains("loc=@MAIN_HUB:", loadOut);
                Assert.DoesNotContain("sav_mode", loadOut, StringComparison.OrdinalIgnoreCase);

                int waitsSkipped = int.Parse(McpStdioTestHarness.ExtractTagField(loadOut, "waits"));
                int animSkipped = int.Parse(McpStdioTestHarness.ExtractTagField(loadOut, "anim"));
                Assert.True(waitsSkipped >= 2, $"Expected >=2 auto-advanced WAITs, got {waitsSkipped}.\n{loadOut}");
                Assert.True(animSkipped >= 3, $"Expected >=3 skipped INPUTMOUSEKEY frames, got {animSkipped}.\n{loadOut}");

                // 2. list_sessions & get_screen
                string listOut = await McpStdioTestHarness.CallToolTextAsync(client, "list_sessions", ct: cts.Token);
                Assert.Contains(sessionId, listOut);
                Assert.Contains("Hypera MCP Synthetic QA", listOut);

                string screenOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "get_screen",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["include_all_buttons"] = true,
                    },
                    ct: cts.Token);
                Assert.Contains("[1] Branch A", screenOut);
                Assert.Contains("[3] Timed Prompt", screenOut);

                // 3. TINPUT virtual timeout test
                string enterTimed = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?> { ["session_id"] = sessionId, ["value"] = "3" },
                    ct: cts.Token);
                Assert.Contains("timeout=5000ms", enterTimed);

                string afterTimeout = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?> { ["session_id"] = sessionId, ["timeout"] = true },
                    ct: cts.Token);
                Assert.Contains("TIMED_OUT_CLEANLY", afterTimeout);

                // 4. inspect_vars + callstack
                string inspectInit = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "inspect_vars",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["expressions"] = new[] { "FLAG:10", "FLAG:20", "DAY", "STR:0" },
                        ["include_callstack"] = true,
                    },
                    ct: cts.Token);
                Assert.Contains("FLAG:10 = 10", inspectInit);
                Assert.Contains("FLAG:20 = 999", inspectInit);
                Assert.Contains("DAY = 1", inspectInit);
                Assert.Contains("STR:0 = INIT_STATE", inspectInit);
                Assert.Contains("[CALLSTACK]", inspectInit);
                Assert.Contains("@MAIN_HUB", inspectInit);

                // 5. snapshot -> Branch A -> export_snapshot (.hss)
                string snapOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "snapshot",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["name"] = "hub_fork",
                        ["summary"] = "Before A/B branch",
                    },
                    ct: cts.Token);
                Assert.Contains("name=hub_fork", snapOut);

                string branchAOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?> { ["session_id"] = sessionId, ["value"] = "1" },
                    ct: cts.Token);
                Assert.Contains("Entered Branch A!", branchAOut);
                Assert.Contains("FLAG10=111, DAY=5, STR0=BRANCH_A", branchAOut);

                string exportHssOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "export_snapshot",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["output_path"] = hssPath,
                        ["summary"] = "Branch A exported state",
                    },
                    ct: cts.Token);
                Assert.Contains("[EXPORT_SNAPSHOT]", exportHssOut);
                Assert.True(File.Exists(hssPath) && new FileInfo(hssPath).Length > 0);

                // 6. restore in-memory snapshot -> take Branch B
                string restoreOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "restore",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["name"] = "hub_fork",
                        ["push_undo"] = true,
                    },
                    ct: cts.Token);
                Assert.Contains("[RESTORE]", restoreOut);

                string branchBOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?> { ["session_id"] = sessionId, ["value"] = "2" },
                    ct: cts.Token);
                Assert.Contains("Entered Branch B!", branchBOut);
                Assert.Contains("FLAG10=222, DAY=9, STR0=BRANCH_B", branchBOut);

                // 7. import_snapshot (.hss) -> restores Branch A state cleanly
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

                string inspectRestoredA = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "inspect_vars",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["expressions"] = new[] { "FLAG:10", "DAY", "STR:0" },
                        ["include_callstack"] = false,
                    },
                    ct: cts.Token);
                Assert.Contains("FLAG:10 = 111", inspectRestoredA);
                Assert.Contains("DAY = 5", inspectRestoredA);
                Assert.Contains("STR:0 = BRANCH_A", inspectRestoredA);

                // 8. screenshot -> valid PNG file, no base64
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
                Assert.Contains(pngPath, shotOut);
                Assert.DoesNotContain("data:image", shotOut, StringComparison.OrdinalIgnoreCase);
                McpStdioTestHarness.AssertValidPngFile(pngPath);

                // 9. export_transcript -> valid JSONL with meta + alternating game/assistant turns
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

                IReadOnlyList<JsonDocument> transcriptDocs = McpStdioTestHarness.ReadAndValidateTranscriptJsonl(transcriptPath);
                try
                {
                    Assert.Equal("game", transcriptDocs[1].RootElement.GetProperty("role").GetString());

                    string[] turnRoles = transcriptDocs
                        .Select(d => d.RootElement.GetProperty("role").GetString()!)
                        .Where(r => r is "game" or "assistant")
                        .ToArray();

                    Assert.Equal(9, turnRoles.Length);
                    Assert.Equal("game", turnRoles[0]);
                    Assert.Equal("game", turnRoles[^1]);
                    for (int i = 1; i < turnRoles.Length; i++)
                    {
                        Assert.NotEqual(turnRoles[i - 1], turnRoles[i]);
                    }

                    Assert.Equal(5, turnRoles.Count(r => r == "game"));
                    Assert.Equal(4, turnRoles.Count(r => r == "assistant"));
                    Assert.Contains(transcriptDocs, d => d.RootElement.GetProperty("type").GetString() == "snapshot");
                    Assert.Contains(transcriptDocs, d => d.RootElement.GetProperty("type").GetString() == "restore");
                }
                finally
                {
                    foreach (JsonDocument d in transcriptDocs) d.Dispose();
                }

                // 10. end_session -> active count returns to 0
                string endOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "end_session",
                    new Dictionary<string, object?> { ["session_id"] = sessionId },
                    ct: cts.Token);
                Assert.Contains("[END_SESSION]", endOut);

                string listAfter = await McpStdioTestHarness.CallToolTextAsync(client, "list_sessions", ct: cts.Token);
                Assert.Contains("active=0/", listAfter);
            }
        }
        finally
        {
            McpStdioTestHarness.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task Stdio_ParallelConcurrentSessions_SharedSeedSaveDir_ZeroInterference_AndZeroSeedWrites()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_mcp_parallel_{Guid.NewGuid():N}");
        string seedSaveDir = Path.Combine(workDir, "seed_sav");
        string exportDir = Path.Combine(workDir, "exports");
        Directory.CreateDirectory(seedSaveDir);
        Directory.CreateDirectory(exportDir);

        try
        {
            string hepPath = McpStdioTestHarness.BuildSyntheticGameHep(workDir);
            File.WriteAllText(Path.Combine(seedSaveDir, "session_note.txt"), "SEED_IMMUTABLE_CONTENT", Encoding.UTF8);
            var seedBefore = McpStdioTestHarness.CaptureDirectorySnapshot(seedSaveDir);

            var (client, _) = await McpStdioTestHarness.StartStdioClientAsync(ct: cts.Token);
            await using (client)
            {
                // Load 2 sessions simultaneously against the exact same .hep and seedSaveDir in CoW mode.
                Task<string> loadATask = McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = hepPath,
                        ["save_dir"] = seedSaveDir,
                        ["storage_mode"] = "cow",
                    },
                    ct: cts.Token);
                Task<string> loadBTask = McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = hepPath,
                        ["save_dir"] = seedSaveDir,
                        ["storage_mode"] = "cow",
                    },
                    ct: cts.Token);

                string[] loaded = await Task.WhenAll(loadATask, loadBTask);
                string sessionA = McpStdioTestHarness.ExtractSessionId(loaded[0]);
                string sessionB = McpStdioTestHarness.ExtractSessionId(loaded[1]);
                Assert.NotEqual(sessionA, sessionB);

                // Drive sessionA -> Branch A -> Write CoW -> Read CoW, concurrently with sessionB -> Branch B -> Write CoW -> Read CoW.
                Task<string> runA = McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionA,
                        ["inputs"] = new[] { "1", "4", "5" },
                    },
                    ct: cts.Token);
                Task<string> runB = McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionB,
                        ["inputs"] = new[] { "2", "4", "5" },
                    },
                    ct: cts.Token);

                string[] turnOutputs = await Task.WhenAll(runA, runB);
                Assert.True(
                    turnOutputs[0].Contains("LOADED_NOTE=TAG=BRANCH_A;VAL=111", StringComparison.Ordinal),
                    $"Unexpected turnOutputs[0]:\n{turnOutputs[0]}");
                Assert.True(
                    turnOutputs[0].Contains("SAVEINFO=MCP_SAVE_111", StringComparison.Ordinal),
                    $"Missing SAVEINFO=MCP_SAVE_111 in turnOutputs[0]:\n{turnOutputs[0]}");
                Assert.True(
                    turnOutputs[1].Contains("LOADED_NOTE=TAG=BRANCH_B;VAL=222", StringComparison.Ordinal),
                    $"Unexpected turnOutputs[1]:\n{turnOutputs[1]}");
                Assert.True(
                    turnOutputs[1].Contains("SAVEINFO=MCP_SAVE_222", StringComparison.Ordinal),
                    $"Missing SAVEINFO=MCP_SAVE_222 in turnOutputs[1]:\n{turnOutputs[1]}");

                // Verify CoW files can be listed & exported independently per session.
                string filesA = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "list_session_files",
                    new Dictionary<string, object?> { ["session_id"] = sessionA },
                    ct: cts.Token);
                string filesB = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "list_session_files",
                    new Dictionary<string, object?> { ["session_id"] = sessionB },
                    ct: cts.Token);
                Assert.Contains("session_note.txt", filesA);
                Assert.Contains("session_note.txt", filesB);

                string exportedA = Path.Combine(exportDir, "note_a.txt");
                string exportedB = Path.Combine(exportDir, "note_b.txt");
                await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "export_session_file",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionA,
                        ["virtual_path"] = "session_note.txt",
                        ["output_path"] = exportedA,
                    },
                    ct: cts.Token);
                await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "export_session_file",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionB,
                        ["virtual_path"] = "session_note.txt",
                        ["output_path"] = exportedB,
                    },
                    ct: cts.Token);

                Assert.Equal("TAG=BRANCH_A;VAL=111", File.ReadAllText(exportedA, Encoding.UTF8));
                Assert.Equal("TAG=BRANCH_B;VAL=222", File.ReadAllText(exportedB, Encoding.UTF8));

                // Close all sessions cleanly.
                string endAll = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "end_session",
                    new Dictionary<string, object?> { ["all"] = true },
                    ct: cts.Token);
                Assert.Contains("closed_all=2", endAll);
            }

            // Seed save directory MUST be 100% untouched.
            McpStdioTestHarness.AssertDirectoryUnchanged(seedSaveDir, seedBefore);
        }
        finally
        {
            McpStdioTestHarness.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task Stdio_ErrorCodes_DirectStorageConflict_AndUnknownSession_AreReportedCleanly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_mcp_err_{Guid.NewGuid():N}");
        string directDir = Path.Combine(workDir, "direct_sav");
        Directory.CreateDirectory(directDir);

        try
        {
            string hepPath = McpStdioTestHarness.BuildSyntheticGameHep(workDir);
            var (client, _) = await McpStdioTestHarness.StartStdioClientAsync(ct: cts.Token);
            await using (client)
            {
                string missingErr = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "get_screen",
                    new Dictionary<string, object?> { ["session_id"] = "nonexistent-session" },
                    expectError: true,
                    ct: cts.Token);
                Assert.Contains("session_not_found", missingErr);

                string badModeErr = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = hepPath,
                        ["storage_mode"] = "invalid_mode",
                    },
                    expectError: true,
                    ct: cts.Token);
                Assert.Contains("invalid_argument", badModeErr);

                string direct1 = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = hepPath,
                        ["save_dir"] = directDir,
                        ["storage_mode"] = "direct",
                    },
                    ct: cts.Token);
                string directSessionId = McpStdioTestHarness.ExtractSessionId(direct1);

                string conflictErr = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = hepPath,
                        ["save_dir"] = directDir,
                        ["storage_mode"] = "direct",
                    },
                    expectError: true,
                    ct: cts.Token);
                Assert.Contains("direct_storage_conflict", conflictErr);

                await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "end_session",
                    new Dictionary<string, object?> { ["session_id"] = directSessionId },
                    ct: cts.Token);
            }
        }
        finally
        {
            McpStdioTestHarness.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task Stdio_MaxSessionsCap_NoDiskLockOnLiveHep_TimedInputAnswer_AndLocToggle()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_mcp_cap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string hepPath = McpStdioTestHarness.BuildSyntheticGameHep(workDir);
            var (client, _) = await McpStdioTestHarness.StartStdioClientAsync(maxSessions: 2, ct: cts.Token);
            await using (client)
            {
                string s1Out = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?>
                    {
                        ["path"] = hepPath,
                        ["include_loc"] = false,
                    },
                    ct: cts.Token);
                string s1 = McpStdioTestHarness.ExtractSessionId(s1Out);
                Assert.DoesNotContain("loc=@", s1Out);

                string s2Out = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?> { ["path"] = hepPath },
                    ct: cts.Token);
                string s2 = McpStdioTestHarness.ExtractSessionId(s2Out);

                // Verify .hep file on disk is NOT locked while live sessions are running.
                using (FileStream exclusiveStream = File.Open(hepPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.True(exclusiveStream.Length > 0);
                }

                // 3rd session must fail cleanly with max_sessions_reached.
                string capErr = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?> { ["path"] = hepPath },
                    expectError: true,
                    ct: cts.Token);
                Assert.Contains("max_sessions_reached", capErr);

                // Verify in-time TINPUT answer (non-timeout branch) + per-turn include_loc override.
                await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?> { ["session_id"] = s1, ["value"] = "3" },
                    ct: cts.Token);
                string answeredOut = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "input",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = s1,
                        ["value"] = "77",
                        ["include_loc"] = true,
                    },
                    ct: cts.Token);
                Assert.Contains("TIMED_ANSWERED=77", answeredOut);
                Assert.Contains("loc=@MAIN_HUB:", answeredOut);

                // Verify snapshot_not_found and invalid end_session errors.
                string missingSnap = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "restore",
                    new Dictionary<string, object?> { ["session_id"] = s1, ["name"] = "does_not_exist" },
                    expectError: true,
                    ct: cts.Token);
                Assert.Contains("snapshot_not_found", missingSnap);

                string invalidEnd = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "end_session",
                    new Dictionary<string, object?>(),
                    expectError: true,
                    ct: cts.Token);
                Assert.Contains("invalid_argument", invalidEnd);

                // Free one slot and confirm a new session can be created.
                await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "end_session",
                    new Dictionary<string, object?> { ["session_id"] = s2 },
                    ct: cts.Token);

                string s3Out = await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "load_hep",
                    new Dictionary<string, object?> { ["path"] = hepPath },
                    ct: cts.Token);
                Assert.Contains("[META]", s3Out);

                await McpStdioTestHarness.CallToolTextAsync(
                    client,
                    "end_session",
                    new Dictionary<string, object?> { ["all"] = true },
                    ct: cts.Token);
            }
        }
        finally
        {
            McpStdioTestHarness.ForceDeleteDirectory(workDir);
        }
    }
}
