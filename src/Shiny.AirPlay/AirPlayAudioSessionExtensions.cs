using System.Buffers;

namespace Shiny.AirPlay;


/// <summary>Helpers for <see cref="IAirPlayAudioSession"/>.</summary>
public static class AirPlayAudioSessionExtensions
{
    /// <summary>
    /// Pumps a raw PCM stream (signed 16-bit little-endian, 44.1 kHz, stereo, interleaved) into the session
    /// until the stream ends or the token is cancelled. Paced in real time by <see cref="IAirPlayAudioSession.Write"/>.
    /// </summary>
    public static async Task CopyFrom(this IAirPlayAudioSession session, Stream pcm, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(pcm);

        var buffer = ArrayPool<byte>.Shared.Rent(session.Format.BytesPerSecond / 10);
        try
        {
            int read;
            while ((read = await pcm.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                await session.Write(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
