using System.Buffers.Binary;

namespace Shiny.AirPlay.Protocol.Audio;


/// <summary>
/// Writes "uncompressed" ALAC frames (escape flag set): the samples verbatim inside an ALAC element,
/// which is what AirPlay senders such as raop_play / libraop send and every ALAC decoder accepts.
/// </summary>
/// <remarks>
/// Frame layout: 3-bit element tag (SCE = 0 for mono, CPE = 1 for stereo), 4-bit instance tag (0),
/// 12 unused bits, 1-bit "has size" (partial frame) flag, 2-bit shift (0), 1-bit escape (1),
/// [32-bit sample count when partial], samples big-endian interleaved per frame, 3-bit END (7),
/// zero padding to a byte boundary.
/// </remarks>
internal static class AlacEncoder
{
    /// <summary>The most sample frames one frame may carry (Apple's default frame length).</summary>
    public const int MaxFramesPerPacket = 4096;

    const int HeaderBits = 3 + 4 + 12 + 1 + 2 + 1;
    const int PartialFrameBits = 32;
    const int EndBits = 3;


    /// <summary>The largest frame <see cref="EncodeUncompressed"/> can write for this many sample frames.</summary>
    public static int MaxFrameSize(int framesPerPacket, int channels = 2, int bitDepth = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(framesPerPacket);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitDepth);

        var bits = HeaderBits + PartialFrameBits + ((long)framesPerPacket * channels * bitDepth) + EndBits;
        return checked((int)((bits + 7) / 8));
    }


    /// <summary>
    /// Writes one uncompressed ALAC frame holding <c>pcm.Length / (2 * channels)</c> sample frames
    /// (at most <see cref="MaxFramesPerPacket"/>) of interleaved s16le PCM. The partial frame flag
    /// and sample count are written when that differs from <paramref name="frameLength"/> (the
    /// stream's configured frames per packet - 352 for RAOP). Returns the bytes written.
    /// </summary>
    public static int EncodeUncompressed(ReadOnlySpan<byte> pcmS16leInterleaved, int channels, Span<byte> destination, int frameLength = 352)
    {
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Only mono and stereo are supported");

        var frameBytes = 2 * channels;
        if (pcmS16leInterleaved.Length % frameBytes != 0)
            throw new ArgumentException($"PCM length must be a multiple of {frameBytes} bytes", nameof(pcmS16leInterleaved));

        var frames = pcmS16leInterleaved.Length / frameBytes;
        if (frames < 1 || frames > MaxFramesPerPacket)
            throw new ArgumentException($"A frame carries 1 to {MaxFramesPerPacket} sample frames, got {frames}", nameof(pcmS16leInterleaved));

        var partial = frames != frameLength;
        var size = (HeaderBits + (partial ? PartialFrameBits : 0) + (frames * channels * 16) + EndBits + 7) / 8;
        if (destination.Length < size)
            throw new ArgumentException($"Destination needs {size} bytes, got {destination.Length}", nameof(destination));

        var writer = new BitWriter(destination);
        writer.Write(channels == 2 ? 1u : 0u, 3); // element tag: CPE / SCE
        writer.Write(0, 4);                        // element instance tag
        writer.Write(0, 12);                       // unused
        writer.Write(partial ? 1u : 0u, 1);        // has size (partial frame)
        writer.Write(0, 2);                        // bytes shifted
        writer.Write(1, 1);                        // escape: uncompressed

        if (partial)
            writer.Write((uint)frames, 32);

        var count = frames * channels;
        for (var i = 0; i < count; i++)
            writer.Write((ushort)BinaryPrimitives.ReadInt16LittleEndian(pcmS16leInterleaved.Slice(i * 2, 2)), 16);

        writer.Write(7, 3); // ID_END
        var written = writer.Flush();
        return written;
    }


    ref struct BitWriter
    {
        readonly Span<byte> buffer;
        ulong accumulator;
        int pending; // bits held in the accumulator (< 8 between writes)
        int offset;


        public BitWriter(Span<byte> buffer)
        {
            this.buffer = buffer;
            this.accumulator = 0;
            this.pending = 0;
            this.offset = 0;
        }


        public void Write(uint value, int numBits)
        {
            var mask = numBits == 32 ? 0xFFFFFFFFul : (1ul << numBits) - 1;
            this.accumulator = (this.accumulator << numBits) | (value & mask);
            this.pending += numBits;

            while (this.pending >= 8)
            {
                this.pending -= 8;
                this.buffer[this.offset++] = (byte)(this.accumulator >> this.pending);
            }
        }


        // pads the last byte with zero bits and returns the total bytes written
        public int Flush()
        {
            if (this.pending > 0)
            {
                this.buffer[this.offset++] = (byte)(this.accumulator << (8 - this.pending));
                this.pending = 0;
            }
            return this.offset;
        }
    }
}
