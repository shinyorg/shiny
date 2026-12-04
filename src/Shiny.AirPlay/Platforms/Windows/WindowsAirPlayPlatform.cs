using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// Windows: WASAPI shared-mode render for the receiver's speaker output, WASAPI loopback for system audio, and a
/// power request to keep the machine from idling to sleep mid-stream.
/// </summary>
internal sealed partial class WindowsAirPlayPlatform(ILogger<WindowsAirPlayPlatform> logger) : IAirPlayPlatform
{
    public AirPlaySenderCapabilities SenderCapabilities =>
        AirPlaySenderCapabilities.AudioStreaming |
        AirPlaySenderCapabilities.SystemAudioCapture |
        AirPlaySenderCapabilities.RemoteCommands |
        AirPlaySenderCapabilities.Pairing;

    public AirPlayReceiverCapabilities ReceiverCapabilities =>
        AirPlayReceiverCapabilities.AudioReceiving |
        AirPlayReceiverCapabilities.AutomaticPlayback |
        AirPlayReceiverCapabilities.BackgroundReceiving |
        AirPlayReceiverCapabilities.RemoteCommands;

    public string DeviceName => Environment.MachineName;
    public bool IsSystemRouteAirPlay => false;

    // WASAPI needs no consent for render or for loopback of the default output
    public Task<AccessState> RequestSenderAccess(bool systemAudio, CancellationToken ct) => Task.FromResult(AccessState.Available);
    public Task<AccessState> RequestReceiverAccess(CancellationToken ct) => Task.FromResult(AccessState.Available);

    public IAudioOutput? CreateAudioOutput() => new WasapiAudioOutput(logger);
    public ISystemAudioCapture? CreateSystemAudioCapture() => new WasapiLoopbackCapture(logger);

    public Task ShowSystemRoutePicker(CancellationToken ct) => throw new AirPlayNotSupportedException(
        "Windows has no system AirPlay route picker - discover devices with IAirPlaySender and connect to one instead"
    );


    /// <summary>
    /// A PowerRequestSystemRequired power request per call, so the machine does not idle to sleep while audio
    /// is flowing. The OS reference counts outstanding requests; disposing clears and closes this one. The display
    /// may still turn off and the user can still sleep the machine explicitly.
    /// </summary>
    public IDisposable BeginBackgroundWork(AirPlayBackgroundWork work)
    {
        var reason = work switch
        {
            AirPlayBackgroundWork.Sending => "Streaming audio to an AirPlay device",
            AirPlayBackgroundWork.SystemAudioCapture => "Streaming system audio to an AirPlay device",
            _ => "Receiving AirPlay audio"
        };

        var handle = CreatePowerRequest(reason);
        if (handle == InvalidHandle)
        {
            WindowsAirPlayLog.PowerRequestFailed(logger, work, Marshal.GetLastPInvokeError());
            return new PowerRequest(logger, work, InvalidHandle);
        }

        if (!PowerSetRequest(handle, PowerRequestSystemRequired))
        {
            WindowsAirPlayLog.PowerRequestFailed(logger, work, Marshal.GetLastPInvokeError());
            CloseHandle(handle);
            return new PowerRequest(logger, work, InvalidHandle);
        }

        WindowsAirPlayLog.PowerRequestSet(logger, work);
        return new PowerRequest(logger, work, handle);
    }


    static unsafe nint CreatePowerRequest(string reason)
    {
        fixed (char* reasonPtr = reason)
        {
            var context = new ReasonContext
            {
                Version = POWER_REQUEST_CONTEXT_VERSION,
                Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                SimpleReasonString = (nint)reasonPtr
            };
            // the reason string is copied by the kernel, so it only needs to live for the call
            return PowerCreateRequest(&context);
        }
    }


    sealed class PowerRequest(ILogger logger, AirPlayBackgroundWork work, nint handle) : IDisposable
    {
        int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 1 || handle == InvalidHandle)
                return;

            PowerClearRequest(handle, PowerRequestSystemRequired);
            CloseHandle(handle);
            WindowsAirPlayLog.PowerRequestCleared(logger, work);
        }
    }


    static readonly nint InvalidHandle = -1;
    const uint POWER_REQUEST_CONTEXT_VERSION = 0;
    const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 0x1;
    const int PowerRequestSystemRequired = 1; // POWER_REQUEST_TYPE: Display = 0, System = 1, AwayMode = 2, Execution = 3


    /// <summary>
    /// REASON_CONTEXT (minwinbase.h): ULONG Version; DWORD Flags; union { struct { HMODULE; ULONG; ULONG; LPWSTR* }
    /// Detailed; LPWSTR SimpleReasonString; } Reason. The padding fields give the union its full size (16 bytes on
    /// 32-bit, 24 on 64-bit); only SimpleReasonString is read with POWER_REQUEST_CONTEXT_SIMPLE_STRING.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public nint SimpleReasonString;
        public uint DetailedReasonId;
        public uint DetailedReasonStringCount;
        public nint DetailedReasonStrings;
    }


    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial nint PowerCreateRequest(ReasonContext* context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(nint powerRequest, int requestType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerClearRequest(nint powerRequest, int requestType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
