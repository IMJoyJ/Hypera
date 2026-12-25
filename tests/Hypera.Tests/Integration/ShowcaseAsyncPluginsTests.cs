using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hypera.Audio;
using Hypera.Network;
using Hypera.Platform.Services;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Hosts;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Integration;

/// <summary>
/// End-to-end integration tests verifying all three Phase F interface-6.1 async showcase plugins
/// (<c>hypera.ai-narrator</c>, <c>hypera.tts-voice</c>, and <c>hypera.coop-sync</c>) against real
/// loopback HTTP/SSE/WAV/WebSocket servers using <see cref="PluginNetwork"/>, <see cref="PluginFileStorage"/>,
/// and <see cref="WebAudioTracker"/>.
/// </summary>
public sealed class ShowcaseAsyncPluginsTests
{
    private static string LocateShowcaseDir(string folderName)
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "samples", "plugins", folderName);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException($"Could not locate samples/plugins/{folderName}.");
    }

    private static int PickFreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static async Task<EngineStepStatus> RunUntilStopAsync(EmueraEngine engine, CancellationToken ct)
    {
        while (true)
        {
            EngineStepStatus status = engine.Step(100_000);
            if (status == EngineStepStatus.WaitingAsync)
            {
                await engine.WhenAsyncReady(ct);
                continue;
            }

            if (status is EngineStepStatus.Running or EngineStepStatus.Yielded)
            {
                continue;
            }

            return status;
        }
    }

    [Fact]
    public async Task AiNarratorShowcase_StreamsSseWithSecretHeader_AndPersistsHistory()
    {
        string pluginDir = LocateShowcaseDir("hypera.ai-narrator");
        PluginLoadResult opened = PluginPackage.Open(pluginDir);
        Assert.NotNull(opened.Package);
        Assert.Empty(opened.Problems.Where(static p => p.Severity == Hypera.Diagnostics.DiagnosticSeverity.Error));

        int port = PickFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/v1/");
        listener.Start();

        string? receivedAuth = null;
        string? receivedBody = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Task serverTask = Task.Run(async () =>
        {
            HttpListenerContext ctx = await listener.GetContextAsync();
            receivedAuth = ctx.Request.Headers["Authorization"];
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
            {
                receivedBody = await reader.ReadToEndAsync();
            }

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.SendChunked = true;
            string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"Moonlit \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"harbor \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"awaits.\"}}]}\n\n" +
                "data: [DONE]\n\n";
            byte[] bytes = Encoding.UTF8.GetBytes(sse);
            await ctx.Response.OutputStream.WriteAsync(bytes);
            await ctx.Response.OutputStream.FlushAsync();
            ctx.Response.Close();
        }, cts.Token);

        try
        {
            var gameVfs = new InMemoryVirtualFileSystem("ai-game");
            gameVfs.AddFile("ERH/AI.ERH", """
                #HPR_INSTR AI_SAY(STR prompt)
                #HPR_INSTR AI_RESET()
                #HPR_FUNCS AI_LAST()
                """);
            gameVfs.AddFile("ERB/TITLE.ERB", """
                @SYSTEM_TITLE
                AI_SAY "Describe the harbor."
                PRINTFORML LAST=%AI_LAST()%
                QUIT
                """);

            PluginConfigValues cfg = PluginConfigValues.Empty
                .With(opened.Package!.Manifest, "endpoint", $"http://127.0.0.1:{port}/v1")
                .With(opened.Package.Manifest, "model", "test-model-1");

            var storage = new InMemoryWritableStorage();
            using var network = new PluginNetwork(new PluginNetworkOptions { Guard = NetworkGuard.Desktop });

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(gameVfs, ownsVfs: false, options: new HyperaGameLoadOptions
            {
                AutoStartSystemFlow = true,
                WritableStorage = storage,
                Plugins = [opened.Package],
                PluginPolicy = PluginPolicy.Default,
                PluginConfig = cfg,
                Capabilities = new PluginCapabilities
                {
                    Network = network.For((pid, key) => pid == "hypera.ai-narrator" && key == "apiKey" ? "sk-secret-value-42" : null),
                    Storage = new PluginFileStorage(storage),
                },
            });

            EngineStepStatus finalStatus = await RunUntilStopAsync(host.Engine, cts.Token);
            await serverTask;

            Assert.Equal(EngineStepStatus.Completed, finalStatus);
            Assert.Equal("Bearer sk-secret-value-42", receivedAuth);
            Assert.Contains("\"model\":\"test-model-1\"", receivedBody ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("Describe the harbor.", receivedBody ?? string.Empty, StringComparison.Ordinal);

            string output = string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines());
            Assert.Contains("Moonlit harbor awaits.", output, StringComparison.Ordinal);
            Assert.Contains("LAST=Moonlit harbor awaits.", output, StringComparison.Ordinal);

            // Verify persistent history written outside saves
            Assert.True(storage.FileExists("dat/plugin_hypera.ai-narrator.json"));
            string persisted = Encoding.UTF8.GetString(storage.ReadAllBytes("dat/plugin_hypera.ai-narrator.json"));
            Assert.Contains("Moonlit harbor awaits.", persisted, StringComparison.Ordinal);
        }
        finally
        {
            listener.Close();
        }
    }

    [Fact]
    public async Task TtsVoiceShowcase_FetchesWavBytes_AndPlaysViaHprAudioPlay()
    {
        string pluginDir = LocateShowcaseDir("hypera.tts-voice");
        PluginLoadResult opened = PluginPackage.Open(pluginDir);
        Assert.NotNull(opened.Package);
        Assert.Empty(opened.Problems.Where(static p => p.Severity == Hypera.Diagnostics.DiagnosticSeverity.Error));

        byte[] minimalWav = BuildMinimalSilentWav();
        int port = PickFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string? receivedBody = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task serverTask = Task.Run(async () =>
        {
            HttpListenerContext ctx = await listener.GetContextAsync();
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
            {
                receivedBody = await reader.ReadToEndAsync();
            }

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "audio/wav";
            ctx.Response.ContentLength64 = minimalWav.Length;
            await ctx.Response.OutputStream.WriteAsync(minimalWav);
            ctx.Response.Close();
        }, cts.Token);

        try
        {
            var gameVfs = new InMemoryVirtualFileSystem("tts-game");
            gameVfs.AddFile("ERH/TTS.ERH", """
                #HPR_INSTR TTS_SPEAK(STR text)
                """);
            gameVfs.AddFile("ERB/TITLE.ERB", """
                @SYSTEM_TITLE
                TTS_SPEAK "Welcome aboard."
                PRINTL DONE
                QUIT
                """);

            PluginConfigValues cfg = PluginConfigValues.Empty
                .With(opened.Package!.Manifest, "endpoint", $"http://127.0.0.1:{port}/tts")
                .With(opened.Package.Manifest, "voice", "aria")
                .With(opened.Package.Manifest, "channel", "3")
                .With(opened.Package.Manifest, "volume", "85");

            using var audioTracker = new WebAudioTracker();
            using var network = new PluginNetwork(new PluginNetworkOptions { Guard = NetworkGuard.Desktop });

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(gameVfs, ownsVfs: false, options: new HyperaGameLoadOptions
            {
                AutoStartSystemFlow = true,
                AudioBackend = audioTracker,
                Plugins = [opened.Package],
                PluginPolicy = PluginPolicy.Default,
                PluginConfig = cfg,
                Capabilities = new PluginCapabilities
                {
                    Network = network.For(),
                },
            });

            EngineStepStatus finalStatus = await RunUntilStopAsync(host.Engine, cts.Token);
            await serverTask;

            Assert.Equal(EngineStepStatus.Completed, finalStatus);
            Assert.Contains("\"voice\":\"aria\"", receivedBody ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("Welcome aboard.", receivedBody ?? string.Empty, StringComparison.Ordinal);

            WebAudioStateSnapshot audioSnap = audioTracker.CaptureState();
            WebAudioEvent playDataEv = Assert.Single(audioSnap.RecentEvents, static e => e.Kind == WebAudioEventKind.PlaySoundEffectData);
            Assert.Equal(2, playDataEv.ChannelIndex); // HPR_AUDIO_PLAY channel 3 -> 0-based SE channel 2
            Assert.Equal(AudioContainerFormat.Wav, playDataEv.Format);
            Assert.Equal(Convert.ToBase64String(minimalWav), playDataEv.InlineAudioBase64);
        }
        finally
        {
            listener.Close();
        }
    }

    [Fact]
    public async Task CoopSyncShowcase_ConnectsWebSocket_BroadcastsAndReceivesPeerEvents()
    {
        string pluginDir = LocateShowcaseDir("hypera.coop-sync");
        PluginLoadResult opened = PluginPackage.Open(pluginDir);
        Assert.NotNull(opened.Package);
        Assert.Empty(opened.Problems.Where(static p => p.Severity == Hypera.Diagnostics.DiagnosticSeverity.Error));

        int port = PickFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var receivedMessages = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Task serverTask = Task.Run(async () =>
        {
            HttpListenerContext ctx = await listener.GetContextAsync();
            HttpListenerWebSocketContext wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null);
            using WebSocket ws = wsCtx.WebSocket;
            byte[] buf = new byte[4096];

            // Expect join + turn broadcast frames
            for (int i = 0; i < 2; i++)
            {
                WebSocketReceiveResult r = await ws.ReceiveAsync(buf, cts.Token);
                receivedMessages.Add(Encoding.UTF8.GetString(buf, 0, r.Count));
            }

            // Send a peer spectator event back down the socket
            byte[] reply = Encoding.UTF8.GetBytes("{\"type\":\"peer_cheer\",\"from\":\"Bob\"}");
            await ws.SendAsync(reply, WebSocketMessageType.Text, endOfMessage: true, cts.Token);

            // Wait briefly for client disconnect
            try
            {
                await ws.ReceiveAsync(buf, cts.Token);
            }
            catch
            {
            }
        }, cts.Token);

        try
        {
            var gameVfs = new InMemoryVirtualFileSystem("coop-game");
            gameVfs.AddFile("ERH/COOP.ERH", """
                #HPR_INSTR COOP_CONNECT()
                #HPR_INSTR COOP_BROADCAST(STR eventType, STR payloadJson)
                #HPR_INSTR COOP_POLL(INT waitMs?)
                #HPR_INSTR COOP_DISCONNECT()
                #HPR_FUNCS COOP_LAST_EVENT()
                """);
            gameVfs.AddFile("ERB/TITLE.ERB", """
                @SYSTEM_TITLE
                COOP_CONNECT
                COOP_BROADCAST "turn", "{\"day\":3}"
                COOP_POLL 5000
                PRINTFORML GOT=%COOP_LAST_EVENT()%
                COOP_DISCONNECT
                QUIT
                """);

            PluginConfigValues cfg = PluginConfigValues.Empty
                .With(opened.Package!.Manifest, "relayUrl", $"ws://127.0.0.1:{port}/room")
                .With(opened.Package.Manifest, "playerName", "Alice");

            var storage = new InMemoryWritableStorage();
            using var network = new PluginNetwork(new PluginNetworkOptions { Guard = NetworkGuard.Desktop });

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(gameVfs, ownsVfs: false, options: new HyperaGameLoadOptions
            {
                AutoStartSystemFlow = true,
                WritableStorage = storage,
                Plugins = [opened.Package],
                PluginPolicy = PluginPolicy.Default,
                PluginConfig = cfg,
                Capabilities = new PluginCapabilities
                {
                    Network = network.For(),
                    Storage = new PluginFileStorage(storage),
                },
            });

            EngineStepStatus finalStatus = await RunUntilStopAsync(host.Engine, cts.Token);
            await serverTask;

            Assert.Equal(EngineStepStatus.Completed, finalStatus);
            Assert.Equal(2, receivedMessages.Count);
            Assert.Contains("\"type\":\"join\"", receivedMessages[0], StringComparison.Ordinal);
            Assert.Contains("\"player\":\"Alice\"", receivedMessages[0], StringComparison.Ordinal);
            Assert.Contains("\"type\":\"turn\"", receivedMessages[1], StringComparison.Ordinal);
            Assert.Contains("\"day\":3", receivedMessages[1], StringComparison.Ordinal);

            string output = string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines());
            Assert.Contains("GOT={\"type\":\"peer_cheer\",\"from\":\"Bob\"}", output, StringComparison.Ordinal);
            Assert.True(storage.FileExists("dat/plugin_hypera.coop-sync.json"));
        }
        finally
        {
            listener.Close();
        }
    }

    [Fact]
    public async Task CliRun_StreamsAiNarratorSseChunksOnSingleLineWithoutSpuriousBreaks()
    {
        string cliDir = SuiteTestProcessHelper.LocateHyperaCliOutputDirectory();
        string cliDll = Path.Combine(cliDir, "hypera.dll");
        string showcaseRoot = Path.GetDirectoryName(LocateShowcaseDir("hypera.ai-narrator"))!;

        int port = PickFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/v1/");
        listener.Start();

        string? receivedAuth = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Task serverTask = Task.Run(async () =>
        {
            HttpListenerContext ctx = await listener.GetContextAsync();
            receivedAuth = ctx.Request.Headers["Authorization"];
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.SendChunked = true;

            string[] chunks = ["Moonlit ", "harbor ", "awaits."];
            foreach (string chunk in chunks)
            {
                byte[] frame = Encoding.UTF8.GetBytes($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{chunk}\"}}}}]}}\n\n");
                await ctx.Response.OutputStream.WriteAsync(frame, cts.Token);
                await ctx.Response.OutputStream.FlushAsync(cts.Token);
                await Task.Delay(35, cts.Token);
            }

            byte[] done = Encoding.UTF8.GetBytes("data: [DONE]\n\n");
            await ctx.Response.OutputStream.WriteAsync(done, cts.Token);
            await ctx.Response.OutputStream.FlushAsync(cts.Token);
            ctx.Response.Close();
        }, cts.Token);

        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_cli_stream_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "ERH"));
        Directory.CreateDirectory(Path.Combine(tempDir, "ERB"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "ERH", "AI.ERH"), """
                #HPR_INSTR AI_SAY(STR prompt)
                #HPR_FUNCS AI_LAST()
                """);
            File.WriteAllText(Path.Combine(tempDir, "ERB", "TITLE.ERB"), """
                @SYSTEM_TITLE
                AI_SAY "Stream please."
                PRINTFORML LAST=%AI_LAST()%
                QUIT
                """);

            string cfgPath = Path.Combine(tempDir, "plugin-settings.json");
            File.WriteAllText(cfgPath, $$"""
                {
                  "hypera.ai-narrator": {
                    "endpoint": "http://127.0.0.1:{{port}}/v1",
                    "model": "cli-test"
                  }
                }
                """);

            string stdout = await Task.Run(() => SuiteTestProcessHelper.RunProcess(
                "dotnet",
                [
                    cliDll,
                    "run",
                    tempDir,
                    "--plugins-dir", showcaseRoot,
                    "--allow-plugin-network",
                    "--plugin-config", cfgPath,
                    "--plugin-secret", "hypera.ai-narrator:apiKey=cli-secret-77",
                ],
                tempDir), cts.Token);

            await serverTask;

            Assert.Equal("Bearer cli-secret-77", receivedAuth);
            string plain = Regex.Replace(stdout, @"\x1b\[[0-9;]*[A-Za-z]", string.Empty);
            string[] lines = plain.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            Assert.Contains(lines, l => l.Contains("Moonlit harbor awaits.", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains("LAST=Moonlit harbor awaits.", StringComparison.Ordinal));
        }
        finally
        {
            listener.Close();
            SuiteTestProcessHelper.ForceDeleteDirectory(tempDir);
        }
    }

    private static byte[] BuildMinimalSilentWav()
    {
        // Minimal valid 44-byte PCM WAV header + 4 bytes of silence
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII);
        bw.Write("RIFF"u8);
        bw.Write(36 + 4);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);      // PCM
        bw.Write((short)1);      // Mono
        bw.Write(8000);          // Sample rate
        bw.Write(16000);         // Byte rate
        bw.Write((short)2);      // Block align
        bw.Write((short)16);     // Bits per sample
        bw.Write("data"u8);
        bw.Write(4);
        bw.Write(0);
        return ms.ToArray();
    }

    private sealed class InMemoryVirtualFileSystem(string rootDescription) : IVirtualFileSystem
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public string RootDescription { get; } = rootDescription;
        public bool IsReadOnly => true;

        public void AddFile(string virtualPath, string utf8Content) =>
            _files[VfsPathNormalizer.Normalize(virtualPath)] = new UTF8Encoding(false).GetBytes(utf8Content);

        public bool FileExists(string virtualPath) => _files.ContainsKey(VfsPathNormalizer.Normalize(virtualPath));

        public bool DirectoryExists(string virtualPath)
        {
            string norm = VfsPathNormalizer.Normalize(virtualPath).TrimEnd('/');
            if (norm.Length == 0)
            {
                return true;
            }

            string prefix = norm + "/";
            return _files.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        public Stream OpenRead(string virtualPath) =>
            new MemoryStream(_files[VfsPathNormalizer.Normalize(virtualPath)], writable: false);

        public byte[] ReadAllBytes(string virtualPath) =>
            (byte[])_files[VfsPathNormalizer.Normalize(virtualPath)].Clone();

        public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null) =>
            (overrideEncoding ?? Encoding.UTF8).GetString(_files[VfsPathNormalizer.Normalize(virtualPath)]);

        public IEnumerable<string> EnumerateFiles(string directoryPath = "", string searchPattern = "*", bool recursive = true)
        {
            string norm = VfsPathNormalizer.Normalize(directoryPath).TrimEnd('/');
            string prefix = norm.Length == 0 ? string.Empty : norm + "/";
            foreach (string key in _files.Keys)
            {
                if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string rel = key[prefix.Length..];
                if (!recursive && rel.Contains('/'))
                {
                    continue;
                }

                if (searchPattern == "*" || rel.EndsWith(searchPattern.TrimStart('*'), StringComparison.OrdinalIgnoreCase))
                {
                    yield return key;
                }
            }
        }

        public void Dispose()
        {
        }
    }
}
