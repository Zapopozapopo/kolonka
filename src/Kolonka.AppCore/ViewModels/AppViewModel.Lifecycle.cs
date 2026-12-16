using Kolonka.AppCore.Services;
using Kolonka.Core.Discovery;

namespace Kolonka.AppCore.ViewModels;

/// <summary>Sleep/resume, network change and discovery-failure handling.</summary>
public sealed partial class AppViewModel
{
    private volatile bool _suspended, _shutdown, _discoveryOk = true;
    private int _netEpoch, _retrying;
    private List<string> _resumeKeys = new();

    /// <summary>Wait after Windows wakes up before rediscovering/reconnecting (Wi-Fi needs a moment).</summary>
    public TimeSpan ResumeSettleDelay { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>Quiet period after the last network-change event before discovery is restarted (events arrive in bursts).</summary>
    public TimeSpan NetworkSettleDelay { get; set; } = TimeSpan.FromSeconds(2.5);
    /// <summary>Attempts (spaced by <see cref="AutoConnectRetryDelay"/>) to bring a speaker back after resume.</summary>
    public int ResumeConnectAttempts { get; set; } = 8;
    /// <summary>How often discovery start is retried while it fails (no network / mDNS socket error).</summary>
    public TimeSpan DiscoveryRetryInterval { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Upper bound the OS-thread handler waits for the teardown when the PC goes to sleep.</summary>
    public TimeSpan SuspendTimeout { get; set; } = TimeSpan.FromSeconds(4);

    public bool IsSuspended => _suspended;
    public bool IsDiscoveryHealthy => _discoveryOk;

    // ---------------- discovery health ----------------

    private bool TryStartDiscovery()
    {
        try
        {
            _discovery.Start();
            if (!_discoveryOk) Log("device discovery is working again");
            _discoveryOk = true;
            return true;
        }
        catch (Exception ex)
        {
            if (_discoveryOk) Log("device discovery unavailable (" + ex.Message + "); will keep trying");
            _discoveryOk = false;
            _ui.Post(UpdateSummary);
            ScheduleDiscoveryRetry();
            return false;
        }
    }

    private void RestartDiscovery()
    {
        try { _discovery.Stop(); } catch (Exception ex) { Log("discovery stop: " + ex.Message); }
        TryStartDiscovery();
    }

    private void ScheduleDiscoveryRetry()
    {
        if (Interlocked.Exchange(ref _retrying, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_shutdown && !_suspended && !_discoveryOk)
                {
                    await Task.Delay(DiscoveryRetryInterval).ConfigureAwait(false);
                    if (_shutdown || _suspended) break;
                    try
                    {
                        _discovery.Stop();
                        _discovery.Start();
                        Log("device discovery is working again");
                        _ui.Post(() => { _discoveryOk = true; Reconcile(); });
                        break;
                    }
                    catch { /* still no network */ }
                }
            }
            finally { Interlocked.Exchange(ref _retrying, 0); }
        });
    }

    // ---------------- sleep / resume ----------------

    private void OnSystemSuspending()
    {
        // Called on an OS event thread: do the work on the UI thread, but wait (bounded) so the sockets are closed before the PC sleeps.
        Task? teardown = null;
        using var posted = new ManualResetEventSlim();
        _ui.Post(() => { try { teardown = SuspendAsync(); } finally { posted.Set(); } });
        if (!posted.Wait(SuspendTimeout)) return;
        try { teardown?.Wait(SuspendTimeout); } catch { }
    }

    private void OnSystemResumed() { _receivers.NoteSystemEvent("resume"); _ui.Post(() => _ = ResumeAsync()); }

    private void OnPowerEvent(string what)
    {
        Log("power: " + what);
        _receivers.NoteSystemEvent(what);
        // The monitor coming back or the user returning from a (modern-standby) sleep: the audio path may have changed while we were not looking.
        if (what is PowerEvents.DisplayOn or PowerEvents.ResumeUser && !_suspended && !_shutdown) _receivers.NotifyWake(what);
    }

