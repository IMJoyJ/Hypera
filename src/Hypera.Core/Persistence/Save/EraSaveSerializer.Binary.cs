using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Hypera.Persistence;

public static partial class EraSaveSerializer
{
    private static void SaveBinary(EraSaveSnapshot snapshot, Stream output, bool compressed)
    {
        // Upstream Emuera writes the 16-byte header (magic + version + dataCount) UNCOMPRESSED
        // before opening the GZip stream for compressed saves.
        Span<byte> headerBytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(headerBytes[0..8], compressed ? ZipHeaderMagic : BinaryHeaderMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(headerBytes[8..12], snapshot.Header.BinaryVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(headerBytes[12..16], 0u); // DataCount reserved (0 in upstream)
        output.Write(headerBytes);

        if (compressed)
        {
            using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
            WriteBinaryPayload(snapshot, gzip);
        }
        else
        {
            WriteBinaryPayload(snapshot, output);
        }
    }

    private static void WriteBinaryPayload(EraSaveSnapshot snapshot, Stream targetStream)
    {
        // Upstream EraBinaryDataWriter uses Encoding.Unicode (UTF-16LE) for all BinaryWriter strings.
        using var w = new BinaryWriter(targetStream, Encoding.Unicode, leaveOpen: true);

        w.Write((byte)snapshot.Header.FileType);
        w.Write(snapshot.Header.ScriptUniqueCode);
        w.Write(snapshot.Header.ScriptVersion);
        w.Write(snapshot.Header.SaveDataText ?? string.Empty);

        if (snapshot.Header.FileType is EraSaveFileType.Normal or EraSaveFileType.CharVar)
        {
            w.Write((long)snapshot.Characters.Count);
            foreach (EraCharacterSaveData chara in snapshot.Characters)
            {
                WriteCharacterBinary(w, chara);
            }
        }

        // Global/static SAVEDATA variables (or GLOBAL variables for global.sav)
        foreach ((string key, EraSaveValue value) in snapshot.Variables)
        {
            WriteWithKey(w, key, value);
        }

        w.Write((byte)EraSaveDataType.EndOfFile);

        // VarExt (EM Data: Map, Xml, DataTable)
        if (snapshot.Header.FileType is EraSaveFileType.Normal or EraSaveFileType.Global || snapshot.VarExtVariables.Count > 0)
        {
            foreach ((string key, EraSaveValue value) in snapshot.VarExtVariables)
            {
                WriteWithKey(w, key, value);
            }

            w.Write((byte)EraSaveDataType.EndOfFile);
        }

        w.Flush();
    }

    private static void WriteCharacterBinary(BinaryWriter w, EraCharacterSaveData chara)
    {
        WriteWithKey(w, "NO", EraSaveValue.FromInt(chara.No));
        if (chara.IsAssi != 0)
        {
            WriteWithKey(w, "ISASSI", EraSaveValue.FromInt(chara.IsAssi));
        }

        if (!string.IsNullOrEmpty(chara.Name))
        {
            WriteWithKey(w, "NAME", EraSaveValue.FromStr(chara.Name));
        }

        if (!string.IsNullOrEmpty(chara.CallName))
        {
            WriteWithKey(w, "CALLNAME", EraSaveValue.FromStr(chara.CallName));
        }

        if (!string.IsNullOrEmpty(chara.NickName))
        {
            WriteWithKey(w, "NICKNAME", EraSaveValue.FromStr(chara.NickName));
        }

        if (!string.IsNullOrEmpty(chara.MasterName))
        {
            WriteWithKey(w, "MASTERNAME", EraSaveValue.FromStr(chara.MasterName));
        }

        foreach ((string key, EraSaveValue value) in chara.BuiltinVariables)
        {
            WriteWithKey(w, key, value);
        }

        if (chara.UserVariables.Count > 0)
        {
            w.Write((byte)EraSaveDataType.Separator);
            foreach ((string key, EraSaveValue value) in chara.UserVariables)
            {
                WriteWithKey(w, key, value);
            }
        }

        w.Write((byte)EraSaveDataType.EndOfCharacter);
    }

    private static BinaryReader OpenBinaryPayloadReader(Stream input, bool compressed, out uint version)
    {
        input.Position = 0;
        Span<byte> headerBytes = stackalloc byte[16];
        input.ReadExactly(headerBytes);

        version = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[8..12]);
        uint dataCount = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[12..16]);
        if (dataCount > 0)
        {
            if (dataCount > 1024 * 1024)
            {
                throw new InvalidDataException($"Invalid binary save header dataCount: {dataCount}.");
            }

            byte[] extra = new byte[dataCount * 4];
            input.ReadExactly(extra);
        }

        Stream payloadStream = compressed
            ? new GZipStream(input, CompressionMode.Decompress, leaveOpen: true)
            : input;

        // Upstream EraBinaryDataReader uses Encoding.Unicode (UTF-16LE) for all BinaryReader strings.
        return new BinaryReader(payloadStream, Encoding.Unicode, leaveOpen: !compressed);
    }

