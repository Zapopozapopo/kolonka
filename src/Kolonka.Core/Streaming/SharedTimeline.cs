using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Kolonka.Core.Streaming;

/// <summary>
/// One RTP timeline (RTP timestamp &lt;-&gt; NTP wall clock) that any number of receivers can share. Every receiver of a
/// <see cref="StreamGroup"/> gets the same RTP timestamp for the same audio frame and the same (rtp, ntp) pairs in its
/// sync packets, so they all schedule a given sample at the same instant of the sender's NTP clock (the sender is the NTP
/// master of every session). Per-device latency offsets are applied on top, in the sync packet only.
/// </summary>
public sealed class SharedTimeline
{
    readonly object _lock = new();
    readonly Func<ulong> _clock;
    readonly uint _startTs;
    uint _nextTs;
    bool _started;
    ulong _anchorNtp;
    uint _anchorTs;

    public int SampleRate { get; }
    public int SamplesPerFrame { get; }
    /// <summary>Times the timeline was moved forward to the wall clock because the producer stalled.</summary>
    public long GapsSkipped { get; private set; }

    /// <param name="clock">NTP clock; defaults to <see cref="Ntp.Now"/>. Tests inject a fake one.</param>
    /// <param name="startTs">First RTP timestamp; random when null.</param>
    public SharedTimeline(int sampleRate = 44100, int samplesPerFrame = 352, Func<ulong>? clock = null, uint? startTs = null)
    {
        SampleRate = sampleRate; SamplesPerFrame = samplesPerFrame;
        _clock = clock ?? Ntp.Now;
        _startTs = startTs ?? BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        _nextTs = _startTs;
    }

    /// <summary>
    /// How far the produced stream is behind (+) or ahead of (-) where the wall clock says it should be, in ms. A steadily growing value is clock
    /// drift between the capture device and the system clock: positive eventually causes a skipped gap (audible hole), negative makes the effective delay creep up.
    /// </summary>
    public double LagMs
    {
        get
        {
            lock (_lock)
            {
                if (!_started) return 0;
                double elapsed = Ntp.ToSeconds(_clock()) - Ntp.ToSeconds(_anchorNtp);
                uint expected = _anchorTs + (uint)(long)(elapsed * SampleRate);
                return unchecked((int)(expected - _nextTs)) * 1000.0 / SampleRate;
            }
        }
    }

    public bool Started { get { lock (_lock) return _started; } }

    /// <summary>RTP timestamp the next frame will get (the stream position a joining receiver should FLUSH to).</summary>
    public uint CurrentTs { get { lock (_lock) return _nextTs; } }

    /// <summary>
    /// Claims the RTP timestamp of the next frame. The first call anchors the timeline to the wall clock. If the producer stalled
    /// for more than 250 ms the timeline jumps to where the wall clock says it should be, so audio is never scheduled in the past.
    /// </summary>
    public uint NextFrame()
    {
        TryNextFrame(silent: false, out var ts);
        return ts;
    }

    /// <summary>Start skipping silent frames when the stream is this far AHEAD of the wall clock (ms).</summary>
    public double AheadStartMs { get; set; } = 40;
    /// <summary>...and stop again once the lead is back under this (ms).</summary>
    public double AheadStopMs { get; set; } = 12;
    /// <summary>Silent frames that were not sent because the stream was ahead of the wall clock (each one removes one frame of lead).</summary>
    public long AheadSkipped { get; private set; }
    bool _skipping;

    /// <summary>
    /// Claims the timestamp of the next frame, or returns false when this frame must NOT be sent.
    /// <para>The timeline is two-sided. Behind the wall clock by more than 250 ms (producer stalled) it jumps forward, as before. AHEAD of the
    /// wall clock (the receiver would hold the audio longer than the configured delay) it cannot jump back without confusing the receiver, but it
    /// can wait: a <paramref name="silent"/> frame is dropped without advancing the timestamp, so wall time catches up by one frame period per
    /// dropped frame and nothing audible is lost. Lead comes from clock-rate differences between the capture clock and the system clock (hours of
    /// drift) and from a stalled sender that then flushes a backlog of captured frames in a burst.</para>
    /// </summary>
    public bool TryNextFrame(bool silent, out uint ts)
    {
        lock (_lock)
        {
            var now = _clock();
            if (!_started) { _started = true; _anchorNtp = now; _anchorTs = _nextTs; }
            else
            {
                var resynced = Timeline.Resync(_anchorTs, _anchorNtp, now, _nextTs, SampleRate, SampleRate / 4);
                if (resynced != _nextTs) { _nextTs = resynced; GapsSkipped++; _skipping = false; }
                else
                {
                    double leadMs = LeadMsLocked(now);
                    if (leadMs > MaxLeadMs) MaxLeadMs = leadMs;
                    if (leadMs > AheadStartMs) _skipping = true; else if (leadMs < AheadStopMs) _skipping = false;
                    if (_skipping && silent) { AheadSkipped++; ts = 0; return false; }
                }
            }
            ts = _nextTs;
            _nextTs += (uint)SamplesPerFrame;
            return true;
        }
    }

