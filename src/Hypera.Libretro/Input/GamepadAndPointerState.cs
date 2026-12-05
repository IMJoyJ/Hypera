using Hypera.Libretro.Core;
using Hypera.Libretro.Native;

namespace Hypera.Libretro.Input;

public enum PointerControlMode : byte
{
    None = 0,
    Focus = 1,
    VirtualCursor = 2,
    HostPointer = 3,
}

internal readonly record struct KeyEventItem(bool Down, uint KeyCode, uint Character, ushort Modifiers);

/// <summary>
/// Per-frame polled snapshot of RetroPad digital buttons, analog sticks, mouse deltas/buttons/wheel,
/// and multi-touch/absolute pointer state.
/// </summary>
public struct LibretroInputFrame
{
    public uint JoypadBits;
    public short LeftStickX;
    public short LeftStickY;
    public short RightStickX;
    public short RightStickY;

    public bool MouseLeft;
    public bool MouseRight;
    public bool MouseMiddle;
    public short MouseWheelUp;
    public short MouseWheelDown;

    public bool PointerHasCoord;
    public bool PointerOffscreen;
    public bool PointerPressed;
    public int PointerCount;
    public short PointerRawX;
    public short PointerRawY;

    public readonly bool IsJoypadDown(uint id) => (JoypadBits & (1u << (int)id)) != 0;

    public static LibretroInputFrame Poll(ILibretroHostCallbacks host)
    {
        var frame = new LibretroInputFrame();
        if (host.SupportsInputBitmasks)
        {
            frame.JoypadBits = (ushort)host.GetInputState(0, LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadMask);
        }
        else
        {
            uint bits = 0;
            for (uint id = 0; id <= LibretroAbi.JoypadR3; id++)
            {
                if (host.GetInputState(0, LibretroAbi.RetroDeviceJoypad, 0, id) != 0)
                {
                    bits |= 1u << (int)id;
                }
            }

            frame.JoypadBits = bits;
        }

        frame.LeftStickX = host.GetInputState(0, LibretroAbi.RetroDeviceAnalog, LibretroAbi.AnalogIndexLeft, LibretroAbi.AnalogIdX);
        frame.LeftStickY = host.GetInputState(0, LibretroAbi.RetroDeviceAnalog, LibretroAbi.AnalogIndexLeft, LibretroAbi.AnalogIdY);
        frame.RightStickX = host.GetInputState(0, LibretroAbi.RetroDeviceAnalog, LibretroAbi.AnalogIndexRight, LibretroAbi.AnalogIdX);
        frame.RightStickY = host.GetInputState(0, LibretroAbi.RetroDeviceAnalog, LibretroAbi.AnalogIndexRight, LibretroAbi.AnalogIdY);

        frame.MouseLeft = host.GetInputState(0, LibretroAbi.RetroDeviceMouse, 0, LibretroAbi.MouseLeft) != 0;
        frame.MouseRight = host.GetInputState(0, LibretroAbi.RetroDeviceMouse, 0, LibretroAbi.MouseRight) != 0;
        frame.MouseMiddle = host.GetInputState(0, LibretroAbi.RetroDeviceMouse, 0, LibretroAbi.MouseMiddle) != 0;
        frame.MouseWheelUp = host.GetInputState(0, LibretroAbi.RetroDeviceMouse, 0, LibretroAbi.MouseWheelUp);
        frame.MouseWheelDown = host.GetInputState(0, LibretroAbi.RetroDeviceMouse, 0, LibretroAbi.MouseWheelDown);

        short px = host.GetInputState(0, LibretroAbi.RetroDevicePointer, 0, LibretroAbi.PointerX);
        short py = host.GetInputState(0, LibretroAbi.RetroDevicePointer, 0, LibretroAbi.PointerY);
        short pressed = host.GetInputState(0, LibretroAbi.RetroDevicePointer, 0, LibretroAbi.PointerPressed);
        short count = host.GetInputState(0, LibretroAbi.RetroDevicePointer, 0, LibretroAbi.PointerCount);
        short offscreen = host.GetInputState(0, LibretroAbi.RetroDevicePointer, 0, LibretroAbi.PointerIsOffscreen);

        frame.PointerRawX = px;
        frame.PointerRawY = py;
        frame.PointerPressed = pressed != 0;
        frame.PointerCount = count > 0 ? count : (pressed != 0 ? 1 : 0);
        frame.PointerOffscreen = offscreen != 0;
        frame.PointerHasCoord = !frame.PointerOffscreen && (frame.PointerPressed || px != 0 || py != 0);
        return frame;
    }
}

