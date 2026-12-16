using System.Diagnostics;
using Kolonka.Audio;

namespace Kolonka.AppCore.Services;

/// <summary>Realtime 440 Hz test tone as an <see cref="IAudioSource"/>; a diagnostic source choice that does not depend on what the PC plays.</summary>
public sealed class ToneSource : IAudioSource
{
    public const string SourceId = "kolonka:test-tone";
    private readonly Stopwatch _clock = new();
    private double _phase;
    private long _n;
    private uint _ts = (uint)Random.Shared.Next();

    public AudioSourceState State { get; private set; } = AudioSourceState.Stopped;
    public AudioDeviceInfo? CurrentDevice { get; private set; }
    public event EventHandler? FramesAvailable { add { } remove { } }
    public event EventHandler<string>? StatusChanged;
    public long DroppedFrames => 0;

    public void Start(string? deviceId = null)
    {
        _clock.Restart(); _n = 0;
        State = AudioSourceState.Running;
        CurrentDevice = new AudioDeviceInfo(SourceId, "Test tone", false);
        StatusChanged?.Invoke(this, "Test tone started");
    }

    public void Stop() { _clock.Stop(); State = AudioSourceState.Stopped; CurrentDevice = null; }

    public bool TryRead(out AudioFrame frame) { frame = default!; return false; }

    public async ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default)
    {
        var due = TimeSpan.FromTicks(AudioFormat.FrameDuration.Ticks * (_n + 1)) - _clock.Elapsed;
        if (due > TimeSpan.Zero) await Task.Delay(due, ct).ConfigureAwait(false);
        var pcm = new byte[AudioFormat.FrameBytes];
        double fade = Math.Min(1.0, _n * AudioFormat.FrameDuration.TotalSeconds / 0.5), step = 2 * Math.PI * 440 / AudioFormat.SampleRate;
        int peak = 0;
        for (int s = 0; s < AudioFormat.FrameSamples; s++)
        {
            short v = (short)(Math.Sin(_phase) * 0.3 * fade * short.MaxValue);
            _phase += step;
            peak = Math.Max(peak, Math.Abs((int)v));
            pcm[s * 4] = pcm[s * 4 + 2] = (byte)(v & 0xFF);
            pcm[s * 4 + 1] = pcm[s * 4 + 3] = (byte)((v >> 8) & 0xFF);
        }
        var f = new AudioFrame(pcm, _ts, peak, false);
        _ts += AudioFormat.FrameSamples; _n++;
        return f;
    }

    public void Dispose() => Stop();
}
