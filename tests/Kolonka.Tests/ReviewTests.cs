using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Kolonka.Core.Discovery;
using Kolonka.Core.Net;
using Kolonka.Core.Pairing;
using Kolonka.Core.Protocol;
using Kolonka.Core.Streaming;
using Xunit;

namespace Kolonka.Tests;

/// <summary>Regression tests for the findings of the Phase 7.5 code review (docs/CODE-REVIEW.md).</summary>
public class ReviewTests
{
    // ---- plist: hostile documents must give FormatException, never OOM / IndexOutOfRange / hang ----

    static byte[] Doc(byte[] body, int offSize, int refSize, ulong count, ulong top, ulong tableOff)
    {
        var d = new byte[8 + body.Length + 32];
        "bplist00"u8.CopyTo(d);
        body.CopyTo(d, 8);
        var t = d.AsSpan(d.Length - 32);
        t[6] = (byte)offSize; t[7] = (byte)refSize;
        BinaryPrimitives.WriteUInt64BigEndian(t[8..], count);
        BinaryPrimitives.WriteUInt64BigEndian(t[16..], top);
        BinaryPrimitives.WriteUInt64BigEndian(t[24..], tableOff);
        return d;
    }

    [Fact]
    public void Plist_HugeObjectCount_IsRejected()
    {
        // offSize 0 made count * offSize == 0 and the parser tried to allocate a long[count] with count near 2^63.
        var doc = Doc(new byte[] { 0x08 }, 0, 1, long.MaxValue, 0, 9);
        Assert.Throws<FormatException>(() => Plist.Parse(doc));
        var doc2 = Doc(new byte[] { 0x08 }, 8, 1, ulong.MaxValue / 4, 0, 9);
        Assert.Throws<FormatException>(() => Plist.Parse(doc2));
    }

    [Fact]
    public void Plist_HugeArrayLength_IsRejectedWithoutAllocating()
    {
        // array marker 0xAF with an 8-byte length of 0x7FFFFFFF: previously new List<object>(2^31-1).
        var body = new byte[] { 0xAF, 0x13, 0x00, 0x00, 0x00, 0x00, 0x7F, 0xFF, 0xFF, 0xFF, 0x00 };
        var doc = Doc(body, 1, 1, 1, 0, (ulong)(8 + body.Length));
        doc[8 + body.Length] = 8; // offset table: object 0 at offset 8
        Assert.Throws<FormatException>(() => Plist.Parse(doc));
    }

    [Fact]
    public void Plist_SharedReferenceBomb_IsBounded()
    {
        // 20 arrays, each holding 10 references to the next one: 10^20 logical elements in a few hundred bytes.
        const int levels = 20;
        var body = new List<byte>();
        var offsets = new List<byte>();
        for (int i = 0; i < levels; i++)
        {
            offsets.Add((byte)(8 + body.Count));
            body.Add(0xA0 | 10);
            for (int k = 0; k < 10; k++) body.Add((byte)(i + 1 < levels ? i + 1 : 0));
        }
        int tableOff = 8 + body.Count;
        body.AddRange(offsets);
        var doc = Doc(body.ToArray(), 1, 1, levels, 0, (ulong)tableOff);
        Assert.Throws<FormatException>(() => Plist.Parse(doc)); // depth limit or object budget, but promptly
    }

    [Fact]
    public void Plist_BadOffsetsAndTruncation_OnlyFormatException()
    {
        var rnd = new Random(1234);
        var good = Plist.Write(new Dictionary<string, object?> { ["a"] = 1L, ["b"] = new List<object?> { "x", new byte[] { 1, 2 } }, ["c"] = true });
        for (int i = 0; i < 2000; i++)
        {
            var bad = (byte[])good.Clone();
            for (int k = 0; k < 3; k++) bad[rnd.Next(bad.Length)] = (byte)rnd.Next(256);
            try { Plist.Parse(bad); } catch (FormatException) { }
        }
    }

    // ---- HAP encrypted stream ----

