using System.Data;
using System.Globalization;
using System.Text;

namespace Hypera.Persistence;

public static partial class EraSaveSerializer
{
    private static void WriteStrArray1D(BinaryWriter w, string[] arr)
    {
        w.Write(arr.Length);
        int emptyRun = 0;
        for (int i = 0; i < arr.Length; i++)
        {
            string s = arr[i] ?? string.Empty;
            if (s.Length == 0)
            {
                emptyRun++;
            }
            else
            {
                if (emptyRun > 0)
                {
                    w.Write(EbdbZero);
                    WriteEbdbInt(w, emptyRun);
                    emptyRun = 0;
                }

                WriteEbdbString(w, s);
            }
        }

        w.Write(EbdbEoD);
    }

    private static string[] ReadStrArray1D(BinaryReader r)
    {
        int len = r.ReadInt32();
        if (len < 0)
        {
            throw new InvalidDataException($"Invalid StrArray1D length: {len}.");
        }

        string[] arr = new string[len];
        Array.Fill(arr, string.Empty);
        int idx = 0;

        while (true)
        {
            byte token = r.ReadByte();
            if (token == EbdbEoD)
            {
                break;
            }

            if (token == EbdbZero)
            {
                idx += checked((int)ReadEbdbInt(r));
            }
            else if (token == EbdbString)
            {
                string s = r.ReadString();
                if ((uint)idx < (uint)arr.Length)
                {
                    arr[idx] = s;
                }

                idx++;
            }
            else
            {
                throw new InvalidDataException($"Unexpected token 0x{token:X2} in StrArray1D.");
            }
        }

        return arr;
    }

    private static void WriteStrArray2D(BinaryWriter w, string[,] arr)
    {
        int d0 = arr.GetLength(0);
        int d1 = arr.GetLength(1);
        w.Write(d0);
        w.Write(d1);

        int emptyRowRun = 0;
        for (int i = 0; i < d0; i++)
        {
            if (IsEmptyRow(arr, i, d1))
            {
                emptyRowRun++;
                continue;
            }

            if (emptyRowRun > 0)
            {
                w.Write(EbdbZeroA1);
                WriteEbdbInt(w, emptyRowRun);
                emptyRowRun = 0;
            }

            int emptyRun = 0;
            for (int j = 0; j < d1; j++)
            {
                string s = arr[i, j] ?? string.Empty;
                if (s.Length == 0)
                {
                    emptyRun++;
                }
                else
                {
                    if (emptyRun > 0)
                    {
                        w.Write(EbdbZero);
                        WriteEbdbInt(w, emptyRun);
                        emptyRun = 0;
                    }

                    WriteEbdbString(w, s);
                }
            }

            w.Write(EbdbEoA1);
        }

        w.Write(EbdbEoD);
    }

    private static string[,] ReadStrArray2D(BinaryReader r)
    {
        int d0 = r.ReadInt32();
        int d1 = r.ReadInt32();
        if (d0 < 0 || d1 < 0)
        {
            throw new InvalidDataException($"Invalid StrArray2D dimensions: {d0}x{d1}.");
        }

        string[,] arr = new string[d0, d1];
        for (int a = 0; a < d0; a++)
        {
            for (int b = 0; b < d1; b++)
            {
                arr[a, b] = string.Empty;
            }
        }

        int i = 0, j = 0;
        while (true)
        {
            byte token = r.ReadByte();
            if (token == EbdbEoD)
            {
                break;
            }

            if (token == EbdbEoA1)
            {
                i++;
                j = 0;
            }
            else if (token == EbdbZeroA1)
            {
                i += checked((int)ReadEbdbInt(r));
                j = 0;
            }
            else if (token == EbdbZero)
            {
                j += checked((int)ReadEbdbInt(r));
            }
            else if (token == EbdbString)
            {
                string s = r.ReadString();
                if ((uint)i < (uint)d0 && (uint)j < (uint)d1)
                {
                    arr[i, j] = s;
                }

                j++;
            }
            else
            {
                throw new InvalidDataException($"Unexpected token 0x{token:X2} in StrArray2D.");
            }
        }

        return arr;
    }

