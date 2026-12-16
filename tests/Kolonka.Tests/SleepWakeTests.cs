        // The gap filler keeps producing valid silent frames (nothing downstream can tell the device is dead), so the device callbacks are the truth.using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.ViewModels;
using Kolonka.Audio;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.Tests;

/// <summary>
/// "After the monitor turned off / the PC napped, sound stops but the UI still says connected." The failure class: something between the app and
/// the speaker stops making progress WITHOUT raising an error (capture bound to a dead or switched endpoint, wedged device callbacks, a receiver
/// that stops answering while TCP stays open, a PC that slept without a suspend notification), and the silence filler plus the open control
/// connection hide it. These tests fake the Windows audio endpoints, the receiver and the clock.
/// </summary>
public class CaptureLivenessTests
{
    [Fact]
    public void A_device_that_called_back_and_went_quiet_is_a_stall_but_one_that_never_called_back_is_not_judged()
    {
        var t = TimeSpan.FromSeconds(100);
        Assert.Null(CaptureLiveness.Stall(t, callbacks: 0, lastCallback: TimeSpan.Zero, TimeSpan.FromSeconds(3)));
        Assert.Null(CaptureLiveness.Stall(t, 500, t - TimeSpan.FromSeconds(2.9), TimeSpan.FromSeconds(3)));
        Assert.Contains("no capture callbacks", CaptureLiveness.Stall(t, 500, t - TimeSpan.FromSeconds(3.1), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void Endpoint_checks_cover_removed_disabled_and_switched_default()
    {
        var ok = new CaptureEndpoint("A", "Headset", true);
        Assert.Null(CaptureLiveness.Endpoint(true, "A", "A", ok));
        Assert.Null(CaptureLiveness.Endpoint(false, "A", "B", ok)); // explicit device: the default does not matter
        Assert.Contains("changed", CaptureLiveness.Endpoint(true, "A", "B", ok));
        Assert.Contains("removed", CaptureLiveness.Endpoint(true, "A", "A", null));
        Assert.Contains("no longer active", CaptureLiveness.Endpoint(true, "A", "A", ok with { Active = false }));
        Assert.Contains("no default", CaptureLiveness.Endpoint(true, "A", null, ok));
    }
}

internal sealed class FakeCaptureBackend : ICaptureBackend
{
    private readonly object _l = new();
    private readonly Dictionary<string, CaptureEndpoint> _eps = new();
    public volatile string? Default;
    public volatile bool ServiceDown;
    public int Opens, Resets;
    public bool HangNextDispose;
    public readonly List<FakeCaptureSession> Sessions = new();
    public event Action<DeviceNotification>? Notification;

    public volatile float Meter;
    public double? GetEndpointPeak(string id) => Meter;
    public void Set(string id, string name, bool active) { lock (_l) _eps[id] = new CaptureEndpoint(id, name, active); }
    public void Remove(string id) { lock (_l) _eps.Remove(id); }
    public void Raise(DeviceNotification n) => Notification?.Invoke(n);

    public string? GetDefaultRenderId() { if (ServiceDown) throw new InvalidOperationException("audio service not running"); return Default; }
    public CaptureEndpoint? GetEndpoint(string id) { if (ServiceDown) throw new InvalidOperationException("audio service not running"); lock (_l) return _eps.TryGetValue(id, out var e) ? e : null; }
    public ICaptureSession Open(string id)
    {
        if (ServiceDown) throw new InvalidOperationException("audio service not running");
        var s = new FakeCaptureSession(id, HangNextDispose);
        HangNextDispose = false;
        Interlocked.Increment(ref Opens);
        lock (_l) Sessions.Add(s);
        return s;
    }
    public void Reset() { Interlocked.Increment(ref Resets); }
    public void Dispose() { }
    public FakeCaptureSession Last { get { lock (_l) return Sessions[^1]; } }
}

internal sealed class FakeCaptureSession : ICaptureSession
{
    private readonly bool _hang;
    private volatile bool _wedged, _disposed;
    private readonly Thread _beat;
    private readonly ManualResetEventSlim _never = new();
    public string Id { get; }
    public PcmInputFormat Format { get; } = new(48000, 2, PcmSampleKind.Float32);
    public string FormatText => "48000 Hz, 2 ch, Float32";
    public event CaptureDataHandler? Data;
    public event Action<Exception?>? Stopped;
    public bool Started;
    public FakeCaptureSession(string id, bool hangOnDispose)
    {
        Id = id; _hang = hangOnDispose;
        _beat = new Thread(() =>
        {
            while (!_disposed)
            {
                if (Started && !_wedged) Data?.Invoke(ReadOnlySpan<byte>.Empty); // "device alive, nothing playing"
                Thread.Sleep(10);
            }
        }) { IsBackground = true };
        _beat.Start();
    }
    /// <summary>The device stops calling back without any error (driver/USB stall, endpoint reset).</summary>
    public void Wedge() => _wedged = true;
    public void Die(Exception ex) => Stopped?.Invoke(ex);
    public void Start() => Started = true;
    public void Stop() { }
    public void Dispose() { _disposed = true; if (_hang) _never.Wait(TimeSpan.FromSeconds(30)); }
}

[Collection("serial")]
public class CaptureSupervisorTests
{
    private static readonly CaptureWatchOptions Fast = new()
    {
        CallbackStall = TimeSpan.FromMilliseconds(300), EndpointPoll = TimeSpan.FromMilliseconds(100), Tick = TimeSpan.FromMilliseconds(10),
        RetryDelay = TimeSpan.FromMilliseconds(50), RestartPause = TimeSpan.FromMilliseconds(20), TeardownTimeout = TimeSpan.FromMilliseconds(400),
        ResetBackendAfter = TimeSpan.FromMilliseconds(400),
    };

    private static (WasapiLoopbackSource src, FakeCaptureBackend be, List<string> log) Make(string? def = "A")
    {
        var be = new FakeCaptureBackend { Default = def };
        be.Set("A", "Headset", true); be.Set("B", "Speakers", true);
        var log = new List<string>();
        var src = new WasapiLoopbackSource(backend: be, watch: Fast);
        src.StatusChanged += (_, m) => { lock (log) log.Add(m); };
        src.Diagnostic += (_, m) => { lock (log) log.Add(m); };
        return (src, be, log);
    }

    private static async Task Eventually(Func<bool> c, string what, int ms = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (!c()) { if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("not met: " + what); await Task.Delay(10); }
    }

    [Fact]
    public async Task A_capture_that_silently_stops_calling_back_is_detected_and_rebuilt_while_silence_frames_keep_flowing()
    {
        var (src, be, log) = Make();
        using var srcGuard = src;
        src.Start();
        await Eventually(() => src.State == AudioSourceState.Running, "running");
        var first = be.Last;
        await Eventually(() => src.Health.Callbacks > 5, "heartbeats");
        first.Wedge();
        // The gap filler keeps producing valid silent frames (nothing downstream can tell the device is dead), so the device callbacks are the truth.
        await Eventually(() => be.Opens >= 2, "rebuilt");
        await Eventually(() => src.State == AudioSourceState.Running, "running again");
        Assert.True(src.Health.Restarts >= 1);
        Assert.Contains("no capture callbacks", src.Health.LastRestartReason);
        lock (log) Assert.Contains(log, l => l.Contains("restarting: no capture callbacks"));
        await Eventually(() => src.Health.CallbackAgeMs is >= 0 and < 200, "fresh heartbeat on the new capture");
    }

    [Fact]
    public async Task A_default_output_switch_is_followed_by_notification()
    {
        var (src, be, _) = Make();
        using var srcGuard = src;
        src.Start();
        await Eventually(() => src.CurrentDevice?.Id == "A", "on A");
        be.Default = "B";
        be.Raise(new DeviceNotification(DeviceNotificationKind.DefaultChanged, "B", "default output is now B"));
        await Eventually(() => src.CurrentDevice?.Id == "B", "on B");
        Assert.Equal("Speakers", src.CurrentDevice!.Name);
    }

    [Fact]
    public async Task A_default_output_switch_whose_notification_was_lost_is_found_by_polling()
    {
        // Notifications are not delivered while the session is suspended / the PC naps; the poll must find the switch on its own.
        var (src, be, _) = Make();
        using var srcGuard = src;
        src.Start();
        await Eventually(() => src.CurrentDevice?.Id == "A", "on A");
        be.Default = "B"; // no Raise()
        await Eventually(() => src.CurrentDevice?.Id == "B", "on B");
        Assert.Contains("default output device changed", src.Health.LastRestartReason);
    }

    [Fact]
    public async Task An_invalidated_device_stops_the_capture_and_it_is_reopened()
    {
        var (src, be, _) = Make();
        using var srcGuard = src;
        src.Start();
        await Eventually(() => src.State == AudioSourceState.Running, "running");
        be.Last.Die(new InvalidOperationException("AUDCLNT_E_DEVICE_INVALIDATED"));
        await Eventually(() => be.Opens >= 2 && src.State == AudioSourceState.Running, "reopened");
        Assert.Contains("device lost", src.Health.LastRestartReason);
    }

    [Fact]
    public async Task A_device_that_vanishes_and_comes_back_with_the_same_id_is_picked_up_again()
    {
        var (src, be, _) = Make();
        using var srcGuard = src;
        src.Start();
        await Eventually(() => src.State == AudioSourceState.Running, "running");
        be.Set("A", "Headset", false); // headset powered off: endpoint becomes inactive
        be.Raise(new DeviceNotification(DeviceNotificationKind.StateChanged, "A", "state: Unplugged"));
        await Eventually(() => src.State == AudioSourceState.WaitingForDevice, "waiting");
        Assert.True(src.Health.Problem != null);
        be.Set("A", "Headset", true);                  // headset wakes up: SAME id
        be.Raise(new DeviceNotification(DeviceNotificationKind.StateChanged, "A", "state: Active"));
        await Eventually(() => src.State == AudioSourceState.Running && src.CurrentDevice?.Id == "A", "running on A again");
        Assert.Null(src.Health.Problem);
    }

    [Fact]
    public async Task A_driver_call_that_hangs_on_close_does_not_freeze_the_supervisor()
    {
        var (src, be, log) = Make();
        using var srcGuard = src;
        be.HangNextDispose = true;
        src.Start();
        await Eventually(() => src.State == AudioSourceState.Running, "running");
        await Eventually(() => src.Health.Callbacks > 5, "heartbeats"); // a device that never called back is not judged as stalled
        be.Last.Wedge();
        await Eventually(() => be.Opens >= 2 && src.State == AudioSourceState.Running, "rebuilt despite the hung close", ms: 6000);
        lock (log) Assert.Contains(log, l => l.Contains("abandoning"));
    }

    [Fact]
    public async Task A_restarted_audio_service_recreates_the_enumerator_and_capture_resumes()
    {
        var (src, be, log) = Make();
        using var srcGuard = src;
        src.Start();
        await Eventually(() => src.State == AudioSourceState.Running, "running");
        be.ServiceDown = true;
        be.Last.Die(new InvalidOperationException("RPC server unavailable"));
        await Eventually(() => src.State == AudioSourceState.WaitingForDevice && src.Health.DownMs > 0, "down");
        await Eventually(() => be.Resets >= 1, "enumerator re-created");
        be.ServiceDown = false;
        await Eventually(() => src.State == AudioSourceState.Running, "running again");
        lock (log) Assert.Contains(log, l => l.Contains("re-creating the audio device enumerator"));
    }

    [Fact]
    public async Task No_default_device_at_all_waits_and_recovers_when_one_appears()
    {
        var (src, be, _) = Make(def: null);
        using var srcGuard = src;
        src.Start();
        await Eventually(() => src.State == AudioSourceState.WaitingForDevice, "waiting");
        be.Default = "B";
        be.Raise(new DeviceNotification(DeviceNotificationKind.DefaultChanged, "B", "default is now B"));
        await Eventually(() => src.CurrentDevice?.Id == "B", "on B");
    }
}

/// <summary>Service level: truthful state, automatic recovery and wake handling, with a fake clock, fake capture source and fake receiver links.</summary>
[Collection("serial")]
public class EngineSupervisionTests
{
    private sealed class Clk { public DateTime T = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc); public DateTime Now() => T; }

    private sealed class LiveSource : IAudioSource
    {
        // Delivers valid silent frames in real time no matter what: exactly what the gap filler does for a dead device.
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private long _n;
        public bool Sound;
        public volatile AudioSourceState StateValue = AudioSourceState.Running;
        public volatile AudioSourceHealth HealthValue = new() { CallbackAgeMs = 5, Callbacks = 100 };
        public bool Disposed;
        public AudioSourceState State => StateValue;
        public AudioDeviceInfo? CurrentDevice => null;
        public event EventHandler? FramesAvailable { add { } remove { } }
        public event EventHandler<string>? StatusChanged { add { } remove { } }
        public long DroppedFrames => 0;
        public AudioSourceHealth Health => HealthValue;
        public void Start(string? deviceId = null) { }
        public void Stop() { }
        public bool TryRead(out AudioFrame frame) { frame = default!; return false; }
        public async ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default)
        {
            var due = TimeSpan.FromTicks(AudioFormat.FrameDuration.Ticks * (_n + 1)) - _sw.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due, ct);
            _n++;
            var pcm = new byte[AudioFormat.FrameBytes];
            if (Sound) pcm[0] = 1;
            return new AudioFrame(pcm, (uint)(_n * AudioFormat.FrameSamples), Sound ? 100 : 0, !Sound);
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class StatLink : IReceiverLink
    {
        public volatile float FeedbackAge = 100;
        public bool Disposed;
        public double LatencyOffsetSeconds { get; set; }
        public bool IsConnected => !Disposed;
        public event Action<LinkState, string>? LinkStateChanged { add { } remove { } }
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts) { }
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) => Task.CompletedTask;
        public ReceiverStats GetStats() => new() { Connected = IsConnected, FeedbackAgeMs = FeedbackAge, TimingAgeMs = 500 };
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly Clk Clock = new();
        public readonly List<LiveSource> Sources = new();
        public readonly List<StatLink> Links = new();
        public readonly List<string> Log = new();
        public readonly List<EngineHealth> Changes = new();
        public readonly ReceiverService Svc;
        public Rig(bool sound = false)
        {
            Svc = new ReceiverService(m => { lock (Log) Log.Add(m); },
                _ => { var s = new LiveSource { Sound = sound }; lock (Sources) Sources.Add(s); return s; },
                (d, o, l, ct) => { var k = new StatLink(); lock (Links) Links.Add(k); return Task.FromResult<IReceiverLink>(k); })
            {
                Clock = Clock.Now, WatchdogInterval = TimeSpan.FromHours(1), WatchdogStall = TimeSpan.FromHours(1), JumpThreshold = TimeSpan.FromMinutes(1),
            };
            Svc.HealthChanged += h => { lock (Changes) Changes.Add(h); };
        }
        public async Task ConnectAsync() => await Svc.ConnectAsync(AirPlayDevice.FromTxt("Room", "room.local", 7000, new[] { IPAddress.Parse("192.0.2.10") }, new Dictionary<string, string> { ["deviceid"] = "Room" }), 0.5, 0);
        public async Task Step(double seconds, bool wake = false) { Clock.T += TimeSpan.FromSeconds(seconds); await Svc.SuperviseAsync(wake); }
        public bool Logged(string part) { lock (Log) return Log.Any(l => l.Contains(part)); }
        public ValueTask DisposeAsync() => Svc.DisposeAsync();
    }

