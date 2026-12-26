using System.Text.Json;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hypera.Platform.Tests;

public sealed class PlatformInputBackendTests
{
    [Fact]
    public async Task InputPreferences_LegacySqliteMigration_AddsColumnAndRoundTripsWithCorruptJsonFallback()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "hypera_input_mig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string dbPath = Path.Combine(tempRoot, "hypera.db");
        Guid legacyUserId = Guid.NewGuid();

        try
        {
            // Seed a full legacy v3.1.1 SQLite schema whose Users table does NOT have InputPreferencesJson.
            string cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate,
            }.ToString();

            DbContextOptions<HyperaDbContext> seedOpts = new DbContextOptionsBuilder<HyperaDbContext>()
                .UseSqlite(cs)
                .Options;
            await using (var seedDb = new HyperaDbContext(seedOpts))
            {
                await seedDb.Database.EnsureCreatedAsync();
            }

            await using (var rawConn = new SqliteConnection(cs))
            {
                await rawConn.OpenAsync();
                await using var cmd = rawConn.CreateCommand();
                cmd.CommandText =
                    """
                    ALTER TABLE "Users" DROP COLUMN "InputPreferencesJson";
                    INSERT INTO "Users" ("Id","Username","PasswordHash","Role","IsDisabled","UiLanguage","VersionStrategy","KnownLanguagesJson","CreatedAtUtc")
                    VALUES ($id, 'legacy_player', 'dummy-hash', 1, 0, 'ja', 0, '["ja"]', '2026-01-01 00:00:00');
                    """;
                cmd.Parameters.AddWithValue("$id", legacyUserId.ToString().ToUpperInvariant());
                await cmd.ExecuteNonQueryAsync();
            }

            // Sanity-check the column is indeed absent prior to initialization.
            await using (var preConn = new SqliteConnection(cs))
            {
                await preConn.OpenAsync();
                await using var prePragma = preConn.CreateCommand();
                prePragma.CommandText = """PRAGMA table_info("Users");""";
                await using SqliteDataReader preReader = await prePragma.ExecuteReaderAsync();
                while (await preReader.ReadAsync())
                {
                    Assert.False(string.Equals(preReader.GetString(1), "InputPreferencesJson", StringComparison.OrdinalIgnoreCase));
                }
            }

            var services = new ServiceCollection();
            services.AddHyperaPlatformCore(opts =>
            {
                opts.HostMode = PlatformHostMode.MultiUserServer;
                opts.DataRootDirectory = tempRoot;
            });

            await using ServiceProvider provider = services.BuildServiceProvider();

            // Run twice to verify idempotency.
            await provider.InitializeHyperaPlatformDatabaseAsync();
            await provider.InitializeHyperaPlatformDatabaseAsync();

