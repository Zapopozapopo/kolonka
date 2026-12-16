using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Kolonka.Audio;

public enum DeviceNotificationKind { DefaultChanged, StateChanged, Added, Removed }

/// <summary>An audio-endpoint change reported by Windows (default output switched, device unplugged / re-added / disabled).</summary>
public sealed record DeviceNotification(DeviceNotificationKind Kind, string? DeviceId, string Detail);

/// <summary>A render endpoint as the capture sees it.</summary>
public sealed record CaptureEndpoint(string Id, string Name, bool Active);

public delegate void CaptureDataHandler(ReadOnlySpan<byte> data);

/// <summary>One running loopback capture of one endpoint (thin wrapper so the supervising logic can be tested without audio hardware).</summary>
public interface ICaptureSession : IDisposable
{
    PcmInputFormat Format { get; }
    string FormatText { get; }
    /// <summary>Every wake-up of the device on the capture thread. An empty buffer is a heartbeat ("device alive, nothing playing").</summary>
    event CaptureDataHandler? Data;
    /// <summary>The device stopped by itself (unplugged, invalidated, audio service restarted). Null exception = clean end.</summary>
    event Action<Exception?>? Stopped;
    void Start();
    void Stop();
}

/// <summary>Windows audio endpoints as the capture needs them. The real one is NAudio/WASAPI; tests fake it.</summary>
public interface ICaptureBackend : IDisposable
{
    /// <summary>Id of the current default render endpoint; null when there is none. May throw while the audio service is down.</summary>
    string? GetDefaultRenderId();
    /// <summary>The endpoint with this id, or null when it does not exist (any more).</summary>
    CaptureEndpoint? GetEndpoint(string id);
    ICaptureSession Open(string id);
    /// <summary>Peak (0..1) of what the endpoint is rendering right now (its meter), or null when unknown. Loopback should see roughly the same signal; zero captured against a live meter means the capture client is deaf.</summary>
    double? GetEndpointPeak(string id) => null;
    /// <summary>Raised on a COM thread; subscribers must only signal.</summary>
    event Action<DeviceNotification>? Notification;
    /// <summary>Drops and re-creates the underlying enumerator (a restarted audio service can leave it unusable).</summary>
    void Reset();
}

/// <summary>Decisions of the capture supervisor, pure so they are testable with fake times.</summary>
public static class CaptureLiveness
{
    /// <summary>The device used to call back and then went quiet: it is wedged (device reset, driver or USB stack stall) even though no error was raised.</summary>
    public static string? Stall(TimeSpan now, long callbacks, TimeSpan lastCallback, TimeSpan stall) =>
        callbacks > 0 && now - lastCallback > stall ? $"no capture callbacks for {(now - lastCallback).TotalSeconds:0.#} s (device stalled)" : null;

    /// <summary>Whether the endpoint being captured is still the right one. Null = fine.</summary>
    public static string? Endpoint(bool followDefault, string currentId, string? defaultId, CaptureEndpoint? endpoint)
    {
        if (endpoint == null) return "output device was removed";
        if (!endpoint.Active) return "output device is no longer active";
        if (followDefault && defaultId == null) return "there is no default output device";
        if (followDefault && defaultId != currentId) return "default output device changed";
        return null;
    }
}

/// <summary>Health of a capture source for the supervisor and the health log.</summary>
public sealed record AudioSourceHealth
{
    public static AudioSourceHealth Unknown { get; } = new();
    /// <summary>Time since the device last called back in this capture session; -1 = not yet.</summary>
    public double CallbackAgeMs { get; init; } = -1;
    /// <summary>Time since the device last delivered real audio (not an empty heartbeat); -1 = never.</summary>
    public double DataAgeMs { get; init; } = -1;
    public long Callbacks { get; init; }
    /// <summary>Capture restarts since the source started (device change, stall, device lost).</summary>
    public long Restarts { get; init; }
    /// <summary>Gaps over 120 ms between two device callbacks since the source started (device or driver stalls).</summary>
    public long LateCallbacks { get; init; }
    public string? LastRestartReason { get; init; }
    /// <summary>How long the source has been without a working capture (0 while running).</summary>
    public double DownMs { get; init; }
    public string? Problem { get; init; }
    /// <summary>Peak (0..1) of real audio captured during the last endpoint-poll window, and of the endpoint's own meter in the same window (-1 = unknown).</summary>
    public double CapturedPeak { get; init; }
    public double EndpointPeak { get; init; } = -1;
    /// <summary>Restarts caused by "meter shows signal but nothing was captured".</summary>
    public long DeafRestarts { get; init; }
}

/// <summary>NAudio/WASAPI implementation of <see cref="ICaptureBackend"/>.</summary>
public sealed class NAudioCaptureBackend : ICaptureBackend, IMMNotificationClient
{
    private MMDeviceEnumerator _enumerator;
    private readonly object _lock = new();
    private volatile bool _eventDriven;
    private readonly bool _mmcss;
    private bool _disposed;

    public NAudioCaptureBackend(bool eventDriven = true, bool mmcss = true)
    {
        _eventDriven = eventDriven; _mmcss = mmcss;
        _enumerator = new MMDeviceEnumerator();
        _enumerator.RegisterEndpointNotificationCallback(this);
    }

    public event Action<DeviceNotification>? Notification;

