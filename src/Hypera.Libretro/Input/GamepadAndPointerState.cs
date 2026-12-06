using Hypera.Libretro.Core;
using Hypera.Libretro.Native;

namespace Hypera.Libretro.Input;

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
