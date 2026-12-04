using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// Plain .NET: Linux (speaker output and system audio through libpulse-simple - PulseAudio or PipeWire's
/// pipewire-pulse), plus macOS / Windows console and server hosts, which stream and receive but have no audio
/// device integration on this target framework. Nothing works in the browser - it has no UDP sockets.
/// </summary>
internal sealed class NetAirPlayPlatform : IAirPlayPlatform
{
    readonly ILogger logger;
    readonly bool pulse;


    public NetAirPlayPlatform(ILogger<NetAirPlayPlatform> logger)
    {
        this.logger = logger;
        this.pulse = OperatingSystem.IsLinux() && PulseSimple.IsAvailable;
        if (OperatingSystem.IsLinux() && !this.pulse)
            NetAirPlayLog.PulseUnavailable(logger);
    }


    public AirPlaySenderCapabilities SenderCapabilities
    {
        get
        {
            if (OperatingSystem.IsBrowser())
                return AirPlaySenderCapabilities.None;

            var caps = AirPlaySenderCapabilities.AudioStreaming | AirPlaySenderCapabilities.RemoteCommands | AirPlaySenderCapabilities.Pairing;
            if (this.pulse)
                caps |= AirPlaySenderCapabilities.SystemAudioCapture;

            return caps;
        }
    }


    public AirPlayReceiverCapabilities ReceiverCapabilities
    {
        get
        {
            if (OperatingSystem.IsBrowser())
                return AirPlayReceiverCapabilities.None;

            var caps = AirPlayReceiverCapabilities.AudioReceiving | AirPlayReceiverCapabilities.BackgroundReceiving | AirPlayReceiverCapabilities.RemoteCommands;
            if (this.pulse)
                caps |= AirPlayReceiverCapabilities.AutomaticPlayback;

            return caps;
        }
    }


    public string DeviceName => Environment.MachineName;
    public bool IsSystemRouteAirPlay => false;

    public Task<AccessState> RequestSenderAccess(bool systemAudio, CancellationToken ct)
    {
        if (OperatingSystem.IsBrowser())
            return Task.FromResult(AccessState.NotSupported);

        return Task.FromResult(systemAudio && !this.pulse ? AccessState.NotSupported : AccessState.Available);
    }

    public Task<AccessState> RequestReceiverAccess(CancellationToken ct)
        => Task.FromResult(OperatingSystem.IsBrowser() ? AccessState.NotSupported : AccessState.Available);

    public IAudioOutput? CreateAudioOutput() => this.pulse ? new PulseAudioOutput(this.logger) : null;
    public ISystemAudioCapture? CreateSystemAudioCapture() => this.pulse ? new PulseMonitorCapture(this.logger) : null;

    public Task ShowSystemRoutePicker(CancellationToken ct)
        => throw new AirPlayNotSupportedException("The system AirPlay picker only exists on iOS, Mac Catalyst and macOS");

    // a server / desktop process isn't suspended - nothing to hold
    public IDisposable BeginBackgroundWork(AirPlayBackgroundWork work) => NoopDisposable.Instance;


    sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
