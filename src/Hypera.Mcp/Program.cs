using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Hypera.Mcp.Sessions;
using Hypera.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Hypera.Mcp;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        McpCliOptions cli;
        try
        {
            cli = ParseCliOptions(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"[hypera-mcp] Invalid CLI option: {ex.Message}");
            return 2;
        }

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(cli.RemainingArgs);

        // MCP stdio transport reserves stdout strictly for JSON-RPC frames.
        // Clear all default providers and route every log level to stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services.AddSingleton(_ => new McpSessionManager(
            maxSessions: cli.MaxSessions,
            allowLargePackage: cli.AllowLargePackage,
            decodeParallelism: cli.DecodeParallelism));
        builder.Services.AddHostedService<McpSessionLifetimeService>();

        JsonSerializerOptions toolJsonOptions = CreateToolJsonOptions();

        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "hypera-mcp",
                    Version = GetVersionString(),
                };
                options.ServerInstructions =
                    "Hypera MCP server for headless interactive playtesting and QA of Emuera/Hypera games (.hep, .heb, .zip, or raw directories). " +
                    "Call load_hep to open an isolated session, drive gameplay via input, inspect state via get_screen/inspect_vars/screenshot, " +
                    "branch with snapshot/restore or .hss export_snapshot/import_snapshot, export logs via export_transcript, and dispose via end_session.";
            })
            .WithStdioServerTransport()
            .WithTools<GameSessionTools>(toolJsonOptions)
            .WithTools<StateAndExportTools>(toolJsonOptions);

        using IHost host = builder.Build();
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    internal static McpCliOptions ParseCliOptions(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        int maxSessions = McpSessionDefaults.DefaultMaxSessions;
        bool allowLargePackage = false;
        int decodeParallelism = McpSessionDefaults.DefaultDecodeParallelism;

        string? envMax = Environment.GetEnvironmentVariable("HYPERA_MCP_MAX_SESSIONS");
        if (!string.IsNullOrWhiteSpace(envMax) && int.TryParse(envMax, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedEnv) && parsedEnv > 0)
        {
            maxSessions = parsedEnv;
        }

        List<string> remaining = new(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--max-sessions", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedArg) && parsedArg > 0)
                {
                    maxSessions = parsedArg;
                }

                i++;
                continue;
            }

            if (arg.StartsWith("--max-sessions=", StringComparison.OrdinalIgnoreCase))
            {
                string raw = arg["--max-sessions=".Length..];
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedEq) && parsedEq > 0)
                {
                    maxSessions = parsedEq;
                }

                continue;
            }

            if (arg.Equals("--allow-large-package", StringComparison.OrdinalIgnoreCase))
            {
                allowLargePackage = true;
                continue;
            }

            if (arg.Equals("--decode-parallelism", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException("Option '--decode-parallelism' requires a non-negative integer value (0 = auto, 1 = single-threaded).");
                }

                decodeParallelism = ParseDecodeParallelism(args[++i]);
                continue;
            }

            if (arg.StartsWith("--decode-parallelism=", StringComparison.OrdinalIgnoreCase))
            {
                decodeParallelism = ParseDecodeParallelism(arg["--decode-parallelism=".Length..]);
                continue;
            }

            remaining.Add(arg);
        }

        return new McpCliOptions(maxSessions, allowLargePackage, decodeParallelism, remaining.ToArray());
    }

    private static int ParseDecodeParallelism(string raw)
    {
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
        {
            throw new ArgumentException(
                $"Invalid value '{raw}' for '--decode-parallelism'. Expected a non-negative integer (0 = auto, 1 = single-threaded).");
        }

        return parsed;
    }

    private static string GetVersionString()
    {
        Assembly assembly = typeof(Program).Assembly;
        string? infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            int plusIndex = infoVersion.IndexOf('+');
            return plusIndex > 0 ? infoVersion[..plusIndex] : infoVersion;
        }

        return assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    private static JsonSerializerOptions CreateToolJsonOptions()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                McpToolJsonContext.Default,
                McpJsonUtilities.DefaultOptions.TypeInfoResolver),
        };
        options.MakeReadOnly();
        return options;
    }
}

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(CallToolResult))]
internal sealed partial class McpToolJsonContext : JsonSerializerContext;

internal readonly record struct McpCliOptions(
    int MaxSessions,
    bool AllowLargePackage,
    int DecodeParallelism,
    string[] RemainingArgs);

internal sealed class McpSessionLifetimeService : IHostedService
{
    private readonly McpSessionManager _sessionManager;
    private readonly ILogger<McpSessionLifetimeService> _logger;

    public McpSessionLifetimeService(
        McpSessionManager sessionManager,
        ILogger<McpSessionLifetimeService> logger)
    {
        _sessionManager = sessionManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Hypera MCP server started (maxSessions={MaxSessions}, allowLargePackage={AllowLargePackage}, decodeParallelism={DecodeParallelism}).",
            _sessionManager.MaxSessions,
            _sessionManager.AllowLargePackage,
            _sessionManager.DecodeParallelism);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        int closed = _sessionManager.EndAllSessions();
        _logger.LogInformation(
            "Hypera MCP server stopping; closed {ClosedSessionCount} active session(s).",
            closed);
        return Task.CompletedTask;
    }
}
