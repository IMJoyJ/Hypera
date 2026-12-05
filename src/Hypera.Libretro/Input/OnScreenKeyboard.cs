using System.Text;
using SkiaSharp;

namespace Hypera.Libretro.Input;

public enum OskTab : byte
{
    Numpad = 0,
    Lower = 1,
    Upper = 2,
    Symbols = 3,
    Hiragana = 4,
    Katakana = 5,
    Presets = 6,
}

public enum OskActionKind : byte
{
    None = 0,
    InputText = 1,
    Backspace = 2,
    Clear = 3,
    Submit = 4,
    Cancel = 5,
    OpenNativeIme = 6,
    TabChanged = 7,
}

public readonly record struct OskAction(OskActionKind Kind, string? Text = null);

/// <summary>
/// Self-contained, NativeAOT-safe SkiaSharp software On-Screen Keyboard (OSK) supporting
/// gamepad D-pad/stick navigation and pointer hit-testing across Numpad, QWERTY, Symbols,
/// Hiragana, Katakana, and Preset name grids.
/// </summary>
public sealed class OnScreenKeyboard
{
    private const int MaxPresets = 64;
    private const int PresetsPerPage = 12;
    private const int PresetColumns = 3;

    private enum KeyKind : byte
    {
        Text = 0,
        Backspace = 1,
        Clear = 2,
        Submit = 3,
        Cancel = 4,
        OpenNativeIme = 5,
        SwitchTab = 6,
        ToggleDakuten = 7,
        ToggleHandakuten = 8,
        PresetPagePrev = 9,
        PresetPageNext = 10,
    }

    private enum KeyVisualStyle : byte
    {
        Standard = 0,
        Action = 1,
        Primary = 2,
        Danger = 3,
        ActiveToggle = 4,
    }

    private enum KanaVoicingMode : byte
    {
        Plain = 0,
        Dakuten = 1,
        Handakuten = 2,
    }

    private readonly record struct OskKey(
        string Label,
        KeyKind Kind,
        string? Payload = null,
        OskTab TargetTab = OskTab.Lower,
        float Weight = 1f,
        KeyVisualStyle Style = KeyVisualStyle.Standard);

    private readonly record struct KeyLayoutEntry(
        int Row,
        int Col,
        SKRect Rect,
        OskKey Key);

    private readonly List<string> _presets = [];
    private int _presetPage;
    private KanaVoicingMode _kanaVoicing = KanaVoicingMode.Plain;

    // Slate & Teal palette matching Hypera desktop/web dark theme
    private static readonly SKColor PanelBgColor = new(15, 23, 42, 235);
    private static readonly SKColor PanelBorderColor = new(51, 65, 85, 255);
    private static readonly SKColor HeaderBgColor = new(30, 41, 59, 235);
    private static readonly SKColor KeyBgColor = new(30, 41, 59, 245);
    private static readonly SKColor KeyActionBgColor = new(51, 65, 85, 245);
    private static readonly SKColor KeyPrimaryBgColor = new(13, 148, 136, 245);
    private static readonly SKColor KeyDangerBgColor = new(127, 29, 29, 235);
    private static readonly SKColor KeyActiveToggleBgColor = new(15, 118, 110, 245);
    private static readonly SKColor SelectedBgColor = new(20, 184, 166, 90);
    private static readonly SKColor SelectedBorderColor = new(20, 184, 166, 255);
    private static readonly SKColor KeyBorderColor = new(71, 85, 105, 210);
    private static readonly SKColor TextPrimaryColor = new(241, 245, 249, 255);
    private static readonly SKColor TextMutedColor = new(148, 163, 184, 255);
    private static readonly SKColor AccentTealColor = new(45, 212, 191, 255);
    private static readonly SKColor BadgeBgColor = new(15, 23, 42, 200);

    private static readonly OskKey[][] NumpadRows =
    [
        [
            TextKey("7"), TextKey("8"), TextKey("9"), ActionKey("BS", KeyKind.Backspace, style: KeyVisualStyle.Action),
        ],
        [
            TextKey("4"), TextKey("5"), TextKey("6"), ActionKey("CLR", KeyKind.Clear, style: KeyVisualStyle.Danger),
        ],
        [
            TextKey("1"), TextKey("2"), TextKey("3"), TextKey("-"),
        ],
        [
            TextKey("0"), TabKey("abc", OskTab.Lower), ActionKey("ESC", KeyKind.Cancel, style: KeyVisualStyle.Action), ActionKey("OK", KeyKind.Submit, style: KeyVisualStyle.Primary),
        ],
    ];

    private static readonly OskKey[] QwertyNumberRow =
    [
        TextKey("1"), TextKey("2"), TextKey("3"), TextKey("4"), TextKey("5"),
        TextKey("6"), TextKey("7"), TextKey("8"), TextKey("9"), TextKey("0"),
    ];

    private static readonly OskKey[][] LowerStaticRows =
    [
        QwertyNumberRow,
        [
            TextKey("q"), TextKey("w"), TextKey("e"), TextKey("r"), TextKey("t"),
            TextKey("y"), TextKey("u"), TextKey("i"), TextKey("o"), TextKey("p"),
        ],
        [
            TextKey("a"), TextKey("s"), TextKey("d"), TextKey("f"), TextKey("g"),
            TextKey("h"), TextKey("j"), TextKey("k"), TextKey("l"),
        ],
        [
            TabKey("SHIFT", OskTab.Upper, weight: 1.3f),
            TextKey("z"), TextKey("x"), TextKey("c"), TextKey("v"), TextKey("b"),
            TextKey("n"), TextKey("m"), TextKey(","), TextKey("."),
        ],
    ];

