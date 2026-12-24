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
    Run? run;

    public event EventHandler<Exception?>? Ended;


    public Task Start(Action<ReadOnlySpan<byte>> onPcm, CancellationToken ct)
    {
        if (this.run is { Active: true })
            return Task.CompletedTask;

        var handle = PulseSimple.Open(PulseSimple.StreamRecord, PulseSimple.DefaultMonitor, "AirPlay system audio", AirPlayAudioFormat.Default, TimeSpan.FromMilliseconds(20));
        var run = new Run();
        this.run = run;
        this.thread = new Thread(() => this.Loop(run, handle, onPcm)) { IsBackground = true, Name = "AirPlay Pulse capture" };
        this.thread.Start();
        return Task.CompletedTask;
    }


    /// <summary>
    /// The capture thread owns the handle and frees it once its last read has returned. Each start gets its own
    /// <see cref="Run"/>, so a thread still stuck in a read after Stop never picks up a later start's flag.
    /// </summary>
    unsafe void Loop(Run run, IntPtr handle, Action<ReadOnlySpan<byte>> onPcm)
    {
        var buffer = new byte[352 * 4];
        Exception? failure = null;
        fixed (byte* p = buffer)
        {
            while (run.Active)
            {
                if (PulseSimple.Read(handle, p, (nuint)buffer.Length, out var error) < 0)
                {
                    failure = new AirPlayException($"PulseAudio capture failed - {PulseSimple.Describe(error)}");
                    run.Active = false;
                }
                else if (run.Active)
                {
                    onPcm(buffer);
                }
            }
        }
        PulseSimple.Free(handle);

        if (failure != null)
        {
            NetAirPlayLog.PulseCaptureFailed(logger, failure);
            this.Ended?.Invoke(this, failure);
        }
    }


    public Task Stop()
    {
        // the capture thread frees the handle when its read returns - freeing it here could pull it out from under
        // a pa_simple_read that a stalled sound server keeps blocked for longer than we wait
        if (this.run != null)
            this.run.Active = false;

        if (this.thread != null && Thread.CurrentThread != this.thread)
            this.thread.Join(TimeSpan.FromSeconds(1));

        return Task.CompletedTask;
    }


    public async ValueTask DisposeAsync() => await this.Stop().ConfigureAwait(false);


    sealed class Run
    {
        public volatile bool Active = true;
    }
}
