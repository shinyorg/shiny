using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Shiny.AirPlay;


// Core Audio (WASAPI) through source-generated COM - [GeneratedComInterface] + StrategyBasedComWrappers - so it is
// trim and AOT safe. Every method is [PreserveSig] and takes raw pointers: the HRESULT comes back as-is (the callers
// need AUDCLNT_E_DEVICE_INVALIDATED) and interface out-parameters are wrapped explicitly with CoreAudio.Wrap.
//
// The vtable order is the declaration order in the Windows SDK headers (mmdeviceapi.h, audioclient.h); IUnknown's
// three methods are implicit. Methods this library never calls are still declared - with pointer-sized placeholder
// parameters - because they hold vtable slots.


/// <summary>IMMDeviceEnumerator (mmdeviceapi.h).</summary>
[GeneratedComInterface]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal unsafe partial interface IMMDeviceEnumerator
{
    // HRESULT EnumAudioEndpoints(EDataFlow dataFlow, DWORD dwStateMask, IMMDeviceCollection **ppDevices)
    [PreserveSig]
    int EnumAudioEndpoints(int dataFlow, uint stateMask, nint* devices);

    // HRESULT GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, IMMDevice **ppEndpoint)
    [PreserveSig]
    int GetDefaultAudioEndpoint(int dataFlow, int role, nint* endpoint);

    // HRESULT GetDevice(LPCWSTR pwstrId, IMMDevice **ppDevice)
    [PreserveSig]
    int GetDevice(char* id, nint* device);

    // HRESULT RegisterEndpointNotificationCallback(IMMNotificationClient *pClient)
    [PreserveSig]
    int RegisterEndpointNotificationCallback(nint client);

    // HRESULT UnregisterEndpointNotificationCallback(IMMNotificationClient *pClient)
    [PreserveSig]
    int UnregisterEndpointNotificationCallback(nint client);
}


/// <summary>IMMDevice (mmdeviceapi.h).</summary>
[GeneratedComInterface]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal unsafe partial interface IMMDevice
{
    // HRESULT Activate(REFIID iid, DWORD dwClsCtx, PROPVARIANT *pActivationParams, void **ppInterface)
    [PreserveSig]
    int Activate(Guid* iid, uint clsCtx, nint activationParams, nint* @interface);

    // HRESULT OpenPropertyStore(DWORD stgmAccess, IPropertyStore **ppProperties)
    [PreserveSig]
    int OpenPropertyStore(uint access, nint* properties);

    // HRESULT GetId(LPWSTR *ppstrId)
    [PreserveSig]
    int GetId(nint* id);

    // HRESULT GetState(DWORD *pdwState)
    [PreserveSig]
    int GetState(uint* state);
}


/// <summary>IAudioClient (audioclient.h).</summary>
[GeneratedComInterface]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
internal unsafe partial interface IAudioClient
{
    // HRESULT Initialize(AUDCLNT_SHAREMODE ShareMode, DWORD StreamFlags, REFERENCE_TIME hnsBufferDuration,
    //                    REFERENCE_TIME hnsPeriodicity, const WAVEFORMATEX *pFormat, LPCGUID AudioSessionGuid)
    [PreserveSig]
    int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, WaveFormatEx* format, Guid* audioSessionGuid);

    // HRESULT GetBufferSize(UINT32 *pNumBufferFrames)
    [PreserveSig]
    int GetBufferSize(uint* bufferFrames);

    // HRESULT GetStreamLatency(REFERENCE_TIME *phnsLatency)
    [PreserveSig]
    int GetStreamLatency(long* latency);

    // HRESULT GetCurrentPadding(UINT32 *pNumPaddingFrames)
    [PreserveSig]
    int GetCurrentPadding(uint* paddingFrames);

    // HRESULT IsFormatSupported(AUDCLNT_SHAREMODE ShareMode, const WAVEFORMATEX *pFormat, WAVEFORMATEX **ppClosestMatch)
    [PreserveSig]
    int IsFormatSupported(int shareMode, WaveFormatEx* format, WaveFormatEx** closestMatch);

    // HRESULT GetMixFormat(WAVEFORMATEX **ppDeviceFormat) - free with CoTaskMemFree
    [PreserveSig]
    int GetMixFormat(WaveFormatEx** deviceFormat);

    // HRESULT GetDevicePeriod(REFERENCE_TIME *phnsDefaultDevicePeriod, REFERENCE_TIME *phnsMinimumDevicePeriod)
    [PreserveSig]
    int GetDevicePeriod(long* defaultDevicePeriod, long* minimumDevicePeriod);

    // HRESULT Start(void)
    [PreserveSig]
    int Start();

    // HRESULT Stop(void)
    [PreserveSig]
    int Stop();

    // HRESULT Reset(void)
    [PreserveSig]
    int Reset();

    // HRESULT SetEventHandle(HANDLE eventHandle)
    [PreserveSig]
    int SetEventHandle(nint eventHandle);

    // HRESULT GetService(REFIID riid, void **ppv)
    [PreserveSig]
    int GetService(Guid* riid, nint* service);
}


