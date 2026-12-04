using System.Buffers.Binary;

namespace Shiny.AirPlay.Protocol.Audio;


/// <summary>
/// The ALAC decoder configuration (Apple's <c>ALACSpecificConfig</c>). RAOP carries it as the SDP
/// <c>a=fmtp:96</c> values, in this order; containers carry it as a 24-byte big-endian magic cookie.
/// </summary>
internal sealed record AlacConfig(
    int FrameLength,
    int CompatibleVersion,
    int BitDepth,
    int Pb,
    int Mb,
    int Kb,
    int NumChannels,
    int MaxRun,
    int MaxFrameBytes,
    int AvgBitRate,
    int SampleRate
)
{
    /// <summary>Size of the big-endian <c>ALACSpecificConfig</c> in a magic cookie.</summary>
    public const int CookieSize = 24;

    /// <summary>The largest frame length the decoder accepts (Apple's default is 4096, RAOP uses 352).</summary>
    public const int MaxFrameLength = 1 << 16;


    /// <summary>What RAOP (AirPlay 1) uses: <c>352 0 16 40 10 14 2 255 0 0 44100</c>.</summary>
    public static AlacConfig Default { get; } = new(352, 0, 16, 40, 10, 14, 2, 255, 0, 0, 44100);


    /// <summary>Throws <see cref="InvalidDataException"/> when the decoder cannot use this configuration.</summary>
    public void Validate()
    {
        if (this.FrameLength < 1 || this.FrameLength > MaxFrameLength)
            throw new InvalidDataException($"Unsupported ALAC frame length {this.FrameLength}");

        if (this.CompatibleVersion != 0)
            throw new InvalidDataException($"Unsupported ALAC compatible version {this.CompatibleVersion}");

        if (this.BitDepth is not (16 or 20 or 24 or 32))
            throw new InvalidDataException($"Unsupported ALAC bit depth {this.BitDepth}");

        if (this.NumChannels < 1 || this.NumChannels > 8)
            throw new InvalidDataException($"Unsupported ALAC channel count {this.NumChannels}");

        if (this.Pb is < 0 or > 255 || this.Mb is < 0 or > 255 || this.Kb is < 0 or > 31)
            throw new InvalidDataException("ALAC rice parameters out of range");
    }


    /// <summary>Writes the 24-byte big-endian <c>ALACSpecificConfig</c> (a magic cookie with no atom header).</summary>
    public int WriteCookie(Span<byte> destination)
    {
        if (destination.Length < CookieSize)
            throw new ArgumentException("Destination needs 24 bytes", nameof(destination));

        BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)this.FrameLength);
        destination[4] = (byte)this.CompatibleVersion;
        destination[5] = (byte)this.BitDepth;
        destination[6] = (byte)this.Pb;
        destination[7] = (byte)this.Mb;
        destination[8] = (byte)this.Kb;
        destination[9] = (byte)this.NumChannels;
        BinaryPrimitives.WriteUInt16BigEndian(destination[10..], (ushort)this.MaxRun);
        BinaryPrimitives.WriteUInt32BigEndian(destination[12..], (uint)this.MaxFrameBytes);
        BinaryPrimitives.WriteUInt32BigEndian(destination[16..], (uint)this.AvgBitRate);
        BinaryPrimitives.WriteUInt32BigEndian(destination[20..], (uint)this.SampleRate);
        return CookieSize;
    }
}