    /// <summary>
    /// The producer dropped <paramref name="frames"/> captured frames (they were stale) instead of sending them: advance the stream position by the
    /// same amount so the frames that follow keep the timestamps of their real capture time. Without it the stream stays that far BEHIND the clock
    /// for good (nothing below the 250 ms resync threshold ever corrects it) and every later packet reaches the receiver late.
    /// </summary>
    public void Advance(int frames)
    {
        if (frames <= 0) return;
        lock (_lock) { if (_started) _nextTs += (uint)(frames * SamplesPerFrame); }
    }

    /// <summary>If the stream is more than <paramref name="thresholdMs"/> BEHIND the clock (a stall whose backlog has been flushed), moves it onto the clock. The frames sent late during the burst were already too late for the receiver; this stops every later frame being late too.</summary>
    public bool SnapIfBehind(double thresholdMs, out double behindMs)
    {
        lock (_lock)
        {
            behindMs = 0;
            if (!_started) return false;
            double lead = LeadMsLocked(_clock());
            if (-lead <= thresholdMs) return false;
            behindMs = -lead;
            double elapsed = Ntp.ToSeconds(_clock()) - Ntp.ToSeconds(_anchorNtp);
            _nextTs = _anchorTs + (uint)(long)(elapsed * SampleRate);
            GapsSkipped++;
            return true;
        }
    }

    /// <summary>Largest lead seen since the last <see cref="TakeMaxLeadMs"/> (ms, positive = stream ahead of the clock).</summary>
    public double MaxLeadMs { get; private set; }
    public double TakeMaxLeadMs() { lock (_lock) { var m = MaxLeadMs; MaxLeadMs = 0; return m; } }

    double LeadMsLocked(ulong now)
    {
        double elapsed = Ntp.ToSeconds(now) - Ntp.ToSeconds(_anchorNtp);
        uint expected = _anchorTs + (uint)(long)(elapsed * SampleRate);
        return unchecked((int)(_nextTs - expected)) * 1000.0 / SampleRate;
    }

    /// <summary>How far the stream is ahead of the wall clock right now (ms): the extra delay the receiver is holding on top of the configured one.</summary>
    public double LeadMs { get { lock (_lock) return _started ? LeadMsLocked(_clock()) : 0; } }

    /// <summary>RTP timestamp of the audio being produced at NTP time <paramref name="ntp"/>; false before the first frame.</summary>
    public bool TryRtpAt(ulong ntp, out uint rtp)
    {
        lock (_lock)
        {
            if (!_started) { rtp = 0; return false; }
            rtp = _anchorTs + (uint)(long)((Ntp.ToSeconds(ntp) - Ntp.ToSeconds(_anchorNtp)) * SampleRate);
            return true;
        }
    }

    /// <summary>
    /// Content of a sync packet for one receiver: (RTP timestamp that should be audible at <paramref name="ntp"/>, RTP timestamp being produced).
    /// The playout delay is <paramref name="latencySeconds"/> plus the device's <paramref name="offsetSeconds"/>; a positive offset delays
    /// that device (it plays the same sample later), a negative one advances it.
    /// </summary>
    public bool TrySyncPoint(ulong ntp, double latencySeconds, double offsetSeconds, out uint rtpAudible, out uint rtpNow)
    {
        rtpAudible = 0;
        if (!TryRtpAt(ntp, out rtpNow)) return false;
        rtpAudible = rtpNow - (uint)(long)Math.Round(Math.Max(StreamGroup.MinLatencySeconds, latencySeconds + offsetSeconds) * SampleRate);
        return true;
    }
}
