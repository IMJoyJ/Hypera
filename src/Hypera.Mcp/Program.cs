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

        (int maxSessions, string[] hostArgs) = ParseCliOptions(args);

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(hostArgs);

        // MCP stdio transport reserves stdout strictly for JSON-RPC frames.
        // Clear all default providers and route every log level to stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services.AddSingleton(_ => new McpSessionManager(maxSessions: maxSessions));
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

    private static (int MaxSessions, string[] RemainingArgs) ParseCliOptions(string[] args)
    {
        int maxSessions = McpSessionDefaults.DefaultMaxSessions;

        string? envMax = Environment.GetEnvironmentVariable("HYPERA_MCP_MAX_SESSIONS");
        if (!string.IsNullOrWhiteSpace(envMax) && int.TryParse(envMax, out int parsedEnv) && parsedEnv > 0)
        {
            maxSessions = parsedEnv;
        }

        List<string> remaining = new(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--max-sessions", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (int.TryParse(args[i + 1], out int parsedArg) && parsedArg > 0)
                {
                    maxSessions = parsedArg;
                }

                i++;
                continue;
            }

            if (arg.StartsWith("--max-sessions=", StringComparison.OrdinalIgnoreCase))
            {
                string raw = arg["--max-sessions=".Length..];
                if (int.TryParse(raw, out int parsedEq) && parsedEq > 0)
                {
                    maxSessions = parsedEq;
                }

                continue;
            }

            remaining.Add(arg);
        }

        return (maxSessions, remaining.ToArray());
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
            "Hypera MCP server started (maxSessions={MaxSessions}).",
            _sessionManager.MaxSessions);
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
