using Hypera.Input.Models;
using Hypera.Input.State;
using Hypera.Rendering;
using Xunit;

namespace Hypera.Input.Tests;

public sealed class StatePrimitivesTests
{
    [Fact]
    public void DirectionalRepeater_FiresOnPressEdge_DasAt300Ms_ArrAt83Ms_AndResetsCleanly()
    {
        var rep = new DirectionalRepeater();

        // Press edge triggers immediately
        Assert.True(rep.Update(0, true, 16.0));
        // Before 300ms DAS: no repeat
        Assert.False(rep.Update(0, true, 150.0));
        Assert.False(rep.Update(0, true, 149.0));
        // Reaching 300ms triggers first repeat (remainder 0)
        Assert.True(rep.Update(0, true, 1.0));
        // Before 83ms ARR: no repeat
        Assert.False(rep.Update(0, true, 82.0));
        // Reaching 83ms triggers second repeat
        Assert.True(rep.Update(0, true, 1.0));

        // Release resets state; pressing again fires immediately and restarts DAS
        Assert.False(rep.Update(0, false, 16.0));
        Assert.True(rep.Update(0, true, 16.0));
        Assert.False(rep.Update(0, true, 100.0));
    }

    [Fact]
    public void DirectionalRepeater_UpdateCardinal_CancelsOpposingAndResetsOnDirectionChange()
    {
        var rep = new DirectionalRepeater();

        Assert.Equal(NavigationDirection.Up, rep.UpdateCardinal(up: true, down: false, left: false, right: false, 16.0));
        Assert.Null(rep.UpdateCardinal(up: true, down: false, left: false, right: false, 200.0));

        // Changing to Right fires immediately and resets Up timer
        Assert.Equal(NavigationDirection.Right, rep.UpdateCardinal(up: false, down: false, left: false, right: true, 16.0));
        Assert.Null(rep.UpdateCardinal(up: false, down: false, left: false, right: true, 100.0));

        // Opposing Left+Right cancel out
        Assert.Null(rep.UpdateCardinal(up: false, down: false, left: true, right: true, 500.0));
    }

    [Fact]
    public void AnalogStickMath_AppliesCircularDeadzoneAndQuadraticCurve()
    {
        // (0.15, 0.15) has radial magnitude ~0.2121 <= 0.22 -> zero
        (float zx, float zy) = AnalogStickMath.ApplyRadialDeadzone(0.15f, 0.15f, 0.22f, quadraticCurve: true);
        Assert.Equal(0f, zx);
        Assert.Equal(0f, zy);

        // (0.20, 0.20) has radial magnitude ~0.2828 > 0.22 -> non-zero
        (float nx, float ny) = AnalogStickMath.ApplyRadialDeadzone(0.20f, 0.20f, 0.22f, quadraticCurve: true);
        Assert.True(nx > 0f && ny > 0f);
        Assert.Equal(nx, ny, precision: 5);

        // Halfway past deadzone (0.61 -> linear 0.5 -> quadratic 0.25)
        (float qx, float qy) = AnalogStickMath.ApplyRadialDeadzone(0.61f, 0f, 0.22f, quadraticCurve: true);
        Assert.Equal(0.25f, qx, precision: 4);
        Assert.Equal(0f, qy);

        // Full rim magnitude clamps to 1.0
        (float fx, float fy) = AnalogStickMath.ApplyRadialDeadzone(1.0f, 1.0f, 0.22f, quadraticCurve: true);
        float mag = MathF.Sqrt((fx * fx) + (fy * fy));
        Assert.Equal(1f, mag, precision: 4);

        // short.MinValue (-32768) clamps cleanly with Y inversion
        (float sx, float sy) = AnalogStickMath.NormalizeInt16Pair(short.MinValue, short.MinValue, 0.22f, quadraticCurve: false, invertY: true);
        Assert.True(sx < 0f && sy > 0f);
        Assert.InRange(MathF.Sqrt((sx * sx) + (sy * sy)), 0.999f, 1.001f);

        // NaN safety
        Assert.Equal((0f, 0f), AnalogStickMath.ApplyRadialDeadzone(float.NaN, 0.5f));
        Assert.Equal(0f, AnalogStickMath.ApplyAxisDeadzone(float.PositiveInfinity));
    }