    public string? GetDefaultRenderId()
    {
        try { using var d = Enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); return d.ID; }
        catch (System.Runtime.InteropServices.COMException) { return null; } // no render device at all
    }

    private MMDeviceEnumerator Enumerator { get { lock (_lock) return _enumerator; } }

    public double? GetEndpointPeak(string id)
    {
        try { using var d = Enumerator.GetDevice(id); return d.AudioMeterInformation.MasterPeakValue; }
        catch { return null; }
    }

    public CaptureEndpoint? GetEndpoint(string id)
    {
        try { using var d = Enumerator.GetDevice(id); return new CaptureEndpoint(d.ID, d.FriendlyName, d.State == DeviceState.Active); }
        catch (System.Runtime.InteropServices.COMException) { return null; }
        catch (ArgumentException) { return null; }
    }

    public ICaptureSession Open(string id)
    {
        var dev = Enumerator.GetDevice(id);
        try
        {
            WasapiCapture cap = _eventDriven ? new EventLoopbackCapture(dev) : new WasapiLoopbackCapture(dev);
            return new NAudioSession(cap, dev, _mmcss, _eventDriven, () => _eventDriven = false);
        }
        catch { dev.Dispose(); throw; }
    }

    public void Reset()
    {
        lock (_lock)
        {
            if (_disposed) return;
            try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
            try { _enumerator.Dispose(); } catch { }
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
    }

    // ---- IMMNotificationClient: COM threads ----
    private void Raise(DeviceNotificationKind k, string? id, string detail)
    {
        try { Notification?.Invoke(new DeviceNotification(k, id, detail)); } catch { }
    }

    void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role != Role.Communications) Raise(DeviceNotificationKind.DefaultChanged, defaultDeviceId, $"default {role} output is now {Short(defaultDeviceId)}");
    }
    void IMMNotificationClient.OnDeviceStateChanged(string deviceId, DeviceState newState) => Raise(DeviceNotificationKind.StateChanged, deviceId, $"device {Short(deviceId)} state: {newState}");
    void IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId) => Raise(DeviceNotificationKind.Added, pwstrDeviceId, $"device added: {Short(pwstrDeviceId)}");
    void IMMNotificationClient.OnDeviceRemoved(string deviceId) => Raise(DeviceNotificationKind.Removed, deviceId, $"device removed: {Short(deviceId)}");
    void IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    private static string Short(string? id) => id == null ? "?" : id.Length > 12 ? "…" + id[^12..] : id;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
            try { _enumerator.Dispose(); } catch { }
        }
    }

    private sealed class NAudioSession : ICaptureSession
    {
        private readonly WasapiCapture _cap;
        private readonly MMDevice _dev;
        private readonly bool _mmcss, _eventMode;
        private readonly Action _disableEvents;
        private bool _mm;

        public NAudioSession(WasapiCapture cap, MMDevice dev, bool mmcss, bool eventMode, Action disableEvents)
        {
            _cap = cap; _dev = dev; _mmcss = mmcss; _eventMode = eventMode; _disableEvents = disableEvents;
            Format = ToInputFormat(cap.WaveFormat);
            FormatText = $"{Format.SampleRate} Hz, {Format.Channels} ch, {Format.Kind}";
            cap.DataAvailable += (_, e) =>
            {
                if (!_mm) { _mm = true; if (_mmcss) PlatformTuning.EnterMmcss("Pro Audio"); } // first callback = on the capture thread
                Data?.Invoke(e.Buffer.AsSpan(0, e.BytesRecorded));
            };
            cap.RecordingStopped += (_, e) => Stopped?.Invoke(e.Exception);
        }

        public PcmInputFormat Format { get; }
        public string FormatText { get; }
        public event CaptureDataHandler? Data;
        public event Action<Exception?>? Stopped;

        public void Start()
        {
            try { _cap.StartRecording(); }
            catch (Exception ex) when (_eventMode)
            {
                _disableEvents();
                throw new InvalidOperationException($"event-driven capture failed ({ex.Message.Trim()}); falling back to polling", ex);
            }
        }

        public void Stop() { try { _cap.StopRecording(); } catch { } }

        public void Dispose()
        {
            try { _cap.Dispose(); } catch { }
            try { _dev.Dispose(); } catch { }
        }

        private static PcmInputFormat ToInputFormat(WaveFormat wf)
        {
            if (wf is WaveFormatExtensible ext) wf = ext.ToStandardWaveFormat();
            var kind = wf.Encoding switch
            {
                WaveFormatEncoding.IeeeFloat => PcmSampleKind.Float32,
                WaveFormatEncoding.Pcm when wf.BitsPerSample == 16 => PcmSampleKind.Int16,
                WaveFormatEncoding.Pcm when wf.BitsPerSample == 24 => PcmSampleKind.Int24,
                WaveFormatEncoding.Pcm when wf.BitsPerSample == 32 => PcmSampleKind.Int32,
                _ => throw new NotSupportedException($"Unsupported capture format {wf}"),
            };
            return new PcmInputFormat(wf.SampleRate, wf.Channels, kind);
        }
    }
}

/// <summary>
/// Loopback capture driven by the WASAPI buffer event (a callback every engine period, ~10 ms) instead of NAudio's timer-polled mode, which sleeps
/// half of the 100 ms buffer between reads and so delivers audio in ~50 ms bursts.
/// </summary>
internal sealed class EventLoopbackCapture : WasapiCapture
{
    public EventLoopbackCapture(MMDevice device) : base(device, true, 50) { }
    protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback;
}
