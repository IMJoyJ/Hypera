using System.Buffers.Binary;
using System.Text;

namespace Hypera.Wasm.Protocol;

/// <summary>
/// Compact length-prefixed binary envelope used across the JS/WASM boundary when a single export returns
/// both structured JSON metadata and a raw binary payload (for example RGBA pixel buffers, decoded assets,
/// <c>.hss</c> save states, or <c>.hrp</c> replay tapes) without base64 inflation or extra round-trips.
/// Format: <c>[uint32 LE metaJsonUtf8ByteLength][metaJsonUtf8Bytes][payloadBytes]</c>.
/// </summary>
public static class WasmBinaryEnvelope
{
    public static byte[] Pack<TMeta>(TMeta? metadata, ReadOnlySpan<byte> payload)
    {
        byte[] metaBytes = metadata is null
            ? []
            : Encoding.UTF8.GetBytes(WasmSessionRegistry.Serialize(metadata));

        byte[] result = new byte[checked(4 + metaBytes.Length + payload.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), (uint)metaBytes.Length);
        if (metaBytes.Length > 0)
        {
            metaBytes.CopyTo(result, 4);
        }

        if (!payload.IsEmpty)
        {
            payload.CopyTo(result.AsSpan(4 + metaBytes.Length));
        }

        return result;
    }

    public static (TMeta? Metadata, byte[] Payload) Unpack<TMeta>(ReadOnlySpan<byte> envelope)
    {
        if (envelope.Length < 4)
        {
            throw new InvalidDataException($"Binary envelope is truncated ({envelope.Length} bytes).");
        }

        uint metaLenU32 = BinaryPrimitives.ReadUInt32LittleEndian(envelope[..4]);
        if (metaLenU32 > (uint)(envelope.Length - 4))
        {
            throw new InvalidDataException(
                $"Binary envelope metadata length ({metaLenU32}) exceeds remaining buffer ({envelope.Length - 4}).");
        }

        int metaLen = (int)metaLenU32;
        TMeta? meta = metaLen == 0
            ? default
            : WasmSessionRegistry.Deserialize<TMeta>(Encoding.UTF8.GetString(envelope.Slice(4, metaLen)));
        byte[] payload = envelope[(4 + metaLen)..].ToArray();
        return (meta, payload);
    }
}
