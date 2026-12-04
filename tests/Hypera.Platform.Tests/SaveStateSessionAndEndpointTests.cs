using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Hypera.Persistence;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Rendering;
using Hypera.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class SaveStateSessionAndEndpointTests
{
    private const string CounterGameErbV1 =
        """
        @SYSTEM_TITLE
        LOCAL:0 = 1
        FLAG:10 = 100
        $LOOP
        PRINTFORML TURN={LOCAL:0} FLAG10={FLAG:10}
        INPUT
        IF RESULT == 999
            PRINTL GAME_DONE
            QUIT
        ENDIF
        LOCAL:0 += 1
        FLAG:10 += RESULT
        GOTO LOOP
        """;

    private const string CounterGameErbV2 =
        """
        @SYSTEM_TITLE
        LOCAL:0 = 1
        FLAG:10 = 200
        $LOOP
        PRINTFORML V2_TURN={LOCAL:0} FLAG10={FLAG:10}
        INPUT
        IF RESULT == 999
            PRINTL V2_DONE
            QUIT
        ENDIF
        LOCAL:0 += 2
        FLAG:10 += RESULT
        GOTO LOOP
        """;

    private const string FaultableGameErb =
        """
        @SYSTEM_TITLE
        LOCAL:0 = 1
        $LOOP
        PRINTFORML SAFE_TURN={LOCAL:0}
        INPUT
        IF RESULT == 666
            WHILE 1
                LOCAL:1 += 1
            WEND
        ENDIF
        LOCAL:0 += 1
        GOTO LOOP
        """;

    [Fact]
    public async Task RuntimeSessionManager_SaveState_RoundTrip_PreLoadUndo_AndFrameSignal_WorkEndToEnd()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(
            configure: opts => opts.MaxUndoSteps = 4);

        AppUser admin = (await ws.Auth.RegisterAsync("ss_admin", "AdminPass1!")).User!;
        AppUser player = (await ws.Auth.RegisterAsync("ss_player", "PlayerPass1!")).User!;
        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "SaveStateSessionGame");

        using MemoryStream gameZip = CreateCounterGameZip("SaveStateGame", 1001, CounterGameErbV1);
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "ja", gameZip);

        RuntimeSessionSnapshot startSnap = await ws.Sessions.StartSessionAsync(player.Id, app.Id);
        Guid sessionId = startSnap.Summary.SessionId;
        Assert.Contains("TURN=1 FLAG10=100", ExtractConsoleText(startSnap));

        using ISessionFrameSubscription frameSub = ws.Sessions.SubscribeSessionFrames(sessionId, player.Id);

        // Export save state at Turn 1 (FLAG10=100)
        RuntimeSaveStateExport exported = await ws.Sessions.ExportSaveStateAsync(
            sessionId,
            player.Id,
            summary: "Turn 1 Checkpoint");

        Assert.NotEmpty(exported.HssBytes);
        Assert.False(string.IsNullOrWhiteSpace(exported.GameKey));
        Assert.Equal(exported.GameKey, exported.Metadata.GameKey);
        Assert.Equal("Turn 1 Checkpoint", exported.Metadata.Summary);
        Assert.Equal(SaveStateMetadata.CurrentFormatVersion, exported.Metadata.FormatVersion);
        Assert.True(exported.Metadata.UncompressedPayloadBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(exported.Metadata.ModuleFingerprint));

        // Advance two turns: +42 -> Turn 2 (142), +8 -> Turn 3 (150)
        RuntimeSessionSnapshot turn2 = await ws.Sessions.SubmitInputAsync(
            sessionId,
            player.Id,
            new InputResponse(startSnap.Display.PendingInput!.GenerationId, IntValue: 42));
        Assert.Contains("TURN=2 FLAG10=142", ExtractConsoleText(turn2));

        RuntimeSessionSnapshot turn3 = await ws.Sessions.SubmitInputAsync(
            sessionId,
            player.Id,
            new InputResponse(turn2.Display.PendingInput!.GenerationId, IntValue: 8));
        Assert.Contains("TURN=3 FLAG10=150", ExtractConsoleText(turn3));
        long seqBeforeImport = turn3.Display.FrameSequence;

        // Drain earlier frame signals so we observe the import signal cleanly
        while (frameSub.Frames.TryRead(out _))
        {
        }

        // Import Turn 1 save state with pushUndo: true
        RuntimeSaveStateImportResult importResult = await ws.Sessions.ImportSaveStateAsync(
            sessionId,
            player.Id,
            exported.HssBytes,
            pushUndo: true);

        Assert.True(importResult.Succeeded, importResult.ErrorMessage);
        Assert.Equal(SaveStateRestoreFailureReason.None, importResult.FailureReason);
        Assert.Null(importResult.ErrorMessage);
        Assert.NotNull(importResult.Snapshot);
        Assert.True(importResult.Snapshot!.Display.FrameSequence > seqBeforeImport);
        Assert.True(importResult.Snapshot.Summary.CanUndo);
        Assert.True(importResult.Snapshot.Summary.UndoCount >= 1);

        string restoredText = ExtractConsoleText(importResult.Snapshot);
        Assert.Contains("TURN=1 FLAG10=100", restoredText);
        Assert.DoesNotContain("TURN=3 FLAG10=150", restoredText);

        // Subscriber must have received a RedrawFlush signal matching the new FrameSequence
        Assert.True(frameSub.Frames.TryRead(out SessionFrameSignal? importSignal));
        Assert.Equal(importResult.Snapshot.Display.FrameSequence, importSignal!.FrameSequence);
        Assert.Equal(DisplayFrameReason.RedrawFlush, importSignal.Reason);

        // Pre-load Undo reverts the accidental Load State back to Turn 3 (FLAG10=150)
        RuntimeSessionSnapshot undone = await ws.Sessions.UndoSessionAsync(sessionId, player.Id);
        Assert.Contains("TURN=3 FLAG10=150", ExtractConsoleText(undone));

        // Continue executing from undone Turn 3 -> +7 yields Turn 4 (157)
        RuntimeSessionSnapshot turn4 = await ws.Sessions.SubmitInputAsync(
            sessionId,
            player.Id,
            new InputResponse(undone.Display.PendingInput!.GenerationId, IntValue: 7));
        Assert.Contains("TURN=4 FLAG10=157", ExtractConsoleText(turn4));

        // Re-import Turn 1 with pushUndo: false and continue from Turn 1 -> +5 yields Turn 2 (105)
        int undoCountBeforeNoPush = turn4.Summary.UndoCount;
        RuntimeSaveStateImportResult noUndoImport = await ws.Sessions.ImportSaveStateAsync(
            sessionId,
            player.Id,
            exported.HssBytes,
            pushUndo: false);
        Assert.True(noUndoImport.Succeeded);
        Assert.Equal(undoCountBeforeNoPush, noUndoImport.Snapshot!.Summary.UndoCount);

        RuntimeSessionSnapshot resumedFromTurn1 = await ws.Sessions.SubmitInputAsync(
            sessionId,
            player.Id,
            new InputResponse(noUndoImport.Snapshot.Display.PendingInput!.GenerationId, IntValue: 5));
        Assert.Contains("TURN=2 FLAG10=105", ExtractConsoleText(resumedFromTurn1));
    }

    [Fact]
    public async Task RuntimeSessionManager_SaveState_RejectsFingerprintMismatch_CorruptData_AndCrossUserAccess()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        AppUser admin = (await ws.Auth.RegisterAsync("sec_admin", "AdminPass1!")).User!;
        AppUser userA = (await ws.Auth.RegisterAsync("sec_user_a", "UserPass1!")).User!;
        AppUser userB = (await ws.Auth.RegisterAsync("sec_user_b", "UserPass2!")).User!;

        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "SecuritySaveStateApp");

        using MemoryStream v1Zip = CreateCounterGameZip("SecGame", 2001, CounterGameErbV1);
        (GameVersion v1, _) = await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "ja", v1Zip);

        using MemoryStream v2Zip = CreateCounterGameZip("SecGame", 2001, CounterGameErbV2);
        (GameVersion v2, _) = await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v2.0", "ja", v2Zip);

        RuntimeSessionSnapshot v1Snap = await ws.Sessions.StartSessionAsync(userA.Id, app.Id, v1.Id, "ja");
        RuntimeSaveStateExport v1Export = await ws.Sessions.ExportSaveStateAsync(v1Snap.Summary.SessionId, userA.Id);

        // Cross-user authorization MUST be rejected on both Export and Import
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => ws.Sessions.ExportSaveStateAsync(v1Snap.Summary.SessionId, userB.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => ws.Sessions.ImportSaveStateAsync(v1Snap.Summary.SessionId, userB.Id, v1Export.HssBytes));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => ws.Sessions.ImportSaveStateAsync(v1Snap.Summary.SessionId, userB.Id, ReadOnlyMemory<byte>.Empty));

        // Unknown session MUST throw KeyNotFoundException
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => ws.Sessions.ExportSaveStateAsync(Guid.NewGuid(), userA.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => ws.Sessions.ImportSaveStateAsync(Guid.NewGuid(), userA.Id, v1Export.HssBytes));

        // Launch v2 (different compiled BytecodeModule -> different ModuleFingerprint)
        RuntimeSessionSnapshot v2Snap = await ws.Sessions.StartSessionAsync(userA.Id, app.Id, v2.Id, "ja");
        Guid v2SessionId = v2Snap.Summary.SessionId;
        RuntimeSessionSnapshot v2Turn2 = await ws.Sessions.SubmitInputAsync(
            v2SessionId,
            userA.Id,
            new InputResponse(v2Snap.Display.PendingInput!.GenerationId, IntValue: 33));
        Assert.Contains("V2_TURN=3 FLAG10=233", ExtractConsoleText(v2Turn2));
        long seqBeforeFailedLoads = v2Turn2.Display.FrameSequence;

        // 1. Strict ModuleFingerprint mismatch rejection without mutating live v2 session
        RuntimeSaveStateImportResult mismatch = await ws.Sessions.ImportSaveStateAsync(
            v2SessionId,
            userA.Id,
            v1Export.HssBytes);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.ModuleFingerprintMismatch, mismatch.FailureReason);
        Assert.Null(mismatch.Snapshot);
        Assert.Contains("fingerprint", mismatch.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Corrupt random bytes rejected cleanly
        RuntimeSaveStateImportResult corrupt = await ws.Sessions.ImportSaveStateAsync(
            v2SessionId,
            userA.Id,
            Encoding.ASCII.GetBytes("NOT_A_VALID_HSS_PAYLOAD"));
        Assert.False(corrupt.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.InvalidFormat, corrupt.FailureReason);
        Assert.Null(corrupt.Snapshot);

        // 3. Empty bytes rejected cleanly
        RuntimeSaveStateImportResult empty = await ws.Sessions.ImportSaveStateAsync(
            v2SessionId,
            userA.Id,
            ReadOnlyMemory<byte>.Empty);
        Assert.False(empty.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.InvalidFormat, empty.FailureReason);
        Assert.Null(empty.Snapshot);

        // 4. Bit-flipped compressed payload (valid header/fingerprint, bad payload/CRC) rejected cleanly
        RuntimeSaveStateExport v2Export = await ws.Sessions.ExportSaveStateAsync(v2SessionId, userA.Id);
        byte[] tampered = (byte[])v2Export.HssBytes.Clone();
        tampered[^1] ^= 0xFF;
        RuntimeSaveStateImportResult tamperedResult = await ws.Sessions.ImportSaveStateAsync(
            v2SessionId,
            userA.Id,
            tampered);
        Assert.False(tamperedResult.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.CorruptPayload, tamperedResult.FailureReason);
        Assert.Null(tamperedResult.Snapshot);

        // Verify live v2 session was NOT mutated or faulted by any failed load
        RuntimeSessionSnapshot? stillAlive = await ws.Sessions.GetSessionAsync(v2SessionId, userA.Id);
        Assert.NotNull(stillAlive);
        Assert.Equal(EngineStepStatus.WaitingInput, stillAlive!.Summary.EngineStatus);
        Assert.Equal(seqBeforeFailedLoads, stillAlive.Display.FrameSequence);
        Assert.Contains("V2_TURN=3 FLAG10=233", ExtractConsoleText(stillAlive));

        RuntimeSessionSnapshot v2Next = await ws.Sessions.SubmitInputAsync(
            v2SessionId,
            userA.Id,
            new InputResponse(stillAlive.Display.PendingInput!.GenerationId, IntValue: 10));
        Assert.Contains("V2_TURN=5 FLAG10=243", ExtractConsoleText(v2Next));
    }

    [Fact]
    public async Task RuntimeSessionManager_SaveState_RecoversFaultedSessionCleanly()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(
            configure: opts =>
            {
                opts.AutoRollbackOnError = false;
                opts.MaxUndoSteps = 2;
            });

        AppUser admin = (await ws.Auth.RegisterAsync("flt_admin", "AdminPass1!")).User!;
        PlatformSettings settings = await ws.Auth.GetSettingsAsync();
        settings.MaxStepInstructionsPerTurn = 30_000;
        await ws.Auth.UpdateSettingsAsync(admin.Id, settings);

        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "FaultRecoveryApp");
        using MemoryStream zip = CreateCounterGameZip("FaultGame", 3001, FaultableGameErb);
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "ja", zip);

        RuntimeSessionSnapshot startSnap = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        Guid sessionId = startSnap.Summary.SessionId;
        RuntimeSaveStateExport healthyExport = await ws.Sessions.ExportSaveStateAsync(sessionId, admin.Id, "Before Fault");

        // Trigger infinite loop timeout -> Faulted
        RuntimeSessionSnapshot faultedSnap = await ws.Sessions.SubmitInputAsync(
            sessionId,
            admin.Id,
            new InputResponse(startSnap.Display.PendingInput!.GenerationId, IntValue: 666));
        Assert.Equal(EngineStepStatus.Faulted, faultedSnap.Summary.EngineStatus);
        Assert.NotNull(faultedSnap.FaultMessage);

        using ISessionFrameSubscription sub = ws.Sessions.SubscribeSessionFrames(sessionId, admin.Id);

        // Restore healthy save state -> clears fault notice, emits WaitingInput frame signal, resumes cleanly
        RuntimeSaveStateImportResult recovered = await ws.Sessions.ImportSaveStateAsync(
            sessionId,
            admin.Id,
            healthyExport.HssBytes,
            pushUndo: false);

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.NotNull(recovered.Snapshot);
        Assert.Equal(EngineStepStatus.WaitingInput, recovered.Snapshot!.Summary.EngineStatus);
        Assert.Null(recovered.Snapshot.FaultMessage);
        Assert.True(sub.Frames.TryRead(out SessionFrameSignal? recoverySignal));
        Assert.Equal(EngineStepStatus.WaitingInput, recoverySignal!.EngineStatus);

        RuntimeSessionSnapshot nextSnap = await ws.Sessions.SubmitInputAsync(
            sessionId,
            admin.Id,
            new InputResponse(recovered.Snapshot.Display.PendingInput!.GenerationId, IntValue: 1));
        Assert.Equal(EngineStepStatus.WaitingInput, nextSnap.Summary.EngineStatus);
        Assert.Contains("SAFE_TURN=2", ExtractConsoleText(nextSnap));
    }

    [Fact]
    public async Task Server_SaveStateEndpoints_Auth_BinaryRoundTrip_Undo_Conflict_Corrupt_AndSizeCap_WorkEndToEnd()
    {
        await using var factory = new IsolatedSaveStateServerFactory();

        using HttpClient anonClient = factory.CreateCookieClient();
        using HttpClient adminClient = factory.CreateCookieClient();
        using HttpClient player1Client = factory.CreateCookieClient();
        using HttpClient player2Client = factory.CreateCookieClient();

        AuthHttpPayload adminReg = await RegisterUserViaHttpAsync(adminClient, "http_admin", "AdminPass#1");
        AuthHttpPayload p1Reg = await RegisterUserViaHttpAsync(player1Client, "http_p1", "PlayerPass#1");
        AuthHttpPayload p2Reg = await RegisterUserViaHttpAsync(player2Client, "http_p2", "PlayerPass#2");

        IAppCatalogService catalog = factory.Services.GetRequiredService<IAppCatalogService>();
        IPackagePipelineService pipeline = factory.Services.GetRequiredService<IPackagePipelineService>();
        IRuntimeSessionManager sessions = factory.Services.GetRequiredService<IRuntimeSessionManager>();

        GameApp app = await catalog.CreateAppAsync(adminReg.UserId, "HttpSaveStateGame");

        (GameVersion v1, _) = await PublishZipAsync(
            catalog,
            pipeline,
            adminReg.UserId,
            app.Id,
            "v1.0",
            "ja",
            CreateCounterGameZip("HttpCounterGame", 4001, CounterGameErbV1));

        (GameVersion v2, _) = await PublishZipAsync(
            catalog,
            pipeline,
            adminReg.UserId,
            app.Id,
            "v2.0",
            "ja",
            CreateCounterGameZip("HttpCounterGame", 4001, CounterGameErbV2));

        // Player 1 launches v1 session
        RuntimeSessionSnapshot s1 = await sessions.StartSessionAsync(p1Reg.UserId, app.Id, v1.Id, "ja");
        Guid s1Id = s1.Summary.SessionId;
        Assert.Contains("TURN=1 FLAG10=100", ExtractConsoleText(s1));

        // 1. Unauthenticated requests -> 401 Unauthorized (no redirect)
        HttpResponseMessage anonGet = await anonClient.GetAsync($"/api/sessions/{s1Id}/savestate");
        Assert.Equal(HttpStatusCode.Unauthorized, anonGet.StatusCode);

        using (var anonBody = new ByteArrayContent([1, 2, 3]))
        {
            anonBody.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage anonPost = await anonClient.PostAsync($"/api/sessions/{s1Id}/savestate", anonBody);
            Assert.Equal(HttpStatusCode.Unauthorized, anonPost.StatusCode);
        }

        // 2. Wrong user (Player 2 accessing Player 1's session) -> 403 Forbidden
        HttpResponseMessage wrongUserGet = await player2Client.GetAsync($"/api/sessions/{s1Id}/savestate");
        Assert.Equal(HttpStatusCode.Forbidden, wrongUserGet.StatusCode);

        using (var wrongUserBody = new ByteArrayContent([1, 2, 3]))
        {
            wrongUserBody.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage wrongUserPost = await player2Client.PostAsync($"/api/sessions/{s1Id}/savestate", wrongUserBody);
            Assert.Equal(HttpStatusCode.Forbidden, wrongUserPost.StatusCode);
        }

        // 3. Unknown session -> 404 Not Found
        Guid unknownSessionId = Guid.NewGuid();
        HttpResponseMessage missingGet = await player1Client.GetAsync($"/api/sessions/{unknownSessionId}/savestate");
        Assert.Equal(HttpStatusCode.NotFound, missingGet.StatusCode);

        using (var missingBody = new ByteArrayContent([1, 2, 3]))
        {
            missingBody.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage missingPost = await player1Client.PostAsync($"/api/sessions/{unknownSessionId}/savestate", missingBody);
            Assert.Equal(HttpStatusCode.NotFound, missingPost.StatusCode);
        }

        // 4. Authenticated GET exports binary .hss with ASCII-safe metadata headers (including UTF-8 Base64 summary)
        const string unicodeSummary = "第1章・チェックポイント";
        HttpResponseMessage exportResp = await player1Client.GetAsync(
            $"/api/sessions/{s1Id}/savestate?summary={Uri.EscapeDataString(unicodeSummary)}");
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
        Assert.Equal("application/octet-stream", exportResp.Content.Headers.ContentType?.MediaType);
        Assert.True(exportResp.Headers.CacheControl?.NoStore == true);

        byte[] exportedBytes = await exportResp.Content.ReadAsByteArrayAsync();
        Assert.True(exportedBytes.Length > 16);
        Assert.Equal("HSS1", Encoding.ASCII.GetString(exportedBytes, 0, 4));

        SaveStateMetadata peekedMeta = SaveStateCodec.PeekMetadata(exportedBytes);
        Assert.Equal(peekedMeta.GameKey, GetSingleHeader(exportResp, "X-Hypera-Game-Key"));
        Assert.Equal(peekedMeta.ModuleFingerprint, GetSingleHeader(exportResp, "X-Hypera-Module-Fingerprint"));
        Assert.False(string.IsNullOrWhiteSpace(GetSingleHeader(exportResp, "X-Hypera-Saved-At-Utc")));
        string decodedSummary = Encoding.UTF8.GetString(Convert.FromBase64String(GetSingleHeader(exportResp, "X-Hypera-Summary-B64")));
        Assert.Equal(unicodeSummary, decodedSummary);
        Assert.Equal(unicodeSummary, peekedMeta.Summary);

        // 5. Advance Player 1 session to Turn 2 (FLAG10=177), then POST Turn 1 .hss back
        RuntimeSessionSnapshot s1Turn2 = await sessions.SubmitInputAsync(
            s1Id,
            p1Reg.UserId,
            new InputResponse(s1.Display.PendingInput!.GenerationId, IntValue: 77));
        Assert.Contains("TURN=2 FLAG10=177", ExtractConsoleText(s1Turn2));
        long seqBeforeHttpImport = s1Turn2.Display.FrameSequence;

        using (var postContent = new ByteArrayContent(exportedBytes))
        {
            postContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage importResp = await player1Client.PostAsync(
                $"/api/sessions/{s1Id}/savestate?pushUndo=true",
                postContent);

            Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await importResp.Content.ReadAsStringAsync());
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("succeeded").GetBoolean());
            Assert.True(root.GetProperty("frameSequence").GetInt64() > seqBeforeHttpImport);
            Assert.True(root.GetProperty("canUndo").GetBoolean());
            Assert.True(root.GetProperty("undoCount").GetInt32() >= 1);
            Assert.True(root.GetProperty("maxUndoSteps").GetInt32() >= 1);
        }

        // Verify live session state rolled back to Turn 1, and Undo restores Turn 2
        RuntimeSessionSnapshot? afterHttpImport = await sessions.GetSessionAsync(s1Id, p1Reg.UserId);
        Assert.NotNull(afterHttpImport);
        Assert.Contains("TURN=1 FLAG10=100", ExtractConsoleText(afterHttpImport!));
        Assert.DoesNotContain("TURN=2 FLAG10=177", ExtractConsoleText(afterHttpImport));

        RuntimeSessionSnapshot afterUndo = await sessions.UndoSessionAsync(s1Id, p1Reg.UserId);
        Assert.Contains("TURN=2 FLAG10=177", ExtractConsoleText(afterUndo));

        // 6. Corrupt .hss body -> 400 Bad Request with JSON failureKind & errorMessage
        using (var corruptContent = new ByteArrayContent(Encoding.ASCII.GetBytes("CORRUPT_BINARY")))
        {
            corruptContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage corruptResp = await player1Client.PostAsync(
                $"/api/sessions/{s1Id}/savestate",
                corruptContent);

            Assert.Equal(HttpStatusCode.BadRequest, corruptResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await corruptResp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal("InvalidFormat", doc.RootElement.GetProperty("failureKind").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("errorMessage").GetString()));
        }

        // 7. Empty body -> 400 Bad Request
        using (var emptyContent = new ByteArrayContent([]))
        {
            emptyContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage emptyResp = await player1Client.PostAsync(
                $"/api/sessions/{s1Id}/savestate",
                emptyContent);
            Assert.Equal(HttpStatusCode.BadRequest, emptyResp.StatusCode);
        }

        // 8. Oversized streaming payload (> 64 MB cap) -> 413 Payload Too Large without allocating > 64 MB
        const long maxAllowedBytes = 64L * 1024L * 1024L;
        using (var oversizedContent = new StreamingZeroPayloadContent(maxAllowedBytes + 1024))
        {
            oversizedContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage oversizedResp = await player1Client.PostAsync(
                $"/api/sessions/{s1Id}/savestate",
                oversizedContent);

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await oversizedResp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal("PayloadTooLarge", doc.RootElement.GetProperty("failureKind").GetString());
        }

        // 9. ModuleFingerprint mismatch (POST v1 .hss into Player 2's v2 session) -> 409 Conflict
        RuntimeSessionSnapshot p2v2 = await sessions.StartSessionAsync(p2Reg.UserId, app.Id, v2.Id, "ja");
        Guid p2v2Id = p2v2.Summary.SessionId;
        Assert.Contains("V2_TURN=1 FLAG10=200", ExtractConsoleText(p2v2));

        using (var mismatchContent = new ByteArrayContent(exportedBytes))
        {
            mismatchContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            HttpResponseMessage mismatchResp = await player2Client.PostAsync(
                $"/api/sessions/{p2v2Id}/savestate",
                mismatchContent);

            Assert.Equal(HttpStatusCode.Conflict, mismatchResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await mismatchResp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal("ModuleFingerprintMismatch", doc.RootElement.GetProperty("failureKind").GetString());
            Assert.Contains("fingerprint", doc.RootElement.GetProperty("errorMessage").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        // Live v2 session must remain unharmed after 409 rejection
        RuntimeSessionSnapshot? p2v2After = await sessions.GetSessionAsync(p2v2Id, p2Reg.UserId);
        Assert.NotNull(p2v2After);
        Assert.Equal(EngineStepStatus.WaitingInput, p2v2After!.Summary.EngineStatus);
        Assert.Contains("V2_TURN=1 FLAG10=200", ExtractConsoleText(p2v2After));
    }

    private static MemoryStream CreateCounterGameZip(string title, long code, string erbContent) =>
        PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = $"コード,{code}\nタイトル,{title}\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] = erbContent,
        });

    private static async Task<(GameVersion Version, GameLanguageSubmission Submission)> PublishZipAsync(
        IAppCatalogService catalog,
        IPackagePipelineService pipeline,
        Guid adminUserId,
        Guid appId,
        string versionLabel,
        string languageCode,
        MemoryStream zipStream)
    {
        using (zipStream)
        {
            GameVersion ver = await catalog.InsertVersionAsync(adminUserId, appId, versionLabel, $"Release {versionLabel}");
            GameLanguageSubmission sub = await pipeline.SubmitZipPackageAsync(new PackageUploadRequest(
                VersionId: ver.Id,
                LanguageCode: languageCode,
                UploadedByUserId: adminUserId,
                AllowSourceDownload: true,
                ZipArchiveStream: zipStream));
            sub = await pipeline.WaitForCompilationAsync(sub.Id);
            if (sub.Status == SubmissionStatus.PendingReview)
            {
                sub = await pipeline.ApproveSubmissionAsync(adminUserId, sub.Id);
            }

            return (ver, sub);
        }
    }

    private static string ExtractConsoleText(RuntimeSessionSnapshot snapshot) =>
        string.Join(
            "\n",
            snapshot.Display.Operations
                .Where(static op => !string.IsNullOrEmpty(op.Text))
                .Select(static op => op.Text));

    private static string GetSingleHeader(HttpResponseMessage response, string headerName)
    {
        Assert.True(response.Headers.TryGetValues(headerName, out IEnumerable<string>? values), $"Expected header '{headerName}'.");
        return Assert.Single(values!);
    }

    private static async Task<AuthHttpPayload> RegisterUserViaHttpAsync(
        HttpClient client,
        string username,
        string password)
    {
        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/auth/register",
            new { username, password, uiLanguage = "en" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        AuthHttpPayload? payload = await resp.Content.ReadFromJsonAsync<AuthHttpPayload>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(payload);
        return payload!;
    }

    private sealed record AuthHttpPayload(
        bool Succeeded,
        Guid UserId,
        string Username,
        string Role,
        string RedirectUrl);

    private sealed class StreamingZeroPayloadContent(long totalBytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            byte[] chunk = new byte[64 * 1024];
            long remaining = totalBytes;
            while (remaining > 0)
            {
                int toWrite = (int)Math.Min(chunk.Length, remaining);
                await stream.WriteAsync(chunk.AsMemory(0, toWrite)).ConfigureAwait(false);
                remaining -= toWrite;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            // Intentionally omit Content-Length so the server's streaming byte-counter guard is exercised too.
            length = -1;
            return false;
        }
    }

    private sealed class IsolatedSaveStateServerFactory : WebApplicationFactory<Program>, IAsyncDisposable
    {
        public string DataRoot { get; } = Path.Combine(
            Path.GetTempPath(),
            "hypera_savestate_e2e_" + Guid.NewGuid().ToString("N"));

        public HttpClient CreateCookieClient()
        {
            Directory.CreateDirectory(DataRoot);
            return CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
            });
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(DataRoot);
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hypera:DataRoot"] = DataRoot,
                    ["Hypera:MaxUndoSteps"] = "4",
                });
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(DataRoot))
                    {
                        Directory.Delete(DataRoot, recursive: true);
                    }

                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(50);
                }
            }
        }
    }
}
