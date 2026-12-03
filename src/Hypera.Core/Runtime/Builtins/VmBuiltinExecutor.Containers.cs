using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    // -------------------------------------------------------------------------
    // Shared Subsystem Implementation Helpers
    // -------------------------------------------------------------------------

    private static long EvalDataTableInt(EmueraEngine engine, DataTableSubOp op, CallWindow w)
    {
        VariableStore vars = engine.RequireVariableStore();
        DataTableStore dt = vars.DataTables;

        switch (op)
        {
            case DataTableSubOp.Create: return dt.Create(w.GetStr(0));
            case DataTableSubOp.Exist: return dt.Exists(w.GetStr(0));
            case DataTableSubOp.Release: return dt.Release(w.GetStr(0));
            case DataTableSubOp.Clear: return dt.Clear(w.GetStr(0));
            case DataTableSubOp.NoCase: return dt.SetNoCase(w.GetStr(0), w.GetInt(1));

            case DataTableSubOp.ColumnAdd:
            {
                string table = w.GetStr(0);
                string col = w.GetStr(1);
                bool allowNull = !w.HasArg(3) || w.GetInt(3, 1L) != 0;
                if (!w.HasArg(2)) return dt.AddColumn(table, col, typeof(string), allowNull);
                return w.GetTag(2) == CallArgTag.Str
                    ? dt.AddColumnByTypeName(table, col, w.GetStr(2), allowNull)
                    : dt.AddColumnByCode(table, col, w.GetInt(2), allowNull);
            }

            case DataTableSubOp.ColumnExist: return dt.ColumnExists(w.GetStr(0), w.GetStr(1));
            case DataTableSubOp.ColumnRemove: return dt.RemoveColumn(w.GetStr(0), w.GetStr(1));
            case DataTableSubOp.ColumnLength: return dt.ColumnLength(w.GetStr(0));
            case DataTableSubOp.ColumnNames:
            {
                Span<string> dst = w.Count >= 2 && w.GetTag(1) == CallArgTag.ByRef
                    ? w.ResolveRefStrSpan(1)
                    : vars.ResultsSpan;
                return dt.ColumnNames(w.GetStr(0), dst);
            }

            case DataTableSubOp.ColumnOptions:
            {
                object? defVal = w.GetTag(2) == CallArgTag.Str ? w.GetStr(2) : w.GetInt(2);
                long res = dt.SetColumnDefault(w.GetStr(0), w.GetStr(1), defVal);
                vars.Result = res;
                return res;
            }

            case DataTableSubOp.RowAdd:
            case DataTableSubOp.RowSet:
            {
                bool isSet = op == DataTableSubOp.RowSet;
                int offset = isSet ? 2 : 1;
                string table = w.GetStr(0);
                long rowId = isSet ? w.GetInt(1) : 0L;

                if (w.Count == offset + 3 && w.GetTag(offset) == CallArgTag.ByRef && w.GetTag(offset + 1) == CallArgTag.ByRef)
                {
                    ReadOnlySpan<string> names = w.ResolveRefStrSpan(offset);
                    int cnt = (int)Math.Min(names.Length, w.GetInt(offset + 2));
                    var fields = new (string, object?)[Math.Max(0, cnt)];
                    if (w.ResolveRefValueKind(offset + 1) == VariableValueKind.Str)
                    {
                        ReadOnlySpan<string> vals = w.ResolveRefStrSpan(offset + 1);
                        cnt = Math.Min(cnt, vals.Length);
                        for (int i = 0; i < cnt; i++) fields[i] = (names[i], vals[i]);
                    }
                    else
                    {
                        ReadOnlySpan<long> vals = w.ResolveRefIntSpan(offset + 1);
                        cnt = Math.Min(cnt, vals.Length);
                        for (int i = 0; i < cnt; i++) fields[i] = (names[i], vals[i]);
                    }

                    return isSet ? dt.SetRow(table, rowId, fields.AsSpan(0, cnt)) : dt.AddRow(table, fields.AsSpan(0, cnt));
                }

                int pairCount = (w.Count - offset) / 2;
                var pairs = pairCount > 0 ? new (string, object?)[pairCount] : [];
                for (int i = 0; i < pairCount; i++)
                {
                    int nameIdx = offset + (i * 2);
                    int valIdx = nameIdx + 1;
                    object? val = w.GetTag(valIdx) switch
                    {
                        CallArgTag.Str => w.GetStr(valIdx),
                        CallArgTag.Int => w.GetInt(valIdx),
                        _ => null,
                    };
                    pairs[i] = (w.GetStr(nameIdx), val);
                }

                return isSet ? dt.SetRow(table, rowId, pairs) : dt.AddRow(table, pairs);
            }

            case DataTableSubOp.RowRemove:
            {
                if (w.Count == 3 && w.GetTag(1) == CallArgTag.ByRef)
                {
                    return dt.RemoveRows(w.GetStr(0), w.ResolveRefIntSpan(1), (int)w.GetInt(2));
                }

                return dt.RemoveRow(w.GetStr(0), w.GetInt(1));
            }

            case DataTableSubOp.RowLength:
                return dt.RowLength(w.GetStr(0));

            case DataTableSubOp.CellGet:
                return dt.GetCellInt(w.GetStr(0), w.GetInt(1), w.GetStr(2), w.HasArg(3) && w.GetInt(3) != 0);

            case DataTableSubOp.CellIsNull:
                return dt.IsCellNull(w.GetStr(0), w.GetInt(1), w.GetStr(2), w.HasArg(3) && w.GetInt(3) != 0);

            case DataTableSubOp.CellSet:
            {
                object? val = !w.HasArg(3)
                    ? null
                    : w.GetTag(3) == CallArgTag.Str ? w.GetStr(3) : w.GetInt(3);
                bool asId = w.HasArg(4) && w.GetInt(4) != 0;
                return dt.SetCell(w.GetStr(0), w.GetInt(1), w.GetStr(2), val, asId);
            }

            case DataTableSubOp.Select:
            {
                string? filter = w.HasArg(1) ? w.GetStr(1) : null;
                string? sort = w.HasArg(2) ? w.GetStr(2) : null;
                if (w.Count >= 4 && w.GetTag(3) == CallArgTag.ByRef)
                {
                    return dt.Select(w.GetStr(0), filter, sort, w.ResolveRefIntSpan(3), writeCountAtIndexZero: false);
                }

                return dt.Select(w.GetStr(0), filter, sort, vars.ResultSpan, writeCountAtIndexZero: true);
            }

            case DataTableSubOp.FromXml:
                return dt.FromXml(w.GetStr(0), w.GetStr(1), w.GetStr(2));

            default:
                return 0L;
        }
    }

    private static string EvalDataTableCellGets(EmueraEngine engine, CallWindow w) =>
        engine.RequireVariableStore().DataTables.GetCellStr(
            w.GetStr(0),
            w.GetInt(1),
            w.GetStr(2),
            w.HasArg(3) && w.GetInt(3) != 0);

    private static string EvalDataTableToXml(EmueraEngine engine, CallWindow w)
    {
        VariableStore vars = engine.RequireVariableStore();
        string dataXml = vars.DataTables.ToXml(w.GetStr(0), out string schemaXml);
        if (w.Count >= 2 && w.GetTag(1) == CallArgTag.ByRef)
        {
            w.WriteRefScalarStr(1, schemaXml);
        }
        else if (vars.ResultsSpan.Length > 1)
        {
            vars.ResultsSpan[1] = schemaXml;
        }

        return dataXml;
    }

    private static long EvalXmlInt(EmueraEngine engine, XmlSubOp op, CallWindow w)
    {
        VariableStore vars = engine.RequireVariableStore();
        XmlStore xmls = vars.Xmls;

        switch (op)
        {
            case XmlSubOp.Document:
                return xmls.CreateDocument(w.GetAnyAsKeyString(0), w.GetStr(1));

            case XmlSubOp.Exist:
                return xmls.Exists(w.GetAnyAsKeyString(0));

            case XmlSubOp.Release:
                return xmls.Release(w.GetAnyAsKeyString(0));

            case XmlSubOp.Get:
            case XmlSubOp.GetByName:
            {
                bool byName = op == XmlSubOp.GetByName;
                bool isDocKey = w.GetTag(0) == CallArgTag.Int || (byName && w.GetTag(0) == CallArgTag.Str);
                string keyOrInline = isDocKey ? w.GetAnyAsKeyString(0) : (w.GetTag(0) == CallArgTag.ByRef ? w.ReadRefScalarStr(0) : w.GetStr(0));
                long style = w.HasArg(3) ? w.GetInt(3) : 0L;

                Span<string> dest = default;
                if (w.Count >= 3)
                {
                    if (w.GetTag(2) == CallArgTag.ByRef)
                    {
                        dest = w.ResolveRefStrSpan(2);
                    }
                    else if (w.GetInt(2) != 0)
                    {
                        dest = vars.ResultsSpan;
                    }
                }

                return xmls.Get(keyOrInline, isDocKey, w.GetStr(1), dest, style);
            }

            case XmlSubOp.Set:
            case XmlSubOp.SetByName:
            {
                bool byName = op == XmlSubOp.SetByName;
                bool isRefXml = w.GetTag(0) == CallArgTag.ByRef;
                bool isDocKey = !isRefXml && (w.GetTag(0) == CallArgTag.Int || byName);
                string keyOrInline = isRefXml ? w.ReadRefScalarStr(0) : w.GetAnyAsKeyString(0);
                bool setAll = w.HasArg(3) && w.GetInt(3) != 0;
                long style = w.HasArg(4) ? w.GetInt(4) : 0L;
                long count = xmls.Set(keyOrInline, isDocKey, w.GetStr(1), w.GetStr(2), out string? mutated, setAll, style);
                if (isRefXml && mutated is not null)
                {
                    w.WriteRefScalarStr(0, mutated);
                }

                return count;
            }

            case XmlSubOp.AddNode:
            case XmlSubOp.AddNodeByName:
            {
                bool byName = op == XmlSubOp.AddNodeByName;
                bool isRefXml = w.GetTag(0) == CallArgTag.ByRef;
                bool isDocKey = !isRefXml && (w.GetTag(0) == CallArgTag.Int || byName);
                string keyOrInline = isRefXml ? w.ReadRefScalarStr(0) : w.GetAnyAsKeyString(0);
                int method = w.HasArg(3) ? (int)w.GetInt(3) : 0;
                bool setAll = w.HasArg(4) && w.GetInt(4) != 0;
                long count = xmls.AddNode(keyOrInline, isDocKey, w.GetStr(1), w.GetStr(2), out string? mutated, method, setAll);
                if (isRefXml && mutated is not null)
                {
                    w.WriteRefScalarStr(0, mutated);
                }

                return count;
            }

            case XmlSubOp.AddAttribute:
            case XmlSubOp.AddAttributeByName:
            {
                bool byName = op == XmlSubOp.AddAttributeByName;
                bool isRefXml = w.GetTag(0) == CallArgTag.ByRef;
                bool isDocKey = !isRefXml && (w.GetTag(0) == CallArgTag.Int || byName);
                string keyOrInline = isRefXml ? w.ReadRefScalarStr(0) : w.GetAnyAsKeyString(0);
                string attrVal = w.HasArg(3) ? w.GetStr(3) : string.Empty;
                int method = w.HasArg(4) ? (int)w.GetInt(4) : 0;
                bool setAll = w.HasArg(5) && w.GetInt(5) != 0;
                long count = xmls.AddAttribute(keyOrInline, isDocKey, w.GetStr(1), w.GetStr(2), attrVal, out string? mutated, method, setAll);
                if (isRefXml && mutated is not null)
                {
                    w.WriteRefScalarStr(0, mutated);
                }

                return count;
            }

            case XmlSubOp.RemoveNode:
            case XmlSubOp.RemoveNodeByName:
            case XmlSubOp.RemoveAttribute:
            case XmlSubOp.RemoveAttributeByName:
            {
                bool byName = op is XmlSubOp.RemoveNodeByName or XmlSubOp.RemoveAttributeByName;
                bool isAttr = op is XmlSubOp.RemoveAttribute or XmlSubOp.RemoveAttributeByName;
                bool isRefXml = w.GetTag(0) == CallArgTag.ByRef;
                bool isDocKey = !isRefXml && (w.GetTag(0) == CallArgTag.Int || byName);
                string keyOrInline = isRefXml ? w.ReadRefScalarStr(0) : w.GetAnyAsKeyString(0);
                bool setAll = w.HasArg(2) && w.GetInt(2) != 0;
                long count = xmls.Remove(keyOrInline, isDocKey, w.GetStr(1), isAttr, out string? mutated, setAll);
                if (isRefXml && mutated is not null)
                {
                    w.WriteRefScalarStr(0, mutated);
                }

                return count;
            }

            case XmlSubOp.Replace:
            case XmlSubOp.ReplaceByName:
            {
                if (w.Count == 2)
                {
                    return xmls.Replace(w.GetAnyAsKeyString(0), isDocumentKey: true, xpath: null, w.GetStr(1), out _);
                }

                bool byName = op == XmlSubOp.ReplaceByName;
                bool isRefXml = w.GetTag(0) == CallArgTag.ByRef;
                bool isDocKey = !isRefXml && (w.GetTag(0) == CallArgTag.Int || byName);
                string keyOrInline = isRefXml ? w.ReadRefScalarStr(0) : w.GetAnyAsKeyString(0);
                bool setAll = w.HasArg(3) && w.GetInt(3) != 0;
                long count = xmls.Replace(keyOrInline, isDocKey, w.GetStr(1), w.GetStr(2), out string? mutated, setAll);
                if (isRefXml && mutated is not null)
                {
                    w.WriteRefScalarStr(0, mutated);
                }

                return count;
            }

            default:
                return 0L;
        }
    }

    private static long EvalMapInt(EmueraEngine engine, MapSubOp op, CallWindow w)
    {
        MapStore maps = engine.RequireVariableStore().Maps;
        return op switch
        {
            MapSubOp.Create => maps.Create(w.GetStr(0)),
            MapSubOp.Exist => maps.Exists(w.GetStr(0)),
            MapSubOp.Release => maps.Release(w.GetStr(0)),
            MapSubOp.Clear => maps.Clear(w.GetStr(0)),
            MapSubOp.Size => maps.Size(w.GetStr(0)),
            MapSubOp.Has => maps.Has(w.GetStr(0), w.GetStr(1)),
            MapSubOp.Set => maps.Set(w.GetStr(0), w.GetStr(1), w.GetStr(2)),
            MapSubOp.Remove => maps.Remove(w.GetStr(0), w.GetStr(1)),
            MapSubOp.FromXml => maps.FromXml(w.GetStr(0), w.GetStr(1)),
            _ => 0L,
        };
    }

    private static string EvalMapStr(EmueraEngine engine, MapSubOp op, CallWindow w)
    {
        VariableStore vars = engine.RequireVariableStore();
        MapStore maps = vars.Maps;

        switch (op)
        {
            case MapSubOp.Get:
                return maps.Get(w.GetStr(0), w.GetStr(1));

            case MapSubOp.ToXml:
                return maps.ToXml(w.GetStr(0));

            case MapSubOp.GetKeys:
            {
                if (w.Count == 1)
                {
                    return maps.GetKeysCsv(w.GetStr(0));
                }

                if (w.Count == 3 && w.GetTag(1) == CallArgTag.ByRef)
                {
                    if (w.GetInt(2) == 0) return string.Empty;
                    vars.Result = maps.GetKeysToSpan(w.GetStr(0), w.ResolveRefStrSpan(1));
                    return string.Empty;
                }

                if (w.GetInt(1) == 0)
                {
                    return string.Empty;
                }

                vars.Result = maps.GetKeysToSpan(w.GetStr(0), vars.ResultsSpan);
                return vars.Results;
            }

            default:
                return string.Empty;
        }
    }
}
