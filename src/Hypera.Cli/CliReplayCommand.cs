using System.Globalization;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Database.Sqlite;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;
using SkiaSharp;

namespace Hypera.Cli;

/// <summary>
/// Implements the <c>hypera replay</c> CLI subcommands (<c>info</c>, <c>verify</c>, <c>play</c>, <c>trim</c>).
/// </summary>
internal static class CliReplayCommand
{
    public static int Handle(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintReplayUsage();
            return 0;
        }

        string sub = args[0].ToLowerInvariant();
        string[] subArgs = args[1..];
        return sub switch
        {
            "info" => HandleInfo(subArgs),
            "verify" => HandleVerify(subArgs),
            "play" => HandlePlay(subArgs),
            "trim" => HandleTrim(subArgs),
            _ => ReportUnknownSubcommand(sub),
        };
    }

    private static int HandleInfo(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: hypera replay info <file.hrep>");
            return 2;
        }

        string path = args[0];
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"[hypera] Replay file not found: '{path}'.");
            return 2;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            ReplayHeader h = ReplayCodec.PeekHeader(fs);
            Console.WriteLine($"Replay File:          {Path.GetFileName(path)} ({new FileInfo(path).Length:N0} bytes)");
            Console.WriteLine($"Format Version:       .hrep v{h.FormatVersion} (Engine {h.EngineProtocolVersion})");
            Console.WriteLine($"Game:                 {h.GameTitle} (Code={h.GameCode}, Key={h.GameKey})");
            Console.WriteLine($"Module Fingerprint:   {h.ModuleFingerprint}");
            if (!string.IsNullOrWhiteSpace(h.PackageFingerprint))
            {
                Console.WriteLine($"Package Fingerprint:  {h.PackageFingerprint}");
            }

            Console.WriteLine($"Initial RNG Seed:     {h.InitialRandomSeed} (UseNewRandom={h.UseNewRandom}, CapturedDraws={h.IncludesNewRandomDraws})");
            Console.WriteLine($"Start Mode:           {(h.StartsFromSnapshot ? "Embedded Initial Snapshot (.hss)" : "Clean Start")}");
            Console.WriteLine($"Events / Inputs:      {h.EventCount:N0} total / {h.InputEventCount:N0} inputs / {h.KeyframeCount:N0} keyframes");
            Console.WriteLine($"Minimal Repro:        {h.IsMinimalRepro}");
            Console.WriteLine($"Recorded At (UTC):    {h.RecordedAtUtc:O}");
            if (!string.IsNullOrWhiteSpace(h.FinalStateDigest))
            {
                Console.WriteLine($"Final State Digest:   {h.FinalStateDigest}");
            }

            if (!string.IsNullOrWhiteSpace(h.Summary))
            {
                Console.WriteLine($"Summary:              {h.Summary}");
            }

            if (h.FaultSummary is { } f)
            {
                Console.WriteLine($"Recorded Fault:       {f.ExceptionType}: {f.ExceptionMessage}");
                if (f.ErbStackTrace.Count > 0)
                {
                    Console.WriteLine("ERB Stack Trace:");
                    foreach (string frame in f.ErbStackTrace)
                    {
                        Console.WriteLine($"  at {frame}");
                    }
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is ReplayFormatException or IOException or InvalidDataException)
        {
            Console.Error.WriteLine($"[hypera] Failed to read replay header: {ex.Message}");
            return 1;
        }
    }

    private static int HandleVerify(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hypera replay verify <game-target> <file.hrep> [--allow-large-package] [--decode-parallelism <N>] [--no-verify-digests]");
            return 2;
        }

        string gameTarget = args[0];
        string replayPath = args[1];
        if (!File.Exists(gameTarget) && !Directory.Exists(gameTarget))
        {
            Console.Error.WriteLine($"[hypera] Game target not found: '{gameTarget}'.");
            return 2;
        }

        if (!File.Exists(replayPath))
        {
            Console.Error.WriteLine($"[hypera] Replay file not found: '{replayPath}'.");
            return 2;
        }

        bool allowLarge = false;
        int decodeParallelism = 0;
        bool verifyDigests = true;
        for (int i = 2; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--allow-large-package", StringComparison.OrdinalIgnoreCase))
            {
                allowLarge = true;
            }
            else if (a.Equals("--no-verify-digests", StringComparison.OrdinalIgnoreCase))
            {
                verifyDigests = false;
            }
            else if (a.Equals("--decode-parallelism", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out decodeParallelism) || decodeParallelism < 0)
                {
                    Console.Error.WriteLine("[hypera] Invalid --decode-parallelism value.");
                    return 2;
                }
            }
        }

        try
        {
            ReplayTape tape;
            using (var fs = new FileStream(replayPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                tape = ReplayCodec.Deserialize(fs);
            }

            (HepReadOptions hepReadOptions, BytecodeReadOptions bytecodeReadOptions) =
                ResourceLimitPromptHelper.CreateReadOptions(allowLarge, decodeParallelism);

            using HyperaGameHost gameHost = HyperaGameHost.Load(
                gameTarget,
                new HyperaGameLoadOptions
                {
                    DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                    HepReadOptions = hepReadOptions,
                    BytecodeReadOptions = bytecodeReadOptions,
                    RandomSeed = tape.Header.InitialRandomSeed,
                    AutoStartSystemFlow = false,
                });

            using var player = new ReplayPlayer(
                gameHost.Engine,
                tape,
                new ReplayPlaybackOptions
                {
                    VerifyStateDigests = verifyDigests,
                    VerifyFinalStateDigest = verifyDigests,
                });

            ReplayRunResult result = player.RunToEnd();
            if (!result.Succeeded)
            {
                Console.Error.WriteLine(
                    $"[hypera] Replay verification FAILED at input #{result.InputsReplayed}/{result.TotalInputCount} " +
                    $"(event #{result.EventsConsumed}/{result.TotalEventCount}): " +
                    $"{result.Divergence?.Kind} - {result.Divergence?.Message}");
                return 1;
            }

            Console.WriteLine(
                $"[hypera] Replay verification PASSED: {result.InputsReplayed}/{result.TotalInputCount} inputs, " +
                $"{result.EventsConsumed}/{result.TotalEventCount} events, status={result.FinalStatus}, " +
                $"digest={result.FinalStateDigest}, digestMatched={result.FinalDigestMatched}, faultReproduced={result.FaultReproduced}");
            return 0;
        }
        catch (Exception ex) when (ex is ReplayFormatException or ResourceLimitExceededException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[hypera] Replay verify error: {ex.Message}");
            return 1;
        }
    }

    private static int HandlePlay(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hypera replay play <game-target> <file.hrep> [--seek <inputIndex>] [--headless-frames <dir>] [--allow-large-package] [--decode-parallelism <N>]");
            return 2;
        }

        string gameTarget = args[0];
        string replayPath = args[1];
        if (!File.Exists(gameTarget) && !Directory.Exists(gameTarget))
        {
            Console.Error.WriteLine($"[hypera] Game target not found: '{gameTarget}'.");
            return 2;
        }

        if (!File.Exists(replayPath))
        {
            Console.Error.WriteLine($"[hypera] Replay file not found: '{replayPath}'.");
            return 2;
        }

        int? seekIndex = null;
        string? headlessFramesDir = null;
        bool allowLarge = false;
        int decodeParallelism = 0;

        for (int i = 2; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--seek", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
                {
                    Console.Error.WriteLine("[hypera] Invalid --seek index.");
                    return 2;
                }

                seekIndex = parsed;
            }
            else if (a.Equals("--headless-frames", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                headlessFramesDir = args[++i];
            }
            else if (a.Equals("--allow-large-package", StringComparison.OrdinalIgnoreCase))
            {
                allowLarge = true;
            }
            else if (a.Equals("--decode-parallelism", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out decodeParallelism) || decodeParallelism < 0)
                {
                    Console.Error.WriteLine("[hypera] Invalid --decode-parallelism value.");
                    return 2;
                }
            }
        }

        try
        {
            ReplayTape tape;
            using (var fs = new FileStream(replayPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                tape = ReplayCodec.Deserialize(fs);
            }

            (HepReadOptions hepReadOptions, BytecodeReadOptions bytecodeReadOptions) =
                ResourceLimitPromptHelper.CreateReadOptions(allowLarge, decodeParallelism);

            using HyperaGameHost gameHost = HyperaGameHost.Load(
                gameTarget,
                new HyperaGameLoadOptions
                {
                    DatabaseBackendFactory = new SqliteDatabaseBackendFactory(),
                    HepReadOptions = hepReadOptions,
                    BytecodeReadOptions = bytecodeReadOptions,
                    RandomSeed = tape.Header.InitialRandomSeed,
                    AutoStartSystemFlow = false,
                });

            using var player = new ReplayPlayer(gameHost.Engine, tape);
            if (!string.IsNullOrWhiteSpace(headlessFramesDir))
            {
                Directory.CreateDirectory(headlessFramesDir);
            }

            using var compositor = new SkiaFrameCompositor();
            int dumped = 0;

            if (seekIndex.HasValue)
            {
                ReplaySeekResult seek = player.SeekToInputIndex(seekIndex.Value);
                if (!seek.Succeeded)
                {
                    Console.Error.WriteLine($"[hypera] Replay seek failed: {seek.Divergence?.Message}");
                    return 1;
                }

                if (!string.IsNullOrWhiteSpace(headlessFramesDir))
                {
                    DumpFrame(compositor, gameHost.Engine, headlessFramesDir, ++dumped);
                }

                foreach (string line in gameHost.Engine.ConsoleBuffer.GetAllPlainTextLines())
                {
                    Console.WriteLine(line);
                }

                Console.WriteLine($"[hypera] Seek landed at input {seek.LandedInputIndex}/{player.TotalInputCount} (usedKeyframe={seek.UsedKeyframe}, status={seek.EngineStatus}).");
                return 0;
            }

            ReplayStepResult init = player.Initialize();
            if (!init.Succeeded)
            {
                Console.Error.WriteLine($"[hypera] Replay init failed: {init.Divergence?.Message}");
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(headlessFramesDir))
            {
                DumpFrame(compositor, gameHost.Engine, headlessFramesDir, ++dumped);
            }

            while (!player.IsAtEnd && gameHost.Engine.Status is not (EngineStepStatus.Completed or EngineStepStatus.Faulted))
            {
                ReplayStepResult step = player.StepNextInput();
                if (!string.IsNullOrWhiteSpace(headlessFramesDir))
                {
                    DumpFrame(compositor, gameHost.Engine, headlessFramesDir, ++dumped);
                }

                if (!step.Succeeded)
                {
                    Console.Error.WriteLine($"[hypera] Replay diverged at input #{step.CurrentInputIndex}: {step.Divergence?.Message}");
                    return 1;
                }

                if (step.IsCompleted)
                {
                    break;
                }
            }

            foreach (string line in gameHost.Engine.ConsoleBuffer.GetAllPlainTextLines())
            {
                Console.WriteLine(line);
            }

            Console.WriteLine($"[hypera] Replay playback complete: {player.CurrentInputIndex}/{player.TotalInputCount} inputs, status={gameHost.Engine.Status}, framesDumped={dumped}.");
            return 0;
        }
        catch (Exception ex) when (ex is ReplayFormatException or ResourceLimitExceededException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[hypera] Replay play error: {ex.Message}");
            return 1;
        }
    }

    private static int HandleTrim(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hypera replay trim <in.hrep> -o <repro.hrep> [--tail-inputs <N>]");
            return 2;
        }

        string inputPath = args[0];
        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"[hypera] Replay file not found: '{inputPath}'.");
            return 2;
        }

        string? outputPath = null;
        int tailInputs = 50;
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-o" or "--output" && i + 1 < args.Length)
            {
                outputPath = args[++i];
            }
            else if (a.Equals("--tail-inputs", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out tailInputs) || tailInputs < 1)
                {
                    Console.Error.WriteLine("[hypera] --tail-inputs must be a positive integer.");
                    return 2;
                }
            }
        }

        outputPath ??= Path.ChangeExtension(inputPath, ".repro.hrep");

        try
        {
            ReplayTape source;
            using (var fs = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                source = ReplayCodec.Deserialize(fs);
            }

            ReplayTape trimmed = source.TrimForMinimalRepro(tailInputs);
            string fullOut = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using (var outFs = new FileStream(fullOut, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                ReplayCodec.Serialize(trimmed, outFs);
            }

            Console.WriteLine(
                $"[hypera] Exported minimal repro '{fullOut}': {trimmed.Header.InputEventCount} inputs, " +
                $"{trimmed.Events.Count} events, {trimmed.Keyframes.Count} keyframes ({new FileInfo(fullOut).Length:N0} bytes).");
            return 0;
        }
        catch (Exception ex) when (ex is ReplayFormatException or IOException or InvalidDataException)
        {
            Console.Error.WriteLine($"[hypera] Replay trim error: {ex.Message}");
            return 1;
        }
    }

    private static void DumpFrame(SkiaFrameCompositor compositor, EmueraEngine engine, string dir, int frameNo)
    {
        DisplaySnapshot snap = engine.CaptureSnapshot();
        int width = Math.Max(1, snap.Viewport.LogicalWidth);
        int height = Math.Max(1, snap.Viewport.LogicalHeight);
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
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
            compositor.RenderSnapshot(surface.Canvas, width, height, snap);
        }

        using SKImage img = surface.Snapshot();
        using SKData data = img.Encode(SKEncodedImageFormat.Png, 100);
        string file = Path.Combine(dir, $"replay_{frameNo:D4}.png");
        using var fs = File.OpenWrite(file);
        data.SaveTo(fs);
    }

    private static int ReportUnknownSubcommand(string sub)
    {
        Console.Error.WriteLine($"[hypera] Unknown replay subcommand: '{sub}'.");
        PrintReplayUsage();
        return 2;
    }

    private static void PrintReplayUsage()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  hypera replay info <file.hrep>                                     Inspect .hrep metadata header");
        Console.WriteLine("  hypera replay verify <game-target> <file.hrep> [--no-verify-digests]  Headless deterministic verification");
        Console.WriteLine("  hypera replay play <game-target> <file.hrep> [--seek <N>] [--headless-frames <dir>]  Replay and print/render output");
        Console.WriteLine("  hypera replay trim <in.hrep> -o <repro.hrep> [--tail-inputs <N>]   Trim to a compact minimal repro .hrep");
    }
}
