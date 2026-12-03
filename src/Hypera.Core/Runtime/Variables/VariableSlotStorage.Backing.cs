using System.Runtime.CompilerServices;

namespace Hypera.Runtime;

public sealed partial class VariableSlotStorage
{
    internal long[] EnsureContiguousIntArray()
    {
        if (_backingInitialized && _denseInt is not null && _denseInt.Length == TotalLength)
        {
            return _denseInt;
        }

        var full = new long[TotalLength];
        if (!_backingInitialized)
        {
            if (InitialIntValues is { Length: > 0 } init)
            {
                init.AsSpan(0, Math.Min(init.Length, full.Length)).CopyTo(full);
            }
        }
        else if (_denseInt is not null)
        {
            _denseInt.AsSpan(0, Math.Min(_denseInt.Length, full.Length)).CopyTo(full);
        }
        else if (_intPages is not null)
        {
            for (int p = 0; p < _intPages.Length; p++)
            {
                long[]? page = _intPages[p];
                if (page is not null)
                {
                    int pageBase = p << PageShift;
                    int copyLen = Math.Min(page.Length, full.Length - pageBase);
                    if (copyLen > 0)
                    {
                        page.AsSpan(0, copyLen).CopyTo(full.AsSpan(pageBase, copyLen));
                    }
                }
            }
        }

        _denseInt = full;
        _intPages = null;
        _backingInitialized = true;
        return full;
    }

    internal string[] EnsureContiguousStrArray()
    {
        if (_backingInitialized && _denseStr is not null && _denseStr.Length == TotalLength)
        {
            for (int i = 0; i < _denseStr.Length; i++)
            {
                _denseStr[i] ??= string.Empty;
            }

            return _denseStr!;
        }

        var full = new string[TotalLength];
        Array.Fill(full, string.Empty);
        if (!_backingInitialized)
        {
            if (InitialStrValues is { Length: > 0 } init)
            {
                int n = Math.Min(init.Length, full.Length);
                for (int i = 0; i < n; i++)
                {
                    full[i] = init[i] ?? string.Empty;
                }
            }
        }
        else if (_denseStr is not null)
        {
            int n = Math.Min(_denseStr.Length, full.Length);
            for (int i = 0; i < n; i++)
            {
                full[i] = _denseStr[i] ?? string.Empty;
            }
        }
        else if (_strPages is not null)
        {
            for (int p = 0; p < _strPages.Length; p++)
            {
                string?[]? page = _strPages[p];
                if (page is not null)
                {
                    int pageBase = p << PageShift;
                    int copyLen = Math.Min(page.Length, full.Length - pageBase);
                    for (int o = 0; o < copyLen; o++)
                    {
                        full[pageBase + o] = page[o] ?? string.Empty;
                    }
                }
            }
        }

        _denseStr = full;
        _strPages = null;
        _backingInitialized = true;
        return full;
    }

    private void AllocateIntBackingForIndex(int flat)
    {
        if (TotalLength <= PagedThreshold)
        {
            _denseInt = new long[ComputeInitialCapacity(flat, TotalLength)];
        }
        else
        {
            _intPages = new long[(TotalLength + PageSize - 1) >> PageShift][];
        }
    }

    private void AllocateStrBackingForIndex(int flat)
    {
        if (TotalLength <= PagedThreshold)
        {
            _denseStr = new string?[ComputeInitialCapacity(flat, TotalLength)];
        }
        else
        {
            _strPages = new string?[(TotalLength + PageSize - 1) >> PageShift][];
        }
    }

    private void SeedInitialInts(long[] init, int targetFlat)
    {
        int n = Math.Min(init.Length, TotalLength);
        if (TotalLength <= PagedThreshold)
        {
            int cap = ComputeInitialCapacity(Math.Max(targetFlat, n - 1), TotalLength);
            _denseInt = new long[cap];
            init.AsSpan(0, n).CopyTo(_denseInt);
            return;
        }

        _intPages = new long[(TotalLength + PageSize - 1) >> PageShift][];
        for (int i = 0; i < n; i++)
        {
            long v = init[i];
            if (v == 0L) continue;
            int pIdx = i >> PageShift;
            int pageLen = Math.Min(PageSize, TotalLength - (pIdx << PageShift));
            long[] page = _intPages[pIdx] ?? (_intPages[pIdx] = new long[pageLen]);
            page[i & PageMask] = v;
        }
    }

    private void SeedInitialStrs(string[] init, int targetFlat)
    {
        int n = Math.Min(init.Length, TotalLength);
        if (TotalLength <= PagedThreshold)
        {
            int cap = ComputeInitialCapacity(Math.Max(targetFlat, n - 1), TotalLength);
            _denseStr = new string?[cap];
            for (int i = 0; i < n; i++)
            {
                string? s = init[i];
                _denseStr[i] = string.IsNullOrEmpty(s) ? null : s;
            }

            return;
        }

        _strPages = new string?[(TotalLength + PageSize - 1) >> PageShift][];
        for (int i = 0; i < n; i++)
        {
            string? s = init[i];
            if (string.IsNullOrEmpty(s)) continue;
            int pIdx = i >> PageShift;
            int pageLen = Math.Min(PageSize, TotalLength - (pIdx << PageShift));
            string?[] page = _strPages[pIdx] ?? (_strPages[pIdx] = new string?[pageLen]);
            page[i & PageMask] = s;
        }
    }

