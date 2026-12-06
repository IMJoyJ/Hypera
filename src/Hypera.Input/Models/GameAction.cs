namespace Hypera.Input.Models;

/// <summary>
/// Logical dispatch scope for <see cref="GameAction"/> conflict detection and hotkey priority.
/// </summary>
public enum ActionScope : byte
{
    /// <summary>Spatial button navigation, confirmation, cancel/skip, input submission, OSK toggle.</summary>
    GameplayNav = 0,

    /// <summary>Console history scrollback navigation.</summary>
    Scroll = 1,

    /// <summary>Global preemptive undo and save-state management actions.</summary>
    StateAndHistory = 2,

    /// <summary>Global preemptive host window chrome actions (e.g. fullscreen).</summary>
    HostChrome = 3,
}

/// <summary>
/// Canonical logical actions shared across all Hypera hosts (Desktop, Web, MAUI, Libretro, CLI).
/// </summary>
public enum GameAction : byte
{
    // GameplayNav (10)
    NavigateUp = 0,
    NavigateDown = 1,
    NavigateLeft = 2,
    NavigateRight = 3,
    Confirm = 4,
    CancelOrSkip = 5,
    FastForwardSkip = 6,
    ToggleFocusCursorMode = 7,
    SubmitInput = 8,
    ToggleOsk = 9,

    // Scroll (3)
    ScrollUp = 10,
    ScrollDown = 11,
    ScrollToBottom = 12,

    // StateAndHistory (5)
    Undo = 13,
    SaveState = 14,
    LoadState = 15,
    SaveSlotPrev = 16,
    SaveSlotNext = 17,

    // HostChrome (1)
    ToggleFullscreen = 18,
}

/// <summary>
/// Static, reflection-free metadata helpers for <see cref="GameAction"/>.
/// </summary>
public static class GameActionMetadata
{
    public static IReadOnlyList<GameAction> AllActions { get; } =
    [
        GameAction.NavigateUp,
        GameAction.NavigateDown,
        GameAction.NavigateLeft,
        GameAction.NavigateRight,
        GameAction.Confirm,
        GameAction.CancelOrSkip,
        GameAction.FastForwardSkip,
        GameAction.ToggleFocusCursorMode,
        GameAction.SubmitInput,
        GameAction.ToggleOsk,
        GameAction.ScrollUp,
        GameAction.ScrollDown,
        GameAction.ScrollToBottom,
        GameAction.Undo,
        GameAction.SaveState,
        GameAction.LoadState,
        GameAction.SaveSlotPrev,
        GameAction.SaveSlotNext,
        GameAction.ToggleFullscreen,
    ];

    public static ActionScope GetScope(this GameAction action) => action switch
    {
        GameAction.NavigateUp or
        GameAction.NavigateDown or
        GameAction.NavigateLeft or
        GameAction.NavigateRight or
        GameAction.Confirm or
        GameAction.CancelOrSkip or
        GameAction.FastForwardSkip or
        GameAction.ToggleFocusCursorMode or
        GameAction.SubmitInput or
        GameAction.ToggleOsk => ActionScope.GameplayNav,

        GameAction.ScrollUp or
        GameAction.ScrollDown or
        GameAction.ScrollToBottom => ActionScope.Scroll,

        GameAction.Undo or
        GameAction.SaveState or
        GameAction.LoadState or
        GameAction.SaveSlotPrev or
        GameAction.SaveSlotNext => ActionScope.StateAndHistory,

        GameAction.ToggleFullscreen => ActionScope.HostChrome,

        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown GameAction value."),
    };

    public static bool IsGlobalPreemptive(this GameAction action) =>
        action.GetScope() is ActionScope.StateAndHistory or ActionScope.HostChrome;

    public static bool IsNavigation(this GameAction action) =>
        action is GameAction.NavigateUp
            or GameAction.NavigateDown
            or GameAction.NavigateLeft
            or GameAction.NavigateRight;
}