    [Fact]
    public async Task Sound_that_enters_the_pipeline_but_never_leaves_it_is_repaired_by_reconnecting_the_receivers()
    {
        // The links say "connected" and answer feedback, but not one packet is ever counted as sent (a timeline the receiver discards, a dead UDP path).
        await using var r = new Rig(sound: true);
        await r.ConnectAsync();
        await Task.Delay(1300); // > 100 sound frames are pumped into the group
        await r.Step(1);
        await r.Step(7);
        Assert.True(r.Links.Count >= 2, "the receivers must have been reconnected");
        Assert.Equal(1, r.Svc.SendStallRebuilds);
        Assert.True(r.Logged("no packet was sent"));
    }

    [Fact]
    public async Task A_receiver_whose_reconnect_fails_is_kept_and_retried_until_it_answers()
    {
        bool down = false;
        var links = new List<StatLink>();
        await using var svc = new ReceiverService(_ => { }, _ => new LiveSource(),
            (d, o, l, ct) => { if (down) throw new InvalidOperationException("unreachable"); var k = new StatLink(); links.Add(k); return Task.FromResult<IReceiverLink>(k); });
        var clock = new Clk();
        svc.Clock = clock.Now; svc.WatchdogInterval = TimeSpan.FromHours(1); svc.WatchdogStall = TimeSpan.FromHours(1); svc.JumpThreshold = TimeSpan.FromMinutes(1);
        async Task Step(double s) { clock.T += TimeSpan.FromSeconds(s); await svc.SuperviseAsync(); }

        await svc.ConnectAsync(AirPlayDevice.FromTxt("Room", "room.local", 7000, new[] { IPAddress.Parse("192.0.2.10") }, new Dictionary<string, string> { ["deviceid"] = "Room" }), 0.5, 0);
        await Step(3);
        down = true;
        links[0].FeedbackAge = 15_000;
        await Step(1);
        await Step(25); // reconnect attempt fails
        await Step(1);
        Assert.Equal(EngineState.ReceiverNotResponding, svc.Health.State);
        await svc.SetVolumeAsync(svc.Health.UnresponsiveKeys.First(), 0.3); // a member without a link must not throw
        down = false;
        await Step(45);
        await Step(1);
        Assert.Equal(2, links.Count);
        Assert.Equal(EngineState.Streaming, svc.Health.State);
    }