    private void EnsureDenseIntCapacity(int maxIndex)
    {
        if (!_backingInitialized)
        {
            _backingInitialized = true;
            if (InitialIntValues is { Length: > 0 } init)
            {
                SeedInitialInts(init, maxIndex);
                if (_denseInt is not null && maxIndex >= _denseInt.Length)
                {
                    GrowDenseInt(maxIndex);
                }

                return;
            }

            _denseInt = new long[ComputeInitialCapacity(maxIndex, TotalLength)];
            return;
        }

        if (_denseInt is null)
        {
            _denseInt = new long[ComputeInitialCapacity(maxIndex, TotalLength)];
        }
        else if (maxIndex >= _denseInt.Length)
        {
            GrowDenseInt(maxIndex);
        }
    }

    private void EnsureDenseStrCapacity(int maxIndex)
    {
        if (!_backingInitialized)
        {
            _backingInitialized = true;
            if (InitialStrValues is { Length: > 0 } init)
            {
                SeedInitialStrs(init, maxIndex);
                if (_denseStr is not null && maxIndex >= _denseStr.Length)
                {
                    GrowDenseStr(maxIndex);
                }

                return;
            }

            _denseStr = new string?[ComputeInitialCapacity(maxIndex, TotalLength)];
            return;
        }

        if (_denseStr is null)
        {
            _denseStr = new string?[ComputeInitialCapacity(maxIndex, TotalLength)];
        }
        else if (maxIndex >= _denseStr.Length)
        {
            GrowDenseStr(maxIndex);
        }
    }

    private void GrowDenseInt(int requiredIndex)
    {
        int nextCap = ComputeGrowCapacity(_denseInt!.Length, requiredIndex, TotalLength);
        Array.Resize(ref _denseInt, nextCap);
    }

    private void GrowDenseStr(int requiredIndex)
    {
        int nextCap = ComputeGrowCapacity(_denseStr!.Length, requiredIndex, TotalLength);
        Array.Resize(ref _denseStr, nextCap);
    }

    private static int ComputeInitialCapacity(int flat, int totalLength)
    {
        if (totalLength <= 16)
        {
            return totalLength;
        }

        int cap = 16;
        int target = flat + 1;
        while (cap < target && cap < totalLength)
        {
            cap <<= 1;
        }

        return Math.Min(cap, totalLength);
    }

    private static int ComputeGrowCapacity(int currentLength, int requiredIndex, int totalLength)
    {
        int cap = Math.Max(16, currentLength);
        int target = requiredIndex + 1;
        while (cap < target && cap < totalLength)
        {
            cap <<= 1;
        }

        return Math.Min(cap, totalLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ComputeFlatIndex(ReadOnlySpan<long> indices)
    {
        return indices.Length switch
        {
            0 => 0,
            1 => ComputeFlatIndex1D(indices[0]),
            2 => ComputeFlatIndex2D(indices[0], indices[1]),
            3 => ComputeFlatIndex3D(indices[0], indices[1], indices[2]),
            _ => throw new ArgumentOutOfRangeException(nameof(indices), $"Too many indices for variable '{Name}'."),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ComputeFlatIndex1D(long idx0)
    {
        if (Rank == 0)
        {
            if (idx0 == 0)
            {
                return 0;
            }

            ThrowIndexOutOfRange(idx0);
        }

        if ((ulong)idx0 >= (ulong)Dim0)
        {
            ThrowIndexOutOfRange(idx0);
        }

        return (int)idx0 * Dim1 * Dim2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ComputeFlatIndex2D(long idx0, long idx1)
    {
        if ((ulong)idx0 >= (ulong)Dim0 || (ulong)idx1 >= (ulong)Dim1)
        {
            ThrowIndexOutOfRange2D(idx0, idx1);
        }

        return (((int)idx0 * Dim1) + (int)idx1) * Dim2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ComputeFlatIndex3D(long idx0, long idx1, long idx2)
    {
        if ((ulong)idx0 >= (ulong)Dim0 || (ulong)idx1 >= (ulong)Dim1 || (ulong)idx2 >= (ulong)Dim2)
        {
            ThrowIndexOutOfRange3D(idx0, idx1, idx2);
        }

        return ((((int)idx0 * Dim1) + (int)idx1) * Dim2) + (int)idx2;
    }

    public int GetDimensionLength(int dimension) =>
        dimension switch
        {
            0 => Rank == 0 ? 1 : Dim0,
            1 => Rank >= 2 ? Dim1 : 0,
            2 => Rank >= 3 ? Dim2 : 0,
            _ => 0,
        };

    private void ThrowIndexOutOfRange(long idx) =>
        throw new IndexOutOfRangeException($"Index {idx} is out of bounds [0..{Dim0}) for variable '{Name}'.");

    private void ThrowIndexOutOfRange2D(long idx0, long idx1) =>
        throw new IndexOutOfRangeException($"Index ({idx0}, {idx1}) is out of bounds ({Dim0}, {Dim1}) for variable '{Name}'.");

    private void ThrowIndexOutOfRange3D(long idx0, long idx1, long idx2) =>
        throw new IndexOutOfRangeException($"Index ({idx0}, {idx1}, {idx2}) is out of bounds ({Dim0}, {Dim1}, {Dim2}) for variable '{Name}'.");
}
