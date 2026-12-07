using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Rendering;

namespace Hypera.Input.State;

public enum InputCommandKind : byte
{
    None = 0,
    MoveFocus = 1,
    FocusChanged = 2,
    ActivateFocusedButton = 3,
    SubmitInputBuffer = 4,
    ClickLogicalPoint = 5,
    AdvanceWait = 6,
    SetMessageSkip = 7,
    Scroll = 8,
    ScrollToBottom = 9,
    Undo = 10,
    SaveState = 11,
    LoadState = 12,
    SaveSlotPrev = 13,
    SaveSlotNext = 14,
    ToggleFullscreen = 15,
    OpenOsk = 16,
    CloseOsk = 17,
    FocusTextInput = 18,
    ClearInput = 19,
    BackspaceInput = 20,
    SetInputText = 21,
    AppendInputText = 22,
    ToggleFocusCursorMode = 23,
    MoveVirtualCursor = 24,
    HoverLogicalPoint = 25,
    OpenNativeIme = 26,
    SetScrollOffset = 27,
}

/// <summary>
/// Host-agnostic tagged command emitted by <see cref="InteractiveInputController"/>.
/// </summary>
public readonly record struct InputCommand(
    InputCommandKind Kind,
    NavigationDirection Direction = NavigationDirection.Down,
    ConsoleFocusableTarget? Target = null,
    SceneFocusState? FocusState = null,
    float LogicalX = 0f,
    float LogicalY = 0f,
    int IntValue = 0,
    bool BoolValue = false,
    string? Text = null,
    OskTab OskTab = OskTab.Lower,
    PointerControlMode PointerMode = PointerControlMode.Focus)
{
    public static InputCommand MoveFocus(NavigationDirection direction) =>
        new(InputCommandKind.MoveFocus, Direction: direction);

    public static InputCommand FocusChanged(SceneFocusState focusState) =>
        new(InputCommandKind.FocusChanged, FocusState: focusState, Target: focusState.Target);

    public static InputCommand ActivateFocusedButton(ConsoleFocusableTarget target) =>
        new(InputCommandKind.ActivateFocusedButton, Target: target);

    public static InputCommand SubmitInputBuffer() =>
        new(InputCommandKind.SubmitInputBuffer);

    public static InputCommand ClickLogicalPoint(float logicalX, float logicalY, bool rightClick = false) =>
        new(InputCommandKind.ClickLogicalPoint, LogicalX: logicalX, LogicalY: logicalY, BoolValue: rightClick);

    public static InputCommand AdvanceWait() =>
        new(InputCommandKind.AdvanceWait);

    public static InputCommand SetMessageSkip(bool active) =>
        new(InputCommandKind.SetMessageSkip, BoolValue: active);

    public static InputCommand Scroll(int lines) =>
        new(InputCommandKind.Scroll, IntValue: lines);

    public static InputCommand SetScrollOffset(int scrollOffsetLines) =>
        new(InputCommandKind.SetScrollOffset, IntValue: Math.Max(0, scrollOffsetLines));

    public static InputCommand ScrollToBottom() =>
        new(InputCommandKind.ScrollToBottom);

    public static InputCommand Undo() =>
        new(InputCommandKind.Undo);

    public static InputCommand SaveState() =>
        new(InputCommandKind.SaveState);

    public static InputCommand LoadState() =>
        new(InputCommandKind.LoadState);

    public static InputCommand SaveSlotPrev() =>
        new(InputCommandKind.SaveSlotPrev);

    public static InputCommand SaveSlotNext() =>
        new(InputCommandKind.SaveSlotNext);

    public static InputCommand ToggleFullscreen() =>
        new(InputCommandKind.ToggleFullscreen);

    public static InputCommand OpenOsk(OskTab tab) =>
        new(InputCommandKind.OpenOsk, OskTab: tab);

    public static InputCommand CloseOsk() =>
        new(InputCommandKind.CloseOsk);

    public static InputCommand FocusTextInput() =>
        new(InputCommandKind.FocusTextInput);

    public static InputCommand ClearInput() =>
        new(InputCommandKind.ClearInput);

    public static InputCommand BackspaceInput() =>
        new(InputCommandKind.BackspaceInput);

    public static InputCommand SetInputText(string text) =>
        new(InputCommandKind.SetInputText, Text: text);

    public static InputCommand AppendInputText(string text, bool submitIfImmediate = false) =>
        new(InputCommandKind.AppendInputText, Text: text, BoolValue: submitIfImmediate);

    public static InputCommand ToggleFocusCursorMode(PointerControlMode newMode) =>
        new(InputCommandKind.ToggleFocusCursorMode, PointerMode: newMode);

    public static InputCommand MoveVirtualCursor(float logicalX, float logicalY) =>
        new(InputCommandKind.MoveVirtualCursor, LogicalX: logicalX, LogicalY: logicalY);

    public static InputCommand HoverLogicalPoint(float logicalX, float logicalY, bool inside) =>
        new(InputCommandKind.HoverLogicalPoint, LogicalX: logicalX, LogicalY: logicalY, BoolValue: inside);

    public static InputCommand OpenNativeIme() =>
        new(InputCommandKind.OpenNativeIme);
}
