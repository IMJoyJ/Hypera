using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Mcp.Sessions;

/// <summary>
/// Tracks per-session <see cref="ConsoleScene"/> logical line anchors and renders incremental output,
/// full-screen redraws (<c>[screen_redrawn]</c>), inline <c>&lt;img&gt;</c> placeholders, CBG/background
/// layer deltas, and concise LLM-friendly <c>[INPUT]</c>/<c>[META]</c> footers.
/// </summary>
public sealed class McpDisplayFormatter
{
    private const int MaxIncrementalLinesPerTurn = 400;

    private bool _hasAnchor;
    private long _anchorLogicalLineId;
    private string _anchorRawHtml = string.Empty;
    private int _anchorPhysicalLineCount;
    private int _anchorLogicalLineCount;
    private string _lastBgSignature = string.Empty;
    private string _lastCbgSignature = string.Empty;
    private string _lastIslandSignature = string.Empty;

    public void ResetAnchor()
    {
        _hasAnchor = false;
        _anchorLogicalLineId = 0;
        _anchorRawHtml = string.Empty;
        _anchorPhysicalLineCount = 0;
        _anchorLogicalLineCount = 0;
        _lastBgSignature = string.Empty;
        _lastCbgSignature = string.Empty;
        _lastIslandSignature = string.Empty;
    }

    public (string FormattedText, bool ScreenRedrawn, McpPendingInputInfo? PendingInput) FormatTurnOutput(
        string sessionId,
        EmueraEngine engine,
        McpStepCounters counters,
        bool includeLoc,
        string? location,
        bool stepGuardTriggered = false)
    {
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        IReadOnlyList<ConsoleLine> allPhysical = engine.ConsoleBuffer.PhysicalLines;
        IReadOnlyList<ConsoleLine> outputLines;
        bool screenRedrawn = false;
        int omittedCount = 0;

        if (!_hasAnchor)
        {
            var initial = new List<ConsoleLine>(allPhysical.Count + 1);
            initial.AddRange(allPhysical);
            AppendPendingVisibleLineIfNotCommitted(initial, allPhysical, scene.VisibleLines);
            if (initial.Count > MaxIncrementalLinesPerTurn)
            {
                omittedCount = initial.Count - MaxIncrementalLinesPerTurn;
                outputLines = initial.GetRange(omittedCount, MaxIncrementalLinesPerTurn);
            }
            else
            {
                outputLines = initial;
            }
        }
        else if (TryCollectIncrementalLines(allPhysical, scene.VisibleLines, out List<ConsoleLine> delta))
        {
            if (delta.Count > MaxIncrementalLinesPerTurn)
            {
                omittedCount = delta.Count - MaxIncrementalLinesPerTurn;
                outputLines = delta.GetRange(omittedCount, MaxIncrementalLinesPerTurn);
            }
            else
            {
                outputLines = delta;
            }
        }
        else if (WasScrolledPastHistory(allPhysical, engine.ConsoleBuffer.LineCount))
        {
            outputLines = scene.VisibleLines;
        }
        else
        {
            screenRedrawn = true;
            outputLines = scene.VisibleLines;
        }

        UpdateAnchor(allPhysical, engine.ConsoleBuffer.LineCount);

        var sb = new StringBuilder(512);
        if (screenRedrawn)
        {
            sb.AppendLine("[screen_redrawn]");
        }

        if (omittedCount > 0)
        {
            sb.AppendLine($"... (+{omittedCount} earlier lines omitted)");
        }

        AppendRenderedLines(sb, outputLines, engine.Sprites);
        AppendLayerDeltas(sb, scene, forceAll: screenRedrawn);

        McpPendingInputInfo? pendingInfo = BuildPendingInputInfo(engine, scene);
        AppendFooter(
            sb,
            sessionId,
            engine,
            pendingInfo,
            counters,
            includeLoc,
            location,
            buttonCap: McpSessionDefaults.DefaultFooterButtonCap,
            stepGuardTriggered: stepGuardTriggered);

        return (sb.ToString().TrimEnd('\r', '\n'), screenRedrawn, pendingInfo);
    }

