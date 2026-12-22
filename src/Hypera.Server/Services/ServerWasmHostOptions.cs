using Hypera.Web.UI.Services;

namespace Hypera.Server.Services;

public enum ServerExecutionMode
{
    Server = 0,
    Hybrid = 1,
    ClientWasm = 2,
}

/// <summary>
/// Resolves whether a compiled <c>Hypera.Wasm</c> static runtime bundle is available to serve under
/// <c>/wasm-runtime/</c> and exposes <see cref="IClientWasmPlayCapability"/> to <c>Hypera.Web.UI</c>.
/// </summary>
public sealed class ServerWasmHostOptions : IClientWasmPlayCapability
{
    public const string RuntimeRequestPath = "/wasm-runtime";

    public ServerWasmHostOptions(IConfiguration configuration, IWebHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        string rawMode = configuration["Hypera:ExecutionMode"] ?? "Hybrid";
        ExecutionMode = Enum.TryParse(rawMode, ignoreCase: true, out ServerExecutionMode parsed)
            ? parsed
            : ServerExecutionMode.Hybrid;

        string? configuredDir = configuration["Hypera:WasmRuntimeDirectory"];
        (RuntimePhysicalDirectory, RuntimeFrameworkDirectory, RuntimeImeDirectory) = ResolveRuntimeDirectories(configuredDir, environment);
    }

    public ServerExecutionMode ExecutionMode { get; }

    public string? RuntimePhysicalDirectory { get; }

    public string? RuntimeFrameworkDirectory { get; }

    public string? RuntimeImeDirectory { get; }

    public bool IsAvailable =>
        ExecutionMode != ServerExecutionMode.Server &&
        !string.IsNullOrWhiteSpace(RuntimePhysicalDirectory);

    public bool PreferClientWasmByDefault =>
        IsAvailable && ExecutionMode == ServerExecutionMode.ClientWasm;

    public string BuildClientPlayUrl(Guid appId, Guid? versionId = null, string? languageCode = null)
    {
        var query = new List<string>(2);
        if (versionId.HasValue && versionId.Value != Guid.Empty)
        {
            query.Add($"versionId={versionId.Value:D}");
        }

        if (!string.IsNullOrWhiteSpace(languageCode))
        {
            query.Add($"lang={Uri.EscapeDataString(languageCode.Trim())}");
        }

        return query.Count == 0
            ? $"/play-wasm/{appId:D}"
            : $"/play-wasm/{appId:D}?{string.Join('&', query)}";
    }

    private static (string? RootDir, string? SeparateFrameworkDir, string? SeparateImeDir) ResolveRuntimeDirectories(string? configuredDir, IWebHostEnvironment env)
    {
        var singleRootCandidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuredDir))
        {
            singleRootCandidates.Add(Path.IsPathRooted(configuredDir)
                ? configuredDir
                : Path.Combine(env.ContentRootPath, configuredDir));
        }

        singleRootCandidates.Add(Path.Combine(env.ContentRootPath, "wasm-runtime"));
        if (!string.IsNullOrWhiteSpace(env.WebRootPath))
        {
            singleRootCandidates.Add(Path.Combine(env.WebRootPath, "wasm-runtime"));
        }

        foreach (string dir in singleRootCandidates)
        {
            if (HasSdkScripts(dir))
            {
                return (dir, null, null);
            }
        }

        // Development auto-discovery: sibling src/Hypera.Wasm/wwwroot + bin/{Release|Debug}/net10.0/wwwroot/_framework
        string devWwwroot = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "Hypera.Wasm", "wwwroot"));
        if (HasSdkScripts(devWwwroot))
        {
            string[] fwCandidates =
            [
                Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "Hypera.Wasm", "bin", "Release", "net10.0", "wwwroot", "_framework")),
                Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "Hypera.Wasm", "bin", "Debug", "net10.0", "wwwroot", "_framework")),
            ];
            string? devImeDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "Hypera.Input", "Resources", "ime"));
            if (!Directory.Exists(devImeDir))
            {
                devImeDir = null;
            }

            foreach (string fwDir in fwCandidates)
            {
                if (Directory.Exists(fwDir) && File.Exists(Path.Combine(fwDir, "dotnet.js")))
                {
                    return (devWwwroot, fwDir, devImeDir);
                }
            }
        }

        return (null, null, null);
    }

    private static bool HasSdkScripts(string dir) =>
        Directory.Exists(dir) &&
        File.Exists(Path.Combine(dir, "hypera-wasm.js")) &&
        File.Exists(Path.Combine(dir, "hypera-worker.js"));
}
