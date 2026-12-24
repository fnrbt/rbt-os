using System.Buffers.Binary;
using System.Text;

namespace RbtOs.PowerShell;

/// <summary>
/// Binary <c>RVL1</c> codec matching <c>os/cap_rpc.fs</c> byte-for-byte.
/// Supports rich nested values (<c>Bool</c>, <c>Tuple</c>, <c>List</c>, <c>Record</c>)
/// and large <c>Text</c>/<c>Bytes</c> payloads well beyond the legacy 3900-byte limit.
/// </summary>
public static class RVal1Codec
{
    public const uint Magic = 0x314C5652u; // "RVL1"
    public const int MaxDepth = 64;
    public const int MaxBytes = 16 * 1024 * 1024; // 16 MiB

    public static byte[] Encode(CapRpcValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        using var ms = new MemoryStream(64);
        WriteU32LE(ms, Magic);
        EncodeNode(ms, 0, value);
        if (ms.Length > MaxBytes)
            throw new InvalidOperationException($"RVal1 payload exceeds max size ({MaxBytes} bytes).");
        return ms.ToArray();
    }

    public static CapRpcValue Decode(ReadOnlySpan<byte> data)
    {
        if (!TryDecode(data, out var value, out var error) || value is null)
            throw new InvalidDataException(error ?? "Invalid RVal1 payload.");
        return value;
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out CapRpcValue? value, out string? error)
    {
        value = null;
        if (data.Length < 5)
        {
            error = "RVal1 buffer truncated";
            return false;
        }
        if (data.Length > MaxBytes)
        {
            error = "RVal1 buffer exceeds max size";
            return false;
        }
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        if (magic != Magic)
        {
            error = "RVal1 bad magic";
            return false;
        }

        var pos = 4;
        if (!TryDecodeNode(data, ref pos, 0, out value, out error))
            return false;

        if (pos != data.Length)
        {
            value = null;
            error = "RVal1 trailing bytes";
            return false;
        }

        error = null;
        return true;
    }

    private static void EncodeNode(MemoryStream ms, int depth, CapRpcValue value)
    {
        if (depth > MaxDepth)
            throw new InvalidOperationException("RVal1 max depth exceeded.");

        switch (value.Kind)
        {
            case CapRpcKind.Empty:
                ms.WriteByte((byte)CapRpcKind.Empty);
                break;

            case CapRpcKind.Word:
                ms.WriteByte((byte)CapRpcKind.Word);
                WriteI64LE(ms, value.WordValue);
                break;

            case CapRpcKind.Text:
                ms.WriteByte((byte)CapRpcKind.Text);
                WriteString(ms, value.TextValue ?? string.Empty);
                break;

            case CapRpcKind.Bytes:
            {
                var bytes = value.BytesValue ?? Array.Empty<byte>();
                if (bytes.Length > MaxBytes)
                    throw new InvalidOperationException("RVal1 bytes exceed max size.");
                ms.WriteByte((byte)CapRpcKind.Bytes);
                WriteU32LE(ms, (uint)bytes.Length);
                if (bytes.Length > 0)
                    ms.Write(bytes, 0, bytes.Length);
                break;
            }

            case CapRpcKind.Object:
                ms.WriteByte((byte)CapRpcKind.Object);
                WriteI64LE(ms, unchecked((long)value.HandleValue));
                break;

            case CapRpcKind.Description:
            {
                var sig = value.SignatureValue ?? throw new InvalidOperationException("Description value missing signature.");
                ms.WriteByte((byte)CapRpcKind.Description);
                WriteU16LE(ms, (ushort)(sig.Id & 0xFFFF));
                ms.WriteByte((byte)((int)sig.Input & 0xFF));
                ms.WriteByte((byte)((int)sig.Output & 0xFF));
                WriteString(ms, sig.Name);
                break;
            }

            case CapRpcKind.Error:
                ms.WriteByte((byte)CapRpcKind.Error);
                WriteU32LE(ms, unchecked((uint)value.ErrorCode));
                break;

            case CapRpcKind.Bool:
                ms.WriteByte((byte)CapRpcKind.Bool);
                ms.WriteByte(value.BoolValue ? (byte)1 : (byte)0);
                break;

            case CapRpcKind.Tuple:
            case CapRpcKind.List:
            {
                var items = value.ItemsValue ?? Array.Empty<CapRpcValue>();
                ms.WriteByte((byte)value.Kind);
                WriteU32LE(ms, (uint)items.Count);
                foreach (var item in items)
                    EncodeNode(ms, depth + 1, item);
                break;
            }

            case CapRpcKind.Record:
            {
                var fields = value.FieldsValue ?? Array.Empty<KeyValuePair<string, CapRpcValue>>();
                ms.WriteByte((byte)CapRpcKind.Record);
                WriteU32LE(ms, (uint)fields.Count);
                foreach (var kv in fields)
                {
                    WriteString(ms, kv.Key);
                    EncodeNode(ms, depth + 1, kv.Value);
                }
                break;
            }

            default:
                throw new InvalidOperationException($"Unsupported CapRpc kind for RVal1 encoding: {value.Kind}");
        }
    }

