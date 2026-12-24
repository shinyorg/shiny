using System.Net;
using System.Text;
using Shiny.AirPlay.Infrastructure;
using Shiny.AirPlay.Protocol;
using Shiny.AirPlay.Protocol.Dacp;
using Shiny.AirPlay.Protocol.Receiver;
using Shiny.AirPlay.Protocol.Rtsp;
using Xunit;

namespace Shiny.AirPlay.Tests.Core;


public class ProtocolHelperTests
{
    [Fact]
    public async Task Rtsp_RoundTrip_OverStream()
    {
        var request = RtspMessage.Request("SET_PARAMETER", "rtsp://10.0.0.1/123").WithBody("volume: -15.000000\r\n", "text/parameters");
        request.Headers["CSeq"] = "7";

        var stream = new MemoryStream(request.Serialize().Concat(request.Serialize()).ToArray());
        var ep = new IPEndPoint(IPAddress.Loopback, 1);
        await using var connection = new RtspConnection(stream, ep, ep);

        for (var i = 0; i < 2; i++)
        {
            var read = await connection.Read(CancellationToken.None);
            Assert.NotNull(read);
            Assert.True(read.IsRequest);
            Assert.Equal("SET_PARAMETER", read.Method);
            Assert.Equal(7, read.CSeq);
            Assert.Equal("volume: -15.000000\r\n", read.BodyText);
        }
        Assert.Null(await connection.Read(CancellationToken.None));
    }


    [Fact]
    public async Task Rtsp_ParsesResponse()
    {
        var bytes = Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 3\r\nAudio-Latency: 11025\r\nContent-Length: 0\r\n\r\n");
        var ep = new IPEndPoint(IPAddress.Loopback, 1);
        await using var connection = new RtspConnection(new MemoryStream(bytes), ep, ep);
        var response = await connection.Read(CancellationToken.None);
        Assert.NotNull(response);
        Assert.False(response.IsRequest);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("11025", response.Headers["audio-latency"]);
    }


    [Theory]
    [InlineData(0.0, -144.0)]
    [InlineData(1.0, 0.0)]
    [InlineData(0.5, -15.0)]
    public void Volume_ToDecibels(double volume, double db) => Assert.Equal(db, Dmap.ToDecibels(volume), 3);


    [Fact]
    public void Volume_RoundTrips() => Assert.Equal(0.25, Dmap.FromDecibels(Dmap.ToDecibels(0.25)), 6);


    [Fact]
    public void Dmap_RoundTrips()
    {
        var bytes = Dmap.EncodeTrack(new AirPlayMetadata { Title = "Song", Artist = "Band", Album = "Record" });
        var metadata = Dmap.ToMetadata(Dmap.Decode(bytes), null);
        Assert.NotNull(metadata);
        Assert.Equal("Song", metadata.Title);
        Assert.Equal("Band", metadata.Artist);
        Assert.Equal("Record", metadata.Album);
    }


