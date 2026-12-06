namespace Hypera.Input.Models;

/// <summary>
/// Keyboard interaction preset. <see cref="Legacy"/> preserves traditional Emuera behavior by default.
/// Gamepad support remains active under both modes when enabled.
/// </summary>
public enum KeyboardInputMode : byte
{
    Legacy = 0,
    Modern = 1,
}

/// <summary>
/// Initial focus placement policy for string prompts (<c>INPUTS</c>/<c>ONEINPUTS</c>/<c>TINPUTS</c>) in Modern mode.
/// </summary>
public enum ModernStringInputPolicy : byte
{
    InputBoxFirst = 0,
    ButtonsFirstWhenAvailable = 1,
}

/// <summary>
/// Active spatial control mode for gamepad/pointer interaction.
/// </summary>
public enum PointerControlMode : byte
{
    None = 0,
    Focus = 1,
    VirtualCursor = 2,
    HostPointer = 3,
}

/// <summary>
/// Most recently used physical input device category, used to route OSK vs native system IME.
/// </summary>
public enum LastInputDevice : byte
{
    KeyboardMouse = 0,
    Gamepad = 1,
    Touch = 2,
}

/// <summary>
/// Configurable behavior when pressing/holding the cancel button (Xbox B / Nintendo A) outside UI dismissal.
/// </summary>
public enum BButtonBehavior : byte
{
    RightClick = 0,
    CancelOnly = 1,
    Undo = 2,
    None = 3,
}

/// <summary>
/// Visibility policy for the rendered software mouse pointer.
/// </summary>
public enum PointerCursorMode : byte
{
    Auto = 0,
    Always = 1,
    VirtualOnly = 2,
    Never = 3,
}

/// <summary>
/// Standard gamepad face-button confirmation preset.
/// </summary>
public enum GamepadLayoutPreset : byte
{
    /// <summary>South (A) confirms, East (B) cancels.</summary>
    Xbox = 0,

    /// <summary>East (A) confirms, South (B) cancels.</summary>
    Nintendo = 1,
}

/// <summary>
/// Target host platform preset used to resolve default keyboard shortcuts without polluting cross-platform overrides.
/// </summary>
public enum HostPlatformPreset : byte
{
    Desktop = 0,
    Web = 1,
    MauiWindows = 2,
    MauiAndroid = 3,
    Cli = 4,
}

/// <summary>
/// Embedded IME dictionary language identifier matching the <c>.hime</c> binary header <c>languageId</c> field.
/// </summary>
public enum OskLanguage : ushort
{
    ChinesePinyin = 1,
    JapaneseKana = 2,
}
