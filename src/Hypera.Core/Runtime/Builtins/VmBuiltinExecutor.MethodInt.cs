using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    // -------------------------------------------------------------------------
    // BuiltinCallInt (270 Built-in Expression Methods Returning Int64)
    // -------------------------------------------------------------------------

    public static long ExecuteBuiltinMethodInt(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var kind = (BuiltinMethodKind)insn.Immediate;
        var w = new CallWindow(engine, frame, insn);
        VariableStore vars = engine.RequireVariableStore();
        CharacterStore chars = vars.Characters;

        switch (kind)
        {
            case BuiltinMethodKind.ResolveKeywordIndex:
            {
                string varName = w.GetStr(0);
                int dim = (int)w.GetInt(1, 1);
                string key = w.GetStr(2);
                if (vars.TryResolveKeywordIndex(varName, dim, key, out long resolved))
                {
                    return resolved;
                }

                throw new KeyNotFoundException($"Unknown CSV/ERD keyword '{key}' for variable '{varName}'.");
            }

            // Math & RNG (two distinct compile-time instructions: RAND=SFMT rollbackable, RandNew=System.Random live)
            case BuiltinMethodKind.RAND:
                return w.Count <= 1
                    ? vars.Random.NextSfmtInt64(w.GetInt(0))
                    : vars.Random.NextSfmtInt64(w.GetInt(0, 0L), w.GetInt(1));

            case BuiltinMethodKind.RandNew:
                return w.Count <= 1
                    ? vars.Random.NextNewInt64(w.GetInt(0))
                    : vars.Random.NextNewInt64(w.GetInt(0, 0L), w.GetInt(1));

            case BuiltinMethodKind.ABS:
                return SpanBuiltins.Abs(w.GetInt(0));

            case BuiltinMethodKind.SIGN:
                return SpanBuiltins.Sign(w.GetInt(0));

            case BuiltinMethodKind.SQRT:
                return SpanBuiltins.Sqrt(w.GetInt(0));

            case BuiltinMethodKind.CBRT:
                return SpanBuiltins.Cbrt(w.GetInt(0));

            case BuiltinMethodKind.LOG:
                return SpanBuiltins.Log(w.GetInt(0));

            case BuiltinMethodKind.LOG10:
                return SpanBuiltins.Log10(w.GetInt(0));

            case BuiltinMethodKind.EXPONENT:
                return SpanBuiltins.Exponent(w.GetInt(0));

            case BuiltinMethodKind.POWER:
                return SpanBuiltins.Power(w.GetInt(0), w.GetInt(1));

            case BuiltinMethodKind.LIMIT:
                return SpanBuiltins.Limit(w.GetInt(0), w.GetInt(1), w.GetInt(2));

            case BuiltinMethodKind.MIN:
            {
                long best = w.GetInt(0);
                for (int i = 1; i < w.Count; i++)
                {
                    long v = w.GetInt(i);
                    if (v < best) best = v;
                }

                return best;
            }

            case BuiltinMethodKind.MAX:
            {
                long best = w.GetInt(0);
                for (int i = 1; i < w.Count; i++)
                {
                    long v = w.GetInt(i);
                    if (v > best) best = v;
                }

                return best;
            }

            // Skia Real Numeric Profile Math & Trig (IEEE-754 double bits in 64-bit numeric registers)
            case BuiltinMethodKind.ROUND:
                return BitConverter.DoubleToInt64Bits(Math.Round(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.FLOOR:
                return BitConverter.DoubleToInt64Bits(Math.Floor(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.CEIL:
                return BitConverter.DoubleToInt64Bits(Math.Ceiling(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.SIN:
                return BitConverter.DoubleToInt64Bits(Math.Sin(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.COS:
                return BitConverter.DoubleToInt64Bits(Math.Cos(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.TAN:
                return BitConverter.DoubleToInt64Bits(Math.Tan(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.ASIN:
                return BitConverter.DoubleToInt64Bits(Math.Asin(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.ACOS:
                return BitConverter.DoubleToInt64Bits(Math.Acos(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.ATAN:
                return BitConverter.DoubleToInt64Bits(w.Count >= 2
                    ? Math.Atan2(BitConverter.Int64BitsToDouble(w.GetInt(0)), BitConverter.Int64BitsToDouble(w.GetInt(1)))
                    : Math.Atan(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.AbsReal:
                return BitConverter.DoubleToInt64Bits(Math.Abs(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.SqrtReal:
                return BitConverter.DoubleToInt64Bits(Math.Sqrt(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.CbrtReal:
                return BitConverter.DoubleToInt64Bits(Math.Cbrt(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.LogReal:
                return BitConverter.DoubleToInt64Bits(Math.Log(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.Log10Real:
                return BitConverter.DoubleToInt64Bits(Math.Log10(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.ExponentReal:
                return BitConverter.DoubleToInt64Bits(Math.Exp(BitConverter.Int64BitsToDouble(w.GetInt(0))));

            case BuiltinMethodKind.LimitReal:
            {
                double val = BitConverter.Int64BitsToDouble(w.GetInt(0));
                double min = BitConverter.Int64BitsToDouble(w.GetInt(1));
                double max = BitConverter.Int64BitsToDouble(w.GetInt(2));
                double res = val < min ? min : (val > max ? max : val);
                return BitConverter.DoubleToInt64Bits(res);
            }

            case BuiltinMethodKind.MinReal:
            {
                double best = BitConverter.Int64BitsToDouble(w.GetInt(0));
                for (int i = 1; i < w.Count; i++)
                {
                    double v = BitConverter.Int64BitsToDouble(w.GetInt(i));
                    if (v < best) best = v;
                }

                return BitConverter.DoubleToInt64Bits(best);
            }

            case BuiltinMethodKind.MaxReal:
            {
                double best = BitConverter.Int64BitsToDouble(w.GetInt(0));
                for (int i = 1; i < w.Count; i++)
                {
                    double v = BitConverter.Int64BitsToDouble(w.GetInt(i));
                    if (v > best) best = v;
                }

                return BitConverter.DoubleToInt64Bits(best);
            }

            // Bitwise & Array Queries
            case BuiltinMethodKind.GETBIT:
                return SpanBuiltins.GetBit(w.GetInt(0), w.GetInt(1));

            case BuiltinMethodKind.INRANGE:
                return SpanBuiltins.InRange(w.GetInt(0), w.GetInt(1), w.GetInt(2));

            case BuiltinMethodKind.SUMARRAY:
            {
                ReadOnlySpan<long> span = w.ResolveRefIntSpan(0);
                int start = w.HasArg(1) ? (int)w.GetInt(1) : 0;
                int end = w.HasArg(2) ? (int)w.GetInt(2) : span.Length;
                return SpanBuiltins.SumArray(span, start, end);
            }

            case BuiltinMethodKind.MAXARRAY:
            case BuiltinMethodKind.MINARRAY:
            {
                ReadOnlySpan<long> span = w.ResolveRefIntSpan(0);
                int start = w.HasArg(1) ? (int)w.GetInt(1) : 0;
                int end = w.HasArg(2) ? (int)w.GetInt(2) : span.Length;
                return kind == BuiltinMethodKind.MAXARRAY
                    ? SpanBuiltins.MaxArray(span, start, end)
                    : SpanBuiltins.MinArray(span, start, end);
            }

            case BuiltinMethodKind.INRANGEARRAY:
            {
                ReadOnlySpan<long> span = w.ResolveRefIntSpan(0);
                long min = w.GetInt(1);
                long max = w.GetInt(2);
                int start = w.HasArg(3) ? (int)w.GetInt(3) : 0;
                int end = w.HasArg(4) ? (int)w.GetInt(4) : span.Length;
                return SpanBuiltins.InRangeArray(span, min, max, start, end);
            }

            case BuiltinMethodKind.MATCH:
            {
                if (w.ResolveRefValueKind(0) == VariableValueKind.Str)
                {
                    ReadOnlySpan<string> span = w.ResolveRefStrSpan(0);
                    int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                    int end = w.HasArg(3) ? (int)w.GetInt(3) : span.Length;
                    return SpanBuiltins.Match(span, w.GetStr(1), start, end);
                }
                else
                {
                    ReadOnlySpan<long> span = w.ResolveRefIntSpan(0);
                    int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                    int end = w.HasArg(3) ? (int)w.GetInt(3) : span.Length;
                    return SpanBuiltins.Match(span, w.GetInt(1), start, end);
                }
            }

            case BuiltinMethodKind.CMATCH:
            {
                var (slotId, _, fixedSub) = w.GetByRef(0);
                ReadOnlySpan<long> sub = fixedSub >= 0 ? [fixedSub] : [];
                int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                int end = w.HasArg(3) ? (int)w.GetInt(3) : chars.Count;
                return w.GetTag(1) == CallArgTag.Str
                    ? chars.CMatchStr(slotId, sub, w.GetStr(1), start, end)
                    : chars.CMatchInt(slotId, sub, w.GetInt(1), start, end);
            }

            case BuiltinMethodKind.SUMCARRAY:
            {
                var (slotId, _, fixedSub) = w.GetByRef(0);
                ReadOnlySpan<long> sub = fixedSub >= 0 ? [fixedSub] : [];
                int start = w.HasArg(1) ? (int)w.GetInt(1) : 0;
                int end = w.HasArg(2) ? (int)w.GetInt(2) : chars.Count;
                return chars.SumCArray(slotId, sub, start, end);
            }

            case BuiltinMethodKind.MAXCARRAY:
            case BuiltinMethodKind.MINCARRAY:
            {
                var (slotId, _, fixedSub) = w.GetByRef(0);
                ReadOnlySpan<long> sub = fixedSub >= 0 ? [fixedSub] : [];
                int start = w.HasArg(1) ? (int)w.GetInt(1) : 0;
                int end = w.HasArg(2) ? (int)w.GetInt(2) : chars.Count;
                return chars.MaxCArray(slotId, sub, start, end, isMax: kind == BuiltinMethodKind.MAXCARRAY);
            }

            case BuiltinMethodKind.INRANGECARRAY:
            {
                var (slotId, _, fixedSub) = w.GetByRef(0);
                ReadOnlySpan<long> sub = fixedSub >= 0 ? [fixedSub] : [];
                int start = w.HasArg(3) ? (int)w.GetInt(3) : 0;
                int end = w.HasArg(4) ? (int)w.GetInt(4) : chars.Count;
                return chars.InRangeCArray(slotId, sub, w.GetInt(1), w.GetInt(2), start, end);
            }

            case BuiltinMethodKind.FINDELEMENT:
            case BuiltinMethodKind.FINDLASTELEMENT:
            {
                bool isLast = kind == BuiltinMethodKind.FINDLASTELEMENT;
                if (w.ResolveRefValueKind(0) == VariableValueKind.Str)
                {
                    ReadOnlySpan<string> span = w.ResolveRefStrSpan(0);
                    int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                    int end = w.HasArg(3) ? (int)w.GetInt(3) : span.Length;
                    bool isExact = w.HasArg(4) && w.GetInt(4) != 0;
                    return SpanBuiltins.FindElement(span, w.GetStr(1), vars.Regexes, start, end, isExact, isLast);
                }
                else
                {
                    ReadOnlySpan<long> span = w.ResolveRefIntSpan(0);
                    int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                    int end = w.HasArg(3) ? (int)w.GetInt(3) : span.Length;
                    return SpanBuiltins.FindElement(span, w.GetInt(1), start, end, isLast);
                }
            }

            case BuiltinMethodKind.GROUPMATCH:
            {
                if (w.GetTag(0) == CallArgTag.Str)
                {
                    string target = w.GetStr(0);
                    long hits = 0;
                    for (int i = 1; i < w.Count; i++)
                    {
                        if (string.Equals(target, w.GetStr(i), StringComparison.Ordinal)) hits++;
                    }

                    return hits;
                }
                else
                {
                    long target = w.GetInt(0);
                    long hits = 0;
                    for (int i = 1; i < w.Count; i++)
                    {
                        if (target == w.GetInt(i)) hits++;
                    }

                    return hits;
                }
            }

            case BuiltinMethodKind.ALLSAMES:
            {
                if (w.Count <= 1) return 1L;
                if (w.GetTag(0) == CallArgTag.Str)
                {
                    var arr = new string[w.Count];
                    for (int i = 0; i < w.Count; i++) arr[i] = w.GetStr(i);
                    return SpanBuiltins.AllSames(arr);
                }
                else
                {
                    var arr = new long[w.Count];
                    for (int i = 0; i < w.Count; i++) arr[i] = w.GetInt(i);
                    return SpanBuiltins.AllSames(arr);
                }
            }

            case BuiltinMethodKind.NOSAMES:
            {
                if (w.Count <= 1) return 1L;
                if (w.GetTag(0) == CallArgTag.Str)
                {
                    var arr = new string[w.Count];
                    for (int i = 0; i < w.Count; i++) arr[i] = w.GetStr(i);
                    return SpanBuiltins.NoSames(arr);
                }
                else
                {
                    var arr = new long[w.Count];
                    for (int i = 0; i < w.Count; i++) arr[i] = w.GetInt(i);
                    return SpanBuiltins.NoSames(arr);
                }
            }

            case BuiltinMethodKind.ARRAYMSORT:
                return EvalArrayMultiSort(engine, w);

            case BuiltinMethodKind.ARRAYMSORTEX:
                return EvalArrayMultiSortEx(engine, w);

            case BuiltinMethodKind.GETPALAMLV:
                return vars.GetPalamLv(w.GetInt(0), w.GetInt(1));

            case BuiltinMethodKind.GETEXPLV:
                return vars.GetExpLv(w.GetInt(0), w.GetInt(1));

            case BuiltinMethodKind.GETNUM:
            {
                var (slotId, _, _) = w.GetByRef(0);
                VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
                int dim = w.HasArg(2) ? (int)w.GetInt(2, 1) : 1;
                return vars.TryResolveKeywordIndex(slot.Name, dim, w.GetStr(1), out long idx) ? idx : -1L;
            }

            case BuiltinMethodKind.GETNUMB:
                return vars.TryResolveKeywordIndex(w.GetStr(0), 1, w.GetStr(1), out long idxB) ? idxB : -1L;

            case BuiltinMethodKind.VARSIZE:
            {
                string vName = w.GetStr(0);
                int dim = w.HasArg(1) ? (int)w.GetInt(1, 0) : 0;
                if (frame.TryGetLocal(vName, vars.CompilerOptions.IgnoreCase, out FrameLocalStorage? loc) && loc is not null)
                {
                    return loc.GetDimensionLength(dim);
                }

                string resolved = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(vars, frame, vName, null);
                if (!vars.TryResolveSlot(resolved, out int slotId))
                {
                    return 0L;
                }

                VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
                if (slot.IsCharaData && chars.TryGetSchema(slotId, out CharacterSlotSchema? cs) && cs is not null)
                {
                    return dim switch { 0 => cs.Dim0, 1 => cs.Dim1, 2 => cs.Dim2, _ => 0 };
                }

                return slot.GetDimensionLength(dim);
            }

            // Character Queries
            case BuiltinMethodKind.GETCHARA:
                return chars.GetChara(w.GetInt(0), w.GetInt(1, 0L));

            case BuiltinMethodKind.GETSPCHARA:
                return chars.GetSpChara(w.GetInt(0));

            case BuiltinMethodKind.EXISTCSV:
                return chars.HasTemplate(w.GetInt(0), sp: w.GetInt(1, 0L) != 0) ? 1L : 0L;

            case BuiltinMethodKind.FINDCHARA:
            case BuiltinMethodKind.FINDLASTCHARA:
            {
                bool isLast = kind == BuiltinMethodKind.FINDLASTCHARA;
                var (slotId, _, fixedSub) = w.GetByRef(0);
                ReadOnlySpan<long> sub = fixedSub >= 0 ? [fixedSub] : [];
                int start = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                int end = w.HasArg(3) ? (int)w.GetInt(3) : chars.Count;
                return w.GetTag(1) == CallArgTag.Str
                    ? chars.FindCharaStr(slotId, sub, w.GetStr(1), start, end, isLast)
                    : chars.FindCharaInt(slotId, sub, w.GetInt(1), start, end, isLast);
            }

            case BuiltinMethodKind.CSVBASE:
            case BuiltinMethodKind.CSVABL:
            case BuiltinMethodKind.CSVMARK:
            case BuiltinMethodKind.CSVEXP:
            case BuiltinMethodKind.CSVRELATION:
            case BuiltinMethodKind.CSVTALENT:
            case BuiltinMethodKind.CSVCFLAG:
            case BuiltinMethodKind.CSVEQUIP:
            case BuiltinMethodKind.CSVJUEL:
                return EvalCsvCharaInt(chars, kind, w.GetInt(0), (int)w.GetInt(1), w.GetInt(2) != 0);

            // String Int Queries
            case BuiltinMethodKind.STRLENS:
                return EastAsianStringOps.GetStrlenS(w.GetStr(0), engine.Options.LanguageCodePage);

            case BuiltinMethodKind.STRLENSU:
                return EastAsianStringOps.GetStrlenSU(w.GetStr(0));

            case BuiltinMethodKind.STRFIND:
                return EastAsianStringOps.StrFind(w.GetStr(0), w.GetStr(1), w.GetInt(2, 0L), engine.Options.LanguageCodePage);

            case BuiltinMethodKind.STRFINDU:
                return EastAsianStringOps.StrFindU(w.GetStr(0), w.GetStr(1), w.GetInt(2, 0L));

            case BuiltinMethodKind.STRCOUNT:
                return EastAsianStringOps.StrCount(w.GetStr(0), w.GetStr(1), vars.Regexes);

            case BuiltinMethodKind.ISNUMERIC:
                return EastAsianStringOps.IsNumeric(w.GetStr(0)) ? 1L : 0L;

            case BuiltinMethodKind.ENCODETOUNI:
                return EastAsianStringOps.EncodeToUni(w.GetStr(0), (int)w.GetInt(1, 0L));

            case BuiltinMethodKind.UNICODEBYTE:
                return EastAsianStringOps.UnicodeByte(w.GetStr(0));

            case BuiltinMethodKind.LINEISEMPTY:
                return !engine.ConsoleBuffer.HasPendingLine ? 1L : 0L;

            case BuiltinMethodKind.REGEXPMATCH:
            {
                string src = w.GetStr(0);
                string pat = w.GetStr(1);
                if (w.Count == 4 && w.GetTag(2) == CallArgTag.ByRef && w.GetTag(3) == CallArgTag.ByRef)
                {
                    Span<string> outGroups = w.ResolveRefStrSpan(3);
                    int mCount = vars.Regexes.Match(src, pat, out int gCount, outGroups);
                    w.WriteRefScalarInt(2, gCount);
                    return mCount;
                }

                bool writeToResults = w.Count >= 3 && w.GetInt(2) != 0;
                int matches = vars.Regexes.Match(src, pat, out int groups, writeToResults ? vars.ResultsSpan : default);
                if (writeToResults && vars.ResultSpan.Length > 1)
                {
                    vars.ResultSpan[1] = groups;
                }

                return matches;
            }

            // Time, Color & Console Queries
            case BuiltinMethodKind.PRINTCPERLINE:
                return engine.Options.PrintCPerLine;

            case BuiltinMethodKind.PRINTCLENGTH:
                return engine.Options.PrintCLength;

            case BuiltinMethodKind.SAVENOS:
                return engine.Options.SaveDataNos;

            case BuiltinMethodKind.GETMILLISECOND:
                return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            case BuiltinMethodKind.GETSECOND:
                return DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            case BuiltinMethodKind.GETTIME:
            {
                DateTime now = DateTime.Now;
                long packed = now.Year;
                packed = (packed * 100) + now.Month;
                packed = (packed * 100) + now.Day;
                packed = (packed * 100) + now.Hour;
                packed = (packed * 100) + now.Minute;
                packed = (packed * 100) + now.Second;
                packed = (packed * 1000) + now.Millisecond;
                return packed;
            }

            case BuiltinMethodKind.GETCOLOR:
                return RgbaToRgb24(engine.CurrentForeColorRgba);

            case BuiltinMethodKind.GETDEFCOLOR:
                return RgbaToRgb24(engine.Options.ForeColorRgba);

            case BuiltinMethodKind.GETBGCOLOR:
                return RgbaToRgb24(engine.CurrentBackColorRgba);

            case BuiltinMethodKind.GETDEFBGCOLOR:
                return RgbaToRgb24(engine.Options.BackColorRgba);

            case BuiltinMethodKind.GETFOCUSCOLOR:
                return RgbaToRgb24(engine.Options.FocusColorRgba);

            case BuiltinMethodKind.GETSTYLE:
                return engine.CurrentFontStyle;

            case BuiltinMethodKind.CURRENTREDRAW:
                return engine.CurrentRedrawMode;

            case BuiltinMethodKind.ISSKIP:
                return engine.IsSkipDisplay ? 1L : 0L;

            case BuiltinMethodKind.COLOR_FROMRGB:
            {
                long r = w.GetInt(0);
                long g = w.GetInt(1);
                long b = w.GetInt(2);
                if ((ulong)r > 255 || (ulong)g > 255 || (ulong)b > 255)
                {
                    throw new ArgumentOutOfRangeException(nameof(r), "COLOR_FROMRGB channels must be in 0..255.");
                }

                return (r << 16) | (g << 8) | b;
            }

            case BuiltinMethodKind.COLOR_FROMNAME:
                return RenderingColor.TryColorFromName(w.GetStr(0), out long rgb24) ? rgb24 : -1L;

            case BuiltinMethodKind.CLIENTWIDTH:
                return engine.Viewport.LogicalWidth;

            case BuiltinMethodKind.CLIENTHEIGHT:
                return engine.Viewport.LogicalHeight;

            case BuiltinMethodKind.CHKFONT:
            {
                string fontQuery = w.GetStr(0);
                bool found = engine.Fonts.HasFont(fontQuery);
                if (!found && !string.IsNullOrWhiteSpace(fontQuery))
                {
                    engine.RecordDiagnostic(
                        "FONT",
                        $"CHKFONT miss: '{fontQuery}' not found (custom aliases: {string.Join(", ", engine.Fonts.CustomFamilyNames)})",
                        dedupeKey: $"CHKFONT:{fontQuery.Trim()}");
                }

                return found ? 1L : 0L;
            }

            case BuiltinMethodKind.CHKDATA:
            {
                long status = engine.CheckSaveSlot((int)w.GetInt(0), out string summary);
                return SetResults0AndReturn(vars, summary, status);
            }

            case BuiltinMethodKind.EXISTFILE:
                return engine.FileSystem.FileExists(w.GetStr(0)) ? 1L : 0L;

            case BuiltinMethodKind.EXISTSOUND:
                return engine.CheckSoundExists(w.GetStr(0)) ? 1L : 0L;

            case BuiltinMethodKind.EXISTFUNCTION:
                return engine.FunctionExists(w.GetStr(0)) ? 1L : 0L;

            case BuiltinMethodKind.HTML_STRINGLEN:
                return w.GetInt(1, 0L) != 0
                    ? HtmlPrintEngine.ToPlainText(w.GetStr(0)).Length
                    : EastAsianStringOps.GetStrlenS(HtmlPrintEngine.ToPlainText(w.GetStr(0)), engine.Options.LanguageCodePage);


            default:
                return ExecuteBuiltinMethodIntExtended(engine, frame, kind, w, vars);
        }
    }
}
