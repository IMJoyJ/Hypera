using System.Runtime.CompilerServices;
using Hypera.Bytecode;

namespace Hypera.Runtime;

/// <summary>
/// High-locality flattened storage entry for a static, global, CSV-constant, function-static, or pseudo variable slot.
/// Uses lazy allocation: small/medium slots (&lt;= 4096 elements) use a growable dense array starting at 16 elements,
/// and giant sparse slots (&gt; 4096 elements) use a 256-element fixed page table (<c>T[]?[]</c>) allocated per touched page.
/// </summary>
public sealed partial class VariableSlotStorage
{
    private const int PagedThreshold = 4096;
    private const int PageShift = 8;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;

    private long[]? _denseInt;
    private long[]?[]? _intPages;
    private string?[]? _denseStr;
    private string?[]?[]? _strPages;
    private bool _backingInitialized;

    public required int SlotId { get; init; }
    public required string Name { get; init; }
    public required VariableValueKind ValueKind { get; init; }
    public required VariableScopeKind Scope { get; init; }

    public int Rank { get; set; }
    public int Dim0 { get; set; } = 1;
    public int Dim1 { get; set; } = 1;
    public int Dim2 { get; set; } = 1;
    public int TotalLength { get; set; } = 1;

    public bool IsCharaData { get; init; }
    public bool IsSavedata { get; init; }
    public bool IsGlobal { get; init; }
    public bool IsConst { get; init; }
    public bool IsReadOnly { get; init; }
    public string? AssociatedCsvNameTable { get; init; }
    internal BuiltinCalcKind CalcKind { get; init; }

    public long[]? InitialIntValues { get; set; }
    public string[]? InitialStrValues { get; set; }

    public bool HasAllocatedStorage =>
        _denseInt is not null || _intPages is not null || _denseStr is not null || _strPages is not null;

    internal bool IsSimpleInt1D => !IsCharaData && CalcKind == BuiltinCalcKind.None && Rank == 1 && ValueKind != VariableValueKind.Str;
    internal long[]? FastDenseInt => _backingInitialized ? _denseInt : null;
    internal long[]?[]? FastIntPages => _backingInitialized ? _intPages : null;

    /// <summary>
    /// Materializes and returns a contiguous <see cref="long"/> array of length <see cref="TotalLength"/>.
    /// Prefer sparse accessors (<c>ReadIntFlat</c>/<c>WriteIntFlat</c>) on hot paths to preserve lazy memory savings.
    /// </summary>
    public long[]? IntData
    {
        get => ValueKind != VariableValueKind.Str && !IsCharaData && CalcKind == BuiltinCalcKind.None
            ? EnsureContiguousIntArray()
            : null;
        set
        {
            _denseInt = value;
            _intPages = null;
            _backingInitialized = value is not null;
        }
    }

    /// <summary>
    /// Materializes and returns a contiguous non-null <see cref="string"/> array of length <see cref="TotalLength"/>.
    /// Prefer sparse accessors (<c>ReadStrFlat</c>/<c>WriteStrFlat</c>) on hot paths to preserve lazy memory savings.
    /// </summary>
    public string[]? StrData
    {
        get => ValueKind == VariableValueKind.Str && !IsCharaData && CalcKind == BuiltinCalcKind.None
            ? EnsureContiguousStrArray()
            : null;
        set
        {
            _denseStr = value;
            _strPages = null;
            _backingInitialized = value is not null;
        }
    }

    internal void ApplyInitialIntValues(long[]? initial)
    {
        InitialIntValues = initial;
        _denseInt = null;
        _intPages = null;
        _backingInitialized = false;
    }

    internal void ApplyInitialStrValues(string[]? initial)
    {
        InitialStrValues = initial;
        _denseStr = null;
        _strPages = null;
        _backingInitialized = false;
    }

    internal sealed record SlotUndoSnapshot(
        int SlotId,
        int Rank,
        int Dim0,
        int Dim1,
        int Dim2,
        int TotalLength,
        bool BackingInitialized,
        long[]? DenseInt,
        long[]?[]? IntPages,
        string?[]? DenseStr,
        string?[]?[]? StrPages);