    [Fact]
    public async Task The_silence_gate_logs_when_it_closes_and_the_state_becomes_paused()
    {
        await using var r = new Rig();
        await r.Svc.ConfigureAsync(new AudioOptions(null, 0.75, SilenceMode.PauseWhenSilent, 1));
        await r.ConnectAsync();
        var sw = Stopwatch.StartNew();
        while (!r.Logged("silence gate closed") && sw.ElapsedMilliseconds < 5000) await Task.Delay(20);
        Assert.True(r.Logged("silence gate closed"));
        await r.Step(1);
        Assert.Equal(EngineState.Paused, r.Svc.Health.State);
    }

    [Fact]
    public async Task Healthy_stream_is_reported_as_streaming()
    {
        await using var r = new Rig();
        await r.ConnectAsync();
        await r.Step(3);
        Assert.Equal(EngineState.Streaming, r.Svc.Health.State);
    }

    [Fact]
    public async Task Capture_lost_is_reported_truthfully_then_the_capture_source_is_rebuilt_and_the_state_recovers()
    {
        await using var r = new Rig();
        await r.ConnectAsync();
        await r.Step(3);
        // The default output was switched away and the source cannot find a device: it says so itself.
        r.Sources[0].StateValue = AudioSourceState.WaitingForDevice;
        r.Sources[0].HealthValue = new AudioSourceHealth { Problem = "default output device changed", DownMs = 1000 };
        await r.Step(1);
        Assert.Equal(EngineState.Streaming, r.Svc.Health.State); // not yet: a restart takes a moment
        await r.Step(3);
        Assert.Equal(EngineState.CaptureLost, r.Svc.Health.State);
        Assert.Contains("default output device changed", r.Svc.Health.Detail);
        await r.Step(15); // still down: throw the source away and build a new one
        Assert.True(r.Sources.Count >= 2, "a new capture source must have been created");
        Assert.True(r.Sources[0].Disposed);
        Assert.Equal(1, r.Svc.CaptureRebuilds);
        await r.Step(1);
        Assert.Equal(EngineState.Streaming, r.Svc.Health.State);
        Assert.True(r.Logged("capture rebuilt"));
        lock (r.Changes) Assert.Contains(r.Changes, h => h.State == EngineState.CaptureLost);
    }

