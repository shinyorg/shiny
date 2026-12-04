using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// System audio on Linux: records the monitor of the default sink (everything the machine plays), already
/// converted by the sound server to s16le 44.1 kHz stereo.
/// </summary>
internal sealed class PulseMonitorCapture(ILogger logger) : ISystemAudioCapture
{
    Thread? thread;
    volatile bool running;
    IntPtr handle;

    public event EventHandler<Exception?>? Ended;


    public Task Start(Action<ReadOnlySpan<byte>> onPcm, CancellationToken ct)
    {
        if (this.running)
            return Task.CompletedTask;

        this.handle = PulseSimple.Open(PulseSimple.StreamRecord, PulseSimple.DefaultMonitor, "AirPlay system audio", AirPlayAudioFormat.Default, TimeSpan.FromMilliseconds(20));
        this.running = true;
        this.thread = new Thread(() => this.Loop(onPcm)) { IsBackground = true, Name = "AirPlay Pulse capture" };
        this.thread.Start();
        return Task.CompletedTask;
    }


    unsafe void Loop(Action<ReadOnlySpan<byte>> onPcm)
    {
        var buffer = new byte[352 * 4];
        Exception? failure = null;
        fixed (byte* p = buffer)
        {
            while (this.running)
            {
                if (PulseSimple.Read(this.handle, p, (nuint)buffer.Length, out var error) < 0)
                {
                    failure = new AirPlayException($"PulseAudio capture failed - {PulseSimple.Describe(error)}");
                    this.running = false;
                }
                else
                {
                    onPcm(buffer);
                }
            }
        }

        if (failure != null)
        {
            NetAirPlayLog.PulseCaptureFailed(logger, failure);
            this.Ended?.Invoke(this, failure);
        }
    }


    public Task Stop()
    {
        this.running = false;
        if (this.thread != null && Thread.CurrentThread != this.thread)
            this.thread.Join(TimeSpan.FromSeconds(1));

        if (this.handle != IntPtr.Zero)
        {
            PulseSimple.Free(this.handle);
            this.handle = IntPtr.Zero;
        }
        return Task.CompletedTask;
    }


    public async ValueTask DisposeAsync() => await this.Stop().ConfigureAwait(false);
}
