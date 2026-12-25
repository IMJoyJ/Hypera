using System.Diagnostics;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Database.Sqlite;
using Hypera.Input.Models;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using SkiaSharp;

namespace Hypera.Cli;

/// <summary>
/// Interactive ANSI 24-bit TrueColor terminal host and headless Skia PNG frame dumper.
/// Supports colors, alignments, [Button] highlights, line/key/timed prompts, optional
/// <see cref="KeyboardInputMode.Modern"/> keyboard navigation, and <c>--headless-frames</c>.
/// </summary>
public sealed class AnsiConsoleHost : IDisposable
{
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly SkiaFrameCompositor _compositor = new();
    private readonly string? _headlessFramesDir;
    private readonly Queue<string> _scriptedInputs;
    private readonly bool _enableAnsi;
    private readonly InputPreferences _inputPreferences;
    private readonly CliModernInputSession? _modernSession;
    private long _lastRenderedFrameSeq = -1;
    private int _renderedOperationCount;
    private int _dumpedFrameCount;
    private bool _atLineStart = true;
    private long _lastSubmittedGenerationId = -1;
    private int _lastPlainPromptColumns;
    private bool _disposed;

    public AnsiConsoleHost(
        TextReader? input = null,
        TextWriter? output = null,
        string? headlessFramesDir = null,
        IEnumerable<string>? scriptedInputs = null,
        bool enableAnsi = true,
        InputPreferences? inputPreferences = null)
    {
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
        _headlessFramesDir = headlessFramesDir;
        _scriptedInputs = scriptedInputs is not null ? new Queue<string>(scriptedInputs) : new Queue<string>();
        _enableAnsi = enableAnsi;
        _inputPreferences = (inputPreferences?.Clone() ?? new InputPreferences()).Normalize();
        _modernSession = _inputPreferences.KeyboardMode == KeyboardInputMode.Modern
            ? new CliModernInputSession(_inputPreferences)
            : null;

        if (!string.IsNullOrWhiteSpace(_headlessFramesDir))
        {
            Directory.CreateDirectory(_headlessFramesDir);
        }
    }

    public int DumpedFrameCount => _dumpedFrameCount;

    public KeyboardInputMode KeyboardMode => _inputPreferences.KeyboardMode;

    private bool IsModernInteractiveActive =>
        _modernSession is not null &&
        ReferenceEquals(_input, Console.In) &&
        !Console.IsInputRedirected;

    public int RunHost(HyperaGameHost gameHost)
    {
        ArgumentNullException.ThrowIfNull(gameHost);
        return RunEngine(gameHost.Engine);
    }

    public int RunModule(BytecodeModule module, IVirtualFileSystem vfs, RuntimeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(vfs);

        using HyperaGameHost gameHost = HyperaGameHost.LoadFromVfs(
            vfs,
            ownsVfs: false,
            new HyperaGameLoadOptions
            {
                RuntimeOptionsOverride = options,
                DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                HostEnvironment = new HyperaEnvironment("cli"),
            },
            preloadedModule: module);
        return RunEngine(gameHost.Engine);
    }

    public int RunEngine(EmueraEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);

        _renderedOperationCount = 0;
        _lastRenderedFrameSeq = -1;
        _atLineStart = true;
        _lastSubmittedGenerationId = -1;
        _lastPlainPromptColumns = 0;

        if (!engine.SystemFlow.IsActive && engine.CallStack.Count == 0)
        {
            FunctionDescriptor? entry =
                engine.Module.Functions.FirstOrDefault(f => f.Name.Equals("SYSTEM_TITLE", StringComparison.OrdinalIgnoreCase)) ??
                engine.Module.Functions.FirstOrDefault(f => f.Name.Equals("EVENTFIRST", StringComparison.OrdinalIgnoreCase)) ??
                engine.Module.Functions.FirstOrDefault();

            if (entry is not null)
            {
                engine.PushEntryFrame(entry);
            }
        }

