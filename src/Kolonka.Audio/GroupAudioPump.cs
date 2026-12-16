using Kolonka.Audio.Encoding;
using Kolonka.Core.Streaming;

namespace Kolonka.Audio;

/// <summary>Reads frames from an audio source, encodes each once and fans the result out through a <see cref="StreamGroup"/>.</summary>
public static class GroupAudioPump
{
    /// <summary>Runs until <paramref name="ct"/> is cancelled. The source must already be started.</summary>
    public static async Task RunAsync(IAudioSource source, IAudioEncoder encoder, StreamGroup group, CancellationToken ct)
    {
        var enc = new byte[encoder.MaxEncodedSize];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var f = await source.ReadAsync(ct).ConfigureAwait(false);
                int n = encoder.Encode(f.Pcm, enc);
                group.SendFrame(enc.AsSpan(0, n));
            }
        }
        catch (OperationCanceledException) { }
    }
}