    [Fact]
    public async Task A_device_that_claims_to_run_but_delivers_nothing_is_caught_by_the_service_even_if_the_source_missed_it()
    {
        await using var r = new Rig();
        await r.ConnectAsync();
        await r.Step(3);
        r.Sources[0].HealthValue = new AudioSourceHealth { CallbackAgeMs = 20_000, Callbacks = 500 }; // State stays Running
        await r.Step(1);
        await r.Step(3);
        Assert.Equal(EngineState.CaptureLost, r.Svc.Health.State);
        await r.Step(15);
        Assert.True(r.Sources.Count >= 2);
        await r.Step(1);
        Assert.Equal(EngineState.Streaming, r.Svc.Health.State);
    }

    [Fact]
    public async Task A_receiver_that_stops_answering_while_tcp_stays_open_is_reported_then_reconnected()
    {
        await using var r = new Rig();
        await r.ConnectAsync();
        await r.Step(3);
        r.Links[0].FeedbackAge = 15_000; // no feedback reply for 15 s; IsConnected is still true
        await r.Step(1);
        Assert.Equal(EngineState.ReceiverNotResponding, r.Svc.Health.State);
        Assert.Single(r.Svc.Health.UnresponsiveKeys);
        await r.Step(25);
        Assert.True(r.Links.Count >= 2, "the receiver must have been reconnected");
        Assert.True(r.Links[0].Disposed);
        Assert.Equal(1, r.Svc.ReceiverRebuilds);
        await r.Step(1);
        Assert.Equal(EngineState.Streaming, r.Svc.Health.State);
        Assert.True(r.Logged("receivers answer again"));
    }

