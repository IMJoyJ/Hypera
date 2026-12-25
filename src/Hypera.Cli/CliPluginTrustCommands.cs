using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Platform.Plugins;
using Hypera.Plugins;

namespace Hypera.Cli;

/// <summary>
/// Implements author submission and signed-package download commands conforming to Section 5 of
/// <c>plugin-trust-api-contract.md</c>:
/// <c>hypera plugin submit</c>, <c>hypera plugin submission</c>, and <c>hypera plugin download</c>.
/// </summary>
internal static class CliPluginTrustCommands
{
    public const string TokenEnvironmentVariable = "HYPERA_PLUGIN_TOKEN";

    public static int HandleSubmit(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("Usage: hypera plugin submit <dir-or-hpx> [--trust-url <url>] [--token <bearer> | env HYPERA_PLUGIN_TOKEN] [--idempotency-key <key>] [-o <signed-out.hpx>] [--wait]");
            return args.Length == 0 ? 2 : 0;
        }

        string sourcePath = args[0];
        if (!Directory.Exists(sourcePath) && !File.Exists(sourcePath))
        {
            Console.Error.WriteLine($"[hypera] Plugin folder or .hpx archive not found: '{sourcePath}'.");
            return 2;
        }

        string? trustUrl = null;
        string? token = null;
        string? idempotencyKey = null;
        string? outputPath = null;
        bool wait = false;

        for (int i = 1; i < args.Length; i++)
        {
            if (TryReadOpt(args, ref i, "--trust-url", out string? urlVal, out bool missingUrl))
            {
                if (missingUrl || string.IsNullOrWhiteSpace(urlVal))
                {
                    Console.Error.WriteLine("[hypera] Missing URL for '--trust-url'.");
                    return 2;
                }

                trustUrl = urlVal;
                continue;
            }

            if (TryReadOpt(args, ref i, "--token", out string? tokVal, out bool missingTok))
            {
                if (missingTok || string.IsNullOrWhiteSpace(tokVal))
                {
                    Console.Error.WriteLine("[hypera] Missing bearer token for '--token'.");
                    return 2;
                }

                token = tokVal;
                continue;
            }

            if (TryReadOpt(args, ref i, "--idempotency-key", out string? idemVal, out bool missingIdem))
            {
                if (missingIdem || string.IsNullOrWhiteSpace(idemVal))
                {
                    Console.Error.WriteLine("[hypera] Missing value for '--idempotency-key'.");
                    return 2;
                }

                idempotencyKey = idemVal;
                continue;
            }

            if (TryReadOpt(args, ref i, "-o", out string? outVal, out bool missingOut)
                || TryReadOpt(args, ref i, "--output", out outVal, out missingOut))
            {
                if (missingOut || string.IsNullOrWhiteSpace(outVal))
                {
                    Console.Error.WriteLine("[hypera] Missing output file path for '-o/--output'.");
                    return 2;
                }

                outputPath = outVal;
                continue;
            }

            if (args[i].Equals("--wait", StringComparison.OrdinalIgnoreCase))
            {
                wait = true;
                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin submit': '{args[i]}'.");
            return 2;
        }

        string? baseUrl = OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl(trustUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            Console.Error.WriteLine("[hypera] Trust service URL is disabled. Pass '--trust-url <url>' or set HYPERA_TRUST_URL.");
            return 2;
        }

        token ??= Environment.GetEnvironmentVariable(TokenEnvironmentVariable)?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine($"[hypera] Missing author bearer token. Pass '--token <bearer>' or set {TokenEnvironmentVariable}.");
            return 2;
        }

        // Open and validate locally first (exact same engine as the trust service!).
        PluginLoadResult opened = PluginPackage.Open(sourcePath);
        if (opened.Package is not { } pkg)
        {
            foreach (Diagnostic problem in opened.Problems)
            {
                Console.Error.WriteLine($"[error] {opened.PlaceOf(problem)}: {problem.Code}: {problem.FormatMessage(HyperaLocalizer.Default)}");
            }

            return 1;
        }

