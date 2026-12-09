using System.ComponentModel;
using System.Globalization;
using System.Text;
using Hypera.Mcp.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Hypera.Mcp.Tools;

[McpServerToolType]
public sealed class GameSessionTools
{
    private readonly McpSessionManager _sessions;

    public GameSessionTools(McpSessionManager sessions)
    {
        _sessions = sessions;
    }

    [McpServerTool(Name = "load_hep", Title = "Load Game Package", Destructive = false, OpenWorld = false)]
    [Description(
        "Load an Emuera/Hypera game package (.hep, .heb, .zip) or raw game directory into an isolated headless session. " +
        "Returns the initial formatted screen, active buttons, and [META] footer containing session_id.")]
    public Task<CallToolResult> LoadHepAsync(
        [Description("Path to a .hep, .heb, .zip package, or raw Emuera game directory.")]
        string path,
        [Description("Optional save directory path. Strictly read-only seed in 'cow' mode; exclusively leased writable directory in 'direct' mode.")]
        string? save_dir = null,
        [Description("Storage isolation mode: 'cow' (default, isolated in-memory Copy-on-Write) or 'direct' (exclusive disk writes to save_dir).")]
        string? storage_mode = "cow",
        [Description("Automatically confirm WAIT/PRINTW pauses until a real input prompt (default: true).")]
        bool auto_advance_wait = true,
        [Description("Automatically fast-forward short-timeout INPUTMOUSEKEY animation loops at 0ms (default: true).")]
        bool auto_skip_animations = true,
        [Description("Include loc=@Function:Line in the [META] footer (default: true).")]
        bool include_loc = true,
        [Description("Idle timeout in seconds before automatic session eviction (default: 900, max: 3600).")]
        int idle_timeout_sec = McpSessionDefaults.DefaultIdleTimeoutSec,
        [Description("Optional deterministic RNG seed for reproducible runs.")]
        long? seed = null,
        [Description("Optional existing save slot index to load immediately after boot (e.g. 1 for save01.sav).")]
        int? load_save_slot = null,
        [Description("Allow overriding configurable soft resource limits (.hep/.heb size and count caps) for trusted large packages (default: false, fail-safe deny).")]
        bool allowLargePackage = false,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new McpSessionException(McpErrorCodes.InvalidArgument, "Parameter 'path' is required.");
            }

            McpStorageMode parsedMode = McpStorageModeParser.Parse(storage_mode);
            var options = new McpLoadGameOptions
            {
                Path = path,
                SaveDir = save_dir,
                StorageMode = parsedMode,
                AutoAdvanceWait = auto_advance_wait,
                AutoSkipAnimations = auto_skip_animations,
                IncludeLoc = include_loc,
                IdleTimeoutSec = idle_timeout_sec,
                Seed = seed,
                LoadSaveSlot = load_save_slot,
                AllowLargePackage = allowLargePackage,
            };

