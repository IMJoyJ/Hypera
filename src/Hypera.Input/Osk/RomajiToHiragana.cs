using System.Text;

namespace Hypera.Input.Osk;

/// <summary>
/// Output of <see cref="RomajiToHiragana.Convert"/> separating finalized hiragana from trailing uncommitted ASCII romaji.
/// </summary>
public readonly record struct RomajiConversionResult(string CommittedHiragana, string PendingRomaji);

/// <summary>
/// Lightweight Hepburn / Kunrei-shiki Japanese romaji-to-hiragana incremental converter
/// designed for on-screen keyboard romaji mode (supports digraphs, sokuon double consonants, <c>nn</c>/<c>n'</c>, and <c>-</c> → <c>ー</c>).
/// </summary>
public static class RomajiToHiragana
{
    private const int MaxTableKeyLength = 4;

    private static readonly Dictionary<string, string> Table = new(StringComparer.Ordinal)
    {
        // Vowels
        ["a"] = "あ", ["i"] = "い", ["u"] = "う", ["e"] = "え", ["o"] = "お",

        // K
        ["ka"] = "か", ["ki"] = "き", ["ku"] = "く", ["ke"] = "け", ["ko"] = "こ",
        ["kya"] = "きゃ", ["kyi"] = "きぃ", ["kyu"] = "きゅ", ["kye"] = "きぇ", ["kyo"] = "きょ",
        ["kwa"] = "くぁ",

        // G
        ["ga"] = "が", ["gi"] = "ぎ", ["gu"] = "ぐ", ["ge"] = "げ", ["go"] = "ご",
        ["gya"] = "ぎゃ", ["gyi"] = "ぎぃ", ["gyu"] = "ぎゅ", ["gye"] = "ぎぇ", ["gyo"] = "ぎょ",
        ["gwa"] = "ぐぁ",

        // S / SH
        ["sa"] = "さ", ["si"] = "し", ["shi"] = "し", ["su"] = "す", ["se"] = "せ", ["so"] = "そ",
        ["sha"] = "しゃ", ["shu"] = "しゅ", ["she"] = "しぇ", ["sho"] = "しょ",
        ["sya"] = "しゃ", ["syi"] = "しぃ", ["syu"] = "しゅ", ["sye"] = "しぇ", ["syo"] = "しょ",
        ["swa"] = "すぁ", ["swi"] = "すぃ", ["swu"] = "すぅ", ["swe"] = "すぇ", ["swo"] = "すぉ",

        // Z / J
        ["za"] = "ざ", ["zi"] = "じ", ["ji"] = "じ", ["zu"] = "ず", ["ze"] = "ぜ", ["zo"] = "ぞ",
        ["ja"] = "じゃ", ["ju"] = "じゅ", ["je"] = "じぇ", ["jo"] = "じょ",
        ["jya"] = "じゃ", ["jyi"] = "じぃ", ["jyu"] = "じゅ", ["jye"] = "じぇ", ["jyo"] = "じょ",
        ["zya"] = "じゃ", ["zyi"] = "じぃ", ["zyu"] = "じゅ", ["zye"] = "じぇ", ["zyo"] = "じょ",

        // T / CH / TS
        ["ta"] = "た", ["ti"] = "ち", ["chi"] = "ち", ["tu"] = "つ", ["tsu"] = "つ", ["te"] = "て", ["to"] = "と",
        ["cha"] = "ちゃ", ["chu"] = "ちゅ", ["che"] = "ちぇ", ["cho"] = "ちょ",
        ["tya"] = "ちゃ", ["tyi"] = "ちぃ", ["tyu"] = "ちゅ", ["tye"] = "ちぇ", ["tyo"] = "ちょ",
        ["cya"] = "ちゃ", ["cyi"] = "ちぃ", ["cyu"] = "ちゅ", ["cye"] = "ちぇ", ["cyo"] = "ちょ",
        ["tsa"] = "つぁ", ["tsi"] = "つぃ", ["tse"] = "つぇ", ["tso"] = "つぉ",
        ["tha"] = "てゃ", ["thi"] = "てぃ", ["thu"] = "てゅ", ["the"] = "てぇ", ["tho"] = "てょ",
        ["twa"] = "とぁ", ["twi"] = "とぃ", ["twu"] = "とぅ", ["twe"] = "とぇ", ["two"] = "とぉ",

        // C (loanwords)
        ["ca"] = "か", ["ci"] = "し", ["cu"] = "く", ["ce"] = "せ", ["co"] = "こ",

        // D
        ["da"] = "だ", ["di"] = "ぢ", ["du"] = "づ", ["dzu"] = "づ", ["de"] = "で", ["do"] = "ど",
        ["dya"] = "ぢゃ", ["dyi"] = "ぢぃ", ["dyu"] = "ぢゅ", ["dye"] = "ぢぇ", ["dyo"] = "ぢょ",
        ["dha"] = "でゃ", ["dhi"] = "でぃ", ["dhu"] = "でゅ", ["dhe"] = "でぇ", ["dho"] = "でょ",
        ["dwa"] = "どぁ", ["dwi"] = "どぃ", ["dwu"] = "どぅ", ["dwe"] = "どぇ", ["dwo"] = "どぉ",

        // N
        ["na"] = "な", ["ni"] = "に", ["nu"] = "ぬ", ["ne"] = "ね", ["no"] = "の",
        ["nya"] = "にゃ", ["nyi"] = "にぃ", ["nyu"] = "にゅ", ["nye"] = "にぇ", ["nyo"] = "にょ",
        ["nn"] = "ん", ["n'"] = "ん", ["xn"] = "ん",

        // H / F
        ["ha"] = "は", ["hi"] = "ひ", ["hu"] = "ふ", ["fu"] = "ふ", ["he"] = "へ", ["ho"] = "ほ",
        ["hya"] = "ひゃ", ["hyi"] = "ひぃ", ["hyu"] = "ひゅ", ["hye"] = "ひぇ", ["hyo"] = "ひょ",
        ["fa"] = "ふぁ", ["fi"] = "ふぃ", ["fe"] = "ふぇ", ["fo"] = "ふぉ",
        ["fya"] = "ふゃ", ["fyu"] = "ふゅ", ["fyo"] = "ふょ",

        // B
        ["ba"] = "ば", ["bi"] = "び", ["bu"] = "ぶ", ["be"] = "べ", ["bo"] = "ぼ",
        ["bya"] = "びゃ", ["byi"] = "びぃ", ["byu"] = "びゅ", ["bye"] = "びぇ", ["byo"] = "びょ",

        // P
        ["pa"] = "ぱ", ["pi"] = "ぴ", ["pu"] = "ぷ", ["pe"] = "ぺ", ["po"] = "ぽ",
        ["pya"] = "ぴゃ", ["pyi"] = "ぴぃ", ["pyu"] = "ぴゅ", ["pye"] = "ぴぇ", ["pyo"] = "ぴょ",

        // M
        ["ma"] = "ま", ["mi"] = "み", ["mu"] = "む", ["me"] = "め", ["mo"] = "も",
        ["mya"] = "みゃ", ["myi"] = "みぃ", ["myu"] = "みゅ", ["mye"] = "みぇ", ["myo"] = "みょ",

        // Y
        ["ya"] = "や", ["yu"] = "ゆ", ["ye"] = "いぇ", ["yo"] = "よ",

        // R
        ["ra"] = "ら", ["ri"] = "り", ["ru"] = "る", ["re"] = "れ", ["ro"] = "ろ",
        ["rya"] = "りゃ", ["ryi"] = "りぃ", ["ryu"] = "りゅ", ["rye"] = "りぇ", ["ryo"] = "りょ",

        // W
        ["wa"] = "わ", ["wi"] = "うぃ", ["we"] = "うぇ", ["wo"] = "を",
        ["wha"] = "うぁ", ["whi"] = "うぃ", ["whu"] = "う", ["whe"] = "うぇ", ["who"] = "うぉ",
        ["wyi"] = "ゐ", ["wye"] = "ゑ",

        // V
        ["va"] = "ゔぁ", ["vi"] = "ゔぃ", ["vu"] = "ゔ", ["ve"] = "ゔぇ", ["vo"] = "ゔぉ",
        ["vya"] = "ゔゃ", ["vyu"] = "ゔゅ", ["vyo"] = "ゔょ",

        // Q
        ["qa"] = "くぁ", ["qi"] = "くぃ", ["qu"] = "く", ["qe"] = "くぇ", ["qo"] = "くぉ",

        // Small kana (x- and l- prefixes)
        ["xa"] = "ぁ", ["xi"] = "ぃ", ["xu"] = "ぅ", ["xe"] = "ぇ", ["xo"] = "ぉ",
        ["la"] = "ぁ", ["li"] = "ぃ", ["lu"] = "ぅ", ["le"] = "ぇ", ["lo"] = "ぉ",
        ["xya"] = "ゃ", ["xyu"] = "ゅ", ["xyo"] = "ょ",
        ["lya"] = "ゃ", ["lyu"] = "ゅ", ["lyo"] = "ょ",
        ["xtu"] = "っ", ["xtsu"] = "っ", ["ltu"] = "っ", ["ltsu"] = "っ",
        ["xwa"] = "ゎ", ["lwa"] = "ゎ",
        ["xka"] = "ゕ", ["xke"] = "ゖ", ["lka"] = "ゕ", ["lke"] = "ゖ",

        // Punctuation
        ["-"] = "ー",
        [","] = "、",
        ["."] = "。",
        ["["] = "「",
        ["]"] = "」",
    };

