using System.Buffers.Binary;
using Hypera.VirtualFs;

namespace Hypera.Persistence;

/// <summary>
/// Upstream-compatible Emuera save/load serializer supporting:
/// - Legacy text .sav / global.sav (auto-detecting UTF-8 BOM / UTF-8 / Shift-JIS / GB18030)
/// - Binary .sav (magic 0x0A1A0A0D41524589) with Ebdb RLE zero-run compression tokens
/// - GZip-compressed binary .sav (magic 0x0A50495A41524589)
/// - Character rosters, #DIM SAVEDATA / GLOBAL / CHARADATA, and VarExt Map / Xml / DataTable.
/// </summary>
public static partial class EraSaveSerializer
{
    public const ulong BinaryHeaderMagic = 0x0A1A0A0D41524589UL; // \x89ERA\r\n\x1A\n
    public const ulong ZipHeaderMagic = 0x0A50495A41524589UL;    // \x89ERAZIP\n
    public const uint CurrentBinaryVersion = 1808u;

    // Legacy text format markers (upstream EraDataStream constants)
    public const string Emu1700Start = "__EMUERA_STRAT__";
    public const string Emu1708Start = "__EMUERA_1708_STRAT__";
    public const string Emu1729Start = "__EMUERA_1729_STRAT__";
    public const string Emu1803Start = "__EMUERA_1803_STRAT__";
    public const string Emu1808Start = "__EMUERA_1808_STRAT__";
    public const string Finisher = "__FINISHED";
    public const string EmuSeparator = "__EMU_SEPARATOR__";

    // Ebdb binary compression tokens
    private const byte EbdbByteMax = 0xCF;
    private const byte EbdbInt16 = 0xD0;
    private const byte EbdbInt32 = 0xD1;
    private const byte EbdbInt64 = 0xD2;
    private const byte EbdbString = 0xD8;
    private const byte EbdbEoA1 = 0xE0;
    private const byte EbdbEoA2 = 0xE1;
    private const byte EbdbZero = 0xF0;
    private const byte EbdbZeroA1 = 0xF1;
    private const byte EbdbZeroA2 = 0xF2;
    private const byte EbdbEoD = 0xFF;

    public static byte[] Save(EraSaveSnapshot snapshot, EraSaveFormat format)
    {
        using var ms = new MemoryStream();
        Save(snapshot, ms, format);
        return ms.ToArray();
    }

    public static void Save(EraSaveSnapshot snapshot, Stream output, EraSaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(output);

        switch (format)
        {
            case EraSaveFormat.Text:
                SaveText(snapshot, output);
                break;
            case EraSaveFormat.Binary:
                SaveBinary(snapshot, output, compressed: false);
                break;
            case EraSaveFormat.GZipBinary:
                SaveBinary(snapshot, output, compressed: true);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported save format.");
        }
    }

    public static EraSaveFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8)
        {
            ulong magic = BinaryPrimitives.ReadUInt64LittleEndian(data[0..8]);
            if (magic == BinaryHeaderMagic)
            {
                return EraSaveFormat.Binary;
            }

            if (magic == ZipHeaderMagic)
            {
                return EraSaveFormat.GZipBinary;
            }
        }

        return EraSaveFormat.Text;
    }

    public static EraSaveHeader PeekHeader(ReadOnlySpan<byte> data, IEncodingDetector? encodingDetector = null)
    {
        EraSaveFormat format = DetectFormat(data);
        if (format == EraSaveFormat.Text)
        {
            string text = (encodingDetector ?? EncodingDetector.Default).Decode(data, out _);
            using var sr = new StringReader(text);
            long code = ReadLineLong(sr);
            long version = ReadLineLong(sr);
            string saveText = UnescapeTextLine(sr.ReadLine() ?? string.Empty);
            string? fourthLine = sr.ReadLine();
            EraSaveFileType fileType = fourthLine is not null && IsEmueraStartMarker(fourthLine)
                ? EraSaveFileType.Global
                : EraSaveFileType.Normal;
            return new EraSaveHeader(code, version, saveText, fileType, CurrentBinaryVersion, EraSaveFormat.Text);
        }

        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return PeekBinaryHeader(ms, format == EraSaveFormat.GZipBinary);
    }

    public static EraSaveSnapshot Load(ReadOnlySpan<byte> data, IEncodingDetector? encodingDetector = null)
    {
        EraSaveFormat format = DetectFormat(data);
        if (format == EraSaveFormat.Text)
        {
            string text = (encodingDetector ?? EncodingDetector.Default).Decode(data, out _);
            return LoadText(text);
        }

        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return LoadBinary(ms, compressed: format == EraSaveFormat.GZipBinary);
    }

    public static EraSaveSnapshot Load(Stream input, IEncodingDetector? encodingDetector = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var ms = new MemoryStream();
        input.CopyTo(ms);
        return Load(ms.GetBuffer().AsSpan(0, (int)ms.Length), encodingDetector);
    }
}