    [Fact]
    public async Task EncryptedStream_AsyncRoundTrip_AndZeroLengthFrameIsNotEof()
    {
        var k1 = Enumerable.Repeat((byte)1, 32).ToArray();
        var k2 = Enumerable.Repeat((byte)2, 32).ToArray();
        var wire = new MemoryStream();
        // a zero-length frame, then a real one
        var aad = new byte[2];
        var empty = HapCrypto.Seal(k1, HapCrypto.CounterNonce(0), Array.Empty<byte>(), aad);
        wire.Write(aad); wire.Write(empty);
        var w = new HapEncryptedStream(wire, k1, k2);
        // continue the writer's counter by hand: nonce 1 for the next frame
        var payload = Encoding.ASCII.GetBytes("hello");
        var a2 = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(a2, (ushort)payload.Length);
        wire.Write(a2); wire.Write(HapCrypto.Seal(k1, HapCrypto.CounterNonce(1), payload, a2));
        wire.Position = 0;

        var rd = new HapEncryptedStream(wire, k2, k1);
        var buf = new byte[16];
        int n = await rd.ReadAsync(buf.AsMemory());
        Assert.Equal(5, n);
        Assert.Equal("hello", Encoding.ASCII.GetString(buf, 0, n));

        // and the writer side works through the async API too
        var sink = new MemoryStream();
        await new HapEncryptedStream(sink, k1, k2).WriteAsync(new byte[3000]);
        Assert.Equal(3 * (2 + 16) + 3000, sink.Length); // 1024 + 1024 + 952
    }

    [Fact]
    public async Task EncryptedStream_ReadAsync_HonoursCancellation()
    {
        // The Stream base class ran the blocking Read on the thread pool and ignored the token, so the 15 s control-channel read timeout
        // (and the 6 s feedback timeout built on it) never fired for an encrypted connection to a silent receiver.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await listener.AcceptTcpClientAsync(); // accepted but never writes
            var key = new byte[32];
            using var s = new HapEncryptedStream(client.GetStream(), key, key);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await s.ReadAsync(new byte[8], cts.Token));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took {sw.Elapsed}");
        }
        finally { listener.Stop(); }
    }

    // ---- RTSP response limits ----

    static async Task<RtspResponse?> SendTo(string rawResponse)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var srv = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var ns = c.GetStream();
            var buf = new byte[4096];
            await ns.ReadAsync(buf);
            await ns.WriteAsync(Encoding.ASCII.GetBytes(rawResponse));
            await Task.Delay(300);
        });
        try
        {
            using var conn = await RtspConnection.ConnectAsync(IPAddress.Loopback, port);
            return await conn.SendAsync("GET", "/info");
        }
        finally { listener.Stop(); await srv; }
    }

    [Theory]
    [InlineData("RTSP/1.0 200 OK\r\nContent-Length: 2000000000\r\n\r\n")]
    [InlineData("RTSP/1.0 200 OK\r\nContent-Length: -5\r\n\r\n")]
    [InlineData("\r\n\r\n")]
    public async Task Rtsp_HostileResponse_GivesIOException(string raw)
    {
        await Assert.ThrowsAsync<IOException>(async () => await SendTo(raw));
    }

    [Fact]
    public async Task Rtsp_NormalResponse_Parses()
    {
        var r = await SendTo("RTSP/1.0 200 OK\r\nContent-Length: 3\r\nCSeq: 1\r\n\r\nabc");
        Assert.Equal(200, r!.Status);
        Assert.Equal("abc", Encoding.ASCII.GetString(r.Body));
    }

    // ---- StreamGroup ----

    [Fact]
    public async Task Group_AddDeviceCancelled_LeavesNoGhostMember()
    {
        var group = new StreamGroup(new StreamGroupOptions
        {
            LinkFactory = (d, o, log, ct) => throw new IOException("unreachable"),
        });
        var dev = AirPlayDevice.FromTxt("Test", null, 7000, new[] { IPAddress.Loopback }, new Dictionary<string, string>());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => group.AddDeviceAsync(dev, ct: cts.Token));
        Assert.Empty(group.GetStatus());
        // adding again must not report "already in the group"
        await Assert.ThrowsAsync<IOException>(() => group.AddDeviceAsync(dev));
        Assert.Empty(group.GetStatus());
    }
}
