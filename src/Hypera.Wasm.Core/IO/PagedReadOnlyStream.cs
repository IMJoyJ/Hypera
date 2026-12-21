namespace Hypera.Wasm.IO;

/// <summary>
/// Delegate invoked by <see cref="PagedReadOnlyStream"/> to fetch a contiguous byte range from an external
/// random-access source (such as OPFS <c>FileSystemSyncAccessHandle.read</c>, <c>FileReaderSync</c>, or
/// HTTP Range storage) without materializing multi-hundred-megabyte <c>.hep</c> archives into wasm32 memory.
/// </summary>
/// <param name="offset">Zero-based byte offset in the backing file.</param>
/// <param name="destination">Target buffer receiving the read bytes.</param>
/// <param name="destinationOffset">Start index inside <paramref name="destination"/>.</param>
/// <param name="count">Maximum number of bytes to read.</param>
/// <returns>Actual number of bytes read (<c>0</c> at EOF).</returns>
public delegate int RandomAccessChunkReader(long offset, byte[] destination, int destinationOffset, int count);

/// <summary>
/// Bounded-memory, LRU-cached, seekable read-only <see cref="Stream"/> backed by a synchronous chunk reader.
/// Enables <see cref="Hypera.VirtualFs.HepArchiveVfs"/> to mount arbitrarily large <c>.hep</c> archives inside
/// WebAssembly workers while holding only a small bounded working set (default: 64 × 256 KiB = 16 MiB) in RAM.
/// </summary>
public sealed class PagedReadOnlyStream : Stream
{
    public const int DefaultPageSize = 256 * 1024;
    public const int DefaultMaxCachedPages = 64;

    private readonly long _length;
    private readonly int _pageSize;
    private readonly int _maxCachedPages;
    private readonly RandomAccessChunkReader _chunkReader;
    private readonly Action? _onDispose;
    private readonly Dictionary<long, LinkedListNode<CacheEntry>> _pageMap;
    private readonly LinkedList<CacheEntry> _lruOrder = new();
    private long _position;
    private long _cacheHits;
    private long _cacheMisses;
    private long _evictions;
    private long _bytesFetchedFromSource;
    private bool _disposed;

    private readonly record struct CacheEntry(long PageIndex, byte[] Buffer, int ValidLength);

    public PagedReadOnlyStream(
        long length,
        RandomAccessChunkReader chunkReader,
        int pageSize = DefaultPageSize,
        int maxCachedPages = DefaultMaxCachedPages,
        Action? onDispose = null)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "Stream length cannot be negative.");
        }

        ArgumentNullException.ThrowIfNull(chunkReader);
        if (pageSize < 4096 || pageSize > 16 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be between 4 KiB and 16 MiB.");
        }

        if (maxCachedPages < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedPages), maxCachedPages, "Max cached pages must be at least 1.");
        }

        _length = length;
        _pageSize = pageSize;
        _maxCachedPages = maxCachedPages;
        _chunkReader = chunkReader;
        _onDispose = onDispose;
        _pageMap = new Dictionary<long, LinkedListNode<CacheEntry>>(Math.Min(maxCachedPages, 256));
    }

    public int PageSize => _pageSize;
    public int MaxCachedPages => _maxCachedPages;
    public int CachedPageCount => _pageMap.Count;
    public long CacheHits => _cacheHits;
    public long CacheMisses => _cacheMisses;
    public long Evictions => _evictions;
    public long BytesFetchedFromSource => _bytesFetchedFromSource;

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _length;
        }
    }

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _position;
        }
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Stream position cannot be negative.");
            }

            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty || _position >= _length)
        {
            return 0;
        }

        long remainingInStream = _length - _position;
        int toRead = (int)Math.Min(buffer.Length, remainingInStream);
        int totalRead = 0;

        while (totalRead < toRead)
        {
            long pageIndex = _position / _pageSize;
            int pageOffset = (int)(_position % _pageSize);
            CacheEntry entry = GetOrLoadPage(pageIndex);

            int availableInPage = entry.ValidLength - pageOffset;
            if (availableInPage <= 0)
            {
                break;
            }

            int copyLen = Math.Min(toRead - totalRead, availableInPage);
            entry.Buffer.AsSpan(pageOffset, copyLen).CopyTo(buffer.Slice(totalRead, copyLen));
            totalRead += copyLen;
            _position += copyLen;
        }

        return totalRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Invalid SeekOrigin."),
        };

        if (target < 0)
        {
            throw new IOException("Attempted to seek before the beginning of the stream.");
        }

        _position = target;
        return _position;
    }

    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public override void SetLength(long value) => throw new NotSupportedException("PagedReadOnlyStream is read-only.");

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("PagedReadOnlyStream is read-only.");

    public void ClearCache()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _pageMap.Clear();
        _lruOrder.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            _pageMap.Clear();
            _lruOrder.Clear();
            _onDispose?.Invoke();
        }

        base.Dispose(disposing);
    }

    private CacheEntry GetOrLoadPage(long pageIndex)
    {
        if (_pageMap.TryGetValue(pageIndex, out LinkedListNode<CacheEntry>? existingNode))
        {
            _cacheHits++;
            if (!ReferenceEquals(existingNode, _lruOrder.First))
            {
                _lruOrder.Remove(existingNode);
                _lruOrder.AddFirst(existingNode);
            }

            return existingNode.Value;
        }

        _cacheMisses++;
        long pageStart = pageIndex * _pageSize;
        int expectedLen = (int)Math.Min(_pageSize, _length - pageStart);
        byte[] pageBuffer;
        LinkedListNode<CacheEntry>? reusedNode = null;

        if (_pageMap.Count >= _maxCachedPages && _lruOrder.Last is { } victim)
        {
            _lruOrder.RemoveLast();
            _pageMap.Remove(victim.Value.PageIndex);
            _evictions++;
            pageBuffer = victim.Value.Buffer.Length == _pageSize ? victim.Value.Buffer : new byte[_pageSize];
            reusedNode = victim;
        }
        else
        {
            pageBuffer = new byte[_pageSize];
        }

        int filled = 0;
        while (filled < expectedLen)
        {
            int n = _chunkReader(pageStart + filled, pageBuffer, filled, expectedLen - filled);
            if (n <= 0)
            {
                break;
            }

            if (n > expectedLen - filled)
            {
                throw new IOException($"Chunk reader returned {n} bytes when at most {expectedLen - filled} bytes were requested.");
            }

            filled += n;
            _bytesFetchedFromSource += n;
        }

        var entry = new CacheEntry(pageIndex, pageBuffer, filled);
        if (reusedNode is not null)
        {
            reusedNode.Value = entry;
            _lruOrder.AddFirst(reusedNode);
            _pageMap[pageIndex] = reusedNode;
        }
        else
        {
            LinkedListNode<CacheEntry> newNode = _lruOrder.AddFirst(entry);
            _pageMap[pageIndex] = newNode;
        }

        return entry;
    }
}
