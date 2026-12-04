using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hypera.Runtime;

namespace Hypera.Mcp.Sessions;

/// <summary>
/// Per-session structured JSONL conversation and event recorder capturing the <c>meta</c> header,
/// alternating <c>game</c> and <c>assistant</c> turns, and <c>snapshot</c>/<c>restore</c>/<c>fault</c> events.
/// </summary>
public sealed class McpTranscriptRecorder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _sync = new();
    private readonly List<string> _lines = [];
    private int _nextSeq;

    public int EntryCount
    {
        get
        {
            lock (_sync)
            {
                return _lines.Count;
            }
        }
    }

    public void RecordMeta(
        string sessionId,
        string gamePath,
        string gameTitle,
        McpStorageMode storageMode,
        string? saveDir,
        long? seed,
        int? loadSaveSlot,
        DateTimeOffset timestampUtc)
    {
        Append(new TranscriptRecord
        {
            Type = "meta",
            Role = "meta",
            TimestampUtc = timestampUtc.ToString("O"),
            SessionId = sessionId,
            GamePath = gamePath,
            GameTitle = gameTitle,
            StorageMode = storageMode == McpStorageMode.Direct ? "direct" : "cow",
            SaveDir = saveDir,
            Seed = seed,
            LoadSaveSlot = loadSaveSlot,
        });
    }

    public void RecordGameOutput(
        string formattedContent,
        EngineStepStatus status,
        string? location,
        InputRequestKind? inputKind,
        bool screenRedrawn,
        DateTimeOffset timestampUtc)
    {
        Append(new TranscriptRecord
        {
            Type = "game",
            Role = "game",
            TimestampUtc = timestampUtc.ToString("O"),
            Status = status.ToString(),
            Location = location,
            InputKind = inputKind?.ToString(),
            ScreenRedrawn = screenRedrawn,
            Content = formattedContent,
        });
    }

    public void RecordAssistantInput(
        McpInputOptions input,
        DateTimeOffset timestampUtc)
    {
        string summary = BuildInputSummary(input);
        Append(new TranscriptRecord
        {
            Type = "assistant",
            Role = "assistant",
            TimestampUtc = timestampUtc.ToString("O"),
            Content = summary,
            Value = input.Value,
            Inputs = input.Inputs is { Count: > 0 } ? input.Inputs : null,
            Timeout = input.Timeout ? true : null,
            MouseX = input.MouseX,
            MouseY = input.MouseY,
            MouseButton = input.MouseButton,
        });
    }

    public void RecordSnapshot(
        string name,
        string? summary,
        string? location,
        string? outputPath,
        DateTimeOffset timestampUtc)
    {
        Append(new TranscriptRecord
        {
            Type = "snapshot",
            Role = "event",
            TimestampUtc = timestampUtc.ToString("O"),
            Name = name,
            Summary = summary,
            Location = location,
            Path = outputPath,
        });
    }

    public void RecordRestore(
        string source,
        bool succeeded,
        string? location,
        string? errorMessage,
        DateTimeOffset timestampUtc,
        string? restoredScreen = null)
    {
        Append(new TranscriptRecord
        {
            Type = "restore",
            Role = "event",
            TimestampUtc = timestampUtc.ToString("O"),
            Source = source,
            Succeeded = succeeded,
            Location = location,
            Error = errorMessage,
            Content = restoredScreen,
        });
    }

    public void RecordFault(
        string? location,
        string errorMessage,
        DateTimeOffset timestampUtc)
    {
        Append(new TranscriptRecord
        {
            Type = "fault",
            Role = "event",
            TimestampUtc = timestampUtc.ToString("O"),
            Location = location,
            Error = errorMessage,
        });
    }

    public IReadOnlyList<string> GetLinesSnapshot()
    {
        lock (_sync)
        {
            return [.. _lines];
        }
    }

    public (string FullPath, int EntryCount, long Bytes) ExportJsonl(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        string fullPath = Path.GetFullPath(outputPath.Trim());
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        IReadOnlyList<string> snapshot = GetLinesSnapshot();
        var sb = new StringBuilder(snapshot.Count * 128);
        for (int i = 0; i < snapshot.Count; i++)
        {
            sb.Append(snapshot[i]).Append('\n');
        }

        byte[] bytes = Utf8NoBom.GetBytes(sb.ToString());
        File.WriteAllBytes(fullPath, bytes);
        return (fullPath, snapshot.Count, bytes.LongLength);
    }

    private void Append(TranscriptRecord record)
    {
        lock (_sync)
        {
            record.Seq = _nextSeq++;
            _lines.Add(JsonSerializer.Serialize(record, JsonOptions));
        }
    }

    private static string BuildInputSummary(McpInputOptions input)
    {
        if (input.Inputs is { Count: > 0 })
        {
            return string.Join(" | ", input.Inputs);
        }

        if (input.Timeout)
        {
            return "<timeout>";
        }

        if (input.MouseX.HasValue || input.MouseY.HasValue || input.MouseButton.HasValue)
        {
            return $"<mouse btn={input.MouseButton ?? 1} x={input.MouseX ?? 0} y={input.MouseY ?? 0}>";
        }

        return input.Value ?? string.Empty;
    }

    private sealed class TranscriptRecord
    {
        [JsonPropertyName("seq")]
        public int Seq { get; set; }

        [JsonPropertyName("type")]
        public required string Type { get; init; }

        [JsonPropertyName("role")]
        public required string Role { get; init; }

        [JsonPropertyName("timestamp_utc")]
        public required string TimestampUtc { get; init; }

        [JsonPropertyName("session_id")]
        public string? SessionId { get; init; }

        [JsonPropertyName("game_path")]
        public string? GamePath { get; init; }

        [JsonPropertyName("game_title")]
        public string? GameTitle { get; init; }

        [JsonPropertyName("storage_mode")]
        public string? StorageMode { get; init; }

        [JsonPropertyName("save_dir")]
        public string? SaveDir { get; init; }

        [JsonPropertyName("seed")]
        public long? Seed { get; init; }

        [JsonPropertyName("load_save_slot")]
        public int? LoadSaveSlot { get; init; }

        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("loc")]
        public string? Location { get; init; }

        [JsonPropertyName("input_kind")]
        public string? InputKind { get; init; }

        [JsonPropertyName("screen_redrawn")]
        public bool? ScreenRedrawn { get; init; }

        [JsonPropertyName("content")]
        public string? Content { get; init; }

        [JsonPropertyName("value")]
        public string? Value { get; init; }

        [JsonPropertyName("inputs")]
        public IReadOnlyList<string>? Inputs { get; init; }

        [JsonPropertyName("timeout")]
        public bool? Timeout { get; init; }

        [JsonPropertyName("mouse_x")]
        public int? MouseX { get; init; }

        [JsonPropertyName("mouse_y")]
        public int? MouseY { get; init; }

        [JsonPropertyName("mouse_button")]
        public int? MouseButton { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("summary")]
        public string? Summary { get; init; }

        [JsonPropertyName("source")]
        public string? Source { get; init; }

        [JsonPropertyName("path")]
        public string? Path { get; init; }

        [JsonPropertyName("succeeded")]
        public bool? Succeeded { get; init; }

        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }
}
