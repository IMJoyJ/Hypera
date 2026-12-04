using System.ComponentModel;
using System.Globalization;
using System.Text;
using Hypera.Mcp.Sessions;
using Hypera.Persistence;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Hypera.Mcp.Tools;

[McpServerToolType]
public sealed class StateAndExportTools
{
    private readonly McpSessionManager _sessions;

    public StateAndExportTools(McpSessionManager sessions)
    {
        _sessions = sessions;
    }

    [McpServerTool(Name = "inspect_vars", Title = "Inspect Variables and Callstack", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description(
        "Read-only variable and callstack probe (e.g. DAY, TIME, CFLAG:2654:好感度, TALENT:2654:恋慕, ITEM:79656, FLAG:0) without mutating game state.")]
    public Task<CallToolResult> InspectVarsAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("List of Emuera variable expressions to evaluate read-only.")]
        string[] expressions,
        [Description("Include current VM callstack frames (@Function:Line) in output (default: true).")]
        bool include_callstack = true,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);
            IReadOnlyList<string> exprList = expressions ?? [];
            if (exprList.Count == 0 && !include_callstack)
            {
                throw new McpSessionException(
                    McpErrorCodes.InvalidArgument,
                    "Provide at least one expression in 'expressions' or set 'include_callstack=true'.");
            }

            McpInspectVarsResult result = await _sessions
                .InspectVarsAsync(session_id, exprList, include_callstack, cancellationToken)
                .ConfigureAwait(false);

            var sb = new StringBuilder();
            string locPart = string.IsNullOrWhiteSpace(result.Location) ? string.Empty : $" | loc={result.Location}";
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "[INSPECT] session={0} | status={1}{2}",
                result.SessionId,
                result.Status,
                locPart);

            foreach (McpVarInspectionEntry entry in result.Variables)
            {
                sb.AppendLine();
                if (entry.Succeeded)
                {
                    string kindSuffix = string.IsNullOrWhiteSpace(entry.ValueKind) ? string.Empty : $" ({entry.ValueKind})";
                    sb.AppendFormat(
                        CultureInfo.InvariantCulture,
                        "{0} = {1}{2}",
                        entry.Expression,
                        entry.Value ?? string.Empty,
                        kindSuffix);
                }
                else
                {
                    sb.AppendFormat(
                        CultureInfo.InvariantCulture,
                        "{0} = <ERROR: {1}>",
                        entry.Expression,
                        entry.Error ?? "Evaluation failed.");
                }
            }

            if (include_callstack && result.CallStack is not null)
            {
                sb.AppendLine();
                sb.Append("[CALLSTACK]");
                if (result.CallStack.Count == 0)
                {
                    sb.Append(" (empty)");
                }
                else
                {
                    for (int i = 0; i < result.CallStack.Count; i++)
                    {
                        sb.AppendLine();
                        sb.AppendFormat(CultureInfo.InvariantCulture, "#{0} {1}", i, result.CallStack[i]);
                    }
                }
            }

            return sb.ToString();
        });
    }

    [McpServerTool(Name = "snapshot", Title = "Capture In-Memory Snapshot", Destructive = false, OpenWorld = false)]
    [Description("Capture a named in-memory EngineSaveState checkpoint for fast branching and rollback inside the session.")]
    public Task<CallToolResult> SnapshotAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Unique snapshot name within the session (replaces existing snapshot of the same name).")]
        string name,
        [Description("Optional human-readable note stored in snapshot metadata.")]
        string? summary = null,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);
            RequireNonEmpty(name, "name");

            McpSnapshotResult result = await _sessions
                .SaveMemorySnapshotAsync(session_id, name, summary, cancellationToken)
                .ConfigureAwait(false);

            return string.Format(
                CultureInfo.InvariantCulture,
                "[SNAPSHOT] session={0} | name={1} | replaced={2} | count={3} | loc={4} | day={5} | summary={6}",
                result.SessionId,
                result.Name,
                result.ReplacedExisting ? "true" : "false",
                result.SnapshotCount,
                FormatLocation(result.Info.FunctionName, result.Info.LineNumber),
                result.Info.DayValue,
                result.Info.Summary);
        });
    }

    [McpServerTool(Name = "restore", Title = "Restore In-Memory Snapshot", Destructive = false, OpenWorld = false)]
    [Description("Restore a named in-memory EngineSaveState snapshot previously captured with snapshot.")]
    public Task<CallToolResult> RestoreAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Name of the in-memory snapshot to restore.")]
        string name,
        [Description("Push an undo checkpoint before overwriting live engine state (default: true).")]
        bool push_undo = true,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);
            RequireNonEmpty(name, "name");

            McpRestoreResult result = await _sessions
                .RestoreMemorySnapshotAsync(session_id, name, push_undo, cancellationToken)
                .ConfigureAwait(false);

            if (!result.Succeeded)
            {
                throw new McpSessionException(
                    McpErrorCodes.RestoreFailed,
                    result.ErrorMessage ?? $"Failed to restore snapshot '{name}'.");
            }

            return FormatRestoreOutput("RESTORE", result, name);
        });
    }

    [McpServerTool(Name = "export_snapshot", Title = "Export .hss Snapshot File", Destructive = false, OpenWorld = false)]
    [Description("Export the live engine state or a named in-memory snapshot to a portable Zstd-compressed .hss save-state file.")]
    public Task<CallToolResult> ExportSnapshotAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Destination .hss file path on disk.")]
        string output_path,
        [Description("Optional existing in-memory snapshot name to export. When omitted, exports the current live state.")]
        string? name = null,
        [Description("Optional summary text stored in the .hss metadata header.")]
        string? summary = null,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);
            RequireNonEmpty(output_path, "output_path");

            McpExportSnapshotResult result = await _sessions
                .ExportSnapshotFileAsync(session_id, output_path, name, summary, cancellationToken)
                .ConfigureAwait(false);

            return string.Format(
                CultureInfo.InvariantCulture,
                "[EXPORT_SNAPSHOT] session={0} | source={1} | path={2} | bytes={3} | loc={4} | day={5}",
                result.SessionId,
                result.Source,
                result.OutputPath,
                result.Bytes,
                FormatLocation(result.Metadata.FunctionName, result.Metadata.LineNumber),
                result.Metadata.DayValue);
        });
    }

    [McpServerTool(Name = "import_snapshot", Title = "Import .hss Snapshot File", Destructive = false, OpenWorld = false)]
    [Description("Import a .hss save-state file from disk and restore it into the target session.")]
    public Task<CallToolResult> ImportSnapshotAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Source .hss file path on disk.")]
        string input_path,
        [Description("Push an undo checkpoint before overwriting live engine state (default: true).")]
        bool push_undo = true,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);
            RequireNonEmpty(input_path, "input_path");

            McpRestoreResult result = await _sessions
                .ImportSnapshotFileAsync(session_id, input_path, push_undo, cancellationToken)
                .ConfigureAwait(false);

            if (!result.Succeeded)
            {
                throw new McpSessionException(
                    McpErrorCodes.RestoreFailed,
                    result.ErrorMessage ?? $"Failed to import snapshot from '{input_path}'.");
            }

            return FormatRestoreOutput("IMPORT_SNAPSHOT", result, input_path);
        });
    }

    [McpServerTool(Name = "export_transcript", Title = "Export Session Transcript JSONL", Destructive = false, OpenWorld = false)]
    [Description("Export the full session playtest transcript (meta header + game/assistant turns + events) to a JSONL file.")]
    public Task<CallToolResult> ExportTranscriptAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Destination .jsonl file path on disk.")]
        string output_path,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);
            RequireNonEmpty(output_path, "output_path");

            McpExportTranscriptResult result = await _sessions
                .ExportTranscriptJsonlAsync(session_id, output_path, cancellationToken)
                .ConfigureAwait(false);

            return string.Format(
                CultureInfo.InvariantCulture,
                "[EXPORT_TRANSCRIPT] session={0} | path={1} | entries={2} | bytes={3}",
                result.SessionId,
                result.OutputPath,
                result.EntryCount,
                result.Bytes);
        });
    }

    [McpServerTool(Name = "list_session_files", Title = "List Session Writable Files", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("List writable files created or modified inside the session storage (CoW upper layer or direct storage).")]
    public Task<CallToolResult> ListSessionFilesAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);

            McpSessionFilesResult result = await _sessions
                .ListSessionFilesAsync(session_id, cancellationToken)
                .ConfigureAwait(false);

            var sb = new StringBuilder();
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "[SESSION_FILES] session={0} | mode={1} | count={2} | total_bytes={3}",
                result.SessionId,
                result.StorageMode.ToString().ToLowerInvariant(),
                result.Files.Count,
                result.TotalBytes);

            if (result.Files.Count == 0)
            {
                sb.AppendLine();
                sb.Append("(none)");
                return sb.ToString();
            }

            foreach (McpSessionFileEntry entry in result.Files)
            {
                sb.AppendLine();
                sb.AppendFormat(CultureInfo.InvariantCulture, "- {0} ({1} bytes)", entry.VirtualPath, entry.Bytes);
            }

            return sb.ToString();
        });
    }

    [McpServerTool(Name = "export_session_file", Title = "Export Session Virtual File", Destructive = false, OpenWorld = false)]
    [Description("Export a single writable file (such as a saved .sav or log file) from session storage to disk.")]
    public Task<CallToolResult> ExportSessionFileAsync(
        [Description("Target session_id returned by load_hep.")]
        string session_id,
        [Description("Relative virtual path inside the session's writable storage (e.g. sav/save01.sav).")]
        string virtual_path,
        [Description("Destination file path on disk.")]
        string output_path,
        CancellationToken cancellationToken = default)
    {
        return McpToolResponses.RunAsync(async () =>
        {
            GameSessionTools.RequireSessionId(session_id);
            RequireNonEmpty(virtual_path, "virtual_path");
            RequireNonEmpty(output_path, "output_path");

            McpExportFileResult result = await _sessions
                .ExportSessionFileAsync(session_id, virtual_path, output_path, cancellationToken)
                .ConfigureAwait(false);

            return string.Format(
                CultureInfo.InvariantCulture,
                "[EXPORT_FILE] session={0} | virtual_path={1} | output_path={2} | bytes={3}",
                result.SessionId,
                result.VirtualPath,
                result.OutputPath,
                result.Bytes);
        });
    }

    private static void RequireNonEmpty(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpSessionException(McpErrorCodes.InvalidArgument, $"Parameter '{paramName}' is required.");
        }
    }

    private static string FormatRestoreOutput(string tag, McpRestoreResult result, string fallbackSource)
    {
        SaveStateMetadata? meta = result.Metadata;
        string source = result.SourceNameOrPath ?? fallbackSource;
        string loc = meta is null ? "@unknown:0" : FormatLocation(meta.FunctionName, meta.LineNumber);
        long day = meta?.DayValue ?? 0;

        string header = string.Format(
            CultureInfo.InvariantCulture,
            "[{0}] session={1} | source={2} | status={3} | loc={4} | day={5}",
            tag,
            result.SessionId,
            source,
            result.Status,
            loc,
            day);

        if (string.IsNullOrWhiteSpace(result.FormattedScreen))
        {
            return header;
        }

        return header + Environment.NewLine + result.FormattedScreen;
    }

    private static string FormatLocation(string? functionName, int lineNumber)
    {
        string fn = string.IsNullOrWhiteSpace(functionName) ? "unknown" : functionName;
        return lineNumber > 0
            ? string.Format(CultureInfo.InvariantCulture, "@{0}:{1}", fn, lineNumber)
            : "@" + fn;
    }
}
