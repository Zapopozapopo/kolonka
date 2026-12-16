using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Kolonka.AppCore.Services;

/// <summary>
/// Tiny loopback-only HTTP endpoint for the Kolonka browser extension (docs/AV-SYNC-EXTENSION.md):
/// <c>GET /av-sync</c> -> <c>{"streaming":true,"delayMs":843}</c>.
/// It only listens while Kolonka is streaming (no open port otherwise), binds 127.0.0.1 only, answers GET/HEAD only,
/// refuses any Host header that is not 127.0.0.1/localhost on our port (DNS-rebinding guard) and sends no CORS headers,
/// so web pages cannot read it; the extension can through its host permission. Raw TcpListener on purpose: HttpListener may need URL reservations.
/// </summary>
public sealed class AvSyncServer : IDisposable
{
    public const int DefaultPort = 47321;
    public const double MaxDelayMs = 10000;

    private readonly object _gate = new();
    private readonly int _requestedPort;
    private readonly Action<string>? _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private bool _streaming, _disposed, _bindFailureLogged;
    private double _delayMs;
    private Timer? _retry;

    /// <summary>How often a failed bind is retried while streaming.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Raised (on any thread) after listening starts/stops or a bind fails.</summary>
    public event Action? StateChanged;
    /// <summary>Why listening failed last time (null when fine).</summary>
    public string? LastError { get; private set; }

    /// <param name="port">0 picks a free port (tests); see <see cref="Port"/>.</param>
    public AvSyncServer(int port = DefaultPort, Action<string>? log = null) { _requestedPort = port; _log = log; }

    /// <summary>The port currently bound, or 0 when not listening.</summary>
    public int Port { get { lock (_gate) return (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0; } }
    public bool IsListening { get { lock (_gate) return _listener != null; } }
    /// <summary>The address the listener is bound to (null when not listening). Always loopback.</summary>
    public IPAddress? BoundAddress { get { lock (_gate) return (_listener?.LocalEndpoint as IPEndPoint)?.Address; } }

    /// <summary>Tell the server what Kolonka is doing. Starts the listener when streaming begins and closes it when streaming stops.</summary>
    public void Update(bool streaming, double delayMs)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _streaming = streaming;
            _delayMs = double.IsFinite(delayMs) ? Math.Clamp(delayMs, 0, MaxDelayMs) : 0;
            if (streaming) StartLocked(); else StopLocked();
        }
        StateChanged?.Invoke();
    }

    private void StartLocked()
    {
        if (_listener != null) return;
        try
        {
            var l = new TcpListener(IPAddress.Loopback, _requestedPort) { ExclusiveAddressUse = true };
            l.Start(8);
            _listener = l; _cts = new CancellationTokenSource(); _bindFailureLogged = false; LastError = null;
            var token = _cts.Token;
            _ = Task.Run(() => AcceptLoop(l, token));
        }
        catch (Exception ex)
        {
            LastError = $"Port {_requestedPort} is in use by another program ({ex.Message}).";
            if (!_bindFailureLogged) _log?.Invoke($"av-sync: cannot listen on 127.0.0.1:{_requestedPort} ({ex.Message}); the browser extension will not get the delay");
            _bindFailureLogged = true;
            _retry ??= new Timer(_ => Retry(), null, RetryInterval, RetryInterval);
        }
    }

    private void Retry()
    {
        lock (_gate)
        {
            if (_disposed || !_streaming || _listener != null) return;
            StartLocked();
            if (_listener == null) return;
            _retry?.Dispose(); _retry = null;
        }
        StateChanged?.Invoke();
    }

    private void StopLocked()
    {
        _retry?.Dispose(); _retry = null;
        var l = _listener; var c = _cts;
        _listener = null; _cts = null;
        try { c?.Cancel(); } catch { }
        try { l?.Stop(); } catch { }
        c?.Dispose();
    }

    private async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => Handle(client, l, ct));
        }
    }

    private async Task Handle(TcpClient client, TcpListener l, CancellationToken ct)
    {
        using var _ = client;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var s = client.GetStream();
            var buf = new byte[8192]; int n = 0;
            while (n < buf.Length)
            {
                int r = await s.ReadAsync(buf.AsMemory(n), timeout.Token).ConfigureAwait(false);
                if (r <= 0) break;
                n += r;
                if (HeaderEnd(buf, n)) break;
            }
            int port = (l.LocalEndpoint as IPEndPoint)?.Port ?? 0;
            var bytes = Encoding.ASCII.GetBytes(Respond(Encoding.ASCII.GetString(buf, 0, n), port));
            await s.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            await s.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch { /* client went away / timed out */ }
    }

    private static bool HeaderEnd(byte[] b, int n)
    {
        for (int i = 3; i < n; i++) if (b[i] == '\n' && b[i - 1] == '\r' && b[i - 2] == '\n' && b[i - 3] == '\r') return true;
        return false;
    }

    /// <summary>Builds the full HTTP response for a raw request head received on <paramref name="port"/>. Public for unit tests.</summary>
    public string Respond(string requestHead, int port)
    {
        var lines = requestHead.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return Plain(400, "Bad Request");
        if (first[0] != "GET" && first[0] != "HEAD") return Plain(405, "Method Not Allowed", "Allow: GET, HEAD\r\n");
        bool head = first[0] == "HEAD";
        string? host = null;
        foreach (var l in lines.Skip(1))
        {
            int c = l.IndexOf(':');
            if (c > 0 && l[..c].Trim().Equals("Host", StringComparison.OrdinalIgnoreCase)) host = l[(c + 1)..].Trim();
        }
        if (host == null || !(host.Equals($"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase) || host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase)))
            return Plain(403, "Forbidden");
        var path = first[1]; int q = path.IndexOf('?'); if (q >= 0) path = path[..q];
        if (path != "/av-sync") return Plain(404, "Not Found");
        bool streaming; double delay;
        lock (_gate) { streaming = _streaming; delay = _delayMs; }
        if (!streaming) delay = 0;
        string body = $"{{\"streaming\":{(streaming ? "true" : "false")},\"delayMs\":{Math.Round(delay).ToString(CultureInfo.InvariantCulture)}}}";
        return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n" +
               $"Content-Length: {body.Length}\r\n\r\n" + (head ? "" : body);
    }

    private static string Plain(int code, string text, string extra = "") =>
        $"HTTP/1.1 {code} {text}\r\nContent-Type: text/plain\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}Content-Length: {text.Length}\r\n\r\n{text}";

    public void Dispose() { lock (_gate) { _disposed = true; StopLocked(); } }
}
