using System.Buffers.Binary;
using System.Text;

namespace Kolonka.Core.Protocol;

public readonly record struct PlistUid(ulong Value);

/// <summary>
/// Minimal binary property list ("bplist00") reader/writer. Maps to: null, bool, long, double, string,
/// byte[], DateTime (UTC), List&lt;object?&gt;, Dictionary&lt;string, object?&gt;. UID objects read as <see cref="PlistUid"/>.
/// </summary>
public static class Plist
{
    static readonly DateTime Epoch = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Upper bound of objects materialised from one document (guards against reference-sharing "billion laughs" documents).</summary>
    const int MaxObjects = 100_000;

    /// <summary>Parses a binary plist. Hostile input only ever produces <see cref="FormatException"/> (never OOM, IndexOutOfRange or a stack overflow).</summary>
    public static object? Parse(ReadOnlySpan<byte> d)
    {
        try { return ParseCore(d); }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or InvalidCastException)
        { throw new FormatException("Malformed plist: " + ex.Message, ex); }
    }

    static object? ParseCore(ReadOnlySpan<byte> d)
    {
        if (d.Length < 40 || !d[..8].SequenceEqual("bplist00"u8)) throw new FormatException("Not a binary plist");
        var t = d[^32..];
        int offSize = t[6], refSize = t[7];
        ulong rawCount = BinaryPrimitives.ReadUInt64BigEndian(t[8..]);
        ulong rawTop = BinaryPrimitives.ReadUInt64BigEndian(t[16..]);
        ulong rawTableOff = BinaryPrimitives.ReadUInt64BigEndian(t[24..]);
        if (offSize is < 1 or > 8 || refSize is < 1 or > 8) throw new FormatException("Bad plist trailer");
        // Every object needs at least one byte, so the count cannot exceed the document size; that also rules out overflow below.
        if (rawCount == 0 || rawCount > (ulong)d.Length || rawTop >= rawCount || rawTableOff > (ulong)d.Length) throw new FormatException("Bad plist offset table");
        long count = (long)rawCount, top = (long)rawTop, tableOff = (long)rawTableOff;
        if (tableOff + count * offSize > d.Length - 32) throw new FormatException("Bad plist offset table");
        var offsets = new long[count];
        for (int i = 0; i < count; i++) offsets[i] = (long)ReadUInt(d.Slice((int)(tableOff + i * offSize), offSize));
        var data = d.ToArray();
        int depth = 0, objects = 0;

        object? Read(long idx)
        {
            if (idx < 0 || idx >= count) throw new FormatException("Bad plist ref");
            if (++depth > 64) throw new FormatException("Plist too deep");
            if (++objects > MaxObjects) throw new FormatException("Plist has too many objects");
            try
            {
                var s = new ReadOnlySpan<byte>(data);
                if (offsets[idx] < 8 || offsets[idx] >= data.Length - 32) throw new FormatException("Bad plist object offset");
                int p = (int)offsets[idx];
                byte m = s[p++];
                int hi = m >> 4, lo = m & 0xF;
                switch (hi)
                {
                    case 0x0: return lo switch { 0x8 => false, 0x9 => true, _ => null };
                    case 0x1: return (long)ReadUInt(s.Slice(p, 1 << lo));
                    case 0x2:
                        return lo == 2 ? (double)BinaryPrimitives.ReadSingleBigEndian(s[p..])
                                       : BinaryPrimitives.ReadDoubleBigEndian(s[p..]);
                    case 0x3: return Epoch.AddSeconds(BinaryPrimitives.ReadDoubleBigEndian(s[p..]));
                    case 0x8: return new PlistUid(ReadUInt(s.Slice(p, lo + 1)));
                }
                int n = lo;
                if (lo == 0xF)
                {
                    byte im = s[p++];
                    int w = 1 << (im & 0xF);
                    ulong big = ReadUInt(s.Slice(p, w));
                    if (w > 8 || big > (ulong)data.Length) throw new FormatException("Bad plist length");
                    n = (int)big;
                    p += w;
                }
                if (n > data.Length) throw new FormatException("Bad plist length"); // nothing can hold more elements/bytes than the document has
                switch (hi)
                {
                    case 0x4: return s.Slice(p, n).ToArray();
                    case 0x5: return Encoding.ASCII.GetString(s.Slice(p, n));
                    case 0x6: return Encoding.BigEndianUnicode.GetString(s.Slice(p, n * 2));
                    case 0xA:
                    {
                        var l = new List<object?>(n);
                        for (int i = 0; i < n; i++) l.Add(Read((long)ReadUInt(s.Slice(p + i * refSize, refSize))));
                        return l;
                    }
                    case 0xD:
                    {
                        var dict = new Dictionary<string, object?>(n);
                        for (int i = 0; i < n; i++)
                        {
                            var k = Read((long)ReadUInt(s.Slice(p + i * refSize, refSize))) as string
                                    ?? throw new FormatException("Non-string plist key");
                            dict[k] = Read((long)ReadUInt(s.Slice(p + (n + i) * refSize, refSize)));
                        }
                        return dict;
                    }
                }
                throw new FormatException($"Unsupported plist marker 0x{m:X2}");
            }
            finally { depth--; }
        }
        return Read(top);
    }

    static ulong ReadUInt(ReadOnlySpan<byte> b)
    {
        ulong v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    public static byte[] Write(object? root)
    {
        var body = new MemoryStream();
        body.Write("bplist00"u8);
        var offsets = new List<long>();
        int total = CountNodes(root);
        int refSize = total < 256 ? 1 : total < 65536 ? 2 : 4;
        int next = 0;

        void WriteRef(int r) { for (int i = refSize - 1; i >= 0; i--) body.WriteByte((byte)(r >> (8 * i))); }
        void WriteInt(long v)
        {
            Span<byte> s = stackalloc byte[8];
            if (v is >= 0 and <= 0xFF) { body.WriteByte(0x10); body.WriteByte((byte)v); }
            else if (v is >= 0 and <= 0xFFFF) { body.WriteByte(0x11); BinaryPrimitives.WriteUInt16BigEndian(s, (ushort)v); body.Write(s[..2]); }
            else if (v is >= 0 and <= 0xFFFFFFFF) { body.WriteByte(0x12); BinaryPrimitives.WriteUInt32BigEndian(s, (uint)v); body.Write(s[..4]); }
            else { body.WriteByte(0x13); BinaryPrimitives.WriteInt64BigEndian(s, v); body.Write(s); }
        }
        void WriteHeader(int hi, int n)
        {
            if (n < 15) body.WriteByte((byte)(hi << 4 | n));
            else { body.WriteByte((byte)(hi << 4 | 0xF)); WriteInt(n); }
        }
        void Emit(object? o)
        {
            int myIdx = next++;
            offsets.Add(body.Position);
            switch (o)
            {
                case null: body.WriteByte(0x00); break;
                case bool b: body.WriteByte(b ? (byte)0x09 : (byte)0x08); break;
                case int or long or short or byte or uint: WriteInt(Convert.ToInt64(o)); break;
                case double or float:
                {
                    Span<byte> s = stackalloc byte[8];
                    BinaryPrimitives.WriteDoubleBigEndian(s, Convert.ToDouble(o));
                    body.WriteByte(0x23); body.Write(s);
                    break;
                }
                case string str:
                    if (str.All(c => c < 128)) { WriteHeader(0x5, str.Length); body.Write(Encoding.ASCII.GetBytes(str)); }
                    else { WriteHeader(0x6, str.Length); body.Write(Encoding.BigEndianUnicode.GetBytes(str)); }
                    break;
                case byte[] ba: WriteHeader(0x4, ba.Length); body.Write(ba); break;
                case IList<object?> l:
                {
                    WriteHeader(0xA, l.Count);
                    int idx = myIdx + 1;
                    foreach (var e in l) { WriteRef(idx); idx += CountNodes(e); }
                    foreach (var e in l) Emit(e);
                    break;
                }
                case IDictionary<string, object?> dd:
                {
                    WriteHeader(0xD, dd.Count);
                    int idx = myIdx + 1;
                    foreach (var _ in dd.Keys) WriteRef(idx++);
                    foreach (var v in dd.Values) { WriteRef(idx); idx += CountNodes(v); }
                    foreach (var k in dd.Keys) Emit(k);
                    foreach (var v in dd.Values) Emit(v);
                    break;
                }
                default: throw new NotSupportedException($"Cannot write {o.GetType()} to plist");
            }
        }
        Emit(root);

        long tableOff = body.Position;
        int offSize = tableOff < 256 ? 1 : tableOff < 65536 ? 2 : 4;
        foreach (var o in offsets) for (int i = offSize - 1; i >= 0; i--) body.WriteByte((byte)(o >> (8 * i)));
        Span<byte> tr = stackalloc byte[32];
        tr.Clear();
        tr[6] = (byte)offSize; tr[7] = (byte)refSize;
        BinaryPrimitives.WriteUInt64BigEndian(tr[8..], (ulong)total);
        BinaryPrimitives.WriteUInt64BigEndian(tr[16..], 0);
        BinaryPrimitives.WriteUInt64BigEndian(tr[24..], (ulong)tableOff);
        body.Write(tr);
        return body.ToArray();
    }

    static int CountNodes(object? o) => o switch
    {
        IList<object?> l => 1 + l.Sum(CountNodes),
        IDictionary<string, object?> d => 1 + d.Count + d.Values.Sum(CountNodes),
        _ => 1
    };

    /// <summary>Human readable dump for logging (byte arrays shown by length only).</summary>
    public static string Dump(object? o, int indent = 0)
    {
        var pad = new string(' ', indent);
        switch (o)
        {
            case Dictionary<string, object?> d:
                return string.Concat(d.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv =>
                    kv.Value is Dictionary<string, object?> or List<object?>
                        ? $"{pad}{kv.Key}:\n{Dump(kv.Value, indent + 2)}"
                        : $"{pad}{kv.Key}: {Dump(kv.Value)}\n"));
            case List<object?> l:
                return string.Concat(l.Select(e => e is Dictionary<string, object?> or List<object?>
                    ? $"{pad}-\n{Dump(e, indent + 2)}" : $"{pad}- {Dump(e)}\n"));
            case byte[] b: return $"<{b.Length} bytes>";
            case null: return "null";
            default: return o.ToString() ?? "";
        }
    }
}
