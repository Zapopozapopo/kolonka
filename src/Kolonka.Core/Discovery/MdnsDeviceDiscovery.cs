using System.Net;
using Makaretu.Dns;

namespace Kolonka.Core.Discovery;

/// <summary>
/// <see cref="IDeviceDiscovery"/> backed by Makaretu.Dns.Multicast (MIT). Pure managed mDNS,
/// no Apple Bonjour needed.
/// </summary>
public sealed class MdnsDeviceDiscovery : IDeviceDiscovery
{
    public const string ServiceType = "_airplay._tcp.local";
    private static readonly DomainName ServiceName = new(ServiceType);

    private sealed class Entry
    {
        public string Instance = "";
        public DateTime Expires;
        public string? Target;
        public int Port;
        public Dictionary<string, string>? Txt;
        public string? Signature;
        public AirPlayDevice? Published;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<IPAddress>> _hostAddrs = new(StringComparer.OrdinalIgnoreCase);
    private MulticastService? _mdns;
    private Timer? _timer;

    public event EventHandler<AirPlayDevice>? DeviceAdded;
    public event EventHandler<AirPlayDevice>? DeviceUpdated;
    public event EventHandler<AirPlayDevice>? DeviceRemoved;

    public IReadOnlyCollection<AirPlayDevice> Devices
    {
        get
        {
            lock (_gate)
                return _entries.Values.Where(e => e.Published != null).Select(e => e.Published!).ToList();
        }
    }

    public void Start()
    {
        MulticastService mdns;
        lock (_gate)
        {
            if (_mdns != null) return;
            mdns = new MulticastService();
            mdns.AnswerReceived += OnAnswer;
            mdns.NetworkInterfaceDiscovered += (_, _) => SafeQuery(mdns);
            try { mdns.Start(); }
            catch { mdns.AnswerReceived -= OnAnswer; try { mdns.Dispose(); } catch { } throw; } // no usable network: let the caller retry later
            _mdns = mdns;
            _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
        }
        SafeQuery(mdns);
    }

    public void Stop()
    {
        MulticastService? m;
        lock (_gate)
        {
            m = _mdns; _mdns = null;
            _timer?.Dispose(); _timer = null;
        }
        if (m != null)
        {
            m.AnswerReceived -= OnAnswer;
            m.Stop();
            m.Dispose();
        }
    }

