namespace Hypera.Persistence;

public static partial class EraSaveSerializer
{
    private static void WriteEbdbInt(BinaryWriter w, long value)
    {
        if (value is >= 0 and <= EbdbByteMax)
        {
            w.Write((byte)value);
        }
        else if (value is >= short.MinValue and <= short.MaxValue)
        {
            w.Write(EbdbInt16);
            w.Write((short)value);
        }
        else if (value is >= int.MinValue and <= int.MaxValue)
        {
            w.Write(EbdbInt32);
            w.Write((int)value);
        }
        else
        {
            w.Write(EbdbInt64);
            w.Write(value);
        }
    }

    private static long ReadEbdbInt(BinaryReader r)
    {
        byte token = r.ReadByte();
        return token switch
        {
            <= EbdbByteMax => token,
            EbdbInt16 => r.ReadInt16(),
            EbdbInt32 => r.ReadInt32(),
            EbdbInt64 => r.ReadInt64(),
            _ => throw new InvalidDataException($"Unexpected Ebdb integer token: 0x{token:X2}"),
        };
    }

    private static void WriteEbdbString(BinaryWriter w, string value)
    {
        w.Write(EbdbString);
        w.Write(value ?? string.Empty);
    }

    private static void WriteIntArray1D(BinaryWriter w, long[] arr)
    {
        w.Write(arr.Length);
        WriteIntSpanRle(w, arr);
        w.Write(EbdbEoD);
    }

    private static void WriteFloatArray1D(BinaryWriter w, double[] arr)
    {
        w.Write(arr.Length);
        for (int i = 0; i < arr.Length; i++)
        {
            w.Write(arr[i]);
        }
    }

    private static double[] ReadFloatArray1D(BinaryReader r)
    {
        int len = r.ReadInt32();
        if (len < 0)
        {
            throw new InvalidDataException($"Invalid FloatArray1D length: {len}.");
        }

        double[] arr = new double[len];
        for (int i = 0; i < len; i++)
        {
            arr[i] = r.ReadDouble();
        }

        return arr;
    }

