using System.Text;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Platform.Services;
using Hypera.Runtime.Inspection;
using Hypera.Runtime.Replay;
using Hypera.Wasm.Protocol;
using SkiaSharp;
using Xunit;

namespace Hypera.Wasm.Tests;

public sealed class WasmSessionAndProtocolTests
{
    [Fact]
    public void MountHepAndZip_InteractiveClickUndoScrollAndSkip_WorkEndToEnd()
    {
        byte[] hepBytes = WasmTestFixtures.BuildSampleHepV2Bytes();
        byte[] zipBytes = WasmTestFixtures.BuildSampleZipBytes();

        using var registry = new WasmSessionRegistry();

        WasmRuntimeInfoDto infoBefore = registry.GetRuntimeInfo();
        Assert.True(infoBefore.IsSingleThreadedDecode);
        Assert.Equal(0, infoBefore.ActiveSessionCount);

        WasmMountResultDto hepMount = registry.MountHepBytes(hepBytes, new WasmMountOptionsDto(RandomSeed: 100));
        WasmMountResultDto zipMount = registry.MountZipBytes(zipBytes, new WasmMountOptionsDto(RandomSeed: 100));

        Assert.Equal(2, registry.GetRuntimeInfo().ActiveSessionCount);
        Assert.Equal(WasmTestFixtures.SampleGameTitle, hepMount.GameTitle);
        Assert.Equal(WasmTestFixtures.SampleGameTitle, zipMount.GameTitle);
        Assert.Equal("WaitingInput", hepMount.EngineStatus);

        // Capture structured scene and click button [10] via HitTestAndClick
        WasmRenderStateDto state = registry.CaptureRenderState(hepMount.SessionId);
        Assert.NotEmpty(state.VisibleLines);
        FocusableTargetDto? btn10 = state.FocusableTargets.FirstOrDefault(t => t.DisplayValue == "10");
        Assert.NotNull(btn10);

        WasmHitTestResultDto hit = registry.HitTestAndClick(
            hepMount.SessionId,
            btn10!.ActivationX,
            btn10.ActivationY,
            mouseButton: 1,
            submitIfInteractive: true);
        Assert.True(hit.HasButton);
        Assert.True(hit.InputSubmitted);
        Assert.Equal(10L, hit.ButtonIntValue);

        WasmRenderStateDto afterClick = registry.CaptureRenderState(hepMount.SessionId);
        Assert.Contains(afterClick.VisibleLines, l => l.PlainText.Contains("FLAG0=43", StringComparison.Ordinal));
        Assert.True(afterClick.CanUndo);

        // Undo brings FLAG0 back to 42
        WasmStepResultDto undone = registry.Undo(hepMount.SessionId);
        Assert.Equal("WaitingInput", undone.EngineStatus);
        WasmRenderStateDto afterUndo = registry.CaptureRenderState(hepMount.SessionId);
        Assert.Contains(afterUndo.VisibleLines, l => l.PlainText.Contains("FLAG0=42", StringComparison.Ordinal));

        // Direct integer input + scroll + message skip toggle
        WasmStepResultDto stepped = registry.SubmitInput(hepMount.SessionId, new WasmSubmitInputRequestDto(IntValue: 10));
        Assert.Equal("WaitingInput", stepped.EngineStatus);
        registry.Scroll(hepMount.SessionId, deltaLines: 2);
        registry.SetScrollOffset(hepMount.SessionId, 0);
        registry.SetMessageSkip(hepMount.SessionId, enabled: true);
        registry.SetMessageSkip(hepMount.SessionId, enabled: false);

        Assert.True(registry.CloseSession(hepMount.SessionId));
        Assert.True(registry.CloseSession(zipMount.SessionId));
        Assert.False(registry.CloseSession(zipMount.SessionId));
        Assert.Equal(0, registry.GetRuntimeInfo().ActiveSessionCount);
    }

