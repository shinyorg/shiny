using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>Log messages for the iOS, Mac Catalyst and macOS platform layers (EventIds 250-299).</summary>
internal static partial class AppleAirPlayLog
{
    [LoggerMessage(EventId = 250, Level = LogLevel.Debug, Message = "Local network probe for {serviceType} finished - found a device: {found}, state: {state}")]
    public static partial void LocalNetworkProbe(this ILogger logger, string serviceType, bool found, AccessState state);

    [LoggerMessage(EventId = 251, Level = LogLevel.Warning, Message = "Local network probe failed")]
    public static partial void LocalNetworkProbeFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 252, Level = LogLevel.Debug, Message = "System route picker presented")]
    public static partial void RoutePickerPresented(this ILogger logger);

    [LoggerMessage(EventId = 253, Level = LogLevel.Warning, Message = "The system route picker did not report presenting within {timeout}")]
    public static partial void RoutePickerNotPresented(this ILogger logger, TimeSpan timeout);

    [LoggerMessage(EventId = 254, Level = LogLevel.Debug, Message = "System route picker dismissed")]
    public static partial void RoutePickerDismissed(this ILogger logger);

    [LoggerMessage(EventId = 255, Level = LogLevel.Debug, Message = "Background work started ({work}) - {count} held")]
    public static partial void BackgroundWorkStarted(this ILogger logger, AirPlayBackgroundWork work, int count);

    [LoggerMessage(EventId = 256, Level = LogLevel.Debug, Message = "Background work released - {count} held")]
    public static partial void BackgroundWorkReleased(this ILogger logger, int count);

    [LoggerMessage(EventId = 257, Level = LogLevel.Warning, Message = "Could not configure the audio session")]
    public static partial void AudioSessionFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 258, Level = LogLevel.Information, Message = "Audio output started - {sampleRate} Hz, {channels} channels")]
    public static partial void AudioOutputStarted(this ILogger logger, int sampleRate, int channels);

    [LoggerMessage(EventId = 259, Level = LogLevel.Information, Message = "Audio engine configuration changed - restarting")]
    public static partial void AudioEngineConfigurationChanged(this ILogger logger);

    [LoggerMessage(EventId = 260, Level = LogLevel.Error, Message = "Could not restart the audio engine")]
    public static partial void AudioEngineRestartFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 261, Level = LogLevel.Debug, Message = "Audio output stopped")]
    public static partial void AudioOutputStopped(this ILogger logger);

    [LoggerMessage(EventId = 262, Level = LogLevel.Information, Message = "System audio capture started - {sampleRate} Hz")]
    public static partial void SystemAudioStarted(this ILogger logger, int sampleRate);

    [LoggerMessage(EventId = 263, Level = LogLevel.Warning, Message = "System audio capture stopped by the OS")]
    public static partial void SystemAudioEnded(this ILogger logger, Exception? exception);

    [LoggerMessage(EventId = 264, Level = LogLevel.Warning, Message = "System audio arrived in an unsupported format ({formatFlags}, {bitsPerChannel} bits) - dropping it")]
    public static partial void SystemAudioUnsupportedFormat(this ILogger logger, string formatFlags, int bitsPerChannel);

    [LoggerMessage(EventId = 265, Level = LogLevel.Warning, Message = "Could not read a system audio buffer - {error}")]
    public static partial void SystemAudioReadFailed(this ILogger logger, string error);

    [LoggerMessage(EventId = 266, Level = LogLevel.Warning, Message = "ScreenCaptureKit reported an error while stopping - {error}")]
    public static partial void SystemAudioStopError(this ILogger logger, string error);

    [LoggerMessage(EventId = 267, Level = LogLevel.Information, Message = "Screen Recording permission requested - granted: {granted}. A first-time grant only takes effect after the app is relaunched")]
    public static partial void ScreenCapturePermissionRequested(this ILogger logger, bool granted);

    [LoggerMessage(EventId = 268, Level = LogLevel.Warning, Message = "Could not read the default output device's transport type (OSStatus {status})")]
    public static partial void CoreAudioQueryFailed(this ILogger logger, int status);

    [LoggerMessage(EventId = 269, Level = LogLevel.Warning, Message = "Audio output write failed")]
    public static partial void AudioOutputWriteFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 270, Level = LogLevel.Warning, Message = "The audio engine stopped (an interruption or a failed restart) - dropping the queued audio and restarting it")]
    public static partial void AudioEngineStoppedRestarting(this ILogger logger);
}

