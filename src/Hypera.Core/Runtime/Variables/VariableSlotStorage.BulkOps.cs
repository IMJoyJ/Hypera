using Hypera.Bytecode;

namespace Hypera.Runtime;

public sealed partial class VariableSlotStorage
{
    internal void ClearToZeroOrEmpty()
    {
        _denseInt = null;
        _intPages = null;
        _denseStr = null;
        _strPages = null;
        _backingInitialized = true;
    }

    internal void ResetToInitialValues()
    {
        _denseInt = null;
        _intPages = null;
        _denseStr = null;
        _strPages = null;
        _backingInitialized = false;
    }

    internal void VarSetInt(long fill, int start, int end)
    {
        int lo = Math.Clamp(start, 0, TotalLength);
        int hi = Math.Clamp(end, lo, TotalLength);
        if (lo >= hi)
        {
            return;
        }

        if (fill == 0L)
        {
            if (lo == 0 && hi == TotalLength)
            {
                ClearToZeroOrEmpty();
                return;
            }

            if (!_backingInitialized)
            {
                if (InitialIntValues is null || InitialIntValues.Length == 0)
                {
                    return;
                }

                int initHi = Math.Min(hi, InitialIntValues.Length);
                if (lo >= initHi)
                {
                    return;
                }

                for (int i = lo; i < initHi; i++)
                {
                    WriteIntFlat(i, 0L);
                }

                return;
            }

            if (_denseInt is not null)
            {
                int clearEnd = Math.Min(hi, _denseInt.Length);
                if (lo < clearEnd)
                {
                    _denseInt.AsSpan(lo, clearEnd - lo).Clear();
                }

                return;
            }

            if (_intPages is not null)
            {
                int pStart = lo >> PageShift;
                int pEnd = (hi - 1) >> PageShift;
                for (int p = pStart; p <= pEnd; p++)
                {
                    long[]? page = _intPages[p];
                    if (page is null) continue;
                    int pageBase = p << PageShift;
                    int segLo = Math.Max(lo, pageBase) - pageBase;
                    int segHi = Math.Min(hi, pageBase + page.Length) - pageBase;
                    if (segLo == 0 && segHi == page.Length)
                    {
                        _intPages[p] = null;
                    }
                    else
                    {
                        page.AsSpan(segLo, segHi - segLo).Clear();
                    }
                }
            }

            return;
        }

        // Non-zero fill
        if (TotalLength <= PagedThreshold)
        {
            EnsureDenseIntCapacity(hi - 1);
            _denseInt!.AsSpan(lo, hi - lo).Fill(fill);
            return;
        }

        if (!_backingInitialized)
        {
            _backingInitialized = true;
            if (InitialIntValues is { Length: > 0 } init)
            {
                SeedInitialInts(init, hi - 1);
            }
        }

        if (_denseInt is not null)
        {
            if (hi > _denseInt.Length)
            {
                GrowDenseInt(hi - 1);
            }

            _denseInt.AsSpan(lo, hi - lo).Fill(fill);
            return;
        }

        _intPages ??= new long[(TotalLength + PageSize - 1) >> PageShift][];
        int fpStart = lo >> PageShift;
        int fpEnd = (hi - 1) >> PageShift;
        for (int p = fpStart; p <= fpEnd; p++)
        {
            int pageBase = p << PageShift;
            int pageLen = Math.Min(PageSize, TotalLength - pageBase);
            long[] page = _intPages[p] ?? (_intPages[p] = new long[pageLen]);
            int segLo = Math.Max(lo, pageBase) - pageBase;
            int segHi = Math.Min(hi, pageBase + pageLen) - pageBase;
            page.AsSpan(segLo, segHi - segLo).Fill(fill);
        }
    }