    [Fact]
    public async Task Waking_after_hours_without_any_notification_rebuilds_the_capture_and_reconnects_a_dead_session()
    {
        await using var r = new Rig();
        await r.ConnectAsync();
        await r.Step(3);
        // The PC napped for 3 hours (modern standby: no suspend event reached us). The supervisor simply did not run.
        r.Clock.T += TimeSpan.FromHours(3);
        r.Links[0].FeedbackAge = 3 * 3600 * 1000f; // the HomePod forgot our session long ago, the TCP socket still looks open
        await r.Svc.SuperviseAsync();
        Assert.True(r.Logged("supervisor did not run for 10800 s"));
        Assert.True(r.Sources.Count >= 2, "capture must be rebuilt on a gap");
        Assert.Equal(1, r.Svc.WakeRebuilds);
        Assert.Single(r.Links); // the network gets a few seconds to come back before the receiver is judged
        await r.Step(4);
        Assert.True(r.Links.Count >= 2, "the dead session must be replaced after the settle time");
        await r.Step(1);
        Assert.Equal(EngineState.Streaming, r.Svc.Health.State);
    }

    [Fact]
    public async Task A_wake_hint_rebuilds_the_capture_but_a_burst_of_hints_rebuilds_it_only_once()
    {
        await using var r = new Rig();
        await r.ConnectAsync();
        await r.Step(3);
        await r.Step(1, wake: true);
        await r.Step(1, wake: true);
        await r.Step(1, wake: true);
        Assert.Equal(1, r.Svc.WakeRebuilds);
        Assert.Equal(2, r.Sources.Count);
        await r.Step(25, wake: true); // a later, separate wake is honoured
        Assert.Equal(2, r.Svc.WakeRebuilds);
    }