            McpTurnResult result = await _sessions.LoadGameAsync(options, cancellationToken).ConfigureAwait(false);
            return FormatTurnResult(result);
        });
    }

    [McpServerTool(Name = "input", Title = "Send Game Input", Destructive = false, OpenWorld = false)]
    [Description(
        "Send a single input, batch input queue, virtual timeout, or mouse click to an active session. " +
        "Returns incremental or redrawn screen output, inline image placeholders, active buttons, and [META] footer.")]
    public Task<CallToolResult> InputAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Single input value (integer button ID, string input, or empty string for Enter/confirm).")]
        string? value = null,
        [Description("Optional batch queue of sequential inputs executed in one call; stops early on fault, completion, or invalid BINPUT.")]
        string[]? inputs = null,
        [Description("Trigger a virtual timeout for timed prompts such as TINPUT/TWAIT/timed INPUTMOUSEKEY (default: false).")]
        bool timeout = false,
        [Description("Optional mouse X coordinate for mouse/click prompts.")]
        int? mouse_x = null,
        [Description("Optional mouse Y coordinate for mouse/click prompts.")]
        int? mouse_y = null,
        [Description("Optional mouse button code for mouse prompts.")]
        int? mouse_button = null,
        [Description("Optional per-turn override for auto-advancing WAIT/PRINTW pauses.")]
        bool? auto_advance_wait = null,
        [Description("Optional per-turn override for auto-skipping short-timeout INPUTMOUSEKEY animations.")]
        bool? auto_skip_animations = null,
        [Description("Optional per-turn override for maximum auto-advanced WAIT pauses.")]
        int? max_waits = null,
        [Description("Optional per-turn override for including loc=@Function:Line in [META].")]
        bool? include_loc = null,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            RequireSessionId(session_id);

            var options = new McpInputOptions
            {
                Value = value,
                Inputs = inputs,
                Timeout = timeout,
                MouseX = mouse_x,
                MouseY = mouse_y,
                MouseButton = mouse_button,
                AutoAdvanceWait = auto_advance_wait,
                AutoSkipAnimations = auto_skip_animations,
                MaxWaits = max_waits,
                IncludeLoc = include_loc,
            };

            McpTurnResult result = await _sessions.SendInputAsync(session_id, options, cancellationToken).ConfigureAwait(false);
            return FormatTurnResult(result);
        });
    }

    [McpServerTool(Name = "get_screen", Title = "Get Full Screen", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description(
        "Read-only snapshot of the full visible console screen, active buttons, and CBG/background image layers without advancing the game.")]
    public Task<CallToolResult> GetScreenAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Optional maximum number of recent visible lines to include.")]
        int? max_lines = null,
        [Description("Include all active buttons without the default 40-button footer cap (default: true).")]
        bool include_all_buttons = true,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            RequireSessionId(session_id);

            McpScreenResult result = await _sessions
                .GetScreenAsync(session_id, max_lines, include_all_buttons, cancellationToken)
                .ConfigureAwait(false);
            return result.FormattedScreen;
        });
    }

    [McpServerTool(Name = "screenshot", Title = "Render Screenshot PNG", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description(
        "Render the current console and graphics layers via Skia to a PNG file on disk and return its path and dimensions (no base64).")]
    public Task<CallToolResult> ScreenshotAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Optional output PNG file path. If omitted, writes a unique PNG inside the session temp directory.")]
        string? output_path = null,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            RequireSessionId(session_id);

            McpScreenshotResult result = await _sessions
                .TakeScreenshotAsync(session_id, output_path, cancellationToken)
                .ConfigureAwait(false);

            return string.Format(
                CultureInfo.InvariantCulture,
                "[SCREENSHOT] session={0} | path={1} | dimensions={2}x{3} | bytes={4}",
                result.SessionId,
                result.OutputPath,
                result.Width,
                result.Height,
                result.Bytes);
        });
    }

    [McpServerTool(Name = "list_sessions", Title = "List Active Sessions", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("List all active game sessions with their IDs, game path, idle time, status, and in-memory snapshots.")]
    public CallToolResult ListSessions()
    {
        return McpToolResponses.Run(() =>
        {
            IReadOnlyList<McpSessionSummary> sessions = _sessions.ListSessions();
            var sb = new StringBuilder();
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "[SESSIONS] active={0}/{1}",
                sessions.Count,
                _sessions.MaxSessions);

            if (sessions.Count == 0)
            {
                sb.AppendLine();
                sb.Append("(none)");
                return sb.ToString();
            }

            foreach (McpSessionSummary item in sessions)
            {
                sb.AppendLine();
                string snaps = item.MemorySnapshots.Count == 0
                    ? "(none)"
                    : string.Join(", ", item.MemorySnapshots);
                string locPart = string.IsNullOrWhiteSpace(item.Location) ? string.Empty : $" | loc={item.Location}";

                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "- session={0} | status={1} | mode={2} | idle={3:0.0}s/{4}s{5} | title={6} | path={7} | snapshots=[{8}] | transcript={9}",
                    item.SessionId,
                    item.Status,
                    item.StorageMode.ToString().ToLowerInvariant(),
                    item.IdleSeconds,
                    item.IdleTimeoutSec,
                    locPart,
                    item.GameTitle,
                    item.GamePath,
                    snaps,
                    item.TranscriptEntryCount);
            }

            return sb.ToString();
        });
    }

    [McpServerTool(Name = "end_session", Title = "End Game Session", Destructive = true, OpenWorld = false)]
    [Description("Close and dispose one session by session_id, or all active sessions when all=true.")]
    public CallToolResult EndSession(
        [Description("Target session_id to close and dispose. Required unless all=true.")]
        string? session_id = null,
        [Description("When true, closes and disposes every active session (default: false).")]
        bool all = false)
    {
        return McpToolResponses.Run(() =>
        {
            if (all)
            {
                int closed = _sessions.EndAllSessions();
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "[END_SESSION] closed_all={0} | active={1}",
                    closed,
                    _sessions.ActiveSessionCount);
            }

            if (string.IsNullOrWhiteSpace(session_id))
            {
                throw new McpSessionException(
                    McpErrorCodes.InvalidArgument,
                    "Provide either 'session_id' or set 'all=true'.");
            }

            if (!_sessions.EndSession(session_id))
            {
                throw new McpSessionException(
                    McpErrorCodes.SessionNotFound,
                    $"Session '{session_id}' was not found.");
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "[END_SESSION] closed={0} | active={1}",
                session_id,
                _sessions.ActiveSessionCount);
        });
    }

    internal static void RequireSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, "Parameter 'session_id' is required.");
        }
    }

    private static string FormatTurnResult(McpTurnResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.FormattedOutput))
        {
            return result.FormattedOutput;
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "[META] session={0} | status={1}",
            result.SessionId,
            result.Status);
    }
}

internal static class McpToolResponses
{
    public static CallToolResult Ok(string text) => new()
    {
        IsError = false,
        Content = [new TextContentBlock { Text = text }],
    };

    public static CallToolResult Error(string errorCode, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"[ERROR code={errorCode}] {message}" }],
    };

    public static CallToolResult Run(Func<string> action)
    {
        try
        {
            return Ok(action());
        }
        catch (McpSessionException ex)
        {
            return Error(ex.ErrorCode, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return Error("cancelled", "Operation was cancelled.");
        }
        catch (Exception ex)
        {
            return Error("internal_error", ex.Message);
        }
    }

    public static async Task<CallToolResult> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return Ok(await action().ConfigureAwait(false));
        }
        catch (McpSessionException ex)
        {
            return Error(ex.ErrorCode, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return Error("cancelled", "Operation was cancelled.");
        }
        catch (Exception ex)
        {
            return Error("internal_error", ex.Message);
        }
    }
}
