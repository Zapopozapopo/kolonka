using System.Net;
using System.Net.Sockets;
using System.Text;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Video;
using Xunit;

namespace Kolonka.Tests;

public class AvSyncServerTests
{
    private static async Task<string> Raw(int port, string request)
    {
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes(request));
        var ms = new MemoryStream(); await s.CopyToAsync(ms);
        return Encoding.ASCII.GetString(ms.ToArray());
    }
    private static string Get(int port, string path = "/av-sync", string? host = null) =>
        $"GET {path} HTTP/1.1\r\nHost: {host ?? $"127.0.0.1:{port}"}\r\n\r\n";

    [Fact]
    public async Task NotListeningUntilStreaming_ThenServesJson_ThenClosesAgain()
    {
        using var srv = new AvSyncServer(0);
        Assert.False(srv.IsListening); Assert.Equal(0, srv.Port);
        srv.Update(true, 843.4);
        Assert.True(srv.IsListening);
        int port = srv.Port; Assert.True(port > 0);
        var r = await Raw(port, Get(port));
        Assert.StartsWith("HTTP/1.1 200", r);
        Assert.EndsWith("{\"streaming\":true,\"delayMs\":843}", r);
        Assert.DoesNotContain("Access-Control", r, StringComparison.OrdinalIgnoreCase);
        srv.Update(false, 843);
        Assert.False(srv.IsListening);
        await Assert.ThrowsAnyAsync<SocketException>(() => Raw(port, Get(port)));
    }

    [Fact]
    public void BoundToLoopbackOnly()
    {
        using var srv = new AvSyncServer(0);
        srv.Update(true, 100);
        Assert.Equal(IPAddress.Loopback, srv.BoundAddress);
    }

    [Theory]
    [InlineData("evil.example:{p}", 403)]           // DNS rebinding
    [InlineData("127.0.0.1", 403)]                  // wrong/missing port
    [InlineData("localhost:{p}", 200)]
    public async Task HostHeaderIsChecked(string host, int code)
    {
        using var srv = new AvSyncServer(0); srv.Update(true, 100);
        int p = srv.Port;
        var r = await Raw(p, Get(p, host: host.Replace("{p}", p.ToString())));
        Assert.StartsWith($"HTTP/1.1 {code}", r);
    }

    [Fact]
    public async Task OnlyGetOnAvSync_NoOtherPathsOrMethods()
    {
        using var srv = new AvSyncServer(0); srv.Update(true, 100);
        int p = srv.Port;
        Assert.StartsWith("HTTP/1.1 404", await Raw(p, Get(p, "/")));
        Assert.StartsWith("HTTP/1.1 404", await Raw(p, Get(p, "/av-sync/x")));
        Assert.StartsWith("HTTP/1.1 200", await Raw(p, Get(p, "/av-sync?x=1")));
        Assert.StartsWith("HTTP/1.1 405", await Raw(p, $"POST /av-sync HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nContent-Length: 0\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 400", await Raw(p, "garbage\r\n\r\n"));
        var h = await Raw(p, $"HEAD /av-sync HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", h); Assert.DoesNotContain("streaming", h);
    }

    [Fact]
    public void DelayIsClampedAndTracksUpdates()
    {
        using var srv = new AvSyncServer(0);
        string Ask() => srv.Respond("GET /av-sync HTTP/1.1\r\nHost: 127.0.0.1:5\r\n\r\n", 5);
        srv.Update(true, 99999);
        Assert.EndsWith("\"delayMs\":10000}", Ask());
        srv.Update(true, double.NaN);
        Assert.EndsWith("\"delayMs\":0}", Ask());
        srv.Update(true, LatencyBudget.TotalDelayMs(0.75, 10));
        Assert.EndsWith("\"delayMs\":853}", Ask());
    }

    [Fact]
    public void PortInUse_DoesNotThrow_AndLogsOnce()
    {
        var logs = new List<string>();
        using var blocker = new TcpListener(IPAddress.Loopback, 0); blocker.Start();
        int port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        using var srv = new AvSyncServer(port, logs.Add);
        srv.Update(true, 1); srv.Update(true, 2);
        Assert.False(srv.IsListening); Assert.Single(logs);
    }
}

public class AvSyncUiTests
{
    [Fact]
    public void Locator_PrefersShipped_ThenParents_ThenNull()
    {
        var shipped = Path.Combine("C:", "app", "browser-extension", "extension");
        Assert.Equal(shipped, Kolonka.AppCore.Services.ExtensionLocator.Find(Path.Combine("C:", "app"), d => d == shipped));
        var dev = Path.Combine("C:", "repo", "browser-extension", "extension");
        Assert.Equal(dev, Kolonka.AppCore.Services.ExtensionLocator.Find(Path.Combine("C:", "repo", "src", "App", "bin"), d => d == dev));
        Assert.Null(Kolonka.AppCore.Services.ExtensionLocator.Find(Path.Combine("C:", "x"), _ => false));
    }

    [Fact]
    public void Server_RaisesStateChanged_AndReportsBindError()
    {
        var n = 0;
        using var blocker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); blocker.Start();
        using var srv = new AvSyncServer(((System.Net.IPEndPoint)blocker.LocalEndpoint).Port);
        srv.StateChanged += () => n++;
        srv.Update(true, 1);
        Assert.NotNull(srv.LastError); Assert.Equal(1, n);
        srv.Update(false, 0); Assert.Equal(2, n);
    }
}
