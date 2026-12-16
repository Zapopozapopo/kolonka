using System.Threading.Channels;

namespace Kolonka.Audio;

/// <summary>
/// Thread-safe bounded FIFO of <see cref="AudioFrame"/>s with an async pull API. When full, the oldest frame is
/// dropped (a realtime source must never block the capture thread) and counted in <see cref="DroppedFrames"/>.
/// </summary>
public sealed class FrameBuffer
{
    private readonly Channel<AudioFrame> _ch;
    private long _dropped;

    public FrameBuffer(int capacityFrames = 512)
    {
        if (capacityFrames < 1) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        Capacity = capacityFrames;
        _ch = Channel.CreateBounded<AudioFrame>(new BoundedChannelOptions(capacityFrames)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false, SingleWriter = false,
        }, _ => Interlocked.Increment(ref _dropped));
    }

    public int Capacity { get; }
    public int Count => _ch.Reader.Count;
    public long DroppedFrames => Interlocked.Read(ref _dropped);

    public void Write(AudioFrame frame) => _ch.Writer.TryWrite(frame);
    public bool TryRead(out AudioFrame frame) => _ch.Reader.TryRead(out frame!);
    public ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default) => _ch.Reader.ReadAsync(ct);

    /// <summary>Discards queued frames (e.g. on reconnect); returns how many were removed.</summary>
    public int Clear()
    {
        int n = 0;
        while (_ch.Reader.TryRead(out _)) n++;
        return n;
    }

    /// <summary>Marks the buffer complete: pending frames drain, then ReadAsync throws ChannelClosedException.</summary>
    public void Complete() => _ch.Writer.TryComplete();
}