    private static void WriteFloatArray2D(BinaryWriter w, double[,] arr)
    {
        int d0 = arr.GetLength(0);
        int d1 = arr.GetLength(1);
        w.Write(d0);
        w.Write(d1);
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                w.Write(arr[i, j]);
            }
        }
    }

    private static double[,] ReadFloatArray2D(BinaryReader r)
    {
        int d0 = r.ReadInt32();
        int d1 = r.ReadInt32();
        if (d0 < 0 || d1 < 0)
        {
            throw new InvalidDataException($"Invalid FloatArray2D dimensions: {d0}x{d1}.");
        }

        double[,] arr = new double[d0, d1];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                arr[i, j] = r.ReadDouble();
            }
        }

        return arr;
    }

    private static void WriteFloatArray3D(BinaryWriter w, double[,,] arr)
    {
        int d0 = arr.GetLength(0);
        int d1 = arr.GetLength(1);
        int d2 = arr.GetLength(2);
        w.Write(d0);
        w.Write(d1);
        w.Write(d2);
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    w.Write(arr[i, j, k]);
                }
            }
        }
    }

    private static double[,,] ReadFloatArray3D(BinaryReader r)
    {
        int d0 = r.ReadInt32();
        int d1 = r.ReadInt32();
        int d2 = r.ReadInt32();
        if (d0 < 0 || d1 < 0 || d2 < 0)
        {
            throw new InvalidDataException($"Invalid FloatArray3D dimensions: {d0}x{d1}x{d2}.");
        }

        double[,,] arr = new double[d0, d1, d2];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    arr[i, j, k] = r.ReadDouble();
                }
            }
        }

        return arr;
    }

    private static long[] ReadIntArray1D(BinaryReader r)
    {
        int len = r.ReadInt32();
        if (len < 0)
        {
            throw new InvalidDataException($"Invalid IntArray1D length: {len}.");
        }

        long[] arr = new long[len];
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
                int count = checked((int)ReadEbdbInt(r));
                idx += count;
            }
            else
            {
                long v = ReadEbdbIntFromToken(r, token);
                if ((uint)idx < (uint)arr.Length)
                {
                    arr[idx] = v;
                }

                idx++;
            }
        }

        return arr;
    }

    private static void WriteIntArray2D(BinaryWriter w, long[,] arr)
    {
        int d0 = arr.GetLength(0);
        int d1 = arr.GetLength(1);
        w.Write(d0);
        w.Write(d1);

        int zeroRowRun = 0;
        for (int i = 0; i < d0; i++)
        {
            if (IsZeroRow(arr, i, d1))
            {
                zeroRowRun++;
                continue;
            }

            if (zeroRowRun > 0)
            {
                w.Write(EbdbZeroA1);
                WriteEbdbInt(w, zeroRowRun);
                zeroRowRun = 0;
            }

            int zeroRun = 0;
            for (int j = 0; j < d1; j++)
            {
                long v = arr[i, j];
                if (v == 0)
                {
                    zeroRun++;
                }
                else
                {
                    if (zeroRun > 0)
                    {
                        w.Write(EbdbZero);
                        WriteEbdbInt(w, zeroRun);
                        zeroRun = 0;
                    }

                    WriteEbdbInt(w, v);
                }
            }

            w.Write(EbdbEoA1);
        }

        w.Write(EbdbEoD);
    }

    private static long[,] ReadIntArray2D(BinaryReader r)
    {
        int d0 = r.ReadInt32();
        int d1 = r.ReadInt32();
        if (d0 < 0 || d1 < 0)
        {
            throw new InvalidDataException($"Invalid IntArray2D dimensions: {d0}x{d1}.");
        }

        long[,] arr = new long[d0, d1];
        int i = 0;
        int j = 0;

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
                continue;
            }

            if (token == EbdbZeroA1)
            {
                int rows = checked((int)ReadEbdbInt(r));
                i += rows;
                j = 0;
                continue;
            }

            if (token == EbdbZero)
            {
                int zeros = checked((int)ReadEbdbInt(r));
                j += zeros;
                continue;
            }

            long v = ReadEbdbIntFromToken(r, token);
            if ((uint)i < (uint)d0 && (uint)j < (uint)d1)
            {
                arr[i, j] = v;
            }

            j++;
        }

        return arr;
    }

    private static void WriteIntArray3D(BinaryWriter w, long[,,] arr)
    {
        int d0 = arr.GetLength(0);
        int d1 = arr.GetLength(1);
        int d2 = arr.GetLength(2);
        w.Write(d0);
        w.Write(d1);
        w.Write(d2);

        int zeroSliceRun = 0;
        for (int i = 0; i < d0; i++)
        {
            if (IsZeroSlice(arr, i, d1, d2))
            {
                zeroSliceRun++;
                continue;
            }

            if (zeroSliceRun > 0)
            {
                w.Write(EbdbZeroA2);
                WriteEbdbInt(w, zeroSliceRun);
                zeroSliceRun = 0;
            }

            int zeroRowRun = 0;
            for (int j = 0; j < d1; j++)
            {
                if (IsZeroRow3D(arr, i, j, d2))
                {
                    zeroRowRun++;
                    continue;
                }

                if (zeroRowRun > 0)
                {
                    w.Write(EbdbZeroA1);
                    WriteEbdbInt(w, zeroRowRun);
                    zeroRowRun = 0;
                }

                int zeroRun = 0;
                for (int k = 0; k < d2; k++)
                {
                    long v = arr[i, j, k];
                    if (v == 0)
                    {
                        zeroRun++;
                    }
                    else
                    {
                        if (zeroRun > 0)
                        {
                            w.Write(EbdbZero);
                            WriteEbdbInt(w, zeroRun);
                            zeroRun = 0;
                        }

                        WriteEbdbInt(w, v);
                    }
                }

                w.Write(EbdbEoA1);
            }

            w.Write(EbdbEoA2);
        }

        w.Write(EbdbEoD);
    }

    private static long[,,] ReadIntArray3D(BinaryReader r)
    {
        int d0 = r.ReadInt32();
        int d1 = r.ReadInt32();
        int d2 = r.ReadInt32();
        if (d0 < 0 || d1 < 0 || d2 < 0)
        {
            throw new InvalidDataException($"Invalid IntArray3D dimensions: {d0}x{d1}x{d2}.");
        }

        long[,,] arr = new long[d0, d1, d2];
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
                continue;
            }

            if (token == EbdbZeroA2)
            {
                i += checked((int)ReadEbdbInt(r));
                j = 0;
                k = 0;
                continue;
            }

            if (token == EbdbEoA1)
            {
                j++;
                k = 0;
                continue;
            }

            if (token == EbdbZeroA1)
            {
                j += checked((int)ReadEbdbInt(r));
                k = 0;
                continue;
            }

            if (token == EbdbZero)
            {
                k += checked((int)ReadEbdbInt(r));
                continue;
            }

            long v = ReadEbdbIntFromToken(r, token);
            if ((uint)i < (uint)d0 && (uint)j < (uint)d1 && (uint)k < (uint)d2)
            {
                arr[i, j, k] = v;
            }

            k++;
        }

        return arr;
    }

    private static void WriteIntSpanRle(BinaryWriter w, ReadOnlySpan<long> values)
    {
        int zeroRun = 0;
        for (int i = 0; i < values.Length; i++)
        {
            long v = values[i];
            if (v == 0)
            {
                zeroRun++;
            }
            else
            {
                if (zeroRun > 0)
                {
                    w.Write(EbdbZero);
                    WriteEbdbInt(w, zeroRun);
                    zeroRun = 0;
                }

                WriteEbdbInt(w, v);
            }
        }
    }

    private static long ReadEbdbIntFromToken(BinaryReader r, byte token) => token switch
    {
        <= EbdbByteMax => token,
        EbdbInt16 => r.ReadInt16(),
        EbdbInt32 => r.ReadInt32(),
        EbdbInt64 => r.ReadInt64(),
        _ => throw new InvalidDataException($"Unexpected Ebdb integer token: 0x{token:X2}"),
    };

    private static bool IsZeroRow(long[,] arr, int row, int d1)
    {
        for (int j = 0; j < d1; j++)
        {
            if (arr[row, j] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsZeroRow3D(long[,,] arr, int i, int j, int d2)
    {
        for (int k = 0; k < d2; k++)
        {
            if (arr[i, j, k] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsZeroSlice(long[,,] arr, int i, int d1, int d2)
    {
        for (int j = 0; j < d1; j++)
        {
            if (!IsZeroRow3D(arr, i, j, d2))
            {
                return false;
            }
        }

        return true;
    }
}
