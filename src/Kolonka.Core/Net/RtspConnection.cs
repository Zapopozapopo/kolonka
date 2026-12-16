using System.Net.Sockets;
using System.Text;

namespace Kolonka.Core.Net;

public sealed record RtspResponse(string Protocol, int Status, string Reason, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public bool IsOk => Status is >= 200 and < 300;
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

public sealed class RtspException(string message, RtspResponse? response = null) : Exception(message)
{
    public RtspResponse? Response { get; } = response;
}

/// <summary>
/// RTSP/1.0 request/response client over TCP (AirPlay 2 control channel, port 7000). Requests are sent one at a time.
/// The underlying stream can be replaced (see <see cref="EnableEncryption"/>) once pairing yields keys.
/// </summary>
public sealed class RtspConnection : IDisposable
{
    /// <summary>Largest response body accepted from a receiver (real ones are a few KB); stops a hostile Content-Length from allocating gigabytes.</summary>
    public const int MaxBodyBytes = 4 * 1024 * 1024;
    readonly TcpClient _tcp;
    Stream _stream;
    int _cseq;
    readonly SemaphoreSlim _lock = new(1, 1);
    public Action<string>? Log { get; set; }

    public string UserAgent { get; set; } = "AirPlay/690.7.1";
    public string ClientInstance { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
    public string DacpId { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
    public uint ActiveRemote { get; } = BitConverter.ToUInt32(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
    public bool IsEncrypted { get; private set; }

    RtspConnection(TcpClient tcp) { _tcp = tcp; _stream = tcp.GetStream(); }

    public System.Net.IPEndPoint? LocalEndPoint => _tcp.Client.LocalEndPoint as System.Net.IPEndPoint;
    public System.Net.IPEndPoint? RemoteEndPoint => _tcp.Client.RemoteEndPoint as System.Net.IPEndPoint;

    public static async Task<RtspConnection> ConnectAsync(System.Net.IPAddress address, int port, CancellationToken ct = default)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            await tcp.ConnectAsync(address, port, cts.Token).ConfigureAwait(false);
        }
        catch { tcp.Dispose(); throw; }
        return new RtspConnection(tcp);
    }

    /// <summary>Wrap the stream in the HAP ChaCha20-Poly1305 framing; all later traffic is encrypted.</summary>
    public void EnableEncryption(byte[] writeKey, byte[] readKey)
    {
        _stream = new Pairing.HapEncryptedStream(_stream, writeKey, readKey);
        IsEncrypted = true;
    }

    public async Task<RtspResponse> SendAsync(string method, string uri, byte[]? body = null, string? contentType = null,
        IDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int cseq = ++_cseq;
            var sb = new StringBuilder();
            sb.Append($"{method} {uri} RTSP/1.0\r\n");
            sb.Append($"CSeq: {cseq}\r\n");
            sb.Append($"User-Agent: {UserAgent}\r\n");
            sb.Append($"DACP-ID: {DacpId}\r\n");
            sb.Append($"Active-Remote: {ActiveRemote}\r\n");
            sb.Append($"Client-Instance: {ClientInstance}\r\n");
            if (headers != null) foreach (var kv in headers) sb.Append($"{kv.Key}: {kv.Value}\r\n");
            if (body != null)
            {
                if (contentType != null) sb.Append($"Content-Type: {contentType}\r\n");
                sb.Append($"Content-Length: {body.Length}\r\n");
            }
            sb.Append("\r\n");
            var head = Encoding.ASCII.GetBytes(sb.ToString());
            var all = new byte[head.Length + (body?.Length ?? 0)];
            head.CopyTo(all, 0);
            body?.CopyTo(all, head.Length);
            Log?.Invoke($"> {method} {uri} (cseq {cseq}, {body?.Length ?? 0} body bytes{(IsEncrypted ? ", encrypted" : "")})");
            await _stream.WriteAsync(all, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
            var resp = await ReadResponseAsync(ct).ConfigureAwait(false);
            Log?.Invoke($"< {resp.Protocol} {resp.Status} {resp.Reason} ({resp.Body.Length} body bytes)");
            return resp;
        }
        finally { _lock.Release(); }
    }

    async Task<RtspResponse> ReadResponseAsync(CancellationToken ct)
    {
        var headBytes = new List<byte>();
        var one = new byte[1];
        // Read byte-wise until CRLFCRLF; frames are small and the stream may be a decrypting wrapper.
        while (true)
        {
            int r = await ReadWithTimeout(one, ct).ConfigureAwait(false);
            if (r == 0) throw new IOException("Connection closed by receiver");
            headBytes.Add(one[0]);
            int n = headBytes.Count;
            if (n >= 4 && headBytes[n - 1] == '\n' && headBytes[n - 2] == '\r' && headBytes[n - 3] == '\n' && headBytes[n - 4] == '\r') break;
            if (n > 64 * 1024) throw new IOException("Response header too large");
        }
        var lines = Encoding.ASCII.GetString(headBytes.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) throw new IOException("Empty response header");
        var status = lines[0].Split(' ', 3);
        if (status.Length < 2 || !int.TryParse(status[1], out var code)) throw new IOException($"Bad status line: {lines[0]}");
        var hdr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Skip(1))
        {
            int i = l.IndexOf(':');
            if (i > 0) hdr[l[..i].Trim()] = l[(i + 1)..].Trim();
        }
        int len = hdr.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var cln) ? cln : 0;
        if (len < 0 || len > MaxBodyBytes) throw new IOException($"Response body size {len} out of range");
        var body = new byte[len];
        int got = 0;
        while (got < len)
        {
            int r = await ReadWithTimeout(body.AsMemory(got), ct).ConfigureAwait(false);
            if (r == 0) throw new IOException("Connection closed mid-body");
            got += r;
        }
        return new RtspResponse(status[0], code, status.Length > 2 ? status[2] : "", hdr, body);
    }

    Task<int> ReadWithTimeout(byte[] buf, CancellationToken ct) => ReadWithTimeout(buf.AsMemory(), ct);

    async Task<int> ReadWithTimeout(Memory<byte> buf, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        return await _stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { _stream.Dispose(); } catch { }
        _tcp.Dispose();
        _lock.Dispose();
    }
}
