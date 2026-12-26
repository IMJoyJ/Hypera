using System.Buffers.Binary;
using System.Text;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Libretro.Audio;
using Hypera.Libretro.Core;
using Hypera.Libretro.Input;
using Hypera.Libretro.Native;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using SkiaSharp;
using Xunit;

namespace Hypera.Libretro.Tests;

public sealed partial class HyperaLibretroCoreTests
{
    private const int ViewportWidth = 800;
    private const int ViewportHeight = 600;

    private static readonly string DefaultMenuErb = """
        @SYSTEM_TITLE
        FLAG:0 = 0
        STR:0 = INIT
        FOR LOCAL, 0, 36
            PRINTFORML HISTORY_LINE_{LOCAL}
        NEXT
        JUMP MAIN_MENU

        @EVENTLOAD
        JUMP MAIN_MENU

        @MAIN_MENU
        PRINTFORML COUNT={FLAG:0} NAME=%STR:0%
        PRINTBUTTON "[0] Increment", 0
        PRINTBUTTON "  [1] Enter Name", 1
        PRINTL
        PRINTBUTTON "[2] Play Beep", 2
        PRINTBUTTON "  [3] Save Slot 0", 3
        PRINTL
        PRINTBUTTON "[4] Load Slot 0", 4
        PRINTBUTTON "  [5] Wait Test", 5
        PRINTL
        INPUT
        IF RESULT == 0
            FLAG:0 += 1
        ELSEIF RESULT == 1
            PRINTL ENTER NAME
            INPUTS
            STR:0 = %RESULTS%
        ELSEIF RESULT == 2
            PLAYSOUND "beep.wav"
        ELSEIF RESULT == 3
            SAVEDATA 0, "slot0"
        ELSEIF RESULT == 4
            LOADDATA 0
        ELSEIF RESULT == 5
            PRINTW WAIT_HERE
            FLAG:0 += 10
        ENDIF
        JUMP MAIN_MENU
        """;

    [Fact]
    public void LoadHep_RendersNonBlackXrgb8888Frame_AndDupesIdleFrames()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("test_game");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        Assert.True(core.IsGameLoaded);
        Assert.Equal(LibretroAbi.PixelFormatXrgb8888, host.PixelFormatSet);
        Assert.Equal(
            LibretroAbi.SerializationQuirkIncomplete | LibretroAbi.SerializationQuirkCoreVariableSize | LibretroAbi.SerializationQuirkMustInitialize,
            host.SerializationQuirksSet);

        // Frame 1: renders initial menu to BGRA8888 (XRGB8888) and emits 800 stereo frames.
        core.RunFrame();
        Assert.Equal(1, host.VideoFramesSubmitted);
        Assert.Equal(0, host.DupedFramesSubmitted);
        Assert.Equal((uint)ViewportWidth, host.LastFrameWidth);
        Assert.Equal((uint)ViewportHeight, host.LastFrameHeight);
        Assert.Equal((nuint)(ViewportWidth * 4), host.LastFramePitch);
        Assert.NotNull(host.LastFrameBgra);
        Assert.True(HasNonBlackPixels(host.LastFrameBgra!), "Expected rendered menu frame to contain non-black pixels.");
        Assert.Equal((ulong)HyperaLibretroCore.AudioFramesPerTick, host.TotalAudioFramesSubmitted);

        // Frame 2: idle with CanDupe = true submits null frame (dupe) and another 800 audio frames.
        core.RunFrame();
        Assert.Equal(2, host.VideoFramesSubmitted);
        Assert.Equal(1, host.DupedFramesSubmitted);
        Assert.Equal((ulong)(HyperaLibretroCore.AudioFramesPerTick * 2), host.TotalAudioFramesSubmitted);

        // Frame 3: when CanDupe = false, frontend receives a full rendered buffer again.
        host.CanDupe = false;
        core.RunFrame();
        Assert.Equal(3, host.VideoFramesSubmitted);
        Assert.Equal(1, host.DupedFramesSubmitted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GamepadDpad_NavigatesButtonsAndConfirmsWithA(bool supportsBitmasks)
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("dpad_nav");
        var host = ws.CreateHost();
        host.SupportsInputBitmasks = supportsBitmasks;
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // D-pad Down enters Focus mode and selects top-left [0] Increment.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);
        Assert.NotNull(core.FocusedTarget);
        Assert.Equal("0", core.FocusedTarget!.DisplayValue);

        // Press A to activate [0] Increment -> FLAG:0 == 1.
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(1L, GetFlag(core, 0));
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);

