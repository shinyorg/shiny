using System.Buffers.Binary;
using System.Diagnostics;
using Shiny.AirPlay.Protocol.Audio;
using Xunit;

namespace Shiny.AirPlay.Tests.Audio;


public class AlacEncoderTests
{
    [Theory]
    [InlineData(352, 2)]
    [InlineData(352, 1)]
    [InlineData(4096, 2)]
    public void RoundTripsThroughDecoder(int frames, int channels)
    {
        var pcm = AlacDecoderTests.TestSignal(frames, channels);
        var frame = new byte[AlacEncoder.MaxFrameSize(frames, channels)];
        var length = AlacEncoder.EncodeUncompressed(pcm, channels, frame, frames);

        var config = AlacConfig.Default with { FrameLength = frames, NumChannels = channels };
        var output = new byte[frames * channels * 2];
        var written = new AlacDecoder(config).Decode(frame.AsSpan(0, length), output);

        Assert.Equal(pcm.Length, written);
        Assert.Equal(pcm, output);
    }


    [Fact]
    public void FullFrameHasNoSizeField()
    {
        var pcm = new byte[352 * 4];
        BinaryPrimitives.WriteInt16LittleEndian(pcm, 0x1234);     // L
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2), -2); // R
        var frame = new byte[AlacEncoder.MaxFrameSize(352)];
        var length = AlacEncoder.EncodeUncompressed(pcm, 2, frame);

        // 23 header bits + 352 * 2 * 16 sample bits + 3 end bits = 11290 bits -> 1412 bytes (what Apple reports as the 352-frame upper bound)
        Assert.Equal(1412, length);

        // the 23 header bits: 001 (CPE) 0000 (instance) 000000000000 (unused) 0 (has size) 00 (shift) 1 (escape)
        var header = (frame[0] << 16) | (frame[1] << 8) | frame[2];
        Assert.Equal(1, header >> 21);               // CPE
        Assert.Equal(0, (header >> 17) & 0xF);       // instance
        Assert.Equal(0, (header >> 5) & 0xFFF);      // unused
        Assert.Equal(0, (header >> 4) & 1);          // has size
        Assert.Equal(0, (header >> 2) & 3);          // shift
        Assert.Equal(1, (header >> 1) & 1);          // escape

        // first left sample: 16 bits from bit 23
        var window = ((long)frame[2] << 32) | ((long)frame[3] << 24) | ((long)frame[4] << 16) | ((long)frame[5] << 8) | frame[6];
        Assert.Equal(0x1234, (int)((window >> 17) & 0xFFFF));
        Assert.Equal(0xFFFE, (int)((window >> 1) & 0xFFFF));

        // END tag right after the last sample (bit 23 + 11264), then zero padding
        var endBit = 23 + 352 * 2 * 16;
        var endTag = ((frame[endBit / 8] << 8 | frame[endBit / 8 + 1]) >> (13 - endBit % 8)) & 7;
        Assert.Equal(7, endTag);
    }


    [Fact]
    public void PartialFrameCarriesSampleCount()
    {
        var pcm = AlacDecoderTests.TestSignal(100, 2);
        var frame = new byte[AlacEncoder.MaxFrameSize(352)];
        var length = AlacEncoder.EncodeUncompressed(pcm, 2, frame);

        var header = (frame[0] << 16) | (frame[1] << 8) | frame[2];
        Assert.Equal(1, (header >> 4) & 1); // has size

        // 32-bit count right after the 23 header bits
        var window = ((ulong)frame[2] << 32) | ((ulong)frame[3] << 24) | ((ulong)frame[4] << 16) | ((ulong)frame[5] << 8) | frame[6];
        Assert.Equal(100u, (uint)((window >> 1) & 0xFFFFFFFF));
        Assert.Equal((23 + 32 + 100 * 32 + 3 + 7) / 8, length);

        var output = new byte[352 * 4];
        Assert.Equal(pcm.Length, new AlacDecoder(AlacConfig.Default).Decode(frame.AsSpan(0, length), output));
        Assert.Equal(pcm, output.AsSpan(0, pcm.Length).ToArray());
    }


    [Fact]
    public void MaxFrameSizeCoversEveryFrame()
    {
        Assert.Equal((23 + 32 + 352 * 32 + 3 + 7) / 8, AlacEncoder.MaxFrameSize(352));
        Assert.Equal((23 + 32 + 4096 * 48 + 3 + 7) / 8, AlacEncoder.MaxFrameSize(4096, 2, 24));
        var pcm = AlacDecoderTests.TestSignal(351, 2);
        Assert.True(AlacEncoder.EncodeUncompressed(pcm, 2, new byte[AlacEncoder.MaxFrameSize(352)]) <= AlacEncoder.MaxFrameSize(352));
    }


    [Fact]
    public void RejectsBadInput()
    {
        var dest = new byte[AlacEncoder.MaxFrameSize(4097)];
        Assert.Throws<ArgumentOutOfRangeException>(() => AlacEncoder.EncodeUncompressed(new byte[12], 3, dest));
        Assert.Throws<ArgumentException>(() => AlacEncoder.EncodeUncompressed(new byte[6], 2, dest));
        Assert.Throws<ArgumentException>(() => AlacEncoder.EncodeUncompressed(ReadOnlySpan<byte>.Empty, 2, dest));
        Assert.Throws<ArgumentException>(() => AlacEncoder.EncodeUncompressed(new byte[4097 * 4], 2, dest));
        Assert.Throws<ArgumentException>(() => AlacEncoder.EncodeUncompressed(new byte[352 * 4], 2, new byte[100]));
    }


    /// <summary>
    /// Wraps encoder frames in a CAF and has ffmpeg decode it. Runs only where an ffmpeg binary is
    /// found (Homebrew / /usr/local / /usr/bin / PATH); elsewhere it returns without asserting.
    /// </summary>
    [Theory]
    [InlineData(2, 10, 0)]    // ten full 352-frame packets
    [InlineData(2, 6, 123)]   // plus a partial last packet
    [InlineData(1, 4, 0)]
    public void FfmpegDecodesUncompressedFramesBitExact(int channels, int fullPackets, int lastPacketFrames)
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg == null)
            return;

        var totalFrames = fullPackets * 352 + lastPacketFrames;
        var pcm = AlacDecoderTests.TestSignal(totalFrames, channels, seed: 99);
        var packets = new List<byte[]>();
        var frameBytes = channels * 2;
        var offset = 0;
        while (offset < pcm.Length)
        {
            var take = Math.Min(352 * frameBytes, pcm.Length - offset);
            var frame = new byte[AlacEncoder.MaxFrameSize(352, channels)];
            var n = AlacEncoder.EncodeUncompressed(pcm.AsSpan(offset, take), channels, frame);
            packets.Add(frame.AsSpan(0, n).ToArray());
            offset += take;
        }

        var cookie = new byte[AlacConfig.CookieSize];
        (AlacConfig.Default with { NumChannels = channels }).WriteCookie(cookie);
        var caf = CafFile.WriteAlac(cookie, 44100, channels, 352, totalFrames, packets);

        var dir = Path.Combine(Path.GetTempPath(), "shiny-alac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = Path.Combine(dir, "in.caf");
            var output = Path.Combine(dir, "out.pcm");
            File.WriteAllBytes(input, caf);

            var psi = new ProcessStartInfo(ffmpeg)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            foreach (var arg in new[] { "-v", "error", "-y", "-i", input, "-f", "s16le", "-c:a", "pcm_s16le", output })
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi)!;
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"ffmpeg failed: {stderr}");

            var decoded = File.ReadAllBytes(output);
            Assert.True(decoded.Length > 0, "ffmpeg produced no audio");
            Assert.Equal(pcm.Length, decoded.Length);
            Assert.Equal(pcm, decoded);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }


    static string? FindFfmpeg()
    {
        var candidates = new List<string> { "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/usr/bin/ffmpeg" };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        candidates.AddRange(path
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => Path.Combine(x, exe)));

        return candidates.FirstOrDefault(File.Exists);
    }
}