    private static bool TryDecodeNode(ReadOnlySpan<byte> data, ref int pos, int depth, out CapRpcValue? value, out string? error)
    {
        value = null;
        if (depth > MaxDepth)
        {
            error = "RVal1 max depth exceeded";
            return false;
        }
        if (pos >= data.Length)
        {
            error = "RVal1 unexpected end of input";
            return false;
        }

        var tag = data[pos++];
        switch ((CapRpcKind)tag)
        {
            case CapRpcKind.Empty:
                value = CapRpcValue.Empty;
                error = null;
                return true;

            case CapRpcKind.Word:
                if (pos + 8 > data.Length)
                {
                    error = "RVal1 truncated word";
                    return false;
                }
                value = CapRpcValue.Word(BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos, 8)));
                pos += 8;
                error = null;
                return true;

            case CapRpcKind.Text:
                if (!TryReadString(data, ref pos, out var text, out error))
                    return false;
                value = CapRpcValue.Text(text!);
                return true;

            case CapRpcKind.Bytes:
            {
                if (!TryReadLen(data, ref pos, data.Length - pos, out var n, out error))
                    return false;
                if (n > data.Length - pos)
                {
                    error = "RVal1 truncated bytes";
                    return false;
                }
                var bytes = n == 0 ? Array.Empty<byte>() : data.Slice(pos, n).ToArray();
                pos += n;
                value = CapRpcValue.Bytes(bytes);
                return true;
            }

            case CapRpcKind.Object:
                if (pos + 8 > data.Length)
                {
                    error = "RVal1 truncated object handle";
                    return false;
                }
                value = CapRpcValue.Object(unchecked((ulong)BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos, 8))));
                pos += 8;
                error = null;
                return true;

            case CapRpcKind.Description:
            {
                if (pos + 4 > data.Length)
                {
                    error = "RVal1 truncated description header";
                    return false;
                }
                var id = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
                var inp = (CapRpcKind)data[pos + 2];
                var outp = (CapRpcKind)data[pos + 3];
                pos += 4;
                if (!TryReadString(data, ref pos, out var name, out error))
                    return false;
                value = CapRpcValue.Description(new CapRpcSignature(id, name!, inp, outp));
                return true;
            }

            case CapRpcKind.Error:
                if (pos + 4 > data.Length)
                {
                    error = "RVal1 truncated error code";
                    return false;
                }
                value = CapRpcValue.Error(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)));
                pos += 4;
                error = null;
                return true;

            case CapRpcKind.Bool:
                if (pos >= data.Length)
                {
                    error = "RVal1 truncated bool";
                    return false;
                }
                var b = data[pos++];
                if (b == 0)
                {
                    value = CapRpcValue.Bool(false);
                    error = null;
                    return true;
                }
                if (b == 1)
                {
                    value = CapRpcValue.Bool(true);
                    error = null;
                    return true;
                }
                error = "RVal1 invalid bool byte";
                return false;

            case CapRpcKind.Tuple:
            case CapRpcKind.List:
            {
                if (!TryReadLen(data, ref pos, data.Length - pos, out var count, out error))
                    return false;
                var items = new CapRpcValue[count];
                for (var i = 0; i < count; i++)
                {
                    if (!TryDecodeNode(data, ref pos, depth + 1, out var item, out error))
                        return false;
                    items[i] = item!;
                }
                value = (CapRpcKind)tag == CapRpcKind.Tuple
                    ? CapRpcValue.Tuple(items)
                    : CapRpcValue.List(items);
                return true;
            }

            case CapRpcKind.Record:
            {
                if (!TryReadLen(data, ref pos, data.Length - pos, out var count, out error))
                    return false;
                var fields = new KeyValuePair<string, CapRpcValue>[count];
                for (var i = 0; i < count; i++)
                {
                    if (!TryReadString(data, ref pos, out var key, out error))
                        return false;
                    if (!TryDecodeNode(data, ref pos, depth + 1, out var fval, out error))
                        return false;
                    fields[i] = new KeyValuePair<string, CapRpcValue>(key!, fval!);
                }
                value = CapRpcValue.Record(fields);
                return true;
            }

            default:
                error = "RVal1 unknown value tag";
                return false;
        }
    }

    private static bool TryReadLen(ReadOnlySpan<byte> data, ref int pos, int maxElem, out int len, out string? error)
    {
        len = 0;
        if (pos + 4 > data.Length)
        {
            error = "RVal1 truncated length";
            return false;
        }
        var raw = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        if (raw > MaxBytes || raw > (uint)Math.Max(0, maxElem))
        {
            error = "RVal1 length out of bounds";
            return false;
        }
        len = (int)raw;
        error = null;
        return true;
    }

    private static bool TryReadString(ReadOnlySpan<byte> data, ref int pos, out string? s, out string? error)
    {
        s = null;
        if (!TryReadLen(data, ref pos, data.Length - pos, out var len, out error))
            return false;
        if (len > data.Length - pos)
        {
            error = "RVal1 truncated string";
            return false;
        }
        s = len == 0 ? string.Empty : Encoding.UTF8.GetString(data.Slice(pos, len));
        pos += len;
        return true;
    }

    private static void WriteU16LE(MemoryStream ms, ushort v)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, v);
        ms.Write(buf);
    }

    private static void WriteU32LE(MemoryStream ms, uint v)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
        ms.Write(buf);
    }

    private static void WriteI64LE(MemoryStream ms, long v)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, v);
        ms.Write(buf);
    }

    private static void WriteString(MemoryStream ms, string s)
    {
        var bytes = string.IsNullOrEmpty(s) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(s);
        if (bytes.Length > MaxBytes)
            throw new InvalidOperationException("RVal1 string exceeds max size.");
        WriteU32LE(ms, (uint)bytes.Length);
        if (bytes.Length > 0)
            ms.Write(bytes, 0, bytes.Length);
    }
}
