using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


internal static partial class WindowsAirPlayLog
{
    // 300-319: WASAPI output

    [LoggerMessage(EventId = 300, Level = LogLevel.Debug, Message = "WASAPI output opened: {SampleRate} Hz, {Channels} channels, {SampleType}, {BufferFrames} buffer frames, engine conversion {EngineConversion}")]
    public static partial void OutputOpened(ILogger logger, int sampleRate, int channels, WasapiSampleType sampleType, uint bufferFrames, bool engineConversion);

    [LoggerMessage(EventId = 301, Level = LogLevel.Warning, Message = "Could not open the default audio output - audio is discarded until one can be opened (retrying every second)")]
    public static partial void OutputOpenFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 302, Level = LogLevel.Information, Message = "The audio output device went away - reopening on the new default device")]
    public static partial void OutputDeviceGone(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 303, Level = LogLevel.Debug, Message = "The audio engine refused {SampleRate} Hz 16-bit PCM with auto-conversion (HRESULT 0x{HResult:X8}) - converting to the mix format instead")]
    public static partial void OutputAutoConvertRefused(ILogger logger, int sampleRate, int hResult);

    [LoggerMessage(EventId = 304, Level = LogLevel.Error, Message = "The WASAPI output failed - reopening")]
    public static partial void OutputFailed(ILogger logger, Exception exception);

    // 320-339: WASAPI loopback capture

    [LoggerMessage(EventId = 320, Level = LogLevel.Debug, Message = "WASAPI loopback capture opened: mix format {SampleRate} Hz, {Channels} channels, {SampleType}")]
    public static partial void CaptureOpened(ILogger logger, int sampleRate, int channels, WasapiSampleType sampleType);

    [LoggerMessage(EventId = 321, Level = LogLevel.Information, Message = "The audio output device being captured went away - reopening on the new default device")]
    public static partial void CaptureDeviceGone(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 322, Level = LogLevel.Warning, Message = "Reopening the loopback capture failed (attempt {Attempt})")]
    public static partial void CaptureReopenFailed(ILogger logger, int attempt, Exception exception);

    [LoggerMessage(EventId = 323, Level = LogLevel.Error, Message = "The system audio capture ended")]
    public static partial void CaptureEnded(ILogger logger, Exception exception);

    // 340-349: power

    [LoggerMessage(EventId = 340, Level = LogLevel.Debug, Message = "Keeping the system awake while {Work}")]
    public static partial void PowerRequestSet(ILogger logger, AirPlayBackgroundWork work);

    [LoggerMessage(EventId = 341, Level = LogLevel.Debug, Message = "No longer keeping the system awake for {Work}")]
    public static partial void PowerRequestCleared(ILogger logger, AirPlayBackgroundWork work);

    [LoggerMessage(EventId = 342, Level = LogLevel.Warning, Message = "Could not create a power request for {Work} (Win32 error {Error}) - the system may sleep mid-stream")]
    public static partial void PowerRequestFailed(ILogger logger, AirPlayBackgroundWork work, int error);
}
