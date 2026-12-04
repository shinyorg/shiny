using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Protocol.Rtsp;
using Shiny.Net.Discovery;

namespace Shiny.AirPlay.Protocol.Dacp;


/// <summary>
/// The sender's remote-control endpoint. AirPlay 1 receivers send the user's button presses to
/// <c>GET /ctrl-int/1/&lt;command&gt;</c> with the stream's Active-Remote header, after finding us as
/// <c>iTunes_Ctrl_&lt;DACP-ID&gt;._dacp._tcp</c>.
/// </summary>
internal sealed class DacpServer : IAsyncDisposable
{
    readonly TcpListener listener;
    readonly ILogger logger;
    readonly CancellationTokenSource cts = new();
    readonly ConcurrentDictionary<string, Action<AirPlayRemoteCommand>> handlers = new();
    IMdnsPublication? publication;


    DacpServer(TcpListener listener, ILogger logger)
    {
        this.listener = listener;
        this.logger = logger;
        this.DacpId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    }


    public string DacpId { get; }
    public int Port => ((IPEndPoint)this.listener.LocalEndpoint).Port;


    public static async Task<DacpServer> Start(IMdnsManager mdns, ILogger logger, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = true;
        listener.Start();

        var server = new DacpServer(listener, logger);
        _ = server.AcceptLoop(server.cts.Token);

        try
        {
            server.publication = await mdns.Publish(new MdnsServiceRegistration($"iTunes_Ctrl_{server.DacpId}", "_dacp._tcp", server.Port)
            {
                TxtRecords = new Dictionary<string, string>
                {
                    ["txtvers"] = "1",
                    ["Ver"] = "131075",
                    ["DbId"] = server.DacpId,
                    ["OSsi"] = "0x1F5"
                }
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // remote commands are a nicety - streaming works without them
            logger.LogWarning(ex, "Could not advertise the DACP remote-control service - device buttons will not reach the app");
        }
        return server;
    }


    public string NewActiveRemote() => ((uint)RandomNumberGenerator.GetInt32(int.MaxValue)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    public void Register(string activeRemote, Action<AirPlayRemoteCommand> handler) => this.handlers[activeRemote] = handler;
    public void Unregister(string activeRemote) => this.handlers.TryRemove(activeRemote, out _);


    async Task AcceptLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await this.listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = this.Handle(new RtspConnection(client), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "DACP accept loop ended");
        }
    }


    async Task Handle(RtspConnection connection, CancellationToken ct)
    {
        await using var _ = connection;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var request = await connection.Read(ct).ConfigureAwait(false);
                if (request == null)
                    return;

                var status = this.Dispatch(request);
                var response = RtspMessage.Response(status, status == 204 ? "No Content" : "Bad Request", "HTTP/1.1");
                await connection.Write(response, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "DACP connection ended");
        }
    }


    int Dispatch(RtspMessage request)
    {
        var activeRemote = request.Headers["Active-Remote"];
        var path = request.Uri.Split('?')[0];
        var command = ParseCommand(path[(path.LastIndexOf('/') + 1)..]);

        if (activeRemote == null || command == null || !this.handlers.TryGetValue(activeRemote, out var handler))
            return 400;

        try
        {
            handler(command.Value);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A RemoteCommand handler threw");
        }
        return 204;
    }


    internal static AirPlayRemoteCommand? ParseCommand(string name) => name.ToLowerInvariant() switch
    {
        "play" or "playresume" => AirPlayRemoteCommand.Play,
        "pause" => AirPlayRemoteCommand.Pause,
        "playpause" => AirPlayRemoteCommand.PlayPause,
        "stop" => AirPlayRemoteCommand.Stop,
        "nextitem" => AirPlayRemoteCommand.Next,
        "previtem" => AirPlayRemoteCommand.Previous,
        "volumeup" => AirPlayRemoteCommand.VolumeUp,
        "volumedown" => AirPlayRemoteCommand.VolumeDown,
        "mutetoggle" => AirPlayRemoteCommand.ToggleMute,
        "shuffle_songs" => AirPlayRemoteCommand.ToggleShuffle,
        "repeatadv" => AirPlayRemoteCommand.ToggleRepeat,
        _ => null
    };


    internal static string CommandPath(AirPlayRemoteCommand command) => command switch
    {
        AirPlayRemoteCommand.Play => "play",
        AirPlayRemoteCommand.Pause => "pause",
        AirPlayRemoteCommand.PlayPause => "playpause",
        AirPlayRemoteCommand.Stop => "stop",
        AirPlayRemoteCommand.Next => "nextitem",
        AirPlayRemoteCommand.Previous => "previtem",
        AirPlayRemoteCommand.VolumeUp => "volumeup",
        AirPlayRemoteCommand.VolumeDown => "volumedown",
        AirPlayRemoteCommand.ToggleMute => "mutetoggle",
        AirPlayRemoteCommand.ToggleShuffle => "shuffle_songs",
        AirPlayRemoteCommand.ToggleRepeat => "repeatadv",
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };


    /// <summary>Receiver side: sends a command to a sender's DACP endpoint.</summary>
    public static async Task SendCommand(IMdnsManager mdns, string dacpId, string activeRemote, AirPlayRemoteCommand command, CancellationToken ct)
    {
        var service = await mdns.Resolve($"iTunes_Ctrl_{dacpId}", "_dacp._tcp", TimeSpan.FromSeconds(3), ct).ConfigureAwait(false)
            ?? throw new AirPlayException("The sender's remote-control service could not be found on the network");

        var endPoint = service.GetEndPoint(AddressFamily.InterNetwork) ?? service.GetEndPoint()
            ?? throw new AirPlayException("The sender's remote-control service has no address");

        await using var connection = await RtspConnection.Connect(endPoint, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        var request = RtspMessage.Request("GET", $"/ctrl-int/1/{CommandPath(command)}", "HTTP/1.1");
        request.Headers["Host"] = $"{service.HostName ?? endPoint.Address.ToString()}:{endPoint.Port}";
        request.Headers["Active-Remote"] = activeRemote;
        await connection.Write(request, ct).ConfigureAwait(false);

        var response = await connection.Read(ct).ConfigureAwait(false);
        if (response == null || !response.IsSuccess)
            throw new AirPlayException($"The sender refused the command ({response?.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "no response"})");
    }


    public async ValueTask DisposeAsync()
    {
        this.cts.Cancel();
        this.listener.Stop();
        if (this.publication != null)
            await this.publication.DisposeAsync().ConfigureAwait(false);

        this.cts.Dispose();
    }
}
