using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Shiny.AirPlay.Protocol.Hap;

namespace Shiny.AirPlay.Protocol.Rtsp;


/// <summary>
/// One RTSP/HTTP connection - reads and writes whole messages. The transport can be upgraded to the
/// HomeKit (HAP) encrypted framing once pairing has finished.
/// </summary>
internal sealed class RtspConnection : IAsyncDisposable
{
    const int MaxHeaderBytes = 64 * 1024;
    const int InitialBodyBytes = 64 * 1024;

    /// <summary>The default body cap, for responses read by our own sender.</summary>
    public const int DefaultMaxBodyBytes = 16 * 1024 * 1024;

    readonly TcpClient? client;
    readonly SemaphoreSlim writeLock = new(1, 1);
    Stream stream;
    byte[] buffer = new byte[8192];
    int bufferStart;
    int bufferEnd;


    public RtspConnection(TcpClient client)
    {
        this.client = client;
        this.client.NoDelay = true;
        this.stream = client.GetStream();
        this.LocalEndPoint = (IPEndPoint)client.Client.LocalEndPoint!;
        this.RemoteEndPoint = (IPEndPoint)client.Client.RemoteEndPoint!;
    }


    /// <summary>For tests - any duplex stream.</summary>
    public RtspConnection(Stream stream, IPEndPoint local, IPEndPoint remote)
    {
        this.stream = stream;
        this.LocalEndPoint = local;
        this.RemoteEndPoint = remote;
    }


    public IPEndPoint LocalEndPoint { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public bool IsEncrypted { get; private set; }

    /// <summary>
    /// The largest body <see cref="Read"/> accepts. Servers lower it for peers that have not authenticated. The body
    /// buffer grows as bytes arrive, so a large Content-Length alone never allocates.
    /// </summary>
    public int MaxBodyBytes { get; set; } = DefaultMaxBodyBytes;

    /// <summary>How long <see cref="Read"/> waits for the next message to start (null waits forever).</summary>
    public TimeSpan? IdleTimeout { get; set; }

    /// <summary>How long a message may take to arrive once it has started (null waits forever).</summary>
    public TimeSpan? MessageTimeout { get; set; }


    public static async Task<RtspConnection> Connect(IPEndPoint endPoint, TimeSpan timeout, CancellationToken ct)
    {
        var client = new TcpClient(endPoint.AddressFamily);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(endPoint, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new AirPlayException($"Timed out connecting to {endPoint}");
        }
        catch (SocketException ex)
        {
            client.Dispose();
            throw new AirPlayException($"Could not connect to {endPoint} - {ex.SocketErrorCode}", ex);
        }
        return new RtspConnection(client);
    }


    /// <summary>
    /// Switches to HAP framing. Must be called between messages (nothing read ahead).
    /// </summary>
    public void EnableEncryption(byte[] writeKey, byte[] readKey)
    {
        if (this.bufferEnd != this.bufferStart)
            throw new InvalidOperationException("Cannot enable encryption with unread data buffered");

        this.stream = new HapStream(this.stream, writeKey, readKey);
        this.IsEncrypted = true;
    }


    public async Task Write(RtspMessage message, CancellationToken ct)
    {
        var bytes = message.Serialize();
        await this.writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await this.stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.writeLock.Release();
        }
    }


