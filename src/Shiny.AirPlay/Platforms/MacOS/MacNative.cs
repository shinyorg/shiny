using System.Runtime.InteropServices;

namespace Shiny.AirPlay;


/// <summary>
/// The two CoreGraphics calls behind the macOS Screen Recording prompt - not bound in Microsoft.macOS.dll.
/// </summary>
internal static partial class CoreGraphicsScreenCapture
{
    const string CoreGraphicsLibrary = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    /// <summary>Whether the app already holds the Screen Recording grant. Does not prompt.</summary>
    [LibraryImport(CoreGraphicsLibrary, EntryPoint = "CGPreflightScreenCaptureAccess")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool Preflight();

    /// <summary>
    /// Prompts once per install and returns immediately with the state at the time of the call - false the first
    /// time even if the user then grants it, because a new grant only applies after the app is relaunched.
    /// </summary>
    [LibraryImport(CoreGraphicsLibrary, EntryPoint = "CGRequestScreenCaptureAccess")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool Request();
}


/// <summary>
/// Reads whether the default output device is an AirPlay device. Microsoft.macOS.dll binds the selector enums
/// (AudioUnit.AudioObjectPropertySelector) but not AudioObjectGetPropertyData nor the transport type selector.
/// </summary>
internal static partial class CoreAudioRoute
{
    const string CoreAudioLibrary = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";

    const uint SystemObject = 1;                          // kAudioObjectSystemObject
    const uint DefaultOutputDevice = 0x644F7574;          // 'dOut' kAudioHardwarePropertyDefaultOutputDevice
    const uint TransportType = 0x7472616E;                // 'tran' kAudioDevicePropertyTransportType
    const uint ScopeGlobal = 0x676C6F62;                  // 'glob' kAudioObjectPropertyScopeGlobal
    const uint ElementMain = 0;                           // kAudioObjectPropertyElementMain
    const uint TransportTypeAirPlay = 0x61697270;         // 'airp' kAudioDeviceTransportTypeAirPlay


    [StructLayout(LayoutKind.Sequential)]
    struct AudioObjectPropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }


    [LibraryImport(CoreAudioLibrary)]
    private static unsafe partial int AudioObjectGetPropertyData(
        uint objectId,
        AudioObjectPropertyAddress* address,
        uint qualifierDataSize,
        void* qualifierData,
        uint* dataSize,
        void* data
    );


    /// <summary>
    /// True when the default output device's transport type is AirPlay. <paramref name="status"/> is the first
    /// failing OSStatus, or 0.
    /// </summary>
    public static unsafe bool IsDefaultOutputAirPlay(out int status)
    {
        var address = new AudioObjectPropertyAddress { Selector = DefaultOutputDevice, Scope = ScopeGlobal, Element = ElementMain };
        uint deviceId = 0;
        var size = (uint)sizeof(uint);
        status = AudioObjectGetPropertyData(SystemObject, &address, 0, null, &size, &deviceId);
        if (status != 0 || deviceId == 0)
            return false;

        address.Selector = TransportType;
        uint transport = 0;
        size = sizeof(uint);
        status = AudioObjectGetPropertyData(deviceId, &address, 0, null, &size, &transport);
        return status == 0 && transport == TransportTypeAirPlay;
    }
}


/// <summary>
/// The Computer Name from System Settings > General > Sharing. <c>NSHost.LocalizedName</c> returns the same thing
/// but is obsoleted from macOS 12, so this goes to SystemConfiguration directly.
/// </summary>
internal static partial class SystemConfigurationNames
{
    const string SystemConfigurationLibrary = "/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration";

    [LibraryImport(SystemConfigurationLibrary)]
    private static partial IntPtr SCDynamicStoreCopyComputerName(IntPtr store, IntPtr encoding);


    public static string? GetComputerName()
    {
        var handle = SCDynamicStoreCopyComputerName(IntPtr.Zero, IntPtr.Zero);
        if (handle == IntPtr.Zero)
            return null;

        // Copy rule: we own the returned CFString, so release it once read
        return CoreFoundation.CFString.FromHandle(handle, true);
    }
}
