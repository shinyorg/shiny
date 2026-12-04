using System.Runtime.InteropServices;

namespace Shiny.AirPlay;


/// <summary>
/// The libpulse-simple blocking API - small, synchronous, and served by both PulseAudio and PipeWire
/// (pipewire-pulse), so one binding covers every mainstream Linux desktop.
/// </summary>
internal static partial class PulseSimple
{
    const string Library = "libpulse-simple.so.0";
    public const int StreamPlayback = 1;
    public const int StreamRecord = 2;
    public const int SampleS16LE = 3;
    public const string DefaultMonitor = "@DEFAULT_MONITOR@";


    [StructLayout(LayoutKind.Sequential)]
    public struct SampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }


    [StructLayout(LayoutKind.Sequential)]
    public struct BufferAttr
    {
        public uint MaxLength;
        public uint TLength;
        public uint PreBuf;
        public uint MinReq;
        public uint FragSize;
    }


    static readonly Lazy<bool> available = new(() =>
    {
        if (!OperatingSystem.IsLinux())
            return false;

        var loaded = NativeLibrary.TryLoad(Library, out var handle);
        if (loaded)
            NativeLibrary.Free(handle);

        return loaded;
    });

    public static bool IsAvailable => available.Value;


    [LibraryImport(Library, EntryPoint = "pa_simple_new", StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr New(
        string? server,
        string name,
        int direction,
        string? device,
        string streamName,
        in SampleSpec spec,
        IntPtr channelMap,
        in BufferAttr attr,
        out int error
    );

    [LibraryImport(Library, EntryPoint = "pa_simple_write")]
    public static unsafe partial int Write(IntPtr s, byte* data, nuint bytes, out int error);

    [LibraryImport(Library, EntryPoint = "pa_simple_read")]
    public static unsafe partial int Read(IntPtr s, byte* data, nuint bytes, out int error);

    [LibraryImport(Library, EntryPoint = "pa_simple_flush")]
    public static partial int Flush(IntPtr s, out int error);

    [LibraryImport(Library, EntryPoint = "pa_simple_free")]
    public static partial void Free(IntPtr s);

    [LibraryImport("libpulse.so.0", EntryPoint = "pa_strerror")]
    private static partial IntPtr StrError(int error);


    public static string Describe(int error)
    {
        try
        {
            return Marshal.PtrToStringUTF8(StrError(error)) ?? $"error {error}";
        }
        catch (DllNotFoundException)
        {
            return $"error {error}";
        }
    }


    /// <summary>Opens a stream, throwing <see cref="AirPlayException"/> with PulseAudio's reason on failure.</summary>
    public static IntPtr Open(int direction, string? device, string streamName, AirPlayAudioFormat format, TimeSpan buffer)
    {
        var spec = new SampleSpec { Format = SampleS16LE, Rate = (uint)format.SampleRate, Channels = (byte)format.Channels };
        var bytes = (uint)(format.BytesPerSecond * buffer.TotalSeconds);
        var attr = direction == StreamPlayback
            ? new BufferAttr { MaxLength = uint.MaxValue, TLength = bytes, PreBuf = uint.MaxValue, MinReq = uint.MaxValue, FragSize = uint.MaxValue }
            : new BufferAttr { MaxLength = uint.MaxValue, TLength = uint.MaxValue, PreBuf = uint.MaxValue, MinReq = uint.MaxValue, FragSize = bytes };

        var handle = New(null, AppDomain.CurrentDomain.FriendlyName, direction, device, streamName, spec, IntPtr.Zero, attr, out var error);
        if (handle == IntPtr.Zero)
            throw new AirPlayException($"Could not open a PulseAudio {(direction == StreamPlayback ? "playback" : "record")} stream - {Describe(error)}");

        return handle;
    }
}