        // Navigate Right -> [1] Enter Name, then Down -> [3] Save Slot 0, verifying FocusedTarget changes.
        string initialTargetVal = core.FocusedTarget!.DisplayValue;
        TapJoypad(core, host, LibretroAbi.JoypadRight);
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);
        string? afterRightVal = core.FocusedTarget?.DisplayValue;
        Assert.NotNull(afterRightVal);
        Assert.NotEqual(initialTargetVal, afterRightVal);
        Assert.Equal("1", afterRightVal);

        TapJoypad(core, host, LibretroAbi.JoypadDown);
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);
        string? afterDownVal = core.FocusedTarget?.DisplayValue;
        Assert.NotNull(afterDownVal);
        Assert.NotEqual(afterRightVal, afterDownVal);
        Assert.Equal("3", afterDownVal);
    }

    [Fact]
    public void LeftStick_SwitchesToVirtualCursor_AndClicksButton()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("left_stick");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Nudge left stick right to enter VirtualCursor mode.
        LogicalPoint initialPos = core.VirtualCursorPosition;
        host.LeftStickX = 28000;
        core.RunFrame();
        host.LeftStickX = 0;

        Assert.Equal(PointerControlMode.VirtualCursor, core.ControlMode);
        Assert.True(core.VirtualCursorPosition.X > initialPos.X);

        // Steer virtual cursor into [0] Increment button bounds using left stick.
        ConsoleFocusableTarget btn0 = FindTargetByValue(core, "0");
        MoveVirtualCursorToTarget(core, host, btn0);
        Assert.True(btn0.Bounds.Contains(core.VirtualCursorPosition.X, core.VirtualCursorPosition.Y));

        // Confirm with A while in VirtualCursor mode -> FLAG:0 increments.
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(1L, GetFlag(core, 0));

        // Pressing D-pad snaps seamlessly back to Focus mode.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);
        Assert.NotNull(core.FocusedTarget);
    }

    [Fact]
    public void PointerTap_ActivatesButton_AndMouseWheelScrolls()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("pointer_wheel");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Scroll up via mouse wheel, then back down.
        Assert.True(core.Engine!.ConsoleBuffer.MaxScrollOffsetLines > 0);
        host.MouseWheelUp = 2;
        core.RunFrame();
        host.MouseWheelUp = 0;
        Assert.True(core.Engine.ConsoleBuffer.ScrollOffsetLines > 0);

        host.MouseWheelDown = 10;
        core.RunFrame();
        host.MouseWheelDown = 0;
        Assert.Equal(0, core.Engine.ConsoleBuffer.ScrollOffsetLines);

        // Tap [0] Increment via RETRO_DEVICE_POINTER press + release.
        ConsoleFocusableTarget btn0 = FindTargetByValue(core, "0");
        host.SetPointerLogical(btn0.ActivationPoint.X, btn0.ActivationPoint.Y, ViewportWidth, ViewportHeight, pressed: true);
        core.RunFrame();
        Assert.Equal(PointerControlMode.HostPointer, core.ControlMode);

        host.SetPointerLogical(btn0.ActivationPoint.X, btn0.ActivationPoint.Y, ViewportWidth, ViewportHeight, pressed: false);
        core.RunFrame();

        Assert.Equal(1L, GetFlag(core, 0));
    }

    [Fact]
    public void KeyboardCallback_IngestsUtf32CjkCharacters_ForInputs()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("kbd_utf32");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Click [1] Enter Name to enter INPUTS.
        TapPointerOnButton(core, host, "1");
        Assert.Equal(InputRequestKind.StringValue, core.Engine!.PendingInputRequest?.Kind);

        // Send UTF-32 codepoints for "小明" + "アリス" + Return.
        foreach (Rune rune in "小明アリス".EnumerateRunes())
        {
            core.EnqueueKeyboardEvent(down: true, keycode: LibretroAbi.KeyUnknown, character: (uint)rune.Value, modifiers: LibretroAbi.ModNone);
        }

        core.EnqueueKeyboardEvent(down: true, keycode: LibretroAbi.KeyReturn, character: 0, modifiers: LibretroAbi.ModNone);
        core.RunFrame();

        Assert.Equal("小明アリス", GetStr(core, 0));
        Assert.False(core.OnScreenKeyboard.IsOpen);
    }

    [Fact]
    public void Osk_AutoOpensOnStringInput_TypesAndSubmits_AndSupportsPresetsFile()
    {
        using var ws = new TempWorkspace();
        string presetsDir = Path.Combine(ws.SystemDir, "hypera");
        Directory.CreateDirectory(presetsDir);
        File.WriteAllText(
            Path.Combine(presetsDir, "presets.txt"),
            "# Presets\n主人公\nAlice\n勇者\n",
            Encoding.UTF8);

        string hepPath = ws.CreateHep("osk_presets");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.Equal(["主人公", "Alice", "勇者"], core.OnScreenKeyboard.Presets);
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Trigger [1] Enter Name -> OSK auto-opens on Lower tab.
        TapPointerOnButton(core, host, "1");
        Assert.True(core.OnScreenKeyboard.IsOpen);
        Assert.Equal(OskTab.Lower, core.OnScreenKeyboard.ActiveTab);

        // D-pad Down -> (1, 0) 'q', press A -> "q"; Right -> 'w', press A -> "qw"; X -> Backspace -> "q".
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal("q", core.PendingInputText);

        TapJoypad(core, host, LibretroAbi.JoypadRight);
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal("qw", core.PendingInputText);

        TapJoypad(core, host, LibretroAbi.JoypadX);
        Assert.Equal("q", core.PendingInputText);

        // Navigate to action row -> "NAME" tab (row 4, col 7: 123/#+=/拼/あ/SPACE/BS/CLR/NAME) and open Presets tab.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        for (int i = 0; i < 6; i++)
        {
            TapJoypad(core, host, LibretroAbi.JoypadRight);
        }

        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(OskTab.Presets, core.OnScreenKeyboard.ActiveTab);

        // Render OSK directly onto an SKSurface to verify zero exceptions during drawing.
        using (var surface = SKSurface.Create(new SKImageInfo(ViewportWidth, ViewportHeight, SKColorType.Bgra8888, SKAlphaType.Premul)))
        {
            Assert.NotNull(surface);
            surface!.Canvas.Clear(SKColors.Transparent);
            SkiaOnScreenKeyboardRenderer.Render(surface.Canvas, core.OnScreenKeyboard, ViewportWidth, ViewportHeight, core.PendingInputText, "INPUTS (text)", null);
        }

        // Select second preset ("Alice") at (0, 1) and submit with Start.
        TapJoypad(core, host, LibretroAbi.JoypadRight);
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal("qAlice", core.PendingInputText);

        TapJoypad(core, host, LibretroAbi.JoypadStart);
        Assert.Equal("qAlice", GetStr(core, 0));
        Assert.False(core.OnScreenKeyboard.IsOpen);
    }

    [Fact]
    public void Win32ImeDialog_ManualAndAutoModes_SubmitTextViaCallback()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("win32_ime");
        var host = ws.CreateHost();

        int dialogCalls = 0;
        host.NativeImeDialogHandler = (_, _, _) =>
        {
            dialogCalls++;
            return "勇者太郎";
        };

        using var core = new HyperaLibretroCore(host);
        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // 1. Manual mode (default): entering INPUTS opens OSK without calling NativeImeDialogHandler automatically.
        TapPointerOnButton(core, host, "1");
        Assert.Equal(0, dialogCalls);
        Assert.True(core.OnScreenKeyboard.IsOpen);

        if (Win32TextInputDialog.IsSupported)
        {
            // Navigate on Lower tab (without presets) to row 4, col 7 ("IME": 123/#+=/拼/あ/SPACE/BS/CLR/IME) and press A.
            for (int r = 0; r < 4; r++)
            {
                TapJoypad(core, host, LibretroAbi.JoypadDown);
            }

            for (int c = 0; c < 7; c++)
            {
                TapJoypad(core, host, LibretroAbi.JoypadRight);
            }

            TapJoypad(core, host, LibretroAbi.JoypadA);
            Assert.Equal(1, dialogCalls);
            Assert.Equal("勇者太郎", GetStr(core, 0));
            Assert.False(core.OnScreenKeyboard.IsOpen);
        }
        else
        {
            core.OnScreenKeyboard.Close();
        }

        // Verify direct OpenNativeIme action path as well.
        var osk = new OskSession(EmbeddedOskCandidateEngine.Shared) { NativeImeAvailable = true };
        osk.Open(OskTab.Lower);
        for (int r = 0; r < 4; r++) osk.MoveCursor(1, 0);
        for (int c = 0; c < 7; c++) osk.MoveCursor(0, 1);
        OskAction imeAction = osk.ActivateSelected();
        Assert.Equal(OskActionKind.OpenNativeIme, imeAction.Kind);

        // 2. Auto mode: hypera_win32_ime_dialog = "auto" presents the prompt screen FIRST (2-frame defer)
        //    so the user sees "ENTER NAME" before the blocking Win32 modal dialog appears, includes console
        //    context in the dialog prompt, drains residual queued keystrokes, and applies text immediately.
        host.Variables[CoreOptions.KeyWin32ImeDialog] = "auto";
        host.VariablesUpdated = true;
        string? capturedPrompt = null;
        int videoFramesAtDialogTime = 0;
        host.NativeImeDialogHandler = (_, prompt, _) =>
        {
            dialogCalls++;
            capturedPrompt = prompt;
            videoFramesAtDialogTime = host.VideoFramesSubmitted;
            // Simulate a residual Return key event arriving while modal runs.
            core.EnqueueKeyboardEvent(true, LibretroAbi.KeyReturn, 0, 0);
            return "艾莉丝";
        };
        core.RunFrame();

        if (Win32TextInputDialog.IsSupported)
        {
            int callsBefore = dialogCalls;
            int framesBefore = host.VideoFramesSubmitted;
            TapPointerOnButton(core, host, "1");

            // Must NOT block on the very frame that entered INPUTS; the new prompt frame must be rendered first.
            Assert.Equal(callsBefore, dialogCalls);
            Assert.True(host.VideoFramesSubmitted > framesBefore);

            // Let RetroArch swap the presented prompt frames (3-frame defer for triple buffering),
            // then modal opens and submits immediately.
            core.RunFrame();
            core.RunFrame();
            core.RunFrame();
            core.RunFrame();

            Assert.Equal(callsBefore + 1, dialogCalls);
            Assert.True(videoFramesAtDialogTime > framesBefore);
            Assert.NotNull(capturedPrompt);
            Assert.Contains("ENTER NAME", capturedPrompt, StringComparison.Ordinal);
            Assert.Equal("艾莉丝", GetStr(core, 0));
            Assert.False(core.OnScreenKeyboard.IsOpen);
            Assert.Equal(InputRequestKind.IntValue, core.Engine!.PendingInputRequest?.Kind);
        }
    }

    [Fact]
    public void HostPointer_RendersSoftwareCursor_AndRespectsPointerCursorOption()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("host_cursor");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Pick an empty black corner near top-right where no console text is drawn.
        const int probeX = 720;
        const int probeY = 40;
        Assert.False(HasBrightPixelInPatch(host.LastFrameBgra, host.LastFrameWidth, host.LastFrameHeight, probeX, probeY, 16, 22));

        // Move host pointer to (probeX, probeY): auto mode draws the white software arrow cursor.
        host.SetPointerLogical(probeX, probeY, ViewportWidth, ViewportHeight, pressed: false);
        core.RunFrame();
        Assert.Equal(PointerControlMode.HostPointer, core.ControlMode);
        Assert.True(HasBrightPixelInPatch(host.LastFrameBgra, host.LastFrameWidth, host.LastFrameHeight, probeX, probeY, 16, 22));

        // Switching to D-pad Focus hides the host pointer cursor.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        Assert.Equal(PointerControlMode.Focus, core.ControlMode);
        Assert.False(HasBrightPixelInPatch(host.LastFrameBgra, host.LastFrameWidth, host.LastFrameHeight, probeX, probeY, 16, 22));

        // Moving pointer again brings it back; going offscreen hides it cleanly.
        host.SetPointerLogical(probeX + 4, probeY + 2, ViewportWidth, ViewportHeight, pressed: false);
        core.RunFrame();
        Assert.True(HasBrightPixelInPatch(host.LastFrameBgra, host.LastFrameWidth, host.LastFrameHeight, probeX + 4, probeY + 2, 16, 22));

        host.PointerOffscreen = true;
        core.RunFrame();
        Assert.False(HasBrightPixelInPatch(host.LastFrameBgra, host.LastFrameWidth, host.LastFrameHeight, probeX + 4, probeY + 2, 16, 22));

        // virtual_only hides host pointer cursor while still allowing left-stick virtual cursor.
        host.PointerOffscreen = false;
        host.Variables[CoreOptions.KeyPointerCursor] = "virtual_only";
        host.VariablesUpdated = true;
        host.SetPointerLogical(probeX, probeY, ViewportWidth, ViewportHeight, pressed: false);
        core.RunFrame();
        Assert.False(HasBrightPixelInPatch(host.LastFrameBgra, host.LastFrameWidth, host.LastFrameHeight, probeX, probeY, 16, 22));
    }

    [Fact]
    public void GamepadB_SkipsMultipleConsecutiveWaits_WithoutConfirmingInput()
    {
        const string multiWaitErb = """
            @SYSTEM_TITLE
            FLAG:0 = 0
            JUMP MENU

            @MENU
            PRINTFORML VAL={FLAG:0}
            PRINTBUTTON "[0] MultiWait", 0
            PRINTL
            INPUT
            IF RESULT == 0
                FLAG:0 = 1
                PRINTW STEP_1
                FLAG:0 = 2
                PRINTW STEP_2
                FLAG:0 = 3
                PRINTW STEP_3
                FLAG:0 = 4
            ENDIF
            JUMP MENU
            """;

        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("multi_wait", multiWaitErb);
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Focus [0] with D-pad; pressing B on INPUT must NOT confirm [0].
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        Assert.Equal("0", core.FocusedTarget?.DisplayValue);
        TapJoypad(core, host, LibretroAbi.JoypadB);
        Assert.Equal(0L, GetFlag(core, 0));
        Assert.Equal(InputRequestKind.IntValue, core.Engine!.PendingInputRequest?.Kind);

        // Confirm [0] with A -> stops at PRINTW STEP_1 (FLAG:0 == 1).
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(1L, GetFlag(core, 0));
        Assert.Equal(InputRequestKind.AnyKey, core.Engine.PendingInputRequest?.Kind);

        // Single A press advances ONLY one WAIT -> stops at STEP_2 (FLAG:0 == 2).
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(2L, GetFlag(core, 0));
        Assert.Equal(InputRequestKind.AnyKey, core.Engine.PendingInputRequest?.Kind);

        // Pressing/holding B acts like right mouse button -> skips ALL remaining WAITs straight to INPUT (FLAG:0 == 4)!
        host.JoypadBits = 1u << (int)LibretroAbi.JoypadB;
        core.RunFrame();
        host.JoypadBits = 0;
        core.RunFrame();
        Assert.Equal(4L, GetFlag(core, 0));
        Assert.Equal(InputRequestKind.IntValue, core.Engine.PendingInputRequest?.Kind);

        // Pressing B to close OSK while on a WAIT must NOT accidentally trigger skip while held.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        TapJoypad(core, host, LibretroAbi.JoypadA); // back at STEP_1 (FLAG:0 == 1)
        Assert.Equal(1L, GetFlag(core, 0));
        TapJoypad(core, host, LibretroAbi.JoypadSelect); // open OSK
        Assert.True(core.OnScreenKeyboard.IsOpen);
        host.JoypadBits = 1u << (int)LibretroAbi.JoypadB;
        core.RunFrame(); // closes OSK
        core.RunFrame(); // still held, must remain suppressed until released!
        host.JoypadBits = 0;
        core.RunFrame();
        Assert.False(core.OnScreenKeyboard.IsOpen);
        Assert.Equal(1L, GetFlag(core, 0));
    }

    [Fact]
    public void SaveState_EpochCache_ReusesBytesWhenIdle_InvalidatesOnMutation_AndWarnsOnRapidRewind()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("epoch_cache");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // First serialize captures snapshot; repeated idle calls return byte-identical cached payload.
        nuint sz1 = core.GetSerializeSize();
        byte[] buf1 = new byte[(int)sz1];
        Assert.True(core.Serialize(buf1));

        // D-pad focus change does not mutate VM state -> exact same cached bytes (same SavedAtUtc!).
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        core.RunFrame();
        nuint sz2 = core.GetSerializeSize();
        byte[] buf2 = new byte[(int)sz2];
        Assert.True(core.Serialize(buf2));
        Assert.Equal(buf1, buf2);

        // Repeated rapid calls every 5 frames trigger a single rewind warning OSD message.
        host.OsdMessages.Clear();
        for (int burst = 0; burst < 4; burst++)
        {
            for (int f = 0; f < 5; f++) core.RunFrame();
            nuint szB = core.GetSerializeSize();
            byte[] bufB = new byte[(int)szB];
            Assert.True(core.Serialize(bufB));
        }

        Assert.Single(host.OsdMessages, m => m.Message.Contains("Rewind", StringComparison.OrdinalIgnoreCase));

        // Confirming [0] mutates FLAG:0 -> epoch increments -> fresh snapshot differs from buf1.
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(1L, GetFlag(core, 0));
        nuint sz3 = core.GetSerializeSize();
        byte[] buf3 = new byte[(int)sz3];
        Assert.True(core.Serialize(buf3));
        Assert.NotEqual(buf1, buf3);

        // Managed context (4) is rejected cleanly.
        host.SavestateContext = LibretroAbi.SavestateContextSameInstanceManaged;
        Assert.Equal((nuint)0, core.GetSerializeSize());
        Assert.False(core.Serialize(buf3));
    }

    private static bool HasBrightPixelInPatch(byte[]? bgra, uint width, uint height, int x0, int y0, int w, int h)
    {
        if (bgra is null || bgra.Length == 0 || width == 0 || height == 0)
        {
            return false;
        }

        int maxX = Math.Min((int)width, x0 + w);
        int maxY = Math.Min((int)height, y0 + h);
        for (int y = Math.Max(0, y0); y < maxY; y++)
        {
            int row = y * (int)width * 4;
            for (int x = Math.Max(0, x0); x < maxX; x++)
            {
                int idx = row + (x * 4);
                if (bgra[idx] > 180 || bgra[idx + 1] > 180 || bgra[idx + 2] > 180)
                {
                    return true;
                }
            }
        }

        return false;
    }

    [Fact]
    public void SaveState_RoundTrip_RestoresExactVmState_AndRejectsRunaheadAndCorruptData()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("savestate_v1");
        string hepPathV2 = ws.CreateHep("savestate_v2", DefaultMenuErb.Replace("INIT", "INIT_V2", StringComparison.Ordinal));
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Increment FLAG:0 to 2.
        TapPointerOnButton(core, host, "0");
        TapPointerOnButton(core, host, "0");
        Assert.Equal(2L, GetFlag(core, 0));

        // Capture .hss save state.
        nuint size = core.GetSerializeSize();
        Assert.True(size > 0);
        byte[] stateBytes = new byte[(int)size];
        Assert.True(core.Serialize(stateBytes));

        // Verify too-small destination buffer fails safely.
        byte[] tooSmall = new byte[Math.Max(1, stateBytes.Length - 1)];
        Assert.False(core.Serialize(tooSmall));

        // Increment FLAG:0 further to 5.
        for (int i = 0; i < 3; i++)
        {
            TapPointerOnButton(core, host, "0");
        }

        Assert.Equal(5L, GetFlag(core, 0));

        // Round-trip restore back to FLAG:0 == 2.
        Assert.True(core.Unserialize(stateBytes));
        core.RunFrame();
        Assert.Equal(2L, GetFlag(core, 0));

        // Runahead / rollback contexts must return size 0 and Serialize false.
        host.SavestateContext = LibretroAbi.SavestateContextRunaheadSameInstance;
        core.RunFrame();
        Assert.Equal((nuint)0, core.GetSerializeSize());
        Assert.False(core.Serialize(stateBytes));

        host.SavestateContext = LibretroAbi.SavestateContextRunaheadSameBinary;
        Assert.Equal((nuint)0, core.GetSerializeSize());
        Assert.False(core.Serialize(stateBytes));

        host.SavestateContext = LibretroAbi.SavestateContextRollbackNetplay;
        Assert.Equal((nuint)0, core.GetSerializeSize());
        Assert.False(core.Serialize(stateBytes));

        host.SavestateContext = LibretroAbi.SavestateContextNormal;

        // Corrupt bytes & empty payload must return false and emit OSD warning.
        Assert.False(core.Unserialize(ReadOnlySpan<byte>.Empty));
        host.OsdMessages.Clear();
        byte[] corrupt = new byte[64];
        Array.Fill(corrupt, (byte)0x5A);
        Assert.False(core.Unserialize(corrupt));
        Assert.Contains(host.OsdMessages, m => m.Level == LibretroAbi.LogWarn);

        // Different .hep module fingerprint must be rejected with mismatch OSD message.
        Assert.True(core.LoadGame(hepPathV2));
        core.RunFrame();
        host.OsdMessages.Clear();
        Assert.False(core.Unserialize(stateBytes));
        Assert.Contains(host.OsdMessages, m =>
            m.Level == LibretroAbi.LogWarn &&
            m.Message.Contains("mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UndoButtonX_RevertsPreviousTurn()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("undo_test");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        Assert.Equal(0L, GetFlag(core, 0));
        TapPointerOnButton(core, host, "0");
        Assert.Equal(1L, GetFlag(core, 0));

        host.OsdMessages.Clear();
        TapJoypad(core, host, LibretroAbi.JoypadX);

        Assert.Equal(0L, GetFlag(core, 0));
        Assert.Contains(host.OsdMessages, m => m.Message.Contains("Undo", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AudioMixer_WavPlayback_EmitsNonZeroPcmSamples()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("audio_wav");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Trigger [2] Play Beep -> PLAYSOUND "beep.wav".
        TapPointerOnButton(core, host, "2");

        short maxPeak = 0;
        for (int i = 0; i < 4; i++)
        {
            core.RunFrame();
            if (host.LastAudioPeakAbs > maxPeak)
            {
                maxPeak = host.LastAudioPeakAbs;
            }
        }

        Assert.True(maxPeak > 0, "Expected non-zero 48 kHz PCM audio samples from beep.wav.");

        // Master volume = 0 mutes audio output immediately.
        host.Variables[CoreOptions.KeyAudioVolume] = "0";
        host.VariablesUpdated = true;
        core.RunFrame();
        Assert.Equal((short)0, host.LastAudioPeakAbs);
    }

    [Fact]
    public void Reset_And_RepeatedLoadUnload_InSameProcess_SucceedCleanly()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("lifecycle");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Increment FLAG:0 to 2, then Reset() -> FLAG:0 returns to 0.
        TapPointerOnButton(core, host, "0");
        TapPointerOnButton(core, host, "0");
        Assert.Equal(2L, GetFlag(core, 0));

        host.OsdMessages.Clear();
        core.Reset();
        core.RunFrame();
        Assert.Equal(0L, GetFlag(core, 0));
        Assert.Contains(host.OsdMessages, m => m.Message.Contains("reset", StringComparison.OrdinalIgnoreCase));

        // Verify ResolveSaveDirectory does not duplicate trailing "Hypera" when RetroArch enables core-sorted saves.
        string sortedSaveRoot = Path.Combine(ws.SaveDir, "sorted", "Hypera");
        var sortedHost = ws.CreateHost();
        sortedHost.SaveDirectory = sortedSaveRoot;
        using var sortedCore = new HyperaLibretroCore(sortedHost);
        sortedCore.Initialize();
        Assert.True(sortedCore.LoadGame(hepPath));
        sortedCore.RunFrame();
        TapPointerOnButton(sortedCore, sortedHost, "3");
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(sortedSaveRoot, "lifecycle"), "*.sav", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(sortedSaveRoot, "hypera")));

        // Verify SAVEDATA writes into <saveDir>/hypera/<stem>/ and Wait Test executes cleanly.
        TapPointerOnButton(core, host, "3");
        string expectedSaveDir = Path.Combine(ws.SaveDir, "hypera", "lifecycle");
        Assert.True(Directory.Exists(expectedSaveDir));
        Assert.NotEmpty(Directory.GetFiles(expectedSaveDir, "*.sav", SearchOption.AllDirectories));

        TapPointerOnButton(core, host, "5");
        Assert.Equal(InputRequestKind.AnyKey, core.Engine!.PendingInputRequest?.Kind);
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(10L, GetFlag(core, 0));

        // UnloadGame -> idle frame -> LoadGame -> UnloadGame -> LoadGame.
        core.UnloadGame();
        Assert.False(core.IsGameLoaded);
        core.RunFrame();

        Assert.True(core.LoadGame(hepPath));
        Assert.True(core.IsGameLoaded);
        core.RunFrame();
        TapPointerOnButton(core, host, "0");
        Assert.Equal(1L, GetFlag(core, 0));

        core.UnloadGame();
        Assert.False(core.IsGameLoaded);

        Assert.True(core.LoadGame(hepPath));
        Assert.True(core.IsGameLoaded);
        core.RunFrame();
        Assert.Equal(0L, GetFlag(core, 0));
    }

    [Fact]
    public void CoreOptions_RefreshFrom_ParsesAndClampsValues()
    {
        var opts = new CoreOptions();
        var map = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [CoreOptions.KeyBButton] = "undo",
            [CoreOptions.KeyCursorSpeed] = "999",
            [CoreOptions.KeyFocusWrap] = "disabled",
            [CoreOptions.KeyFocusOutline] = "disabled",
            [CoreOptions.KeyOskAuto] = "text_only",
            [CoreOptions.KeyWin32ImeDialog] = "auto",
            [CoreOptions.KeyTouchLongPress] = "tooltip",
            [CoreOptions.KeyScrollLines] = "-5",
            [CoreOptions.KeyAudioVolume] = "150",
            [CoreOptions.KeySaveStateCompression] = "99",
            [CoreOptions.KeySpriteCacheMb] = "1",
            [CoreOptions.KeyStepBudgetMs] = "not_a_number",
        };

        opts.RefreshFrom(k => map.TryGetValue(k, out string? v) ? v : null);

        Assert.Equal(BButtonBehavior.Undo, opts.BButton);
        Assert.Equal(32f, opts.CursorSpeedPxPerFrame);
        Assert.False(opts.FocusWrapAround);
        Assert.False(opts.ShowFocusOutline);
        Assert.Equal(OskAutoPopupMode.TextOnly, opts.OskAutoPopup);
        Assert.Equal(Win32ImeDialogMode.Auto, opts.Win32ImeDialog);
        Assert.Equal(TouchLongPressBehavior.TooltipPreview, opts.TouchLongPress);
        Assert.Equal(1, opts.ScrollLinesPerStep);
        Assert.Equal(100, opts.MasterAudioVolume);
        Assert.Equal(22, opts.SaveStateCompressionLevel);
        Assert.Equal(16, opts.SpriteCacheBudgetMb);
        Assert.Equal(12, opts.StepBudgetMs);
    }

    [Fact]
    public void OnScreenKeyboard_DirectHitTestAndLayout_AllTabsRenderCleanly()
    {
        var osk = new OskSession(EmbeddedOskCandidateEngine.Shared) { NativeImeAvailable = true };
        osk.SetPresets(Enumerable.Range(1, 15).Select(i => $"Preset_{i}"));

        using var surface = SKSurface.Create(new SKImageInfo(ViewportWidth, ViewportHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        foreach (OskTab tab in Enum.GetValues<OskTab>())
        {
            osk.Open(tab);
            Assert.True(osk.IsOpen);
            Assert.Equal(tab, osk.ActiveTab);

            surface!.Canvas.Clear(SKColors.Transparent);
            SkiaOnScreenKeyboardRenderer.Render(surface.Canvas, osk, ViewportWidth, ViewportHeight, "ABCあいう", "Prompt", null);
            surface.Canvas.Flush();

            using SKPixmap pix = surface.PeekPixels();
            Assert.True(HasNonBlackPixels(pix.GetPixelSpan()), $"Tab {tab} rendered empty surface.");
        }

        surface!.Canvas.Clear(SKColors.Transparent);
        SkiaOnScreenKeyboardRenderer.RenderCompactInputBar(surface.Canvas, ViewportWidth, ViewportHeight, "Buffer", "Hint", null);

        // Numpad hit-test & pointer click check.
        osk.Open(OskTab.Numpad);
        Assert.False(SkiaOnScreenKeyboardRenderer.ContainsPoint(osk, 5f, 5f, ViewportWidth, ViewportHeight));
        Assert.True(SkiaOnScreenKeyboardRenderer.ContainsPoint(osk, ViewportWidth * 0.5f, ViewportHeight - 40f, ViewportWidth, ViewportHeight));

        // Find a key inside Numpad panel by scanning grid centers.
        OskAction? hitKeyAction = null;
        for (float y = ViewportHeight - 250f; y < ViewportHeight - 20f && hitKeyAction is null; y += 20f)
        {
            for (float x = 250f; x < 550f; x += 25f)
            {
                OskHitResult hit = SkiaOnScreenKeyboardRenderer.HitTest(osk, x, y, ViewportWidth, ViewportHeight);
                if (hit.Kind == OskHitKind.Key)
                {
                    OskAction act = SkiaOnScreenKeyboardRenderer.ApplyHit(osk, hit);
                    if (act.Kind == OskActionKind.InputText)
                    {
                        hitKeyAction = act;
                        break;
                    }
                }
            }
        }

        Assert.NotNull(hitKeyAction);
        Assert.False(string.IsNullOrEmpty(hitKeyAction!.Value.Text));

        // Hiragana dakuten voicing toggle transforms "か" -> "が" (starts IME composition).
        osk.Open(OskTab.Hiragana);
        osk.MoveCursor(-1, 0); // row 5 (action row)
        osk.MoveCursor(0, 3);  // col 3 ("゛")
        Assert.Equal(OskActionKind.None, osk.ActivateSelected().Kind);
        osk.MoveCursor(1, 0);  // wrap to row 0
        osk.MoveCursor(0, -2); // col 1 ("が")
        OskAction dakutenChar = osk.ActivateSelected();
        Assert.Equal(OskActionKind.CompositionChanged, dakutenChar.Kind);
        Assert.Equal("が", osk.CompositionText);
    }

    [Fact]
    public void TrilingualOsk_PinyinAndJapaneseKana_CandidateSelection_AndBCancelDoesNotLeakSkip()
    {
        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("trilingual_osk");
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // Enter [1] Enter Name (INPUTS) -> OSK auto-opens.
        TapPointerOnButton(core, host, "1");
        Assert.True(core.OnScreenKeyboard.IsOpen);

        // 1. Chinese Pinyin: "xiaoming" -> select "小明" via gamepad candidate bar + A.
        Assert.True(core.OnScreenKeyboard.SwitchTab(OskTab.Pinyin));
        core.OnScreenKeyboard.TypeText("xiaoming");
        Assert.Contains("小明", core.OnScreenKeyboard.Candidates);
        int xmIndex = core.OnScreenKeyboard.Candidates.ToList().IndexOf("小明");
        TapJoypad(core, host, LibretroAbi.JoypadUp); // row 0 -> candidate bar
        Assert.True(core.OnScreenKeyboard.InCandidateBar);
        for (int i = 0; i < xmIndex; i++)
        {
            TapJoypad(core, host, LibretroAbi.JoypadRight);
        }

        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal("小明", core.PendingInputText);
        Assert.False(core.OnScreenKeyboard.HasComposition);

        // 2. Japanese Hiragana: "ゆうしゃ" -> select "勇者" via gamepad candidate bar + A.
        Assert.True(core.OnScreenKeyboard.SwitchTab(OskTab.Hiragana));
        core.OnScreenKeyboard.TypeText("ゆうしゃ");
        Assert.Contains("勇者", core.OnScreenKeyboard.Candidates);
        int ysIndex = core.OnScreenKeyboard.Candidates.ToList().IndexOf("勇者");
        TapJoypad(core, host, LibretroAbi.JoypadUp);
        Assert.True(core.OnScreenKeyboard.InCandidateBar);
        for (int i = 0; i < ysIndex; i++)
        {
            TapJoypad(core, host, LibretroAbi.JoypadRight);
        }

        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal("小明勇者", core.PendingInputText);

        // 3. B clears uncommitted composition FIRST (OSK remains open), second B closes OSK preserving committed buffer!
        core.OnScreenKeyboard.TypeText("さくら");
        Assert.True(core.OnScreenKeyboard.HasComposition);
        host.JoypadBits = 1u << (int)LibretroAbi.JoypadB;
        core.RunFrame(); // clears "さくら", keeps OSK open
        Assert.True(core.OnScreenKeyboard.IsOpen);
        Assert.False(core.OnScreenKeyboard.HasComposition);
        Assert.Equal("小明勇者", core.PendingInputText);
        Assert.False(core.Engine!.IsMouseSkip);
        host.JoypadBits = 0;
        core.RunFrame();

        // Second B closes OSK while keeping committed buffer and suppressing skip while held
        host.JoypadBits = 1u << (int)LibretroAbi.JoypadB;
        core.RunFrame(); // closes OSK
        core.RunFrame(); // held — must NOT trigger IsMouseSkip
        Assert.False(core.OnScreenKeyboard.IsOpen);
        Assert.Equal("小明勇者", core.PendingInputText);
        Assert.False(core.Engine.IsMouseSkip);
        host.JoypadBits = 0;
        core.RunFrame();

        // Submit via Start -> STR:0 == "小明勇者".
        TapJoypad(core, host, LibretroAbi.JoypadStart);
        Assert.Equal("小明勇者", GetStr(core, 0));

        // 4. Verify external override directory system/hypera/ime/zh_pinyin.hime takes precedence!
        string imeOverrideDir = Path.Combine(ws.SystemDir, "hypera", "ime");
        Directory.CreateDirectory(imeOverrideDir);
        using (FileStream fs = File.Create(Path.Combine(imeOverrideDir, EmbeddedOskCandidateEngine.ZhPinyinFileName)))
        {
            HimeDictionaryCodec.Write(fs, OskLanguage.ChinesePinyin, [new("custom", ["外置词"])]);
        }

        using var overrideCore = new HyperaLibretroCore(host);
        overrideCore.Initialize();
        overrideCore.OnScreenKeyboard.Open(OskTab.Pinyin);
        overrideCore.OnScreenKeyboard.TypeText("custom");
        Assert.Equal(["外置词"], overrideCore.OnScreenKeyboard.Candidates);
    }

    [Fact]
    public void TrilingualOsk_BButtonClosingCompositionOnWait_DoesNotLeakSkip()
    {
        const string waitErb = """
            @SYSTEM_TITLE
            FLAG:0 = 1
            PRINTL STEP_1
            WAIT
            FLAG:0 = 2
            PRINTL STEP_2
            WAIT
            QUIT
            """;

        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("osk_wait_skip_guard", waitErb);
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();
        Assert.Equal(1L, GetFlag(core, 0));

        // Open OSK on WAIT, start Pinyin composition, hold B to clear composition -> wait must not skip!
        core.OnScreenKeyboard.Open(OskTab.Pinyin);
        core.OnScreenKeyboard.TypeText("ni");
        Assert.True(core.OnScreenKeyboard.CandidatePageCount >= 2);
        TapJoypad(core, host, LibretroAbi.JoypadR);
        Assert.Equal(1, core.OnScreenKeyboard.CandidatePage);
        TapJoypad(core, host, LibretroAbi.JoypadL);
        Assert.Equal(0, core.OnScreenKeyboard.CandidatePage);

        host.JoypadBits = 1u << (int)LibretroAbi.JoypadB;
        core.RunFrame(); // clears composition
        core.RunFrame(); // held
        Assert.True(core.OnScreenKeyboard.IsOpen);
        Assert.False(core.OnScreenKeyboard.HasComposition);
        Assert.Equal(1L, GetFlag(core, 0));
        host.JoypadBits = 0;
        core.RunFrame();

        // Hold B again to close OSK -> WAIT must STILL not skip until B is released!
        host.JoypadBits = 1u << (int)LibretroAbi.JoypadB;
        core.RunFrame(); // closes OSK
        core.RunFrame(); // held
        Assert.False(core.OnScreenKeyboard.IsOpen);
        Assert.Equal(1L, GetFlag(core, 0));
        Assert.False(core.Engine!.IsMouseSkip);
        host.JoypadBits = 0;
        core.RunFrame();
    }

    [Fact]
    public void ButtonOnlyInput_BinputAndBinputs_SuppressesOskSelectAndAutoPopup()
    {
        const string binputErb = """
            @SYSTEM_TITLE
            FLAG:0 = 0
            STR:0 =
            PRINTBUTTON "[1] Next", 1
            PRINTL
            BINPUT
            FLAG:0 = RESULT
            PRINTBUTTON "[GO] Finish", "GO"
            PRINTL
            BINPUTS
            STR:0 = %RESULTS%
            QUIT
            """;

        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("binput_osk_guard", binputErb);
        var host = ws.CreateHost();
        host.Variables[CoreOptions.KeyWin32ImeDialog] = "auto";
        int imeCalls = 0;
        host.NativeImeDialogHandler = (_, _, _) => { imeCalls++; return "SHOULD_NOT_RUN"; };

        using var core = new HyperaLibretroCore(host);
        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // 1. BINPUT: IsButtonOnly == true, Select must NOT open OSK.
        Assert.True(core.Engine!.PendingInputRequest?.IsButtonOnly);
        Assert.False(core.OnScreenKeyboard.IsOpen);
        TapJoypad(core, host, LibretroAbi.JoypadSelect);
        Assert.False(core.OnScreenKeyboard.IsOpen);

        // Focus & activate [1] via D-pad + A to advance into BINPUTS.
        TapJoypad(core, host, LibretroAbi.JoypadDown);
        TapJoypad(core, host, LibretroAbi.JoypadA);
        Assert.Equal(1L, GetFlag(core, 0));

        // 2. BINPUTS: IsButtonOnly == true, auto Win32 IME dialog & OSK suppressed; Select must NOT open OSK.
        Assert.True(core.Engine.PendingInputRequest?.IsButtonOnly);
        for (int i = 0; i < 5; i++) core.RunFrame();
        Assert.Equal(0, imeCalls);
        Assert.False(core.OnScreenKeyboard.IsOpen);
        TapJoypad(core, host, LibretroAbi.JoypadSelect);
        Assert.False(core.OnScreenKeyboard.IsOpen);

        // If OSK was force-opened, Select can still close it.
        core.OnScreenKeyboard.Open(OskTab.Lower);
        TapJoypad(core, host, LibretroAbi.JoypadSelect);
        Assert.False(core.OnScreenKeyboard.IsOpen);
    }

    [Fact]
    public void ManagedAudioDecoders_SniffHeadersAndRejectEmpty()
    {
        var mp3 = new Mp3StreamDecoder();
        var ogg = new OggVorbisStreamDecoder();

        Assert.True(mp3.CanDecode(AudioContainerFormat.Mp3, []));
        Assert.True(mp3.CanDecode(AudioContainerFormat.Unknown, "ID3\x03\x00"u8));
        Assert.True(mp3.CanDecode(AudioContainerFormat.Unknown, [0xFF, 0xFB, 0x90, 0x00]));
        Assert.False(mp3.CanDecode(AudioContainerFormat.Wav, "RIFF"u8));

        Assert.True(ogg.CanDecode(AudioContainerFormat.Ogg, []));
        Assert.True(ogg.CanDecode(AudioContainerFormat.Unknown, "OggS\x00\x02"u8));
        Assert.False(ogg.CanDecode(AudioContainerFormat.Wav, "RIFF"u8));

        Assert.Throws<InvalidDataException>(() => mp3.Decode([], 48_000));
        Assert.Throws<InvalidDataException>(() => ogg.Decode([], 48_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => mp3.Decode([1, 2, 3], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ogg.Decode([1, 2, 3], -1));

        IReadOnlyList<Hypera.Audio.IAudioStreamDecoder> extra = AudioDecoderFactory.CreateExtraDecoders();
        Assert.Contains(extra, static d => d is Mp3StreamDecoder);
        Assert.Contains(extra, static d => d is OggVorbisStreamDecoder);
    }

    private static void TapJoypad(HyperaLibretroCore core, FakeLibretroHost host, uint joypadButtonId)
    {
        host.SetJoypadButton(joypadButtonId, true);
        core.RunFrame();
        host.SetJoypadButton(joypadButtonId, false);
        core.RunFrame();
    }

    private static void TapPointerOnButton(HyperaLibretroCore core, FakeLibretroHost host, string buttonValue)
    {
        ConsoleFocusableTarget target = FindTargetByValue(core, buttonValue);
        host.SetPointerLogical(target.ActivationPoint.X, target.ActivationPoint.Y, ViewportWidth, ViewportHeight, pressed: true);
        core.RunFrame();
        host.SetPointerLogical(target.ActivationPoint.X, target.ActivationPoint.Y, ViewportWidth, ViewportHeight, pressed: false);
        core.RunFrame();
    }

    private static void MoveVirtualCursorToTarget(HyperaLibretroCore core, FakeLibretroHost host, ConsoleFocusableTarget target)
    {
        float targetX = target.ActivationPoint.X;
        float targetY = target.ActivationPoint.Y;

        for (int frame = 0; frame < 180; frame++)
        {
            LogicalPoint cur = core.VirtualCursorPosition;
            if (target.Bounds.Contains(cur.X, cur.Y))
            {
                break;
            }

            float dx = targetX - cur.X;
            float dy = targetY - cur.Y;
            float dist = MathF.Sqrt((dx * dx) + (dy * dy));
            if (dist < 1f)
            {
                break;
            }

            float nx = dx / dist;
            float ny = dy / dist;
            host.LeftStickX = (short)Math.Clamp(MathF.Round(nx * 26000f), -32767, 32767);
            host.LeftStickY = (short)Math.Clamp(MathF.Round(ny * 26000f), -32767, 32767);
            core.RunFrame();
        }

        host.LeftStickX = 0;
        host.LeftStickY = 0;
    }

    private static ConsoleFocusableTarget FindTargetByValue(HyperaLibretroCore core, string displayValue)
    {
        EmueraEngine engine = core.Engine ?? throw new InvalidOperationException("Engine is not loaded.");
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene(
            hoveredCbgButtonValue: null,
            hoveredButton: null,
            elapsedAnimationMs: engine.ElapsedAnimationMs);
        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(
            scene,
            engine.Graphics,
            engine.Sprites,
            filterOccluded: true);
        return targets.First(t => string.Equals(t.DisplayValue, displayValue, StringComparison.Ordinal));
    }

    [Fact]
    public void MouseParity_RightAndMiddleClick_WorkForInputMouseKeyAndMouseExtended_WithoutEnablingSkip()
    {
        const string erb = """
            @SYSTEM_TITLE
            PRINTBUTTON "[10] PickMe", 10
            PRINTL
            INPUTMOUSEKEY
            FLAG:0 = RESULT:0
            FLAG:1 = RESULT:1
            FLAG:2 = MOUSEX()
            FLAG:3 = MOUSEY()
            PRINTBUTTON "[10] PickMe", 10
            PRINTL
            TINPUT 5000, 99, 0, "", 1
            FLAG:4 = RESULT:0
            FLAG:5 = RESULT:1
            PRINTBUTTON "[10] PickMe", 10
            PRINTL
            INPUT
            FLAG:6 = RESULT:0
            INPUT
            """;

        using var ws = new TempWorkspace();
        string hepPath = ws.CreateHep("mouse_parity", erb);
        var host = ws.CreateHost();
        using var core = new HyperaLibretroCore(host);

        core.Initialize();
        Assert.True(core.LoadGame(hepPath));
        core.RunFrame();

        // 1. INPUTMOUSEKEY: right-click should submit 0x200000 and NOT enable IsMouseSkip.
        Assert.Equal(InputRequestKind.MouseClick, core.Engine!.PendingInputRequest?.Kind);
        host.SetPointerLogical(240f, 180f, ViewportWidth, ViewportHeight, pressed: false);
        host.MouseRight = true;
        core.RunFrame();
        Assert.False(core.Engine.IsMouseSkip);
        host.MouseRight = false;
        core.RunFrame();

        Assert.Equal(1L, GetFlag(core, 0));
        Assert.Equal(InputHitTestSlots.MouseButtonRight, GetFlag(core, 1));
        Assert.InRange(GetFlag(core, 2), 238L, 242L);
        Assert.InRange(GetFlag(core, 3), 180L - ViewportHeight - 2L, 180L - ViewportHeight + 2L);

        // 2. TINPUT with MouseExtended=true: middle-click on empty canvas should submit 0x400000.
        Assert.Equal(InputRequestKind.IntValue, core.Engine.PendingInputRequest?.Kind);
        Assert.True(core.Engine.PendingInputRequest?.MouseExtended);
        host.SetPointerLogical(600f, 450f, ViewportWidth, ViewportHeight, pressed: false);
        host.MouseMiddle = true;
        core.RunFrame();
        host.MouseMiddle = false;
        core.RunFrame();

        Assert.Equal(99L, GetFlag(core, 4));
        Assert.Equal(InputHitTestSlots.MouseButtonMiddle, GetFlag(core, 5));

        // 3. Standard INPUT (MouseExtended=false): right-click on button must NOT submit the button,
        // while left-click submits 10.
        Assert.Equal(InputRequestKind.IntValue, core.Engine.PendingInputRequest?.Kind);
        Assert.False(core.Engine.PendingInputRequest?.MouseExtended);
        ConsoleFocusableTarget btn10 = FindTargetByValue(core, "10");
        host.SetPointerLogical(btn10.ActivationPoint.X, btn10.ActivationPoint.Y, ViewportWidth, ViewportHeight, pressed: false);
        host.MouseRight = true;
        core.RunFrame();
        host.MouseRight = false;
        core.RunFrame();
        Assert.Equal(0L, GetFlag(core, 6));

        TapPointerOnButton(core, host, "10");
        Assert.Equal(10L, GetFlag(core, 6));
    }

    private static long GetFlag(HyperaLibretroCore core, int index)
    {
        IVariableStore vars = core.Engine?.Variables ?? throw new InvalidOperationException("Variables unavailable.");
        Assert.True(vars.TryResolveSlot("FLAG", out int slotId));
        return vars.GetInt(slotId, [index]);
    }

    private static string GetStr(HyperaLibretroCore core, int index)
    {
        IVariableStore vars = core.Engine?.Variables ?? throw new InvalidOperationException("Variables unavailable.");
        Assert.True(vars.TryResolveSlot("STR", out int slotId));
        return vars.GetStr(slotId, [index]);
    }

    private static bool HasNonBlackPixels(ReadOnlySpan<byte> bgra)
    {
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            if (bgra[i] != 0 || bgra[i + 1] != 0 || bgra[i + 2] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string RootDir { get; }
        public string SystemDir { get; }
        public string SaveDir { get; }

        public TempWorkspace()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            RootDir = Path.Combine(Path.GetTempPath(), $"hypera_libretro_tests_{Guid.NewGuid():N}");
            SystemDir = Path.Combine(RootDir, "system");
            SaveDir = Path.Combine(RootDir, "saves");
            Directory.CreateDirectory(SystemDir);
            Directory.CreateDirectory(SaveDir);
        }

        public FakeLibretroHost CreateHost() => new()
        {
            SystemDirectory = SystemDir,
            SaveDirectory = SaveDir,
        };

        public string CreateHep(string name, string? erbContent = null)
        {
            string gameDir = Path.Combine(RootDir, $"{name}_src");
            string csvDir = Path.Combine(gameDir, "CSV");
            string erbDir = Path.Combine(gameDir, "ERB");
            string soundDir = Path.Combine(gameDir, "sound");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);
            Directory.CreateDirectory(soundDir);

            File.WriteAllText(
                Path.Combine(csvDir, "GameBase.csv"),
                "コード,4242\r\nバージョン,100\r\nタイトル,Libretro Test Game\r\n作者,HyperaTests\r\n",
                Encoding.UTF8);

            File.WriteAllText(
                Path.Combine(gameDir, "emuera.config"),
                "ウィンドウ幅:800\r\nウィンドウ高さ:600\r\nフォントサイズ:18\r\n一行の高さ:22\r\nセーブデータをsavフォルダ内に作成する:YES\r\n",
                Encoding.UTF8);

            File.WriteAllText(
                Path.Combine(erbDir, "TITLE.ERB"),
                erbContent ?? DefaultMenuErb,
                Encoding.UTF8);

            File.WriteAllBytes(
                Path.Combine(soundDir, "beep.wav"),
                CreateSyntheticWav(sampleRate: 48_000, durationSeconds: 0.25, frequencyHz: 440.0));

            string hepPath = Path.Combine(RootDir, $"{name}.hep");
            using var vfs = new PhysicalDirectoryVfs(gameDir);
            BytecodeModule module = ErbProjectCompiler.Compile(vfs);
            byte[] hebBytes = BytecodeSerializer.Serialize(module);
            HepPackageWriter.PackDirectory(gameDir, hepPath, prebuiltBytecode: hebBytes);
            return hepPath;
        }

        private static byte[] CreateSyntheticWav(int sampleRate, double durationSeconds, double frequencyHz)
        {
            int frames = (int)(sampleRate * durationSeconds);
            const short channels = 2;
            const short bitsPerSample = 16;
            const short blockAlign = channels * (bitsPerSample / 8);
            int dataBytes = frames * blockAlign;
            byte[] wav = new byte[44 + dataBytes];

            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
            "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
            "fmt "u8.CopyTo(wav.AsSpan(12, 4));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * blockAlign);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), blockAlign);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
            "data"u8.CopyTo(wav.AsSpan(36, 4));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);

            for (int f = 0; f < frames; f++)
            {
                double t = (double)f / sampleRate;
                short sample = (short)Math.Round(Math.Sin(2.0 * Math.PI * frequencyHz * t) * 16_000.0);
                int offset = 44 + (f * blockAlign);
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(offset, 2), sample);
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(offset + 2, 2), sample);
            }

            return wav;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootDir))
                {
                    Directory.Delete(RootDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