    [Fact]
    public void Dmap_DeepNesting_DoesNotOverflow()
    {
        // 200,000 nested "mlit" containers (1.6 MB) used to recurse once per level and crash the process
        const int levels = 200_000;
        var bytes = new byte[levels * 8];
        for (var i = 0; i < levels; i++)
        {
            Encoding.ASCII.GetBytes("mlit", bytes.AsSpan(i * 8, 4));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(i * 8 + 4), bytes.Length - (i + 1) * 8);
        }
        Assert.Empty(Dmap.Decode(bytes));
    }


    [Fact]
    public void Dmap_NestingUpToMaxDepth_IsRead()
    {
        var bytes = Dmap.Item("minm", Encoding.UTF8.GetBytes("Song"));
        for (var i = 0; i < Dmap.MaxDepth; i++)
            bytes = Dmap.Item("mlit", bytes);

        Assert.Equal("Song", Encoding.UTF8.GetString(Dmap.Decode(bytes)["minm"]));
        Assert.False(Dmap.Decode(Dmap.Item("mlit", bytes)).ContainsKey("minm"));
    }


    [Fact]
    public void Sdp_Parses()
    {
        var sdp = RaopSdp.Parse("v=0\r\nm=audio 0 RTP/AVP 96\r\na=rtpmap:96 AppleLossless\r\na=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100\r\na=aesiv:AAECAwQFBgcICQoLDA0ODw\r\n");
        Assert.Equal("AppleLossless", sdp.Codec);
        Assert.Equal("96 352 0 16 40 10 14 2 255 0 0 44100", sdp.Fmtp);
        Assert.Equal(Enumerable.Range(0, 16).Select(x => (byte)x).ToArray(), sdp.AesIv);
    }


    [Fact]
    public void Progress_Parses()
    {
        var p = RaopReceiverServer.IncomingSession.ParseProgress("1000/45100/442000", 44100);
        Assert.NotNull(p);
        Assert.Equal(1.0, p.Position.TotalSeconds, 3);
        Assert.Equal(10.0, p.Duration.TotalSeconds, 3);
    }


    [Fact]
    public void Dacp_CommandsRoundTrip()
    {
        foreach (var command in Enum.GetValues<AirPlayRemoteCommand>())
            Assert.Equal(command, DacpServer.ParseCommand(DacpServer.CommandPath(command)));
    }


    [Fact]
    public void PcmRing_WrapsAndOverwrites()
    {
        var ring = new PcmRing(8);
        Assert.Equal(6, ring.TryWrite(new byte[] { 1, 2, 3, 4, 5, 6 }));
        var read = new byte[4];
        Assert.True(ring.TryReadExact(read));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, read);

        Assert.Equal(6, ring.TryWrite(new byte[] { 7, 8, 9, 10, 11, 12, 13 }));   // 2 left + 6 = full
        ring.WriteOverwrite(new byte[] { 14, 15 });                                // drops the oldest two (5, 6)
        var all = new byte[8];
        Assert.True(ring.TryReadExact(all));
        Assert.Equal(new byte[] { 7, 8, 9, 10, 11, 12, 14, 15 }, all);
    }


    [Fact]
    public void Resampler_48k_To_44k1_KeepsLength()
    {
        var resampler = new StereoResampler(48000, 44100);
        var total = 0;
        var input = new float[480 * 2];   // 10 ms chunks
        var output = new float[resampler.MaxOutputFrames(480) * 2];
        for (var i = 0; i < 100; i++)
            total += resampler.Process(input, output) / 2;

        Assert.InRange(total, 44100 - 2, 44100 + 2);
    }


    [Fact]
    public async Task FileStore_PersistsIdentityAndPairings()
    {
        var path = Path.Combine(Path.GetTempPath(), "shiny-airplay-test-" + Guid.NewGuid().ToString("N"), "c.json");
        try
        {
            var store = new FileAirPlayCredentialStore(path);
            var identity = await store.GetOrCreateIdentity();
            await store.Set(new AirPlayPairingCredentials("AA:BB", "dev", new byte[] { 1, 2, 3 }));

            var reopened = new FileAirPlayCredentialStore(path);
            var identity2 = await reopened.GetOrCreateIdentity();
            Assert.Equal(identity.PairingId, identity2.PairingId);
            Assert.Equal(identity.PrivateKey, identity2.PrivateKey);
            var c = await reopened.Get("aa:bb");
            Assert.NotNull(c);
            Assert.Equal("dev", c.DevicePairingId);

            await reopened.Remove("AA:BB");
            Assert.Null(await new FileAirPlayCredentialStore(path).Get("AA:BB"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }


    [Fact]
    public async Task FileStore_KeepsTheKeyOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            return;

        var folder = Path.Combine(Path.GetTempPath(), "shiny-airplay-test-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "store", "c.json");
        try
        {
            await new FileAirPlayCredentialStore(path).GetOrCreateIdentity();
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(path)!));

            // a file an earlier version left world-readable is tightened when it is opened
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            await new FileAirPlayCredentialStore(path).GetOrCreateIdentity();
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