/// <summary>
/// Tracks DAS/ARR key repeat timers (Delayed Auto-Shift / Auto-Repeat Rate) for crisp 60Hz menu navigation.
/// </summary>
internal sealed class DirectionalRepeater
{
    private const int InitialDelayFrames = 18; // ~300 ms at 60 fps
    private const int RepeatIntervalFrames = 5; // ~83 ms at 60 fps

    private readonly int[] _heldFrames = new int[4]; // Up, Down, Left, Right

    public bool Update(int index, bool isDown)
    {
        if (!isDown)
        {
            _heldFrames[index] = 0;
            return false;
        }

        int held = ++_heldFrames[index];
        if (held == 1)
        {
            return true;
        }

        if (held >= InitialDelayFrames && (held - InitialDelayFrames) % RepeatIntervalFrames == 0)
        {
            return true;
        }

        return false;
    }

    public void Reset() => Array.Clear(_heldFrames);
}

/// <summary>
/// Stateful tracker for absolute pointer / touchscreen gestures (tap, drag-to-scroll, long-press, two-finger tap).
/// </summary>
internal sealed class PointerGestureTracker
{
    private const float DragThresholdPx = 14f;
    private const int LongPressFrames = 26; // ~433 ms at 60 fps

    public bool WasPressed { get; private set; }
    public bool IsDraggingScroll { get; private set; }
    public bool LongPressTriggered { get; private set; }
    public bool TwoFingerDetected { get; private set; }
    public float DownX { get; private set; }
    public float DownY { get; private set; }
    public float LastX { get; private set; }
    public float LastY { get; private set; }
    public float LastSeenRawX { get; private set; } = float.NaN;
    public float LastSeenRawY { get; private set; } = float.NaN;
    public float ScrollPixelAccumulator { get; set; }
    public int HeldFrames { get; private set; }

    public bool HasRawMoved(short rawX, short rawY)
    {
        bool moved = float.IsNaN(LastSeenRawX)
            ? (rawX != 0 || rawY != 0)
            : (MathF.Abs(rawX - LastSeenRawX) >= 2f || MathF.Abs(rawY - LastSeenRawY) >= 2f);
        if (rawX != 0 || rawY != 0)
        {
            LastSeenRawX = rawX;
            LastSeenRawY = rawY;
        }

        return moved;
    }

    public void BeginPress(float logicalX, float logicalY, int pointerCount)
    {
        WasPressed = true;
        IsDraggingScroll = false;
        LongPressTriggered = false;
        TwoFingerDetected = pointerCount >= 2;
        DownX = logicalX;
        DownY = logicalY;
        LastX = logicalX;
        LastY = logicalY;
        ScrollPixelAccumulator = 0f;
        HeldFrames = 1;
    }

    public (bool BecameLongPress, float DragDeltaY) ContinuePress(float logicalX, float logicalY, int pointerCount)
    {
        HeldFrames++;
        if (pointerCount >= 2)
        {
            TwoFingerDetected = true;
        }

        float dxFromDown = logicalX - DownX;
        float dyFromDown = logicalY - DownY;
        float deltaY = logicalY - LastY;
        LastX = logicalX;
        LastY = logicalY;

        if (!IsDraggingScroll && !LongPressTriggered &&
            MathF.Abs(dyFromDown) >= DragThresholdPx &&
            MathF.Abs(dyFromDown) > MathF.Abs(dxFromDown) * 1.15f)
        {
            IsDraggingScroll = true;
        }

        bool becameLongPress = false;
        if (!IsDraggingScroll && !LongPressTriggered && !TwoFingerDetected && HeldFrames >= LongPressFrames)
        {
            float distSq = (dxFromDown * dxFromDown) + (dyFromDown * dyFromDown);
            if (distSq <= DragThresholdPx * DragThresholdPx)
            {
                LongPressTriggered = true;
                becameLongPress = true;
            }
        }

        return (becameLongPress, IsDraggingScroll ? deltaY : 0f);
    }

    public (bool WasSimpleTap, bool WasTwoFingerTap, bool WasLongPress) EndPress()
    {
        bool simpleTap = WasPressed && !IsDraggingScroll && !LongPressTriggered && !TwoFingerDetected;
        bool twoFinger = WasPressed && TwoFingerDetected && !IsDraggingScroll;
        bool longPress = WasPressed && LongPressTriggered;
        WasPressed = false;
        IsDraggingScroll = false;
        LongPressTriggered = false;
        TwoFingerDetected = false;
        ScrollPixelAccumulator = 0f;
        HeldFrames = 0;
        return (simpleTap, twoFinger, longPress);
    }

    public void Reset()
    {
        WasPressed = false;
        IsDraggingScroll = false;
        LongPressTriggered = false;
        TwoFingerDetected = false;
        ScrollPixelAccumulator = 0f;
        HeldFrames = 0;
        LastSeenRawX = float.NaN;
        LastSeenRawY = float.NaN;
    }
}