    private static EraSaveHeader PeekBinaryHeader(Stream input, bool compressed)
    {
        using BinaryReader r = OpenBinaryPayloadReader(input, compressed, out uint version);

        byte fileTypeByte = r.ReadByte();
        if (fileTypeByte > (byte)EraSaveFileType.CharVar)
        {
            throw new InvalidDataException($"Invalid EraSaveFileType: 0x{fileTypeByte:X2}");
        }

        var fileType = (EraSaveFileType)fileTypeByte;
        long uniqueCode = r.ReadInt64();
        long scriptVersion = r.ReadInt64();
        string saveText = r.ReadString();

        return new EraSaveHeader(
            uniqueCode,
            scriptVersion,
            saveText,
            fileType,
            version,
            compressed ? EraSaveFormat.GZipBinary : EraSaveFormat.Binary);
    }

    private static EraSaveSnapshot LoadBinary(Stream input, bool compressed)
    {
        using BinaryReader r = OpenBinaryPayloadReader(input, compressed, out uint version);

        byte fileTypeByte = r.ReadByte();
        if (fileTypeByte > (byte)EraSaveFileType.CharVar)
        {
            throw new InvalidDataException($"Invalid EraSaveFileType: 0x{fileTypeByte:X2}");
        }

        var fileType = (EraSaveFileType)fileTypeByte;
        long uniqueCode = r.ReadInt64();
        long scriptVersion = r.ReadInt64();
        string saveText = r.ReadString();

        var header = new EraSaveHeader(
            uniqueCode,
            scriptVersion,
            saveText,
            fileType,
            version,
            compressed ? EraSaveFormat.GZipBinary : EraSaveFormat.Binary);

        var characters = new List<EraCharacterSaveData>();
        if (fileType is EraSaveFileType.Normal or EraSaveFileType.CharVar)
        {
            long charaCount = r.ReadInt64();
            if (charaCount < 0 || charaCount > 1_000_000)
            {
                throw new InvalidDataException($"Invalid character count in save file: {charaCount}.");
            }

            for (long i = 0; i < charaCount; i++)
            {
                characters.Add(ReadCharacterBinary(r));
            }
        }

        var variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        var varExt = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);

        // Section 1: Variables (terminated by EndOfFile 0xFF)
        ReadBinaryKeyValueSection(r, variables, varExt);

        // Section 2: VarExt / EM data (optional in vanilla Emuera; terminated by EndOfFile 0xFF or stream EOF)
        ReadBinaryKeyValueSection(r, variables, varExt);

