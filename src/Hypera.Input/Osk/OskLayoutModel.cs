namespace Hypera.Input.Osk;

public enum OskTab : byte
{
    Numpad = 0,
    Lower = 1,
    Upper = 2,
    Symbols = 3,
    Pinyin = 4,
    Hiragana = 5,
    Katakana = 6,
    Presets = 7,
}

public enum OskKeyKind : byte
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
    ToggleSmallKana = 9,
    ToggleRomajiMode = 10,
    PresetPagePrev = 11,
    PresetPageNext = 12,
    Space = 13,
}

public enum OskKeyVisualStyle : byte
{
    Standard = 0,
    Action = 1,
    Primary = 2,
    Danger = 3,
    ActiveToggle = 4,
}

public enum KanaVoicingMode : byte
{
    Plain = 0,
    Dakuten = 1,
    Handakuten = 2,
    Small = 3,
}

public readonly record struct OskKey(
    string Label,
    OskKeyKind Kind,
    string? Payload = null,
    OskTab TargetTab = OskTab.Lower,
    float Weight = 1f,
    OskKeyVisualStyle Style = OskKeyVisualStyle.Standard);

public readonly record struct OskTabDescriptor(OskTab Tab, string Label, bool Enabled);

/// <summary>
/// Pure-data on-screen keyboard layout definitions shared by Skia renderers (Libretro, WinForms, WPF)
/// and DOM components (Web, MAUI).
/// </summary>
public static class OskLayoutModel
{
    public const int MaxPresets = 64;
    public const int PresetsPerPage = 12;
    public const int PresetColumns = 3;

    private static readonly OskKey[][] NumpadRows =
    [
        [
            TextKey("7"), TextKey("8"), TextKey("9"), ActionKey("BS", OskKeyKind.Backspace),
        ],
        [
            TextKey("4"), TextKey("5"), TextKey("6"), ActionKey("CLR", OskKeyKind.Clear, style: OskKeyVisualStyle.Danger),
        ],
        [
            TextKey("1"), TextKey("2"), TextKey("3"), TextKey("-"),
        ],
        [
            TextKey("0"), TabKey("abc", OskTab.Lower), ActionKey("ESC", OskKeyKind.Cancel), ActionKey("OK", OskKeyKind.Submit, style: OskKeyVisualStyle.Primary),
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
            TabKey("shift", OskTab.Lower, weight: 1.3f, style: OskKeyVisualStyle.ActiveToggle),
            TextKey("Z"), TextKey("X"), TextKey("C"), TextKey("V"), TextKey("B"),
            TextKey("N"), TextKey("M"), TextKey(","), TextKey("."),
        ],
    ];

    private static readonly OskKey[][] PinyinStaticRows =
    [
        [
            TextKey("q"), TextKey("w"), TextKey("e"), TextKey("r"), TextKey("t"),
            TextKey("y"), TextKey("u"), TextKey("i"), TextKey("o"), TextKey("p"),
        ],
        [
            TextKey("a"), TextKey("s"), TextKey("d"), TextKey("f"), TextKey("g"),
            TextKey("h"), TextKey("j"), TextKey("k"), TextKey("l"),
        ],
        [
            TextKey("z"), TextKey("x"), TextKey("c"), TextKey("v"), TextKey("b"),
            TextKey("n"), TextKey("m"), TextKey("，"), TextKey("。"),
        ],
    ];

