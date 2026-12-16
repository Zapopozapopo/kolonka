namespace Kolonka.Core.Streaming;

/// <summary>
/// Backoff schedule of <see cref="ResilientStreamer"/>. A link that stayed up for at least <see cref="MinStable"/> and then dropped is
/// retried immediately and the backoff restarts; a link that dropped sooner (a receiver that accepts and then hangs up) or a failed attempt
/// waits 0.5 s, 1 s, 2 s ... up to 15 s, so a flapping receiver cannot cause a tight reconnect loop.
/// </summary>
public sealed class ReconnectPolicy
{
    public TimeSpan MinStable { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Initial { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan Max { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Random spread applied to each wait (0.2 = +-20 %) so several receivers that dropped together do not retry in lockstep. 0 = exact steps.</summary>
    public double Jitter { get; init; }
    TimeSpan? _next;


    /// <summary>The next backoff step that would be used.</summary>
    public TimeSpan Next => _next ?? Initial;

    /// <summary>The established link dropped after <paramref name="upTime"/>. Returns how long to wait before the next attempt.</summary>
    public TimeSpan OnDropped(TimeSpan upTime)
    {
        if (upTime >= MinStable) { _next = null; return TimeSpan.Zero; }
        return Step();
    }

    /// <summary>A connection attempt failed. Returns how long to wait before the next one.</summary>
    public TimeSpan OnAttemptFailed() => Step();

    TimeSpan Step()
    {
        var d = _next ?? Initial;
        _next = TimeSpan.FromTicks(Math.Min(d.Ticks * 2, Max.Ticks));
        return Jitter > 0 ? TimeSpan.FromTicks((long)(d.Ticks * (1 + Jitter * (Random.Shared.NextDouble() * 2 - 1)))) : d;
    }
}
