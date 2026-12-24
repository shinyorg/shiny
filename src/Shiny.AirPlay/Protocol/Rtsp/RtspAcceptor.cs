using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Shiny.AirPlay.Protocol.Rtsp;


/// <summary>
/// The accept loop shared by the receiver's RTSP server and the sender's DACP server. It caps concurrent connections
/// (extra ones are closed straight away) and keeps accepting when one client fails to set up - only cancellation or a
/// stopped listener ends it.
/// </summary>
internal sealed class RtspAcceptor(
    TcpListener listener,
    int maxConnections,
    Func<RtspConnection, CancellationToken, Task> handle,
    ILogger logger
)
{
    int active;


    public int ActiveConnections => Volatile.Read(ref this.active);


    public async Task Run(CancellationToken ct)
    {
        var running = true;
        while (running && !ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                running = false;
            }
            catch (ObjectDisposedException)
            {
                running = false;   // the listener was stopped
            }
            catch (InvalidOperationException)
            {
                running = false;   // the listener is not listening
            }
            catch (SocketException ex)
            {
                // a connection reset before we accepted it, or out of descriptors - back off a little so a lasting
                // failure cannot spin, then carry on
                logger.LogDebug(ex, "Accepting a connection failed");
                running = await Delay(ct).ConfigureAwait(false);
            }

            if (client != null)
                this.Accept(client, ct);
        }
    }


    void Accept(TcpClient client, CancellationToken ct)
    {
        if (Interlocked.Increment(ref this.active) > maxConnections)
        {
            Interlocked.Decrement(ref this.active);
            logger.LogDebug("Refusing a connection - {Max} are already open", maxConnections);
            client.Dispose();
        }
        else
        {
            RtspConnection connection;
            try
            {
                connection = new RtspConnection(client);
            }
            catch (Exception ex)
            {
                // the peer can be gone before we read its endpoints
                Interlocked.Decrement(ref this.active);
                logger.LogDebug(ex, "Setting up an accepted connection failed");
                client.Dispose();
                return;
            }
            _ = this.RunConnection(connection, ct);
        }
    }


    async Task RunConnection(RtspConnection connection, CancellationToken ct)
    {
        try
        {
            await handle(connection, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "A connection handler failed");
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref this.active);
        }
    }


    static async Task<bool> Delay(CancellationToken ct)
    {
        try
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