        byte[] rawHpx = Directory.Exists(sourcePath)
            ? PluginPackageWriter.ToBytes(pkg)
            : File.ReadAllBytes(sourcePath);

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = "sha256-" + Convert.ToHexStringLower(SHA256.HashData(rawHpx))[..32];
        }

        using HttpClient http = CreateHttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/submissions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        req.Content = new ByteArrayContent(rawHpx);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        HttpResponseMessage resp;
        try
        {
            resp = http.SendAsync(req).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"[hypera] Failed to submit plugin to '{baseUrl}': {ex.Message}");
            return 1;
        }

        using (resp)
        {
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                PrintProblemError(resp.StatusCode, body);
                return 1;
            }

            if (!TryPrintSubmissionJson(body, out string? submissionId, out string? state, out string? digest))
            {
                Console.WriteLine(body);
                return 0;
            }

            if (wait && !string.IsNullOrWhiteSpace(submissionId) && state is "checking" or "in-review")
            {
                (state, digest) = PollSubmission(http, baseUrl, token, submissionId);
            }

            if (!string.IsNullOrWhiteSpace(outputPath) && state == "signed" && !string.IsNullOrWhiteSpace(digest))
            {
                return DownloadSignedPackageInternal(http, baseUrl, digest, outputPath);
            }

            return state == "rejected" ? 1 : 0;
        }
    }

    public static int HandleSubmissionStatus(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("Usage: hypera plugin submission <submissionId> [--trust-url <url>] [--token <bearer> | env HYPERA_PLUGIN_TOKEN]");
            return args.Length == 0 ? 2 : 0;
        }

        string submissionId = args[0];
        string? trustUrl = null;
        string? token = null;

        for (int i = 1; i < args.Length; i++)
        {
            if (TryReadOpt(args, ref i, "--trust-url", out string? urlVal, out bool missingUrl))
            {
                if (missingUrl || string.IsNullOrWhiteSpace(urlVal))
                {
                    Console.Error.WriteLine("[hypera] Missing URL for '--trust-url'.");
                    return 2;
                }

                trustUrl = urlVal;
                continue;
            }

            if (TryReadOpt(args, ref i, "--token", out string? tokVal, out bool missingTok))
            {
                if (missingTok || string.IsNullOrWhiteSpace(tokVal))
                {
                    Console.Error.WriteLine("[hypera] Missing bearer token for '--token'.");
                    return 2;
                }

                token = tokVal;
                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin submission': '{args[i]}'.");
            return 2;
        }

        string? baseUrl = OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl(trustUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            Console.Error.WriteLine("[hypera] Trust service URL is disabled.");
            return 2;
        }

        token ??= Environment.GetEnvironmentVariable(TokenEnvironmentVariable)?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine($"[hypera] Missing bearer token. Pass '--token <bearer>' or set {TokenEnvironmentVariable}.");
            return 2;
        }

        using HttpClient http = CreateHttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/submissions/{Uri.EscapeDataString(submissionId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage resp;
        try
        {
            resp = http.SendAsync(req).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"[hypera] Request failed: {ex.Message}");
            return 1;
        }

        using (resp)
        {
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                PrintProblemError(resp.StatusCode, body);
                return 1;
            }

            TryPrintSubmissionJson(body, out _, out string? state, out _);
            return state == "rejected" ? 1 : 0;
        }
    }

    public static int HandleDownload(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("Usage: hypera plugin download <packageDigest> -o <out.hpx> [--trust-url <url>]");
            return args.Length == 0 ? 2 : 0;
        }

        string digest = args[0].Trim().ToLowerInvariant();
        if (digest.Length != SHA512.HashSizeInBytes * 2 || !digest.All(char.IsAsciiHexDigitLower))
        {
            Console.Error.WriteLine("[hypera] Package digest must be 128 lowercase hex characters (SHA-512).");
            return 2;
        }

        string? outputPath = null;
        string? trustUrl = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (TryReadOpt(args, ref i, "-o", out string? outVal, out bool missingOut)
                || TryReadOpt(args, ref i, "--output", out outVal, out missingOut))
            {
                if (missingOut || string.IsNullOrWhiteSpace(outVal))
                {
                    Console.Error.WriteLine("[hypera] Missing output file path for '-o/--output'.");
                    return 2;
                }

                outputPath = outVal;
                continue;
            }

            if (TryReadOpt(args, ref i, "--trust-url", out string? urlVal, out bool missingUrl))
            {
                if (missingUrl || string.IsNullOrWhiteSpace(urlVal))
                {
                    Console.Error.WriteLine("[hypera] Missing URL for '--trust-url'.");
                    return 2;
                }

                trustUrl = urlVal;
                continue;
            }

            Console.Error.WriteLine($"[hypera] Unknown option for 'plugin download': '{args[i]}'.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Console.Error.WriteLine("[hypera] Output path is required ('-o <file.hpx>').");
            return 2;
        }

        string? baseUrl = OfficialPluginTrustDefaults.ResolveConfiguredBaseUrl(trustUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            Console.Error.WriteLine("[hypera] Trust service URL is disabled.");
            return 2;
        }

        using HttpClient http = CreateHttpClient();
        return DownloadSignedPackageInternal(http, baseUrl, digest, outputPath);
    }

    private static (string? State, string? Digest) PollSubmission(HttpClient http, string baseUrl, string token, string submissionId)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            Thread.Sleep(TimeSpan.FromSeconds(2));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/submissions/{Uri.EscapeDataString(submissionId)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage resp = http.SendAsync(req).GetAwaiter().GetResult();
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                PrintProblemError(resp.StatusCode, body);
                return ("error", null);
            }

            if (TryPrintSubmissionJson(body, out _, out string? state, out string? digest) && state is "signed" or "rejected")
            {
                return (state, digest);
            }
        }

        return ("in-review", null);
    }

    private static int DownloadSignedPackageInternal(HttpClient http, string baseUrl, string expectedDigest, string outputPath)
    {
        HttpResponseMessage resp;
        try
        {
            resp = http.GetAsync($"{baseUrl}/v1/packages/{expectedDigest}").GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"[hypera] Download failed: {ex.Message}");
            return 1;
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                string errBody = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                PrintProblemError(resp.StatusCode, errBody);
                return 1;
            }

            byte[] bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            using var ms = new MemoryStream(bytes, writable: false);
            PluginLoadResult opened = PluginPackage.Open(ms, Path.GetFileName(outputPath));
            if (opened.Package is not { } pkg)
            {
                Console.Error.WriteLine("[hypera] Downloaded file is not a valid .hpx plugin archive.");
                return 1;
            }

            if (!string.Equals(pkg.PackageDigest, expectedDigest, StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"[hypera] Refused downloaded archive: PackageDigest mismatch (expected {expectedDigest}, got {pkg.PackageDigest}).");
                return 1;
            }

            string fullOut = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmp = $"{fullOut}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, fullOut, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }

            Console.WriteLine($"[hypera] Downloaded verified signed plugin '{pkg.Id}' v{pkg.Version} ({bytes.Length:N0} bytes) -> {fullOut}");
            if (pkg.Signature is { } sig)
            {
                Console.WriteLine($"Signature:      {sig.Algorithm} (keyId={sig.KeyId})");
            }

            return 0;
        }
    }

    private static bool TryPrintSubmissionJson(string body, out string? submissionId, out string? state, out string? digest)
    {
        submissionId = null;
        state = null;
        digest = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            submissionId = root.TryGetProperty("submissionId", out JsonElement idEl) ? idEl.GetString() : null;
            state = root.TryGetProperty("state", out JsonElement stEl) ? stEl.GetString() : null;
            string? pluginId = root.TryGetProperty("pluginId", out JsonElement pidEl) ? pidEl.GetString() : null;
            string? version = root.TryGetProperty("version", out JsonElement verEl) ? verEl.GetString() : null;
            digest = root.TryGetProperty("packageDigest", out JsonElement digEl) ? digEl.GetString() : null;
            string? fp = root.TryGetProperty("codeFingerprint", out JsonElement fpEl) ? fpEl.GetString() : null;

            Console.WriteLine($"Submission ID:  {submissionId}");
            Console.WriteLine($"State:          {state}");
            Console.WriteLine($"Plugin:         {pluginId} v{version}");
            Console.WriteLine($"Package Digest: {digest}");
            Console.WriteLine($"Fingerprint:    {fp}");

            if (root.TryGetProperty("problems", out JsonElement probs) && probs.ValueKind == JsonValueKind.Array && probs.GetArrayLength() > 0)
            {
                foreach (JsonElement p in probs.EnumerateArray())
                {
                    string code = p.TryGetProperty("code", out JsonElement cEl) ? cEl.GetString() ?? "" : "";
                    string sev = p.TryGetProperty("severity", out JsonElement sEl) ? sEl.GetString() ?? "warning" : "warning";
                    string msg = p.TryGetProperty("message", out JsonElement mEl) ? mEl.GetString() ?? "" : "";
                    Console.WriteLine($"  [{sev}] {code}: {msg}");
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void PrintProblemError(HttpStatusCode status, string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            string code = root.TryGetProperty("code", out JsonElement c) ? c.GetString() ?? "error" : "error";
            string detail = root.TryGetProperty("detail", out JsonElement d) ? d.GetString() ?? body : body;
            Console.Error.WriteLine($"[hypera] HTTP {(int)status} ({code}): {detail}");
            if (root.TryGetProperty("problems", out JsonElement probs) && probs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement p in probs.EnumerateArray())
                {
                    string pCode = p.TryGetProperty("code", out JsonElement pc) ? pc.GetString() ?? "" : "";
                    string pMsg = p.TryGetProperty("message", out JsonElement pm) ? pm.GetString() ?? "" : "";
                    Console.Error.WriteLine($"  {pCode}: {pMsg}");
                }
            }
        }
        catch (JsonException)
        {
            Console.Error.WriteLine($"[hypera] HTTP {(int)status}: {body}");
        }
    }

    private static HttpClient CreateHttpClient() =>
        new() { Timeout = TimeSpan.FromSeconds(60) };

    private static bool TryReadOpt(string[] args, ref int index, string name, out string? value, out bool missing)
    {
        string arg = args[index];
        if (arg.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length)
            {
                value = null;
                missing = true;
                return true;
            }

            value = args[++index];
            missing = false;
            return true;
        }

        string prefix = name + "=";
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg[prefix.Length..];
            missing = value.Length == 0;
            return true;
        }

        value = null;
        missing = false;
        return false;
    }
}