    public McpScreenResult FormatFullScreen(
        string sessionId,
        EmueraEngine engine,
        int? maxLines,
        bool includeAllButtons,
        bool includeLoc,
        string? location)
    {
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        IReadOnlyList<ConsoleLine> lines = scene.VisibleLines;
        int omitted = 0;
        if (maxLines is int limit && limit > 0 && lines.Count > limit)
        {
            omitted = lines.Count - limit;
            lines = lines.Skip(omitted).ToList();
        }

        var sb = new StringBuilder(1024);
        if (omitted > 0)
        {
            sb.AppendLine($"... (+{omitted} earlier visible lines omitted)");
        }

        AppendRenderedLines(sb, lines, engine.Sprites);
        AppendLayersSection(sb, scene);

        McpPendingInputInfo? pendingInfo = BuildPendingInputInfo(engine, scene);
        int cap = includeAllButtons ? int.MaxValue : McpSessionDefaults.DefaultFooterButtonCap;
        var zeroCounters = new McpStepCounters(0, 0, 0, false, 0, 0, false, null, 0);
        AppendFooter(
            sb,
            sessionId,
            engine,
            pendingInfo,
            zeroCounters,
            includeLoc,
            location,
            buttonCap: cap,
            stepGuardTriggered: false);

        var cbgInfos = BuildCbgLayerInfos(scene);
        var bgInfos = scene.BackgroundImages
            .Select(static b => string.Create(CultureInfo.InvariantCulture, $"{b.SpriteName}(depth={b.Depth},opacity={b.Opacity:0.##})"))
            .ToList();

        return new McpScreenResult
        {
            SessionId = sessionId,
            Status = engine.Status,
            FormattedScreen = sb.ToString().TrimEnd('\r', '\n'),
            TotalVisibleLines = scene.VisibleLines.Count,
            PendingInput = pendingInfo,
            CbgLayers = cbgInfos,
            BackgroundImages = bgInfos,
            Location = location,
        };
    }

    public static string? ResolveCurrentLocation(EmueraEngine engine)
    {
        if (engine.CallStack.Count == 0)
        {
            return null;
        }

        CallFrame top = engine.CallStack[^1];
        int pc = Math.Max(0, top.ProgramCounter - 1);
        if (engine.Module.SourceMap.TryLookup(pc, out SourceLocation loc) && loc.LineNo > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"@{top.FunctionName}:{loc.LineNo}");
        }

