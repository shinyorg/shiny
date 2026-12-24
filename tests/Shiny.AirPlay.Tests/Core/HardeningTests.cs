using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.AirPlay.Protocol.Plist;
using Shiny.AirPlay.Protocol.Receiver;
using Shiny.AirPlay.Protocol.Rtsp;
using Xunit;

namespace Shiny.AirPlay.Tests.Core;


/// <summary>Malformed or hostile input from the network: SDP formats, RTSP framing and bodies, plist expansion, CSeq matching.</summary>
public class HardeningTests
{
    static readonly IPEndPoint Local = new(IPAddress.Loopback, 5000);
    static readonly IPEndPoint Remote = new(IPAddress.Loopback, 6000);


    // ---- SDP formats ----

    [Theory]
    [InlineData("a=rtpmap:96 L16/0/2")]
    [InlineData("a=rtpmap:96 L16/-44100/2")]
    [InlineData("a=rtpmap:96 L16/44100/0")]
    [InlineData("a=rtpmap:96 L16/44100/-1")]
    [InlineData("a=rtpmap:96 L16/44100/9")]
    [InlineData("a=rtpmap:96 L16/1000000/2")]
    [InlineData("a=rtpmap:96 AppleLossless\na=fmtp:96 352 0 16 40 10 14 2 255 0 0 0")]
    [InlineData("a=rtpmap:96 AppleLossless\na=fmtp:96 352 0 16 40 10 14 0 255 0 0 44100")]
    [InlineData("a=rtpmap:96 AppleLossless\na=fmtp:96 65536 0 16 40 10 14 2 255 0 0 44100")]
    public void Sdp_OutOfRangeFormat_IsRejected(string attributes)
    {
        var sdp = RaopSdp.Parse("v=0\r\n" + attributes.Replace("\n", "\r\n") + "\r\n");
        Assert.Throws<InvalidDataException>(() => sdp.ResolveFormat());
    }


    [Fact]
    public void Sdp_MalformedFmtp_IsRejected()
    {
        var sdp = RaopSdp.Parse("a=rtpmap:96 AppleLossless\r\na=fmtp:96 352 0 16\r\n");
        Assert.Throws<FormatException>(() => sdp.ResolveFormat());
    }


    [Fact]
    public void Sdp_UnknownCodec_IsNotSupported()
    {
        var sdp = RaopSdp.Parse("a=rtpmap:96 mpeg4-generic/44100/2\r\n");
        Assert.Throws<AirPlayNotSupportedException>(() => sdp.ResolveFormat());
    }


    [Theory]
    [InlineData("a=rtpmap:96 L16/44100/2", 44100, 2, 352)]
    [InlineData("a=rtpmap:96 L16/48000/1", 48000, 1, 352)]
    [InlineData("a=rtpmap:96 AppleLossless\na=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100", 44100, 2, 352)]
    [InlineData("a=rtpmap:96 AppleLossless\na=fmtp:96 4096 0 16 40 10 14 2 255 0 0 48000", 48000, 2, 4096)]
    public void Sdp_ValidFormat_Resolves(string attributes, int rate, int channels, int frames)
    {
        var (format, _, framesPerPacket) = RaopSdp.Parse(attributes.Replace("\n", "\r\n") + "\r\n").ResolveFormat();
        Assert.Equal(rate, format.SampleRate);
        Assert.Equal(channels, format.Channels);
        Assert.Equal(frames, framesPerPacket);
    }


    [Fact]
    public void RaopStream_BadFormat_ThrowsBeforeStarting()
    {
        var sdp = RaopSdp.Parse("a=rtpmap:96 L16/0/2\r\n");
        Assert.Throws<InvalidDataException>(() => new RaopStream(IPAddress.Loopback, 0, sdp, null, TimeSpan.Zero, NullLogger.Instance));
    }


    // ---- RTSP framing ----

    [Fact]
    public async Task Rtsp_ContentLengthOverCap_IsRejectedWithoutReadingTheBody()
    {
        var stream = new ScriptedStream(Encoding.ASCII.GetBytes("ANNOUNCE rtsp://x RTSP/1.0\r\nCSeq: 1\r\nContent-Length: 65537\r\n\r\n"), endWhenDrained: false);
        await using var connection = new RtspConnection(stream, Local, Remote) { MaxBodyBytes = 64 * 1024 };

        var ex = await Assert.ThrowsAsync<AirPlayException>(() => connection.Read(CancellationToken.None));
        Assert.Contains("out of range", ex.Message);
    }


