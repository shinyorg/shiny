using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;
using Shiny.AirPlay.Protocol.Receiver;
using Shiny.Net.Discovery;

namespace Shiny.AirPlay;


internal sealed class AirPlayReceiver : IAirPlayReceiver
{
    readonly IAirPlayPlatform platform;
    readonly IMdnsManager mdns;
    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;
    readonly SemaphoreSlim gate = new(1, 1);
    AirPlayReceiverHost? host;


    public AirPlayReceiver(IAirPlayPlatform platform, IMdnsManager mdns, ILoggerFactory loggerFactory)
    {
        this.platform = platform;
        this.mdns = mdns;
        this.loggerFactory = loggerFactory;
        this.logger = loggerFactory.CreateLogger<AirPlayReceiver>();
    }


    public AirPlayReceiverCapabilities Capabilities => this.platform.ReceiverCapabilities;
    public AirPlayReceiverState State { get; private set; } = AirPlayReceiverState.Stopped;
    public event EventHandler<AirPlayReceiverState>? StateChanged;


    public Task<AccessState> RequestAccess(CancellationToken ct = default) => this.platform.RequestReceiverAccess(ct);


    public async Task<IAirPlayReceiverHost> Start(AirPlayReceiverOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!this.Capabilities.HasFlag(AirPlayReceiverCapabilities.AudioReceiving))
            throw new AirPlayNotSupportedException("This platform cannot receive AirPlay - iOS has no way for an app to act as a receiver");

        if (options.Playback == AirPlayPlaybackMode.Automatic && !this.Capabilities.HasFlag(AirPlayReceiverCapabilities.AutomaticPlayback))
            throw new AirPlayNotSupportedException("Automatic playback is not available here (on Linux it needs libpulse-simple) - use AirPlayPlaybackMode.Manual");

        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (this.host != null)
                throw new AirPlayException("A receiver is already running - dispose it first");

            this.SetState(AirPlayReceiverState.Starting);
            var server = new RaopReceiverServer(
                options,
                this.platform,
                this.mdns,
                this.loggerFactory.CreateLogger<RaopReceiverServer>()
            );

            try
            {
                await server.Start(ct).ConfigureAwait(false);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                this.SetState(AirPlayReceiverState.Faulted);
                throw;
            }

            this.host = new AirPlayReceiverHost(server, this.OnHostDisposed, this.SetState);
            this.SetState(AirPlayReceiverState.Advertising);
            this.logger.LogInformation("AirPlay receiver '{Name}' is advertising on port {Port}", server.Name, server.Port);
            return this.host;
        }
        finally
        {
            this.gate.Release();
        }
    }


    void OnHostDisposed()
    {
        this.host = null;
        this.SetState(AirPlayReceiverState.Stopped);
    }


    void SetState(AirPlayReceiverState state)
    {
        if (this.State == state)
            return;

        this.State = state;
        try
        {
            this.StateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A StateChanged handler threw");
        }
    }
}


internal sealed class AirPlayReceiverHost : IAirPlayReceiverHost
{
    readonly RaopReceiverServer server;
    readonly Action onDisposed;
    readonly Action<AirPlayReceiverState> setState;
    int disposed;


    public AirPlayReceiverHost(RaopReceiverServer server, Action onDisposed, Action<AirPlayReceiverState> setState)
    {
        this.server = server;
        this.onDisposed = onDisposed;
        this.setState = setState;
        server.SessionStarted += this.OnStarted;
        server.SessionEnded += this.OnEnded;
    }


    public string Name => this.server.Name;
    public int Port => this.server.Port;
    public IAirPlayIncomingSession? CurrentSession => this.server.CurrentSession;
    public event EventHandler<IAirPlayIncomingSession>? SessionStarted;
    public event EventHandler<IAirPlayIncomingSession>? SessionEnded;


    void OnStarted(object? sender, IAirPlayIncomingSession session)
    {
        this.setState(AirPlayReceiverState.Receiving);
        this.SessionStarted?.Invoke(this, session);
    }


    void OnEnded(object? sender, IAirPlayIncomingSession session)
    {
        if (this.server.CurrentSession == null && this.disposed == 0)
            this.setState(AirPlayReceiverState.Advertising);

        this.SessionEnded?.Invoke(this, session);
    }


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.server.SessionStarted -= this.OnStarted;
        this.server.SessionEnded -= this.OnEnded;
        await this.server.DisposeAsync().ConfigureAwait(false);
        this.onDisposed();
    }
}