    internal SlotUndoSnapshot CaptureUndoSnapshot(Dictionary<object, object>? liveToClonedArrayMap)
    {
        long[]? denseIntCopy = null;
        if (_denseInt is not null)
        {
            denseIntCopy = new long[_denseInt.Length];
            _denseInt.AsSpan().CopyTo(denseIntCopy);
            if (liveToClonedArrayMap is not null)
            {
                liveToClonedArrayMap[_denseInt] = denseIntCopy;
            }
        }

        long[]?[]? intPagesCopy = null;
        if (_intPages is not null)
        {
            intPagesCopy = new long[]?[_intPages.Length];
            for (int i = 0; i < _intPages.Length; i++)
            {
                long[]? page = _intPages[i];
                if (page is not null)
                {
                    var pCopy = new long[page.Length];
                    page.AsSpan().CopyTo(pCopy);
                    intPagesCopy[i] = pCopy;
                }
            }
        }

        string?[]? denseStrCopy = null;
        if (_denseStr is not null)
        {
            denseStrCopy = new string?[_denseStr.Length];
            _denseStr.AsSpan().CopyTo(denseStrCopy);
            if (liveToClonedArrayMap is not null)
            {
                liveToClonedArrayMap[_denseStr] = denseStrCopy;
            }
        }

        string?[]?[]? strPagesCopy = null;
        if (_strPages is not null)
        {
            strPagesCopy = new string?[]?[_strPages.Length];
            for (int i = 0; i < _strPages.Length; i++)
            {
                string?[]? page = _strPages[i];
                if (page is not null)
                {
                    var pCopy = new string?[page.Length];
                    page.AsSpan().CopyTo(pCopy);
                    strPagesCopy[i] = pCopy;
                }
            }
        }

        return new SlotUndoSnapshot(
            SlotId,
            Rank,
            Dim0,
            Dim1,
            Dim2,
            TotalLength,
            _backingInitialized,
            denseIntCopy,
            intPagesCopy,
            denseStrCopy,
            strPagesCopy);
    }

    internal void RestoreUndoSnapshot(SlotUndoSnapshot snap)
    {
        Rank = snap.Rank;
        Dim0 = snap.Dim0;
        Dim1 = snap.Dim1;
        Dim2 = snap.Dim2;
        TotalLength = snap.TotalLength;
        _backingInitialized = snap.BackingInitialized;
        _denseInt = snap.DenseInt;
        _intPages = snap.IntPages;
        _denseStr = snap.DenseStr;
        _strPages = snap.StrPages;
    }

    internal void ResetToUnallocated()
    {
        _denseInt = null;
        _intPages = null;
        _denseStr = null;
        _strPages = null;
        _backingInitialized = false;
    }