    public async Task<IReadOnlyList<AirPlayDevice>> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var d = new MdnsDeviceDiscovery();
        d.Start();
        // Multicast queries are lossy: re-ask periodically.
        var deadline = DateTime.UtcNow + timeout;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                var ms = Math.Min(1500, Math.Max(50, (deadline - DateTime.UtcNow).TotalMilliseconds));
                await Task.Delay(TimeSpan.FromMilliseconds(ms), ct).ConfigureAwait(false);
                d.Requery();
            }
        }
        catch (OperationCanceledException) { }
        return d.Devices.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void Requery()
    {
        MulticastService? m;
        lock (_gate) m = _mdns;
        if (m != null) SafeQuery(m);
    }

    private static void SafeQuery(MulticastService m)
    {
        try { m.SendQuery(ServiceName, type: DnsType.PTR); } catch { /* interface churn */ }
    }

    private void Tick()
    {
        var removed = new List<AirPlayDevice>();
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            foreach (var e in _entries.Values.Where(e => e.Expires < now).ToList())
            {
                _entries.Remove(e.Instance);
                if (e.Published != null) removed.Add(e.Published);
            }
            // Host addresses nobody refers to any more would otherwise accumulate for as long as the app runs.
            var used = _entries.Values.Select(x => x.Target).Where(x => x != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var h in _hostAddrs.Keys.Where(h => !used.Contains(h)).ToList()) _hostAddrs.Remove(h);
        }
        Requery();
        foreach (var d in removed) { try { DeviceRemoved?.Invoke(this, d); } catch { } }
    }

    /// <summary>Caps against a LAN host flooding mDNS with made-up services/hosts (memory and query storms).</summary>
    internal const int MaxEntries = 128, MaxHosts = 256, MaxAddressesPerHost = 16;

    private void OnAnswer(object? sender, MessageEventArgs e)
    {
        // Runs on the mDNS receive thread with network-controlled content: nothing may escape.
        try { OnAnswerCore(e); }
        catch (Exception) { /* malformed or hostile record */ }
    }

    private void OnAnswerCore(MessageEventArgs e)
    {
        var events = new List<(char kind, AirPlayDevice dev)>();
        var queries = new List<(DomainName, DnsType)>();
        lock (_gate)
        {
            var records = e.Message.Answers.Concat(e.Message.AdditionalRecords).ToList();

            foreach (var r in records)
            {
                switch (r)
                {
                    case PTRRecord ptr when ptr.Name == ServiceName:
                        {
                            var inst = InstanceName(ptr.DomainName);
                            if (ptr.TTL == TimeSpan.Zero)
                            {
                                if (_entries.Remove(inst, out var gone) && gone.Published != null)
                                    events.Add(('r', gone.Published));
                                break;
                            }
                            var en = GetOrAdd(inst);
                            en.Expires = DateTime.UtcNow + ptr.TTL;
                            break;
                        }
                    case SRVRecord srv when IsInstance(srv.Name):
                        {
                            var en = GetOrAdd(InstanceName(srv.Name));
                            en.Target = srv.Target.ToString();
                            en.Port = srv.Port;
                            break;
                        }
                    case TXTRecord txt when IsInstance(txt.Name):
                        {
                            var en = GetOrAdd(InstanceName(txt.Name));
                            en.Txt = ParseTxt(txt.Strings);
                            break;
                        }
                    case AddressRecord a:
                        {
                            var key = a.Name.ToString();
                            if (a.TTL == TimeSpan.Zero)
                            {
                                if (_hostAddrs.TryGetValue(key, out var s0)) s0.Remove(a.Address);
                                break;
                            }
                            if (!_hostAddrs.TryGetValue(key, out var s))
                            {
                                if (_hostAddrs.Count >= MaxHosts) break;
                                _hostAddrs[key] = s = new HashSet<IPAddress>();
                            }
                            if (s.Count < MaxAddressesPerHost) s.Add(a.Address);
                            break;
                        }
                }
            }

            foreach (var en in _entries.Values.ToList())
            {
                if (en.Target == null || en.Txt == null)
                {
                    var full = new DomainName(EscapeLabel(en.Instance) + "." + ServiceType);
                    if (en.Target == null) queries.Add((full, DnsType.SRV));
                    if (en.Txt == null) queries.Add((full, DnsType.TXT));
                    continue;
                }
                if (!_hostAddrs.TryGetValue(en.Target, out var addrs) || addrs.Count == 0)
                {
                    queries.Add((new DomainName(en.Target), DnsType.A));
                    queries.Add((new DomainName(en.Target), DnsType.AAAA));
                    continue;
                }
                var dev = AirPlayDevice.FromTxt(en.Instance, en.Target, en.Port, addrs, en.Txt);
                var sig = Signature(dev);
                if (sig == en.Signature) continue;
                var isNew = en.Published == null;
                en.Signature = sig;
                en.Published = dev;
                events.Add((isNew ? 'a' : 'u', dev));
            }
        }

        MulticastService? m;
        lock (_gate) m = _mdns;
        if (m != null)
            foreach (var (n, t) in queries)
                try { m.SendQuery(n, type: t); } catch { }

        foreach (var (kind, dev) in events)
        {
            switch (kind)
            {
                case 'a': DeviceAdded?.Invoke(this, dev); break;
                case 'u': DeviceUpdated?.Invoke(this, dev); break;
                case 'r': DeviceRemoved?.Invoke(this, dev); break;
            }
        }
    }

    private Entry GetOrAdd(string inst)
    {
        if (!_entries.TryGetValue(inst, out var en))
        {
            if (_entries.Count >= MaxEntries) return new Entry { Instance = inst }; // detached: ignored, never published
            _entries[inst] = en = new Entry { Instance = inst, Expires = DateTime.UtcNow.AddMinutes(2) };
        }
        return en;
    }

    private static bool IsInstance(DomainName n) => n.Labels.Count >= 2 && n.IsSubdomainOf(ServiceName);
    private static string InstanceName(DomainName n) => n.Labels[0];
    private static string EscapeLabel(string s) => s.Replace("\\", "\\\\").Replace(".", "\\.");

    internal static Dictionary<string, string> ParseTxt(IEnumerable<string> strings)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in strings)
        {
            var i = s.IndexOf('=');
            if (i == 0) continue;
            if (i < 0) d[s] = "";
            else d[s[..i]] = s[(i + 1)..];
        }
        return d;
    }

    private static string Signature(AirPlayDevice d) =>
        string.Join("|", d.Name, d.HostName, d.Port,
            string.Join(",", d.IPv4Addresses), string.Join(",", d.IPv6Addresses),
            string.Join(",", d.Txt.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + "=" + k.Value)));

    public void Dispose() => Stop();
}