            // Confirm InputPreferencesJson column was added as nullable TEXT.
            bool foundColumn = false;
            bool isNotNull = true;
            await using (var checkConn = new SqliteConnection(cs))
            {
                await checkConn.OpenAsync();
                await using var pragma = checkConn.CreateCommand();
                pragma.CommandText = """PRAGMA table_info("Users");""";
                await using SqliteDataReader reader = await pragma.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    if (string.Equals(reader.GetString(1), "InputPreferencesJson", StringComparison.OrdinalIgnoreCase))
                    {
                        foundColumn = true;
                        isNotNull = reader.GetInt32(3) != 0;
                    }
                }
            }

            Assert.True(foundColumn);
            Assert.False(isNotNull);

            IAuthService auth = provider.GetRequiredService<IAuthService>();

            // Legacy null row falls back safely to Legacy defaults.
            InputPreferences initial = await auth.GetInputPreferencesAsync(legacyUserId);
            Assert.Equal(KeyboardInputMode.Legacy, initial.KeyboardMode);
            Assert.Equal(GamepadLayoutPreset.Xbox, initial.GamepadLayout);
            Assert.Equal(InputPreferences.DefaultAnalogDeadzone, initial.AnalogDeadzone);
            Assert.Equal(InputPreferences.DefaultMouseWheelScrollLines, initial.MouseWheelScrollLines);
            Assert.False(initial.UseVirtualKeyboardWhenUsingMouse);
            Assert.Null(initial.KeyboardOverrides);
            Assert.Null(initial.GamepadOverrides);

            // Unknown user returns safe default on read, throws KeyNotFoundException on write.
            InputPreferences missingUserPrefs = await auth.GetInputPreferencesAsync(Guid.NewGuid());
            Assert.Equal(KeyboardInputMode.Legacy, missingUserPrefs.KeyboardMode);
            await Assert.ThrowsAsync<KeyNotFoundException>(
                () => auth.UpdateInputPreferencesAsync(Guid.NewGuid(), new InputPreferences()));

            // Update with overrides + out-of-range scalar to verify normalization without mutating caller input.
            var updated = new InputPreferences
            {
                KeyboardMode = KeyboardInputMode.Modern,
                GamepadLayout = GamepadLayoutPreset.Nintendo,
                AnalogDeadzone = 9.9f,
                VirtualCursorSpeed = 12_000f,
                ScrollLinesPerStep = 99,
                MouseWheelScrollLines = 99,
                UseVirtualKeyboardWhenUsingMouse = true,
                FocusWrapAround = false,
            };
            updated.SetKeyboardOverride(
                GameAction.SaveState,
                [new KeyChord("KeyS", KeyModifiers.Ctrl | KeyModifiers.Shift)]);
            updated.SetGamepadOverride(
                GameAction.SaveState,
                [new GamepadBinding(GamepadButton.R1, GamepadButton.Select)]);

            InputPreferences saved = await auth.UpdateInputPreferencesAsync(legacyUserId, updated);
            Assert.Equal(9.9f, updated.AnalogDeadzone); // caller instance untouched
            Assert.Equal(InputPreferences.MaxAnalogDeadzone, saved.AnalogDeadzone);
            Assert.Equal(InputPreferences.MaxVirtualCursorSpeed, saved.VirtualCursorSpeed);
            Assert.Equal(20, saved.ScrollLinesPerStep);
            Assert.Equal(InputPreferences.MaxMouseWheelScrollLines, saved.MouseWheelScrollLines);

            // Round-trip via IAuthService and via AppUser entity helper.
            InputPreferences reloaded = await auth.GetInputPreferencesAsync(legacyUserId);
            Assert.Equal(KeyboardInputMode.Modern, reloaded.KeyboardMode);
            Assert.Equal(GamepadLayoutPreset.Nintendo, reloaded.GamepadLayout);
            Assert.Equal(InputPreferences.MaxAnalogDeadzone, reloaded.AnalogDeadzone);
            Assert.Equal(InputPreferences.MaxVirtualCursorSpeed, reloaded.VirtualCursorSpeed);
            Assert.Equal(20, reloaded.ScrollLinesPerStep);
            Assert.Equal(InputPreferences.MaxMouseWheelScrollLines, reloaded.MouseWheelScrollLines);
            Assert.True(reloaded.UseVirtualKeyboardWhenUsingMouse);
            Assert.False(reloaded.FocusWrapAround);
            Assert.NotNull(reloaded.KeyboardOverrides);
            Assert.Equal(
                [new KeyChord("KeyS", KeyModifiers.Ctrl | KeyModifiers.Shift)],
                reloaded.KeyboardOverrides![GameAction.SaveState]);
            Assert.NotNull(reloaded.GamepadOverrides);
            Assert.Equal(
                [new GamepadBinding(GamepadButton.R1, GamepadButton.Select)],
                reloaded.GamepadOverrides![GameAction.SaveState]);

            AppUser? loadedUser = await auth.GetUserByIdAsync(legacyUserId);
            Assert.NotNull(loadedUser);
            Assert.NotNull(loadedUser!.InputPreferencesJson);
            Assert.Contains("\"keyboardMode\":\"Modern\"", loadedUser.InputPreferencesJson, StringComparison.Ordinal);
            Assert.Equal(KeyboardInputMode.Modern, loadedUser.GetInputPreferences().KeyboardMode);

            // Corrupt JSON in SQLite must gracefully fall back to default Legacy mode.
            await using (AsyncServiceScope scope = provider.CreateAsyncScope())
            {
                HyperaDbContext db = scope.ServiceProvider.GetRequiredService<HyperaDbContext>();
                await db.Database.ExecuteSqlRawAsync(
                    """UPDATE "Users" SET "InputPreferencesJson" = {0};""",
                    "{corrupt json!!!");
            }

            InputPreferences fallback = await auth.GetInputPreferencesAsync(legacyUserId);
            Assert.Equal(KeyboardInputMode.Legacy, fallback.KeyboardMode);
            Assert.Equal(GamepadLayoutPreset.Xbox, fallback.GamepadLayout);
            Assert.Equal(InputPreferences.DefaultAnalogDeadzone, fallback.AnalogDeadzone);

            // Oversized serialized payload rejected cleanly.
            var oversized = new InputPreferences();
            var hugeChords = Enumerable.Range(0, 3000)
                .Select(i => new KeyChord($"Key{i:D4}", KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Shift))
                .ToList();
            oversized.SetKeyboardOverride(GameAction.Confirm, hugeChords);
            await Assert.ThrowsAsync<ArgumentException>(
                () => auth.UpdateInputPreferencesAsync(legacyUserId, oversized));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FocusableTargets_ExtractsHtmlAndCbg5x5ProbeTargets_AndCachesPerFrameSequence()
    {
        const int lShapeColor = 0x112233;
        const int hiddenCbgColor = 0x445566;

        string erb =
            $$"""
            @SYSTEM_TITLE
            ; 50x50 CBG sprite at bottom-left (0, 0)
            LOCAL = GCREATE(1, 50, 50)
            LOCAL = GCLEAR(1, 0xFF888888)
            LOCAL = SPRITECREATE("CBG_L", 1, 0, 0, 50, 50)
            LOCAL = SPRITECREATE("CBG_HIDDEN", 1, 0, 0, 50, 50)

            ; Paint L-shape mask on bottom-left anchored 100x100 BMAPG (center 25,75 left transparent!)
            LOCAL = GCREATE(2, 15, 50)
            LOCAL = GCLEAR(2, 0xFF112233)
            LOCAL = GCREATE(4, 50, 15)
            LOCAL = GCLEAR(4, 0xFF112233)
            LOCAL = GCREATE(3, 100, 100)
            LOCAL = GCLEAR(3, 0x00000000)
            LOCAL = GDRAWG(3, 2, 0, 50, 15, 50, 0, 0, 15, 50)
            LOCAL = GDRAWG(3, 4, 0, 50, 50, 15, 0, 0, 50, 15)
            LOCAL = CBGSETBMAPG(3)

            LOCAL = CBGSETBUTTONSPRITE({{lShapeColor}}, "CBG_L", "CBG_L", 0, 0, -5, "LShapeTip")
            LOCAL = CBGSETBUTTONSPRITE({{hiddenCbgColor}}, "CBG_HIDDEN", "CBG_HIDDEN", 50, 0, -5, "HiddenTip")

            PRINTBUTTON "[10] Alpha", 10
            PRINT  
            PRINTBUTTON "[10] AlphaDup", 10
            PRINT  
            PRINTBUTTON "[20] Beta", 20
            PRINTL
            ; Push HTML button row clear above the bottom 50px CBG strip
            PRINTL
            PRINTL
            PRINTL
            PRINTL
            INPUT
            PRINTFORML PICKED={RESULT}
            LOCAL = CBGCLEARBUTTON()
            LOCAL = CBGREMOVEBMAP()
            PRINTBUTTON "[99] Done", 99
            PRINTL
            INPUT
            QUIT
            """;

        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();
        AppUser admin = (await ws.Auth.RegisterAsync("admin", "AdminPass1!")).User!;
        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "CbgFocusGame");

        using MemoryStream zip = CreateErbGameZip(erb);
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "ja", zip);

        RuntimeSessionSnapshot started = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        Guid sid = started.Summary.SessionId;

        RuntimeSessionRenderState? state1 = await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id);
        Assert.NotNull(state1);
        Assert.False(state1!.IsButtonOnlyInput);
        Assert.Equal(1, ws.SessionManager.GetFocusableTargetsComputeCount(sid));

        // 3 HTML buttons + 1 visible L-shape CBG button (CBG_HIDDEN filtered out because bmap is transparent)
        Assert.Equal(4, state1.FocusableTargets.Count);
        Assert.Equal(4, state1.FocusableTargets.Select(t => t.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(state1.FocusableTargets, t => t.IsCbg && t.CbgValue == hiddenCbgColor);

        FocusableTargetDto[] htmlTargets = state1.FocusableTargets.Where(t => !t.IsCbg).ToArray();
        Assert.Equal(3, htmlTargets.Length);
        Assert.Contains(htmlTargets, t => t.Key == "html:0:10" && t.DisplayValue == "10" && t.Width > 0 && t.Height > 0);
        Assert.Contains(htmlTargets, t => t.Key == "html:1:10" && t.DisplayValue == "10");
        Assert.Contains(htmlTargets, t => t.Key == "html:0:20" && t.DisplayValue == "20");

        FocusableTargetDto cbg = Assert.Single(state1.FocusableTargets, t => t.IsCbg);
        Assert.Equal($"cbg:{lShapeColor}", cbg.Key);
        Assert.Equal(lShapeColor, cbg.CbgValue);
        Assert.Equal(lShapeColor.ToString(), cbg.DisplayValue);
        Assert.Equal("LShapeTip", cbg.TooltipText);
        Assert.Equal(0f, cbg.Left);
        Assert.Equal(50f, cbg.Width);
        Assert.Equal(50f, cbg.Height);
        Assert.Equal(cbg.Left + 25f, cbg.CenterX);
        Assert.Equal(cbg.Top + 25f, cbg.CenterY);

        // Center (25, Top+25) is transparent on BMAPG, so 5x5 probe MUST pick an off-center activation point.
        Assert.True(cbg.ActivationX != cbg.CenterX || cbg.ActivationY != cbg.CenterY);

        // DTO must serialize cleanly for Blazor JS interop.
        string serialized = JsonSerializer.Serialize(state1.FocusableTargets);
        FocusableTargetDto[]? roundTripped = JsonSerializer.Deserialize<FocusableTargetDto[]>(serialized);
        Assert.NotNull(roundTripped);
        Assert.Equal(state1.FocusableTargets.Count, roundTripped!.Length);
        Assert.Equal(cbg, roundTripped.Single(t => t.IsCbg));

        // Second render state fetch at same FrameSequence MUST hit the cache without recomputing.
        RuntimeSessionRenderState? state2 = await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id, elapsedAnimationMs: 500);
        Assert.NotNull(state2);
        Assert.Equal(state1.FrameSequence, state2!.FrameSequence);
        Assert.Same(state1.FocusableTargets, state2.FocusableTargets);
        Assert.Equal(1, ws.SessionManager.GetFocusableTargetsComputeCount(sid));

        // Clicking the preserved 5x5 probe ActivationPoint activates the CBG button and advances FrameSequence.
        SessionHitTestActionResult click = await ws.Sessions.HitTestAndClickAsync(
            sid, admin.Id, cbg.ActivationX, cbg.ActivationY);
        Assert.True(click.InputSubmitted);
        Assert.Contains(
            click.Snapshot.Display.Operations,
            op => op.Text is not null && op.Text.Contains($"PICKED={lShapeColor}", StringComparison.Ordinal));

        RuntimeSessionRenderState? state3 = await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id);
        Assert.NotNull(state3);
        Assert.True(state3!.FrameSequence > state1.FrameSequence);
        Assert.Equal(2, ws.SessionManager.GetFocusableTargetsComputeCount(sid));
        FocusableTargetDto doneBtn = Assert.Single(state3.FocusableTargets);
        Assert.False(doneBtn.IsCbg);
        Assert.Equal("99", doneBtn.DisplayValue);
    }

    [Fact]
    public async Task FocusableTargets_IncludesOffScreenActiveTargets_ShiftsWithScroll_AndSetScrollOffsetClampsAndEnforcesOwner()
    {
        const string erb =
            """
            @SYSTEM_TITLE
            PRINTBUTTON "[101] TopButton", 101
            PRINTL
            FOR LOCAL, 0, 80
                PRINTFORML Filler line {LOCAL}
            NEXT
            PRINTBUTTON "[202] BottomButton", 202
            PRINTL
            INPUT
            PRINTFORML CHOSEN={RESULT}
            INPUT
            QUIT
            """;

        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();
        AppUser owner = (await ws.Auth.RegisterAsync("scrollowner", "OwnerPass1!")).User!;
        AppUser other = (await ws.Auth.RegisterAsync("scrollother", "OtherPass1!")).User!;
        GameApp app = await ws.Catalog.CreateAppAsync(owner.Id, "ScrollFocusGame");

        using MemoryStream zip = CreateErbGameZip(erb);
        await ws.UploadAndPublishAsync(owner.Id, owner.Id, app.Id, "v1.0", "ja", zip);

        RuntimeSessionSnapshot started = await ws.Sessions.StartSessionAsync(owner.Id, app.Id);
        Guid sid = started.Summary.SessionId;

        using ISessionFrameSubscription sub = ws.Sessions.SubscribeSessionFrames(sid, owner.Id);

        // At ScrollOffsetLines == 0: bottom button is visible; top button is active but off-screen above.
        RuntimeSessionRenderState? atBottom = await ws.Sessions.GetSessionRenderStateAsync(sid, owner.Id);
        Assert.NotNull(atBottom);
        Assert.Equal(0, atBottom!.ScrollOffsetLines);
        Assert.True(atBottom.MaxScrollOffsetLines > 10, $"Expected scrollback, got {atBottom.MaxScrollOffsetLines}");

        FocusableTargetDto topAtBottom = Assert.Single(atBottom.FocusableTargets, t => t.DisplayValue == "101");
        FocusableTargetDto bottomAtBottom = Assert.Single(atBottom.FocusableTargets, t => t.DisplayValue == "202");

        Assert.False(topAtBottom.IsVisible);
        Assert.True(topAtBottom.Top < 0f);
        Assert.NotNull(topAtBottom.DrawTop);
        Assert.True(topAtBottom.PreferredScrollOffsetLines is > 0);
        int revealTop = topAtBottom.PreferredScrollOffsetLines!.Value;
        Assert.InRange(revealTop, 1, atBottom.MaxScrollOffsetLines);

        Assert.True(bottomAtBottom.IsVisible);
        Assert.Null(bottomAtBottom.PreferredScrollOffsetLines);
        Assert.NotNull(bottomAtBottom.DrawLeft);
        Assert.NotNull(bottomAtBottom.DrawTop);
        Assert.NotNull(bottomAtBottom.DrawWidth);
        Assert.NotNull(bottomAtBottom.DrawHeight);

        // Backward-compatible legacy JSON without trailing fields defaults IsVisible=true and nullable fields to null.
        const string legacyJson = """{"Key":"html:0:1","DisplayValue":"1","Left":1,"Top":2,"Width":30,"Height":18,"CenterX":16,"CenterY":11,"ActivationX":16,"ActivationY":11,"IsCbg":false}""";
        FocusableTargetDto? legacyDto = JsonSerializer.Deserialize<FocusableTargetDto>(legacyJson);
        Assert.NotNull(legacyDto);
        Assert.True(legacyDto!.IsVisible);
        Assert.Null(legacyDto.PreferredScrollOffsetLines);
        Assert.Null(legacyDto.DrawTop);

        // Non-owner MUST be rejected with UnauthorizedAccessException; unknown session returns false.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => ws.Sessions.SetSessionScrollOffsetAsync(sid, other.Id, revealTop));
        Assert.False(await ws.Sessions.SetSessionScrollOffsetAsync(Guid.NewGuid(), owner.Id, revealTop));

        int computesBeforeScroll = ws.SessionManager.GetFocusableTargetsComputeCount(sid);

        // Relative scroll up moves visible coordinates and forces fresh FocusableTargets computation.
        await ws.Sessions.ScrollSessionAsync(sid, owner.Id, deltaLines: 2);
        RuntimeSessionRenderState? afterRelative = await ws.Sessions.GetSessionRenderStateAsync(sid, owner.Id);
        Assert.NotNull(afterRelative);
        Assert.Equal(2, afterRelative!.ScrollOffsetLines);
        Assert.Equal(computesBeforeScroll + 1, ws.SessionManager.GetFocusableTargetsComputeCount(sid));
        FocusableTargetDto bottomAfterRel = Assert.Single(afterRelative.FocusableTargets, t => t.Key == bottomAtBottom.Key);
        Assert.True(bottomAfterRel.Top > bottomAtBottom.Top);
        Assert.True(bottomAfterRel.DrawTop!.Value > bottomAtBottom.DrawTop!.Value);

        // SetSessionScrollOffsetAsync clamps > MaxScrollOffsetLines and < 0 cleanly.
        Assert.True(await ws.Sessions.SetSessionScrollOffsetAsync(sid, owner.Id, 999_999));
        RuntimeSessionRenderState? clampedHigh = await ws.Sessions.GetSessionRenderStateAsync(sid, owner.Id);
        Assert.Equal(atBottom.MaxScrollOffsetLines, clampedHigh!.ScrollOffsetLines);
        Assert.False(await ws.Sessions.SetSessionScrollOffsetAsync(sid, owner.Id, 999_999));

        Assert.True(await ws.Sessions.SetSessionScrollOffsetAsync(sid, owner.Id, -42));
        RuntimeSessionRenderState? clampedLow = await ws.Sessions.GetSessionRenderStateAsync(sid, owner.Id);
        Assert.Equal(0, clampedLow!.ScrollOffsetLines);
        Assert.False(await ws.Sessions.SetSessionScrollOffsetAsync(sid, owner.Id, 0));

        // Drain any queued frame signals, then reveal top button via SetSessionScrollOffsetAsync and assert frame push.
        while (sub.Frames.TryRead(out _)) { }
        Assert.True(await ws.Sessions.SetSessionScrollOffsetAsync(sid, owner.Id, revealTop));
        Assert.True(sub.Frames.TryRead(out SessionFrameSignal? scrollSignal));
        Assert.Equal(sid, scrollSignal!.SessionId);

        RuntimeSessionRenderState? revealedState = await ws.Sessions.GetSessionRenderStateAsync(sid, owner.Id);
        Assert.NotNull(revealedState);
        Assert.Equal(revealTop, revealedState!.ScrollOffsetLines);

        FocusableTargetDto topRevealed = Assert.Single(revealedState.FocusableTargets, t => t.Key == topAtBottom.Key);
        FocusableTargetDto bottomOffScreen = Assert.Single(revealedState.FocusableTargets, t => t.Key == bottomAtBottom.Key);
        Assert.True(topRevealed.IsVisible);
        Assert.True(topRevealed.Top > topAtBottom.Top);
        Assert.True(topRevealed.DrawTop!.Value > topAtBottom.DrawTop!.Value);
        Assert.False(bottomOffScreen.IsVisible);
        Assert.NotNull(bottomOffScreen.PreferredScrollOffsetLines);
        Assert.True(bottomOffScreen.PreferredScrollOffsetLines!.Value < revealTop);

        // Clicking fresh visible ActivationX/ActivationY after reveal submits button 101!
        SessionHitTestActionResult click = await ws.Sessions.HitTestAndClickAsync(
            sid, owner.Id, topRevealed.ActivationX, topRevealed.ActivationY, mouseButton: 1);
        Assert.True(click.InputSubmitted);
        RuntimeSessionSnapshot bottomAfterClick = await ws.Sessions.ScrollSessionAsync(sid, owner.Id, 0, scrollToBottom: true);
        Assert.Contains(
            bottomAfterClick.Display.Operations,
            op => op.Text is not null && op.Text.Contains("CHOSEN=101", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IsButtonOnlyInput_DetectsAllBinputVariants_AndSurvivesSaveStateAndUndo()
    {
        const string erb =
            """
            @SYSTEM_TITLE
            PRINTBUTTON "[1] StdInt", 1
            PRINTL
            INPUT
            PRINTBUTTON "[a] StdStr", "a"
            PRINTL
            INPUTS
            PRINTBUTTON "[2] BinInt", 2
            PRINTL
            BINPUT
            PRINTBUTTON "[ok] BinStr", "ok"
            PRINTL
            BINPUTS
            PRINTBUTTON "[3] OneBinInt", 3
            PRINTL
            ONEBINPUT
            PRINTBUTTON "[k] OneBinStr", "k"
            PRINTL
            ONEBINPUTS
            PRINTW WAIT_STEP
            QUIT
            """;

        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync(
            configure: opts => opts.MaxUndoSteps = 5);
        AppUser admin = (await ws.Auth.RegisterAsync("admin", "AdminPass1!")).User!;
        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "BinputDetectGame");

        using MemoryStream zip = CreateErbGameZip(erb);
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "ja", zip);

        RuntimeSessionSnapshot s0 = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        Guid sid = s0.Summary.SessionId;

        // 1. INPUT -> false
        RuntimeSessionRenderState st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.IntValue, st.PendingInput?.Kind);
        Assert.False(st.IsButtonOnlyInput);

        // 2. INPUTS -> false
        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, IntValue: 1));
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.StringValue, st.PendingInput?.Kind);
        Assert.False(st.IsButtonOnlyInput);

        // 3. BINPUT -> true (and stays true when invalid non-button input is rejected)
        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, StringValue: "a"));
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.IntValue, st.PendingInput?.Kind);
        Assert.True(st.IsButtonOnlyInput);

        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, IntValue: 999));
        RuntimeSessionRenderState stAfterReject = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(st.PendingInput.GenerationId, stAfterReject.PendingInput?.GenerationId);
        Assert.True(stAfterReject.IsButtonOnlyInput);

        // Export save state while paused on BINPUT.
        RuntimeSaveStateExport exportedBinput = await ws.Sessions.ExportSaveStateAsync(sid, admin.Id, "at-binput");

        // 4. BINPUTS -> true
        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, IntValue: 2));
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.StringValue, st.PendingInput?.Kind);
        Assert.True(st.IsButtonOnlyInput);

        // Undo back to BINPUT -> still true!
        await ws.Sessions.UndoSessionAsync(sid, admin.Id);
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.IntValue, st.PendingInput?.Kind);
        Assert.True(st.IsButtonOnlyInput);

        // Advance through BINPUT -> BINPUTS -> ONEBINPUT -> ONEBINPUTS -> WAIT
        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, IntValue: 2));
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.True(st.IsButtonOnlyInput);

        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, StringValue: "ok"));
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.OneInt, st.PendingInput?.Kind);
        Assert.True(st.IsButtonOnlyInput);

        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, IntValue: 3));
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.OneString, st.PendingInput?.Kind);
        Assert.True(st.IsButtonOnlyInput);

        await ws.Sessions.SubmitInputAsync(sid, admin.Id, new InputResponse(st.PendingInput!.GenerationId, StringValue: "k"));
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.AnyKey, st.PendingInput?.Kind);
        Assert.False(st.IsButtonOnlyInput);

        // Import save state captured at BINPUT -> IsButtonOnlyInput == true restored!
        RuntimeSaveStateImportResult imported = await ws.Sessions.ImportSaveStateAsync(sid, admin.Id, exportedBinput.HssBytes);
        Assert.True(imported.Succeeded);
        st = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(InputRequestKind.IntValue, st.PendingInput?.Kind);
        Assert.True(st.IsButtonOnlyInput);
    }

    [Fact]
    public async Task SetSessionMessageSkipAsync_TogglesFlag_AdvancesWaits_EnforcesOwnership_AndAutoClearsOnDisconnectStopEvictAndDispose()
    {
        const string erb =
            """
            @SYSTEM_TITLE
            PRINTW SKIP_ONE
            PRINTW SKIP_TWO
            PRINTFORML AFTER_SKIP={MOUSESKIP()}
            PRINTBUTTON "[0] CheckSkip", 0
            PRINTL
            INPUT
            PRINTFORML ON_INPUT={MOUSESKIP()}
            PRINTBUTTON "[1] Stay", 1
            PRINTL
            INPUT
            PRINTL FORCE_GATE
            FORCEWAIT
            QUIT
            """;

        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();
        AppUser admin = (await ws.Auth.RegisterAsync("admin", "AdminPass1!")).User!;
        AppUser other = (await ws.Auth.RegisterAsync("other", "OtherPass1!")).User!;
        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "SkipSafetyGame");

        using MemoryStream zip = CreateErbGameZip(erb);
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "ja", zip);

        // Unknown session returns false without throwing.
        Assert.False(await ws.Sessions.SetSessionMessageSkipAsync(Guid.NewGuid(), admin.Id, true));

        RuntimeSessionSnapshot started = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        Guid sid = started.Summary.SessionId;
        EmueraEngine engine = ws.SessionManager.TryGetSessionEngineForTesting(sid)!;
        Assert.NotNull(engine);
        Assert.False(engine.IsMouseSkip);

        // Ownership guard rejects another user.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => ws.Sessions.SetSessionMessageSkipAsync(sid, other.Id, true));

        // Subscribe frame stream (simulating an active browser tab) and hold message skip across PRINTW lines.
        using (ISessionFrameSubscription sub = ws.Sessions.SubscribeSessionFrames(sid, admin.Id))
        {
            Assert.True(await ws.Sessions.SetSessionMessageSkipAsync(sid, admin.Id, true));
            Assert.True(engine.IsMouseSkip);

            // Wait for pump to finish skipping SKIP_ONE and SKIP_TWO and settle at INPUT.
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                RuntimeSessionRenderState? st = await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id, cancellationToken: timeoutCts.Token);
                if (st?.PendingInput?.Kind == InputRequestKind.IntValue)
                {
                    Assert.Contains(
                        st.Scene.VisibleLines,
                        line => line.PlainText.Contains("AFTER_SKIP=1", StringComparison.Ordinal));
                    break;
                }

                await sub.Frames.WaitToReadAsync(timeoutCts.Token);
                while (sub.Frames.TryRead(out _))
                {
                }
            }

            // Explicit disable turns IsMouseSkip off cleanly.
            Assert.True(await ws.Sessions.SetSessionMessageSkipAsync(sid, admin.Id, false));
            Assert.False(engine.IsMouseSkip);

            RuntimeSessionRenderState atInput1 = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
            RuntimeSessionSnapshot afterSubmit = await ws.Sessions.SubmitInputAsync(
                sid, admin.Id, new InputResponse(atInput1.PendingInput!.GenerationId, IntValue: 0));
            Assert.Contains(
                afterSubmit.Display.Operations,
                op => op.Text is not null && op.Text.Contains("ON_INPUT=0", StringComparison.Ordinal));

            // Re-enable skip, then dispose the last subscription (browser tab disconnect) -> MUST auto-clear!
            Assert.True(await ws.Sessions.SetSessionMessageSkipAsync(sid, admin.Id, true));
            Assert.True(engine.IsMouseSkip);
        }

        Assert.False(engine.IsMouseSkip);

        // Reconnect via StartSessionAsync must also clear any latched skip flag.
        Assert.True(await ws.Sessions.SetSessionMessageSkipAsync(sid, admin.Id, true));
        Assert.True(engine.IsMouseSkip);
        RuntimeSessionSnapshot reconnected = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        Assert.Equal(sid, reconnected.Summary.SessionId);
        Assert.False(engine.IsMouseSkip);

        // FORCEWAIT (CanSkipWithMessageSkip == false) must NOT be skipped even when skip is enabled.
        RuntimeSessionRenderState atInput2 = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        await ws.Sessions.SubmitInputAsync(
            sid, admin.Id, new InputResponse(atInput2.PendingInput!.GenerationId, IntValue: 1));
        Assert.True(await ws.Sessions.SetSessionMessageSkipAsync(sid, admin.Id, true));
        RuntimeSessionRenderState atForceWait = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Equal(EngineStepStatus.WaitingInput, atForceWait.Summary.EngineStatus);
        Assert.Equal(InputRequestKind.AnyKey, atForceWait.PendingInput?.Kind);
        Assert.False(atForceWait.PendingInput!.CanSkipWithMessageSkip);
        Assert.True(engine.IsMouseSkip);

        // StopSessionAsync MUST force-clear IsMouseSkip = false on the engine.
        Assert.True(await ws.Sessions.StopSessionAsync(sid, admin.Id));
        Assert.False(engine.IsMouseSkip);
        Assert.False(await ws.Sessions.SetSessionMessageSkipAsync(sid, admin.Id, true));

        // Idle eviction MUST force-clear IsMouseSkip = false.
        RuntimeSessionSnapshot evictedSnap = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        EmueraEngine evictedEngine = ws.SessionManager.TryGetSessionEngineForTesting(evictedSnap.Summary.SessionId)!;
        Assert.True(await ws.Sessions.SetSessionMessageSkipAsync(evictedSnap.Summary.SessionId, admin.Id, true));
        Assert.True(evictedEngine.IsMouseSkip);
        Assert.Equal(1, await ws.Sessions.EvictIdleSessionsAsync(TimeSpan.Zero));
        Assert.False(evictedEngine.IsMouseSkip);

        // Manager Dispose() MUST force-clear IsMouseSkip = false.
        RuntimeSessionSnapshot disposedSnap = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        EmueraEngine disposedEngine = ws.SessionManager.TryGetSessionEngineForTesting(disposedSnap.Summary.SessionId)!;
        Assert.True(await ws.Sessions.SetSessionMessageSkipAsync(disposedSnap.Summary.SessionId, admin.Id, true));
        Assert.True(disposedEngine.IsMouseSkip);
        ws.SessionManager.Dispose();
        Assert.False(disposedEngine.IsMouseSkip);
    }

    [Fact]
    public async Task OskCandidateEngine_DiSingleton_ReturnsEmbeddedCandidatesAndLazyLoadsDataRootImeOverride()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        IOskCandidateEngine e1 = ws.Services.GetRequiredService<IOskCandidateEngine>();
        IOskCandidateEngine e2 = ws.Services.GetRequiredService<IOskCandidateEngine>();
        Assert.Same(e1, e2);

        OskCandidatePage zhPage = e1.Query(OskLanguage.ChinesePinyin, "xiaoming", page: 0, pageSize: 8);
        Assert.Contains("小明", zhPage.Candidates);

        OskCandidatePage jaPage = e1.Query(OskLanguage.JapaneseKana, "ゆうしゃ", page: 0, pageSize: 8);
        Assert.Contains("勇者", jaPage.Candidates);

        // Separate workspace verifies lazy loading from <dataDir>/ime override written AFTER DI resolution.
        await using PlatformTestWorkspace overrideWs = await PlatformTestWorkspace.CreateAsync();
        PlatformHostOptions opts = overrideWs.Services.GetRequiredService<PlatformHostOptions>();
        IOskCandidateEngine lazyEngine = overrideWs.Services.GetRequiredService<IOskCandidateEngine>();

        string imeDir = opts.GetImeDirectory();
        Assert.Equal(Path.Combine(opts.GetResolvedDataRoot(), "ime"), imeDir);
        Directory.CreateDirectory(imeDir);
        await using (FileStream fs = File.Create(Path.Combine(imeDir, EmbeddedOskCandidateEngine.ZhPinyinFileName)))
        {
            HimeDictionaryCodec.Write(
                fs,
                OskLanguage.ChinesePinyin,
                [new HimeEntry("xiaoming", ["自定义小明"])]);
        }

        OskCandidatePage overridePage = lazyEngine.Query(OskLanguage.ChinesePinyin, "xiaoming", page: 0, pageSize: 8);
        Assert.Equal(["自定义小明"], overridePage.Candidates);

        // Unoverridden Japanese dictionary still falls back to embedded ja_kana.hime.
        OskCandidatePage jaFallback = lazyEngine.Query(OskLanguage.JapaneseKana, "ゆうしゃ", page: 0, pageSize: 8);
        Assert.Contains("勇者", jaFallback.Candidates);
    }

    [Fact]
    public async Task PlaySessionActiveTracker_DiSingleton_TracksNestedScopesIdempotentlyAndThreadSafely()
    {
        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();

        IPlaySessionActiveTracker t1 = ws.Services.GetRequiredService<IPlaySessionActiveTracker>();
        IPlaySessionActiveTracker t2 = ws.Services.GetRequiredService<IPlaySessionActiveTracker>();
        Assert.Same(t1, t2);

        Assert.False(t1.IsPlaySessionActive);
        Assert.Equal(0, t1.ActiveSessionCount);

        IDisposable outer = t1.BeginPlaySession();
        Assert.True(t1.IsPlaySessionActive);
        Assert.Equal(1, t1.ActiveSessionCount);

        IDisposable inner = t1.BeginPlaySession();
        Assert.True(t1.IsPlaySessionActive);
        Assert.Equal(2, t1.ActiveSessionCount);

        // Double-disposing the same handle must only decrement once.
        outer.Dispose();
        outer.Dispose();
        Assert.True(t1.IsPlaySessionActive);
        Assert.Equal(1, t1.ActiveSessionCount);

        inner.Dispose();
        inner.Dispose();
        Assert.False(t1.IsPlaySessionActive);
        Assert.Equal(0, t1.ActiveSessionCount);

        // Concurrent enter/exit stress.
        Parallel.For(0, 200, _ =>
        {
            using IDisposable scope = t1.BeginPlaySession();
            Assert.True(t1.IsPlaySessionActive);
        });

        Assert.False(t1.IsPlaySessionActive);
        Assert.Equal(0, t1.ActiveSessionCount);
    }

    [Fact]
    public async Task MouseParity_HoverSync_MouseExtendedMultiButton_AndDomButtonMapping_WorkEndToEnd()
    {
        // Verify DOM MouseEvent.button -> WinForms MouseButtons bitflag mapping in PlayStage.
        Assert.Equal(InputHitTestSlots.MouseButtonLeft, Hypera.Web.UI.Pages.PlayStage.MapMouseButton(0));
        Assert.Equal(InputHitTestSlots.MouseButtonMiddle, Hypera.Web.UI.Pages.PlayStage.MapMouseButton(1));
        Assert.Equal(InputHitTestSlots.MouseButtonRight, Hypera.Web.UI.Pages.PlayStage.MapMouseButton(2));
        Assert.Equal(InputHitTestSlots.MouseButtonX1, Hypera.Web.UI.Pages.PlayStage.MapMouseButton(3));
        Assert.Equal(InputHitTestSlots.MouseButtonX2, Hypera.Web.UI.Pages.PlayStage.MapMouseButton(4));

        const string erb = """
            @SYSTEM_TITLE
            PRINTBUTTON "[42] HoverTarget", 42
            PRINTL
            INPUTMOUSEKEY
            PRINTFORML IMK R0={RESULT:0} R1={RESULT:1} MX={MOUSEX()} MY={MOUSEY()} MB=%MOUSEB()%
            TINPUT 5000, 99, 0, "", 1
            PRINTFORML MEXT R0={RESULT:0} R1={RESULT:1}
            PRINTBUTTON "[42] HoverTarget", 42
            PRINTL
            INPUT
            PRINTFORML STD R0={RESULT:0}
            INPUT
            """;

        await using PlatformTestWorkspace ws = await PlatformTestWorkspace.CreateAsync();
        AppUser admin = (await ws.Auth.RegisterAsync("mouseadmin", "AdminPass1!")).User!;
        GameApp app = await ws.Catalog.CreateAppAsync(admin.Id, "MouseParityGame");
        using MemoryStream zip = CreateErbGameZip(erb);
        await ws.UploadAndPublishAsync(admin.Id, admin.Id, app.Id, "v1.0", "ja", zip);

        RuntimeSessionSnapshot snap = await ws.Sessions.StartSessionAsync(admin.Id, app.Id);
        Guid sid = snap.Summary.SessionId;
        EmueraEngine engine = ws.SessionManager.TryGetSessionEngineForTesting(sid)!;

        // Hover over button [42] via UpdatePointerHoverAsync -> updates MouseX, MouseY, and HoveredButtonValue (MOUSEB()).
        RuntimeSessionRenderState initialRender = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        FocusableTargetDto btn42 = Assert.Single(initialRender.FocusableTargets, t => t.DisplayValue == "42");
        await ws.Sessions.UpdatePointerHoverAsync(sid, admin.Id, btn42.ActivationX, btn42.ActivationY, isInsideViewport: true);
        Assert.Equal((int)MathF.Floor(btn42.ActivationX), engine.MouseX);
        Assert.Equal((int)MathF.Floor(btn42.ActivationY), engine.MouseY);
        Assert.Equal("42", engine.HoveredButtonValue);

        // Right-click during INPUTMOUSEKEY -> RESULT:0 == 1, RESULT:1 == 0x200000, bottom-origin MOUSEY().
        SessionHitTestActionResult imkHit = await ws.Sessions.HitTestAndClickAsync(
            sid, admin.Id, btn42.ActivationX, btn42.ActivationY, InputHitTestSlots.MouseButtonRight, submitIfInteractive: true);
        Assert.True(imkHit.InputSubmitted);
        RuntimeSessionRenderState afterImk = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        int expectedMy = (int)MathF.Floor(btn42.ActivationY) - engine.Viewport.LogicalHeight;
        Assert.Contains(
            afterImk.Scene.VisibleLines,
            l => l.PlainText.Contains($"IMK R0=1 R1={InputHitTestSlots.MouseButtonRight}", StringComparison.Ordinal)
                && l.PlainText.Contains($"MY={expectedMy}", StringComparison.Ordinal)
                && l.PlainText.Contains("MB=42", StringComparison.Ordinal));

        // Leaving viewport clears HoveredButtonValue.
        await ws.Sessions.UpdatePointerHoverAsync(sid, admin.Id, 0f, 0f, isInsideViewport: false);
        Assert.Empty(engine.HoveredButtonValue);

        // XButton1 is NOT accepted on MouseExtended TINPUT (EM+EE only accepts Left/Right/Middle).
        SessionHitTestActionResult mextX1 = await ws.Sessions.HitTestAndClickAsync(
            sid, admin.Id, 700f, 500f, InputHitTestSlots.MouseButtonX1, submitIfInteractive: true);
        Assert.False(mextX1.InputSubmitted);

        // Middle-click on empty canvas during MouseExtended TINPUT -> accepted with RESULT:0 == 99, RESULT:1 == 3.
        SessionHitTestActionResult mextHit = await ws.Sessions.HitTestAndClickAsync(
            sid, admin.Id, 700f, 500f, InputHitTestSlots.MouseButtonMiddle, submitIfInteractive: true);
        Assert.True(mextHit.InputSubmitted);
        RuntimeSessionRenderState afterMext = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Contains(
            afterMext.Scene.VisibleLines,
            l => l.PlainText.Contains("MEXT R0=99 R1=3", StringComparison.Ordinal));

        // Standard INPUT: right-click on button must NOT submit; left-click submits 42.
        FocusableTargetDto btn42Now = Assert.Single(afterMext.FocusableTargets, t => t.DisplayValue == "42");
        SessionHitTestActionResult stdRight = await ws.Sessions.HitTestAndClickAsync(
            sid, admin.Id, btn42Now.ActivationX, btn42Now.ActivationY, InputHitTestSlots.MouseButtonRight, submitIfInteractive: true);
        Assert.False(stdRight.InputSubmitted);

        SessionHitTestActionResult stdLeft = await ws.Sessions.HitTestAndClickAsync(
            sid, admin.Id, btn42Now.ActivationX, btn42Now.ActivationY, InputHitTestSlots.MouseButtonLeft, submitIfInteractive: true);
        Assert.True(stdLeft.InputSubmitted);
        RuntimeSessionRenderState afterStd = (await ws.Sessions.GetSessionRenderStateAsync(sid, admin.Id))!;
        Assert.Contains(
            afterStd.Scene.VisibleLines,
            l => l.PlainText.Contains("STD R0=42", StringComparison.Ordinal));
    }

    private static MemoryStream CreateErbGameZip(string systemErb) =>
        PlatformTestWorkspace.CreateZipStream(new Dictionary<string, string>
        {
            ["CSV/GameBase.csv"] = "タイトル,InputBackendTest\nバージョン,1000\n",
            ["ERB/SYSTEM.ERB"] = systemErb,
        });
}