        return string.IsNullOrEmpty(top.FunctionName) ? null : $"@{top.FunctionName}";
    }

    public static bool IsPendingInputButtonOnly(EmueraEngine engine)
    {
        if (engine.Status != EngineStepStatus.WaitingInput ||
            engine.PendingInputRequest is null ||
            engine.SystemFlow.IsAwaitingSystemInput ||
            engine.CallStack.Count == 0)
        {
            return false;
        }

        CallFrame top = engine.CallStack[^1];
        int pc = top.ProgramCounter - 1;
        if ((uint)pc >= (uint)engine.Module.Instructions.Length)
        {
            return false;
        }

        Instruction insn = engine.Module.Instructions[pc];
        if (insn.Op == OpCode.WaitInput)
        {
            return ((WaitInputFlags)(insn.Aux & 0xFF00)).HasFlag(WaitInputFlags.ButtonInventoryOnly);
        }

        if (insn.Op == OpCode.BuiltinInstruction)
        {
            return (BuiltinInstructionKind)insn.Immediate is
                BuiltinInstructionKind.BINPUT or
                BuiltinInstructionKind.BINPUTS or
                BuiltinInstructionKind.ONEBINPUT or
                BuiltinInstructionKind.ONEBINPUTS;
        }

        return false;
    }

    private bool TryCollectIncrementalLines(
        IReadOnlyList<ConsoleLine> allPhysical,
        IReadOnlyList<ConsoleLine> visibleLines,
        out List<ConsoleLine> incremental)
    {
        incremental = [];

        if (_anchorLogicalLineId <= 0)
        {
            if (allPhysical.Count == 0 && visibleLines.Count == 0)
            {
                return true;
            }

            // Previous screen had no committed lines yet; any newly printed lines are incremental.
            if (_anchorPhysicalLineCount == 0)
            {
                incremental.AddRange(allPhysical);
                AppendPendingVisibleLineIfNotCommitted(incremental, allPhysical, visibleLines);
                return true;
            }

            return false;
        }

        // Locate the last physical segment belonging to the previously anchored logical line.
        int anchorLastIdx = -1;
        for (int i = allPhysical.Count - 1; i >= 0; i--)
        {
            if (allPhysical[i].LogicalLineId == _anchorLogicalLineId)
            {
                anchorLastIdx = i;
                break;
            }
        }

        if (anchorLastIdx < 0)
        {
            return false;
        }

        if (!string.Equals(allPhysical[anchorLastIdx].RawHtml, _anchorRawHtml, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = anchorLastIdx + 1; i < allPhysical.Count; i++)
        {
            incremental.Add(allPhysical[i]);
        }

        AppendPendingVisibleLineIfNotCommitted(incremental, allPhysical, visibleLines);
        return true;
    }

    private static void AppendPendingVisibleLineIfNotCommitted(
        List<ConsoleLine> target,
        IReadOnlyList<ConsoleLine> allPhysical,
        IReadOnlyList<ConsoleLine> visibleLines)
    {
        if (visibleLines.Count == 0)
        {
            return;
        }

        ConsoleLine lastVisible = visibleLines[^1];
        if (allPhysical.Count == 0 || !ReferenceEquals(lastVisible, allPhysical[^1]))
        {
            if (allPhysical.Count == 0 || lastVisible.LogicalLineId != allPhysical[^1].LogicalLineId)
            {
                target.Add(lastVisible);
            }
        }
    }

    private bool WasScrolledPastHistory(IReadOnlyList<ConsoleLine> allPhysical, int currentLogicalLineCount)
    {
        if (allPhysical.Count == 0 || _anchorLogicalLineId <= 0)
        {
            return false;
        }

        // If every line currently in history has a strictly newer ID AND logical line count grew
        // by at least the full buffer capacity, the old anchor simply aged out of MaxLog.
        return allPhysical[0].LogicalLineId > _anchorLogicalLineId &&
               currentLogicalLineCount >= _anchorLogicalLineCount + allPhysical.Count;
    }

    private void UpdateAnchor(IReadOnlyList<ConsoleLine> allPhysical, int logicalLineCount)
    {
        _hasAnchor = true;
        _anchorPhysicalLineCount = allPhysical.Count;
        _anchorLogicalLineCount = logicalLineCount;

        if (allPhysical.Count > 0)
        {
            ConsoleLine last = allPhysical[^1];
            _anchorLogicalLineId = last.LogicalLineId;
            _anchorRawHtml = last.RawHtml;
        }
        else
        {
            _anchorLogicalLineId = 0;
            _anchorRawHtml = string.Empty;
        }
    }

    private static void AppendRenderedLines(StringBuilder sb, IReadOnlyList<ConsoleLine> lines, SpriteRegistry sprites)
    {
        long currentLogicalId = -1;
        bool currentLogicalHasExplicitBr = false;
        bool prevHadDiv = false;

        for (int i = 0; i < lines.Count; i++)
        {
            ConsoleLine line = lines[i];
            string rendered = RenderConsoleLine(line, sprites);
            bool currHasDiv = ContainsDivPart(line);

            // Rejoin viewport soft-wrapped physical continuation lines belonging to the same logical line
            // so host OS fallback font widths never split words/tokens/SAVEINFO mid-string for MCP clients.
            // Explicit HTML <br> tags and <div> blocks preserve physical line breaks.
            bool isSoftWrapContinuation =
                i > 0 &&
                !line.IsLogicalLine &&
                line.LogicalLineId > 0 &&
                line.LogicalLineId == currentLogicalId &&
                !currentLogicalHasExplicitBr &&
                !prevHadDiv &&
                !currHasDiv;

            if (isSoftWrapContinuation)
            {
                sb.Append(rendered);
            }
            else
            {
                if (i > 0)
                {
                    sb.AppendLine();
                }

                sb.Append(rendered);
            }

            if (line.IsLogicalLine)
            {
                currentLogicalId = line.LogicalLineId;
                currentLogicalHasExplicitBr = ContainsExplicitBrTag(line.RawHtml);
            }
            else if (line.LogicalLineId != currentLogicalId)
            {
                // Window started mid-logical-line (e.g., truncated by maxLines); conservatively preserve breaks.
                currentLogicalId = line.LogicalLineId;
                currentLogicalHasExplicitBr = true;
            }

            prevHadDiv = currHasDiv;
        }

        if (lines.Count > 0)
        {
            sb.AppendLine();
        }
    }

    private static bool ContainsExplicitBrTag(string? rawHtml)
    {
        if (string.IsNullOrEmpty(rawHtml))
        {
            return false;
        }

        ReadOnlySpan<char> span = rawHtml.AsSpan();
        int idx = 0;
        while (idx < span.Length)
        {
            int rel = span[idx..].IndexOf("<br", StringComparison.OrdinalIgnoreCase);
            if (rel < 0)
            {
                return false;
            }

            int after = idx + rel + 3;
            if (after < span.Length && (span[after] == '>' || span[after] == '/' || char.IsWhiteSpace(span[after])))
            {
                return true;
            }

            idx = after;
        }

        return false;
    }

    private static bool ContainsDivPart(ConsoleLine line)
    {
        for (int i = 0; i < line.Parts.Count; i++)
        {
            if (line.Parts[i].Kind == ConsolePartKind.Div)
            {
                return true;
            }
        }

        return false;
    }

    internal static string RenderConsoleLine(ConsoleLine line, SpriteRegistry? sprites)
    {
        if (line.Parts.Count == 0)
        {
            return line.PlainText;
        }

        bool hasSpecialPart = false;
        for (int i = 0; i < line.Parts.Count; i++)
        {
            if (line.Parts[i].Kind is ConsolePartKind.Image or ConsolePartKind.Div)
            {
                hasSpecialPart = true;
                break;
            }
        }

        if (!hasSpecialPart)
        {
            return line.PlainText;
        }

        var sb = new StringBuilder(line.PlainText.Length + 64);
        AppendParts(sb, line.Parts, sprites);
        return sb.ToString();
    }

    private static void AppendParts(StringBuilder sb, IReadOnlyList<ConsoleRenderPart> parts, SpriteRegistry? sprites)
    {
        for (int i = 0; i < parts.Count; i++)
        {
            ConsoleRenderPart part = parts[i];
            switch (part.Kind)
            {
                case ConsolePartKind.Text:
                    if (!string.IsNullOrEmpty(part.Text))
                    {
                        sb.Append(part.Text);
                    }

                    break;

                case ConsolePartKind.SpaceShape:
                    if (part.Width > 0f)
                    {
                        sb.Append(' ');
                    }

                    break;

                case ConsolePartKind.Image:
                    AppendImagePlaceholder(sb, part, sprites);
                    break;

                case ConsolePartKind.Div when part.Div is not null:
                    for (int c = 0; c < part.Div.Children.Count; c++)
                    {
                        if (c > 0)
                        {
                            sb.Append('\n');
                        }

                        sb.Append(RenderConsoleLine(part.Div.Children[c], sprites));
                    }

                    break;
            }
        }
    }

    private static void AppendImagePlaceholder(StringBuilder sb, ConsoleRenderPart part, SpriteRegistry? sprites)
    {
        string src = part.ImageSrc ?? string.Empty;
        int width = (int)MathF.Round(part.Width);
        int height = (int)MathF.Round(part.Height);
        string? hint = ResolveSpriteHint(src, sprites, ref width, ref height);

        if (part.Button is { IsButton: true } btn)
        {
            string val = btn.IsInteger
                ? btn.IntValue.ToString(CultureInfo.InvariantCulture)
                : btn.StringValue;
            sb.Append("[IMG_BTN value=").Append(val)
              .Append(" src=\"").Append(src).Append("\" ")
              .Append(width).Append('x').Append(height);
        }
        else
        {
            sb.Append("[IMG src=\"").Append(src).Append("\" ")
              .Append(width).Append('x').Append(height);
        }

        if (!string.IsNullOrEmpty(hint))
        {
            sb.Append(" -> ").Append(hint);
        }

        sb.Append(']');
    }

    private static string? ResolveSpriteHint(
        string src,
        SpriteRegistry? sprites,
        ref int width,
        ref int height)
    {
        if (sprites is null || string.IsNullOrWhiteSpace(src))
        {
            return null;
        }

        if (!sprites.TryGetDefinition(src, out SpriteDefinition def))
        {
            return null;
        }

        if (width <= 0) width = def.Width;
        if (height <= 0) height = def.Height;

        if (def.Frames.Count > 0)
        {
            SpriteFrameSpec frame = def.Frames[0];
            if (!string.IsNullOrWhiteSpace(frame.ImageFilePath))
            {
                return frame.ImageFilePath;
            }

            if (frame.GraphicsId.HasValue)
            {
                return string.Create(CultureInfo.InvariantCulture, $"G:{frame.GraphicsId.Value}");
            }
        }

        return null;
    }

    private void AppendLayerDeltas(StringBuilder sb, ConsoleScene scene, bool forceAll)
    {
        string bgSig = BuildBackgroundSignature(scene.BackgroundImages);
        if (forceAll && scene.BackgroundImages.Count > 0 || !string.Equals(bgSig, _lastBgSignature, StringComparison.Ordinal))
        {
            _lastBgSignature = bgSig;
            sb.AppendLine(scene.BackgroundImages.Count == 0
                ? "[BG] cleared"
                : $"[BG] {bgSig}");
        }

        string cbgSig = BuildCbgSignature(scene.CbgLayers);
        if (forceAll && scene.CbgLayers.Count > 0 || !string.Equals(cbgSig, _lastCbgSignature, StringComparison.Ordinal))
        {
            _lastCbgSignature = cbgSig;
            sb.AppendLine(scene.CbgLayers.Count == 0
                ? "[CBG] cleared"
                : cbgSig);
        }

        string islandSig = BuildIslandSignature(scene.IslandLayers);
        if (forceAll && scene.IslandLayers.Count > 0 || !string.Equals(islandSig, _lastIslandSignature, StringComparison.Ordinal))
        {
            _lastIslandSignature = islandSig;
            if (scene.IslandLayers.Count > 0)
            {
                sb.AppendLine(islandSig);
            }
        }
    }

    private static void AppendLayersSection(StringBuilder sb, ConsoleScene scene)
    {
        if (scene.BackgroundImages.Count > 0)
        {
            sb.AppendLine($"[BG] {BuildBackgroundSignature(scene.BackgroundImages)}");
        }

        if (scene.CbgLayers.Count > 0)
        {
            sb.AppendLine(BuildCbgSignature(scene.CbgLayers));
        }

        if (scene.IslandLayers.Count > 0)
        {
            sb.AppendLine(BuildIslandSignature(scene.IslandLayers));
        }
    }

    private static string BuildBackgroundSignature(IReadOnlyList<BackgroundImageLayer> bgs)
    {
        if (bgs.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(", ", bgs.Select(static b =>
            string.Create(CultureInfo.InvariantCulture, $"{b.SpriteName}(depth={b.Depth},opacity={b.Opacity:0.##})")));
    }

    private static string BuildCbgSignature(IReadOnlyList<CbgLayer> layers)
    {
        if (layers.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(layers.Count);
        for (int i = 0; i < layers.Count; i++)
        {
            CbgLayer layer = layers[i];
            string src = !string.IsNullOrEmpty(layer.SpriteName)
                ? layer.SpriteName
                : layer.GraphicsId.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"G:{layer.GraphicsId.Value}")
                    : "unknown";

            if (layer.IsButton)
            {
                string tip = string.IsNullOrWhiteSpace(layer.Tooltip) ? string.Empty : $" tooltip=\"{layer.Tooltip}\"";
                parts.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[CBG_BTN value={layer.ButtonValue} pos=({layer.X},{layer.Y}) depth={layer.Depth} src=\"{src}\"{tip}]"));
            }
            else
            {
                parts.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[CBG pos=({layer.X},{layer.Y}) depth={layer.Depth} src=\"{src}\"]"));
            }
        }

        return string.Join(" ", parts);
    }

    private static string BuildIslandSignature(IReadOnlyList<HtmlIslandLayer> islands)
    {
        if (islands.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < islands.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            HtmlIslandLayer island = islands[i];
            sb.Append(CultureInfo.InvariantCulture, $"[ISLAND depth={island.Depth}] ");
            sb.Append(string.Join(" | ", island.Lines.Select(static l => l.PlainText)));
        }

        return sb.ToString();
    }

    private static IReadOnlyList<McpCbgLayerInfo> BuildCbgLayerInfos(ConsoleScene scene)
    {
        if (scene.CbgLayers.Count == 0)
        {
            return [];
        }

        var list = new List<McpCbgLayerInfo>(scene.CbgLayers.Count);
        foreach (CbgLayer layer in scene.CbgLayers)
        {
            string src = !string.IsNullOrEmpty(layer.SpriteName)
                ? layer.SpriteName
                : layer.GraphicsId.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"G:{layer.GraphicsId.Value}")
                    : "unknown";
            list.Add(new McpCbgLayerInfo(layer.Depth, layer.X, layer.Y, src, layer.IsButton, layer.ButtonValue, layer.Tooltip));
        }

        return list;
    }

    private static McpPendingInputInfo? BuildPendingInputInfo(EmueraEngine engine, ConsoleScene scene)
    {
        if (engine.Status != EngineStepStatus.WaitingInput || engine.PendingInputRequest is not { } req)
        {
            return null;
        }

        bool isButtonOnly = IsPendingInputButtonOnly(engine);
        var buttons = new List<McpButtonInfo>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        if (req.ActiveButtons is { Count: > 0 } active)
        {
            for (int i = 0; i < active.Count; i++)
            {
                ButtonDescriptor b = active[i];
                string val = b.IsIntegerButton
                    ? b.IntValue.ToString(CultureInfo.InvariantCulture)
                    : (b.StringValue ?? string.Empty);
                string dedupKey = (b.IsIntegerButton ? "I:" : "S:") + val;
                if (!seenKeys.Add(dedupKey))
                {
                    continue;
                }

                string label = NormalizeButtonLabel(b.Text, val);
                buttons.Add(new McpButtonInfo(val, label, b.IsIntegerButton, b.IsIntegerButton ? b.IntValue : null));
            }
        }

        // Also surface interactive CBG sprite buttons when active in the scene.
        for (int i = 0; i < scene.CbgLayers.Count; i++)
        {
            CbgLayer cbg = scene.CbgLayers[i];
            if (!cbg.IsButton)
            {
                continue;
            }

            string val = cbg.ButtonValue.ToString(CultureInfo.InvariantCulture);
            if (!seenKeys.Add("I:" + val))
            {
                continue;
            }

            string label = !string.IsNullOrWhiteSpace(cbg.Tooltip)
                ? cbg.Tooltip!
                : (cbg.SpriteName ?? $"CBG({cbg.X},{cbg.Y})");
            buttons.Add(new McpButtonInfo(val, label, true, cbg.ButtonValue, cbg.Tooltip));
        }

        return new McpPendingInputInfo(
            Kind: req.Kind,
            IsButtonOnly: isButtonOnly,
            TimeoutMilliseconds: req.TimeoutMilliseconds,
            DisplayTime: req.DisplayTime,
            MouseExtended: req.MouseExtended,
            TotalActiveButtons: buttons.Count,
            ActiveButtons: buttons);
    }

    private static void AppendFooter(
        StringBuilder sb,
        string sessionId,
        EmueraEngine engine,
        McpPendingInputInfo? pending,
        McpStepCounters counters,
        bool includeLoc,
        string? location,
        int buttonCap,
        bool stepGuardTriggered)
    {
        if (stepGuardTriggered)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[STATUS] StepGuardExceeded after {counters.VmStepsExecuted} VM steps (call input with empty value to continue)"));
        }
        else if (engine.Status == EngineStepStatus.Faulted)
        {
            sb.AppendLine($"[STATUS] Faulted: {engine.FaultException?.Message ?? "Unknown error"}");
        }
        else if (engine.Status == EngineStepStatus.Completed)
        {
            sb.AppendLine("[STATUS] Completed");
        }
        else if (pending is not null)
        {
            sb.Append("[INPUT] kind=").Append(pending.Kind);
            if (pending.IsButtonOnly)
            {
                sb.Append("(BINPUT)");
            }

            if (pending.TimeoutMilliseconds is long tMs)
            {
                sb.Append(CultureInfo.InvariantCulture, $" timeout={tMs}ms");
            }

            if (pending.ActiveButtons.Count > 0)
            {
                sb.Append(" | buttons: ");
                int showCount = Math.Min(pending.ActiveButtons.Count, buttonCap);
                for (int i = 0; i < showCount; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    McpButtonInfo btn = pending.ActiveButtons[i];
                    if (string.IsNullOrEmpty(btn.Label) || string.Equals(btn.Label, btn.Value, StringComparison.Ordinal))
                    {
                        sb.Append('[').Append(btn.Value).Append(']');
                    }
                    else
                    {
                        sb.Append('[').Append(btn.Value).Append("] ").Append(btn.Label);
                    }
                }

                int remaining = pending.ActiveButtons.Count - showCount;
                if (remaining > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" (+{remaining} more, call get_screen)");
                }
            }

            sb.AppendLine();
        }

        if (counters.AnimationInterruptedByFallback)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[NOTE] Animation loop exceeded {counters.AnimationFramesSkipped} frames and was broken via key/click fallback."));
        }

        if (counters.StoppedEarly && !string.IsNullOrWhiteSpace(counters.EarlyStopReason))
        {
            if (counters.BatchInputsTotal > 0)
            {
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[NOTE] Batch input stopped early ({counters.BatchInputsConsumed}/{counters.BatchInputsTotal} consumed): {counters.EarlyStopReason}"));
            }
            else
            {
                sb.AppendLine($"[NOTE] Input not accepted: {counters.EarlyStopReason}");
            }
        }

        sb.Append(CultureInfo.InvariantCulture,
            $"[META] session={sessionId} | waits={counters.WaitsSkipped} timed={counters.TimedWaitsSkipped} anim={counters.AnimationFramesSkipped}");
        if (includeLoc && !string.IsNullOrWhiteSpace(location))
        {
            sb.Append(" | loc=").Append(location);
        }

        sb.AppendLine();
    }

    private static string NormalizeButtonLabel(string? rawText, string value)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        string trimmed = rawText.Trim();
        string bracketPrefix = $"[{value}]";
        if (trimmed.StartsWith(bracketPrefix, StringComparison.Ordinal))
        {
            trimmed = trimmed[bracketPrefix.Length..].Trim();
        }

        // Collapse internal whitespace/newlines for concise single-line footer listing.
        if (trimmed.Contains('\r') || trimmed.Contains('\n') || trimmed.Contains('\t'))
        {
            trimmed = string.Join(' ', trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }

        return trimmed.Length > 48 ? trimmed[..45] + "..." : trimmed;
    }
}