    [Fact]
    public void PointerGestureTracker_RecognizesTapDragLongPressAndTwoFingerTap()
    {
        var tracker = new PointerGestureTracker();

        // Simple tap
        tracker.BeginPress(100f, 200f, pointerCount: 1);
        (bool lp1, float dy1) = tracker.ContinuePress(102f, 203f, pointerCount: 1, deltaMs: 50.0);
        Assert.False(lp1);
        Assert.Equal(0f, dy1);
        Assert.Equal((true, false, false), tracker.EndPress());

        // Vertical drag-scroll
        tracker.BeginPress(100f, 200f, pointerCount: 1);
        (bool lp2, float dy2) = tracker.ContinuePress(101f, 220f, pointerCount: 1, deltaMs: 32.0);
        Assert.False(lp2);
        Assert.True(tracker.IsDraggingScroll);
        Assert.Equal(20f, dy2, precision: 3);
        Assert.Equal((false, false, false), tracker.EndPress());

        // Long press at 433ms
        tracker.BeginPress(50f, 50f, pointerCount: 1);
        Assert.Equal((false, 0f), tracker.ContinuePress(51f, 51f, pointerCount: 1, deltaMs: 400.0));
        Assert.Equal((true, 0f), tracker.ContinuePress(51f, 51f, pointerCount: 1, deltaMs: 40.0));
        // Only fires edge once
        Assert.Equal((false, 0f), tracker.ContinuePress(51f, 51f, pointerCount: 1, deltaMs: 50.0));
        Assert.Equal((false, false, true), tracker.EndPress());

        // Two-finger tap
        tracker.BeginPress(50f, 50f, pointerCount: 1);
        tracker.ContinuePress(50f, 50f, pointerCount: 2, deltaMs: 60.0);
        Assert.Equal((false, true, false), tracker.EndPress());
    }

    [Fact]
    public void Win32XInputGamepadProvider_TranslatesAllButtonsTriggersAndInvertedY()
    {
        var pad = new Win32XInputGamepadProvider.XInputGamepad
        {
            Buttons = 0x0001 | 0x0002 | 0x0004 | 0x0008 |
                      0x0010 | 0x0020 | 0x0040 | 0x0080 |
                      0x0100 | 0x0200 |
                      0x1000 | 0x2000 | 0x4000 | 0x8000,
            LeftTrigger = 30,
            RightTrigger = 29, // below default threshold 30
            ThumbLX = 32767,
            ThumbLY = 32767,   // XInput +Y is UP -> screen -1.0
            ThumbRX = short.MinValue,
            ThumbRY = short.MinValue, // XInput -Y is DOWN -> screen +1.0
        };

        GamepadStateSnapshot snap = Win32XInputGamepadProvider.TranslateXInputGamepad(in pad, triggerThreshold: 30);
        Assert.True(snap.IsConnected);
        Assert.True(snap.IsDown(GamepadButton.DpadUp));
        Assert.True(snap.IsDown(GamepadButton.DpadDown));
        Assert.True(snap.IsDown(GamepadButton.DpadLeft));
        Assert.True(snap.IsDown(GamepadButton.DpadRight));
        Assert.True(snap.IsDown(GamepadButton.Start));
        Assert.True(snap.IsDown(GamepadButton.Select));
        Assert.True(snap.IsDown(GamepadButton.L3));
        Assert.True(snap.IsDown(GamepadButton.R3));
        Assert.True(snap.IsDown(GamepadButton.L1));
        Assert.True(snap.IsDown(GamepadButton.R1));
        Assert.True(snap.IsDown(GamepadButton.South));
        Assert.True(snap.IsDown(GamepadButton.East));
        Assert.True(snap.IsDown(GamepadButton.West));
        Assert.True(snap.IsDown(GamepadButton.North));
        Assert.True(snap.IsDown(GamepadButton.L2));
        Assert.False(snap.IsDown(GamepadButton.R2));
        Assert.Equal(1f, snap.LeftX, precision: 4);
        Assert.Equal(-1f, snap.LeftY, precision: 4);
        Assert.Equal(-1f, snap.RightX, precision: 4);
        Assert.Equal(1f, snap.RightY, precision: 4);

        // Safe cross-platform factory & active-window gate
        using Win32XInputGamepadProvider? provider = Win32XInputGamepadProvider.TryCreate();
        if (provider is not null)
        {
            provider.SetWindowActive(false);
            Assert.False(provider.TryPoll(out GamepadStateSnapshot inactiveSnap));
            Assert.Equal(GamepadStateSnapshot.Neutral, inactiveSnap);
            provider.Dispose();
            provider.Dispose(); // idempotent
        }
    }
}
