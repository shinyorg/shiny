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


    internal static byte[] FromBase64(string value)
    {
        var v = value.Trim();
        var pad = (4 - v.Length % 4) % 4;
        return Convert.FromBase64String(v + new string('=', pad));
    }
}
