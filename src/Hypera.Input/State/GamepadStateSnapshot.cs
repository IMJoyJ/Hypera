using Hypera.Input.Models;

namespace Hypera.Input.State;

/// <summary>
/// Normalized immutable snapshot of a single W3C Standard Gamepad state.
/// Stick axes follow screen coordinates (<c>+X</c> right, <c>+Y</c> down) in <c>[-1, 1]</c>;
/// analog triggers lie in <c>[0, 1]</c>.
/// </summary>
public readonly record struct GamepadStateSnapshot(
    bool IsConnected,
    uint ButtonsMask,
    float LeftX = 0f,
    float LeftY = 0f,
    float RightX = 0f,
    float RightY = 0f,
    float LeftTrigger = 0f,
    float RightTrigger = 0f)
{
    public static GamepadStateSnapshot Neutral => default;

    public static GamepadStateSnapshot ConnectedNeutral => new(IsConnected: true, ButtonsMask: 0u);

    public static uint ButtonBit(GamepadButton button) => 1u << (int)button;

    public bool IsDown(GamepadButton button) => (ButtonsMask & ButtonBit(button)) != 0;

    public static GamepadStateSnapshot FromButtons(params ReadOnlySpan<GamepadButton> buttons)
    {
        uint mask = 0u;
        for (int i = 0; i < buttons.Length; i++)
        {
            mask |= ButtonBit(buttons[i]);
        }

        return new GamepadStateSnapshot(IsConnected: true, ButtonsMask: mask);
    }
}

/// <summary>
/// Platform-agnostic polling contract for gamepad backends (e.g. Win32 XInput, RetroPad, browser Gamepad API).
/// </summary>
public interface IGamepadProvider : IDisposable
{
    bool IsConnected { get; }

    string? DeviceName { get; }

    bool TryPoll(out GamepadStateSnapshot snapshot);

    void SetWindowActive(bool active);
}
