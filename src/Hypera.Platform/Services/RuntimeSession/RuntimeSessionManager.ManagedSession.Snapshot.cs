using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    private sealed partial class ManagedSession
    {
        public RuntimeSessionSummary BuildSummary() =>
            new(
                SessionId: SessionId,
                UserId: UserId,
                AppId: AppId,
                VersionId: VersionId,
                VersionLabel: VersionLabel,
                LanguageCode: LanguageCode,
                EngineStatus: EffectiveStatus,
                CreatedAtUtc: CreatedAtUtc,
                LastActiveAtUtc: LastActiveAtUtc,
                CanUndo: Host.Engine.CanUndo,
                UndoCount: Host.Engine.UndoCount,
                MaxUndoSteps: Host.Engine.MaxUndoSteps);

        public RuntimeSessionSnapshot BuildSnapshot() =>
            new(
                Summary: BuildSummary(),
                Display: BuildLayoutPositionedSnapshot(Host.Engine, Math.Max(1L, CurrentPublishedFrameSequence)),
                FaultMessage: EffectiveFaultMessage,
                AutoRolledBackOnFault: LastFaultAutoRolledBack);

        private static DisplaySnapshot BuildLayoutPositionedSnapshot(EmueraEngine engine, long frameSequence)
        {
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
            float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
            var ops = new List<DisplayOperation>();

            foreach (BackgroundImageLayer bg in scene.BackgroundImages)
            {
                ops.Add(new DisplayOperation(
                    Kind: DisplayOperationKind.DrawSprite,
                    Bounds: new LogicalRect(0, 0, scene.Viewport.LogicalWidth, scene.Viewport.LogicalHeight),
                    ResourceKey: bg.SpriteName));
            }

            foreach (CbgLayer cbg in scene.CbgLayers)
            {
                ops.Add(new DisplayOperation(
                    Kind: DisplayOperationKind.SetCbgLayer,
                    Bounds: new LogicalRect(cbg.X, cbg.Y, 0, 0),
                    ButtonIntValue: cbg.IsButton ? cbg.ButtonValue : null,
                    ResourceKey: cbg.SpriteName ?? (cbg.GraphicsId.HasValue ? $"g:{cbg.GraphicsId.Value}" : null)));
            }

            for (int i = 0; i < scene.VisibleLines.Count; i++)
            {
                EmitLineOperations(ops, engine, scene, scene.VisibleLines[i], lineTops[i], originOffsetX: 0f);
            }

            foreach (HtmlIslandLayer island in scene.IslandLayers.OrderByDescending(static l => l.Depth))
            {
                float y = 0f;
                foreach (ConsoleLine line in island.Lines)
                {
                    EmitLineOperations(ops, engine, scene, line, y, originOffsetX: 0f);
                    y += Math.Max(1, line.LineHeight);
                }
            }

            return new DisplaySnapshot(
                FrameSequence: frameSequence,
                Viewport: scene.Viewport,
                BackgroundColorRgba: scene.BackgroundColorRgba,
                Operations: ops,
                PendingInput: engine.PendingInputRequest);
        }

        private static void EmitLineOperations(
            List<DisplayOperation> ops,
            EmueraEngine engine,
            ConsoleScene scene,
            ConsoleLine line,
            float lineTopY,
            float originOffsetX)
        {
            foreach (ConsoleRenderPart part in line.Parts)
            {
                PixelSamplingMode sampling = part.SamplingMode == PixelSamplingMode.Auto && engine.Fonts.IsCustomTileFont(part.FontFamily)
                    ? PixelSamplingMode.CrispNearestNeighbor
                    : part.SamplingMode;

                switch (part.Kind)
                {
                    case ConsolePartKind.Text:
                    {
                        if (string.IsNullOrEmpty(part.Text))
                        {
                            break;
                        }

                        var bounds = new LogicalRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height);
                        if (part.Button is { IsButton: true } btn && btn.GenerationId == scene.ActiveButtonGeneration)
                        {
                            ops.Add(new DisplayOperation(
                                Kind: DisplayOperationKind.PrintButtonSpan,
                                Bounds: bounds,
                                Text: part.Text,
                                ColorRgba: part.ColorRgba,
                                FontFamily: part.FontFamily,
                                FontSize: part.FontSize,
                                SamplingMode: sampling,
                                ButtonGeneration: btn.GenerationId,
                                ButtonIntValue: btn.IsInteger ? btn.IntValue : null,
                                ButtonStrValue: btn.StringValue));
                        }
                        else
                        {
                            ops.Add(new DisplayOperation(
                                Kind: DisplayOperationKind.PrintTextSpan,
                                Bounds: bounds,
                                Text: part.Text,
                                ColorRgba: part.ColorRgba,
                                FontFamily: part.FontFamily,
                                FontSize: part.FontSize,
                                SamplingMode: sampling));
                        }

                        break;
                    }

                    case ConsolePartKind.Image:
                        ops.Add(new DisplayOperation(
                            Kind: DisplayOperationKind.DrawSprite,
                            Bounds: new LogicalRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height),
                            SamplingMode: sampling,
                            ResourceKey: part.ImageSrc));
                        break;

                    case ConsolePartKind.RectShape:
                        ops.Add(new DisplayOperation(
                            Kind: DisplayOperationKind.DrawShape,
                            Bounds: new LogicalRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height),
                            ColorRgba: part.ColorRgba));
                        break;

                    case ConsolePartKind.Div:
                    {
                        if (part.Div is null)
                        {
                            break;
                        }

                        LogicalRect outer = ConsoleHitTester.ComputeDivOuterRect(
                            part with { X = part.X + originOffsetX },
                            part.Div,
                            lineTopY,
                            scene.Viewport);

                        if (part.Div.BackgroundColorRgba.HasValue && (part.Div.BackgroundColorRgba.Value & 0xFFu) > 0)
                        {
                            ops.Add(new DisplayOperation(
                                Kind: DisplayOperationKind.DrawShape,
                                Bounds: outer,
                                ColorRgba: part.Div.BackgroundColorRgba.Value));
                        }

                        if (!part.Div.Border.IsZero && outer.Width > 0f && outer.Height > 0f)
                        {
                            BoxEdges b = part.Div.Border;
                            BoxBorderColors bc = part.Div.ResolveBorderColors(scene.DefaultForeColorRgba);
                            if (b.Top > 0f && (bc.TopRgba & 0xFFu) > 0)
                            {
                                ops.Add(new DisplayOperation(
                                    Kind: DisplayOperationKind.DrawShape,
                                    Bounds: new LogicalRect(outer.X, outer.Y, outer.Width, MathF.Min(b.Top, outer.Height)),
                                    ColorRgba: bc.TopRgba));
                            }

                            if (b.Bottom > 0f && (bc.BottomRgba & 0xFFu) > 0)
                            {
                                float bh = MathF.Min(b.Bottom, outer.Height);
                                ops.Add(new DisplayOperation(
                                    Kind: DisplayOperationKind.DrawShape,
                                    Bounds: new LogicalRect(outer.X, outer.Bottom - bh, outer.Width, bh),
                                    ColorRgba: bc.BottomRgba));
                            }

                            if (b.Left > 0f && (bc.LeftRgba & 0xFFu) > 0)
                            {
                                ops.Add(new DisplayOperation(
                                    Kind: DisplayOperationKind.DrawShape,
                                    Bounds: new LogicalRect(outer.X, outer.Y, MathF.Min(b.Left, outer.Width), outer.Height),
                                    ColorRgba: bc.LeftRgba));
                            }

                            if (b.Right > 0f && (bc.RightRgba & 0xFFu) > 0)
                            {
                                float bw = MathF.Min(b.Right, outer.Width);
                                ops.Add(new DisplayOperation(
                                    Kind: DisplayOperationKind.DrawShape,
                                    Bounds: new LogicalRect(outer.Right - bw, outer.Y, bw, outer.Height),
                                    ColorRgba: bc.RightRgba));
                            }
                        }

                        LogicalRect content = ConsoleHitTester.ComputeDivContentRect(outer, part.Div);
                        float childY = content.Y;
                        foreach (ConsoleLine childLine in part.Div.Children)
                        {
                            EmitLineOperations(ops, engine, scene, childLine, childY, content.X);
                            childY += Math.Max(1, childLine.LineHeight);
                        }

                        break;
                    }
                }
            }
        }
    }
}
