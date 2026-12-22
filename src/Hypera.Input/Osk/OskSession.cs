using System.Text;
using Hypera.Input.Models;

namespace Hypera.Input.Osk;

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
    CompositionChanged = 8,
}

public readonly record struct OskAction(OskActionKind Kind, string? Text = null);

/// <summary>
/// Pure-logic trilingual (Chinese Pinyin, Japanese Hiragana/Romaji, English/Symbols/Numpad/Presets)
/// on-screen keyboard state machine with independent cursor focus, uncommitted composition buffer,
/// and paginated IME candidate strip.
/// </summary>
public sealed class OskSession
{
    private readonly IOskCandidateEngine _candidateEngine;
    private readonly List<string> _presets = [];
    private int _candidatePageSize = 8;
    private string _lastQueryReading = string.Empty;

    public OskSession(IOskCandidateEngine? candidateEngine = null)
    {
        _candidateEngine = candidateEngine ?? EmbeddedOskCandidateEngine.Shared;
    }

    public bool IsOpen { get; private set; }

    public OskTab ActiveTab { get; private set; } = OskTab.Lower;

    public bool RomajiMode { get; private set; }

    public KanaVoicingMode KanaVoicing { get; private set; } = KanaVoicingMode.Plain;

    public int Row { get; private set; }

    public int Col { get; private set; }

    public bool InCandidateBar { get; private set; }

    public int CandidateIndex { get; private set; }

    public int CandidatePage { get; private set; }

    public int CandidatePageSize
    {
        get => _candidatePageSize;
        set
        {
            int clamped = Math.Clamp(value, 1, 32);
            if (clamped != _candidatePageSize)
            {
                _candidatePageSize = clamped;
                CandidatePage = 0;
                CandidateIndex = 0;
                RefreshCandidates();
            }
        }
    }

    public string CompositionText { get; private set; } = string.Empty;

    public string PendingRomaji { get; private set; } = string.Empty;

    public string DisplayComposition => PendingRomaji.Length == 0
        ? CompositionText
        : string.Concat(CompositionText, PendingRomaji);

    public bool HasComposition => CompositionText.Length > 0 || PendingRomaji.Length > 0;

    public IReadOnlyList<string> Candidates { get; private set; } = [];

    public int TotalCandidates { get; private set; }

    public int CandidatePageCount => TotalCandidates > 0
        ? (TotalCandidates + _candidatePageSize - 1) / _candidatePageSize
        : 0;

    public bool IsImeTab => ActiveTab is OskTab.Pinyin or OskTab.Hiragana;

    public OskLanguage? ActiveImeLanguage => ActiveTab switch
    {
        OskTab.Pinyin => OskLanguage.ChinesePinyin,
        OskTab.Hiragana => OskLanguage.JapaneseKana,
        _ => null,
    };

    public bool NativeImeAvailable { get; set; }

    public IReadOnlyList<string> Presets => _presets;

    public int PresetPage { get; private set; }

    public int PresetPageCount => OskLayoutModel.GetPresetPageCount(_presets.Count);

    public IReadOnlyList<OskTabDescriptor> GetTabs() => OskLayoutModel.GetTabs(_presets.Count > 0);