    private static readonly OskKey[][] RomajiStaticRows =
    [
        [
            TextKey("q"), TextKey("w"), TextKey("e"), TextKey("r"), TextKey("t"),
            TextKey("y"), TextKey("u"), TextKey("i"), TextKey("o"), TextKey("p"),
        ],
        [
            TextKey("a"), TextKey("s"), TextKey("d"), TextKey("f"), TextKey("g"),
            TextKey("h"), TextKey("j"), TextKey("k"), TextKey("l"), TextKey("-"),
        ],
        [
            TextKey("z"), TextKey("x"), TextKey("c"), TextKey("v"), TextKey("b"),
            TextKey("n"), TextKey("m"), TextKey("'"), TextKey("、"), TextKey("。"),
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

    public static IReadOnlyList<OskTabDescriptor> GetTabs(bool hasPresets) =>
    [
        new(OskTab.Numpad, "123", true),
        new(OskTab.Lower, "abc", true),
        new(OskTab.Upper, "ABC", true),
        new(OskTab.Symbols, "#+=", true),
        new(OskTab.Pinyin, "拼", true),
        new(OskTab.Hiragana, "あ", true),
        new(OskTab.Katakana, "ア", true),
        new(OskTab.Presets, "NAME", hasPresets),
    ];

    public static string GetTabDisplayBadge(OskTab tab) => tab switch
    {
        OskTab.Numpad => "123",
        OskTab.Lower => "abc",
        OskTab.Upper => "ABC",
        OskTab.Symbols => "#+=",
        OskTab.Pinyin => "拼",
        OskTab.Hiragana => "あ",
        OskTab.Katakana => "ア",
        OskTab.Presets => "NAME",
        _ => "abc",
    };

    public static int GetPresetPageCount(int presetCount) =>
        Math.Max(1, (Math.Max(0, presetCount) + PresetsPerPage - 1) / PresetsPerPage);

    public static IReadOnlyList<IReadOnlyList<OskKey>> BuildGridRows(
        OskTab tab,
        bool romajiMode,
        KanaVoicingMode voicing,
        IReadOnlyList<string> presets,
        int presetPage,
        bool nativeImeAvailable)
    {
        bool hasPresets = presets.Count > 0;
        var rows = new List<IReadOnlyList<OskKey>>(6);

        switch (tab)
        {
            case OskTab.Numpad:
                AddStaticRows(rows, NumpadRows);
                return rows;

            case OskTab.Lower:
                AddStaticRows(rows, LowerStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Lower, hasPresets, nativeImeAvailable));
                return rows;

            case OskTab.Upper:
                AddStaticRows(rows, UpperStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Upper, hasPresets, nativeImeAvailable));
                return rows;

            case OskTab.Symbols:
                AddStaticRows(rows, SymbolStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Symbols, hasPresets, nativeImeAvailable));
                return rows;

            case OskTab.Pinyin:
                AddStaticRows(rows, PinyinStaticRows);
                rows.Add(BuildPinyinActionRow(hasPresets, nativeImeAvailable));
                return rows;

            case OskTab.Hiragana:
                if (romajiMode)
                {
                    AddStaticRows(rows, RomajiStaticRows);
                    rows.Add(BuildRomajiActionRow(hasPresets, nativeImeAvailable));
                }
                else
                {
                    AddKanaRows(rows, HiraganaPlainRows, voicing);
                    rows.Add(BuildKanaActionRow(OskTab.Hiragana, voicing, romajiMode: false, hasPresets, nativeImeAvailable));
                }

                return rows;

            case OskTab.Katakana:
                AddKanaRows(rows, KatakanaPlainRows, voicing);
                rows.Add(BuildKanaActionRow(OskTab.Katakana, voicing, romajiMode: false, hasPresets, nativeImeAvailable));
                return rows;

            case OskTab.Presets:
                AddPresetRows(rows, presets, presetPage);
                rows.Add(BuildPresetActionRow(presets.Count, nativeImeAvailable));
                return rows;

            default:
                AddStaticRows(rows, LowerStaticRows);
                rows.Add(BuildFullActionRow(OskTab.Lower, hasPresets, nativeImeAvailable));
                return rows;
        }
    }

    public static string ApplyKanaVoicing(string ch, KanaVoicingMode mode)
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

        if (mode == KanaVoicingMode.Handakuten)
        {
            return ch switch
            {
                "は" => "ぱ", "ひ" => "ぴ", "ふ" => "ぷ", "へ" => "ぺ", "ほ" => "ぽ",
                "ハ" => "パ", "ヒ" => "ピ", "フ" => "プ", "ヘ" => "ペ", "ホ" => "ポ",
                _ => ch,
            };
        }

        // Small kana toggle
        return ch switch
        {
            "あ" => "ぁ", "い" => "ぃ", "う" => "ぅ", "え" => "ぇ", "お" => "ぉ",
            "つ" => "っ", "や" => "ゃ", "ゆ" => "ゅ", "よ" => "ょ", "わ" => "ゎ",
            "か" => "ゕ", "け" => "ゖ",
            "ア" => "ァ", "イ" => "ィ", "ウ" => "ゥ", "エ" => "ェ", "オ" => "ォ",
            "ツ" => "ッ", "ヤ" => "ャ", "ユ" => "ュ", "ヨ" => "ョ", "ワ" => "ヮ",
            "カ" => "ヵ", "ケ" => "ヶ",
            _ => ch,
        };
    }

    private static void AddStaticRows(List<IReadOnlyList<OskKey>> target, OskKey[][] source)
    {
        for (int r = 0; r < source.Length; r++)
        {
            target.Add(source[r]);
        }
    }

    private static void AddKanaRows(List<IReadOnlyList<OskKey>> target, string[][] plainGrid, KanaVoicingMode voicing)
    {
        for (int r = 0; r < plainGrid.Length; r++)
        {
            string[] src = plainGrid[r];
            var row = new OskKey[src.Length];
            for (int c = 0; c < src.Length; c++)
            {
                row[c] = TextKey(ApplyKanaVoicing(src[c], voicing));
            }

            target.Add(row);
        }
    }

    private static void AddPresetRows(List<IReadOnlyList<OskKey>> target, IReadOnlyList<string> presets, int presetPage)
    {
        int pageCount = GetPresetPageCount(presets.Count);
        int clampedPage = Math.Clamp(presetPage, 0, Math.Max(0, pageCount - 1));
        int startIndex = clampedPage * PresetsPerPage;
        int endIndex = Math.Min(presets.Count, startIndex + PresetsPerPage);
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
                    string preset = presets[idx];
                    row.Add(new OskKey(preset, OskKeyKind.Text, Payload: preset, Weight: 1f));
                }
            }

            if (row.Count > 0)
            {
                target.Add(row);
            }
        }
    }

    private static List<OskKey> BuildFullActionRow(OskTab currentTab, bool hasPresets, bool nativeImeAvailable)
    {
        var row = new List<OskKey>(12)
        {
            TabKey("123", OskTab.Numpad, weight: 0.85f),
        };

        if (currentTab == OskTab.Symbols)
        {
            row.Add(TabKey("abc", OskTab.Lower, weight: 0.85f));
            row.Add(TabKey("ABC", OskTab.Upper, weight: 0.85f));
        }
        else
        {
            row.Add(TabKey("#+=", OskTab.Symbols, weight: 0.85f));
        }

        row.Add(TabKey("拼", OskTab.Pinyin, weight: 0.8f));
        row.Add(TabKey("あ", OskTab.Hiragana, weight: 0.8f));
        row.Add(new OskKey("SPACE", OskKeyKind.Space, Payload: " ", Weight: 2.0f, Style: OskKeyVisualStyle.Standard));
        row.Add(ActionKey("BS", OskKeyKind.Backspace, weight: 1.0f));
        row.Add(ActionKey("CLR", OskKeyKind.Clear, weight: 0.9f, style: OskKeyVisualStyle.Danger));

        if (hasPresets)
        {
            row.Add(TabKey("NAME", OskTab.Presets, weight: 0.95f));
        }

        if (nativeImeAvailable)
        {
            row.Add(ActionKey("IME", OskKeyKind.OpenNativeIme, weight: 0.9f));
        }

        row.Add(ActionKey("ESC", OskKeyKind.Cancel, weight: 0.85f));
        row.Add(ActionKey("OK", OskKeyKind.Submit, weight: 1.2f, style: OskKeyVisualStyle.Primary));
        return row;
    }

    private static List<OskKey> BuildPinyinActionRow(bool hasPresets, bool nativeImeAvailable)
    {
        var row = new List<OskKey>(11)
        {
            TabKey("123", OskTab.Numpad, weight: 0.85f),
            TabKey("abc", OskTab.Lower, weight: 0.85f),
            TabKey("#+=", OskTab.Symbols, weight: 0.85f),
            TabKey("あ", OskTab.Hiragana, weight: 0.8f),
            new OskKey("SPACE", OskKeyKind.Space, Payload: " ", Weight: 2.2f, Style: OskKeyVisualStyle.Standard),
            ActionKey("BS", OskKeyKind.Backspace, weight: 1.0f),
            ActionKey("CLR", OskKeyKind.Clear, weight: 0.9f, style: OskKeyVisualStyle.Danger),
        };

        if (hasPresets)
        {
            row.Add(TabKey("NAME", OskTab.Presets, weight: 0.95f));
        }

        if (nativeImeAvailable)
        {
            row.Add(ActionKey("IME", OskKeyKind.OpenNativeIme, weight: 0.9f));
        }

        row.Add(ActionKey("ESC", OskKeyKind.Cancel, weight: 0.85f));
        row.Add(ActionKey("OK", OskKeyKind.Submit, weight: 1.2f, style: OskKeyVisualStyle.Primary));
        return row;
    }

    private static List<OskKey> BuildRomajiActionRow(bool hasPresets, bool nativeImeAvailable)
    {
        var row = new List<OskKey>(12)
        {
            TabKey("abc", OskTab.Lower, weight: 0.85f),
            TabKey("拼", OskTab.Pinyin, weight: 0.8f),
            TabKey("ア", OskTab.Katakana, weight: 0.8f),
            ActionKey("Ro", OskKeyKind.ToggleRomajiMode, weight: 0.8f, style: OskKeyVisualStyle.ActiveToggle),
            new OskKey("SPACE", OskKeyKind.Space, Payload: " ", Weight: 2.0f, Style: OskKeyVisualStyle.Standard),
            ActionKey("BS", OskKeyKind.Backspace, weight: 1.0f),
            ActionKey("CLR", OskKeyKind.Clear, weight: 0.9f, style: OskKeyVisualStyle.Danger),
        };

        if (hasPresets)
        {
            row.Add(TabKey("NAME", OskTab.Presets, weight: 0.9f));
        }

        if (nativeImeAvailable)
        {
            row.Add(ActionKey("IME", OskKeyKind.OpenNativeIme, weight: 0.85f));
        }

        row.Add(ActionKey("ESC", OskKeyKind.Cancel, weight: 0.85f));
        row.Add(ActionKey("OK", OskKeyKind.Submit, weight: 1.15f, style: OskKeyVisualStyle.Primary));
        return row;
    }

    private static List<OskKey> BuildKanaActionRow(
        OskTab currentTab,
        KanaVoicingMode voicing,
        bool romajiMode,
        bool hasPresets,
        bool nativeImeAvailable)
    {
        var row = new List<OskKey>(14)
        {
            TabKey("abc", OskTab.Lower, weight: 0.85f),
            TabKey("拼", OskTab.Pinyin, weight: 0.75f),
            currentTab == OskTab.Hiragana
                ? TabKey("ア", OskTab.Katakana, weight: 0.75f)
                : TabKey("あ", OskTab.Hiragana, weight: 0.75f),
            ActionKey(
                "゛",
                OskKeyKind.ToggleDakuten,
                weight: 0.7f,
                style: voicing == KanaVoicingMode.Dakuten ? OskKeyVisualStyle.ActiveToggle : OskKeyVisualStyle.Action),
            ActionKey(
                "゜",
                OskKeyKind.ToggleHandakuten,
                weight: 0.7f,
                style: voicing == KanaVoicingMode.Handakuten ? OskKeyVisualStyle.ActiveToggle : OskKeyVisualStyle.Action),
            ActionKey(
                "小",
                OskKeyKind.ToggleSmallKana,
                weight: 0.7f,
                style: voicing == KanaVoicingMode.Small ? OskKeyVisualStyle.ActiveToggle : OskKeyVisualStyle.Action),
        };

        if (currentTab == OskTab.Hiragana)
        {
            row.Add(ActionKey(
                "Ro",
                OskKeyKind.ToggleRomajiMode,
                weight: 0.75f,
                style: romajiMode ? OskKeyVisualStyle.ActiveToggle : OskKeyVisualStyle.Action));
        }

        row.Add(new OskKey("SPACE", OskKeyKind.Space, Payload: " ", Weight: 1.5f, Style: OskKeyVisualStyle.Standard));
        row.Add(ActionKey("BS", OskKeyKind.Backspace, weight: 0.9f));
        row.Add(ActionKey("CLR", OskKeyKind.Clear, weight: 0.85f, style: OskKeyVisualStyle.Danger));

        if (hasPresets)
        {
            row.Add(TabKey("NAME", OskTab.Presets, weight: 0.9f));
        }

        if (nativeImeAvailable)
        {
            row.Add(ActionKey("IME", OskKeyKind.OpenNativeIme, weight: 0.85f));
        }

        row.Add(ActionKey("ESC", OskKeyKind.Cancel, weight: 0.8f));
        row.Add(ActionKey("OK", OskKeyKind.Submit, weight: 1.1f, style: OskKeyVisualStyle.Primary));
        return row;
    }

    private static List<OskKey> BuildPresetActionRow(int presetCount, bool nativeImeAvailable)
    {
        var row = new List<OskKey>(9);
        if (GetPresetPageCount(presetCount) > 1)
        {
            row.Add(ActionKey("<", OskKeyKind.PresetPagePrev, weight: 0.8f));
            row.Add(ActionKey(">", OskKeyKind.PresetPageNext, weight: 0.8f));
        }

        row.Add(TabKey("abc", OskTab.Lower, weight: 0.95f));
        row.Add(TabKey("拼", OskTab.Pinyin, weight: 0.85f));
        row.Add(TabKey("あ", OskTab.Hiragana, weight: 0.85f));
        row.Add(ActionKey("BS", OskKeyKind.Backspace, weight: 0.95f));
        row.Add(ActionKey("CLR", OskKeyKind.Clear, weight: 0.95f, style: OskKeyVisualStyle.Danger));

        if (nativeImeAvailable)
        {
            row.Add(ActionKey("IME", OskKeyKind.OpenNativeIme, weight: 0.9f));
        }

        row.Add(ActionKey("ESC", OskKeyKind.Cancel, weight: 0.9f));
        row.Add(ActionKey("OK", OskKeyKind.Submit, weight: 1.25f, style: OskKeyVisualStyle.Primary));
        return row;
    }

    private static OskKey TextKey(string label, float weight = 1f) =>
        new(label, OskKeyKind.Text, Payload: label, Weight: weight, Style: OskKeyVisualStyle.Standard);

    private static OskKey TabKey(string label, OskTab target, float weight = 1f, OskKeyVisualStyle style = OskKeyVisualStyle.Action) =>
        new(label, OskKeyKind.SwitchTab, TargetTab: target, Weight: weight, Style: style);

    private static OskKey ActionKey(string label, OskKeyKind kind, float weight = 1f, OskKeyVisualStyle style = OskKeyVisualStyle.Action) =>
        new(label, kind, Weight: weight, Style: style);
}