    private static void WriteStrArray3D(BinaryWriter w, string[,,] arr)
    {
        int d0 = arr.GetLength(0);
        int d1 = arr.GetLength(1);
        int d2 = arr.GetLength(2);
        w.Write(d0);
        w.Write(d1);
        w.Write(d2);

        int emptySliceRun = 0;
        for (int i = 0; i < d0; i++)
        {
            if (IsEmptySlice3D(arr, i, d1, d2))
            {
                emptySliceRun++;
                continue;
            }

            if (emptySliceRun > 0)
            {
                w.Write(EbdbZeroA2);
                WriteEbdbInt(w, emptySliceRun);
                emptySliceRun = 0;
            }

            int emptyRowRun = 0;
            for (int j = 0; j < d1; j++)
            {
                if (IsEmptyRow3D(arr, i, j, d2))
                {
                    emptyRowRun++;
                    continue;
                }

                if (emptyRowRun > 0)
                {
                    w.Write(EbdbZeroA1);
                    WriteEbdbInt(w, emptyRowRun);
                    emptyRowRun = 0;
                }

                int emptyRun = 0;
                for (int k = 0; k < d2; k++)
                {
                    string s = arr[i, j, k] ?? string.Empty;
                    if (s.Length == 0)
                    {
                        emptyRun++;
                    }
                    else
                    {
                        if (emptyRun > 0)
                        {
                            w.Write(EbdbZero);
                            WriteEbdbInt(w, emptyRun);
                            emptyRun = 0;
                        }

                        WriteEbdbString(w, s);
                    }
                }

                w.Write(EbdbEoA1);
            }

            w.Write(EbdbEoA2);
        }

        w.Write(EbdbEoD);
    }

    private static string[,,] ReadStrArray3D(BinaryReader r)
    {
        int d0 = r.ReadInt32();
        int d1 = r.ReadInt32();
        int d2 = r.ReadInt32();
        if (d0 < 0 || d1 < 0 || d2 < 0)
        {
            throw new InvalidDataException($"Invalid StrArray3D dimensions: {d0}x{d1}x{d2}.");
        }

        string[,,] arr = new string[d0, d1, d2];
        for (int a = 0; a < d0; a++)
        {
            for (int b = 0; b < d1; b++)
            {
                for (int c = 0; c < d2; c++)
                {
                    arr[a, b, c] = string.Empty;
                }
            }
        }

        int i = 0, j = 0, k = 0;
        while (true)
        {
            byte token = r.ReadByte();
            if (token == EbdbEoD)
            {
                break;
            }

            if (token == EbdbEoA2)
            {
                i++;
                j = 0;
                k = 0;
            }
            else if (token == EbdbZeroA2)
            {
                i += checked((int)ReadEbdbInt(r));
                j = 0;
                k = 0;
            }
            else if (token == EbdbEoA1)
            {
                j++;
                k = 0;
            }
            else if (token == EbdbZeroA1)
            {
                j += checked((int)ReadEbdbInt(r));
                k = 0;
            }
            else if (token == EbdbZero)
            {
                k += checked((int)ReadEbdbInt(r));
            }
            else if (token == EbdbString)
            {
                string s = r.ReadString();
                if ((uint)i < (uint)d0 && (uint)j < (uint)d1 && (uint)k < (uint)d2)
                {
                    arr[i, j, k] = s;
                }

                k++;
            }
            else
            {
                throw new InvalidDataException($"Unexpected token 0x{token:X2} in StrArray3D.");
            }
        }

        return arr;
    }

    private static void WriteMap(BinaryWriter w, Dictionary<string, string> map)
    {
        w.Write(map.Count);
        foreach ((string k, string v) in map)
        {
            w.Write(k ?? string.Empty);
            w.Write(v ?? string.Empty);
        }
    }

    private static Dictionary<string, string> ReadMap(BinaryReader r)
    {
        int count = r.ReadInt32();
        if (count < 0)
        {
            throw new InvalidDataException($"Invalid Map entry count: {count}.");
        }

        var map = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string k = r.ReadString();
            string v = r.ReadString();
            map[k] = v;
        }

