using Hypera.Bytecode;
using Hypera.Persistence;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    private static EraSaveValue PackIntSaveValue(ReadOnlySpan<long> flat, int rank, int d0, int d1, int d2)
    {
        if (rank <= 0)
        {
            return EraSaveValue.FromInt(flat.Length > 0 ? flat[0] : 0L);
        }

        if (rank == 1)
        {
            return EraSaveValue.FromIntArray(flat.ToArray());
        }

        if (rank == 2)
        {
            var arr2 = new long[d0, d1];
            for (int i = 0; i < d0; i++)
            {
                for (int j = 0; j < d1; j++)
                {
                    int idx = (i * d1) + j;
                    if (idx < flat.Length) arr2[i, j] = flat[idx];
                }
            }

            return EraSaveValue.FromIntArray2D(arr2);
        }

        var arr3 = new long[d0, d1, d2];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    int idx = (((i * d1) + j) * d2) + k;
                    if (idx < flat.Length) arr3[i, j, k] = flat[idx];
                }
            }
        }

        return EraSaveValue.FromIntArray3D(arr3);
    }

    private static EraSaveValue PackRealSaveValue(ReadOnlySpan<long> flatBits, int rank, int d0, int d1, int d2)
    {
        if (rank <= 0)
        {
            return EraSaveValue.FromFloat(flatBits.Length > 0 ? BitConverter.Int64BitsToDouble(flatBits[0]) : 0.0);
        }

        if (rank == 1)
        {
            var arr = new double[flatBits.Length];
            for (int i = 0; i < flatBits.Length; i++)
            {
                arr[i] = BitConverter.Int64BitsToDouble(flatBits[i]);
            }

            return EraSaveValue.FromFloatArray(arr);
        }

        if (rank == 2)
        {
            var arr2 = new double[d0, d1];
            for (int i = 0; i < d0; i++)
            {
                for (int j = 0; j < d1; j++)
                {
                    int idx = (i * d1) + j;
                    if (idx < flatBits.Length) arr2[i, j] = BitConverter.Int64BitsToDouble(flatBits[idx]);
                }
            }

            return EraSaveValue.FromFloatArray2D(arr2);
        }

        var arr3 = new double[d0, d1, d2];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    int idx = (((i * d1) + j) * d2) + k;
                    if (idx < flatBits.Length) arr3[i, j, k] = BitConverter.Int64BitsToDouble(flatBits[idx]);
                }
            }
        }

        return EraSaveValue.FromFloatArray3D(arr3);
    }

    private static EraSaveValue PackStrSaveValue(ReadOnlySpan<string> flat, int rank, int d0, int d1, int d2)
    {
        if (rank <= 0)
        {
            return EraSaveValue.FromStr(flat.Length > 0 ? flat[0] : string.Empty);
        }

        if (rank == 1)
        {
            return EraSaveValue.FromStrArray(flat.ToArray());
        }

        if (rank == 2)
        {
            var arr2 = new string[d0, d1];
            for (int i = 0; i < d0; i++)
            {
                for (int j = 0; j < d1; j++)
                {
                    int idx = (i * d1) + j;
                    arr2[i, j] = idx < flat.Length ? (flat[idx] ?? string.Empty) : string.Empty;
                }
            }

            return EraSaveValue.FromStrArray2D(arr2);
        }

        var arr3 = new string[d0, d1, d2];
        for (int i = 0; i < d0; i++)
        {
            for (int j = 0; j < d1; j++)
            {
                for (int k = 0; k < d2; k++)
                {
                    int idx = (((i * d1) + j) * d2) + k;
                    arr3[i, j, k] = idx < flat.Length ? (flat[idx] ?? string.Empty) : string.Empty;
                }
            }
        }

        return EraSaveValue.FromStrArray3D(arr3);
    }

    private static EraSaveValue PackSlotToSaveValue(VariableSlotStorage slot)
    {
        if (slot.ValueKind == VariableValueKind.Real)
        {
            if (slot.Rank <= 0)
            {
                return EraSaveValue.FromFloat(BitConverter.Int64BitsToDouble(slot.ReadIntFlat(0)));
            }

            if (slot.Rank == 1)
            {
                long[] trimmedBits = slot.ExportTrimmedIntArray();
                var doubles = new double[trimmedBits.Length];
                for (int i = 0; i < trimmedBits.Length; i++)
                {
                    doubles[i] = BitConverter.Int64BitsToDouble(trimmedBits[i]);
                }

                return EraSaveValue.FromFloatArray(doubles);
            }

            if (slot.Rank == 2)
            {
                var arr2 = new double[slot.Dim0, slot.Dim1];
                if (slot.FindLastNonDefaultIndex() >= 0)
                {
                    for (int i = 0; i < slot.Dim0; i++)
                    {
                        for (int j = 0; j < slot.Dim1; j++)
                        {
                            arr2[i, j] = BitConverter.Int64BitsToDouble(slot.ReadIntFlat((i * slot.Dim1) + j));
                        }
                    }
                }

                return EraSaveValue.FromFloatArray2D(arr2);
            }

            var arr3 = new double[slot.Dim0, slot.Dim1, slot.Dim2];
            if (slot.FindLastNonDefaultIndex() >= 0)
            {
                for (int i = 0; i < slot.Dim0; i++)
                {
                    for (int j = 0; j < slot.Dim1; j++)
                    {
                        for (int k = 0; k < slot.Dim2; k++)
                        {
                            arr3[i, j, k] = BitConverter.Int64BitsToDouble(slot.ReadIntFlat((((i * slot.Dim1) + j) * slot.Dim2) + k));
                        }
                    }
                }
            }

            return EraSaveValue.FromFloatArray3D(arr3);
        }

        int rank = Math.Max(1, slot.Rank);
        if (slot.ValueKind == VariableValueKind.Int)
        {
            if (rank == 1)
            {
                return EraSaveValue.FromIntArray(slot.ExportTrimmedIntArray());
            }

            if (rank == 2)
            {
                var arr2 = new long[slot.Dim0, slot.Dim1];
                if (slot.FindLastNonDefaultIndex() >= 0)
                {
                    for (int i = 0; i < slot.Dim0; i++)
                    {
                        for (int j = 0; j < slot.Dim1; j++)
                        {
                            arr2[i, j] = slot.ReadIntFlat((i * slot.Dim1) + j);
                        }
                    }
                }

                return EraSaveValue.FromIntArray2D(arr2);
            }

            var arr3 = new long[slot.Dim0, slot.Dim1, slot.Dim2];
            if (slot.FindLastNonDefaultIndex() >= 0)
            {
                for (int i = 0; i < slot.Dim0; i++)
                {
                    for (int j = 0; j < slot.Dim1; j++)
                    {
                        for (int k = 0; k < slot.Dim2; k++)
                        {
                            arr3[i, j, k] = slot.ReadIntFlat((((i * slot.Dim1) + j) * slot.Dim2) + k);
                        }
                    }
                }
            }

            return EraSaveValue.FromIntArray3D(arr3);
        }

        if (rank == 1)
        {
            return EraSaveValue.FromStrArray(slot.ExportTrimmedStrArray());
        }

        if (rank == 2)
        {
            var arr2 = new string[slot.Dim0, slot.Dim1];
            for (int i = 0; i < slot.Dim0; i++)
            {
                for (int j = 0; j < slot.Dim1; j++)
                {
                    arr2[i, j] = slot.ReadStrFlat((i * slot.Dim1) + j);
                }
            }

            return EraSaveValue.FromStrArray2D(arr2);
        }

        var strArr3 = new string[slot.Dim0, slot.Dim1, slot.Dim2];
        for (int i = 0; i < slot.Dim0; i++)
        {
            for (int j = 0; j < slot.Dim1; j++)
            {
                for (int k = 0; k < slot.Dim2; k++)
                {
                    strArr3[i, j, k] = slot.ReadStrFlat((((i * slot.Dim1) + j) * slot.Dim2) + k);
                }
            }
        }

        return EraSaveValue.FromStrArray3D(strArr3);
    }

    private static void UnpackSaveValueIntoSlot(VariableSlotStorage slot, EraSaveValue val)
    {
        if (slot.ValueKind == VariableValueKind.Real)
        {
            slot.ClearToZeroOrEmpty();
            switch (val.DataType)
            {
                case EraSaveDataType.Float:
                    if (slot.TotalLength > 0) slot.WriteIntFlat(0, BitConverter.DoubleToInt64Bits(val.AsFloat()));
                    break;
                case EraSaveDataType.FloatArray:
                {
                    double[] src = val.AsFloatArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        long bits = BitConverter.DoubleToInt64Bits(src[i]);
                        if (bits != 0L) slot.WriteIntFlat(i, bits);
                    }

                    break;
                }
                case EraSaveDataType.FloatArray2D:
                {
                    double[,] src = val.AsFloatArray2D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            long bits = BitConverter.DoubleToInt64Bits(src[i, j]);
                            if (bits != 0L)
                            {
                                int idx = (i * slot.Dim1) + j;
                                if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, bits);
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.FloatArray3D:
                {
                    double[,,] src = val.AsFloatArray3D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    int r2 = Math.Min(slot.Dim2, src.GetLength(2));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            for (int k = 0; k < r2; k++)
                            {
                                long bits = BitConverter.DoubleToInt64Bits(src[i, j, k]);
                                if (bits != 0L)
                                {
                                    int idx = (((i * slot.Dim1) + j) * slot.Dim2) + k;
                                    if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, bits);
                                }
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.Int:
                    if (slot.TotalLength > 0) slot.WriteIntFlat(0, BitConverter.DoubleToInt64Bits((double)val.AsInt()));
                    break;
                case EraSaveDataType.IntArray:
                {
                    long[] src = val.AsIntArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        if (src[i] != 0L) slot.WriteIntFlat(i, BitConverter.DoubleToInt64Bits((double)src[i]));
                    }

                    break;
                }
            }

            return;
        }

        if (slot.ValueKind == VariableValueKind.Int)
        {
            slot.ClearToZeroOrEmpty();
            switch (val.DataType)
            {
                case EraSaveDataType.Int:
                    if (slot.TotalLength > 0) slot.WriteIntFlat(0, val.AsInt());
                    break;
                case EraSaveDataType.IntArray:
                {
                    long[] src = val.AsIntArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        if (src[i] != 0L) slot.WriteIntFlat(i, src[i]);
                    }

                    break;
                }
                case EraSaveDataType.IntArray2D:
                {
                    long[,] src = val.AsIntArray2D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            long v = src[i, j];
                            if (v != 0L)
                            {
                                int idx = (i * slot.Dim1) + j;
                                if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, v);
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.IntArray3D:
                {
                    long[,,] src = val.AsIntArray3D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    int r2 = Math.Min(slot.Dim2, src.GetLength(2));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            for (int k = 0; k < r2; k++)
                            {
                                long v = src[i, j, k];
                                if (v != 0L)
                                {
                                    int idx = (((i * slot.Dim1) + j) * slot.Dim2) + k;
                                    if ((uint)idx < (uint)slot.TotalLength) slot.WriteIntFlat(idx, v);
                                }
                            }
                        }
                    }

                    break;
                }
            }
        }
        else
        {
            slot.ClearToZeroOrEmpty();
            switch (val.DataType)
            {
                case EraSaveDataType.Str:
                    if (slot.TotalLength > 0) slot.WriteStrFlat(0, val.AsStr());
                    break;
                case EraSaveDataType.StrArray:
                {
                    string[] src = val.AsStrArray();
                    int n = Math.Min(src.Length, slot.TotalLength);
                    for (int i = 0; i < n; i++)
                    {
                        if (!string.IsNullOrEmpty(src[i])) slot.WriteStrFlat(i, src[i]);
                    }

                    break;
                }
                case EraSaveDataType.StrArray2D:
                {
                    string[,] src = val.AsStrArray2D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            string s = src[i, j];
                            if (!string.IsNullOrEmpty(s))
                            {
                                int idx = (i * slot.Dim1) + j;
                                if ((uint)idx < (uint)slot.TotalLength) slot.WriteStrFlat(idx, s);
                            }
                        }
                    }

                    break;
                }
                case EraSaveDataType.StrArray3D:
                {
                    string[,,] src = val.AsStrArray3D();
                    int r0 = Math.Min(slot.Dim0, src.GetLength(0));
                    int r1 = Math.Min(slot.Dim1, src.GetLength(1));
                    int r2 = Math.Min(slot.Dim2, src.GetLength(2));
                    for (int i = 0; i < r0; i++)
                    {
                        for (int j = 0; j < r1; j++)
                        {
                            for (int k = 0; k < r2; k++)
                            {
                                string s = src[i, j, k];
                                if (!string.IsNullOrEmpty(s))
                                {
                                    int idx = (((i * slot.Dim1) + j) * slot.Dim2) + k;
                                    if ((uint)idx < (uint)slot.TotalLength) slot.WriteStrFlat(idx, s);
                                }
                            }
                        }
                    }

                    break;
                }
            }
        }
    }

    private static void UnpackIntSaveValueIntoFlat(EraSaveValue val, Span<long> dst, int d0, int d1, int d2)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Int:
                if (dst.Length > 0) dst[0] = val.AsInt();
                break;
            case EraSaveDataType.IntArray:
            {
                long[] src = val.AsIntArray();
                src.AsSpan(0, Math.Min(src.Length, dst.Length)).CopyTo(dst);
                break;
            }
            case EraSaveDataType.IntArray2D:
            {
                long[,] src = val.AsIntArray2D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * d1) + j;
                        if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j];
                    }
                }
                break;
            }
            case EraSaveDataType.IntArray3D:
            {
                long[,,] src = val.AsIntArray3D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                int r2 = Math.Min(d2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * d1) + j) * d2) + k;
                            if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j, k];
                        }
                    }
                }
                break;
            }
        }
    }

    private static void UnpackStrSaveValueIntoFlat(EraSaveValue val, Span<string> dst, int d0, int d1, int d2)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Str:
                if (dst.Length > 0) dst[0] = val.AsStr();
                break;
            case EraSaveDataType.StrArray:
            {
                string[] src = val.AsStrArray();
                src.AsSpan(0, Math.Min(src.Length, dst.Length)).CopyTo(dst);
                break;
            }
            case EraSaveDataType.StrArray2D:
            {
                string[,] src = val.AsStrArray2D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * d1) + j;
                        if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j] ?? string.Empty;
                    }
                }
                break;
            }
            case EraSaveDataType.StrArray3D:
            {
                string[,,] src = val.AsStrArray3D();
                int r0 = Math.Min(d0, src.GetLength(0));
                int r1 = Math.Min(d1, src.GetLength(1));
                int r2 = Math.Min(d2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * d1) + j) * d2) + k;
                            if ((uint)idx < (uint)dst.Length) dst[idx] = src[i, j, k] ?? string.Empty;
                        }
                    }
                }
                break;
            }
        }
    }
}
