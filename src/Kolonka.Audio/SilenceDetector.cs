namespace Kolonka.Audio;

/// <summary>
/// Tracks runs of silent frames so a sender can pause transmission when nothing has been playing for a while
/// and resume on the first non-silent frame.
/// </summary>
public sealed class SilenceDetector
{
    private readonly int _hangFrames;
    private int _run;

    /// <param name="hangTime">How long continuous silence must last before <see cref="IsIdle"/> becomes true.</param>
    public SilenceDetector(TimeSpan hangTime)
    {
        _hangFrames = Math.Max(1, (int)Math.Ceiling(hangTime / AudioFormat.FrameDuration));
    }

    public int ConsecutiveSilentFrames => _run;
    public bool IsIdle => _run >= _hangFrames;

    /// <summary>Feeds a frame; returns the new <see cref="IsIdle"/> state.</summary>
    public bool Observe(AudioFrame frame)
    {
        _run = frame.IsSilent ? _run + 1 : 0;
        return IsIdle;
    }

    public void Reset() => _run = 0;
}