    public IReadOnlyList<IReadOnlyList<OskKey>> GetCurrentRows() =>
        OskLayoutModel.BuildGridRows(ActiveTab, RomajiMode, KanaVoicing, _presets, PresetPage, NativeImeAvailable);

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
            if (_presets.Count >= OskLayoutModel.MaxPresets)
            {
                break;
            }
        }

        PresetPage = 0;
        if (ActiveTab == OskTab.Presets && _presets.Count == 0)
        {
            ActiveTab = OskTab.Lower;
            Row = 0;
            Col = 0;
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
        OskTab resolved = Enum.IsDefined(initialTab) ? initialTab : OskTab.Lower;
        if (resolved == OskTab.Presets && _presets.Count == 0)
        {
            resolved = OskTab.Lower;
        }

        ActiveTab = resolved;
        PresetPage = 0;
        KanaVoicing = KanaVoicingMode.Plain;
        ClearCompositionCore();
        InCandidateBar = false;
        Row = 0;
        Col = 0;
        ClampSelection();
    }

    public void Close(bool clearComposition = true)
    {
        IsOpen = false;
        InCandidateBar = false;
        if (clearComposition)
        {
            ClearCompositionCore();
        }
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
        PresetPage = 0;
        KanaVoicing = KanaVoicingMode.Plain;
        ClearCompositionCore();
        InCandidateBar = false;
        Row = 0;
        Col = 0;
        ClampSelection();
        return true;
    }

    public void ToggleRomajiMode()
    {
        if (ActiveTab != OskTab.Hiragana)
        {
            return;
        }

        // Finalize any trailing 'n' into 'ん' when leaving romaji mode so composition stays readable.
        if (RomajiMode && PendingRomaji.Length > 0)
        {
            RomajiConversionResult flushed = RomajiToHiragana.Convert(PendingRomaji, flushTrailingN: true);
            CompositionText += flushed.CommittedHiragana;
            PendingRomaji = string.Empty;
        }

        RomajiMode = !RomajiMode;
        KanaVoicing = KanaVoicingMode.Plain;
        InCandidateBar = false;
        Row = 0;
        Col = 0;
        ClampSelection();
        RefreshCandidates();
    }

    public bool MoveCursor(int deltaRow, int deltaCol)
    {
        if (deltaRow == 0 && deltaCol == 0)
        {
            return false;
        }

        IReadOnlyList<IReadOnlyList<OskKey>> rows = GetCurrentRows();
        if (rows.Count == 0)
        {
            return false;
        }

        if (InCandidateBar)
        {
            if (Candidates.Count == 0)
            {
                InCandidateBar = false;
                Row = 0;
                Col = 0;
                return true;
            }

            if (deltaRow > 0)
            {
                InCandidateBar = false;
                Row = 0;
                Col = Math.Clamp(Col, 0, Math.Max(0, rows[0].Count - 1));
                return true;
            }

            if (deltaRow < 0)
            {
                InCandidateBar = false;
                Row = rows.Count - 1;
                Col = Math.Clamp(Col, 0, Math.Max(0, rows[Row].Count - 1));
                return true;
            }

            if (deltaCol > 0)
            {
                if (CandidateIndex + 1 < Candidates.Count)
                {
                    CandidateIndex++;
                    return true;
                }

                if (CandidatePageCount > 1)
                {
                    CandidatePage = (CandidatePage + 1) % CandidatePageCount;
                    CandidateIndex = 0;
                    RefreshCandidates(keepPageAndIndex: true);
                    return true;
                }

                if (Candidates.Count > 1)
                {
                    CandidateIndex = 0;
                    return true;
                }

                return false;
            }

            if (deltaCol < 0)
            {
                if (CandidateIndex > 0)
                {
                    CandidateIndex--;
                    return true;
                }

                if (CandidatePageCount > 1)
                {
                    CandidatePage = WrapIndex(CandidatePage - 1, CandidatePageCount);
                    RefreshCandidates(keepPageAndIndex: true);
                    CandidateIndex = Math.Max(0, Candidates.Count - 1);
                    return true;
                }

                if (Candidates.Count > 1)
                {
                    CandidateIndex = Candidates.Count - 1;
                    return true;
                }

                return false;
            }

            return false;
        }

        int oldRow = Math.Clamp(Row, 0, rows.Count - 1);
        int oldCol = Math.Clamp(Col, 0, Math.Max(0, rows[oldRow].Count - 1));

        // Pressing Up from top grid row enters the candidate bar when candidates exist.
        if (deltaRow < 0 && oldRow == 0 && Candidates.Count > 0)
        {
            InCandidateBar = true;
            CandidateIndex = Math.Clamp(CandidateIndex, 0, Candidates.Count - 1);
            return true;
        }

        // Pressing Down from bottom grid row also wraps into the candidate bar when candidates exist.
        if (deltaRow > 0 && oldRow == rows.Count - 1 && Candidates.Count > 0)
        {
            InCandidateBar = true;
            CandidateIndex = Math.Clamp(CandidateIndex, 0, Candidates.Count - 1);
            return true;
        }

        int newRow = WrapIndex(oldRow + deltaRow, rows.Count);
        int newRowCount = rows[newRow].Count;
        if (newRowCount == 0)
        {
            return false;
        }

        int clampedCol = Math.Clamp(oldCol, 0, newRowCount - 1);
        int newCol = deltaCol != 0 ? WrapIndex(clampedCol + deltaCol, newRowCount) : clampedCol;

        bool changed = newRow != oldRow || newCol != oldCol;
        Row = newRow;
        Col = newCol;
        return changed;
    }

    public OskAction ActivateSelected()
    {
        if (InCandidateBar && Candidates.Count > 0)
        {
            return SelectCandidate(CandidateIndex);
        }

        IReadOnlyList<IReadOnlyList<OskKey>> rows = GetCurrentRows();
        if (rows.Count == 0)
        {
            return default;
        }

        int row = Math.Clamp(Row, 0, rows.Count - 1);
        if (rows[row].Count == 0)
        {
            return default;
        }

        int col = Math.Clamp(Col, 0, rows[row].Count - 1);
        Row = row;
        Col = col;
        return ExecuteKey(rows[row][col]);
    }

    public OskAction ActivateKey(int row, int col)
    {
        IReadOnlyList<IReadOnlyList<OskKey>> rows = GetCurrentRows();
        if ((uint)row >= (uint)rows.Count || (uint)col >= (uint)rows[row].Count)
        {
            return default;
        }

        InCandidateBar = false;
        Row = row;
        Col = col;
        return ExecuteKey(rows[row][col]);
    }

    /// <summary>
    /// Feeds raw key text directly into the active OSK tab (respecting Pinyin &amp; Hiragana/Romaji composition).
    /// </summary>
    public OskAction TypeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return default;
        }

        if (ActiveTab == OskTab.Pinyin)
        {
            if (IsAsciiPinyinInput(text))
            {
                CompositionText += text.ToLowerInvariant();
                CandidatePage = 0;
                CandidateIndex = 0;
                RefreshCandidates();
                return new OskAction(OskActionKind.CompositionChanged, DisplayComposition);
            }

            // Punctuation in Pinyin commits top candidate or raw reading before appending punctuation.
            string prefix = ConsumeCompositionOrTopCandidate();
            return new OskAction(OskActionKind.InputText, prefix + text);
        }

        if (ActiveTab == OskTab.Hiragana)
        {
            if (RomajiMode)
            {
                if (IsRomajiEditableInput(text))
                {
                    RomajiConversionResult res = RomajiToHiragana.Convert(PendingRomaji + text, flushTrailingN: false);
                    CompositionText += res.CommittedHiragana;
                    PendingRomaji = res.PendingRomaji;
                    CandidatePage = 0;
                    CandidateIndex = 0;
                    RefreshCandidates();
                    return new OskAction(OskActionKind.CompositionChanged, DisplayComposition);
                }

                string prefix = FlushComposition();
                return new OskAction(OskActionKind.InputText, prefix + text);
            }

            if (IsHiraganaCompositionInput(text))
            {
                CompositionText += text;
                CandidatePage = 0;
                CandidateIndex = 0;
                RefreshCandidates();
                return new OskAction(OskActionKind.CompositionChanged, DisplayComposition);
            }

            string kanaPrefix = FlushComposition();
            return new OskAction(OskActionKind.InputText, kanaPrefix + text);
        }

        return new OskAction(OskActionKind.InputText, text);
    }

    public OskAction SelectCandidate(int indexOnPage)
    {
        if ((uint)indexOnPage >= (uint)Candidates.Count)
        {
            return default;
        }

        string chosen = Candidates[indexOnPage];
        if (ActiveImeLanguage is { } lang && _lastQueryReading.Length > 0)
        {
            _candidateEngine.RecordSelection(lang, _lastQueryReading, chosen);
        }

        ClearCompositionCore();
        InCandidateBar = false;
        return new OskAction(OskActionKind.InputText, chosen);
    }

    public bool NextCandidatePage()
    {
        int count = CandidatePageCount;
        if (count <= 1)
        {
            return false;
        }

        CandidatePage = (CandidatePage + 1) % count;
        CandidateIndex = 0;
        RefreshCandidates(keepPageAndIndex: true);
        return true;
    }

    public bool PreviousCandidatePage()
    {
        int count = CandidatePageCount;
        if (count <= 1)
        {
            return false;
        }

        CandidatePage = WrapIndex(CandidatePage - 1, count);
        CandidateIndex = 0;
        RefreshCandidates(keepPageAndIndex: true);
        return true;
    }

    public OskAction Backspace()
    {
        if (PendingRomaji.Length > 0)
        {
            PendingRomaji = RemoveLastTextElement(PendingRomaji);
            CandidatePage = 0;
            CandidateIndex = 0;
            RefreshCandidates();
            return new OskAction(OskActionKind.CompositionChanged, DisplayComposition);
        }

        if (CompositionText.Length > 0)
        {
            CompositionText = RemoveLastTextElement(CompositionText);
            CandidatePage = 0;
            CandidateIndex = 0;
            RefreshCandidates();
            return new OskAction(OskActionKind.CompositionChanged, DisplayComposition);
        }

        return new OskAction(OskActionKind.Backspace);
    }

    /// <summary>
    /// Clears uncommitted composition first (keeping OSK open). When composition is already empty,
    /// closes OSK while preserving the committed <c>INPUT</c> buffer.
    /// </summary>
    public OskAction Cancel()
    {
        if (HasComposition)
        {
            ClearCompositionCore();
            InCandidateBar = false;
            return new OskAction(OskActionKind.CompositionChanged, string.Empty);
        }

        Close(clearComposition: true);
        return new OskAction(OskActionKind.Cancel);
    }

    public bool ClearComposition()
    {
        if (!HasComposition && Candidates.Count == 0)
        {
            return false;
        }

        ClearCompositionCore();
        InCandidateBar = false;
        return true;
    }

    /// <summary>
    /// Finalizes and clears any uncommitted composition (converting trailing <c>'n'</c> to <c>"ん"</c> in romaji mode)
    /// and returns the text to append to the host <c>INPUT</c> buffer before submission.
    /// </summary>
    public string FlushComposition()
    {
        if (!HasComposition)
        {
            return string.Empty;
        }

        string flushed;
        if (ActiveTab == OskTab.Hiragana && RomajiMode && PendingRomaji.Length > 0)
        {
            RomajiConversionResult res = RomajiToHiragana.Convert(PendingRomaji, flushTrailingN: true);
            flushed = string.Concat(CompositionText, res.CommittedHiragana, res.PendingRomaji);
        }
        else
        {
            flushed = DisplayComposition;
        }

        ClearCompositionCore();
        InCandidateBar = false;
        return flushed;
    }

    private OskAction ExecuteKey(OskKey key)
    {
        switch (key.Kind)
        {
            case OskKeyKind.Text:
                return TypeText(key.Payload ?? key.Label);

            case OskKeyKind.Space:
                if (HasComposition)
                {
                    if (Candidates.Count > 0)
                    {
                        return SelectCandidate(Math.Clamp(CandidateIndex, 0, Candidates.Count - 1));
                    }

                    string flushed = FlushComposition();
                    return new OskAction(OskActionKind.InputText, flushed);
                }

                return new OskAction(OskActionKind.InputText, key.Payload ?? " ");

            case OskKeyKind.Backspace:
                return Backspace();

            case OskKeyKind.Clear:
                if (HasComposition)
                {
                    ClearCompositionCore();
                    InCandidateBar = false;
                    return new OskAction(OskActionKind.CompositionChanged, string.Empty);
                }

                return new OskAction(OskActionKind.Clear);

            case OskKeyKind.Submit:
            {
                string flushed = FlushComposition();
                return new OskAction(OskActionKind.Submit, flushed.Length > 0 ? flushed : null);
            }

            case OskKeyKind.Cancel:
                return Cancel();

            case OskKeyKind.OpenNativeIme:
                return new OskAction(OskActionKind.OpenNativeIme);

            case OskKeyKind.SwitchTab:
                SwitchTab(key.TargetTab);
                return new OskAction(OskActionKind.TabChanged, key.TargetTab.ToString());

            case OskKeyKind.ToggleDakuten:
                KanaVoicing = KanaVoicing == KanaVoicingMode.Dakuten ? KanaVoicingMode.Plain : KanaVoicingMode.Dakuten;
                return new OskAction(OskActionKind.None);

            case OskKeyKind.ToggleHandakuten:
                KanaVoicing = KanaVoicing == KanaVoicingMode.Handakuten ? KanaVoicingMode.Plain : KanaVoicingMode.Handakuten;
                return new OskAction(OskActionKind.None);

            case OskKeyKind.ToggleSmallKana:
                KanaVoicing = KanaVoicing == KanaVoicingMode.Small ? KanaVoicingMode.Plain : KanaVoicingMode.Small;
                return new OskAction(OskActionKind.None);

            case OskKeyKind.ToggleRomajiMode:
                ToggleRomajiMode();
                return new OskAction(OskActionKind.TabChanged, ActiveTab.ToString());

            case OskKeyKind.PresetPagePrev:
            {
                int pageCount = PresetPageCount;
                if (pageCount > 1)
                {
                    PresetPage = WrapIndex(PresetPage - 1, pageCount);
                    ClampSelection();
                }

                return new OskAction(OskActionKind.None);
            }

            case OskKeyKind.PresetPageNext:
            {
                int pageCount = PresetPageCount;
                if (pageCount > 1)
                {
                    PresetPage = WrapIndex(PresetPage + 1, pageCount);
                    ClampSelection();
                }

                return new OskAction(OskActionKind.None);
            }

            default:
                return default;
        }
    }

    private string ConsumeCompositionOrTopCandidate()
    {
        if (!HasComposition)
        {
            return string.Empty;
        }

        if (Candidates.Count > 0)
        {
            string top = Candidates[0];
            if (ActiveImeLanguage is { } lang && _lastQueryReading.Length > 0)
            {
                _candidateEngine.RecordSelection(lang, _lastQueryReading, top);
            }

            ClearCompositionCore();
            InCandidateBar = false;
            return top;
        }

        return FlushComposition();
    }

    /// <summary>
    /// Re-queries the candidate engine for the current composition buffer (useful when a lazy
    /// WebAssembly host finishes fetching a <c>.hime</c> dictionary asynchronously).
    /// </summary>
    public void RefreshCandidates(bool keepPageAndIndex = false)
    {
        if (ActiveImeLanguage is not { } lang)
        {
            Candidates = [];
            TotalCandidates = 0;
            CandidatePage = 0;
            CandidateIndex = 0;
            InCandidateBar = false;
            _lastQueryReading = string.Empty;
            return;
        }

        string reading = BuildQueryReading(lang);
        if (reading.Length == 0)
        {
            Candidates = [];
            TotalCandidates = 0;
            CandidatePage = 0;
            CandidateIndex = 0;
            InCandidateBar = false;
            _lastQueryReading = string.Empty;
            return;
        }

        int targetPage = keepPageAndIndex ? CandidatePage : 0;
        OskCandidatePage result = _candidateEngine.Query(lang, reading, targetPage, _candidatePageSize);
        _lastQueryReading = result.Reading;
        Candidates = result.Candidates;
        TotalCandidates = result.TotalCount;
        CandidatePage = result.Page;

        if (Candidates.Count == 0)
        {
            CandidateIndex = 0;
            InCandidateBar = false;
        }
        else if (keepPageAndIndex)
        {
            CandidateIndex = Math.Clamp(CandidateIndex, 0, Candidates.Count - 1);
        }
        else
        {
            CandidateIndex = 0;
        }
    }

    private string BuildQueryReading(OskLanguage language)
    {
        if (language == OskLanguage.ChinesePinyin)
        {
            return CompositionText;
        }

        if (RomajiMode && PendingRomaji.Equals("n", StringComparison.Ordinal) && CompositionText.Length > 0)
        {
            return CompositionText + "ん";
        }

        return CompositionText;
    }

    private void ClearCompositionCore()
    {
        CompositionText = string.Empty;
        PendingRomaji = string.Empty;
        Candidates = [];
        TotalCandidates = 0;
        CandidatePage = 0;
        CandidateIndex = 0;
        _lastQueryReading = string.Empty;
    }

    private void ClampSelection()
    {
        IReadOnlyList<IReadOnlyList<OskKey>> rows = GetCurrentRows();
        if (rows.Count == 0)
        {
            Row = 0;
            Col = 0;
            return;
        }

        Row = Math.Clamp(Row, 0, rows.Count - 1);
        int colCount = rows[Row].Count;
        Col = colCount > 0 ? Math.Clamp(Col, 0, colCount - 1) : 0;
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

    private static bool IsAsciiPinyinInput(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiLetter(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsRomajiEditableInput(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!char.IsAsciiLetter(c) && c is not ('-' or '\''))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHiraganaCompositionInput(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool isHiragana = (c is >= '\u3041' and <= '\u3096') || c == '\u30FC'; // ー
            if (!isHiragana)
            {
                return false;
            }
        }

        return true;
    }

    private static string RemoveLastTextElement(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        if (text.Length >= 2 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]))
        {
            return text[..^2];
        }

        return text[..^1];
    }
}
