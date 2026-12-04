using Microsoft.Extensions.Logging;

namespace Shiny.AirPlay;


internal static partial class NetAirPlayLog
{
    [LoggerMessage(EventId = 350, Level = LogLevel.Information, Message = "libpulse-simple.so.0 was not found - AirPlay automatic playback and system audio capture are off; use AirPlayPlaybackMode.Manual")]
    public static partial void PulseUnavailable(ILogger logger);

    [LoggerMessage(EventId = 351, Level = LogLevel.Warning, Message = "Writing to PulseAudio failed - {Reason}")]
    public static partial void PulseWriteFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 352, Level = LogLevel.Warning, Message = "PulseAudio system audio capture ended")]
    public static partial void PulseCaptureFailed(ILogger logger, Exception exception);
}
