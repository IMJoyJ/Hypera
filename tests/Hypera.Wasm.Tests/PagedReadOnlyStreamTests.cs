using Hypera.Wasm.IO;
using Hypera.Wasm.Protocol;
using Xunit;

namespace Hypera.Wasm.Tests;

public sealed class PagedReadOnlyStreamTests
{
    [Fact]
    public void SequentialRandomAndCrossPageReads_MatchBackingDataExactly()
    {
        byte[] backing = new byte[4096 * 5 + 321];
        for (int i = 0; i < backing.Length; i++)
        {
            backing[i] = (byte)((i * 37 + 13) & 0xFF);
        }

        using var stream = new PagedReadOnlyStream(
            backing.Length,
            (offset, dest, destOffset, count) =>
            {
                int avail = (int)Math.Min(count, backing.Length - offset);
                Buffer.BlockCopy(backing, (int)offset, dest, destOffset, avail);
                return avail;
            },
            pageSize: 4096,
            maxCachedPages: 3);

        // Cross-page read spanning pages 0, 1, 2
        stream.Seek(4000, SeekOrigin.Begin);
        byte[] slice = new byte[5000];
        int n = stream.Read(slice, 0, slice.Length);
        Assert.Equal(5000, n);
        Assert.Equal(backing.AsSpan(4000, 5000).ToArray(), slice);

        // Seek from end and read partial tail past EOF
        stream.Seek(-100, SeekOrigin.End);
        byte[] tail = new byte[256];
        int tailRead = stream.Read(tail, 0, tail.Length);
        Assert.Equal(100, tailRead);
        Assert.Equal(backing.AsSpan(backing.Length - 100, 100).ToArray(), tail[..100]);

        // EOF returns 0
        Assert.Equal(0, stream.Read(tail, 0, tail.Length));

        // Negative seek throws IOException
        Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => stream.Write([1, 2, 3], 0, 3));
        Assert.Throws<NotSupportedException>(() => stream.SetLength(10));
    }

    [Fact]
    public void ShortChunkReads_AreReassembledIntoCompleteCachePages()
    {
        byte[] backing = new byte[9000];
        for (int i = 0; i < backing.Length; i++)
        {
            backing[i] = (byte)(i % 251);
        }

        int readerCalls = 0;
        using var stream = new PagedReadOnlyStream(
            backing.Length,
            (offset, dest, destOffset, count) =>
            {
                readerCalls++;
                int avail = (int)Math.Min(Math.Min(count, 137), backing.Length - offset);
                Buffer.BlockCopy(backing, (int)offset, dest, destOffset, avail);
                return avail;
            },
            pageSize: 4096,
            maxCachedPages: 4);

        byte[] full = new byte[backing.Length];
        int readTotal = 0;
        while (readTotal < full.Length)
        {
            int r = stream.Read(full, readTotal, full.Length - readTotal);
            if (r == 0) break;
            readTotal += r;
        }

        Assert.Equal(backing.Length, readTotal);
        Assert.Equal(backing, full);
        Assert.True(readerCalls > 10);
        Assert.Equal(backing.Length, stream.BytesFetchedFromSource);
    }

    [Fact]
    public void LruEviction_MaintainsBoundedCacheAndPromotesHotPages()
    {
        byte[] backing = new byte[4096 * 4];
        for (int i = 0; i < backing.Length; i++)
        {
            backing[i] = (byte)(i / 4096 + 1);
        }

        using var stream = new PagedReadOnlyStream(
            backing.Length,
            (offset, dest, destOffset, count) =>
            {
                int avail = (int)Math.Min(count, backing.Length - offset);
                Buffer.BlockCopy(backing, (int)offset, dest, destOffset, avail);
                return avail;
            },
            pageSize: 4096,
            maxCachedPages: 2);

        byte[] one = new byte[1];

        // Load page 0, then page 1 -> cache [1, 0]
        stream.Position = 0;
        Assert.Equal(1, stream.Read(one));
        Assert.Equal(1, one[0]);

        stream.Position = 4096;
        Assert.Equal(1, stream.Read(one));
        Assert.Equal(2, one[0]);
        Assert.Equal(2, stream.CachedPageCount);
        Assert.Equal(0, stream.Evictions);

        // Hit page 0 -> promotes page 0 so LRU order becomes [0, 1]
        stream.Position = 100;
        Assert.Equal(1, stream.Read(one));
        Assert.Equal(1, stream.CacheHits);

        // Load page 2 -> must evict page 1 (least recently used), keeping page 0!
        stream.Position = 8192;
        Assert.Equal(1, stream.Read(one));
        Assert.Equal(3, one[0]);
        Assert.Equal(2, stream.CachedPageCount);
        Assert.Equal(1, stream.Evictions);

        // Re-reading page 0 must be a cache HIT (no extra miss)
        long missesBefore = stream.CacheMisses;
        stream.Position = 200;
        Assert.Equal(1, stream.Read(one));
        Assert.Equal(missesBefore, stream.CacheMisses);
        Assert.Equal(2, stream.CacheHits);
    }

    [Fact]
    public void Dispose_InvokesCallbackOnceAndRejectsFurtherOperations()
    {
        int disposeCount = 0;
        var stream = new PagedReadOnlyStream(
            4096,
            (_, _, _, _) => 0,
            pageSize: 4096,
            maxCachedPages: 1,
            onDispose: () => disposeCount++);

        stream.Dispose();
        stream.Dispose();

        Assert.Equal(1, disposeCount);
        Assert.False(stream.CanRead);
        Assert.False(stream.CanSeek);
        Assert.Throws<ObjectDisposedException>(() => _ = stream.Length);
        Assert.Throws<ObjectDisposedException>(() => stream.Read(new byte[4], 0, 4));
    }

    [Fact]
    public void MountHepPaged_LoadsRealHepV2PackageWithBoundedCacheAndCleansUpHandle()
    {
        byte[] hepBytes = WasmTestFixtures.BuildSampleHepV2Bytes();
        int readCalls = 0;
        int closedCount = 0;

        using var registry = new WasmSessionRegistry();
        WasmMountResultDto mounted = registry.MountHepPaged(
            fileLength: hepBytes.Length,
            chunkReader: (offset, dest, destOffset, count) =>
            {
                readCalls++;
                int avail = (int)Math.Min(count, hepBytes.Length - offset);
                Buffer.BlockCopy(hepBytes, (int)offset, dest, destOffset, avail);
                return avail;
            },
            optionsDto: new WasmMountOptionsDto(FileName: "opfs_test.hep", RandomSeed: 42),
            pageSize: 4096,
            maxCachedPages: 2,
            onDispose: () => closedCount++);

        Assert.True(mounted.SessionId > 0);
        Assert.Equal(WasmTestFixtures.SampleGameTitle, mounted.GameTitle);
        Assert.Equal("WaitingInput", mounted.EngineStatus);
        Assert.True(readCalls > 0);
        Assert.Equal(0, closedCount);

        WasmRenderStateDto state = registry.CaptureRenderState(mounted.SessionId);
        Assert.Contains(state.VisibleLines, line => line.PlainText.Contains("FLAG0=42", StringComparison.Ordinal));

        Assert.True(registry.CloseSession(mounted.SessionId));
        Assert.Equal(1, closedCount);
    }
}
