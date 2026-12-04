using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Standalone;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class StandaloneSaveStateTests
{
    private const string InteractiveLoopErb = """
        @SYSTEM_TITLE
        DAY = 1
        FLAG:1 = 10
        STR:0 '= "Initial"
        WINDOW_TITLE '= "Adventure Start"
        $LOOP
        PRINTFORML DAY={DAY} FLAG={FLAG:1} STR=%STR:0%
        INPUT
        IF RESULT == 1
            DAY += 1
            FLAG:1 += 100
            STR:0 '= "PathAlpha"
            WINDOW_TITLE '= "Chapter Alpha"
            GCREATE 10, 4, 4
            GCLEAR 10, 0xFF00AAFF
            SPRITECREATE "BADGE_ALPHA", 10
            GOTO LOOP
        ELSEIF RESULT == 2
            DAY += 5
            FLAG:1 = 999
            STR:0 '= "PathBeta"
            WINDOW_TITLE '= "Chapter Beta"
            GCREATE 10, 4, 4
            GCLEAR 10, 0xFFFF3300
            SPRITEDISPOSE "BADGE_ALPHA"
            GOTO LOOP
        ELSEIF RESULT == 3
            DAY = 42
            FLAG:1 = 777
            STR:0 '= "LiveMutated"
            WINDOW_TITLE '= "Chapter Mutated"
            GOTO LOOP
        ENDIF
        QUIT
        """;

    [Fact]
    public async Task F2Save_MutateState_F4LoadRestoresExactState_AndUndoRevertsAccidentalLoad()
    {
        string workDir = CreateTempWorkDir("f2_f4_undo");
        try
        {
            string hepPath = PackTestHep(workDir, "Adventure", gameCode: 5001, gameTitle: "StandaloneSaveHero", InteractiveLoopErb);
            string saveRoot = Path.Combine(workDir, "saves");

            using var vfs = new HepArchiveVfs(hepPath);
            using HyperaGameHost host = LoadGameHost(vfs, saveRoot);
            EmueraEngine engine = host.Engine;
            engine.MaxUndoSteps = 4;

            StepUntilWaitingInput(engine);
            SubmitIntInputAndStep(engine, 1);

            Assert.Equal(2L, ReadIntVar(engine, "DAY"));
            Assert.Equal(110L, ReadIntVar(engine, "FLAG", 1));
            Assert.Equal("PathAlpha", ReadStrVar(engine, "STR", 0));
            Assert.Equal("Chapter Alpha", engine.FastVariables!.WindowTitle);
            Assert.True(engine.Sprites.Exists("BADGE_ALPHA"));

            // F2: Save State into active slot (default Slot 0)
            var controller = new StandaloneSaveStateController(engine, saveRoot);
            Assert.Equal(0, controller.ActiveSlot);

            StandaloneSaveStateActionResult saveResult = await controller.SaveActiveSlotAsync(summary: "Alpha Checkpoint");
            Assert.True(saveResult.Succeeded);
            Assert.Equal(StandaloneSaveStateActionStatus.Saved, saveResult.Status);
            Assert.Equal(0, saveResult.SlotIndex);
            Assert.True(saveResult.StoredBytes > 0);
            Assert.True(File.Exists(controller.GetSlotFilePath(0)));
            Assert.Contains("savestates", controller.GameSaveStateDirectory, StringComparison.OrdinalIgnoreCase);

            // Fast header-only ListSlotsAsync sees Slot 0 populated and Slots 1..9 empty
            IReadOnlyList<SaveStateSlotInfo> slots = await controller.ListSlotsAsync();
            Assert.Equal(StandaloneSaveStateController.SlotCount, slots.Count);
            Assert.True(slots[0].Exists);
            Assert.False(slots[0].IsCorrupt);
            Assert.Equal("Alpha Checkpoint", slots[0].Metadata?.Summary);
            for (int i = 1; i < StandaloneSaveStateController.SlotCount; i++)
            {
                Assert.False(slots[i].Exists);
            }

            // Mutate live game state along a completely different branch
            SubmitIntInputAndStep(engine, 2);
            Assert.Equal(7L, ReadIntVar(engine, "DAY"));
            Assert.Equal(999L, ReadIntVar(engine, "FLAG", 1));
            Assert.Equal("PathBeta", ReadStrVar(engine, "STR", 0));
            Assert.Equal("Chapter Beta", engine.FastVariables.WindowTitle);
            Assert.False(engine.Sprites.Exists("BADGE_ALPHA"));

            int undoCountBeforeLoad = engine.UndoCount;

            // F4: Load State from Slot 0 with PushUndoCheckpoint = true
            StandaloneSaveStateActionResult loadResult = await controller.LoadActiveSlotAsync(pushUndoCheckpoint: true);
            Assert.True(loadResult.Succeeded);
            Assert.Equal(StandaloneSaveStateActionStatus.Loaded, loadResult.Status);
            Assert.Equal(0, loadResult.SlotIndex);
            Assert.Equal(2L, ReadIntVar(engine, "DAY"));
            Assert.Equal(110L, ReadIntVar(engine, "FLAG", 1));
            Assert.Equal("PathAlpha", ReadStrVar(engine, "STR", 0));
            Assert.Equal("Chapter Alpha", engine.FastVariables.WindowTitle);
            Assert.True(engine.Sprites.Exists("BADGE_ALPHA"));
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
            Assert.True(engine.CanUndo);
            Assert.Equal(undoCountBeforeLoad + 1, engine.UndoCount);

            // Ctrl+Z / Undo reverts the accidental F4 load back to the exact pre-load Beta state!
            Assert.True(engine.TryUndo());
            Assert.Equal(7L, ReadIntVar(engine, "DAY"));
            Assert.Equal(999L, ReadIntVar(engine, "FLAG", 1));
            Assert.Equal("PathBeta", ReadStrVar(engine, "STR", 0));
            Assert.Equal("Chapter Beta", engine.FastVariables.WindowTitle);
            Assert.False(engine.Sprites.Exists("BADGE_ALPHA"));
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task F6AndF7_WrapSlots0To9_PersistPerGameActiveSlot_AndIsolateIndependentSlots()
    {
        string workDir = CreateTempWorkDir("f6_f7_wrap");
        try
        {
            string hepPath = PackTestHep(workDir, "SlotCycle", gameCode: 5002, gameTitle: "SlotCycleGame", InteractiveLoopErb);
            string saveRoot = Path.Combine(workDir, "saves");

            using var vfs = new HepArchiveVfs(hepPath);
            using HyperaGameHost host = LoadGameHost(vfs, saveRoot);
            EmueraEngine engine = host.Engine;
            StepUntilWaitingInput(engine);

            var controller = new StandaloneSaveStateController(engine, saveRoot);
            Assert.Equal(0, controller.ActiveSlot);

            // F6 from 0 wraps cleanly to 9
            StandaloneSaveStateActionResult prevWrap = controller.SelectPreviousSlot();
            Assert.True(prevWrap.Succeeded);
            Assert.Equal(StandaloneSaveStateActionStatus.SlotSwitched, prevWrap.Status);
            Assert.Equal(9, prevWrap.SlotIndex);
            Assert.Equal(9, controller.ActiveSlot);
            Assert.Equal("9", File.ReadAllText(controller.ActiveSlotFilePath).Trim());

            // Save initial state in Slot 9
            Assert.True((await controller.SaveActiveSlotAsync("Slot9_Initial")).Succeeded);

            // F7 from 9 wraps cleanly back to 0
            StandaloneSaveStateActionResult nextWrap = controller.SelectNextSlot();
            Assert.True(nextWrap.Succeeded);
            Assert.Equal(0, nextWrap.SlotIndex);
            Assert.Equal(0, controller.ActiveSlot);

            // Advance state and cycle F7 four times to Slot 4, then save
            SubmitIntInputAndStep(engine, 1);
            for (int step = 1; step <= 4; step++)
            {
                Assert.Equal(step, controller.SelectNextSlot().SlotIndex);
            }

            Assert.Equal(4, controller.ActiveSlot);
            Assert.True((await controller.SaveActiveSlotAsync("Slot4_Alpha")).Succeeded);

            // Cycle forward through remaining slots to verify full 10-slot wrap: 4->5->6->7->8->9->0
            int[] expectedForward = [5, 6, 7, 8, 9, 0];
            foreach (int expected in expectedForward)
            {
                Assert.Equal(expected, controller.SelectNextSlot().SlotIndex);
            }

            // Select Slot 4, verify reopening the game remembers Slot 4 via active_slot.txt
            Assert.Equal(4, controller.SelectSlot(4).SlotIndex);
            var reopenedController = new StandaloneSaveStateController(engine, saveRoot);
            Assert.Equal(4, reopenedController.ActiveSlot);

            // Mutate to Beta, load Slot 9 -> initial state; load Slot 4 -> Alpha state
            SubmitIntInputAndStep(engine, 2);
            Assert.Equal("PathBeta", ReadStrVar(engine, "STR", 0));

            Assert.True((await reopenedController.LoadSlotAsync(9)).Succeeded);
            Assert.Equal("Initial", ReadStrVar(engine, "STR", 0));
            Assert.Equal(10L, ReadIntVar(engine, "FLAG", 1));

            Assert.True((await reopenedController.LoadSlotAsync(4)).Succeeded);
            Assert.Equal("PathAlpha", ReadStrVar(engine, "STR", 0));
            Assert.Equal(110L, ReadIntVar(engine, "FLAG", 1));

            // Corrupt active_slot.txt gracefully falls back to slot 0 on reopen
            File.WriteAllText(reopenedController.ActiveSlotFilePath, "999_invalid");
            var fallbackController = new StandaloneSaveStateController(engine, saveRoot);
            Assert.Equal(0, fallbackController.ActiveSlot);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task MultiGameIsolation_TwoHepGamesSharingSaveRoot_KeepSlotsAndActiveSlotIsolated()
    {
        string workDir = CreateTempWorkDir("multi_game_isolation");
        try
        {
            string hepAlpha = PackTestHep(workDir, "GameAlpha", gameCode: 7001, gameTitle: "Chronicle Alpha", InteractiveLoopErb);
            string hepBeta = PackTestHep(workDir, "GameBeta", gameCode: 7002, gameTitle: "Chronicle Beta", InteractiveLoopErb);
            string sharedSaveRoot = Path.Combine(workDir, "shared_saves");

            using var vfsA = new HepArchiveVfs(hepAlpha);
            using HyperaGameHost hostA = LoadGameHost(vfsA, sharedSaveRoot);
            EmueraEngine engineA = hostA.Engine;
            StepUntilWaitingInput(engineA);

            using var vfsB = new HepArchiveVfs(hepBeta);
            using HyperaGameHost hostB = LoadGameHost(vfsB, sharedSaveRoot);
            EmueraEngine engineB = hostB.Engine;
            StepUntilWaitingInput(engineB);

            var controllerA = new StandaloneSaveStateController(engineA, sharedSaveRoot);
            var controllerB = new StandaloneSaveStateController(engineB, sharedSaveRoot);

            Assert.NotEqual(controllerA.GameKey, controllerB.GameKey);
            Assert.NotEqual(controllerA.GameSaveStateDirectory, controllerB.GameSaveStateDirectory);

            // Game A saves Alpha state to Slot 3; Game B saves Beta state to Slot 3 and switches active slot to 7
            controllerA.SelectSlot(3);
            SubmitIntInputAndStep(engineA, 1);
            Assert.True((await controllerA.SaveActiveSlotAsync("GameA_Slot3")).Succeeded);

            controllerB.SelectSlot(3);
            SubmitIntInputAndStep(engineB, 2);
            Assert.True((await controllerB.SaveActiveSlotAsync("GameB_Slot3")).Succeeded);
            controllerB.SelectSlot(7);

            Assert.True(File.Exists(controllerA.GetSlotFilePath(3)));
            Assert.True(File.Exists(controllerB.GetSlotFilePath(3)));
            Assert.NotEqual(controllerA.GetSlotFilePath(3), controllerB.GetSlotFilePath(3));

            // Mutate both games, then load Slot 3 on each -> zero cross-game collision
            SubmitIntInputAndStep(engineA, 3);
            SubmitIntInputAndStep(engineB, 3);
            Assert.Equal("LiveMutated", ReadStrVar(engineA, "STR", 0));
            Assert.Equal("LiveMutated", ReadStrVar(engineB, "STR", 0));

            Assert.True((await controllerA.LoadSlotAsync(3)).Succeeded);
            Assert.Equal("PathAlpha", ReadStrVar(engineA, "STR", 0));
            Assert.Equal(110L, ReadIntVar(engineA, "FLAG", 1));

            Assert.True((await controllerB.LoadSlotAsync(3)).Succeeded);
            Assert.Equal("PathBeta", ReadStrVar(engineB, "STR", 0));
            Assert.Equal(999L, ReadIntVar(engineB, "FLAG", 1));

            // Reopening each game remembers its own independent active slot (3 vs 7)
            var reopenedA = new StandaloneSaveStateController(engineA, sharedSaveRoot);
            var reopenedB = new StandaloneSaveStateController(engineB, sharedSaveRoot);
            Assert.Equal(3, reopenedA.ActiveSlot);
            Assert.Equal(7, reopenedB.ActiveSlot);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task HepScriptChange_ModuleFingerprintMismatch_RejectedCleanlyWithoutMutatingLiveGame()
    {
        string workDir = CreateTempWorkDir("fingerprint_mismatch");
        try
        {
            string saveRoot = Path.Combine(workDir, "saves");
            const long sameGameCode = 8808;
            const string sameGameTitle = "VersionedEraGame";

            // Pack v1 .hep, advance state, and save Slot 0
            string hepV1 = PackTestHep(workDir, "GameV1", sameGameCode, sameGameTitle, InteractiveLoopErb);
            string v1GameKey;
            string v1Fingerprint;
            using (var vfsV1 = new HepArchiveVfs(hepV1))
            using (HyperaGameHost hostV1 = LoadGameHost(vfsV1, saveRoot))
            {
                StepUntilWaitingInput(hostV1.Engine);
                SubmitIntInputAndStep(hostV1.Engine, 1);
                var ctrlV1 = new StandaloneSaveStateController(hostV1.Engine, saveRoot);
                v1GameKey = ctrlV1.GameKey;
                v1Fingerprint = hostV1.Engine.ComputeModuleFingerprint();

                StandaloneSaveStateActionResult saveRes = await ctrlV1.SaveActiveSlotAsync("V1 Save");
                Assert.True(saveRes.Succeeded);
            }

            // Pack v2 .hep with identical GameBase.csv (same GameKey!) but modified ERB script (different ModuleFingerprint!)
            string modifiedErb = InteractiveLoopErb.Replace(
                "PRINTFORML DAY={DAY} FLAG={FLAG:1} STR=%STR:0%",
                "PRINTFORML [v2-patch] DAY={DAY} FLAG={FLAG:1} STR=%STR:0%\nFLAG:2 = FLAG:1 + 5",
                StringComparison.Ordinal);
            string hepV2 = PackTestHep(workDir, "GameV2", sameGameCode, sameGameTitle, modifiedErb);

            using var vfsV2 = new HepArchiveVfs(hepV2);
            using HyperaGameHost hostV2 = LoadGameHost(vfsV2, saveRoot);
            EmueraEngine engineV2 = hostV2.Engine;
            StepUntilWaitingInput(engineV2);
            SubmitIntInputAndStep(engineV2, 3);

            // Clear undo stack so we can strictly assert a rejected load pushes ZERO undo checkpoints
            engineV2.ClearUndoHistory();
            Assert.Equal(42L, ReadIntVar(engineV2, "DAY"));
            Assert.Equal(777L, ReadIntVar(engineV2, "FLAG", 1));
            Assert.Equal("LiveMutated", ReadStrVar(engineV2, "STR", 0));
            Assert.Equal("Chapter Mutated", engineV2.FastVariables!.WindowTitle);
            Assert.Equal(0, engineV2.UndoCount);

            var ctrlV2 = new StandaloneSaveStateController(engineV2, saveRoot);
            Assert.Equal(v1GameKey, ctrlV2.GameKey);
            Assert.NotEqual(v1Fingerprint, engineV2.ComputeModuleFingerprint());

            // F4 load against stale v1 slot_0.hss MUST fail cleanly with ModuleFingerprintMismatch and ZERO mutation
            StandaloneSaveStateActionResult loadRes = await ctrlV2.LoadActiveSlotAsync(pushUndoCheckpoint: true);
            Assert.False(loadRes.Succeeded);
            Assert.Equal(StandaloneSaveStateActionStatus.ModuleFingerprintMismatch, loadRes.Status);
            Assert.Equal(SaveStateRestoreFailureReason.ModuleFingerprintMismatch, loadRes.FailureReason);
            Assert.Contains("fingerprint", loadRes.Message, StringComparison.OrdinalIgnoreCase);

            // Live v2 engine state and undo stack remain completely untouched!
            Assert.Equal(42L, ReadIntVar(engineV2, "DAY"));
            Assert.Equal(777L, ReadIntVar(engineV2, "FLAG", 1));
            Assert.Equal("LiveMutated", ReadStrVar(engineV2, "STR", 0));
            Assert.Equal("Chapter Mutated", engineV2.FastVariables.WindowTitle);
            Assert.Equal(EngineStepStatus.WaitingInput, engineV2.Status);
            Assert.Equal(0, engineV2.UndoCount);
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task EmptyAndCorruptSlots_AndMenuFormatting_HandledCleanlyWithoutCrash()
    {
        string workDir = CreateTempWorkDir("empty_corrupt_format");
        try
        {
            string hepPath = PackTestHep(workDir, "CorruptCheck", gameCode: 5009, gameTitle: "CorruptCheckGame", InteractiveLoopErb);
            string saveRoot = Path.Combine(workDir, "saves");

            using var vfs = new HepArchiveVfs(hepPath);
            using HyperaGameHost host = LoadGameHost(vfs, saveRoot);
            EmueraEngine engine = host.Engine;
            StepUntilWaitingInput(engine);
            SubmitIntInputAndStep(engine, 3);
            engine.ClearUndoHistory();

            var controller = new StandaloneSaveStateController(engine, saveRoot);

            // Empty slot F4
            StandaloneSaveStateActionResult emptyRes = await controller.LoadSlotAsync(2);
            Assert.False(emptyRes.Succeeded);
            Assert.Equal(StandaloneSaveStateActionStatus.SlotEmpty, emptyRes.Status);
            Assert.Equal(777L, ReadIntVar(engine, "FLAG", 1));
            Assert.Equal(0, engine.UndoCount);

            // Corrupt slot_5.hss
            Directory.CreateDirectory(controller.GameSaveStateDirectory);
            File.WriteAllBytes(controller.GetSlotFilePath(5), "NOT_A_VALID_HSS_PAYLOAD"u8.ToArray());

            IReadOnlyList<SaveStateSlotInfo> listed = await controller.ListSlotsAsync();
            Assert.True(listed[5].Exists);
            Assert.True(listed[5].IsCorrupt);
            Assert.Equal("Slot 2 \u2014 (Empty)", StandaloneSaveStateController.FormatSlotMenuText(listed[2]));
            Assert.Equal("Slot 5 \u2014 (Corrupt)", StandaloneSaveStateController.FormatSlotMenuText(listed[5]));

            StandaloneSaveStateActionResult corruptRes = await controller.LoadSlotAsync(5);
            Assert.False(corruptRes.Succeeded);
            Assert.Equal(StandaloneSaveStateActionStatus.CorruptSlot, corruptRes.Status);
            Assert.Equal(777L, ReadIntVar(engine, "FLAG", 1));
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
            Assert.Equal(0, engine.UndoCount);

            // Valid metadata menu label formatting (deterministic UTC timezone)
            var validInfo = new SaveStateSlotInfo(
                SlotIndex: 1,
                Exists: true,
                Metadata: new SaveStateMetadata
                {
                    GameKey = controller.GameKey,
                    GameTitle = "CorruptCheckGame",
                    GameCode = 5009,
                    ModuleFingerprint = engine.ComputeModuleFingerprint(),
                    SavedAtUtc = new DateTimeOffset(2026, 12, 4, 9, 15, 30, TimeSpan.Zero),
                    Summary = "Day 3 @SHOW_SHOP",
                },
                StoredBytes: 4096);
            string formatted = StandaloneSaveStateController.FormatSlotMenuText(validInfo, TimeZoneInfo.Utc);
            Assert.Equal("Slot 1 \u2014 2026-12-04 09:15:30 | Day 3 @SHOW_SHOP", formatted);
            Assert.Equal("Slot 7", StandaloneSaveStateController.FormatSlotBadge(7));
        }
        finally
        {
            SuiteTestProcessHelper.ForceDeleteDirectory(workDir);
        }
    }

    private static string CreateTempWorkDir(string suffix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"hypera_standalone_savestate_{suffix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string PackTestHep(string workDir, string name, long gameCode, string gameTitle, string erbSource)
    {
        string srcDir = Path.Combine(workDir, $"{name}_src");
        Directory.CreateDirectory(Path.Combine(srcDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(srcDir, "ERB"));

        File.WriteAllText(
            Path.Combine(srcDir, "CSV", "GameBase.csv"),
            $"コード,{gameCode}\nバージョン,1000\nタイトル,{gameTitle}\n",
            Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(srcDir, "ERB", "Title.erb"),
            erbSource,
            Encoding.UTF8);

        byte[] prebuiltHeb;
        using (var srcVfs = new PhysicalDirectoryVfs(srcDir))
        {
            var compiler = new ErbProjectCompiler(CompilerOptions.Default);
            CompilationResult compiled = compiler.CompileProject(srcVfs, throwOnError: true);
            prebuiltHeb = BytecodeSerializer.Serialize(compiled.Module);
        }

        string hepPath = Path.Combine(workDir, $"{name}.hep");
        HepPackageWriter.PackDirectoryV2(
            srcDir,
            hepPath,
            options: new HepWriteOptions
            {
                FormatVersion = HepHeaderV2.CurrentVersion,
                UseAutoDictionary = false,
                ZstdCompressionLevel = 1,
            },
            prebuiltBytecode: prebuiltHeb);
        return hepPath;
    }

    private static HyperaGameHost LoadGameHost(IVirtualFileSystem vfs, string saveDirectory) =>
        HyperaGameHost.LoadFromVfs(
            vfs,
            ownsVfs: false,
            options: new HyperaGameLoadOptions
            {
                SaveDirectory = saveDirectory,
                UsePrebuiltBytecode = true,
                AutoStartSystemFlow = true,
                IsDebugMode = false,
            });

    private static void StepUntilWaitingInput(EmueraEngine engine)
    {
        for (int i = 0; i < 64 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }

        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.NotNull(engine.PendingInputRequest);
    }

    private static void SubmitIntInputAndStep(EmueraEngine engine, long value)
    {
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        InputRequest req = engine.PendingInputRequest!;
        engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: value, StringValue: value.ToString()));
        StepUntilWaitingInput(engine);
    }

    private static long ReadIntVar(EmueraEngine engine, string name, int index = 0) =>
        engine.FastVariables!.GetInt(name, index);

    private static string ReadStrVar(EmueraEngine engine, string name, int index = 0) =>
        engine.FastVariables!.GetStr(name, index);
}