    [Fact]
    public void RenderingAssetsAndAudio_ProduceValidPngRgbaSpritesAndAudioSnapshots()
    {
        byte[] hepBytes = WasmTestFixtures.BuildSampleHepV2Bytes();
        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepBytes(hepBytes);

        // Dynamic graphics g:1
        (WasmAssetMetaDto gMeta, byte[] gPng) = registry.ReadAsset(mounted.SessionId, "g:1");
        Assert.True(gMeta.Found);
        Assert.True(gMeta.IsDynamic);
        Assert.Equal(32, gMeta.Width);
        Assert.Equal(32, gMeta.Height);
        Assert.Equal("image/png", gMeta.MimeType);
        using (SKBitmap? decodedG = SKBitmap.Decode(gPng))
        {
            Assert.NotNull(decodedG);
            Assert.Equal(32, decodedG!.Width);
            Assert.Equal(new SKColor(0x33, 0x66, 0x99, 0xFF), decodedG.GetPixel(4, 4));
        }

        // Static sprite + VFS asset
        (WasmAssetMetaDto sprMeta, byte[] sprPng) = registry.ReadAsset(mounted.SessionId, "sprite:TEST_SPRITE");
        Assert.True(sprMeta.Found);
        Assert.Equal(16, sprMeta.Width);
        Assert.Equal(16, sprMeta.Height);
        using (SKBitmap? decodedSpr = SKBitmap.Decode(sprPng))
        {
            Assert.NotNull(decodedSpr);
            Assert.Equal(new SKColor(0xE0, 0x40, 0x80, 0xFF), decodedSpr!.GetPixel(2, 2));
        }

        (WasmAssetMetaDto missingMeta, byte[] missingBytes) = registry.ReadAsset(mounted.SessionId, "vfs:does_not_exist.png");
        Assert.False(missingMeta.Found);
        Assert.Empty(missingBytes);

        // RenderFramePng & RenderFrameRgba
        byte[] framePng = registry.RenderFramePng(mounted.SessionId, physicalWidth: 640, physicalHeight: 360);
        Assert.True(framePng.Length > 100);
        using (SKBitmap? decodedFrame = SKBitmap.Decode(framePng))
        {
            Assert.NotNull(decodedFrame);
            Assert.Equal(640, decodedFrame!.Width);
            Assert.Equal(360, decodedFrame.Height);
        }

        (WasmFrameRgbaMetaDto rgbaMeta, byte[] rgbaPixels) = registry.RenderFrameRgba(mounted.SessionId, physicalWidth: 320, physicalHeight: 200);
        Assert.Equal(320, rgbaMeta.Width);
        Assert.Equal(200, rgbaMeta.Height);
        Assert.Equal(320 * 200 * 4, rgbaMeta.ByteLength);
        Assert.Equal(rgbaMeta.ByteLength, rgbaPixels.Length);
        // Verify rendered frame has opaque pixels (not all zeroes)
        Assert.Contains(rgbaPixels, b => b != 0);

        // Trigger BGM + SE (option 30) and verify WebAudioTracker state & incremental cursor
        registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 30));
        WasmRenderStateDto audioState = registry.CaptureRenderState(mounted.SessionId, afterAudioEventSequence: 0);
        Assert.True(audioState.Audio.Bgm.IsPlaying);
        Assert.False(string.IsNullOrWhiteSpace(audioState.Audio.Bgm.VirtualPath));
        Assert.NotEmpty(audioState.Audio.RecentEvents);

        (WasmAssetMetaDto bgmMeta, byte[] bgmBytes) = registry.ReadAsset(mounted.SessionId, audioState.Audio.Bgm.VirtualPath!);
        Assert.True(bgmMeta.Found);
        Assert.Equal("audio/ogg", bgmMeta.MimeType);
        Assert.Equal("OggS_SYNTHETIC_BGM_PAYLOAD", Encoding.ASCII.GetString(bgmBytes));

        // Subsequent poll using latestSequenceId returns no duplicate events
        WasmRenderStateDto nextAudioState = registry.CaptureRenderState(
            mounted.SessionId,
            afterAudioEventSequence: audioState.Audio.LatestSequenceId);
        Assert.Empty(nextAudioState.Audio.RecentEvents);

        // Full render state (including WebAudioStateSnapshot + AudioContainerFormat enum) serializes via source-gen context
        string stateJson = WasmSessionRegistry.Serialize(audioState);
        Assert.Contains("\"bgm\":", stateJson, StringComparison.Ordinal);
        Assert.Contains("\"recentEvents\":", stateJson, StringComparison.Ordinal);
        Assert.Contains("\"PlayBgm\"", stateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveStorageDirtySync_AndHssSaveStateRoundTrip_WorkCleanly()
    {
        byte[] hepBytes = WasmTestFixtures.BuildSampleHepV2Bytes();
        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepBytes(hepBytes);

        // SeedSaveFile hydrates without marking dirty
        byte[] preExisting = Encoding.UTF8.GetBytes("seeded_data");
        registry.SeedSaveFile(mounted.SessionId, "sav/seeded.txt", preExisting);
        Assert.Empty(registry.DrainDirtySaveChangesMetadata(mounted.SessionId));
        Assert.Equal(preExisting, registry.ReadSaveFile(mounted.SessionId, "sav/seeded.txt"));

        // Game SAVETEXT (option 20) writes note.txt and marks dirty
        registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 20));
        IReadOnlyList<WasmDirtySaveChangeDto> dirty = registry.DrainDirtySaveChangesMetadata(mounted.SessionId);
        Assert.Contains(dirty, d => d.RelativePath.EndsWith("note.txt", StringComparison.OrdinalIgnoreCase) && !d.Deleted && d.ByteLength > 0);
        Assert.Empty(registry.DrainDirtySaveChangesMetadata(mounted.SessionId));

        // Manual write & delete tracking
        registry.WriteSaveFile(mounted.SessionId, "sav/manual.bin", [1, 2, 3, 4]);
        Assert.Contains(registry.ListSaveFiles(mounted.SessionId), f => f.RelativePath == "sav/manual.bin" && f.ByteSize == 4);
        Assert.Single(registry.DrainDirtySaveChangesMetadata(mounted.SessionId));

        Assert.True(registry.DeleteSaveFile(mounted.SessionId, "sav/manual.bin"));
        IReadOnlyList<WasmDirtySaveChangeDto> deleteDelta = registry.DrainDirtySaveChangesMetadata(mounted.SessionId);
        Assert.Single(deleteDelta);
        Assert.True(deleteDelta[0].Deleted);
        Assert.Null(registry.ReadSaveFile(mounted.SessionId, "sav/manual.bin"));

        // .hss Save State export -> mutate -> import restores FLAG:0
        (WasmSaveStateExportMetaDto ssMeta, byte[] hssBytes) = registry.ExportSaveState(mounted.SessionId, "Before increments");
        Assert.True(hssBytes.Length > 32);
        Assert.Equal("Before increments", ssMeta.Summary);
        Assert.Equal(mounted.GameKey, ssMeta.GameKey);

        registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 10));
        registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 10));
        WasmRenderStateDto mutatedState = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(mutatedState.VisibleLines, l => l.PlainText.Contains("FLAG0=44", StringComparison.Ordinal));

        WasmSaveStateImportResultDto imported = registry.ImportSaveState(mounted.SessionId, hssBytes, pushUndo: true);
        Assert.True(imported.Succeeded);
        WasmRenderStateDto restoredState = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(restoredState.VisibleLines, l => l.PlainText.Contains("FLAG0=42", StringComparison.Ordinal));

        WasmSaveStateImportResultDto badImport = registry.ImportSaveState(mounted.SessionId, [1, 2, 3], pushUndo: true);
        Assert.False(badImport.Succeeded);
    }

    [Fact]
    public void ReplayRecordPlaySeekAndMinimalRepro_WorkDeterministically()
    {
        byte[] hepBytes = WasmTestFixtures.BuildSampleHepV2Bytes();
        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepBytes(hepBytes, new WasmMountOptionsDto(RandomSeed: 777));

        ReplayLiveSnapshot recStatus = registry.StartReplayRecording(mounted.SessionId, keyframeInterval: 1);
        Assert.Equal(ReplayMode.Recording, recStatus.Mode);

        registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 10));
        registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 10));

        (WasmReplayExportMetaDto? recMeta, byte[] hrpBytes) = registry.StopReplayRecording(mounted.SessionId, saveTape: true);
        Assert.NotNull(recMeta);
        Assert.True(hrpBytes.Length > 32);
        Assert.Equal(2, recMeta!.InputEventCount);

        WasmReplayActionResultDto playStart = registry.StartReplayPlayback(mounted.SessionId, hrpBytes);
        Assert.True(playStart.Succeeded);
        Assert.Equal(ReplayMode.Playing, playStart.Status.Mode);

        WasmReplayActionResultDto step1 = registry.StepReplay(mounted.SessionId, steps: 1);
        Assert.True(step1.Succeeded);
        Assert.Equal(1, step1.Status.CurrentInputIndex);

        WasmReplayActionResultDto seekEnd = registry.SeekReplay(mounted.SessionId, targetInputIndex: 2);
        Assert.True(seekEnd.Succeeded);
        Assert.True(seekEnd.IsCompleted);

        WasmReplayActionResultDto stopPlay = registry.StopReplayPlayback(mounted.SessionId);
        Assert.True(stopPlay.Succeeded);
        Assert.Equal(ReplayMode.Idle, stopPlay.Status.Mode);

        // Minimal repro export after fault auto-rollback (option 99 throws)
        WasmStepResultDto faultStep = registry.SubmitInput(mounted.SessionId, new WasmSubmitInputRequestDto(IntValue: 99));
        Assert.True(faultStep.AutoRolledBackOnFault);
        Assert.Contains("Intentional WASM Test Fault", faultStep.FaultMessage ?? string.Empty, StringComparison.Ordinal);

        (WasmReplayExportMetaDto reproMeta, byte[] reproBytes) = registry.ExportMinimalRepro(mounted.SessionId, maxTrailingInputs: 10);
        Assert.True(reproMeta.IsMinimalRepro);
        Assert.True(reproBytes.Length > 32);
    }

    [Fact]
    public void DevToolsInspectorScannerSideConsoleAndOsk_WorkAsExpected()
    {
        byte[] hepBytes = WasmTestFixtures.BuildSampleHepV2Bytes();
        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepBytes(hepBytes);

        // Characters & variables
        IReadOnlyList<CharacterRosterEntry> chars = registry.GetCharacters(mounted.SessionId);
        Assert.Single(chars);
        Assert.Equal("TestHero", chars[0].Name);

        IReadOnlyList<VariableSummaryEntry> vars = registry.ListVariables(
            mounted.SessionId,
            new WasmListVariablesRequestDto(ScopeFilter: VariableInspectorScope.Global, Search: "MONEY"));
        Assert.Contains(vars, v => v.Name.Equals("MONEY", StringComparison.OrdinalIgnoreCase));

        VariableElementsPage? flagPage = registry.InspectVariable(
            mounted.SessionId,
            new WasmInspectVariableRequestDto("FLAG", VariableInspectorScope.Global, NonDefaultOnly: true));
        Assert.NotNull(flagPage);
        Assert.Contains(flagPage!.Entries, e => e.IntValue == 42L);

        // Live mutation
        VariableMutationResult setRes = registry.SetVariable(
            mounted.SessionId,
            new WasmSetVariableRequestDto(VariableInspectorScope.Global, "FLAG", [0], "777"));
        Assert.True(setRes.Success);
        Assert.Equal("42", setRes.PreviousValue);
        Assert.Equal("777", setRes.NewValue);

        // Scanner: FirstScan 777 -> mutate to 888 -> NextScan Increased
        VariableScanResult scan1 = registry.ScanVariables(
            mounted.SessionId,
            new WasmScanVariablesRequestDto(
                SessionVariableScanAction.FirstScan,
                new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 777)));
        Assert.Contains(scan1.Candidates, c => c.VariableName == "FLAG" && c.CurrentIntValue == 777);

        registry.SetVariable(
            mounted.SessionId,
            new WasmSetVariableRequestDto(VariableInspectorScope.Global, "FLAG", [0], "888"));

        VariableScanResult scan2 = registry.ScanVariables(
            mounted.SessionId,
            new WasmScanVariablesRequestDto(
                SessionVariableScanAction.NextScan,
                new VariableScanQuery(VariableScanMode.Increased)));
        Assert.Contains(scan2.Candidates, c => c.VariableName == "FLAG" && c.CurrentIntValue == 888);

        VariableScanResult resetScan = registry.ScanVariables(
            mounted.SessionId,
            new WasmScanVariablesRequestDto(SessionVariableScanAction.Reset));
        Assert.Equal(0, resetScan.TotalMatches);

        // Side Console expression & block
        WasmSideConsoleResultDto exprRes = registry.ExecuteSideConsole(mounted.SessionId, "FLAG:0 + 12");
        Assert.True(exprRes.Succeeded);
        Assert.Equal(900L, exprRes.ResultInt);

        // OSK Candidate Engine (Chinese Pinyin & Japanese Kana)
        WasmOskCandidatePageDto zh = registry.QueryOskCandidates("zh", "ni", page: 0, pageSize: 10);
        Assert.True(zh.TotalCount > 0);
        Assert.Contains("你", zh.Candidates);
        registry.RecordOskSelection("zh", "ni", "你");

        WasmOskCandidatePageDto ja = registry.QueryOskCandidates("ja", "さくら", page: 0, pageSize: 10);
        Assert.True(ja.TotalCount > 0);
        Assert.Contains("桜", ja.Candidates);
    }

    [Fact]
    public void LazyOskDictionaryInjection_WorksWhenEmbeddedResourcesStripped()
    {
        var strippedEngine = new EmbeddedOskCandidateEngine(resourceAssembly: typeof(WasmSessionAndProtocolTests).Assembly);
        using var registry = new WasmSessionRegistry(strippedEngine);

        Assert.False(registry.HasOskDictionary("zh"));
        Assert.False(registry.HasOskDictionary("ja"));
        Assert.Equal(0, registry.QueryOskCandidates("zh", "ni").TotalCount);

        using var zhMs = new MemoryStream();
        HimeDictionaryCodec.Write(zhMs, OskLanguage.ChinesePinyin, [new("ni", ["你", "拟"])]);
        using var jaMs = new MemoryStream();
        HimeDictionaryCodec.Write(jaMs, OskLanguage.JapaneseKana, [new("さくら", ["桜", "佐倉"])]);

        Assert.False(registry.LoadOskDictionary("zh", jaMs.ToArray()));
        Assert.True(registry.LoadOskDictionary("zh", zhMs.ToArray()));
        Assert.True(registry.HasOskDictionary("zh"));
        Assert.Contains("你", registry.QueryOskCandidates("zh", "ni").Candidates);

        Assert.True(registry.LoadOskDictionary("ja", jaMs.ToArray()));
        Assert.True(registry.HasOskDictionary("ja"));
        Assert.Contains("桜", registry.QueryOskCandidates("ja", "さくら").Candidates);
    }

    [Fact]
    public void BinaryEnvelopeAndSourceGenJson_RoundTripAndRejectMalformedBuffers()
    {
        var meta = new WasmFrameRgbaMetaDto(Width: 128, Height: 64, ByteLength: 16);
        byte[] payload = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

        byte[] packed = WasmBinaryEnvelope.Pack(meta, payload);
        (WasmFrameRgbaMetaDto? unpackedMeta, byte[] unpackedPayload) = WasmBinaryEnvelope.Unpack<WasmFrameRgbaMetaDto>(packed);

        Assert.Equal(meta, unpackedMeta);
        Assert.Equal(payload, unpackedPayload);

        // Null metadata + empty payload
        byte[] nullPacked = WasmBinaryEnvelope.Pack<WasmFrameRgbaMetaDto>(null, []);
        (WasmFrameRgbaMetaDto? nullMeta, byte[] emptyPayload) = WasmBinaryEnvelope.Unpack<WasmFrameRgbaMetaDto>(nullPacked);
        Assert.Null(nullMeta);
        Assert.Empty(emptyPayload);

        // Truncated or oversized header length throws InvalidDataException
        Assert.Throws<InvalidDataException>(() => WasmBinaryEnvelope.Unpack<WasmFrameRgbaMetaDto>([1, 2]));
        Assert.Throws<InvalidDataException>(() => WasmBinaryEnvelope.Unpack<WasmFrameRgbaMetaDto>([0xFF, 0x00, 0x00, 0x00, 0x41]));

        // Source-generated JSON uses camelCase
        string json = WasmSessionRegistry.Serialize(meta);
        Assert.Contains("\"width\":128", json, StringComparison.Ordinal);
        Assert.Contains("\"height\":64", json, StringComparison.Ordinal);
        WasmFrameRgbaMetaDto? parsed = WasmSessionRegistry.Deserialize<WasmFrameRgbaMetaDto>(json);
        Assert.Equal(meta, parsed);
    }

    [Fact]
    public void V6EffectsAndHostEnvironment_PropagateThroughRenderStateAudioAndSkiaFrame()
    {
        byte[] spritePng = WasmTestFixtures.CreateSyntheticPng(16, 16, new SKColor(0x20, 0x80, 0xE0, 0xFF));
        byte[] fakeOgg = Encoding.ASCII.GetBytes("OggS_SYNTHETIC_BGM_PAYLOAD");
        const string erb =
            """
            @SYSTEM_TITLE
            SETBGIMAGE BG_TEST, 10
            HPR_LAYER_TRANSFORM 10, 12, -8, 150, 45, 180
            HPR_TEXT_OUTLINE 0xFF0000, 2
            HPR_TEXT_BGCOLOR 0x00FF00, 128
            PRINTL EFFECT_TEXT_LINE
            HPR_OVERLAY 0x112233, 200, 400
            PLAYBGM "bgm_test.ogg"
            HPR_AUDIO_FADE 0, 25, 300
            PRINTFORML ENV=%HPR_ENV_HOST% BGM_PLAYING={HPR_AUDIO_STATE(0)}
            INPUT
            """;

        using var ms = new MemoryStream();
        Hypera.VirtualFs.HepPackageWriter.PackEntriesV2(
            [
                ("CSV/GameBase.csv", Encoding.UTF8.GetBytes("コード,775502\nバージョン,1000\nタイトル,V6 Effects WASM\n")),
                ("resources/bg.png", spritePng),
                ("resources/sprites.csv", Encoding.UTF8.GetBytes("BG_TEST,bg.png,0,0,16,16\n")),
                ("sound/bgm_test.ogg", fakeOgg),
                ("ERB/SYSTEM.ERB", Encoding.UTF8.GetBytes(erb)),
            ],
            ms);

        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepBytes(ms.ToArray(), new WasmMountOptionsDto(RandomSeed: 42));
        Assert.Equal("WaitingInput", mounted.EngineStatus);

        WasmRenderStateDto state = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(state.VisibleLines, l => l.PlainText.Contains("ENV=browser BGM_PLAYING=1", StringComparison.Ordinal));

        WasmTextPartDto effectPart = Assert.Single(
            state.VisibleLines.SelectMany(static l => l.Parts),
            static p => p.Text == "EFFECT_TEXT_LINE");
        Assert.Equal(0xFF0000FFu, effectPart.OutlineColorRgba);
        Assert.Equal(2, effectPart.OutlineWidth);
        Assert.Equal(0x00FF0080u, effectPart.BackgroundRgba);

        Assert.NotNull(state.BackgroundImages);
        WasmBackgroundImageDto bg = Assert.Single(state.BackgroundImages!);
        Assert.Equal("BG_TEST", bg.SpriteName);
        Assert.Equal(10, bg.Depth);
        Assert.Equal(12, bg.OffsetX);
        Assert.Equal(-8, bg.OffsetY);
        Assert.Equal(150, bg.ScalePercent);
        Assert.Equal(45, bg.RotationDegrees);
        Assert.Equal((byte)180, bg.TransformOpacity);

        Assert.NotNull(state.Overlay);
        Assert.Equal(0x112233C8u, state.Overlay!.ToRgba);
        Assert.Equal(400, state.Overlay.DurationMs);

        // Evaluating past the end of the fade settles to exact target RGBA and stops active transition.
        WasmRenderStateDto settled = registry.CaptureRenderState(
            mounted.SessionId,
            elapsedAnimationMs: state.Overlay.StartMs + state.Overlay.DurationMs + 10);
        Assert.NotNull(settled.Overlay);
        Assert.Equal(0x112233C8u, settled.Overlay!.CurrentRgba);
        Assert.False(settled.Overlay.IsActive);
        Assert.False(settled.HasActiveTransition);

        // HPR_AUDIO_FADE preserves durationMs on WebAudioEvent.
        Assert.Contains(
            state.Audio.RecentEvents,
            static ev => ev.Kind == WebAudioEventKind.SetBgmVolume && ev.Volume == 25 && ev.DurationMs == 300);

        // Source-generated JSON round-trip preserves all v6 fields.
        string json = WasmSessionRegistry.Serialize(settled);
        WasmRenderStateDto? roundTripped = WasmSessionRegistry.Deserialize<WasmRenderStateDto>(json);
        Assert.NotNull(roundTripped);
        Assert.Equal(0x112233C8u, roundTripped!.Overlay?.CurrentRgba);
        Assert.Equal(150, roundTripped.BackgroundImages?[0].ScalePercent);

        // Skia RGBA rasterization succeeds cleanly with transform + overlay active.
        (WasmFrameRgbaMetaDto meta, byte[] pixels) = registry.RenderFrameRgba(
            mounted.SessionId,
            physicalWidth: 160,
            physicalHeight: 90,
            elapsedAnimationMs: state.Overlay.StartMs + state.Overlay.DurationMs + 10);
        Assert.Equal(160, meta.Width);
        Assert.Equal(90, meta.Height);
        Assert.Equal(160 * 90 * 4, pixels.Length);
    }

    [Fact]
    public void MouseParity_Wasm_HoverSync_MultiButtonExtended_AndStandardLeftOnly_WorkEndToEnd()
    {
        const string erb = """
            @SYSTEM_TITLE
            PRINTBUTTON "[77] WasmTarget", 77
            PRINTL
            INPUTMOUSEKEY
            PRINTFORML WIMK R0={RESULT:0} R1={RESULT:1} MY={MOUSEY()} MB=%MOUSEB()%
            TINPUT 5000, 99, 0, "", 1
            PRINTFORML WMEXT R0={RESULT:0} R1={RESULT:1}
            PRINTBUTTON "[77] WasmTarget", 77
            PRINTL
            INPUT
            PRINTFORML WSTD R0={RESULT:0}
            INPUT
            """;

        using var ms = new MemoryStream();
        Hypera.VirtualFs.HepPackageWriter.PackEntriesV2(
            [
                ("CSV/GameBase.csv", Encoding.UTF8.GetBytes("コード,775503\nバージョン,1000\nタイトル,Mouse Parity WASM\n")),
                ("ERB/SYSTEM.ERB", Encoding.UTF8.GetBytes(erb)),
            ],
            ms);

        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepBytes(ms.ToArray(), new WasmMountOptionsDto(RandomSeed: 42));
        Assert.Equal("WaitingInput", mounted.EngineStatus);

        WasmRenderStateDto initial = registry.CaptureRenderState(mounted.SessionId);
        FocusableTargetDto btn77 = Assert.Single(initial.FocusableTargets, t => t.DisplayValue == "77");

        // Hover updates engine MouseX/MouseY/MOUSEB().
        registry.UpdatePointerHover(mounted.SessionId, btn77.ActivationX, btn77.ActivationY, isInsideViewport: true);

        // Right-click during INPUTMOUSEKEY -> RESULT:1 == 0x200000, bottom-origin MOUSEY() < 0, MOUSEB() == "77".
        WasmHitTestResultDto imkHit = registry.HitTestAndClick(
            mounted.SessionId,
            btn77.ActivationX,
            btn77.ActivationY,
            mouseButton: Hypera.Runtime.InputHitTestSlots.MouseButtonRight,
            submitIfInteractive: true);
        Assert.True(imkHit.InputSubmitted);

        WasmRenderStateDto afterImk = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(
            afterImk.VisibleLines,
            l => l.PlainText.Contains($"WIMK R0=1 R1={Hypera.Runtime.InputHitTestSlots.MouseButtonRight}", StringComparison.Ordinal)
                && l.PlainText.Contains("MY=-", StringComparison.Ordinal)
                && l.PlainText.Contains("MB=77", StringComparison.Ordinal));

        // XButton1 is NOT accepted on MouseExtended TINPUT (EM+EE only accepts Left/Right/Middle).
        WasmHitTestResultDto mextX1 = registry.HitTestAndClick(
            mounted.SessionId,
            700f,
            500f,
            mouseButton: Hypera.Runtime.InputHitTestSlots.MouseButtonX1,
            submitIfInteractive: true);
        Assert.False(mextX1.InputSubmitted);

        // Middle-click on empty canvas during MouseExtended TINPUT -> accepted with RESULT:1 == 3.
        WasmHitTestResultDto mextHit = registry.HitTestAndClick(
            mounted.SessionId,
            700f,
            500f,
            mouseButton: Hypera.Runtime.InputHitTestSlots.MouseButtonMiddle,
            submitIfInteractive: true);
        Assert.True(mextHit.InputSubmitted);

        WasmRenderStateDto afterMext = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(
            afterMext.VisibleLines,
            l => l.PlainText.Contains("WMEXT R0=99 R1=3", StringComparison.Ordinal));

        // Standard INPUT: right-click on button must NOT submit; left-click submits 77.
        FocusableTargetDto btn77Now = Assert.Single(afterMext.FocusableTargets, t => t.DisplayValue == "77");
        WasmHitTestResultDto stdRight = registry.HitTestAndClick(
            mounted.SessionId,
            btn77Now.ActivationX,
            btn77Now.ActivationY,
            mouseButton: Hypera.Runtime.InputHitTestSlots.MouseButtonRight,
            submitIfInteractive: true);
        Assert.False(stdRight.InputSubmitted);

        WasmHitTestResultDto stdLeft = registry.HitTestAndClick(
            mounted.SessionId,
            btn77Now.ActivationX,
            btn77Now.ActivationY,
            mouseButton: Hypera.Runtime.InputHitTestSlots.MouseButtonLeft,
            submitIfInteractive: true);
        Assert.True(stdLeft.InputSubmitted);

        WasmRenderStateDto afterStd = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(
            afterStd.VisibleLines,
            l => l.PlainText.Contains("WSTD R0=77", StringComparison.Ordinal));
    }

    [Fact]
    public void WasmSession_NonSkippableTimedWait_IgnoresClickAndAdvancesOnTimeout()
    {
        const string erb = """
            @SYSTEM_TITLE
            PRINTL BEFORE_WASM_TWAIT
            TWAIT 5000, 1
            PRINTL AFTER_WASM_TWAIT
            QUIT
            """;

        using var ms = new MemoryStream();
        Hypera.VirtualFs.HepPackageWriter.PackEntriesV2(
            [
                ("CSV/GameBase.csv", Encoding.UTF8.GetBytes("コード,775504\nバージョン,1000\nタイトル,NonSkippable TWAIT WASM\n")),
                ("ERB/SYSTEM.ERB", Encoding.UTF8.GetBytes(erb)),
            ],
            ms);

        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepBytes(ms.ToArray(), new WasmMountOptionsDto(RandomSeed: 42));
        Assert.Equal("WaitingInput", mounted.EngineStatus);

        WasmRenderStateDto initial = registry.CaptureRenderState(mounted.SessionId);
        Assert.Equal("WaitingInput", initial.EngineStatus);
        Assert.Equal("TimedWait", initial.PendingInput?.Kind);
        Assert.False(initial.PendingInput?.CanSkipWithMessageSkip);

        WasmHitTestResultDto hit = registry.HitTestAndClick(
            mounted.SessionId,
            100f,
            100f,
            mouseButton: Hypera.Runtime.InputHitTestSlots.MouseButtonLeft,
            submitIfInteractive: true);
        Assert.False(hit.InputSubmitted);

        WasmRenderStateDto afterClick = registry.CaptureRenderState(mounted.SessionId);
        Assert.Equal("WaitingInput", afterClick.EngineStatus);
        Assert.Equal(initial.PendingInput?.GenerationId, afterClick.PendingInput?.GenerationId);

        WasmStepResultDto afterTimeout = registry.SubmitInput(
            mounted.SessionId,
            new WasmSubmitInputRequestDto(IsTimeout: true));
        Assert.Equal("Completed", afterTimeout.EngineStatus);

        WasmRenderStateDto finalState = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(
            finalState.VisibleLines,
            l => l.PlainText.Contains("AFTER_WASM_TWAIT", StringComparison.Ordinal));
    }
}