    [Fact]
    public async Task Nothing_connected_is_idle_and_health_line_names_the_last_system_event()
    {
        await using var r = new Rig();
        await r.Step(1);
        Assert.Equal(EngineState.Idle, r.Svc.Health.State);
        await r.ConnectAsync();
        r.Svc.NoteSystemEvent("display off");
        await r.Step(3);
        var line = r.Svc.HealthSummary()!;
        Assert.Contains("last system event \"display off\"", line);
        Assert.Contains("callback age", line);
        Assert.Contains("feedback age", line);
        Assert.Contains("state Streaming", line);
    }
}

/// <summary>UI level: the row and the tray summary must follow the engine's truth, not the control connection.</summary>
public class TruthfulStatusTests
{
    private sealed class HealthReceivers : IReceiverService
    {
        private readonly FakeReceivers _inner = new();
        public event Action<ReceiverStatus, string>? ReceiverChanged { add => _inner.ReceiverChanged += value; remove => _inner.ReceiverChanged -= value; }
        public event Action<string, string>? DeviceFailed { add => _inner.DeviceFailed += value; remove => _inner.DeviceFailed -= value; }
        public event Action<string>? AudioStatus { add => _inner.AudioStatus += value; remove => _inner.AudioStatus -= value; }
        public event Action<EngineHealth>? HealthChanged;
        public readonly List<string> Wakes = new(), Events = new();
        public EngineHealth Health { get; private set; } = EngineHealth.Idle;
        public bool IsCapturing => _inner.IsCapturing;
        public double CaptureLevel => 0;
        public void Set(EngineHealth h) { Health = h; HealthChanged?.Invoke(h); }
        public void NotifyWake(string reason) => Wakes.Add(reason);
        public void NoteSystemEvent(string what) => Events.Add(what);
        public Task<ReceiverStatus> ConnectAsync(AirPlayDevice device, double volume, double offsetMs, CancellationToken ct = default) => _inner.ConnectAsync(device, volume, offsetMs, ct);
        public Task DisconnectAsync(string key) => _inner.DisconnectAsync(key);
        public Task SetVolumeAsync(string key, double volume) => _inner.SetVolumeAsync(key, volume);
        public Task SetMasterVolumeAsync(double volume) => _inner.SetMasterVolumeAsync(volume);
        public void SetOffsetMs(string key, double ms) => _inner.SetOffsetMs(key, ms);
        public Task ConfigureAsync(AudioOptions options) => _inner.ConfigureAsync(options);
        public IReadOnlyList<ReceiverStatus> GetStatus() => _inner.GetStatus();
        public void UpdateDevice(AirPlayDevice device) { }
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class PowerSystem : ISystemEvents
    {
        public event Action? Suspending, Resumed, NetworkChanged;
        public event Action<string>? SessionChanged, PowerEvent;
        public void Power(string e) => PowerEvent?.Invoke(e);
        public void Session(string s) => SessionChanged?.Invoke(s);
        public void Resume() => Resumed?.Invoke();
        public void Suspend() => Suspending?.Invoke();
        public void Net() => NetworkChanged?.Invoke();
    }