/// <summary>IAudioRenderClient (audioclient.h).</summary>
[GeneratedComInterface]
[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
internal unsafe partial interface IAudioRenderClient
{
    // HRESULT GetBuffer(UINT32 NumFramesRequested, BYTE **ppData)
    [PreserveSig]
    int GetBuffer(uint framesRequested, byte** data);

    // HRESULT ReleaseBuffer(UINT32 NumFramesWritten, DWORD dwFlags)
    [PreserveSig]
    int ReleaseBuffer(uint framesWritten, uint flags);
}


/// <summary>IAudioCaptureClient (audioclient.h).</summary>
[GeneratedComInterface]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
internal unsafe partial interface IAudioCaptureClient
{
    // HRESULT GetBuffer(BYTE **ppData, UINT32 *pNumFramesToRead, DWORD *pdwFlags, UINT64 *pu64DevicePosition,
    //                   UINT64 *pu64QPCPosition)
    [PreserveSig]
    int GetBuffer(byte** data, uint* framesToRead, uint* flags, ulong* devicePosition, ulong* qpcPosition);

    // HRESULT ReleaseBuffer(UINT32 NumFramesRead)
    [PreserveSig]
    int ReleaseBuffer(uint framesRead);

    // HRESULT GetNextPacketSize(UINT32 *pNumFramesInNextPacket)
    [PreserveSig]
    int GetNextPacketSize(uint* framesInNextPacket);
}


/// <summary>
/// WAVEFORMATEX (mmeapi.h). The SDK declares it inside pshpack1.h, so it is byte packed: 18 bytes, with
/// nSamplesPerSec at offset 4 and cbSize at offset 16.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatEx
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort Size;
}


/// <summary>
/// WAVEFORMATEXTENSIBLE (mmreg.h), also byte packed: 40 bytes - Format (18), wValidBitsPerSample (2, a union with
/// wSamplesPerBlock / wReserved), dwChannelMask (4), SubFormat (16).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatExtensible
{
    public WaveFormatEx Format;
    public ushort ValidBitsPerSample;
    public uint ChannelMask;
    public Guid SubFormat;
}


internal static unsafe partial class CoreAudio
{
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    // ksmedia.h: KSDATAFORMAT_SUBTYPE_PCM / KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
    public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    // mmreg.h
    public const ushort WAVE_FORMAT_PCM = 0x0001;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    // EDataFlow / ERole
    public const int eRender = 0;
    public const int eConsole = 0;

    // AUDCLNT_SHAREMODE
    public const int AUDCLNT_SHAREMODE_SHARED = 0;

    // AUDCLNT_STREAMFLAGS_* (audiosessiontypes.h / audioclient.h)
    public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    public const uint AUDCLNT_STREAMFLAGS_NOPERSIST = 0x00080000;
    public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;

