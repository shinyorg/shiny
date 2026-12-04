using System.Buffers.Binary;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.AirPlay.Protocol;
using Xunit;

namespace Shiny.AirPlay.Tests.Core;


/// <summary>
/// Our sender streaming to our receiver over real loopback sockets - RTSP, RTP, ALAC and (optionally) the
/// RSA/AES path and digest passwords, end to end.
/// </summary>
public class LoopbackTests
{
    static async Task<(IAirPlayReceiverHost Host, AirPlayReceiver Receiver)> StartReceiver(string? password = null)
    {
        var receiver = new AirPlayReceiver(new FakePlatform(), new FakeMdns(), NullLoggerFactory.Instance);
        var host = await receiver.Start(new AirPlayReceiverOptions("Loopback")
        {
            Playback = AirPlayPlaybackMode.Manual,
            BufferLatency = TimeSpan.FromMilliseconds(250),
            Password = password
        });
        return (host, receiver);
    }


    static AirPlayDevice DeviceFor(IAirPlayReceiverHost host, string et) => new()
    {
        Id = "AA:BB:CC:DD:EE:01",
        Name = host.Name,
        Addresses = [IPAddress.Loopback],
        RaopPort = host.Port,
        SupportsAudio = true,
        TxtRecords = new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [AirPlayDeviceParser.RaopService] = new Dictionary<string, string> { ["et"] = et }
        }
    };


    /// <summary>A stereo ramp where every frame is unique, so we can find exactly where the receiver's audio lines up.</summary>
    static byte[] Ramp(int frames, int offset)
    {
        var pcm = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            var v = (short)((i + offset) % 30000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), v);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2), (short)-v);
        }
        return pcm;
    }


    [Theory]
    [InlineData("0", null)]
    [InlineData("1", null)]
    [InlineData("0,1", "secret")]
    public async Task Sender_Streams_To_Receiver(string et, string? password)
    {
        var (host, _) = await StartReceiver(password);
        await using var _h = host;
        var sender = new AirPlaySender(new FakePlatform(), new FakeMdns(), new MemoryCredentialStore(), NullLoggerFactory.Instance);
        await using var _s = sender;

        var started = new TaskCompletionSource<IAirPlayIncomingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SessionStarted += (_, s) => started.TrySetResult(s);

        var session = await sender.Connect(DeviceFor(host, et), new AirPlayConnectOptions { Protocol = AirPlayProtocol.Raop, Password = password });
        Assert.Equal(AirPlayProtocol.Raop, session.Protocol);
        var incoming = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new List<byte>();
        var reader = Task.Run(async () =>
        {
            await foreach (var frame in incoming.ReadAudio(cts.Token))
            {
                received.AddRange(frame.Pcm.ToArray());
                if (received.Count > 44100 * 4)
                    return;
            }
        });

        // two seconds of ramp, written as an app would
        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 20 && !cts.IsCancellationRequested; i++)
                await session.Write(Ramp(4410, i * 4410), cts.Token);
        });

        await reader.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Task.WhenAny(writer, Task.Delay(1000));

        // skip leading silence, then the ramp must come through bit-exact
        var bytes = received.ToArray();
        var start = FindFirstNonSilent(bytes);
        Assert.True(start >= 0, "no audio arrived");
        var first = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start));
        var frames = Math.Min(20000, (bytes.Length - start) / 4);
        for (var i = 0; i < frames; i++)
        {
            var l = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start + i * 4));
            var r = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start + i * 4 + 2));
            Assert.Equal((short)((first + i) % 30000), l);
            Assert.Equal((short)-l, r);
        }

        await session.DisposeAsync();
        Assert.Equal(AirPlaySessionState.Disconnected, session.State);
    }


    [Fact]
    public async Task WrongPassword_Throws()
    {
        var (host, _) = await StartReceiver("right");
        await using var _h = host;
        var sender = new AirPlaySender(new FakePlatform(), new FakeMdns(), new MemoryCredentialStore(), NullLoggerFactory.Instance);
        await using var _s = sender;

        await Assert.ThrowsAsync<AirPlayAuthenticationException>(() =>
            sender.Connect(DeviceFor(host, "0"), new AirPlayConnectOptions { Protocol = AirPlayProtocol.Raop, Password = "wrong" }));
    }


    [Fact]
    public async Task Volume_And_Metadata_Reach_Receiver()
    {
        var (host, _) = await StartReceiver();
        await using var _h = host;
        var sender = new AirPlaySender(new FakePlatform(), new FakeMdns(), new MemoryCredentialStore(), NullLoggerFactory.Instance);
        await using var _s = sender;

        var started = new TaskCompletionSource<IAirPlayIncomingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SessionStarted += (_, s) => started.TrySetResult(s);
        var session = await sender.Connect(DeviceFor(host, "0"));
        var incoming = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var volume = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadata = new TaskCompletionSource<AirPlayMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        incoming.VolumeChanged += (_, v) => volume.TrySetResult(v);
        incoming.MetadataChanged += (_, m) => metadata.TrySetResult(m);

        await session.SetVolume(0.75);
        await session.SetMetadata(new AirPlayMetadata { Title = "Title", Artist = "Artist" });

        Assert.Equal(0.75, await volume.Task.WaitAsync(TimeSpan.FromSeconds(5)), 3);
        var m = await metadata.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Title", m.Title);
        Assert.Equal("Artist", m.Artist);

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SessionEnded += (_, _) => ended.TrySetResult();
        await session.DisposeAsync();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(host.CurrentSession);
    }


    [Fact]
    public async Task ReceiverAdvertises_RaopTxt()
    {
        var mdns = new FakeMdns();
        var receiver = new AirPlayReceiver(new FakePlatform(), mdns, NullLoggerFactory.Instance);
        await using var host = await receiver.Start(new AirPlayReceiverOptions("Living Room") { Playback = AirPlayPlaybackMode.Manual });

        var reg = Assert.Single(mdns.Published);
        Assert.Equal("_raop._tcp", reg.ServiceType);
        Assert.EndsWith("@Living Room", reg.InstanceName);
        Assert.Equal("0,1", reg.TxtRecords!["et"]);
        Assert.Equal(AirPlayReceiverState.Advertising, receiver.State);
        Assert.Equal("Living Room", host.Name);
    }


    static int FindFirstNonSilent(byte[] pcm)
    {
        for (var i = 0; i + 3 < pcm.Length; i += 4)
        {
            if (pcm[i] != 0 || pcm[i + 1] != 0)
                return i;
        }
        return -1;
    }
}
