using System.Globalization;

namespace Hypera.Libretro.Core;

public enum BButtonBehavior : byte
{
    RightClick = 0,
    CancelOnly = 1,
    Undo = 2,
    None = 3,
}

public enum OskAutoPopupMode : byte
{
    TextAndEmptyNumber = 0,
    TextOnly = 1,
    Manual = 2,
}

public enum Win32ImeDialogMode : byte
{
    Manual = 0,
    Auto = 1,
    Disabled = 2,
}

public enum TouchLongPressBehavior : byte
{
    MessageSkip = 0,
    TooltipPreview = 1,
    RightClick = 2,
}

public enum PointerCursorMode : byte
{
    Auto = 0,
    Always = 1,
    VirtualOnly = 2,
    Never = 3,
}

public readonly record struct CoreOptionDefinition(string Key, string DescriptionAndValues);

/// <summary>
/// RetroArch Core Options configuration snapshot consumed by <see cref="HyperaLibretroCore"/>.
/// </summary>
public sealed class CoreOptions
{
    public const string KeyBButton = "hypera_b_button";
    public const string KeyPointerCursor = "hypera_pointer_cursor";
    public const string KeyCursorSpeed = "hypera_cursor_speed";
    public const string KeyFocusWrap = "hypera_focus_wrap";
    public const string KeyFocusOutline = "hypera_focus_outline";
    public const string KeyOskAuto = "hypera_osk_auto";
    public const string KeyWin32ImeDialog = "hypera_win32_ime_dialog";
    public const string KeyTouchLongPress = "hypera_touch_long_press";
    public const string KeyScrollLines = "hypera_scroll_lines";
    public const string KeyAudioVolume = "hypera_audio_volume";
    public const string KeySaveStateCompression = "hypera_savestate_compression";
    public const string KeySpriteCacheMb = "hypera_sprite_cache_mb";
    public const string KeyStepBudgetMs = "hypera_step_budget_ms";

    public static IReadOnlyList<CoreOptionDefinition> Definitions { get; } =
    [
        new(KeyBButton, "B Button Action (hold to skip in right_click); right_click|cancel|undo|none"),
        new(KeyPointerCursor, "Software Mouse Cursor; auto|always|virtual_only|never"),
        new(KeyCursorSpeed, "Virtual Cursor Speed (px/frame); 8|4|6|10|14|18"),
        new(KeyFocusWrap, "D-Pad Focus Wrap-Around; enabled|disabled"),
        new(KeyFocusOutline, "Show D-Pad Focus Outline; enabled|disabled"),
        new(KeyOskAuto, "Auto-Open On-Screen Keyboard; text_and_empty_num|text_only|manual"),
        new(KeyWin32ImeDialog, "Windows Native IME Input Popup; manual|auto|disabled"),
        new(KeyTouchLongPress, "Touch Long-Press Action; skip|tooltip|right_click"),
        new(KeyScrollLines, "Scrollback Lines Per Step; 3|1|2|5|8"),
        new(KeyAudioVolume, "Master Audio Volume (%); 100|80|60|40|20|0"),
        new(KeySaveStateCompression, "Save State Zstd Level; 1|3|6"),
        new(KeySpriteCacheMb, "Sprite Cache Budget (MB, restart); 128|64|256|512"),
        new(KeyStepBudgetMs, "VM Frame Time Budget (ms); 12|8|16|24"),
    ];

    public BButtonBehavior BButton { get; set; } = BButtonBehavior.RightClick;
    public PointerCursorMode PointerCursor { get; set; } = PointerCursorMode.Auto;
    public float CursorSpeedPxPerFrame { get; set; } = 8f;
    public bool FocusWrapAround { get; set; } = true;
    public bool ShowFocusOutline { get; set; } = true;
    public OskAutoPopupMode OskAutoPopup { get; set; } = OskAutoPopupMode.TextAndEmptyNumber;
    public Win32ImeDialogMode Win32ImeDialog { get; set; } = Win32ImeDialogMode.Manual;
    public TouchLongPressBehavior TouchLongPress { get; set; } = TouchLongPressBehavior.MessageSkip;
    public int ScrollLinesPerStep { get; set; } = 3;
    public int MasterAudioVolume { get; set; } = 100;
    public int SaveStateCompressionLevel { get; set; } = 1;
    public int SpriteCacheBudgetMb { get; set; } = 128;
    public int StepBudgetMs { get; set; } = 12;

    public void RefreshFrom(Func<string, string?> getVariable)
    {
        ArgumentNullException.ThrowIfNull(getVariable);

        BButton = getVariable(KeyBButton) switch
        {
            "cancel" => BButtonBehavior.CancelOnly,
            "undo" => BButtonBehavior.Undo,
            "none" => BButtonBehavior.None,
            _ => BButtonBehavior.RightClick,
        };

        PointerCursor = getVariable(KeyPointerCursor) switch
        {
            "always" => PointerCursorMode.Always,
            "virtual_only" => PointerCursorMode.VirtualOnly,
            "never" => PointerCursorMode.Never,
            _ => PointerCursorMode.Auto,
        };

        CursorSpeedPxPerFrame = ParseIntClamped(getVariable(KeyCursorSpeed), 8, 2, 32);
        FocusWrapAround = !string.Equals(getVariable(KeyFocusWrap), "disabled", StringComparison.OrdinalIgnoreCase);
        ShowFocusOutline = !string.Equals(getVariable(KeyFocusOutline), "disabled", StringComparison.OrdinalIgnoreCase);

        OskAutoPopup = getVariable(KeyOskAuto) switch
        {
            "text_only" => OskAutoPopupMode.TextOnly,
            "manual" => OskAutoPopupMode.Manual,
            _ => OskAutoPopupMode.TextAndEmptyNumber,
        };

        Win32ImeDialog = getVariable(KeyWin32ImeDialog) switch
        {
            "auto" => Win32ImeDialogMode.Auto,
            "disabled" => Win32ImeDialogMode.Disabled,
            _ => Win32ImeDialogMode.Manual,
        };

        TouchLongPress = getVariable(KeyTouchLongPress) switch
        {
            "tooltip" => TouchLongPressBehavior.TooltipPreview,
            "right_click" => TouchLongPressBehavior.RightClick,
            _ => TouchLongPressBehavior.MessageSkip,
        };

        ScrollLinesPerStep = ParseIntClamped(getVariable(KeyScrollLines), 3, 1, 20);
        MasterAudioVolume = ParseIntClamped(getVariable(KeyAudioVolume), 100, 0, 100);
        SaveStateCompressionLevel = ParseIntClamped(getVariable(KeySaveStateCompression), 1, 1, 22);
        SpriteCacheBudgetMb = ParseIntClamped(getVariable(KeySpriteCacheMb), 128, 16, 2048);
        StepBudgetMs = ParseIntClamped(getVariable(KeyStepBudgetMs), 12, 2, 50);
    }

    private static int ParseIntClamped(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? Math.Clamp(val, min, max)
            : fallback;
}