    private static readonly OskKey[][] UpperStaticRows =
    [
        QwertyNumberRow,
        [
            TextKey("Q"), TextKey("W"), TextKey("E"), TextKey("R"), TextKey("T"),
            TextKey("Y"), TextKey("U"), TextKey("I"), TextKey("O"), TextKey("P"),
        ],
        [
            TextKey("A"), TextKey("S"), TextKey("D"), TextKey("F"), TextKey("G"),
            TextKey("H"), TextKey("J"), TextKey("K"), TextKey("L"),
        ],
        [
            TabKey("shift", OskTab.Lower, weight: 1.3f, style: KeyVisualStyle.ActiveToggle),
            TextKey("Z"), TextKey("X"), TextKey("C"), TextKey("V"), TextKey("B"),
            TextKey("N"), TextKey("M"), TextKey(","), TextKey("."),
        ],
    ];

    private static readonly OskKey[][] SymbolStaticRows =
    [
        [
            TextKey("!"), TextKey("@"), TextKey("#"), TextKey("$"), TextKey("%"),
            TextKey("^"), TextKey("&"), TextKey("*"), TextKey("("), TextKey(")"),
        ],
        [
            TextKey("-"), TextKey("_"), TextKey("="), TextKey("+"), TextKey("["),
            TextKey("]"), TextKey("{"), TextKey("}"), TextKey("\\"), TextKey("|"),
        ],
        [
            TextKey(";"), TextKey(":"), TextKey("'"), TextKey("\""), TextKey(","),
            TextKey("."), TextKey("<"), TextKey(">"), TextKey("/"), TextKey("?"),
        ],
        [
            TextKey("~"), TextKey("`"), TextKey("・"), TextKey("ー"), TextKey("「"),
            TextKey("」"), TextKey("☆"), TextKey("★"), TextKey("♪"), TextKey("♡"),
        ],
    ];

    private static readonly string[][] HiraganaPlainRows =
    [
        ["あ", "か", "さ", "た", "な", "は", "ま", "や", "ら", "わ", "ぁ", "ゃ"],
        ["い", "き", "し", "ち", "に", "ひ", "み", "ゆ", "り", "を", "ぃ", "ゅ"],
        ["う", "く", "す", "つ", "ぬ", "ふ", "む", "よ", "る", "ん", "ぅ", "ょ"],
        ["え", "け", "せ", "て", "ね", "へ", "め", "ぇ", "っ", "ー", "、", "。"],
        ["お", "こ", "そ", "と", "の", "ほ", "も", "ぉ", "ゎ", "・", "「", "」"],
    ];

    private static readonly string[][] KatakanaPlainRows =
    [
        ["ア", "カ", "サ", "タ", "ナ", "ハ", "マ", "ヤ", "ラ", "ワ", "ァ", "ャ"],
        ["イ", "キ", "シ", "チ", "ニ", "ヒ", "ミ", "ユ", "リ", "ヲ", "ィ", "ュ"],
        ["ウ", "ク", "ス", "ツ", "ヌ", "フ", "ム", "ヨ", "ル", "ン", "ゥ", "ョ"],
        ["エ", "ケ", "セ", "テ", "ネ", "ヘ", "メ", "ェ", "ッ", "ー", "、", "。"],
        ["オ", "コ", "ソ", "ト", "ノ", "ホ", "モ", "ォ", "ヮ", "・", "「", "」"],
    ];

    public bool IsOpen { get; private set; }
    public OskTab ActiveTab { get; private set; } = OskTab.Lower;
    public int SelectedRow { get; private set; }
    public int SelectedCol { get; private set; }
    public bool NativeImeAvailable { get; set; }
    public IReadOnlyList<string> Presets => _presets;