    internal void ResizeAndClear(ReadOnlySpan<int> dims)
    {
        int rank = dims.Length;
        int d0 = rank >= 1 ? Math.Max(1, dims[0]) : 1;
        int d1 = rank >= 2 ? Math.Max(1, dims[1]) : 1;
        int d2 = rank >= 3 ? Math.Max(1, dims[2]) : 1;
        int total = Math.Max(1, checked(d0 * d1 * d2));

        Rank = rank;
        Dim0 = d0;
        Dim1 = d1;
        Dim2 = d2;
        TotalLength = total;
        _denseInt = null;
        _intPages = null;
        _denseStr = null;
        _strPages = null;
        _backingInitialized = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long ReadIntFlat(int flat)
    {
        if (!_backingInitialized)
        {
            long[]? init = InitialIntValues;
            return init is not null && (uint)flat < (uint)init.Length ? init[flat] : 0L;
        }

        long[]? dense = _denseInt;
        if (dense is not null)
        {
            return (uint)flat < (uint)dense.Length ? dense[flat] : 0L;
        }

        long[]?[]? pages = _intPages;
        if (pages is not null)
        {
            long[]? page = pages[flat >> PageShift];
            return page is not null ? page[flat & PageMask] : 0L;
        }

        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteIntFlat(int flat, long value)
    {
        if (_backingInitialized)
        {
            long[]? dense = _denseInt;
            if (dense is not null)
            {
                if ((uint)flat < (uint)dense.Length)
                {
                    dense[flat] = value;
                    return;
                }

                if (value == 0L)
                {
                    return;
                }

                GrowDenseInt(flat);
                _denseInt![flat] = value;
                return;
            }

            long[]?[]? pages = _intPages;
            if (pages is not null)
            {
                int pIdx = flat >> PageShift;
                long[]? page = pages[pIdx];
                if (page is null)
                {
                    if (value == 0L)
                    {
                        return;
                    }

                    int pageLen = Math.Min(PageSize, TotalLength - (pIdx << PageShift));
                    page = new long[pageLen];
                    pages[pIdx] = page;
                }

                page[flat & PageMask] = value;
                return;
            }

            if (value == 0L)
            {
                return;
            }
        }

        WriteIntFlatSlow(flat, value);
    }

    private void WriteIntFlatSlow(int flat, long value)
    {
        if (!_backingInitialized)
        {
            long[]? init = InitialIntValues;
            long existing = init is not null && (uint)flat < (uint)init.Length ? init[flat] : 0L;
            if (value == existing)
            {
                return;
            }

            _backingInitialized = true;
            if (init is not null && init.Length > 0)
            {
                SeedInitialInts(init, flat);
            }
            else if (value == 0L)
            {
                return;
            }
            else
            {
                AllocateIntBackingForIndex(flat);
            }
        }
        else if (_denseInt is null && _intPages is null)
        {
            if (value == 0L)
            {
                return;
            }

            AllocateIntBackingForIndex(flat);
        }

        if (_denseInt is not null)
        {
            if (flat >= _denseInt.Length)
            {
                GrowDenseInt(flat);
            }

            _denseInt[flat] = value;
        }
        else if (_intPages is not null)
        {
            int pIdx = flat >> PageShift;
            long[]? page = _intPages[pIdx];
            if (page is null)
            {
                int pageLen = Math.Min(PageSize, TotalLength - (pIdx << PageShift));
                page = new long[pageLen];
                _intPages[pIdx] = page;
            }

            page[flat & PageMask] = value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal string ReadStrFlat(int flat)
    {
        if (!_backingInitialized)
        {
            string[]? init = InitialStrValues;
            return init is not null && (uint)flat < (uint)init.Length ? (init[flat] ?? string.Empty) : string.Empty;
        }

        string?[]? dense = _denseStr;
        if (dense is not null)
        {
            return (uint)flat < (uint)dense.Length ? (dense[flat] ?? string.Empty) : string.Empty;
        }

        string?[]?[]? pages = _strPages;
        if (pages is not null)
        {
            string?[]? page = pages[flat >> PageShift];
            return page is not null ? (page[flat & PageMask] ?? string.Empty) : string.Empty;
        }

        return string.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteStrFlat(int flat, string? value)
    {
        string norm = value ?? string.Empty;
        if (_backingInitialized)
        {
            string?[]? dense = _denseStr;
            if (dense is not null)
            {
                if ((uint)flat < (uint)dense.Length)
                {
                    dense[flat] = norm.Length == 0 ? null : norm;
                    return;
                }

                if (norm.Length == 0)
                {
                    return;
                }

                GrowDenseStr(flat);
                _denseStr![flat] = norm;
                return;
            }

            string?[]?[]? pages = _strPages;
            if (pages is not null)
            {
                int pIdx = flat >> PageShift;
                string?[]? page = pages[pIdx];
                if (page is null)
                {
                    if (norm.Length == 0)
                    {
                        return;
                    }

                    int pageLen = Math.Min(PageSize, TotalLength - (pIdx << PageShift));
                    page = new string?[pageLen];
                    pages[pIdx] = page;
                }

                page[flat & PageMask] = norm.Length == 0 ? null : norm;
                return;
            }

            if (norm.Length == 0)
            {
                return;
            }
        }

        WriteStrFlatSlow(flat, norm);
    }

    private void WriteStrFlatSlow(int flat, string norm)
    {
        if (!_backingInitialized)
        {
            string[]? init = InitialStrValues;
            string existing = init is not null && (uint)flat < (uint)init.Length ? (init[flat] ?? string.Empty) : string.Empty;
            if (string.Equals(norm, existing, StringComparison.Ordinal))
            {
                return;
            }

            _backingInitialized = true;
            if (init is not null && init.Length > 0)
            {
                SeedInitialStrs(init, flat);
            }
            else if (norm.Length == 0)
            {
                return;
            }
            else
            {
                AllocateStrBackingForIndex(flat);
            }
        }
        else if (_denseStr is null && _strPages is null)
        {
            if (norm.Length == 0)
            {
                return;
            }

            AllocateStrBackingForIndex(flat);
        }

        if (_denseStr is not null)
        {
            if (flat >= _denseStr.Length)
            {
                GrowDenseStr(flat);
            }

            _denseStr[flat] = norm.Length == 0 ? null : norm;
        }
        else if (_strPages is not null)
        {
            int pIdx = flat >> PageShift;
            string?[]? page = _strPages[pIdx];
            if (page is null)
            {
                int pageLen = Math.Min(PageSize, TotalLength - (pIdx << PageShift));
                page = new string?[pageLen];
                _strPages[pIdx] = page;
            }

            page[flat & PageMask] = norm.Length == 0 ? null : norm;
        }
    }
}
