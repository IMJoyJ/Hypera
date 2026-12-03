using System.Globalization;
using System.Text;

namespace Hypera.Persistence;

public static partial class EraSaveSerializer
{
    private static void SaveText(EraSaveSnapshot snapshot, Stream output)
    {
        using var w = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        w.NewLine = "\r\n";

        w.WriteLine(snapshot.Header.ScriptUniqueCode.ToString(CultureInfo.InvariantCulture));
        w.WriteLine(snapshot.Header.ScriptVersion.ToString(CultureInfo.InvariantCulture));
        w.WriteLine(EscapeTextLine(snapshot.Header.SaveDataText));

        if (snapshot.Header.FileType == EraSaveFileType.Global)
        {
            w.WriteLine(Emu1808Start);
            WriteTextExtendedVariables(w, snapshot.Variables);
            w.WriteLine(EmuSeparator);
            WriteTextExtendedVariables(w, snapshot.VarExtVariables);
            w.WriteLine(Finisher);
            w.Flush();
            return;
        }

        w.WriteLine(snapshot.Characters.Count.ToString(CultureInfo.InvariantCulture));
        foreach (EraCharacterSaveData chara in snapshot.Characters)
        {
            w.WriteLine(chara.No.ToString(CultureInfo.InvariantCulture));
            w.WriteLine(EscapeTextLine(chara.Name));
            w.WriteLine(EscapeTextLine(chara.CallName));
            w.WriteLine(EscapeTextLine(chara.NickName));
            w.WriteLine(EscapeTextLine(chara.MasterName));
            w.WriteLine(chara.IsAssi.ToString(CultureInfo.InvariantCulture));
            WriteTextExtendedVariables(w, chara.BuiltinVariables);
            w.WriteLine(EmuSeparator);
            WriteTextExtendedVariables(w, chara.UserVariables);
            w.WriteLine(Finisher);
        }

        w.WriteLine(Emu1808Start);
        WriteTextExtendedVariables(w, snapshot.Variables);
        w.WriteLine(EmuSeparator);
        WriteTextExtendedVariables(w, snapshot.VarExtVariables);
        w.WriteLine(Finisher);
        w.Flush();
    }

    private static EraSaveSnapshot LoadText(string text)
    {
        using var sr = new StringReader(text);
        long uniqueCode = ReadLineLong(sr);
        long scriptVersion = ReadLineLong(sr);
        string saveText = UnescapeTextLine(sr.ReadLine() ?? string.Empty);

        string? fourthLine = sr.ReadLine();
        var characters = new List<EraCharacterSaveData>();
        var variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        var varExt = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        EraSaveFileType fileType = EraSaveFileType.Normal;

        if (fourthLine is not null && IsEmueraStartMarker(fourthLine))
        {
            // Global save text layout
            fileType = EraSaveFileType.Global;
            ReadTextExtendedSection(sr, variables, stopOnSeparator: true);
            ReadTextExtendedSection(sr, varExt, stopOnSeparator: false);
        }
        else if (fourthLine is not null && long.TryParse(fourthLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long charaCount))
        {
            for (long i = 0; i < charaCount; i++)
            {
                var chara = new EraCharacterSaveData
                {
                    No = ReadLineLong(sr),
                    Name = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    CallName = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    NickName = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    MasterName = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    IsAssi = ReadLineLong(sr),
                };

                ReadTextExtendedSection(sr, chara.BuiltinVariables, stopOnSeparator: true);
                ReadTextExtendedSection(sr, chara.UserVariables, stopOnSeparator: false);
                characters.Add(chara);
            }

            // Advance to Emuera start marker if present
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (IsEmueraStartMarker(line))
                {
                    ReadTextExtendedSection(sr, variables, stopOnSeparator: true);
                    ReadTextExtendedSection(sr, varExt, stopOnSeparator: false);
                    break;
                }
            }
        }