        return map;
    }

    private static void WriteDataTable(BinaryWriter w, string key, EraDataTableSnapshot table)
    {
        // Upstream Emuera EM/EE writes DataTable as two raw UTF-16LE strings: WriteXmlSchema then WriteXml.
        using var dt = new DataTable(string.IsNullOrWhiteSpace(key) ? "Table" : key)
        {
            Locale = CultureInfo.InvariantCulture,
        };

        foreach (EraDataColumnDefinition col in table.Columns)
        {
            Type colType = ResolveDataTableColumnType(col.TypeName);
            DataColumn dc = dt.Columns.Add(col.Name, colType);
            dc.AllowDBNull = true;
        }

        foreach (object?[] rowCells in table.Rows)
        {
            DataRow dr = dt.NewRow();
            for (int c = 0; c < table.Columns.Count; c++)
            {
                object? cell = c < rowCells.Length ? rowCells[c] : null;
                if (cell is null)
                {
                    dr[c] = DBNull.Value;
                }
                else if (dt.Columns[c].DataType == typeof(string))
                {
                    dr[c] = cell.ToString() ?? string.Empty;
                }
                else
                {
                    dr[c] = Convert.ChangeType(cell, dt.Columns[c].DataType, CultureInfo.InvariantCulture);
                }
            }

            dt.Rows.Add(dr);
        }

        var sb = new StringBuilder();
        using var sw = new StringWriter(sb, CultureInfo.InvariantCulture);
        dt.WriteXmlSchema(sw);
        w.Write(sb.ToString());
        sb.Clear();
        dt.WriteXml(sw);
        w.Write(sb.ToString());
    }

    private static EraDataTableSnapshot ReadDataTable(BinaryReader r)
    {
        string schemaXml = r.ReadString();
        string dataXml = r.ReadString();

        using var dt = new DataTable
        {
            Locale = CultureInfo.InvariantCulture,
        };

        if (!string.IsNullOrWhiteSpace(schemaXml))
        {
            using var srSchema = new StringReader(schemaXml);
            dt.ReadXmlSchema(srSchema);
        }

        if (!string.IsNullOrWhiteSpace(dataXml))
        {
            using var srData = new StringReader(dataXml);
            dt.ReadXml(srData);
        }

        var columns = new List<EraDataColumnDefinition>(dt.Columns.Count);
        for (int c = 0; c < dt.Columns.Count; c++)
        {
            DataColumn dc = dt.Columns[c];
            columns.Add(new EraDataColumnDefinition(dc.ColumnName, FormatDataTableColumnType(dc.DataType)));
        }

        var rows = new List<object?[]>(dt.Rows.Count);
        for (int rowIdx = 0; rowIdx < dt.Rows.Count; rowIdx++)
        {
            DataRow dr = dt.Rows[rowIdx];
            object?[] cells = new object?[dt.Columns.Count];
            for (int c = 0; c < dt.Columns.Count; c++)
            {
                object val = dr[c];
                if (val == DBNull.Value || val is null)
                {
                    cells[c] = null;
                }
                else if (val is sbyte or short or int or long or byte or ushort or uint)
                {
                    cells[c] = Convert.ToInt64(val, CultureInfo.InvariantCulture);
                }
                else
                {
                    cells[c] = val.ToString() ?? string.Empty;
                }
            }

            rows.Add(cells);
        }

        return new EraDataTableSnapshot { Columns = columns, Rows = rows };
    }

    private static Type ResolveDataTableColumnType(string? typeName) => (typeName ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "int8" or "sbyte" or "1" => typeof(sbyte),
        "int16" or "short" or "2" => typeof(short),
        "int32" or "int" or "3" => typeof(int),
        "int64" or "long" or "4" => typeof(long),
        _ => typeof(string),
    };

    private static string FormatDataTableColumnType(Type type)
    {
        if (type == typeof(sbyte)) return "Int8";
        if (type == typeof(short)) return "Int16";
        if (type == typeof(int)) return "Int32";
        if (type == typeof(long)) return "Int64";
        return "String";
    }

    private static bool IsEmptyRow(string[,] arr, int row, int d1)
    {
        for (int j = 0; j < d1; j++)
        {
            if (!string.IsNullOrEmpty(arr[row, j]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsEmptyRow3D(string[,,] arr, int i, int j, int d2)
    {
        for (int k = 0; k < d2; k++)
        {
            if (!string.IsNullOrEmpty(arr[i, j, k]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsEmptySlice3D(string[,,] arr, int i, int d1, int d2)
    {
        for (int j = 0; j < d1; j++)
        {
            if (!IsEmptyRow3D(arr, i, j, d2))
            {
                return false;
            }
        }

        return true;
    }
}