        while (true)
        {
            EngineStepStatus status = engine.Step();
            DisplaySnapshot snapshot = engine.CaptureSnapshot();
            bool deferTrailingNewLine = status == EngineStepStatus.WaitingAsync;

            if (snapshot.FrameSequence != _lastRenderedFrameSeq
                || (!deferTrailingNewLine && _renderedOperationCount < snapshot.Operations.Count))
            {
                _lastRenderedFrameSeq = snapshot.FrameSequence;
                RenderSnapshotIncrementalToAnsi(snapshot, deferTrailingNewLine);
                DumpHeadlessFrameIfConfigured(engine, snapshot);
            }

            if (status == EngineStepStatus.WaitingAsync)
            {
                engine.WhenAsyncReady().GetAwaiter().GetResult();
                continue;
            }

            if (status == EngineStepStatus.WaitingInput && engine.PendingInputRequest is { } req)
            {
                if (_scriptedInputs.Count == 0 && IsModernInteractiveActive)
                {
                    if (TryReadModernInputResponse(engine, req, out InputResponse? modernResponse) &&
                        modernResponse is not null)
                    {
                        engine.SubmitInput(modernResponse);
                    }

                    continue;
                }

                InputResponse response = ReadInputResponse(req);
                engine.SubmitInput(response);
                continue;
            }

            if (status == EngineStepStatus.Faulted)
            {
                _output.WriteLine($"[hypera] Engine faulted: {engine.FaultException?.Message}");
                return 1;
            }

            if (status == EngineStepStatus.Completed || (!engine.SystemFlow.IsActive && engine.CallStack.Count == 0))
            {
                break;
            }
        }

