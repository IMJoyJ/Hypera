using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;
using Hypera.Input.Models;
using ZstdSharp;

namespace Hypera.Input.Osk;

/// <summary>
/// Input dictionary entry passed to <see cref="HimeDictionaryCodec.Write"/>.
/// </summary>
public readonly record struct HimeEntry(string Key, IReadOnlyList<string> Candidates);

/// <summary>
/// Compact, zero-per-entry-string-allocation read-only dictionary backed by a single UTF-8 payload buffer
/// and sorted offset tables for sub-microsecond exact and prefix binary search.
/// </summary>
public sealed class HimeDictionary
{
    private readonly byte[] _payload;
    private readonly int[] _keyOffsets;
    private readonly ushort[] _keyLengths;
    private readonly int[] _candOffsets;

    internal HimeDictionary(
        OskLanguage language,
        byte[] payload,
        int[] keyOffsets,
        ushort[] keyLengths,
        int[] candOffsets)
    {
        Language = language;
        _payload = payload;
        _keyOffsets = keyOffsets;
        _keyLengths = keyLengths;
        _candOffsets = candOffsets;
    }

    public OskLanguage Language { get; }

    public int EntryCount => _keyOffsets.Length;

    public int UncompressedBytes => _payload.Length;

    /// <summary>
    /// Looks up exact candidates for <paramref name="normalizedKey"/>.
    /// </summary>
    public bool TryGetExact(string normalizedKey, out IReadOnlyList<string> candidates)
    {
        candidates = [];
        if (string.IsNullOrEmpty(normalizedKey) || _keyOffsets.Length == 0)
        {
            return false;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(normalizedKey.Length);
        byte[]? rented = maxBytes > 256 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        try
        {
            Span<byte> keyBuf = rented is not null ? rented.AsSpan(0, maxBytes) : stackalloc byte[256];
            int keyLen = Encoding.UTF8.GetBytes(normalizedKey.AsSpan(), keyBuf);
            int idx = LowerBound(keyBuf[..keyLen]);
            if (idx < _keyOffsets.Length && GetKeySpan(idx).SequenceEqual(keyBuf[..keyLen]))
            {
                var list = new List<string>();
                AppendRecordCandidates(idx, list, dedup: null, maxTotal: int.MaxValue);
                candidates = list;
                return list.Count > 0;
            }

            return false;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Queries candidates for <paramref name="normalizedKey"/>: exact matches appear first in stored rank order,
    /// followed by deduplicated prefix matches in sorted key order, capped at <paramref name="maxResults"/>.
    /// </summary>
    public IReadOnlyList<string> Query(string normalizedKey, int maxResults = 64, int maxPrefixEntriesToScan = 256)
    {
        if (string.IsNullOrEmpty(normalizedKey) || _keyOffsets.Length == 0 || maxResults <= 0)
        {
            return [];
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(normalizedKey.Length);
        byte[]? rented = maxBytes > 256 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        try
        {
            Span<byte> keyBuf = rented is not null ? rented.AsSpan(0, maxBytes) : stackalloc byte[256];
            int keyLen = Encoding.UTF8.GetBytes(normalizedKey.AsSpan(), keyBuf);
            ReadOnlySpan<byte> needle = keyBuf[..keyLen];

            int start = LowerBound(needle);
            if (start >= _keyOffsets.Length)
            {
                return [];
            }

            var results = new List<string>(Math.Min(maxResults, 32));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int cursor = start;

            // 1. Exact match first.
            if (GetKeySpan(cursor).SequenceEqual(needle))
            {
                AppendRecordCandidates(cursor, results, seen, maxResults);
                cursor++;
            }

            // 2. Prefix matches next (strictly ascending UTF-8 byte order guarantees contiguous prefix run).
            int scanned = 0;
            while (cursor < _keyOffsets.Length &&
                   results.Count < maxResults &&
                   scanned < maxPrefixEntriesToScan)
            {
                ReadOnlySpan<byte> candidateKey = GetKeySpan(cursor);
                if (!candidateKey.StartsWith(needle))
                {
                    break;
                }

                AppendRecordCandidates(cursor, results, seen, maxResults);
                cursor++;
                scanned++;
            }

            return results;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private ReadOnlySpan<byte> GetKeySpan(int index) =>
        _payload.AsSpan(_keyOffsets[index], _keyLengths[index]);

    private int LowerBound(ReadOnlySpan<byte> needle)
    {
        int low = 0;
        int high = _keyOffsets.Length;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            int cmp = GetKeySpan(mid).SequenceCompareTo(needle);
            if (cmp < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private void AppendRecordCandidates(int index, List<string> target, HashSet<string>? dedup, int maxTotal)
    {
        int pos = _candOffsets[index];
        ushort candCount = BinaryPrimitives.ReadUInt16LittleEndian(_payload.AsSpan(pos, 2));
        pos += 2;

        for (int c = 0; c < candCount && target.Count < maxTotal; c++)
        {
            ushort textLen = BinaryPrimitives.ReadUInt16LittleEndian(_payload.AsSpan(pos, 2));
            pos += 2;
            string text = Encoding.UTF8.GetString(_payload, pos, textLen);
            pos += textLen;

            if (dedup is null || dedup.Add(text))
            {
                target.Add(text);
            }
        }
    }
}

/// <summary>
/// Little-endian binary codec for <c>.hime</c> Zstd-compressed IME dictionaries.
/// <para>
/// Header (16 bytes): <c>"HIME"</c> (4B) + <c>uint16 version=1</c> + <c>uint16 languageId</c> (1=zh-CN, 2=ja) +
/// <c>uint32 entryCount</c> + <c>uint32 uncompressedBytes</c>.
/// Payload: single Zstd frame decompressing to <c>uncompressedBytes</c> containing strictly ascending UTF-8 byte-sorted records:
/// <c>uint16 keyLen + byte[keyLen] keyUtf8 + uint16 candCount + [uint16 textLen + byte[textLen] textUtf8]</c>.
/// </para>
/// </summary>
public static class HimeDictionaryCodec
{
    public const int HeaderSizeBytes = 16;
    public const ushort FormatVersion = 1;
    public const int MaxUncompressedBytes = 64 * 1024 * 1024;
    public const int MaxEntryCount = 2_000_000;
    public const int MaxCandidatesPerEntry = 255;

    private static ReadOnlySpan<byte> MagicBytes => "HIME"u8;

    public static HimeDictionary Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSizeBytes)
        {
            throw new InvalidDataException($"HIME stream truncated: expected at least {HeaderSizeBytes} header bytes, got {data.Length}.");
        }

        if (!data[..4].SequenceEqual(MagicBytes))
        {
            throw new InvalidDataException("Invalid HIME magic header.");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        if (version != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported HIME format version {version} (expected {FormatVersion}).");
        }

        ushort langId = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
        if (langId is not ((ushort)OskLanguage.ChinesePinyin or (ushort)OskLanguage.JapaneseKana))
        {
            throw new InvalidDataException($"Unsupported HIME languageId {langId}.");
        }

        uint entryCountU32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        uint uncompressedBytesU32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));

        if (entryCountU32 > MaxEntryCount)
        {
            throw new InvalidDataException($"HIME entryCount {entryCountU32} exceeds limit {MaxEntryCount}.");
        }

        if (uncompressedBytesU32 > MaxUncompressedBytes)
        {
            throw new InvalidDataException($"HIME uncompressedBytes {uncompressedBytesU32} exceeds limit {MaxUncompressedBytes}.");
        }

        int entryCount = (int)entryCountU32;
        int uncompressedBytes = (int)uncompressedBytesU32;
        ReadOnlySpan<byte> compressedPayload = data[HeaderSizeBytes..];
        if (compressedPayload.IsEmpty)
        {
            throw new InvalidDataException("HIME Zstd payload is empty.");
        }

        byte[] raw = DecompressZstdBounded(compressedPayload, uncompressedBytes);
        return ParseUncompressedPayload((OskLanguage)langId, entryCount, raw);
    }

    public static HimeDictionary Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (stream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
        {
            int pos = checked((int)ms.Position);
            return Read(seg.AsSpan(pos, seg.Count - pos));
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        if (copy.TryGetBuffer(out ArraySegment<byte> copied))
        {
            return Read(copied.AsSpan());
        }

        return Read(copy.ToArray());
    }

    public static void Write(
        Stream output,
        OskLanguage language,
        IReadOnlyList<HimeEntry> entries,
        int compressionLevel = 6,
        bool sortEntries = true)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(entries);

        if (language is not (OskLanguage.ChinesePinyin or OskLanguage.JapaneseKana))
        {
            throw new ArgumentOutOfRangeException(nameof(language), language, "Unsupported OskLanguage.");
        }

        var encoded = new List<(byte[] KeyUtf8, byte[][] CandsUtf8)>(entries.Count);
        long totalRawBytes = 0;

        for (int i = 0; i < entries.Count; i++)
        {
            HimeEntry entry = entries[i];
            if (string.IsNullOrEmpty(entry.Key))
            {
                throw new ArgumentException($"Entry at index {i} has an empty key.", nameof(entries));
            }

            if (entry.Candidates is null || entry.Candidates.Count == 0)
            {
                throw new ArgumentException($"Entry '{entry.Key}' has no candidates.", nameof(entries));
            }

            if (entry.Candidates.Count > MaxCandidatesPerEntry)
            {
                throw new ArgumentException($"Entry '{entry.Key}' exceeds max candidates ({MaxCandidatesPerEntry}).", nameof(entries));
            }

            byte[] keyBytes = Encoding.UTF8.GetBytes(entry.Key);
            if (keyBytes.Length is 0 or > ushort.MaxValue)
            {
                throw new ArgumentException($"Entry '{entry.Key}' UTF-8 byte length {keyBytes.Length} out of range.", nameof(entries));
            }

            var candBytes = new byte[entry.Candidates.Count][];
            long recordBytes = 2 + keyBytes.Length + 2;
            for (int c = 0; c < entry.Candidates.Count; c++)
            {
                string cand = entry.Candidates[c];
                if (string.IsNullOrEmpty(cand))
                {
                    throw new ArgumentException($"Entry '{entry.Key}' contains an empty candidate at index {c}.", nameof(entries));
                }

                byte[] cb = Encoding.UTF8.GetBytes(cand);
                if (cb.Length is 0 or > ushort.MaxValue)
                {
                    throw new ArgumentException($"Candidate UTF-8 byte length {cb.Length} out of range.", nameof(entries));
                }

                candBytes[c] = cb;
                recordBytes += 2 + cb.Length;
            }

            totalRawBytes += recordBytes;
            if (totalRawBytes > MaxUncompressedBytes)
            {
                throw new InvalidOperationException($"Uncompressed HIME payload exceeds {MaxUncompressedBytes} bytes.");
            }

            encoded.Add((keyBytes, candBytes));
        }

        if (sortEntries && encoded.Count > 1)
        {
            encoded.Sort(static (a, b) => a.KeyUtf8.AsSpan().SequenceCompareTo(b.KeyUtf8.AsSpan()));
        }

        for (int i = 1; i < encoded.Count; i++)
        {
            int cmp = encoded[i - 1].KeyUtf8.AsSpan().SequenceCompareTo(encoded[i].KeyUtf8.AsSpan());
            if (cmp == 0)
            {
                throw new ArgumentException($"Duplicate HIME key '{Encoding.UTF8.GetString(encoded[i].KeyUtf8)}'.", nameof(entries));
            }

            if (cmp > 0)
            {
                throw new ArgumentException("HIME entries must be strictly sorted ascending by raw unsigned UTF-8 key bytes.", nameof(entries));
            }
        }

        byte[] raw = new byte[totalRawBytes];
        int offset = 0;
        for (int i = 0; i < encoded.Count; i++)
        {
            (byte[] keyBytes, byte[][] candBytes) = encoded[i];
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(offset, 2), (ushort)keyBytes.Length);
            offset += 2;
            keyBytes.CopyTo(raw, offset);
            offset += keyBytes.Length;

            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(offset, 2), (ushort)candBytes.Length);
            offset += 2;
            for (int c = 0; c < candBytes.Length; c++)
            {
                byte[] cb = candBytes[c];
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(offset, 2), (ushort)cb.Length);
                offset += 2;
                cb.CopyTo(raw, offset);
                offset += cb.Length;
            }
        }

        int clampedLevel = Math.Clamp(compressionLevel, 1, 22);
        byte[] compressed = CompressZstd(raw, clampedLevel);

        Span<byte> header = stackalloc byte[HeaderSizeBytes];
        MagicBytes.CopyTo(header[..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4, 2), FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6, 2), (ushort)language);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), (uint)encoded.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12, 4), (uint)raw.Length);

        output.Write(header);
        output.Write(compressed);
    }

    private static HimeDictionary ParseUncompressedPayload(OskLanguage language, int entryCount, byte[] raw)
    {
        var keyOffsets = new int[entryCount];
        var keyLengths = new ushort[entryCount];
        var candOffsets = new int[entryCount];

        int pos = 0;
        int prevKeyOffset = -1;
        int prevKeyLen = 0;

        for (int i = 0; i < entryCount; i++)
        {
            if (pos + 2 > raw.Length)
            {
                throw new InvalidDataException($"HIME record {i} truncated reading keyLen.");
            }

            ushort keyLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos, 2));
            pos += 2;
            if (keyLen == 0 || pos + keyLen > raw.Length)
            {
                throw new InvalidDataException($"HIME record {i} has invalid keyLen {keyLen}.");
            }

            ReadOnlySpan<byte> keySpan = raw.AsSpan(pos, keyLen);
            if (!Utf8.IsValid(keySpan))
            {
                throw new InvalidDataException($"HIME record {i} contains invalid UTF-8 in key.");
            }

            if (prevKeyOffset >= 0)
            {
                ReadOnlySpan<byte> prevSpan = raw.AsSpan(prevKeyOffset, prevKeyLen);
                int cmp = prevSpan.SequenceCompareTo(keySpan);
                if (cmp >= 0)
                {
                    throw new InvalidDataException(cmp == 0
                        ? $"HIME duplicate key detected at record {i}."
                        : $"HIME keys are not strictly sorted in ascending unsigned UTF-8 byte order at record {i}.");
                }
            }

            keyOffsets[i] = pos;
            keyLengths[i] = keyLen;
            prevKeyOffset = pos;
            prevKeyLen = keyLen;
            pos += keyLen;

            if (pos + 2 > raw.Length)
            {
                throw new InvalidDataException($"HIME record {i} truncated reading candCount.");
            }

            candOffsets[i] = pos;
            ushort candCount = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos, 2));
            pos += 2;
            if (candCount == 0 || candCount > MaxCandidatesPerEntry)
            {
                throw new InvalidDataException($"HIME record {i} has invalid candCount {candCount}.");
            }

            for (int c = 0; c < candCount; c++)
            {
                if (pos + 2 > raw.Length)
                {
                    throw new InvalidDataException($"HIME record {i} candidate {c} truncated reading textLen.");
                }

                ushort textLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos, 2));
                pos += 2;
                if (textLen == 0 || pos + textLen > raw.Length)
                {
                    throw new InvalidDataException($"HIME record {i} candidate {c} has invalid textLen {textLen}.");
                }

                if (!Utf8.IsValid(raw.AsSpan(pos, textLen)))
                {
                    throw new InvalidDataException($"HIME record {i} candidate {c} contains invalid UTF-8.");
                }

                pos += textLen;
            }
        }

        if (pos != raw.Length)
        {
            throw new InvalidDataException($"HIME uncompressed payload has {raw.Length - pos} trailing byte(s).");
        }

        return new HimeDictionary(language, raw, keyOffsets, keyLengths, candOffsets);
    }

    private static byte[] CompressZstd(ReadOnlySpan<byte> raw, int level)
    {
        using var compressor = new Compressor(level);
        int bound = Compressor.GetCompressBound(raw.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(bound);
        try
        {
            int written = compressor.Wrap(raw, rented.AsSpan(0, bound));
            return rented.AsSpan(0, written).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[] DecompressZstdBounded(ReadOnlySpan<byte> compressed, int expectedUncompressedLen)
    {
        const int ChunkSize = 64 * 1024;
        byte[] compressedCopy = compressed.ToArray();
        byte[] result = expectedUncompressedLen == 0 ? [] : new byte[expectedUncompressedLen];
        byte[] probe = new byte[1];

        try
        {
            using var ms = new MemoryStream(compressedCopy, writable: false);
            using var zstd = new DecompressionStream(ms, bufferSize: 0, checkEndOfStream: true, leaveOpen: true);

            int offset = 0;
            while (offset < expectedUncompressedLen)
            {
                int toRead = Math.Min(ChunkSize, expectedUncompressedLen - offset);
                int read = zstd.Read(result, offset, toRead);
                if (read == 0)
                {
                    throw new InvalidDataException($"Truncated Zstd stream in HIME payload ({offset}/{expectedUncompressedLen} bytes).");
                }

                offset += read;
            }

            if (zstd.Read(probe, 0, 1) != 0)
            {
                throw new InvalidDataException($"Zstd stream produced more bytes than declared uncompressed length ({expectedUncompressedLen}).");
            }

            return result;
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException("Corrupt Zstd stream in HIME payload.", ex);
        }
    }
}