    /// <summary>
    /// The PC is going to sleep: remember which speakers were on, switch them off cleanly (TEARDOWN, capture released, discovery stopped)
    /// without touching the saved "on" intent. Call on the UI thread. Completes when the receivers are torn down.
    /// </summary>
    public Task SuspendAsync()
    {
        if (_suspended) return WhenIdleAsync();
        _suspended = true;
        var on = Devices.Where(d => d.IsOn).ToList();
        _resumeKeys = on.Select(d => d.Key).ToList();
        _receivers.NoteSystemEvent("suspend");
        Log($"system suspending: releasing {on.Count} receiver(s)");
        foreach (var vm in on)
        {
            vm.ReconnectEpisode++;
            vm.SetIsOnSilently(false);
            vm.State = vm.IsAvailable ? DeviceUiState.Off : DeviceUiState.Offline; vm.Detail = null;
            var key = vm.Key;
            Run(() => _receivers.DisconnectAsync(key));
        }
        try { _discovery.Stop(); } catch { }
        UpdateSummary();
        return WhenIdleAsync();
    }

    /// <summary>The PC woke up: rediscover and bring back the speakers that were on (retries for a while: the network may take seconds).</summary>
    public async Task ResumeAsync()
    {
        if (!_suspended) return;
        _suspended = false;
        Log("system resumed");
        if (ResumeSettleDelay > TimeSpan.Zero) await Task.Delay(ResumeSettleDelay).ConfigureAwait(false);
        if (_suspended || _shutdown) return;
        TryStartDiscovery();
        var keys = _resumeKeys; _resumeKeys = new();
        foreach (var k in keys) _autoConnectTried.Add(k); // we reconnect these ourselves below (with more patience than the start-up auto-connect)
        _ui.Post(() =>
        {
            if (_suspended || _shutdown) return;
            Reconcile();
            foreach (var key in keys)
            {
                var vm = Devices.FirstOrDefault(d => d.Key == key);
                if (vm == null || vm.IsOn) continue;
                if (!(S.Devices.TryGetValue(key, out var saved) && saved.Enabled)) continue; // the user switched it off meanwhile
                vm.SetIsOnSilently(true);
                QueueConnect(vm, persistIntent: false, attemptsOverride: ResumeConnectAttempts);
            }
        });
    }

    // ---------------- network change ----------------

    private void OnNetworkChanged()
    {
        if (_suspended || _shutdown) return;
        int epoch = Interlocked.Increment(ref _netEpoch);
        _ = Task.Run(async () =>
        {
            if (NetworkSettleDelay > TimeSpan.Zero) await Task.Delay(NetworkSettleDelay).ConfigureAwait(false);
            if (epoch != Volatile.Read(ref _netEpoch) || _suspended || _shutdown) return;
            Log("network changed: restarting device discovery");
            RestartDiscovery();
        });
    }
}

public sealed partial class AppViewModel
{
    private EngineHealth _engine = EngineHealth.Idle;

    /// <summary>What the engine truthfully knows about the stream right now (capture alive, receivers answering, paused).</summary>
    public EngineHealth Engine => _engine;

    private static bool IsLinkUp(DeviceUiState s) => s is DeviceUiState.Connected or DeviceUiState.NoAudio or DeviceUiState.NotResponding or DeviceUiState.Paused;

    /// <summary>The row state of a receiver whose link is connected, refined by the end-to-end health: a connected control channel is not proof of sound.</summary>
    private DeviceUiState OverlayFor(DeviceViewModel vm) => _engine.State switch
    {
        EngineState.CaptureLost => DeviceUiState.NoAudio,
        EngineState.ReceiverNotResponding when _engine.UnresponsiveKeys.Contains(vm.Key) => DeviceUiState.NotResponding,
        EngineState.Paused => DeviceUiState.Paused,
        _ => DeviceUiState.Connected,
    };

    private void OnEngineHealth(EngineHealth h)
    {
        _engine = h;
        foreach (var vm in Devices)
            if (vm.IsOn && IsLinkUp(vm.State)) vm.State = OverlayFor(vm);
        UpdateSummary();
    }
}