    private static readonly HashSet<string> ProperPrefixes = BuildProperPrefixes();

    /// <summary>
    /// Converts <paramref name="input"/> incrementally into hiragana plus any incomplete trailing ASCII romaji buffer.
    /// Pass <paramref name="flushTrailingN"/> = <see langword="true"/> when finalizing composition so a lone trailing
    /// <c>'n'</c> converts to <c>"ん"</c>.
    /// </summary>
    public static RomajiConversionResult Convert(string? input, bool flushTrailingN = false)
    {
        if (string.IsNullOrEmpty(input))
        {
            return new RomajiConversionResult(string.Empty, string.Empty);
        }

        string lower = input.ToLowerInvariant();
        var committed = new StringBuilder(lower.Length);
        int i = 0;

        while (i < lower.Length)
        {
            char c = lower[i];

            // Pass through non-ASCII characters (already hiragana/katakana/kanji/symbols).
            if (c > 0x7F)
            {
                committed.Append(c);
                i++;
                continue;
            }

            // Explicit sokuon: double consonant (except 'n', vowels, and punctuation).
            if (i + 1 < lower.Length && IsSokuonConsonant(c) && lower[i + 1] == c)
            {
                committed.Append('っ');
                i++;
                continue;
            }

            // Hepburn 'tch' -> 'っ' + 'ch' (e.g. "matcha" -> "まっちゃ").
            if (c == 't' && i + 2 < lower.Length && lower[i + 1] == 'c' && lower[i + 2] == 'h')
            {
                committed.Append('っ');
                i++;
                continue;
            }

            // Try longest table match at current index.
            int remaining = lower.Length - i;
            int maxLen = Math.Min(MaxTableKeyLength, remaining);
            string? matchedKana = null;
            int matchedLen = 0;

            for (int len = maxLen; len >= 1; len--)
            {
                string slice = lower.Substring(i, len);
                if (Table.TryGetValue(slice, out string? kana))
                {
                    matchedKana = kana;
                    matchedLen = len;
                    break;
                }
            }

            if (matchedKana is not null)
            {
                committed.Append(matchedKana);
                i += matchedLen;
                continue;
            }

            // Handle 'n' followed by a character that cannot continue na/ni/nu/ne/no/ny-/nn/n'.
            if (c == 'n')
            {
                if (i + 1 < lower.Length)
                {
                    char next = lower[i + 1];
                    if (!IsVowel(next) && next != 'y' && next != 'n' && next != '\'')
                    {
                        committed.Append('ん');
                        i++;
                        continue;
                    }
                }
                else if (flushTrailingN)
                {
                    committed.Append('ん');
                    i++;
                    continue;
                }
            }

            // If the remaining tail is a valid proper prefix of a romaji sequence (e.g. "sh", "ky", "ts", "n"),
            // hold it as pending romaji awaiting the next keystroke.
            string tail = lower[i..];
            if (tail.Length < MaxTableKeyLength && ProperPrefixes.Contains(tail))
            {
                return new RomajiConversionResult(committed.ToString(), tail);
            }

            // Special case: "tc" at end could become "tch..." (sokuon).
            if (tail is "tc")
            {
                return new RomajiConversionResult(committed.ToString(), tail);
            }

            // Unrecognized sequence: keep raw character in committed output and advance.
            committed.Append(c);
            i++;
        }

        return new RomajiConversionResult(committed.ToString(), string.Empty);
    }

    private static bool IsVowel(char c) => c is 'a' or 'i' or 'u' or 'e' or 'o';

    private static bool IsSokuonConsonant(char c) =>
        c is >= 'b' and <= 'z' && !IsVowel(c) && c != 'n';

    private static HashSet<string> BuildProperPrefixes()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in Table.Keys)
        {
            for (int len = 1; len < key.Length; len++)
            {
                set.Add(key[..len]);
            }
        }

        return set;
    }
}