    internal void VarSetStr(string? fill, int start, int end)
    {
        string norm = fill ?? string.Empty;
        int lo = Math.Clamp(start, 0, TotalLength);
        int hi = Math.Clamp(end, lo, TotalLength);
        if (lo >= hi)
        {
            return;
        }

        if (norm.Length == 0)
        {
            if (lo == 0 && hi == TotalLength)
            {
                ClearToZeroOrEmpty();
                return;
            }

            if (!_backingInitialized)
            {
                if (InitialStrValues is null || InitialStrValues.Length == 0)
                {
                    return;
                }

                int initHi = Math.Min(hi, InitialStrValues.Length);
                if (lo >= initHi)
                {
                    return;
                }

                for (int i = lo; i < initHi; i++)
                {
                    WriteStrFlat(i, string.Empty);
                }

                return;
            }

            if (_denseStr is not null)
            {
                int clearEnd = Math.Min(hi, _denseStr.Length);
                if (lo < clearEnd)
                {
                    _denseStr.AsSpan(lo, clearEnd - lo).Clear();
                }

                return;
            }

            if (_strPages is not null)
            {
                int pStart = lo >> PageShift;
                int pEnd = (hi - 1) >> PageShift;
                for (int p = pStart; p <= pEnd; p++)
                {
                    string?[]? page = _strPages[p];
                    if (page is null) continue;
                    int pageBase = p << PageShift;
                    int segLo = Math.Max(lo, pageBase) - pageBase;
                    int segHi = Math.Min(hi, pageBase + page.Length) - pageBase;
                    if (segLo == 0 && segHi == page.Length)
                    {
                        _strPages[p] = null;
                    }
                    else
                    {
                        page.AsSpan(segLo, segHi - segLo).Clear();
                    }
                }
            }

            return;
        }

        // Non-empty fill
        if (TotalLength <= PagedThreshold)
        {
            EnsureDenseStrCapacity(hi - 1);
            _denseStr!.AsSpan(lo, hi - lo).Fill(norm);
            return;
        }

        if (!_backingInitialized)
        {
            _backingInitialized = true;
            if (InitialStrValues is { Length: > 0 } init)
            {
                SeedInitialStrs(init, hi - 1);
            }
        }

        if (_denseStr is not null)
        {
            if (hi > _denseStr.Length)
            {
                GrowDenseStr(hi - 1);
            }

            _denseStr.AsSpan(lo, hi - lo).Fill(norm);
            return;
        }

        _strPages ??= new string?[(TotalLength + PageSize - 1) >> PageShift][];
        int fpStart = lo >> PageShift;
        int fpEnd = (hi - 1) >> PageShift;
        for (int p = fpStart; p <= fpEnd; p++)
        {
            int pageBase = p << PageShift;
            int pageLen = Math.Min(PageSize, TotalLength - pageBase);
            string?[] page = _strPages[p] ?? (_strPages[p] = new string?[pageLen]);
            int segLo = Math.Max(lo, pageBase) - pageBase;
            int segHi = Math.Min(hi, pageBase + pageLen) - pageBase;
            page.AsSpan(segLo, segHi - segLo).Fill(norm);
        }
    }

    internal int FindLastNonDefaultIndex()
    {
        if (ValueKind != VariableValueKind.Str)
        {
            if (!_backingInitialized)
            {
                long[]? init = InitialIntValues;
                if (init is null) return -1;
                for (int i = Math.Min(TotalLength, init.Length) - 1; i >= 0; i--)
                {
                    if (init[i] != 0L) return i;
                }

                return -1;
            }

            if (_denseInt is not null)
            {
                for (int i = Math.Min(TotalLength, _denseInt.Length) - 1; i >= 0; i--)
                {
                    if (_denseInt[i] != 0L) return i;
                }

                return -1;
            }

            if (_intPages is not null)
            {
                for (int p = _intPages.Length - 1; p >= 0; p--)
                {
                    long[]? page = _intPages[p];
                    if (page is null) continue;
                    int pageBase = p << PageShift;
                    for (int o = page.Length - 1; o >= 0; o--)
                    {
                        if (page[o] != 0L) return pageBase + o;
                    }
                }
            }

            return -1;
        }

        if (!_backingInitialized)
        {
            string[]? init = InitialStrValues;
            if (init is null) return -1;
            for (int i = Math.Min(TotalLength, init.Length) - 1; i >= 0; i--)
            {
                if (!string.IsNullOrEmpty(init[i])) return i;
            }

            return -1;
        }

        if (_denseStr is not null)
        {
            for (int i = Math.Min(TotalLength, _denseStr.Length) - 1; i >= 0; i--)
            {
                if (!string.IsNullOrEmpty(_denseStr[i])) return i;
            }

            return -1;
        }

        if (_strPages is not null)
        {
            for (int p = _strPages.Length - 1; p >= 0; p--)
            {
                string?[]? page = _strPages[p];
                if (page is null) continue;
                int pageBase = p << PageShift;
                for (int o = page.Length - 1; o >= 0; o--)
                {
                    if (!string.IsNullOrEmpty(page[o])) return pageBase + o;
                }
            }
        }

        return -1;
    }

    internal long[] ExportTrimmedIntArray()
    {
        int last = FindLastNonDefaultIndex();
        if (last < 0)
        {
            return [];
        }

        var result = new long[last + 1];
        for (int i = 0; i <= last; i++)
        {
            result[i] = ReadIntFlat(i);
        }

        return result;
    }

    internal string[] ExportTrimmedStrArray()
    {
        int last = FindLastNonDefaultIndex();
        if (last < 0)
        {
            return [];
        }

        var result = new string[last + 1];
        for (int i = 0; i <= last; i++)
        {
            result[i] = ReadStrFlat(i);
        }

        return result;
    }
}
