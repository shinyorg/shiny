using Microsoft.Extensions.Logging;

namespace Shiny.AirPlay;


internal static partial class AndroidAirPlayLog
{
    [LoggerMessage(
        EventId = 200,
        Level = LogLevel.Debug,
        Message = "AirPlay background work '{work}' started - {held} handle(s) held"
    )]
    public static partial void BackgroundWorkStarted(this ILogger logger, string work, int held);


    [LoggerMessage(
        EventId = 201,
        Level = LogLevel.Debug,
        Message = "AirPlay background work '{work}' ended - {held} handle(s) held"
    )]
    public static partial void BackgroundWorkEnded(this ILogger logger, string work, int held);


    [LoggerMessage(
        EventId = 202,
        Level = LogLevel.Error,
        Message = "The AirPlay foreground service could not be started or promoted"
    )]
    public static partial void ForegroundServiceStartFailed(this ILogger logger, Exception exception);


    [LoggerMessage(
        EventId = 203,
        Level = LogLevel.Warning,
        Message = "The AirPlay foreground service could not switch to type {type}"
    )]
    public static partial void ForegroundServiceUpdateFailed(this ILogger logger, int type, Exception exception);


    [LoggerMessage(
        EventId = 204,
        Level = LogLevel.Warning,
        Message = "Could not acquire the AirPlay {lockName} lock - check that WAKE_LOCK is in the manifest"
    )]
    public static partial void LockFailed(this ILogger logger, string lockName, Exception exception);


    [LoggerMessage(
        EventId = 205,
        Level = LogLevel.Warning,
        Message = "AirPlay needs these manifest entries, which are missing: {permissions}"
    )]
    public static partial void MissingManifestEntries(this ILogger logger, string permissions);


    [LoggerMessage(
        EventId = 206,
        Level = LogLevel.Debug,
        Message = "Settings.Global.DEVICE_NAME is not readable - using the manufacturer and model"
    )]
    public static partial void DeviceNameUnavailable(this ILogger logger, Exception exception);


    [LoggerMessage(
        EventId = 207,
        Level = LogLevel.Information,
        Message = "Audio focus was not granted to the AirPlay receiver ({result}) - playing anyway"
    )]
    public static partial void AudioFocusNotGranted(this ILogger logger, string result);


    [LoggerMessage(
        EventId = 208,
        Level = LogLevel.Warning,
        Message = "AudioTrack.write failed with {code}"
    )]
    public static partial void AudioTrackWriteFailed(this ILogger logger, int code);


    [LoggerMessage(
        EventId = 209,
        Level = LogLevel.Debug,
        Message = "AirPlay AudioTrack output started - {sampleRate} Hz, {channels} channel(s), {bufferBytes} byte buffer"
    )]
    public static partial void AudioOutputStarted(this ILogger logger, int sampleRate, int channels, int bufferBytes);


    [LoggerMessage(
        EventId = 210,
        Level = LogLevel.Debug,
        Message = "AirPlay AudioTrack output stopped"
    )]
    public static partial void AudioOutputStopped(this ILogger logger);


    [LoggerMessage(
        EventId = 211,
        Level = LogLevel.Information,
        Message = "AirPlay system audio capture started - {sampleRate} Hz, {channels} channel(s)"
    )]
    public static partial void CaptureStarted(this ILogger logger, int sampleRate, int channels);


    [LoggerMessage(
        EventId = 212,
        Level = LogLevel.Debug,
        Message = "Playback capture refused {sampleRate} Hz stereo s16"
    )]
    public static partial void CaptureFormatRefused(this ILogger logger, int sampleRate, Exception? exception);


    [LoggerMessage(
        EventId = 213,
        Level = LogLevel.Information,
        Message = "The system ended the AirPlay system audio capture (MediaProjection stopped)"
    )]
    public static partial void CaptureEndedBySystem(this ILogger logger);


    [LoggerMessage(
        EventId = 214,
        Level = LogLevel.Warning,
        Message = "AudioRecord.read failed with {code} - ending the system audio capture"
    )]
    public static partial void CaptureReadFailed(this ILogger logger, int code);


    [LoggerMessage(
        EventId = 215,
        Level = LogLevel.Error,
        Message = "The AirPlay system audio capture failed"
    )]
    public static partial void CaptureFailed(this ILogger logger, Exception exception);


    [LoggerMessage(
        EventId = 216,
        Level = LogLevel.Debug,
        Message = "AirPlay foreground service now type {type} - '{text}'"
    )]
    public static partial void ForegroundServiceUpdated(this ILogger logger, int type, string text);


    [LoggerMessage(
        EventId = 217,
        Level = LogLevel.Debug,
        Message = "No AirPlay background work is held - stopping the foreground service"
    )]
    public static partial void ForegroundServiceIdle(this ILogger logger);


    [LoggerMessage(
        EventId = 218,
        Level = LogLevel.Information,
        Message = "The user declined the MediaProjection consent for AirPlay system audio"
    )]
    public static partial void ProjectionConsentDeclined(this ILogger logger);


    [LoggerMessage(
        EventId = 219,
        Level = LogLevel.Warning,
        Message = "Releasing an AirPlay system audio resource failed"
    )]
    public static partial void CaptureReleaseFailed(this ILogger logger, Exception exception);


    [LoggerMessage(
        EventId = 220,
        Level = LogLevel.Warning,
        Message = "Releasing the AirPlay AudioTrack output failed"
    )]
    public static partial void AudioOutputReleaseFailed(this ILogger logger, Exception exception);
}