        return new EraSaveSnapshot
        {
            Header = new EraSaveHeader(uniqueCode, scriptVersion, saveText, fileType, CurrentBinaryVersion, EraSaveFormat.Text),
            Characters = characters,
            Variables = variables,
            VarExtVariables = varExt,
        };
    }

    private static bool IsEmueraStartMarker(string line) =>
        line is Emu1808Start or Emu1803Start or Emu1729Start or Emu1708Start or Emu1700Start;

    private static void WriteTextExtendedVariables(StreamWriter w, Dictionary<string, EraSaveValue> vars)
    {
        foreach ((string key, EraSaveValue val) in vars)
        {
            switch (val.DataType)
            {
                case EraSaveDataType.Int:
                    w.WriteLine($"I:{key}:{val.AsInt().ToString(CultureInfo.InvariantCulture)}");
                    break;
                case EraSaveDataType.Float:
                    w.WriteLine($"F:{key}:{val.AsFloat().ToString("G17", CultureInfo.InvariantCulture)}");
                    break;
                case EraSaveDataType.Str:
                    w.WriteLine($"S:{key}:{EscapeTextLine(val.AsStr())}");
                    break;
                case EraSaveDataType.IntArray:
                {
                    long[] arr = val.AsIntArray();
                    w.WriteLine($"IA:{key}:{arr.Length}");
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (arr[i] != 0)
                        {
                            w.WriteLine($"{i}:{arr[i].ToString(CultureInfo.InvariantCulture)}");
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.FloatArray:
                {
                    double[] arr = val.AsFloatArray();
                    w.WriteLine($"FA:{key}:{arr.Length}");
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (BitConverter.DoubleToInt64Bits(arr[i]) != 0L)
                        {
                            w.WriteLine($"{i}:{arr[i].ToString("G17", CultureInfo.InvariantCulture)}");
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.StrArray:
                {
                    string[] arr = val.AsStrArray();
                    w.WriteLine($"SA:{key}:{arr.Length}");
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (!string.IsNullOrEmpty(arr[i]))
                        {
                            w.WriteLine($"{i}:{EscapeTextLine(arr[i])}");
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.IntArray2D:
                {
                    long[,] arr = val.AsIntArray2D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    w.WriteLine($"IA2:{key}:{d0},{d1}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            if (arr[i, j] != 0)
                            {
                                w.WriteLine($"{i},{j}:{arr[i, j].ToString(CultureInfo.InvariantCulture)}");
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.FloatArray2D:
                {
                    double[,] arr = val.AsFloatArray2D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    w.WriteLine($"FA2:{key}:{d0},{d1}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            if (BitConverter.DoubleToInt64Bits(arr[i, j]) != 0L)
                            {
                                w.WriteLine($"{i},{j}:{arr[i, j].ToString("G17", CultureInfo.InvariantCulture)}");
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.FloatArray3D:
                {
                    double[,,] arr = val.AsFloatArray3D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    int d2 = arr.GetLength(2);
                    w.WriteLine($"FA3:{key}:{d0},{d1},{d2}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            for (int k = 0; k < d2; k++)
                            {
                                if (BitConverter.DoubleToInt64Bits(arr[i, j, k]) != 0L)
                                {
                                    w.WriteLine($"{i},{j},{k}:{arr[i, j, k].ToString("G17", CultureInfo.InvariantCulture)}");
                                }
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.Map:
                {
                    Dictionary<string, string> map = val.AsMap();
                    w.WriteLine($"MAP:{key}:{map.Count}");
                    foreach ((string mk, string mv) in map)
                    {
                        w.WriteLine($"{EscapeTextLine(mk)}\t{EscapeTextLine(mv)}");
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.Xml:
                    w.WriteLine($"XML:{key}:{EscapeTextLine(val.AsXml())}");
                    break;
            }
        }
    }

    private static void ReadTextExtendedSection(
        StringReader sr,
        Dictionary<string, EraSaveValue> target,
        bool stopOnSeparator)
    {
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (line == Finisher)
            {
                break;
            }

            if (stopOnSeparator && line == EmuSeparator)
            {
                break;
            }

            int firstColon = line.IndexOf(':');
            if (firstColon <= 0)
            {
                continue;
            }

            int secondColon = line.IndexOf(':', firstColon + 1);
            if (secondColon <= firstColon)
            {
                continue;
            }

            string kind = line[..firstColon];
            string key = line[(firstColon + 1)..secondColon];
            string rest = line[(secondColon + 1)..];

            switch (kind)
            {
                case "I":
                    if (long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv))
                    {
                        target[key] = EraSaveValue.FromInt(iv);
                    }
                    break;
                case "F":
                    if (double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out double fv))
                    {
                        target[key] = EraSaveValue.FromFloat(fv);
                    }
                    break;
                case "S":
                    target[key] = EraSaveValue.FromStr(UnescapeTextLine(rest));
                    break;
                case "IA":
                {
                    int len = int.Parse(rest, CultureInfo.InvariantCulture);
                    long[] arr = new long[len];
                    string? itemLine;
                    while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                    {
                        int sep = itemLine.IndexOf(':');
                        if (sep > 0 &&
                            int.TryParse(itemLine[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                            long.TryParse(itemLine[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) &&
                            (uint)idx < (uint)arr.Length)
                        {
                            arr[idx] = v;
                        }
                    }

                    target[key] = EraSaveValue.FromIntArray(arr);
                    break;
                }
                case "FA":
                {
                    int len = int.Parse(rest, CultureInfo.InvariantCulture);
                    double[] arr = new double[len];
                    string? itemLine;
                    while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                    {
                        int sep = itemLine.IndexOf(':');
                        if (sep > 0 &&
                            int.TryParse(itemLine[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                            double.TryParse(itemLine[(sep + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                            (uint)idx < (uint)arr.Length)
                        {
                            arr[idx] = v;
                        }
                    }

                    target[key] = EraSaveValue.FromFloatArray(arr);
                    break;
                }
                case "SA":
                {
                    int len = int.Parse(rest, CultureInfo.InvariantCulture);
                    string[] arr = new string[len];
                    Array.Fill(arr, string.Empty);
                    string? itemLine;
                    while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                    {
                        int sep = itemLine.IndexOf(':');
                        if (sep > 0 &&
                            int.TryParse(itemLine[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                            (uint)idx < (uint)arr.Length)
                        {
                            arr[idx] = UnescapeTextLine(itemLine[(sep + 1)..]);
                        }
                    }

                    target[key] = EraSaveValue.FromStrArray(arr);
                    break;
                }
                case "IA2":
                {
                    string[] dims = rest.Split(',');
                    int d0 = int.Parse(dims[0], CultureInfo.InvariantCulture);
                    int d1 = int.Parse(dims[1], CultureInfo.InvariantCulture);
                    long[,] arr = new long[d0, d1];
                    string? itemLine;
                    while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                    {
                        int sep = itemLine.IndexOf(':');
                        if (sep > 0)
                        {
                            string[] coords = itemLine[..sep].Split(',');
                            if (coords.Length == 2 &&
                                int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                                int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                                long.TryParse(itemLine[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) &&
                                (uint)i < (uint)d0 && (uint)j < (uint)d1)
                            {
                                arr[i, j] = v;
                            }
                        }
                    }

                    target[key] = EraSaveValue.FromIntArray2D(arr);
                    break;
                }
                case "FA2":
                {
                    string[] dims = rest.Split(',');
                    int d0 = int.Parse(dims[0], CultureInfo.InvariantCulture);
                    int d1 = int.Parse(dims[1], CultureInfo.InvariantCulture);
                    double[,] arr = new double[d0, d1];
                    string? itemLine;
                    while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                    {
                        int sep = itemLine.IndexOf(':');
                        if (sep > 0)
                        {
                            string[] coords = itemLine[..sep].Split(',');
                            if (coords.Length == 2 &&
                                int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                                int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                                double.TryParse(itemLine[(sep + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                                (uint)i < (uint)d0 && (uint)j < (uint)d1)
                            {
                                arr[i, j] = v;
                            }
                        }
                    }

                    target[key] = EraSaveValue.FromFloatArray2D(arr);
                    break;
                }
                case "FA3":
                {
                    string[] dims = rest.Split(',');
                    int d0 = int.Parse(dims[0], CultureInfo.InvariantCulture);
                    int d1 = int.Parse(dims[1], CultureInfo.InvariantCulture);
                    int d2 = int.Parse(dims[2], CultureInfo.InvariantCulture);
                    double[,,] arr = new double[d0, d1, d2];
                    string? itemLine;
                    while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                    {
                        int sep = itemLine.IndexOf(':');
                        if (sep > 0)
                        {
                            string[] coords = itemLine[..sep].Split(',');
                            if (coords.Length == 3 &&
                                int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                                int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                                int.TryParse(coords[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) &&
                                double.TryParse(itemLine[(sep + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                                (uint)i < (uint)d0 && (uint)j < (uint)d1 && (uint)k < (uint)d2)
                            {
                                arr[i, j, k] = v;
                            }
                        }
                    }

                    target[key] = EraSaveValue.FromFloatArray3D(arr);
                    break;
                }
                case "MAP":
                {
                    var map = new Dictionary<string, string>(StringComparer.Ordinal);
                    string? itemLine;
                    while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                    {
                        int tab = itemLine.IndexOf('\t');
                        if (tab >= 0)
                        {
                            map[UnescapeTextLine(itemLine[..tab])] = UnescapeTextLine(itemLine[(tab + 1)..]);
                        }
                    }

                    target[key] = EraSaveValue.FromMap(map);
                    break;
                }
                case "XML":
                    target[key] = EraSaveValue.FromXml(UnescapeTextLine(rest));
                    break;
            }
        }
    }

    private static long ReadLineLong(StringReader sr)
    {
        string? line = sr.ReadLine();
        return line is not null && long.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0L;
    }

    private static string EscapeTextLine(string value) =>
        (value ?? string.Empty).Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    private static string UnescapeTextLine(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('\\'))
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                char next = value[++i];
                sb.Append(next switch
                {
                    'r' => '\r',
                    'n' => '\n',
                    '\\' => '\\',
                    _ => next,
                });
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }
}
