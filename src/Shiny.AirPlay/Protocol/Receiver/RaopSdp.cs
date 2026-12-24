using Shiny.AirPlay.Protocol.Audio;

namespace Shiny.AirPlay.Protocol.Receiver;


/// <summary>The parts of a RAOP ANNOUNCE body the receiver needs.</summary>
internal sealed record RaopSdp(string Codec, string? Fmtp, byte[]? RsaAesKey, byte[]? AesIv, int SampleRate, int Channels)
{
    public static RaopSdp Parse(string sdp)
    {
        string codec = "";
        string? fmtp = null;
        byte[]? key = null;
        byte[]? iv = null;
        var rate = 44100;
        var channels = 2;

        foreach (var line in sdp.Split('\n').Select(x => x.Trim()).Where(x => x.StartsWith("a=", StringComparison.Ordinal)))
        {
            var attr = line[2..];
            var colon = attr.IndexOf(':');
            if (colon > 0)
            {
                var name = attr[..colon];
                var value = attr[(colon + 1)..];
                switch (name)
                {
                    case "rtpmap":
                        // "96 AppleLossless" or "96 L16/44100/2"
                        var parts = value.Split(' ', 2);
                        var codecParts = (parts.Length > 1 ? parts[1] : "").Split('/');
                        codec = codecParts[0];
                        if (codecParts.Length > 1 && int.TryParse(codecParts[1], out var r))
                            rate = r;
                        if (codecParts.Length > 2 && int.TryParse(codecParts[2], out var c))
                            channels = c;
                        break;

                    case "fmtp":
                        fmtp = value;
                        break;

                    case "rsaaeskey":
                        key = FromBase64(value);
                        break;

                    case "aesiv":
                        iv = FromBase64(value);
                        break;
                }
            }
        }

        return new RaopSdp(codec, fmtp, key, iv, rate, channels);
    }


    /// <summary>The lowest sample rate the receiver accepts.</summary>
    public const int MinSampleRate = 8000;

    /// <summary>The highest sample rate the receiver accepts.</summary>
    public const int MaxSampleRate = 192000;

    /// <summary>The most channels the receiver accepts - it advertises stereo (<c>ch=2</c>).</summary>
    public const int MaxChannels = 2;

    /// <summary>
    /// The largest ALAC frame length the receiver accepts (RAOP uses 352, Apple's default is 4096). The jitter buffer
    /// holds 2048 decoded packets, so this bounds its memory.
    /// </summary>
    public const int MaxFramesPerPacket = 4096;

    /// <summary>Frames per packet for L16 (RAOP's packet size).</summary>
    public const int L16FramesPerPacket = 352;


    /// <summary>
    /// Works out what the stream will carry and checks it is something we can play. The values come straight from
    /// the network, so a zero or absurd sample rate / channel count is rejected here rather than reaching the
    /// playout maths. Throws <see cref="AirPlayNotSupportedException"/> for an unsupported codec and
    /// <see cref="InvalidDataException"/> (or <see cref="FormatException"/> for a malformed fmtp) for bad values.
    /// </summary>
    public (AirPlayAudioFormat Format, AlacConfig? Alac, int FramesPerPacket) ResolveFormat()
    {
        if (this.Codec.Equals("AppleLossless", StringComparison.OrdinalIgnoreCase))
        {
            var config = this.Fmtp != null ? AlacDecoder.ParseFmtp(this.Fmtp) : AlacConfig.Default;
            config.Validate();
            if (config.FrameLength > MaxFramesPerPacket)
                throw new InvalidDataException($"Unsupported AirPlay frame length {config.FrameLength}");

            ValidateFormat(config.SampleRate, config.NumChannels);
            return (new AirPlayAudioFormat(config.SampleRate, config.NumChannels, 16), config, config.FrameLength);
        }

        if (this.Codec.Equals("L16", StringComparison.OrdinalIgnoreCase))
        {
            ValidateFormat(this.SampleRate, this.Channels);
            return (new AirPlayAudioFormat(this.SampleRate, this.Channels, 16), null, L16FramesPerPacket);
        }

        throw new AirPlayNotSupportedException($"Unsupported AirPlay codec '{this.Codec}'");
    }


    static void ValidateFormat(int sampleRate, int channels)
    {
        if (sampleRate < MinSampleRate || sampleRate > MaxSampleRate)
            throw new InvalidDataException($"Unsupported AirPlay sample rate {sampleRate}");

        if (channels < 1 || channels > MaxChannels)
            throw new InvalidDataException($"Unsupported AirPlay channel count {channels}");
    }


    internal static byte[] FromBase64(string value)
    {
        var v = value.Trim();
        var pad = (4 - v.Length % 4) % 4;
        return Convert.FromBase64String(v + new string('=', pad));
    }
}