    private static AirPlayDevice Dev() => AirPlayDevice.FromTxt("Kitchen", "k.local", 7000, new[] { IPAddress.Parse("192.0.2.10") },
        new Dictionary<string, string> { ["features"] = "0x4A7FCA00,0x3C356BD0", ["flags"] = "0x4a0c04", ["model"] = "AudioAccessory5,1", ["deviceid"] = "AA:01", ["acl"] = "0" });

    private static async Task<(AppViewModel vm, HealthReceivers rx, PowerSystem sys, DeviceViewModel row)> Connected()
    {
        var disc = new FakeDiscovery(); var rx = new HealthReceivers(); var sys = new PowerSystem();
        var vm = new AppViewModel(disc, rx, new SettingsService(new MemoryStore(), TimeSpan.FromMinutes(5)), new FakeAudioDevices(), new FakeAutostart(), new FakeNotifier(),
            new ImmediateDispatcher(), new LogBuffer(), sys) { ReconnectToastDelay = TimeSpan.Zero, AutoConnectRetryDelay = TimeSpan.Zero, ResumeSettleDelay = TimeSpan.Zero };
        await vm.StartAsync();
        disc.Add(Dev());
        var row = vm.Devices.First();
        row.IsOn = true;
        await vm.WhenIdleAsync();
        Assert.Equal(DeviceUiState.Connected, row.State);
        return (vm, rx, sys, row);
    }

    [Fact]
    public async Task A_connected_link_with_a_dead_capture_is_shown_as_capture_lost_not_connected()
    {
        var (vm, rx, _, row) = await Connected();
        rx.Set(new EngineHealth(EngineState.CaptureLost, "default output device changed", Array.Empty<string>()));
        Assert.Equal(DeviceUiState.NoAudio, row.State);
        Assert.Contains("Capture lost", row.StatusText);
        Assert.False(vm.IsStreaming);
        Assert.Contains("Capture lost", vm.Summary);
        rx.Set(new EngineHealth(EngineState.Streaming, null, Array.Empty<string>()));
        Assert.Equal(DeviceUiState.Connected, row.State);
        Assert.True(vm.IsStreaming);
        Assert.Contains("Streaming", vm.Summary);
    }

    [Fact]
    public async Task A_silent_receiver_and_a_paused_stream_each_have_their_own_state()
    {
        var (vm, rx, _, row) = await Connected();
        rx.Set(new EngineHealth(EngineState.ReceiverNotResponding, null, new[] { row.Key }));
        Assert.Equal(DeviceUiState.NotResponding, row.State);
        Assert.Contains("Receiver not responding", vm.Summary);
        rx.Set(new EngineHealth(EngineState.Paused, null, Array.Empty<string>()));
        Assert.Equal(DeviceUiState.Paused, row.State);
        Assert.Contains("Paused", vm.Summary);
        Assert.False(vm.IsStreaming);
    }

    [Fact]
    public async Task Display_on_unlock_and_session_changes_ask_the_engine_to_verify_everything_and_are_all_recorded()
    {
        var (vm, rx, sys, _) = await Connected();
        sys.Power(PowerEvents.DisplayOff);
        Assert.Empty(rx.Wakes);
        sys.Power(PowerEvents.DisplayOn);
        sys.Session("SessionLock");
        Assert.Single(rx.Wakes);
        sys.Session("SessionUnlock");
        sys.Session("RemoteConnect");
        sys.Power(PowerEvents.ResumeAutomatic); // a maintenance wake with nobody there: not a reason to rebuild
        sys.Power(PowerEvents.ResumeUser);
        Assert.Equal(new[] { "display on", "session SessionUnlock", "session RemoteConnect", "resume (user present)" }, rx.Wakes);
        Assert.Contains("display off", rx.Events);
        Assert.Contains("session SessionLock", rx.Events);
        var log = vm.SanitizedLogText();
        Assert.Contains("power: display off", log);
        Assert.Contains("session: SessionUnlock", log);
    }
}