        return 0;
    }

    public void RenderSnapshotToAnsi(DisplaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        RenderOperationsToAnsi(snapshot, startIndex: 0);
    }

    private void RenderSnapshotIncrementalToAnsi(DisplaySnapshot snapshot, bool deferTrailingNewLine)
    {
        if (snapshot.Operations.Count < _renderedOperationCount)
        {
            _renderedOperationCount = 0;
        }

        int endExclusive = snapshot.Operations.Count;
        if (deferTrailingNewLine
            && endExclusive > _renderedOperationCount
            && snapshot.Operations[endExclusive - 1].Kind == DisplayOperationKind.NewLine)
        {
            // HPR_PRINT_STREAM appends [PrintTextSpan, NewLine] and removes that trailing NewLine
            // when the next streamed chunk arrives. Deferring it while WaitingAsync keeps streamed
            // chunks on one terminal line without spurious line breaks.
            endExclusive--;
        }

        if (endExclusive > _renderedOperationCount)
        {
            RenderOperationsToAnsi(snapshot, _renderedOperationCount, endExclusive);
            _renderedOperationCount = endExclusive;
        }
    }

    private void RenderOperationsToAnsi(DisplaySnapshot snapshot, int startIndex, int? endExclusive = null)
    {
        var sb = new StringBuilder();
        int limit = Math.Min(endExclusive ?? snapshot.Operations.Count, snapshot.Operations.Count);

        for (int i = startIndex; i < limit; i++)
        {
            DisplayOperation op = snapshot.Operations[i];
            switch (op.Kind)
            {
                case DisplayOperationKind.ClearAll:
                    if (_enableAnsi)
                    {
                        sb.Append("\x1b[2J\x1b[H");
                    }

                    _atLineStart = true;
                    break;

                case DisplayOperationKind.NewLine:
                    sb.AppendLine();
                    _atLineStart = true;
                    break;

                case DisplayOperationKind.DrawLineRule:
                    string rule = string.IsNullOrEmpty(op.Text) ? new string('-', 60) : op.Text;
                    AppendColored(sb, rule, op.ColorRgba, snapshot.BackgroundColorRgba, bold: false);
                    sb.AppendLine();
                    _atLineStart = true;
                    break;

                case DisplayOperationKind.PrintTextSpan:
                    if (!string.IsNullOrEmpty(op.Text))
                    {
                        string aligned = FormatAlignedText(op.Text, op.Bounds, snapshot.Viewport.LogicalWidth);
                        AppendColored(sb, aligned, op.ColorRgba, snapshot.BackgroundColorRgba, bold: false);
                        _atLineStart = op.Text.EndsWith('\n');
                    }

                    break;

                case DisplayOperationKind.PrintButtonSpan:
                    string label = string.IsNullOrEmpty(op.Text)
                        ? $"[{op.ButtonIntValue}]"
                        : (op.Text.StartsWith('[') && op.Text.EndsWith(']') ? op.Text : $"[{op.Text}]");
                    uint btnColor = op.ColorRgba == 0 ? 0xFFFF00FFu : op.ColorRgba;
                    AppendColored(sb, label, btnColor, snapshot.BackgroundColorRgba, bold: true);
                    _atLineStart = label.EndsWith('\n');
                    break;
            }
        }

        if (sb.Length > 0)
        {
            _output.Write(sb.ToString());
            _output.Flush();
        }
    }

    public string? DumpHeadlessFrameIfConfigured(DisplaySnapshot snapshot) =>
        DumpHeadlessFrameIfConfigured(engine: null, snapshot);

    public string? DumpHeadlessFrameIfConfigured(EmueraEngine? engine, DisplaySnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(_headlessFramesDir))
        {
            return null;
        }

        int width = Math.Max(1, snapshot.Viewport.LogicalWidth);
        int height = Math.Max(1, snapshot.Viewport.LogicalHeight);
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));

        if (engine is not null)
        {
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
            if (scene.VisibleLines.Count > 0 ||
                scene.CbgLayers.Count > 0 ||
                scene.IslandLayers.Count > 0 ||
                scene.BackgroundImages.Count > 0)
            {
                using var engineCompositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
                engineCompositor.RenderScene(surface.Canvas, width, height, scene, engine.Graphics, engine.Sprites);
            }
            else
            {
                _compositor.RenderSnapshot(surface.Canvas, width, height, snapshot);
            }
        }
        else
        {
            _compositor.RenderSnapshot(surface.Canvas, width, height, snapshot);
        }

        using SKImage image = surface.Snapshot();
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
        _dumpedFrameCount++;
        string filePath = Path.Combine(_headlessFramesDir, $"frame_{_dumpedFrameCount:D6}.png");
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        png.SaveTo(fs);
        return filePath;
    }

    private bool TryReadModernInputResponse(
        EmueraEngine engine,
        InputRequest req,
        out InputResponse? response)
    {
        CliModernInputSession session = _modernSession!;
        if (req.TimeoutMilliseconds.HasValue &&
            req.TimeoutMilliseconds.Value <= 1L &&
            !req.DisplayTime &&
            req.Kind is InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString)
        {
            _lastSubmittedGenerationId = -1;
            response = new InputResponse(req.GenerationId, IsTimeout: true);
            return true;
        }

        bool isRejectedRetry = _lastSubmittedGenerationId == req.GenerationId;
        IReadOnlyList<ButtonDescriptor>? enrichedButtons = TryEnrichActiveButtons(engine, req);
        session.BeginPrompt(
            req,
            isButtonOnly: req.IsButtonOnly,
            enrichedButtons: enrichedButtons,
            isRejectedRetry: isRejectedRetry);

        bool canDrawInteractivePrompt = ReferenceEquals(_output, Console.Out) && !Console.IsOutputRedirected;
        bool useAnsiPrompt = _enableAnsi && canDrawInteractivePrompt;
        bool hasPromptLine = canDrawInteractivePrompt &&
                             !(req.Kind == InputRequestKind.TimedWait && !req.CanSkipWithMessageSkip);

        if (hasPromptLine)
        {
            if (!_atLineStart)
            {
                _output.WriteLine();
                _atLineStart = true;
            }

            WriteModernPromptLine(session, useAnsiPrompt);
        }

        bool hasTimeout = req.TimeoutMilliseconds.HasValue || req.Kind == InputRequestKind.TimedWait;
        double timeoutMs = hasTimeout
            ? Math.Clamp(req.TimeoutMilliseconds ?? 1000L, 1L, int.MaxValue)
            : 0d;
        long startTimestamp = hasTimeout ? Stopwatch.GetTimestamp() : 0L;

        while (true)
        {
            if (hasTimeout)
            {
                while (!Console.KeyAvailable)
                {
                    double elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                    double remainingMs = timeoutMs - elapsedMs;
                    if (remainingMs <= 0d)
                    {
                        if (hasPromptLine)
                        {
                            ClearModernPromptLine(useAnsiPrompt);
                        }

                        session.NotifyTimeout();
                        _lastSubmittedGenerationId = -1;
                        response = new InputResponse(req.GenerationId, IsTimeout: true);
                        return true;
                    }

                    Thread.Sleep((int)Math.Min(15, Math.Max(1, Math.Ceiling(remainingMs))));
                }
            }

            ConsoleKeyInfo keyInfo = Console.ReadKey(intercept: true);
            CliInputStepResult step = session.HandleKey(keyInfo, engine.CanUndo);

            switch (step.Kind)
            {
                case CliInputStepKind.Continue:
                case CliInputStepKind.ValidationError:
                    if (hasPromptLine)
                    {
                        WriteModernPromptLine(session, useAnsiPrompt);
                    }

                    break;

                case CliInputStepKind.Undo:
                    if (hasPromptLine)
                    {
                        ClearModernPromptLine(useAnsiPrompt);
                    }

                    if (engine.TryUndo())
                    {
                        // TryUndo restores ConsoleBuffer and PendingInputRequest without rewinding _displayOperations,
                        // so advance _renderedOperationCount past existing entries instead of replaying stale lines.
                        DisplaySnapshot restored = engine.CaptureSnapshot();
                        _renderedOperationCount = restored.Operations.Count;
                        _lastRenderedFrameSeq = restored.FrameSequence;

                        if (canDrawInteractivePrompt)
                        {
                            if (useAnsiPrompt)
                            {
                                _output.WriteLine("\x1b[2;38;2;20;184;166m[hypera] Undid last input.\x1b[0m");
                            }
                            else
                            {
                                _output.WriteLine("[hypera] Undid last input.");
                            }

                            _output.Flush();
                            _atLineStart = true;
                        }

                        _lastSubmittedGenerationId = -1;
                        session.NotifyUndoSucceeded();
                        response = null;
                        return false;
                    }

                    if (hasPromptLine)
                    {
                        WriteModernPromptLine(session, useAnsiPrompt);
                    }

                    break;

                case CliInputStepKind.Submit:
                    if (hasPromptLine)
                    {
                        ClearModernPromptLine(useAnsiPrompt);
                    }

                    if (!session.IsWaitPrompt && canDrawInteractivePrompt)
                    {
                        string echo = CliModernInputSession.SanitizeSingleLine(step.EchoLabel);
                        if (useAnsiPrompt)
                        {
                            _output.WriteLine($"\x1b[2m> {echo}\x1b[0m");
                        }
                        else
                        {
                            _output.WriteLine($"> {echo}");
                        }

                        _output.Flush();
                        _atLineStart = true;
                    }

                    _lastSubmittedGenerationId = req.GenerationId;
                    response = step.Response!;
                    return true;
            }
        }
    }

    private static IReadOnlyList<ButtonDescriptor>? TryEnrichActiveButtons(EmueraEngine engine, InputRequest req)
    {
        if (req.Kind is InputRequestKind.AnyKey or InputRequestKind.TimedWait or InputRequestKind.MouseClick)
        {
            return null;
        }

        if (req.ActiveButtons is not { Count: >= 2 } activeButtons)
        {
            return req.ActiveButtons;
        }

        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        return CliModernInputSession.EnrichButtonBounds(activeButtons, scene);
    }

    private void WriteModernPromptLine(CliModernInputSession session, bool useAnsiPrompt)
    {
        int width = GetSafeTerminalWidth();
        string rendered = session.RenderPrompt(useAnsiPrompt, width);
        if (useAnsiPrompt)
        {
            _output.Write(rendered);
            _output.Flush();
            return;
        }

        int currentCols = CliModernInputSession.GetDisplayColumns(rendered);
        int pad = Math.Max(0, _lastPlainPromptColumns - currentCols);
        _output.Write('\r');
        _output.Write(rendered);
        if (pad > 0)
        {
            _output.Write(new string(' ', pad));
            _output.Write('\r');
            _output.Write(rendered);
        }

        _lastPlainPromptColumns = currentCols;
        _output.Flush();
    }

    private void ClearModernPromptLine(bool useAnsiPrompt)
    {
        if (useAnsiPrompt)
        {
            _output.Write("\r\x1b[2K");
            _output.Flush();
            return;
        }

        if (_lastPlainPromptColumns > 0)
        {
            _output.Write('\r');
            _output.Write(new string(' ', _lastPlainPromptColumns));
            _output.Write('\r');
            _lastPlainPromptColumns = 0;
            _output.Flush();
        }
    }

    private static int GetSafeTerminalWidth()
    {
        try
        {
            int width = Console.WindowWidth;
            return width >= 20 ? width : 80;
        }
        catch (IOException)
        {
            return 80;
        }
        catch (PlatformNotSupportedException)
        {
            return 80;
        }
    }

    private InputResponse ReadInputResponse(InputRequest req)
    {
        if (_scriptedInputs.Count > 0)
        {
            string scripted = _scriptedInputs.Dequeue();
            return BuildResponseFromLine(req, scripted);
        }

        if (req.TimeoutMilliseconds.HasValue)
        {
            if (req.TimeoutMilliseconds.Value <= 1L &&
                !req.DisplayTime &&
                req.Kind is InputRequestKind.IntValue or InputRequestKind.StringValue or InputRequestKind.OneInt or InputRequestKind.OneString)
            {
                return new InputResponse(req.GenerationId, IsTimeout: true);
            }

            return ReadTimedInput(req);
        }

        switch (req.Kind)
        {
            case InputRequestKind.TimedWait:
                return ReadTimedInput(req);

            case InputRequestKind.AnyKey:
            case InputRequestKind.OneInt:
            case InputRequestKind.OneString:
                if (ReferenceEquals(_input, Console.In) && !Console.IsInputRedirected)
                {
                    ConsoleKeyInfo keyInfo = Console.ReadKey(intercept: true);
                    string s = keyInfo.KeyChar == '\0' ? string.Empty : keyInfo.KeyChar.ToString();
                    return BuildResponseFromLine(req, s);
                }

                string? line = _input.ReadLine();
                return line is null
                    ? new InputResponse(req.GenerationId, IsTimeout: true)
                    : BuildResponseFromLine(req, line);

            default:
                while (true)
                {
                    string? raw = _input.ReadLine();
                    if (raw is null)
                    {
                        return new InputResponse(req.GenerationId, IsTimeout: true);
                    }

                    if (req.Kind == InputRequestKind.IntValue)
                    {
                        if (long.TryParse(raw.Trim(), out long val))
                        {
                            return new InputResponse(req.GenerationId, IntValue: val);
                        }

                        _output.WriteLine("[hypera] Please enter a valid integer.");
                        continue;
                    }

                    return new InputResponse(req.GenerationId, StringValue: raw);
                }
        }
    }

    private InputResponse ReadTimedInput(InputRequest req)
    {
        int timeoutMs = (int)Math.Clamp(req.TimeoutMilliseconds ?? 1000, 1, int.MaxValue);
        if (ReferenceEquals(_input, Console.In) && Console.IsInputRedirected)
        {
            string? redirected = _input.ReadLine();
            return redirected is null
                ? new InputResponse(req.GenerationId, IsTimeout: true)
                : BuildResponseFromLine(req, redirected);
        }

        Task<string?> readTask = Task.Run(() => _input.ReadLine());
        if (readTask.Wait(timeoutMs))
        {
            string? val = readTask.Result;
            return val is null
                ? new InputResponse(req.GenerationId, IsTimeout: true)
                : BuildResponseFromLine(req, val);
        }

        return new InputResponse(req.GenerationId, IsTimeout: true);
    }

    private static InputResponse BuildResponseFromLine(InputRequest req, string text)
    {
        if (req.Kind is InputRequestKind.OneInt or InputRequestKind.IntValue)
        {
            if (req.Kind == InputRequestKind.OneInt && text.Length > 1)
            {
                text = text[..1];
            }

            long.TryParse(text.Trim(), out long parsed);
            return new InputResponse(req.GenerationId, IntValue: parsed);
        }

        if (req.Kind == InputRequestKind.OneString && text.Length > 1)
        {
            text = text[..1];
        }

        return new InputResponse(req.GenerationId, StringValue: text);
    }

    private void AppendColored(StringBuilder sb, string text, uint fgRgba, uint bgRgba, bool bold)
    {
        if (!_enableAnsi)
        {
            sb.Append(text);
            return;
        }

        byte fr = (byte)((fgRgba >> 24) & 0xFF);
        byte fg = (byte)((fgRgba >> 16) & 0xFF);
        byte fb = (byte)((fgRgba >> 8) & 0xFF);
        byte br = (byte)((bgRgba >> 24) & 0xFF);
        byte bg = (byte)((bgRgba >> 16) & 0xFF);
        byte bb = (byte)((bgRgba >> 8) & 0xFF);

        sb.Append("\x1b[");
        if (bold)
        {
            sb.Append("1;4;");
        }

        sb.Append($"38;2;{fr};{fg};{fb};48;2;{br};{bg};{bb}m");
        sb.Append(text);
        sb.Append("\x1b[0m");
    }

    private static string FormatAlignedText(string text, LogicalRect bounds, int logicalWidth)
    {
        if (bounds.Width <= 0 || bounds.X <= 0)
        {
            return text;
        }

        int approxCols = Math.Max(1, logicalWidth / 10);
        int targetCol = (int)Math.Round((bounds.X / Math.Max(1, logicalWidth)) * approxCols);
        return targetCol > 0 ? new string(' ', Math.Min(targetCol, 80)) + text : text;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _compositor.Dispose();
    }
}