    // _AUDCLNT_BUFFERFLAGS
    public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    // CLSCTX_ALL = INPROC_SERVER | INPROC_HANDLER | LOCAL_SERVER | REMOTE_SERVER
    public const uint CLSCTX_ALL = 0x1 | 0x2 | 0x4 | 0x10;

    // COINIT_MULTITHREADED
    public const uint COINIT_MULTITHREADED = 0x0;

    // HRESULTs (audioclient.h: AUDCLNT_ERR(n) = MAKE_HRESULT(1, FACILITY_AUDCLNT = 0x889, n))
    public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    public const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
    public const int AUDCLNT_E_RESOURCES_INVALIDATED = unchecked((int)0x88890026);
    public const int E_NOTFOUND = unchecked((int)0x80070490); // HRESULT_FROM_WIN32(ERROR_NOT_FOUND) - no endpoint at all

    static readonly StrategyBasedComWrappers wrappers = new();


    /// <summary>The device went away (unplugged, disabled, default changed under exclusive use, audio service restarted).</summary>
    public static bool IsDeviceGone(int hr) =>
        hr == AUDCLNT_E_DEVICE_INVALIDATED ||
        hr == AUDCLNT_E_SERVICE_NOT_RUNNING ||
        hr == AUDCLNT_E_RESOURCES_INVALIDATED ||
        hr == E_NOTFOUND;


    public static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0)
            throw new WasapiException(operation, hr);
    }


    public static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        var clsid = CLSID_MMDeviceEnumerator;
        var iid = IID_IMMDeviceEnumerator;
        var hr = CoCreateInstance(&clsid, 0, CLSCTX_ALL, &iid, out var ptr);
        ThrowIfFailed(hr, "CoCreateInstance(MMDeviceEnumerator)");
        return Wrap<IMMDeviceEnumerator>(ptr);
    }


    public static IMMDevice GetDefaultRenderDevice(IMMDeviceEnumerator enumerator)
    {
        nint ptr = 0;
        var hr = enumerator.GetDefaultAudioEndpoint(eRender, eConsole, &ptr);
        ThrowIfFailed(hr, "IMMDeviceEnumerator.GetDefaultAudioEndpoint");
        return Wrap<IMMDevice>(ptr);
    }


    public static IAudioClient ActivateAudioClient(IMMDevice device)
    {
        var iid = IID_IAudioClient;
        nint ptr = 0;
        var hr = device.Activate(&iid, CLSCTX_ALL, 0, &ptr);
        ThrowIfFailed(hr, "IMMDevice.Activate(IAudioClient)");
        return Wrap<IAudioClient>(ptr);
    }


    public static T GetService<T>(IAudioClient client, Guid iid) where T : class
    {
        nint ptr = 0;
        var hr = client.GetService(&iid, &ptr);
        ThrowIfFailed(hr, "IAudioClient.GetService");
        return Wrap<T>(ptr);
    }


    /// <summary>Wraps a COM pointer in its own RCW and drops the caller's reference (the RCW holds one).</summary>
    public static T Wrap<T>(nint ptr) where T : class
    {
        try
        {
            return (T)wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }


    /// <summary>Releases the RCW's COM reference now, on this thread, instead of leaving it to the finalizer.</summary>
    public static void Release(object? comObject)
    {
        if (comObject is ComObject com)
            com.FinalRelease();
    }


    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* clsid, nint outer, uint clsContext, Guid* iid, out nint ppv);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();
}


/// <summary>A WASAPI call failed. <see cref="Exception.HResult"/> is the HRESULT.</summary>
internal sealed class WasapiException : AirPlayException
{
    public WasapiException(string operation, int hr) : base($"{operation} failed with HRESULT 0x{hr:X8}")
        => this.HResult = hr;

    public bool IsDeviceGone => CoreAudio.IsDeviceGone(this.HResult);
}
