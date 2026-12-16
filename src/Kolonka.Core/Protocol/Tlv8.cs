namespace Kolonka.Core.Protocol;

/// <summary>HAP TLV8 tag numbers.</summary>
public static class TlvType
{
    public const byte Method = 0x00, Identifier = 0x01, Salt = 0x02, PublicKey = 0x03, Proof = 0x04,
        EncryptedData = 0x05, State = 0x06, Error = 0x07, RetryDelay = 0x08, Certificate = 0x09,
        Signature = 0x0A, Permissions = 0x0B, FragmentData = 0x0C, FragmentLast = 0x0D, Flags = 0x13;
}

/// <summary>TLV8 (HomeKit Accessory Protocol): 1-byte type, 1-byte length, value. Values over 255 bytes are split into consecutive fragments of the same type.</summary>
public static class Tlv8
{
    public static byte[] Encode(IEnumerable<KeyValuePair<byte, byte[]>> items)
    {
        using var ms = new MemoryStream();
        byte? prev = null;
        foreach (var (type, value) in items)
        {
            // Two adjacent items of the same type would merge on decode; HAP inserts a zero-length separator.
            if (prev == type) { ms.WriteByte(0xFF); ms.WriteByte(0); }
            int off = 0;
            do
            {
                int n = Math.Min(255, value.Length - off);
                ms.WriteByte(type); ms.WriteByte((byte)n); ms.Write(value, off, n);
                off += n;
            } while (off < value.Length);
            prev = type;
        }
        return ms.ToArray();
    }

    public static byte[] Encode(params (byte Type, byte[] Value)[] items) =>
        Encode(items.Select(i => new KeyValuePair<byte, byte[]>(i.Type, i.Value)));

    /// <summary>Decode to a list (order preserved, consecutive fragments of one type are concatenated).</summary>
    public static List<KeyValuePair<byte, byte[]>> DecodeList(ReadOnlySpan<byte> data)
    {
        var result = new List<KeyValuePair<byte, byte[]>>();
        int i = 0;
        byte? curType = null;
        var cur = new List<byte>();
        while (i < data.Length)
        {
            if (i + 2 > data.Length) throw new FormatException("Truncated TLV8");
            byte type = data[i], len = data[i + 1];
            i += 2;
            if (i + len > data.Length) throw new FormatException("Truncated TLV8 value");
            if (curType != null && type != curType)
            {
                result.Add(new(curType.Value, cur.ToArray()));
                cur.Clear();
            }
            curType = type;
            cur.AddRange(data.Slice(i, len).ToArray());
            i += len;
            if (len < 255)
            {
                result.Add(new(type, cur.ToArray()));
                cur.Clear();
                curType = null;
            }
        }
        if (curType != null) result.Add(new(curType.Value, cur.ToArray()));
        return result;
    }

    public static Dictionary<byte, byte[]> Decode(ReadOnlySpan<byte> data)
    {
        var d = new Dictionary<byte, byte[]>();
        foreach (var (k, v) in DecodeList(data)) if (k != 0xFF) d[k] = v;
        return d;
    }
}