    public void SetPresets(IEnumerable<string> presets)
    {
        ArgumentNullException.ThrowIfNull(presets);

        _presets.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? item in presets)
        {
            if (item is null)
            {
                continue;
            }

            string trimmed = item.Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed))
            {
                continue;
            }

            _presets.Add(trimmed);
            if (_presets.Count >= MaxPresets)
            {
                break;
            }
        }

        _presetPage = 0;
        if (ActiveTab == OskTab.Presets && _presets.Count == 0)
        {
            ActiveTab = OskTab.Lower;
            SelectedRow = 0;
            SelectedCol = 0;
        }
        else
        {
            ClampSelection();
        }
    }

    public void LoadPresetsFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            var loaded = new List<string>();
            foreach (string rawLine in File.ReadLines(filePath, Encoding.UTF8))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                {
                    continue;
                }

                loaded.Add(trimmed);
            }

            SetPresets(loaded);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (ArgumentException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }

    public void Open(OskTab initialTab)
    {
        IsOpen = true;
        OskTab resolvedTab = Enum.IsDefined(initialTab) ? initialTab : OskTab.Lower;
        if (resolvedTab == OskTab.Presets && _presets.Count == 0)
        {
            resolvedTab = OskTab.Lower;
        }

        ActiveTab = resolvedTab;
        _presetPage = 0;
        _kanaVoicing = KanaVoicingMode.Plain;
        SelectedRow = 0;
        SelectedCol = 0;
        ClampSelection();
    }

    public void Close()
    {
        IsOpen = false;
    }

    public bool SwitchTab(OskTab tab)
    {
        if (!Enum.IsDefined(tab))
        {
            return false;
        }

        if (tab == OskTab.Presets && _presets.Count == 0)
        {
            return false;
        }

        if (tab == ActiveTab)
        {
            return false;
        }

        ActiveTab = tab;
        _presetPage = 0;
        _kanaVoicing = KanaVoicingMode.Plain;
        SelectedRow = 0;
        SelectedCol = 0;
        ClampSelection();
        return true;
    }

    public bool MoveSelection(int deltaRow, int deltaCol)
    {
        if (deltaRow == 0 && deltaCol == 0)
        {
            return false;
        }

        List<List<OskKey>> rows = BuildGridRows(ActiveTab);
        if (rows.Count == 0)
        {
            return false;
        }

        int oldRow = Math.Clamp(SelectedRow, 0, rows.Count - 1);
        int oldCol = Math.Clamp(SelectedCol, 0, Math.Max(0, rows[oldRow].Count - 1));

        int newRow = WrapIndex(oldRow + deltaRow, rows.Count);
        int newRowCount = rows[newRow].Count;
        if (newRowCount == 0)
        {
            return false;
        }

        int clampedCol = Math.Clamp(oldCol, 0, newRowCount - 1);
        int newCol = deltaCol != 0 ? WrapIndex(clampedCol + deltaCol, newRowCount) : clampedCol;

        bool changed = newRow != oldRow || newCol != oldCol;
        SelectedRow = newRow;
        SelectedCol = newCol;
        return changed;
    }

    public OskAction ActivateSelected()
    {
        List<List<OskKey>> rows = BuildGridRows(ActiveTab);
        if (rows.Count == 0)
        {
            return default;
        }

        int row = Math.Clamp(SelectedRow, 0, rows.Count - 1);
        if (rows[row].Count == 0)
        {
            return default;
        }

        int col = Math.Clamp(SelectedCol, 0, rows[row].Count - 1);
        SelectedRow = row;
        SelectedCol = col;
        return ExecuteKey(rows[row][col]);
    }

    public bool ContainsPoint(float logicalX, float logicalY, int viewportWidth, int viewportHeight)
    {
        if (!IsOpen || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return false;
        }

        SKRect panelRect = ComputePanelRect(ActiveTab, viewportWidth, viewportHeight);
        return panelRect.Contains(logicalX, logicalY);
    }

    public bool TryHitTest(float logicalX, float logicalY, int viewportWidth, int viewportHeight, out int row, out int col)
    {
        row = -1;
        col = -1;
        if (!IsOpen || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return false;
        }

        List<KeyLayoutEntry> entries = ComputeKeyLayout(viewportWidth, viewportHeight, out SKRect panelRect, out _);
        if (!panelRect.Contains(logicalX, logicalY))
        {
            return false;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Rect.Contains(logicalX, logicalY))
            {
                row = entries[i].Row;
                col = entries[i].Col;
                return true;
            }
        }

        return false;
    }

    public OskAction HandlePointerClick(float logicalX, float logicalY, int viewportWidth, int viewportHeight)
    {
        if (!TryHitTest(logicalX, logicalY, viewportWidth, viewportHeight, out int row, out int col))
        {
            return default;
        }

        SelectedRow = row;
        SelectedCol = col;
        return ActivateSelected();
    }

    public void Render(
        SKCanvas canvas,
        int viewportWidth,
        int viewportHeight,
        string currentBuffer,
        string? promptHint,
        SKTypeface? uiTypeface)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (!IsOpen || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        currentBuffer ??= string.Empty;
        List<KeyLayoutEntry> entries = ComputeKeyLayout(viewportWidth, viewportHeight, out SKRect panelRect, out SKRect headerRect);

        float panelRadius = Math.Clamp(panelRect.Height * 0.04f, 6f, 12f);
        using var panelRRect = new SKRoundRect(panelRect, panelRadius);

        using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        using var strokePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeWidth = 1.5f };

        // Panel background & border
        fillPaint.Color = PanelBgColor;
        canvas.DrawRoundRect(panelRRect, fillPaint);
        strokePaint.Color = PanelBorderColor;
        canvas.DrawRoundRect(panelRRect, strokePaint);

        // Header bar (prompt hint + live input buffer + tab badges)
        RenderHeader(canvas, headerRect, currentBuffer, promptHint, uiTypeface, fillPaint, strokePaint);

        // Keys
        int maxRow = entries.Count > 0 ? entries[^1].Row : 0;
        int clampedRow = Math.Clamp(SelectedRow, 0, maxRow);
        float baseKeyFontSize = Math.Clamp(
            entries.Count > 0 ? entries[0].Rect.Height * 0.44f : 14f,
            10f,
            20f);

        SKTypeface effectiveTypeface = uiTypeface ?? SKTypeface.Default;
        using var keyFont = new SKFont(effectiveTypeface, baseKeyFontSize);
        using var smallKeyFont = new SKFont(effectiveTypeface, MathF.Max(9.5f, baseKeyFontSize * 0.80f));

        for (int i = 0; i < entries.Count; i++)
        {
            KeyLayoutEntry entry = entries[i];
            bool isSelected = entry.Row == clampedRow && entry.Col == SelectedCol;
            RenderKey(canvas, entry.Rect, entry.Key, isSelected, keyFont, smallKeyFont, fillPaint, strokePaint);
        }
    }

    public static void RenderCompactInputBar(
        SKCanvas canvas,
        int viewportWidth,
        int viewportHeight,
        string currentBuffer,
        string? promptHint,
        SKTypeface? uiTypeface)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        currentBuffer ??= string.Empty;
        float barWidth = MathF.Min(720f, viewportWidth * 0.90f);
        float barHeight = Math.Clamp(viewportHeight * 0.08f, 34f, 48f);
        float bottomMargin = Math.Clamp(viewportHeight * 0.025f, 8f, 18f);
        float left = (viewportWidth - barWidth) * 0.5f;
        float top = Math.Max(4f, viewportHeight - barHeight - bottomMargin);
        var barRect = new SKRect(left, top, left + barWidth, top + barHeight);

        using var barRRect = new SKRoundRect(barRect, 8f);
        using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true, Color = new SKColor(15, 23, 42, 228) };
        using var strokePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeWidth = 1.5f, Color = SelectedBorderColor };

        canvas.DrawRoundRect(barRRect, fillPaint);
        canvas.DrawRoundRect(barRRect, strokePaint);

        SKTypeface effectiveTypeface = uiTypeface ?? SKTypeface.Default;
        float fontSize = Math.Clamp(barHeight * 0.40f, 12f, 18f);
        using var font = new SKFont(effectiveTypeface, fontSize);

        float padX = 12f;
        float textLeft = barRect.Left + padX;
        float rightEdge = barRect.Right - padX;
        float baselineY = ComputeCenteredBaselineY(font, barRect);

        if (!string.IsNullOrWhiteSpace(promptHint))
        {
            float maxHintWidth = barWidth * 0.38f;
            string hintText = EllipsizeStartOrEnd(promptHint.Trim(), font, maxHintWidth, ellipsizeStart: false);
            fillPaint.Color = TextMutedColor;
            canvas.DrawText(hintText, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
            textLeft += font.MeasureText(hintText) + 12f;
        }

        float availableInputWidth = MathF.Max(40f, rightEdge - textLeft);
        string inputDisplay = BuildInputDisplayString(currentBuffer, font, availableInputWidth);
        fillPaint.Color = TextPrimaryColor;
        canvas.DrawText(inputDisplay, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
    }

    private void RenderHeader(
        SKCanvas canvas,
        SKRect headerRect,
        string currentBuffer,
        string? promptHint,
        SKTypeface? uiTypeface,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        using var headerRRect = new SKRoundRect(headerRect, 6f);
        fillPaint.Color = HeaderBgColor;
        canvas.DrawRoundRect(headerRRect, fillPaint);
        strokePaint.Color = PanelBorderColor;
        strokePaint.StrokeWidth = 1f;
        canvas.DrawRoundRect(headerRRect, strokePaint);

        SKTypeface effectiveTypeface = uiTypeface ?? SKTypeface.Default;
        float fontSize = Math.Clamp(headerRect.Height * 0.42f, 11f, 17f);
        float badgeFontSize = Math.Clamp(headerRect.Height * 0.30f, 9f, 12.5f);
        using var font = new SKFont(effectiveTypeface, fontSize);
        using var badgeFont = new SKFont(effectiveTypeface, badgeFontSize);

        string activeBadge = GetTabDisplayBadge(ActiveTab);
        if (ActiveTab == OskTab.Presets && GetPresetPageCount() > 1)
        {
            activeBadge = $"{activeBadge} {_presetPage + 1}/{GetPresetPageCount()}";
        }
        else if ((ActiveTab == OskTab.Hiragana || ActiveTab == OskTab.Katakana) && _kanaVoicing != KanaVoicingMode.Plain)
        {
            activeBadge = _kanaVoicing == KanaVoicingMode.Dakuten ? $"{activeBadge} ゛" : $"{activeBadge} ゜";
        }

        float badgePaddingX = 8f;
        float badgeWidth = badgeFont.MeasureText(activeBadge) + (badgePaddingX * 2f);
        float badgeHeight = MathF.Min(headerRect.Height - 8f, badgeFontSize + 10f);
        float badgeRight = headerRect.Right - 8f;
        float badgeTop = headerRect.MidY - (badgeHeight * 0.5f);
        var badgeRect = new SKRect(badgeRight - badgeWidth, badgeTop, badgeRight, badgeTop + badgeHeight);

        using var badgeRRect = new SKRoundRect(badgeRect, 5f);
        fillPaint.Color = BadgeBgColor;
        canvas.DrawRoundRect(badgeRRect, fillPaint);
        strokePaint.Color = SelectedBorderColor;
        strokePaint.StrokeWidth = 1f;
        canvas.DrawRoundRect(badgeRRect, strokePaint);

        fillPaint.Color = AccentTealColor;
        canvas.DrawText(activeBadge, badgeRect.MidX, ComputeCenteredBaselineY(badgeFont, badgeRect), SKTextAlign.Center, badgeFont, fillPaint);

        float textLeft = headerRect.Left + 10f;
        float textRight = badgeRect.Left - 10f;
        float baselineY = ComputeCenteredBaselineY(font, headerRect);

        if (!string.IsNullOrWhiteSpace(promptHint) && headerRect.Width >= 320f)
        {
            float maxHintWidth = MathF.Min((textRight - textLeft) * 0.36f, 200f);
            if (maxHintWidth >= 48f)
            {
                string hint = EllipsizeStartOrEnd(promptHint.Trim(), font, maxHintWidth, ellipsizeStart: false);
                fillPaint.Color = TextMutedColor;
                canvas.DrawText(hint, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
                textLeft += font.MeasureText(hint) + 10f;
            }
        }

        float inputWidth = MathF.Max(36f, textRight - textLeft);
        string displayInput = BuildInputDisplayString(currentBuffer, font, inputWidth);
        fillPaint.Color = TextPrimaryColor;
        canvas.DrawText(displayInput, textLeft, baselineY, SKTextAlign.Left, font, fillPaint);
    }

    private static void RenderKey(
        SKCanvas canvas,
        SKRect rect,
        OskKey key,
        bool isSelected,
        SKFont normalFont,
        SKFont smallFont,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        float radius = Math.Clamp(MathF.Min(rect.Width, rect.Height) * 0.16f, 4f, 8f);
        using var rrect = new SKRoundRect(rect, radius);

        fillPaint.Color = key.Style switch
        {
            KeyVisualStyle.Primary => KeyPrimaryBgColor,
            KeyVisualStyle.Danger => KeyDangerBgColor,
            KeyVisualStyle.ActiveToggle => KeyActiveToggleBgColor,
            KeyVisualStyle.Action => KeyActionBgColor,
            _ => KeyBgColor,
        };
        canvas.DrawRoundRect(rrect, fillPaint);

        if (isSelected)
        {
            fillPaint.Color = SelectedBgColor;
            canvas.DrawRoundRect(rrect, fillPaint);
            strokePaint.Color = SelectedBorderColor;
            strokePaint.StrokeWidth = 2.2f;
        }
        else
        {
            strokePaint.Color = key.Style == KeyVisualStyle.Primary ? AccentTealColor : KeyBorderColor;
            strokePaint.StrokeWidth = 1f;
        }

        canvas.DrawRoundRect(rrect, strokePaint);

        SKFont chosenFont = key.Label.Length > 2 ? smallFont : normalFont;
        float maxLabelWidth = MathF.Max(8f, rect.Width - 8f);
        string label = chosenFont.MeasureText(key.Label) > maxLabelWidth
            ? EllipsizeStartOrEnd(key.Label, chosenFont, maxLabelWidth, ellipsizeStart: false)
            : key.Label;

        fillPaint.Color = TextPrimaryColor;
        canvas.DrawText(label, rect.MidX, ComputeCenteredBaselineY(chosenFont, rect), SKTextAlign.Center, chosenFont, fillPaint);
    }

    private OskAction ExecuteKey(OskKey key)
    {
        switch (key.Kind)
        {
            case KeyKind.Text:
                return new OskAction(OskActionKind.InputText, key.Payload ?? key.Label);
            case KeyKind.Backspace:
                return new OskAction(OskActionKind.Backspace);
            case KeyKind.Clear:
                return new OskAction(OskActionKind.Clear);
            case KeyKind.Submit:
                return new OskAction(OskActionKind.Submit);
            case KeyKind.Cancel:
                return new OskAction(OskActionKind.Cancel);
            case KeyKind.OpenNativeIme:
                return new OskAction(OskActionKind.OpenNativeIme);
            case KeyKind.SwitchTab:
                SwitchTab(key.TargetTab);
                return new OskAction(OskActionKind.TabChanged, key.TargetTab.ToString());
            case KeyKind.ToggleDakuten:
                _kanaVoicing = _kanaVoicing == KanaVoicingMode.Dakuten ? KanaVoicingMode.Plain : KanaVoicingMode.Dakuten;
                return new OskAction(OskActionKind.None);
            case KeyKind.ToggleHandakuten:
                _kanaVoicing = _kanaVoicing == KanaVoicingMode.Handakuten ? KanaVoicingMode.Plain : KanaVoicingMode.Handakuten;
                return new OskAction(OskActionKind.None);
            case KeyKind.PresetPagePrev:
            {
                int pageCount = GetPresetPageCount();
                if (pageCount > 1)
                {
                    _presetPage = WrapIndex(_presetPage - 1, pageCount);
                    ClampSelection();
                }

                return new OskAction(OskActionKind.None);
            }
            case KeyKind.PresetPageNext:
            {
                int pageCount = GetPresetPageCount();
                if (pageCount > 1)
                {
                    _presetPage = WrapIndex(_presetPage + 1, pageCount);
                    ClampSelection();
                }

                return new OskAction(OskActionKind.None);
            }
            default:
                return default;
        }
    }

    private List<KeyLayoutEntry> ComputeKeyLayout(
        int viewportWidth,
        int viewportHeight,
        out SKRect panelRect,
        out SKRect headerRect)
    {
        panelRect = ComputePanelRect(ActiveTab, viewportWidth, viewportHeight);
        float padX = Math.Clamp(panelRect.Width * 0.02f, 6f, 14f);
        float padY = Math.Clamp(panelRect.Height * 0.03f, 6f, 12f);
        float headerHeight = Math.Clamp(panelRect.Height * 0.16f, 26f, 44f);
        float gapX = Math.Clamp(panelRect.Width * 0.007f, 3f, 6f);
        float gapY = Math.Clamp(panelRect.Height * 0.018f, 3f, 6f);

        headerRect = new SKRect(
            panelRect.Left + padX,
            panelRect.Top + padY,
            panelRect.Right - padX,
            panelRect.Top + padY + headerHeight);

        List<List<OskKey>> rows = BuildGridRows(ActiveTab);
        var entries = new List<KeyLayoutEntry>(rows.Count * 10);
        if (rows.Count == 0)
        {
            return entries;
        }

        float gridTop = headerRect.Bottom + gapY;
        float gridBottom = panelRect.Bottom - padY;
        float gridHeight = MathF.Max(20f, gridBottom - gridTop);
        float gridWidth = MathF.Max(20f, panelRect.Width - (padX * 2f));
        float rowHeight = (gridHeight - (gapY * Math.Max(0, rows.Count - 1))) / rows.Count;

        for (int r = 0; r < rows.Count; r++)
        {
            List<OskKey> row = rows[r];
            if (row.Count == 0)
            {
                continue;
            }

            float totalWeight = 0f;
            for (int c = 0; c < row.Count; c++)
            {
                totalWeight += MathF.Max(0.25f, row[c].Weight);
            }

            float usableRowWidth = MathF.Max(10f, gridWidth - (gapX * Math.Max(0, row.Count - 1)));
            float unitWidth = usableRowWidth / totalWeight;
            float y = gridTop + (r * (rowHeight + gapY));
            float x = panelRect.Left + padX;

            for (int c = 0; c < row.Count; c++)
            {
                float w = MathF.Max(0.25f, row[c].Weight) * unitWidth;
                if (c == row.Count - 1)
                {
                    w = (panelRect.Right - padX) - x;
                }

                var rect = new SKRect(x, y, x + w, y + rowHeight);
                entries.Add(new KeyLayoutEntry(r, c, rect, row[c]));
                x += w + gapX;
            }
        }

        return entries;
    }

    private static SKRect ComputePanelRect(OskTab tab, int viewportWidth, int viewportHeight)
    {
        float panelWidth;
        float panelHeight;

        if (tab == OskTab.Numpad)
        {
            panelWidth = MathF.Min(380f, viewportWidth * 0.86f);
            panelHeight = MathF.Min(300f, viewportHeight * 0.44f);
        }
        else
        {
            panelWidth = MathF.Min(760f, viewportWidth * 0.94f);
            panelHeight = MathF.Min(340f, viewportHeight * 0.48f);
        }

        float bottomMargin = Math.Clamp(viewportHeight * 0.02f, 6f, 16f);
        float left = (viewportWidth - panelWidth) * 0.5f;
        float top = Math.Max(4f, viewportHeight - panelHeight - bottomMargin);
        return new SKRect(left, top, left + panelWidth, top + panelHeight);
    }

    private List<List<OskKey>> BuildGridRows(OskTab tab)
    {
        var rows = new List<List<OskKey>>(6);

        switch (tab)
        {
            case OskTab.Numpad:
                AddStaticRows(rows, NumpadRows);
                return rows;

            case OskTab.Lower:
                AddStaticRows(rows, LowerStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Lower));
                return rows;

            case OskTab.Upper:
                AddStaticRows(rows, UpperStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Upper));
                return rows;

            case OskTab.Symbols:
                AddStaticRows(rows, SymbolStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Symbols));
                return rows;

            case OskTab.Hiragana:
                AddKanaRows(rows, HiraganaPlainRows);
                rows.Add(BuildKanaActionRow(OskTab.Hiragana));
                return rows;

            case OskTab.Katakana:
                AddKanaRows(rows, KatakanaPlainRows);
                rows.Add(BuildKanaActionRow(OskTab.Katakana));
                return rows;

            case OskTab.Presets:
                AddPresetRows(rows);
                rows.Add(BuildPresetActionRow());
                return rows;

            default:
                AddStaticRows(rows, LowerStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Lower));
                return rows;
        }
    }

    private static void AddStaticRows(List<List<OskKey>> target, OskKey[][] source)
    {
        for (int r = 0; r < source.Length; r++)
        {
            var row = new List<OskKey>(source[r].Length);
            row.AddRange(source[r]);
            target.Add(row);
        }
    }

    private void AddKanaRows(List<List<OskKey>> target, string[][] plainGrid)
    {
        for (int r = 0; r < plainGrid.Length; r++)
        {
            string[] src = plainGrid[r];
            var row = new List<OskKey>(src.Length);
            for (int c = 0; c < src.Length; c++)
            {
                string glyph = ApplyKanaVoicing(src[c], _kanaVoicing);
                row.Add(TextKey(glyph));
            }

            target.Add(row);
        }
    }

    private void AddPresetRows(List<List<OskKey>> target)
    {
        int pageCount = GetPresetPageCount();
        int clampedPage = Math.Clamp(_presetPage, 0, Math.Max(0, pageCount - 1));
        int startIndex = clampedPage * PresetsPerPage;
        int endIndex = Math.Min(_presets.Count, startIndex + PresetsPerPage);
        int count = Math.Max(0, endIndex - startIndex);

        if (count == 0)
        {
            return;
        }

        int rowCount = (count + PresetColumns - 1) / PresetColumns;
        for (int r = 0; r < rowCount; r++)
        {
            var row = new List<OskKey>(PresetColumns);
            for (int c = 0; c < PresetColumns; c++)
            {
                int idx = startIndex + (r * PresetColumns) + c;
                if (idx < endIndex)
                {
                    string preset = _presets[idx];
                    row.Add(new OskKey(preset, KeyKind.Text, Payload: preset, Weight: 1f));
                }
            }

            if (row.Count > 0)
            {
                target.Add(row);
            }
        }
    }

    private List<OskKey> BuildFullActionRow(OskTab currentTab)
    {
        var row = new List<OskKey>(10)
        {
            TabKey("123", OskTab.Numpad, weight: 0.9f),
        };

        if (currentTab == OskTab.Symbols)
        {
            row.Add(TabKey("abc", OskTab.Lower, weight: 0.9f));
            row.Add(TabKey("ABC", OskTab.Upper, weight: 0.9f));
        }
        else
        {
            row.Add(TabKey("#+=", OskTab.Symbols, weight: 0.9f));
        }

        row.Add(TabKey("あ", OskTab.Hiragana, weight: 0.85f));
        row.Add(new OskKey("SPACE", KeyKind.Text, Payload: " ", Weight: 2.3f, Style: KeyVisualStyle.Standard));
        row.Add(ActionKey("BS", KeyKind.Backspace, weight: 1.05f, style: KeyVisualStyle.Action));
        row.Add(ActionKey("CLR", KeyKind.Clear, weight: 0.95f, style: KeyVisualStyle.Danger));

        if (_presets.Count > 0)
        {
            row.Add(TabKey("NAME", OskTab.Presets, weight: 1.0f));
        }

        if (NativeImeAvailable)
        {
            row.Add(ActionKey("IME", KeyKind.OpenNativeIme, weight: 0.95f, style: KeyVisualStyle.Action));
        }

        row.Add(ActionKey("ESC", KeyKind.Cancel, weight: 0.9f, style: KeyVisualStyle.Action));
        row.Add(ActionKey("OK", KeyKind.Submit, weight: 1.25f, style: KeyVisualStyle.Primary));
        return row;
    }

    private List<OskKey> BuildKanaActionRow(OskTab currentTab)
    {
        var row = new List<OskKey>(12)
        {
            TabKey("abc", OskTab.Lower, weight: 0.9f),
            currentTab == OskTab.Hiragana
                ? TabKey("ア", OskTab.Katakana, weight: 0.8f)
                : TabKey("あ", OskTab.Hiragana, weight: 0.8f),
            TabKey("#+=", OskTab.Symbols, weight: 0.85f),
            ActionKey(
                "゛",
                KeyKind.ToggleDakuten,
                weight: 0.75f,
                style: _kanaVoicing == KanaVoicingMode.Dakuten ? KeyVisualStyle.ActiveToggle : KeyVisualStyle.Action),
            ActionKey(
                "゜",
                KeyKind.ToggleHandakuten,
                weight: 0.75f,
                style: _kanaVoicing == KanaVoicingMode.Handakuten ? KeyVisualStyle.ActiveToggle : KeyVisualStyle.Action),
            new OskKey("SPACE", KeyKind.Text, Payload: " ", Weight: 1.7f, Style: KeyVisualStyle.Standard),
            ActionKey("BS", KeyKind.Backspace, weight: 0.95f, style: KeyVisualStyle.Action),
            ActionKey("CLR", KeyKind.Clear, weight: 0.9f, style: KeyVisualStyle.Danger),
        };

        if (_presets.Count > 0)
        {
            row.Add(TabKey("NAME", OskTab.Presets, weight: 0.95f));
        }

        if (NativeImeAvailable)
        {
            row.Add(ActionKey("IME", KeyKind.OpenNativeIme, weight: 0.9f, style: KeyVisualStyle.Action));
        }

        row.Add(ActionKey("ESC", KeyKind.Cancel, weight: 0.85f, style: KeyVisualStyle.Action));
        row.Add(ActionKey("OK", KeyKind.Submit, weight: 1.15f, style: KeyVisualStyle.Primary));
        return row;
    }

    private List<OskKey> BuildPresetActionRow()
    {
        var row = new List<OskKey>(8);
        if (GetPresetPageCount() > 1)
        {
            row.Add(ActionKey("<", KeyKind.PresetPagePrev, weight: 0.8f, style: KeyVisualStyle.Action));
            row.Add(ActionKey(">", KeyKind.PresetPageNext, weight: 0.8f, style: KeyVisualStyle.Action));
        }

        row.Add(TabKey("abc", OskTab.Lower, weight: 1.0f));
        row.Add(TabKey("あ", OskTab.Hiragana, weight: 0.9f));
        row.Add(ActionKey("BS", KeyKind.Backspace, weight: 1.0f, style: KeyVisualStyle.Action));
        row.Add(ActionKey("CLR", KeyKind.Clear, weight: 1.0f, style: KeyVisualStyle.Danger));

        if (NativeImeAvailable)
        {
            row.Add(ActionKey("IME", KeyKind.OpenNativeIme, weight: 0.95f, style: KeyVisualStyle.Action));
        }

        row.Add(ActionKey("ESC", KeyKind.Cancel, weight: 0.95f, style: KeyVisualStyle.Action));
        row.Add(ActionKey("OK", KeyKind.Submit, weight: 1.3f, style: KeyVisualStyle.Primary));
        return row;
    }

    private int GetRowCount() => BuildGridRows(ActiveTab).Count;

    private int GetPresetPageCount() => Math.Max(1, (_presets.Count + PresetsPerPage - 1) / PresetsPerPage);

    private void ClampSelection()
    {
        List<List<OskKey>> rows = BuildGridRows(ActiveTab);
        if (rows.Count == 0)
        {
            SelectedRow = 0;
            SelectedCol = 0;
            return;
        }

        SelectedRow = Math.Clamp(SelectedRow, 0, rows.Count - 1);
        int colCount = rows[SelectedRow].Count;
        SelectedCol = colCount > 0 ? Math.Clamp(SelectedCol, 0, colCount - 1) : 0;
    }

    private static int WrapIndex(int value, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        int mod = value % count;
        return mod < 0 ? mod + count : mod;
    }

    private static string ApplyKanaVoicing(string ch, KanaVoicingMode mode)
    {
        if (mode == KanaVoicingMode.Plain)
        {
            return ch;
        }

        if (mode == KanaVoicingMode.Dakuten)
        {
            return ch switch
            {
                "う" => "ゔ",
                "か" => "が", "き" => "ぎ", "く" => "ぐ", "け" => "げ", "こ" => "ご",
                "さ" => "ざ", "し" => "じ", "す" => "ず", "せ" => "ぜ", "そ" => "ぞ",
                "た" => "だ", "ち" => "ぢ", "つ" => "づ", "て" => "で", "と" => "ど",
                "は" => "ば", "ひ" => "び", "ふ" => "ぶ", "へ" => "べ", "ほ" => "ぼ",
                "ウ" => "ヴ",
                "カ" => "ガ", "キ" => "ギ", "ク" => "グ", "ケ" => "ゲ", "コ" => "ゴ",
                "サ" => "ザ", "シ" => "ジ", "ス" => "ズ", "セ" => "ゼ", "ソ" => "ゾ",
                "タ" => "ダ", "チ" => "ヂ", "ツ" => "ヅ", "テ" => "デ", "ト" => "ド",
                "ハ" => "バ", "ヒ" => "ビ", "フ" => "ブ", "ヘ" => "ベ", "ホ" => "ボ",
                _ => ch,
            };
        }

        return ch switch
        {
            "は" => "ぱ", "ひ" => "ぴ", "ふ" => "ぷ", "へ" => "ぺ", "ほ" => "ぽ",
            "ハ" => "パ", "ヒ" => "ピ", "フ" => "プ", "ヘ" => "ペ", "ホ" => "ポ",
            _ => ch,
        };
    }

    private static string GetTabDisplayBadge(OskTab tab) => tab switch
    {
        OskTab.Numpad => "123",
        OskTab.Lower => "abc",
        OskTab.Upper => "ABC",
        OskTab.Symbols => "#+=",
        OskTab.Hiragana => "あ",
        OskTab.Katakana => "ア",
        OskTab.Presets => "NAME",
        _ => "abc",
    };

    private static float ComputeCenteredBaselineY(SKFont font, SKRect rect)
    {
        SKFontMetrics metrics = font.Metrics;
        float textCenterOffset = (metrics.Ascent + metrics.Descent) * 0.5f;
        return rect.MidY - textCenterOffset;
    }

    private static string BuildInputDisplayString(string currentBuffer, SKFont font, float maxWidth)
    {
        string full = $"> {currentBuffer}_";
        if (font.MeasureText(full) <= maxWidth)
        {
            return full;
        }

        string trimmedBody = EllipsizeStartOrEnd(currentBuffer, font, MathF.Max(12f, maxWidth - font.MeasureText("> _")), ellipsizeStart: true);
        return $"> {trimmedBody}_";
    }

    private static string EllipsizeStartOrEnd(string text, SKFont font, float maxWidth, bool ellipsizeStart)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "…";
        if (font.MeasureText(ellipsis) >= maxWidth)
        {
            return ellipsis;
        }

        int low = 0;
        int high = text.Length;
        string best = ellipsis;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            string slice = ellipsizeStart
                ? SafeSuffix(text, mid)
                : SafePrefix(text, mid);
            string candidate = ellipsizeStart
                ? ellipsis + slice
                : slice + ellipsis;
            if (font.MeasureText(candidate) <= maxWidth)
            {
                best = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return best;
    }

    private static string SafePrefix(string text, int length)
    {
        if (length <= 0)
        {
            return string.Empty;
        }

        if (length >= text.Length)
        {
            return text;
        }

        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }

    private static string SafeSuffix(string text, int length)
    {
        if (length <= 0)
        {
            return string.Empty;
        }

        if (length >= text.Length)
        {
            return text;
        }

        int start = text.Length - length;
        if (char.IsLowSurrogate(text[start]))
        {
            start++;
        }

        return text[start..];
    }

    private static OskKey TextKey(string label, float weight = 1f) =>
        new(label, KeyKind.Text, Payload: label, Weight: weight, Style: KeyVisualStyle.Standard);

    private static OskKey TabKey(string label, OskTab target, float weight = 1f, KeyVisualStyle style = KeyVisualStyle.Action) =>
        new(label, KeyKind.SwitchTab, TargetTab: target, Weight: weight, Style: style);

    private static OskKey ActionKey(string label, KeyKind kind, float weight = 1f, KeyVisualStyle style = KeyVisualStyle.Action) =>
        new(label, kind, Weight: weight, Style: style);
}