        return new EraSaveSnapshot
        {
            Header = header,
            Characters = characters,
            Variables = variables,
            VarExtVariables = varExt,
        };
    }

    private static void ReadBinaryKeyValueSection(
        BinaryReader r,
        Dictionary<string, EraSaveValue> variables,
        Dictionary<string, EraSaveValue> varExt)
    {
        while (TryReadKeyValue(r, out EraSaveDataType tag, out string key, out EraSaveValue? value))
        {
            if (tag == EraSaveDataType.EndOfFile)
            {
                break;
            }

            if (value is null)
            {
                continue;
            }

            if (tag is EraSaveDataType.Map or EraSaveDataType.Xml or EraSaveDataType.DataTable)
            {
                varExt[key] = value;
            }
            else
            {
                variables[key] = value;
            }
        }
    }

    private static EraCharacterSaveData ReadCharacterBinary(BinaryReader r)
    {
        var chara = new EraCharacterSaveData();
        bool inUserSection = false;

        while (true)
        {
            var tag = (EraSaveDataType)r.ReadByte();
            if (tag == EraSaveDataType.EndOfCharacter || tag == EraSaveDataType.EndOfFile)
            {
                break;
            }

            if (tag == EraSaveDataType.Separator)
            {
                inUserSection = true;
                continue;
            }

            string key = r.ReadString();
            EraSaveValue val = ReadValuePayload(r, tag);

            if (inUserSection)
            {
                chara.UserVariables[key] = val;
                continue;
            }

            switch (key.ToUpperInvariant())
            {
                case "NO":
                    chara.No = val.AsInt();
                    break;
                case "ISASSI":
                    chara.IsAssi = val.AsInt();
                    break;
                case "NAME":
                    chara.Name = val.AsStr();
                    break;
                case "CALLNAME":
                    chara.CallName = val.AsStr();
                    break;
                case "NICKNAME":
                    chara.NickName = val.AsStr();
                    break;
                case "MASTERNAME":
                    chara.MasterName = val.AsStr();
                    break;
                default:
                    chara.BuiltinVariables[key] = val;
                    break;
            }
        }

        return chara;
    }

    private static bool TryReadKeyValue(BinaryReader r, out EraSaveDataType tag, out string key, out EraSaveValue? value)
    {
        int b;
        try
        {
            b = r.ReadByte();
        }
        catch (EndOfStreamException)
        {
            tag = EraSaveDataType.EndOfFile;
            key = string.Empty;
            value = null;
            return false;
        }

        tag = (EraSaveDataType)b;
        if (tag is EraSaveDataType.EndOfFile or EraSaveDataType.EndOfCharacter or EraSaveDataType.Separator)
        {
            key = string.Empty;
            value = null;
            return true;
        }

        key = r.ReadString();
        value = ReadValuePayload(r, tag);
        return true;
    }

    private static void WriteWithKey(BinaryWriter w, string key, EraSaveValue value)
    {
        w.Write((byte)value.DataType);
        w.Write(key);

        switch (value.DataType)
        {
            case EraSaveDataType.Int:
                WriteEbdbInt(w, value.AsInt());
                break;
            case EraSaveDataType.IntArray:
                WriteIntArray1D(w, value.AsIntArray());
                break;
            case EraSaveDataType.IntArray2D:
                WriteIntArray2D(w, value.AsIntArray2D());
                break;
            case EraSaveDataType.IntArray3D:
                WriteIntArray3D(w, value.AsIntArray3D());
                break;
            case EraSaveDataType.Float:
                w.Write(value.AsFloat());
                break;
            case EraSaveDataType.FloatArray:
                WriteFloatArray1D(w, value.AsFloatArray());
                break;
            case EraSaveDataType.FloatArray2D:
                WriteFloatArray2D(w, value.AsFloatArray2D());
                break;
            case EraSaveDataType.FloatArray3D:
                WriteFloatArray3D(w, value.AsFloatArray3D());
                break;
            case EraSaveDataType.Str:
                w.Write(value.AsStr() ?? string.Empty);
                break;
            case EraSaveDataType.StrArray:
                WriteStrArray1D(w, value.AsStrArray());
                break;
            case EraSaveDataType.StrArray2D:
                WriteStrArray2D(w, value.AsStrArray2D());
                break;
            case EraSaveDataType.StrArray3D:
                WriteStrArray3D(w, value.AsStrArray3D());
                break;
            case EraSaveDataType.Map:
                WriteMap(w, value.AsMap());
                break;
            case EraSaveDataType.Xml:
                w.Write(value.AsXml() ?? string.Empty);
                break;
            case EraSaveDataType.DataTable:
                WriteDataTable(w, key, value.AsDataTable());
                break;
            default:
                throw new InvalidDataException($"Unsupported EraSaveDataType: {value.DataType}");
        }
    }

    private static EraSaveValue ReadValuePayload(BinaryReader r, EraSaveDataType tag) => tag switch
    {
        EraSaveDataType.Int => EraSaveValue.FromInt(ReadEbdbInt(r)),
        EraSaveDataType.IntArray => EraSaveValue.FromIntArray(ReadIntArray1D(r)),
        EraSaveDataType.IntArray2D => EraSaveValue.FromIntArray2D(ReadIntArray2D(r)),
        EraSaveDataType.IntArray3D => EraSaveValue.FromIntArray3D(ReadIntArray3D(r)),
        EraSaveDataType.Float => EraSaveValue.FromFloat(r.ReadDouble()),
        EraSaveDataType.FloatArray => EraSaveValue.FromFloatArray(ReadFloatArray1D(r)),
        EraSaveDataType.FloatArray2D => EraSaveValue.FromFloatArray2D(ReadFloatArray2D(r)),
        EraSaveDataType.FloatArray3D => EraSaveValue.FromFloatArray3D(ReadFloatArray3D(r)),
        EraSaveDataType.Str => EraSaveValue.FromStr(r.ReadString()),
        EraSaveDataType.StrArray => EraSaveValue.FromStrArray(ReadStrArray1D(r)),
        EraSaveDataType.StrArray2D => EraSaveValue.FromStrArray2D(ReadStrArray2D(r)),
        EraSaveDataType.StrArray3D => EraSaveValue.FromStrArray3D(ReadStrArray3D(r)),
        EraSaveDataType.Map => EraSaveValue.FromMap(ReadMap(r)),
        EraSaveDataType.Xml => EraSaveValue.FromXml(r.ReadString()),
        EraSaveDataType.DataTable => EraSaveValue.FromDataTable(ReadDataTable(r)),
        _ => throw new InvalidDataException($"Unexpected EraSaveDataType tag: 0x{(byte)tag:X2}"),
    };
}