    [Fact]
    public async Task Rtsp_LargeContentLength_ClosedEarly_Throws()
    {
        // a 16 MB Content-Length with 10 bytes behind it - fails on the close, having only buffered what arrived
        var stream = new ScriptedStream(Encoding.ASCII.GetBytes("POST /x RTSP/1.0\r\nContent-Length: 16000000\r\n\r\n0123456789"), endWhenDrained: true);
        await using var connection = new RtspConnection(stream, Local, Remote);

        var ex = await Assert.ThrowsAsync<AirPlayException>(() => connection.Read(CancellationToken.None));
        Assert.Contains("middle of a body", ex.Message);
    }


    [Fact]
    public async Task Rtsp_BodyLargerThanInitialBuffer_IsReadWhole()
    {
        var body = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
        var head = Encoding.ASCII.GetBytes($"POST /x RTSP/1.0\r\nCSeq: 3\r\nContent-Length: {body.Length}\r\n\r\n");
        var stream = new ScriptedStream([.. head, .. body], endWhenDrained: true);
        await using var connection = new RtspConnection(stream, Local, Remote);

        var message = await connection.Read(CancellationToken.None);
        Assert.NotNull(message);
        Assert.Equal(body, message.Body);
    }


    [Fact]
    public async Task Rtsp_StalledMessage_TimesOut()
    {
        var stream = new ScriptedStream(Encoding.ASCII.GetBytes("ANNOUNCE rtsp://x RTSP/1.0\r\nContent-Length: 100\r\n\r\nabc"), endWhenDrained: false);
        await using var connection = new RtspConnection(stream, Local, Remote)
        {
            IdleTimeout = TimeSpan.FromSeconds(30),
            MessageTimeout = TimeSpan.FromMilliseconds(200)
        };

        await Assert.ThrowsAsync<TimeoutException>(() => connection.Read(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }


    [Fact]
    public async Task Rtsp_IdleConnection_TimesOut()
    {
        var stream = new ScriptedStream([], endWhenDrained: false);
        await using var connection = new RtspConnection(stream, Local, Remote) { IdleTimeout = TimeSpan.FromMilliseconds(200) };

        await Assert.ThrowsAsync<TimeoutException>(() => connection.Read(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }


    [Fact]
    public async Task Rtsp_CallerCancel_IsNotReportedAsTimeout()
    {
        var stream = new ScriptedStream([], endWhenDrained: false);
        await using var connection = new RtspConnection(stream, Local, Remote) { IdleTimeout = TimeSpan.FromSeconds(30) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.Read(cts.Token));
    }


    // ---- CSeq matching ----

    [Fact]
    public void Cseq_MatchingResponse_IsReturned()
    {
        var response = Response(5);
        Assert.Same(response, RtspClient.MatchResponse(response, 5));
    }


    [Fact]
    public void Cseq_StaleResponse_IsSkipped()
        => Assert.Null(RtspClient.MatchResponse(Response(4), 5));


    [Fact]
    public void Cseq_Missing_IsTakenAsOurs()
    {
        var response = RtspMessage.Response(200, "OK");
        Assert.Same(response, RtspClient.MatchResponse(response, 5));
    }


    [Fact]
    public void Cseq_FromTheFuture_Throws()
        => Assert.Throws<AirPlayException>(() => RtspClient.MatchResponse(Response(6), 5));


    [Fact]
    public async Task RtspClient_CancelledRequest_DoesNotShiftLaterResponses()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endPoint = (IPEndPoint)listener.LocalEndpoint;

        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            await using var peer = new RtspConnection(tcp);
            for (var i = 0; i < 2; i++)
            {
                var request = (await peer.Read(CancellationToken.None))!;
                if (request.Uri == "/slow")
                    await Task.Delay(400);

                var response = RtspMessage.Response(200, "OK");
                response.Headers["CSeq"] = request.Headers["CSeq"]!;
                response.Headers["X-Uri"] = request.Uri;
                await peer.Write(response, CancellationToken.None);
            }
        });

        var connection = await RtspConnection.Connect(endPoint, TimeSpan.FromSeconds(5), CancellationToken.None);
        await using var client = new RtspClient(connection, NullLogger.Instance);

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Send(RtspMessage.Request("GET", "/slow"), cts.Token));

        var second = await client.Send(RtspMessage.Request("GET", "/fast"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("/fast", second.Headers["X-Uri"]);
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }


    // ---- binary plist budget ----

    [Fact]
    public void Plist_ExponentialFanOut_IsRejected()
    {
        // object i is an array holding object i+1 twice: 2^40 reads from a few hundred bytes
        const int depth = 40;
        var objects = new List<byte[]>();
        for (var i = 0; i < depth; i++)
            objects.Add([0xA2, (byte)(i + 1), (byte)(i + 1)]);
        objects.Add([0x51, (byte)'x']);

        var ex = Assert.Throws<FormatException>(() => BinaryPlist.Read(BuildPlist(objects)));
        Assert.Contains("expands", ex.Message);
    }


    [Fact]
    public void Plist_SharedString_ReferencedManyTimes_IsReadOnce()
    {
        // one 1000-character string referenced 200 times: 200k characters if each reference copied it
        var array = new List<byte> { 0xAF, 0x10, 200 };
        array.AddRange(Enumerable.Repeat((byte)1, 200));
        var text = new string('a', 1000);
        var str = new List<byte> { 0x5F, 0x11 };
        str.AddRange([(byte)(text.Length >> 8), (byte)text.Length]);
        str.AddRange(Encoding.ASCII.GetBytes(text));

        var list = Assert.IsType<List<object>>(BinaryPlist.Read(BuildPlist([array.ToArray(), str.ToArray()])));
        Assert.Equal(200, list.Count);
        Assert.All(list, x => Assert.Same(list[0], x));
        Assert.Equal(text, list[0]);
    }


    // ---- receiver ----

    [Fact]
    public async Task Receiver_ZeroSampleRate_IsRefused_AndKeepsServing()
    {
        var (host, port) = await StartReceiver();
        await using var _ = host;
        await using var rtsp = await Open(port);

        var announce = await Exchange(rtsp, Announce("L16/0/2", 1));
        Assert.Equal(415, announce.StatusCode);

        var options = await Exchange(rtsp, RtspMessage.Request("OPTIONS", "*").WithCSeq(2));
        Assert.Equal(200, options.StatusCode);
    }


    [Fact]
    public async Task Receiver_SecondSetupOnOneConnection_EndsTheFirstSession()
    {
        var (host, port) = await StartReceiver();
        await using var _ = host;
        var started = 0;
        var ended = new List<IAirPlayIncomingSession>();
        var sessions = new List<IAirPlayIncomingSession>();
        host.SessionStarted += (_, s) => { Interlocked.Increment(ref started); lock (sessions) sessions.Add(s); };
        host.SessionEnded += (_, s) => { lock (ended) ended.Add(s); };

        await using var rtsp = await Open(port);
        Assert.Equal(200, (await Exchange(rtsp, Announce("L16/44100/2", 1))).StatusCode);
        Assert.Equal(200, (await Exchange(rtsp, Setup(2))).StatusCode);
        Assert.Equal(200, (await Exchange(rtsp, Setup(3))).StatusCode);

        Assert.Equal(2, started);
        lock (ended)
            Assert.Equal([sessions[0]], ended);
        Assert.Same(sessions[1], host.CurrentSession);
    }


    [Fact]
    public async Task Receiver_SetupFromAnotherConnection_ClosesTheReplacedConnection()
    {
        var (host, port) = await StartReceiver();
        await using var _ = host;

        await using var first = await Open(port);
        Assert.Equal(200, (await Exchange(first, Announce("L16/44100/2", 1))).StatusCode);
        Assert.Equal(200, (await Exchange(first, Setup(2))).StatusCode);

        // the first connection's session is playing, so the server reads it with no idle timeout
        await using var second = await Open(port);
        Assert.Equal(200, (await Exchange(second, Announce("L16/44100/2", 1))).StatusCode);
        Assert.Equal(200, (await Exchange(second, Setup(2))).StatusCode);

        // the replaced sender is closed rather than left holding a connection slot
        RtspMessage? read;
        try
        {
            read = await first.Read(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (IOException)
        {
            read = null;
        }
        Assert.Null(read);

        var options = await Exchange(second, RtspMessage.Request("OPTIONS", "*").WithCSeq(3));
        Assert.Equal(200, options.StatusCode);
    }


    [Fact]
    public async Task Receiver_RefusesConnectionsOverTheCap_ThenAcceptsAgain()
    {
        var (host, port) = await StartReceiver();
        await using var _ = host;

        var held = new List<TcpClient>();
        try
        {
            for (var i = 0; i < RaopReceiverServer.MaxConnections; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port);
                held.Add(c);
            }

            // over the cap: the server closes it straight away
            using (var extra = new TcpClient())
            {
                await extra.ConnectAsync(IPAddress.Loopback, port);
                var read = await extra.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, read);
            }
        }
        finally
        {
            foreach (var c in held)
                c.Dispose();
        }

        // once those go away a new connection is served again (the accept loop is still running)
        var deadline = DateTime.UtcNow.AddSeconds(5);
        RtspMessage? answer = null;
        while (answer == null && DateTime.UtcNow < deadline)
        {
            answer = await TryOptions(port);
            if (answer == null)
                await Task.Delay(50);
        }
        Assert.NotNull(answer);
        Assert.Equal(200, answer.StatusCode);
    }


    static async Task<RtspMessage?> TryOptions(int port)
    {
        try
        {
            await using var rtsp = await Open(port);
            return await Exchange(rtsp, RtspMessage.Request("OPTIONS", "*").WithCSeq(1));
        }
        catch (Exception ex) when (ex is AirPlayException or IOException or SocketException or TimeoutException)
        {
            return null;
        }
    }


    static async Task<(IAirPlayReceiverHost Host, int Port)> StartReceiver()
    {
        var receiver = new AirPlayReceiver(new FakePlatform(), new FakeMdns(), NullLoggerFactory.Instance);
        var host = await receiver.Start(new AirPlayReceiverOptions("Hardening")
        {
            Playback = AirPlayPlaybackMode.Manual,
            BufferLatency = TimeSpan.FromMilliseconds(100)
        });
        return (host, host.Port);
    }


    static Task<RtspConnection> Open(int port)
        => RtspConnection.Connect(new IPEndPoint(IPAddress.Loopback, port), TimeSpan.FromSeconds(5), CancellationToken.None);


    static async Task<RtspMessage> Exchange(RtspConnection connection, RtspMessage request)
    {
        await connection.Write(request, CancellationToken.None);
        return (await connection.Read(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))!;
    }


    static RtspMessage Announce(string rtpmap, int cseq)
        => RtspMessage.Request("ANNOUNCE", "rtsp://127.0.0.1/1")
            .WithBody($"v=0\r\nm=audio 0 RTP/AVP 96\r\na=rtpmap:96 {rtpmap}\r\n", "application/sdp")
            .WithCSeq(cseq);


    static RtspMessage Setup(int cseq)
    {
        var setup = RtspMessage.Request("SETUP", "rtsp://127.0.0.1/1").WithCSeq(cseq);
        setup.Headers["Transport"] = "RTP/AVP/UDP;unicast;mode=record;control_port=0;timing_port=0";
        return setup;
    }


    static RtspMessage Response(int cseq)
    {
        var response = RtspMessage.Response(200, "OK");
        response.Headers["CSeq"] = cseq.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return response;
    }


    /// <summary>A bplist00 with one-byte refs and two-byte offsets; the top object is object 0.</summary>
    static byte[] BuildPlist(IReadOnlyList<byte[]> objects)
    {
        var bytes = new List<byte>(Encoding.ASCII.GetBytes("bplist00"));
        var offsets = new List<int>();
        foreach (var o in objects)
        {
            offsets.Add(bytes.Count);
            bytes.AddRange(o);
        }

        var table = bytes.Count;
        foreach (var offset in offsets)
            bytes.AddRange([(byte)(offset >> 8), (byte)offset]);

        var trailer = new byte[32];
        trailer[6] = 2;   // offset size
        trailer[7] = 1;   // ref size
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(8), (ulong)objects.Count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(16), 0);
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(24), (ulong)table);
        bytes.AddRange(trailer);
        return bytes.ToArray();
    }


    /// <summary>Hands out fixed bytes, then either ends the stream or stalls until cancelled.</summary>
    sealed class ScriptedStream(byte[] content, bool endWhenDrained) : Stream
    {
        int position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (this.position < content.Length)
            {
                var take = Math.Min(buffer.Length, content.Length - this.position);
                content.AsMemory(this.position, take).CopyTo(buffer);
                this.position += take;
                return take;
            }

            if (!endWhenDrained)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => this.ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}


static class RtspTestExtensions
{
    public static RtspMessage WithCSeq(this RtspMessage message, int cseq)
    {
        message.Headers["CSeq"] = cseq.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return message;
    }
}
