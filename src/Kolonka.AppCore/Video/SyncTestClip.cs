using System.Text;

namespace Kolonka.AppCore.Video;

/// <summary>
/// Generates an uncompressed AVI (160x90, 25 fps, 44.1 kHz mono 16-bit) in which a white flash and a 1 kHz beep start together at the top of
/// every second. Produced entirely by this code (no third-party media). Playing it through the app shows how far sound lags the picture.
/// </summary>
public static class SyncTestClip
{
    const int W = 160, H = 90, Fps = 25, Rate = 44100, Seconds = 8, SamplesPerFrame = Rate / Fps;

    public static void Write(string path)
    {
        using var f = File.Create(path);
        Write(f);
    }

    public static void Write(Stream output)
    {
        int frames = Fps * Seconds, frameBytes = W * 3 * H, audioBytes = SamplesPerFrame * 2;
        var movi = new MemoryStream();
        var idx = new List<(string Id, int Offset, int Size)>();
        var black = new byte[frameBytes];
        var white = new byte[frameBytes]; Array.Fill(white, (byte)255);
        for (int n = 0; n < frames; n++)
        {
            bool top = n % Fps == 0;
            bool flash = n % Fps < 2;      // 80 ms flash
            Chunk(movi, idx, "00db", flash ? white : black);
            var a = new byte[audioBytes];
            for (int s = 0; s < SamplesPerFrame; s++)
            {
                int t = (n % Fps) * SamplesPerFrame + s; // sample index inside the current second
                if (t < Rate * 60 / 1000) // 60 ms beep starting exactly at the flash
                {
                    short v = (short)(Math.Sin(2 * Math.PI * 1000 * t / Rate) * 0.5 * short.MaxValue);
                    a[s * 2] = (byte)(v & 0xFF); a[s * 2 + 1] = (byte)((v >> 8) & 0xFF);
                }
            }
            _ = top;
            Chunk(movi, idx, "01wb", a);
        }

        var hdrl = new MemoryStream();
        var avih = new MemoryStream();
        U32(avih, 1_000_000 / Fps); U32(avih, (uint)(frameBytes * Fps + Rate * 2)); U32(avih, 0); U32(avih, 0x10);
        U32(avih, (uint)frames); U32(avih, 0); U32(avih, 2); U32(avih, (uint)(frameBytes + audioBytes)); U32(avih, W); U32(avih, H);
        for (int i = 0; i < 4; i++) U32(avih, 0);
        Sub(hdrl, "avih", avih.ToArray());

        var vstrl = new MemoryStream();
        var vh = new MemoryStream();
        Str(vh, "vids"); Str(vh, "DIB "); U32(vh, 0); U32(vh, 0); U32(vh, 0); U32(vh, 1); U32(vh, Fps); U32(vh, 0); U32(vh, (uint)frames);
        U32(vh, (uint)frameBytes); U32(vh, uint.MaxValue); U32(vh, 0); U32(vh, 0); U32(vh, (uint)(W | (H << 16)));
        Sub(vstrl, "strh", vh.ToArray());
        var vf = new MemoryStream();
        U32(vf, 40); U32(vf, W); U32(vf, H); U16(vf, 1); U16(vf, 24); U32(vf, 0); U32(vf, (uint)frameBytes); U32(vf, 0); U32(vf, 0); U32(vf, 0); U32(vf, 0);
        Sub(vstrl, "strf", vf.ToArray());
        List(hdrl, "strl", vstrl.ToArray());

        var astrl = new MemoryStream();
        var ah = new MemoryStream();
        Str(ah, "auds"); U32(ah, 0); U32(ah, 0); U32(ah, 0); U32(ah, 0); U32(ah, 1); U32(ah, Rate); U32(ah, 0); U32(ah, (uint)(frames * SamplesPerFrame));
        U32(ah, (uint)audioBytes); U32(ah, uint.MaxValue); U32(ah, 2); U32(ah, 0); U32(ah, 0);
        Sub(astrl, "strh", ah.ToArray());
        var af = new MemoryStream();
        U16(af, 1); U16(af, 1); U32(af, Rate); U32(af, Rate * 2); U16(af, 2); U16(af, 16);
        Sub(astrl, "strf", af.ToArray());
        List(hdrl, "strl", astrl.ToArray());

        var body = new MemoryStream();
        Str(body, "AVI ");
        List(body, "hdrl", hdrl.ToArray());
        List(body, "movi", movi.ToArray());
        var index = new MemoryStream();
        foreach (var (id, off, size) in idx) { Str(index, id); U32(index, 0x10); U32(index, (uint)off); U32(index, (uint)size); }
        Sub(body, "idx1", index.ToArray());

        Str(output, "RIFF"); U32(output, (uint)body.Length);
        body.WriteTo(output);
    }

    // idx1 offsets are relative to the 'movi' fourcc: 4 (the fourcc itself) + position inside the movi payload.
    static void Chunk(MemoryStream movi, List<(string, int, int)> idx, string id, byte[] data)
    {
        idx.Add((id, 4 + (int)movi.Length, data.Length));
        Str(movi, id); U32(movi, (uint)data.Length); movi.Write(data);
        if ((data.Length & 1) != 0) movi.WriteByte(0);
    }

    static void Sub(Stream s, string id, byte[] data)
    {
        Str(s, id); U32(s, (uint)data.Length); s.Write(data);
        if ((data.Length & 1) != 0) s.WriteByte(0);
    }

    static void List(Stream s, string type, byte[] data)
    {
        Str(s, "LIST"); U32(s, (uint)(data.Length + 4)); Str(s, type); s.Write(data);
    }

    static void Str(Stream s, string v) => s.Write(Encoding.ASCII.GetBytes(v));
    static void U32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
    static void U16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }
}
