using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// Receiver speaker output on Linux. pa_simple_write blocks while the server buffer is full, which paces playout.
/// Every call that uses the handle holds the gate, so Stop cannot free it under a Write or Flush in progress (Stop
/// waits at most for one blocked write, a fraction of the 150 ms buffer).
/// </summary>
internal sealed class PulseAudioOutput(ILogger logger) : IAudioOutput
{
    readonly object gate = new();
    IntPtr handle;
    byte[] scratch = Array.Empty<byte>();
    double volume = 1;


    public void Start(AirPlayAudioFormat format)
    {
        lock (this.gate)
        {
            if (this.handle == IntPtr.Zero)
                this.handle = PulseSimple.Open(PulseSimple.StreamPlayback, null, "AirPlay", format, TimeSpan.FromMilliseconds(150));
        }
    }


    public unsafe void Write(ReadOnlySpan<byte> pcm)
    {
        lock (this.gate)
        {
            if (this.handle == IntPtr.Zero)
                return;

            if (this.scratch.Length < pcm.Length)
                this.scratch = new byte[pcm.Length];

            var buffer = this.scratch.AsSpan(0, pcm.Length);
            pcm.CopyTo(buffer);
            AudioConvert.ApplyGain(buffer, this.volume);

            fixed (byte* p = buffer)
            {
                if (PulseSimple.Write(this.handle, p, (nuint)buffer.Length, out var error) < 0)
                    NetAirPlayLog.PulseWriteFailed(logger, PulseSimple.Describe(error));
            }
        }
    }


    public void SetVolume(double volume) => this.volume = Math.Clamp(volume, 0, 1);


    public void Flush()
    {
        lock (this.gate)
        {
            if (this.handle != IntPtr.Zero)
                PulseSimple.Flush(this.handle, out _);
        }
    }


    public void Stop()
    {
        lock (this.gate)
        {
            if (this.handle != IntPtr.Zero)
            {
                PulseSimple.Free(this.handle);
                this.handle = IntPtr.Zero;
            }
        }
    }


    public void Dispose() => this.Stop();
}
