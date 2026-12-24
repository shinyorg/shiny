using Microsoft.Extensions.Logging.Abstractions;
using Shiny.AirPlay.Infrastructure;
using Shiny.AirPlay.Protocol;
using Xunit;

namespace Shiny.AirPlay.Tests.Core;


public class AudioSessionTests
{
    [Fact]
    public async Task SystemAudio_StartingWhileTheSessionCloses_IsStopped()
    {
        var capture = new GatedCapture();
        var platform = new FakePlatform
        {
            SenderCapabilities = AirPlaySenderCapabilities.AudioStreaming | AirPlaySenderCapabilities.SystemAudioCapture,
            CaptureFactory = () => capture
        };
        var transport = new FakeTransport();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new AirPlayAudioSession(
            new AirPlayDevice { Id = "AA:BB:CC:DD:EE:FF", Name = "Speaker" },
            transport,
            platform,
            null,
            NullLogger.Instance,
            _ => closed.TrySetResult()
        );

        // the consent dialog is up: Start hasn't returned when the device drops the session
        var start = session.StartSystemAudio();
        await capture.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        transport.RaiseClosed();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(transport.Disposed);

        capture.Allow();
        await Assert.ThrowsAsync<AirPlayException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(capture.Stopped);
        Assert.True(capture.Disposed);
        Assert.False(session.IsStreamingSystemAudio);
        Assert.Equal(0, platform.BackgroundWorkHeld);
    }


    sealed class GatedCapture : ISystemAudioCapture
    {
        readonly TaskCompletionSource allowed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }
        public event EventHandler<Exception?>? Ended { add { } remove { } }

        public void Allow() => this.allowed.TrySetResult();

        public async Task Start(Action<ReadOnlySpan<byte>> onPcm, CancellationToken ct)
        {
            this.Started.TrySetResult();
            await this.allowed.Task.ConfigureAwait(false);
        }

        public Task Stop()
        {
            this.Stopped = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            this.Disposed = true;
            return ValueTask.CompletedTask;
        }
    }


    sealed class FakeTransport : IAirPlayTransport
    {
        public AirPlayProtocol Protocol => AirPlayProtocol.Raop;
        public TimeSpan Latency => TimeSpan.FromSeconds(2);
        public string ActiveRemote => "1";
        public bool Disposed { get; private set; }
        public event EventHandler<Exception?>? Closed;

        public void RaiseClosed() => this.Closed?.Invoke(this, new IOException("keep-alive failed"));
        public void SendAudio(ReadOnlySpan<byte> pcm) { }
        public Task SetVolume(double volume, CancellationToken ct) => Task.CompletedTask;
        public Task SetMetadata(AirPlayMetadata metadata, CancellationToken ct) => Task.CompletedTask;
        public Task SetProgress(TimeSpan position, TimeSpan duration, CancellationToken ct) => Task.CompletedTask;
        public Task Flush(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            this.Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
