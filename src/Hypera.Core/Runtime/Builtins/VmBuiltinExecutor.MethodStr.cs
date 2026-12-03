using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    // -------------------------------------------------------------------------
    // BuiltinCallStr (Built-in Expression Methods Returning String)
    // -------------------------------------------------------------------------

    public static string ExecuteBuiltinMethodStr(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var kind = (BuiltinMethodKind)insn.Immediate;
        var w = new CallWindow(engine, frame, insn);
        VariableStore vars = engine.RequireVariableStore();

        switch (kind)
        {
            case BuiltinMethodKind.RepeatString:
            {
                string unit = w.GetStr(0);
                long times = w.GetInt(1);
                if (times <= 0 || string.IsNullOrEmpty(unit)) return string.Empty;
                if (times == 1) return unit;
                var sb = new StringBuilder(checked(unit.Length * (int)times));
                for (int i = 0; i < times; i++) sb.Append(unit);
                return sb.ToString();
            }

            case BuiltinMethodKind.SUBSTRING:
                return EastAsianStringOps.SubstringS(
                    w.GetStr(0),
                    w.GetInt(1, 0L),
                    w.HasArg(2) ? w.GetInt(2, -1L) : -1L,
                    engine.Options.LanguageCodePage);

            case BuiltinMethodKind.SUBSTRINGU:
                return EastAsianStringOps.SubstringU(
                    w.GetStr(0),
                    w.GetInt(1, 0L),
                    w.HasArg(2) ? w.GetInt(2, -1L) : -1L);

            case BuiltinMethodKind.CHARATU:
                return EastAsianStringOps.CharAtU(w.GetStr(0), w.GetInt(1));

            case BuiltinMethodKind.TOUPPER:
                return EastAsianStringOps.ToUpper(w.GetStr(0));

            case BuiltinMethodKind.TOLOWER:
                return EastAsianStringOps.ToLower(w.GetStr(0));

            case BuiltinMethodKind.TOHALF:
                return EastAsianStringOps.ToHalf(w.GetStr(0));

            case BuiltinMethodKind.TOFULL:
                return EastAsianStringOps.ToFull(w.GetStr(0));

            case BuiltinMethodKind.REPLACE:
            {
                int mode = w.HasArg(3) ? (int)w.GetInt(3) : 0;
                if (mode == 1 && w.GetTag(2) == CallArgTag.ByRef)
                {
                    return EastAsianStringOps.Replace(w.GetStr(0), w.GetStr(1), string.Empty, 1, vars.Regexes, w.ResolveRefStrSpan(2));
                }

                return EastAsianStringOps.Replace(w.GetStr(0), w.GetStr(1), w.GetStr(2), mode, vars.Regexes);
            }

            case BuiltinMethodKind.ESCAPE:
                return EastAsianStringOps.Escape(w.GetStr(0));

            case BuiltinMethodKind.UNICODE:
                return EastAsianStringOps.Unicode(w.GetInt(0));

            case BuiltinMethodKind.CONVERT:
                return EastAsianStringOps.ConvertRadix(w.GetInt(0), w.GetInt(1));

            case BuiltinMethodKind.STRJOIN:
            {
                string delim = w.HasArg(1) ? w.GetStr(1, ",") : ",";
                int start = w.HasArg(2) ? (int)w.GetInt(2, 0L) : 0;
                int count = w.HasArg(3) ? (int)w.GetInt(3, -1L) : -1;
                VariableValueKind joinKind = w.ResolveRefValueKind(0);
                return joinKind == VariableValueKind.Str
                    ? EastAsianStringOps.StrJoin(w.ResolveRefStrSpan(0), delim, start, count)
                    : joinKind == VariableValueKind.Real
                        ? EastAsianStringOps.StrJoinReal(w.ResolveRefIntSpan(0), delim, start, count)
                        : EastAsianStringOps.StrJoinInt(w.ResolveRefIntSpan(0), delim, start, count);
            }

            case BuiltinMethodKind.BARSTR:
                return EastAsianStringOps.BarStr(
                    w.GetInt(0),
                    w.GetInt(1),
                    w.GetInt(2),
                    vars.ReplaceConfig.BarChar1,
                    vars.ReplaceConfig.BarChar2);

            case BuiltinMethodKind.MONEYSTR:
                return EastAsianStringOps.MoneyStr(
                    w.GetInt(0),
                    w.HasArg(1) ? w.GetStr(1) : null,
                    vars.ReplaceConfig.MoneyLabel,
                    vars.ReplaceConfig.MoneyFirst);

            case BuiltinMethodKind.GETTIMES:
                return DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);

            case BuiltinMethodKind.GETFONT:
                return engine.CurrentFontName;

            case BuiltinMethodKind.CURRENTALIGN:
                return engine.CurrentAlignmentName;

            case BuiltinMethodKind.GETDOINGFUNCTION:
                return frame.FunctionName;

            case BuiltinMethodKind.ERDNAME:
            {
                var (slotId, _, _) = w.GetByRef(0);
                VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
                return vars.ResolveErdName(slot.Name, w.GetInt(1), w.HasArg(2) ? (int)w.GetInt(2, 1) : 1);
            }

            case BuiltinMethodKind.CSVNAME:
            case BuiltinMethodKind.CSVCALLNAME:
            case BuiltinMethodKind.CSVNICKNAME:
            case BuiltinMethodKind.CSVMASTERNAME:
            case BuiltinMethodKind.CSVCSTR:
                return EvalCsvCharaStr(vars.Characters, kind, w.GetInt(0), w.HasArg(1) ? (int)w.GetInt(1) : 0, w.HasArg(2) && w.GetInt(2) != 0);

            case BuiltinMethodKind.GGETFONT:
                return engine.Graphics.GetFont((int)w.GetInt(0));

            case BuiltinMethodKind.HTML_ESCAPE:
                return HtmlPrintEngine.Escape(w.GetStr(0));

            case BuiltinMethodKind.HTML_TOPLAINTEXT:
                return HtmlPrintEngine.ToPlainText(w.GetStr(0));

            case BuiltinMethodKind.DT_CELL_GETS:
                return EvalDataTableCellGets(engine, w);

            case BuiltinMethodKind.DT_TOXML:
                return EvalDataTableToXml(engine, w);

            case BuiltinMethodKind.XML_TOSTR:
                return vars.Xmls.ToStr(w.GetAnyAsKeyString(0));

            case BuiltinMethodKind.MAP_GET:
                return EvalMapStr(engine, MapSubOp.Get, w);

            case BuiltinMethodKind.MAP_GETKEYS:
                return EvalMapStr(engine, MapSubOp.GetKeys, w);

            case BuiltinMethodKind.MAP_TOXML:
                return EvalMapStr(engine, MapSubOp.ToXml, w);

            // SQLite Extensions (3 Str methods)
            case BuiltinMethodKind.SQL_EXECUTE_SCALAR_STRING:
            case BuiltinMethodKind.SQL_P_EXECUTE_SCALAR_STRING:
            case BuiltinMethodKind.SQL_READER_GET_STRING:
                return EvalSqliteStr(engine, kind, w);

            // Extended Built-in Methods Returning String
            case BuiltinMethodKind.GETCONFIGS:
                return engine.ResolveConfigStr(w.GetStr(0));

            case BuiltinMethodKind.TOSTR:
            {
                long val = w.GetInt(0);
                string fmt = w.HasArg(1) ? w.GetStr(1) : string.Empty;
                return !string.IsNullOrEmpty(fmt)
                    ? val.ToString(fmt, CultureInfo.InvariantCulture)
                    : val.ToString(CultureInfo.InvariantCulture);
            }

            case BuiltinMethodKind.STRFORM:
                return engine.ActiveDynamicEvaluator.EvaluateStrForm(engine, frame, w.GetStr(0));

            case BuiltinMethodKind.GETVARS:
                return engine.ActiveDynamicEvaluator.GetVariableStr(engine, frame, w.GetStr(0));

            case BuiltinMethodKind.GETLINESTR:
            {
                string pat = w.GetStr(0);
                if (string.IsNullOrEmpty(pat))
                {
                    throw new ArgumentException("GETLINESTR pattern cannot be empty.");
                }

                return engine.BuildLineString(pat);
            }

            case BuiltinMethodKind.HTML_GETPRINTEDSTR:
                return engine.ConsoleBuffer.HtmlGetPrintedStr(w.HasArg(0) ? (int)w.GetInt(0) : 0);

            case BuiltinMethodKind.HTML_POPPRINTINGSTR:
                return engine.ConsoleBuffer.HtmlPopPrintingStr();

            case BuiltinMethodKind.HTML_SUBSTRING:
                return HtmlPrintEngine.Substring(w.GetStr(0), (int)w.GetInt(1));

            case BuiltinMethodKind.GETDISPLAYLINE:
                return engine.ConsoleBuffer.GetDisplayLineTopIndexed((int)w.GetInt(0));

            case BuiltinMethodKind.MOUSEB:
                return engine.HoveredButtonValue;

            case BuiltinMethodKind.GETTEXTBOX:
                return engine.TextBoxText;

            case BuiltinMethodKind.LOADTEXT:
            {
                bool isIntNo = w.GetTag(0) != CallArgTag.Str;
                long fileNo = isIntNo ? w.GetInt(0) : -1L;
                string pathArg = isIntNo ? string.Empty : w.GetStr(0);
                bool forceSavDir = w.HasArg(1) && w.GetInt(1) != 0;
                bool forceUtf8 = w.HasArg(2) && w.GetInt(2) != 0;
                return engine.LoadTextFile(isIntNo, fileNo, pathArg, forceSavDir, forceUtf8);
            }

            case BuiltinMethodKind.GETMETHS:
                return EvalGetMethStr(engine, frame, w);

            default:
                return string.Empty;
        }
    }
}
