using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Persistence;
using Hypera.VirtualFs;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Hypera.Mcp.Tests;

internal static partial class McpStdioTestHarness
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    static McpStdioTestHarness()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string LocateMcpServerDll()
    {
        string testsBin = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string direct = Path.Combine(testsBin, "hypera-mcp.dll");
        if (File.Exists(direct))
        {
            return direct;
        }

        string tfm = Path.GetFileName(testsBin);
        string? configDir = Path.GetDirectoryName(testsBin);
        string configName = configDir is not null ? Path.GetFileName(configDir) : "Debug";
        string? repoRoot = FindRepoRoot(testsBin);

        if (repoRoot is not null)
        {
            string matched = Path.Combine(repoRoot, "src", "Hypera.Mcp", "bin", configName, tfm, "hypera-mcp.dll");
            if (File.Exists(matched))
            {
                return matched;
            }

            foreach (string cfg in new[] { configName, "Debug", "Release" }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(repoRoot, "src", "Hypera.Mcp", "bin", cfg, tfm, "hypera-mcp.dll");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException(
            $"Could not locate 'hypera-mcp.dll' relative to '{AppContext.BaseDirectory}'.");
    }

    public static async Task<(McpClient Client, ConcurrentQueue<string> StderrLines)> StartStdioClientAsync(
        int? maxSessions = null,
        CancellationToken ct = default)
    {
        string dllPath = LocateMcpServerDll();
        var stderrLines = new ConcurrentQueue<string>();

        List<string> args = [dllPath];
        if (maxSessions.HasValue)
        {
            args.Add("--max-sessions");
            args.Add(maxSessions.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "hypera-mcp-e2e",
            Command = "dotnet",
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(dllPath),
            StandardErrorLines = line => stderrLines.Enqueue(line),
            ShutdownTimeout = TimeSpan.FromSeconds(10),
        });

        McpClient client = await McpClient.CreateAsync(transport, cancellationToken: ct).ConfigureAwait(false);
        return (client, stderrLines);
    }

    public static async Task<string> CallToolTextAsync(
        McpClient client,
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        bool expectError = false,
        CancellationToken ct = default)
    {
        CallToolResult result = await client
            .CallToolAsync(toolName, arguments, cancellationToken: ct)
            .ConfigureAwait(false);

        string text = string.Join(
            Environment.NewLine,
            result.Content.OfType<TextContentBlock>().Select(b => b.Text));

        if (expectError)
        {
            Assert.True(
                result.IsError == true,
                $"Expected MCP tool '{toolName}' to return IsError=true, but got success:\n{text}");
        }
        else
        {
            Assert.True(
                result.IsError != true,
                $"Expected MCP tool '{toolName}' to succeed, but got IsError=true:\n{text}");
        }

        return text;
    }

    public static string ExtractSessionId(string toolOutput)
    {
        Match m = SessionIdRegex().Match(toolOutput);
        Assert.True(m.Success, $"Could not find 'session=<id>' in tool output:\n{toolOutput}");
        return m.Groups[1].Value;
    }

    public static string ExtractTagField(string toolOutput, string key)
    {
        Match m = Regex.Match(toolOutput, $@"\b{Regex.Escape(key)}=([^|\s]+)");
        Assert.True(m.Success, $"Could not find '{key}=...' in tool output:\n{toolOutput}");
        return m.Groups[1].Value.Trim();
    }

    public static string BuildSyntheticGameHep(string workDir)
    {
        string gameDir = Path.Combine(workDir, "SyntheticGameSrc");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        Encoding sjis = Encoding.GetEncoding(932);
        File.WriteAllText(
            Path.Combine(gameDir, "CSV", "GameBase.csv"),
            "コード,9001\nバージョン,1000\nタイトル,Hypera MCP Synthetic QA\n",
            sjis);

        File.WriteAllText(
            Path.Combine(gameDir, "emuera.config"),
            "ウィンドウ幅:640\nウィンドウ高さ:480\nフォントサイズ:18\n一行の高さ:22\nセーブデータをsavフォルダ内に作成する:YES\n",
            Encoding.UTF8);

        File.WriteAllText(
            Path.Combine(gameDir, "ERB", "Main.erb"),
            """
            @SYSTEM_TITLE
            FLAG:10 = 10
            DAY = 1
            STR:0 = INIT_STATE
            PRINTW Booting synthetic QA suite...
            PRINTL Intro pause complete.
            WAIT
            CALL PLAY_ANIM
            JUMP MAIN_HUB

            @PLAY_ANIM
            #DIM DYNAMIC FRAME_IDX
            FOR FRAME_IDX, 0, 3
                PRINTFORML [ANIM FRAME {FRAME_IDX}]
                INPUTMOUSEKEY 80
                CLEARLINE 1
            NEXT
            PRINTL Animation finished cleanly.
            RETURN

            @MAIN_HUB
            PRINTFORML [MAIN HUB] (FLAG10={FLAG:10}, DAY={DAY}, STR0=%STR:0%)
            PRINTBUTTON "[1] Branch A", 1
            PRINTL
            PRINTBUTTON "[2] Branch B", 2
            PRINTL
            PRINTBUTTON "[3] Timed Prompt", 3
            PRINTL
            PRINTBUTTON "[4] Write CoW Files", 4
            PRINTL
            PRINTBUTTON "[5] Read CoW File", 5
            PRINTL
            PRINTBUTTON "[9] Quit", 9
            PRINTL
            INPUT
            IF RESULT == 1
                FLAG:10 = 111
                DAY = 5
                STR:0 = BRANCH_A
                PRINTL Entered Branch A!
                JUMP MAIN_HUB
            ELSEIF RESULT == 2
                FLAG:10 = 222
                DAY = 9
                STR:0 = BRANCH_B
                PRINTL Entered Branch B!
                JUMP MAIN_HUB
            ELSEIF RESULT == 3
                CALL TIMED_CHECK
                JUMP MAIN_HUB
            ELSEIF RESULT == 4
                SAVEDATA 1, "MCP_SAVE_" + TOSTR(FLAG:10)
                RESULT = SAVETEXT("TAG=" + STR:0 + ";VAL=" + TOSTR(FLAG:10), "session_note.txt")
                PRINTFORML Saved CoW files for %STR:0% ({FLAG:10}).
                JUMP MAIN_HUB
            ELSEIF RESULT == 5
                LOCALS = %LOADTEXT("session_note.txt")%
                CHKDATA 1
                PRINTFORML LOADED_NOTE=%LOCALS% | CHKDATA1={RESULT} | SAVEINFO=%RESULTS%
                JUMP MAIN_HUB
            ELSEIF RESULT == 9
                PRINTL Goodbye!
                QUIT
            ENDIF
            JUMP MAIN_HUB

            @TIMED_CHECK
            PRINTL Enter 77 within 5s or let virtual timeout trigger:
            TINPUT 5000, -1, 1
            IF RESULT == -1
                FLAG:20 = 999
                PRINTL TIMED_OUT_CLEANLY
            ELSE
                FLAG:20 = RESULT
                PRINTFORML TIMED_ANSWERED={RESULT}
            ENDIF
            RETURN
            """,
            Encoding.UTF8);

        string hepPath = Path.Combine(workDir, "synthetic_qa.hep");
        using var vfs = new PhysicalDirectoryVfs(gameDir);
        BytecodeModule module = ErbProjectCompiler.Compile(vfs);
        byte[] hebBytes = BytecodeSerializer.Serialize(module);
        HepPackageWriter.PackDirectory(gameDir, hepPath, prebuiltBytecode: hebBytes);
        return hepPath;
    }

    public static void AssertValidPngFile(string path)
    {
        Assert.True(File.Exists(path), $"Expected PNG screenshot file at '{path}'.");
        byte[] bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length > 100, $"Expected PNG '{path}' to be > 100 bytes, got {bytes.Length}.");
        Assert.Equal(PngSignature, bytes[..8]);
    }

    public static IReadOnlyList<JsonDocument> ReadAndValidateTranscriptJsonl(string path)
    {
        Assert.True(File.Exists(path), $"Expected transcript JSONL at '{path}'.");
        string[] lines = File.ReadAllLines(path, Encoding.UTF8)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();
        Assert.True(lines.Length >= 3, $"Expected at least 3 JSONL lines in '{path}', got {lines.Length}.");

        List<JsonDocument> docs = new(lines.Length);
        foreach (string line in lines)
        {
            docs.Add(JsonDocument.Parse(line));
        }

        Assert.Equal("meta", docs[0].RootElement.GetProperty("role").GetString());
        Assert.Equal("meta", docs[0].RootElement.GetProperty("type").GetString());
        return docs;
    }

    public static Dictionary<string, (long Length, DateTime LastWriteUtc, string Sha256)> CaptureDirectorySnapshot(string dir)
    {
        var result = new Dictionary<string, (long, DateTime, string)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir))
        {
            return result;
        }

        foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
            var info = new FileInfo(file);
            using FileStream fs = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string hash = Convert.ToHexString(SHA256.HashData(fs));
            result[rel] = (info.Length, info.LastWriteTimeUtc, hash);
        }

        return result;
    }

    public static void AssertDirectoryUnchanged(
        string dir,
        Dictionary<string, (long Length, DateTime LastWriteUtc, string Sha256)> before)
    {
        var after = CaptureDirectorySnapshot(dir);
        Assert.Equal(before.Count, after.Count);
        foreach ((string rel, var expected) in before)
        {
            Assert.True(after.TryGetValue(rel, out var actual), $"File '{rel}' disappeared from '{dir}'.");
            Assert.Equal(expected.Length, actual.Length);
            Assert.Equal(expected.LastWriteUtc, actual.LastWriteUtc);
            Assert.Equal(expected.Sha256, actual.Sha256);
        }
    }

    public static async Task<IReadOnlyList<string>> ProbeRawStdioHandshakeLinesAsync(CancellationToken ct = default)
    {
        string dllPath = LocateMcpServerDll();
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = Path.GetDirectoryName(dllPath),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(dllPath);

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start hypera-mcp.");
        try
        {
            string initReq =
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"raw-probe","version":"1.0.0"}}}""";
            string initializedNotif =
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
            string listToolsReq =
                """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""";

            await proc.StandardInput.WriteLineAsync(initReq).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(ct).ConfigureAwait(false);

            string? line1 = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            Assert.False(string.IsNullOrWhiteSpace(line1), "Expected JSON-RPC initialize response on stdout.");

            await proc.StandardInput.WriteLineAsync(initializedNotif).ConfigureAwait(false);
            await proc.StandardInput.WriteLineAsync(listToolsReq).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(ct).ConfigureAwait(false);

            string? line2 = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            Assert.False(string.IsNullOrWhiteSpace(line2), "Expected JSON-RPC tools/list response on stdout.");

            proc.StandardInput.Close();
            List<string> lines = [line1!, line2!];
            while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } extra)
            {
                if (!string.IsNullOrWhiteSpace(extra))
                {
                    lines.Add(extra);
                }
            }

            proc.WaitForExit(10_000);
            return lines;
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    public static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(entry, FileAttributes.Normal); } catch { }
        }

        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static string? FindRepoRoot(string startDir)
    {
        DirectoryInfo? dir = new(startDir);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hypera.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    [GeneratedRegex(@"\bsession=([A-Za-z0-9_-]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SessionIdRegex();
}