    /// <summary>
    /// Reads the next whole message, or null when the peer closed the connection cleanly. Throws
    /// <see cref="TimeoutException"/> when <see cref="IdleTimeout"/> or <see cref="MessageTimeout"/> runs out.
    /// </summary>
    public async Task<RtspMessage?> Read(CancellationToken ct)
    {
        if (this.IdleTimeout == null && this.MessageTimeout == null)
            return await this.ReadCore(null, ct).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (this.IdleTimeout is { } idle)
            timeout.CancelAfter(idle);

        try
        {
            return await this.ReadCore(timeout, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out reading from {this.RemoteEndPoint}");
        }
    }


    async Task<RtspMessage?> ReadCore(CancellationTokenSource? timeout, CancellationToken ct)
    {
        string? startLine;
        do
        {
            startLine = await this.ReadLine(ct).ConfigureAwait(false);
            if (startLine == null)
                return null;
        }
        while (startLine.Length == 0);  // tolerate stray CRLFs between messages

        // the message has started - the rest of it gets the (usually shorter) message timeout instead of the idle one
        timeout?.CancelAfter(this.MessageTimeout ?? Timeout.InfiniteTimeSpan);

        var message = RtspMessage.FromStartLine(startLine)
            ?? throw new AirPlayException($"Malformed RTSP start line '{startLine}'");

        var headerBytes = 0;
        while (true)
        {
            var line = await this.ReadLine(ct).ConfigureAwait(false)
                ?? throw new AirPlayException("Connection closed in the middle of the headers");

            if (line.Length == 0)
                break;

            headerBytes += line.Length;
            if (headerBytes > MaxHeaderBytes)
                throw new AirPlayException("RTSP headers too large");

            var colon = line.IndexOf(':');
            if (colon > 0)
                message.Headers.Add(line[..colon].Trim(), line[(colon + 1)..].Trim());
        }

        var length = 0;
        var lengthHeader = message.Headers["Content-Length"];
        if (lengthHeader != null && !int.TryParse(lengthHeader, NumberStyles.Integer, CultureInfo.InvariantCulture, out length))
            throw new AirPlayException($"Bad Content-Length '{lengthHeader}'");

        if (length < 0 || length > this.MaxBodyBytes)
            throw new AirPlayException($"Content-Length {length} out of range");

        if (length > 0)
            message.Body = await this.ReadExact(length, ct).ConfigureAwait(false);

        return message;
    }


    async Task<string?> ReadLine(CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            var idx = Array.IndexOf(this.buffer, (byte)'\n', this.bufferStart, this.bufferEnd - this.bufferStart);
            if (idx >= 0)
            {
                var end = idx > this.bufferStart && this.buffer[idx - 1] == '\r' ? idx - 1 : idx;
                sb.Append(Encoding.UTF8.GetString(this.buffer, this.bufferStart, end - this.bufferStart));
                this.bufferStart = idx + 1;
                return sb.ToString();
            }

            sb.Append(Encoding.UTF8.GetString(this.buffer, this.bufferStart, this.bufferEnd - this.bufferStart));
            this.bufferStart = this.bufferEnd = 0;
            if (sb.Length > MaxHeaderBytes)
                throw new AirPlayException("RTSP line too long");

            var read = await this.Fill(ct).ConfigureAwait(false);
            if (read == 0)
                return sb.Length == 0 ? null : throw new AirPlayException("Connection closed in the middle of a line");
        }
    }


    async Task<byte[]> ReadExact(int count, CancellationToken ct)
    {
        // grow with what actually arrives - allocating Content-Length up front lets a peer pin memory for free
        var result = new byte[Math.Min(count, InitialBodyBytes)];
        var offset = 0;
        while (offset < count)
        {
            if (offset == result.Length)
                Array.Resize(ref result, (int)Math.Min(count, result.Length * 2L));

            if (this.bufferEnd == this.bufferStart)
            {
                this.bufferStart = this.bufferEnd = 0;
                var read = await this.Fill(ct).ConfigureAwait(false);
                if (read == 0)
                    throw new AirPlayException("Connection closed in the middle of a body");
            }

            var take = Math.Min(result.Length - offset, this.bufferEnd - this.bufferStart);
            Buffer.BlockCopy(this.buffer, this.bufferStart, result, offset, take);
            this.bufferStart += take;
            offset += take;
        }
        return result;
    }


    async Task<int> Fill(CancellationToken ct)
    {
        if (this.bufferEnd == this.buffer.Length)
            Array.Resize(ref this.buffer, this.buffer.Length * 2);

        var read = await this.stream.ReadAsync(this.buffer.AsMemory(this.bufferEnd), ct).ConfigureAwait(false);
        this.bufferEnd += read;
        return read;
    }


    public ValueTask DisposeAsync()
    {
        try
        {
            this.stream.Dispose();
            this.client?.Dispose();
        }
        catch
        {
            // closing a dead socket can throw - nothing to do about it
        }
        this.writeLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
