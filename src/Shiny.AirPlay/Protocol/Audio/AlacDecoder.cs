// Ported from Apple's ALAC reference decoder (codec/ALACDecoder.cpp, codec/matrix_dec.c),
// https://github.com/macosforge/alac
//
// Copyright (c) 2004-2011 Apple Inc. All rights reserved.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//
// Modifications: C# port. The element loop, header parsing and predictor/unmix steps follow
// ALACDecoder::Decode; the per-bit-depth unmix/copy routines of matrix_dec.c are folded into one
// integer path that produces native-precision samples, which Decode then truncates to s16le.
// Low "shifted off" bits are restored for every bit depth (the C code only does so for 24/32-bit),
// errors throw InvalidDataException instead of returning status codes, and SDP fmtp parsing is new.

using System.Buffers.Binary;
using System.Globalization;

namespace Shiny.AirPlay.Protocol.Audio;


/// <summary>
/// Apple Lossless (ALAC) frame decoder. One instance per stream (not thread safe).
/// </summary>
internal sealed class AlacDecoder
{
    // element tags
    const int IdSce = 0; // single channel element
    const int IdCpe = 1; // channel pair element
    const int IdCce = 2; // coupling channel element (unsupported)
    const int IdLfe = 3; // LFE channel element
    const int IdDse = 4; // data stream element
    const int IdPce = 5; // program config element (unsupported)
    const int IdFil = 6; // filler element
    const int IdEnd = 7; // frame end

    readonly AlacConfig config;
    readonly int[] mixBufferU;
    readonly int[] mixBufferV;
    readonly int[] predictor;
    readonly ushort[] shiftBuffer;
    readonly int[] samples;
    readonly short[] coefsU = new short[32]; // max possible size is 32 although 16 is the current limit
    readonly short[] coefsV = new short[32];


    public AlacDecoder(AlacConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();

        this.config = config;
        this.mixBufferU = new int[config.FrameLength];
        this.mixBufferV = new int[config.FrameLength];
        this.predictor = new int[config.FrameLength];
        this.shiftBuffer = new ushort[config.FrameLength * 2];
        this.samples = new int[config.FrameLength * config.NumChannels];
    }


    public AlacConfig Config => this.config;

    /// <summary>The largest output <see cref="Decode"/> can produce for one frame, in bytes.</summary>
    public int MaxOutputBytes => this.config.FrameLength * this.config.NumChannels * 2;


    /// <summary>
    /// Parses the RAOP SDP format parameters, e.g. <c>96 352 0 16 40 10 14 2 255 0 0 44100</c>
    /// (the leading payload type and an <c>a=fmtp:</c> prefix are optional).
    /// </summary>
    public static AlacConfig ParseFmtp(string fmtp)
    {
        ArgumentNullException.ThrowIfNull(fmtp);

        var text = fmtp.Trim();
        if (text.StartsWith("a=", StringComparison.OrdinalIgnoreCase))
            text = text[2..];

        if (text.StartsWith("fmtp:", StringComparison.OrdinalIgnoreCase))
            text = text[5..];

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var values = parts.Length switch
        {
            12 => parts[1..],
            11 => parts,
            _ => throw new FormatException($"ALAC fmtp needs 11 values (plus an optional payload type), got {parts.Length}: '{fmtp}'")
        };

        var v = new int[11];
        for (var i = 0; i < v.Length; i++)
        {
            if (!Int32.TryParse(values[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out v[i]))
                throw new FormatException($"Invalid ALAC fmtp value '{values[i]}' in '{fmtp}'");
        }

        return new AlacConfig(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10]);
    }


    /// <summary>
    /// Parses a 24-byte big-endian <c>ALACSpecificConfig</c>, optionally preceded by the 12-byte
    /// <c>frma</c> and/or <c>alac</c> atom headers that MP4/QuickTime/CAF cookies may carry.
    /// </summary>
    public static AlacConfig ParseMagicCookie(ReadOnlySpan<byte> cookie)
    {
        // skip format ('frma') atom if present
        if (HasAtom(cookie, "frma"u8))
            cookie = cookie[12..];

        // skip 'alac' atom header if present
        if (HasAtom(cookie, "alac"u8))
            cookie = cookie[12..];

        if (cookie.Length < AlacConfig.CookieSize)
            throw new FormatException($"ALAC magic cookie is {cookie.Length} bytes, needs {AlacConfig.CookieSize}");

        return new AlacConfig(
            (int)BinaryPrimitives.ReadUInt32BigEndian(cookie),
            cookie[4],
            cookie[5],
            cookie[6],
            cookie[7],
            cookie[8],
            cookie[9],
            BinaryPrimitives.ReadUInt16BigEndian(cookie[10..]),
            (int)BinaryPrimitives.ReadUInt32BigEndian(cookie[12..]),
            (int)BinaryPrimitives.ReadUInt32BigEndian(cookie[16..]),
            (int)BinaryPrimitives.ReadUInt32BigEndian(cookie[20..])
        );
    }


    /// <summary>
    /// Decodes one ALAC frame to interleaved s16le (20/24/32-bit streams are truncated to their top 16 bits).
    /// Returns the bytes written: sample frames * <see cref="AlacConfig.NumChannels"/> * 2.
    /// </summary>
    /// <exception cref="InvalidDataException">The frame is corrupt or uses an unsupported element.</exception>
    public int Decode(ReadOnlySpan<byte> frame, Span<byte> pcmS16leOut)
    {
        var frames = this.DecodeSamples(frame, this.samples);
        var count = frames * this.config.NumChannels;
        var bytes = count * 2;
        if (pcmS16leOut.Length < bytes)
            throw new ArgumentException($"Output needs {bytes} bytes, got {pcmS16leOut.Length}", nameof(pcmS16leOut));

        var shift = this.config.BitDepth - 16;
        for (var i = 0; i < count; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcmS16leOut.Slice(i * 2, 2), (short)(this.samples[i] >> shift));

        return bytes;
    }


    /// <summary>
    /// Decodes one ALAC frame to interleaved signed samples at the stream's own bit depth
    /// (sign extended, not scaled). Returns the number of sample frames (per channel).
    /// </summary>
    internal int DecodeSamples(ReadOnlySpan<byte> frame, Span<int> output)
    {
        var numChannels = this.config.NumChannels;
        var numSamples = this.config.FrameLength;
        if (output.Length < numSamples * numChannels)
            throw new ArgumentException("Output buffer is smaller than FrameLength * NumChannels", nameof(output));

        var bits = new AlacBitReader(frame);
        var channelIndex = 0;
        var done = false;
        var coefsU = this.coefsU.AsSpan();
        var coefsV = this.coefsV.AsSpan();

        while (!done)
        {
            // bail if we ran off the end of the buffer
            if (bits.Position >= bits.TotalBits)
                throw new InvalidDataException("ALAC frame ended before the END element");

            var tag = (int)bits.Read(3);
            switch (tag)
            {
                case IdSce:
                case IdLfe:
                    numSamples = this.DecodeSingle(ref bits, numSamples, coefsU, output, channelIndex);
                    channelIndex += 1;
                    break;

                case IdCpe:
                    // if decoding this pair would take us over the max channels limit, stop here
                    if (channelIndex + 2 > numChannels)
                    {
                        done = true;
                    }
                    else
                    {
                        numSamples = this.DecodePair(ref bits, numSamples, coefsU, coefsV, output, channelIndex);
                        channelIndex += 2;
                    }
                    break;

                case IdDse:
                    SkipDataStreamElement(ref bits);
                    break;

                case IdFil:
                    SkipFillElement(ref bits);
                    break;

                case IdEnd:
                    bits.ByteAlign();
                    done = true;
                    break;

                default: // IdCce, IdPce
                    throw new InvalidDataException($"Unsupported ALAC element {tag}");
            }

            // once every channel is decoded, stop (protects against a config/bitstream mismatch or trailing junk)
            if (channelIndex >= numChannels)
                done = true;
        }

        // fill any channels the frame did not carry with silence
        for (var ch = channelIndex; ch < numChannels; ch++)
        {
            for (var i = 0; i < numSamples; i++)
                output[i * numChannels + ch] = 0;
        }

        return numSamples;
    }


    int DecodeSingle(ref AlacBitReader bits, int numSamples, Span<short> coefsU, Span<int> output, int channelIndex)
    {
        var bitDepth = this.config.BitDepth;
        var numChannels = this.config.NumChannels;
        if (channelIndex >= numChannels)
            throw new InvalidDataException("ALAC frame has more channels than the configuration");

        bits.Read(4); // element instance tag

        // the 12 unused header bits
        if (bits.Read(12) != 0)
            throw new InvalidDataException("ALAC element header is corrupt");

        // 1-bit "partial frame" flag, 2-bit "shift-off" flag & 1-bit "escape" flag
        var headerByte = bits.Read(4);
        var partialFrame = headerByte >> 3;
        var bytesShifted = (int)((headerByte >> 1) & 0x3u);
        if (bytesShifted == 3)
            throw new InvalidDataException("ALAC element header is corrupt");

        var escapeFlag = headerByte & 0x1;
        var chanBits = bitDepth - (bytesShifted * 8);

        // a partial frame overrides the sample count
        if (partialFrame != 0)
            numSamples = this.ReadPartialFrameLength(ref bits);

        var shiftBitsPosition = 0;
        var mixU = this.mixBufferU.AsSpan(0, numSamples);

        if (escapeFlag == 0)
        {
            if (chanBits > 32)
                throw new InvalidDataException("ALAC sample size is out of range");

            // compressed frame, read rest of parameters (mixing is meaningless for mono)
            bits.Read(8); // mixBits
            bits.Read(8); // mixRes

            headerByte = bits.Read(8);
            var modeU = (int)(headerByte >> 4);
            var denShiftU = (int)(headerByte & 0xfu);

            headerByte = bits.Read(8);
            var pbFactorU = headerByte >> 5;
            var numU = (int)(headerByte & 0x1fu);

            for (var i = 0; i < numU; i++)
                coefsU[i] = unchecked((short)bits.Read(16));

            // if shift active, skip the shift buffer but remember where it starts
            if (bytesShifted != 0)
            {
                shiftBitsPosition = bits.Position;
                bits.Advance(bytesShifted * 8 * numSamples);
            }

            this.DecompressChannel(ref bits, numSamples, chanBits, pbFactorU, modeU, coefsU, numU, denShiftU, mixU);
        }
        else
        {
            // uncompressed frame, copy data into the mix buffer to use common output code
            ReadVerbatim(ref bits, mixU, chanBits);
            bytesShifted = 0;
        }

        if (bits.IsOverrun)
            throw new InvalidDataException("ALAC frame ended inside an element");

        var shift = bytesShifted * 8;
        if (bytesShifted != 0)
        {
            var shiftBits = bits;
            shiftBits.Position = shiftBitsPosition;
            for (var i = 0; i < numSamples; i++)
                this.shiftBuffer[i] = (ushort)shiftBits.Read(shift);
        }

        var outShift = 32 - bitDepth;
        for (var i = 0; i < numSamples; i++)
        {
            var val = mixU[i];
            if (bytesShifted != 0)
                val = (val << shift) | this.shiftBuffer[i];

            output[i * numChannels + channelIndex] = (val << outShift) >> outShift;
        }

        return numSamples;
    }


    int DecodePair(ref AlacBitReader bits, int numSamples, Span<short> coefsU, Span<short> coefsV, Span<int> output, int channelIndex)
    {
        var bitDepth = this.config.BitDepth;
        var numChannels = this.config.NumChannels;

        bits.Read(4); // element instance tag

        // the 12 unused header bits
        if (bits.Read(12) != 0)
            throw new InvalidDataException("ALAC element header is corrupt");

        // 1-bit "partial frame" flag, 2-bit "shift-off" flag & 1-bit "escape" flag
        var headerByte = bits.Read(4);
        var partialFrame = headerByte >> 3;
        var bytesShifted = (int)((headerByte >> 1) & 0x3u);
        if (bytesShifted == 3)
            throw new InvalidDataException("ALAC element header is corrupt");

        var escapeFlag = headerByte & 0x1;
        var chanBits = bitDepth - (bytesShifted * 8) + 1;

        // a partial frame overrides the sample count
        if (partialFrame != 0)
            numSamples = this.ReadPartialFrameLength(ref bits);

        var shiftBitsPosition = 0;
        var mixU = this.mixBufferU.AsSpan(0, numSamples);
        var mixV = this.mixBufferV.AsSpan(0, numSamples);
        var mixBits = 0;
        var mixRes = 0;

        if (escapeFlag == 0)
        {
            if (chanBits > 32)
                throw new InvalidDataException("ALAC sample size is out of range");

            // compressed frame, read rest of parameters
            mixBits = (int)bits.Read(8);
            mixRes = unchecked((sbyte)bits.Read(8));

            headerByte = bits.Read(8);
            var modeU = (int)(headerByte >> 4);
            var denShiftU = (int)(headerByte & 0xfu);

            headerByte = bits.Read(8);
            var pbFactorU = headerByte >> 5;
            var numU = (int)(headerByte & 0x1fu);
            for (var i = 0; i < numU; i++)
                coefsU[i] = unchecked((short)bits.Read(16));

            headerByte = bits.Read(8);
            var modeV = (int)(headerByte >> 4);
            var denShiftV = (int)(headerByte & 0xfu);

            headerByte = bits.Read(8);
            var pbFactorV = headerByte >> 5;
            var numV = (int)(headerByte & 0x1fu);
            for (var i = 0; i < numV; i++)
                coefsV[i] = unchecked((short)bits.Read(16));

            // if shift active, skip the interleaved shifted values but remember where they start
            if (bytesShifted != 0)
            {
                shiftBitsPosition = bits.Position;
                bits.Advance(bytesShifted * 8 * 2 * numSamples);
            }

            // "left" (u) then "right" (v) channel
            this.DecompressChannel(ref bits, numSamples, chanBits, pbFactorU, modeU, coefsU, numU, denShiftU, mixU);
            this.DecompressChannel(ref bits, numSamples, chanBits, pbFactorV, modeV, coefsV, numV, denShiftV, mixV);
        }
        else
        {
            // uncompressed frame: interleaved samples at the full bit depth
            ReadVerbatimPair(ref bits, mixU, mixV, bitDepth);
            bytesShifted = 0;
        }

        if (bits.IsOverrun)
            throw new InvalidDataException("ALAC frame ended inside an element");

        var shift = bytesShifted * 8;
        if (bytesShifted != 0)
        {
            var shiftBits = bits;
            shiftBits.Position = shiftBitsPosition;
            for (var i = 0; i < numSamples * 2; i += 2)
            {
                this.shiftBuffer[i] = (ushort)shiftBits.Read(shift);
                this.shiftBuffer[i + 1] = (ushort)shiftBits.Read(shift);
            }
        }

        // un-mix - mixRes = 0 means just interleave, which is also the path for uncompressed frames.
        // The generalized middle-side inverse:  L = u + v - [mixRes * v / 2^mixBits];  R = L - v
        var outShift = 32 - bitDepth;
        unchecked
        {
            for (var i = 0; i < numSamples; i++)
            {
                int l;
                int r;
                if (mixRes != 0)
                {
                    l = mixU[i] + mixV[i] - ((mixRes * mixV[i]) >> mixBits);
                    r = l - mixV[i];
                }
                else
                {
                    l = mixU[i];
                    r = mixV[i];
                }

                if (bytesShifted != 0)
                {
                    l = (l << shift) | this.shiftBuffer[i * 2];
                    r = (r << shift) | this.shiftBuffer[i * 2 + 1];
                }

                var o = i * numChannels + channelIndex;
                output[o] = (l << outShift) >> outShift;
                output[o + 1] = (r << outShift) >> outShift;
            }
        }

        return numSamples;
    }


    void DecompressChannel(
        ref AlacBitReader bits,
        int numSamples,
        int chanBits,
        uint pbFactor,
        int mode,
        Span<short> coefs,
        int numCoefs,
        int denShift,
        Span<int> destination
    )
    {
        var pred = this.predictor.AsSpan(0, numSamples);
        var pb = (uint)(this.config.Pb * (int)pbFactor) / 4;

        AlacAdaptiveGolomb.Decompress(ref bits, pred, numSamples, chanBits, (uint)this.config.Mb, pb, (uint)this.config.Kb);

        if (mode != 0)
        {
            // the special "numActive == 31" first order mode can be done in place
            AlacDynamicPredictor.Unpredict(pred, pred, numSamples, default, 31, chanBits, 0);
        }
        AlacDynamicPredictor.Unpredict(pred, destination, numSamples, coefs, numCoefs, chanBits, denShift);
    }


    int ReadPartialFrameLength(ref AlacBitReader bits)
    {
        var count = bits.Read(32);
        if (count == 0 || count > (uint)this.config.FrameLength)
            throw new InvalidDataException($"ALAC partial frame of {count} samples exceeds the frame length {this.config.FrameLength}");

        return (int)count;
    }


    static void ReadVerbatim(ref AlacBitReader bits, Span<int> destination, int chanBits)
    {
        if (chanBits < 1 || chanBits > 32)
            throw new InvalidDataException("ALAC sample size is out of range");

        var shift = 32 - chanBits;
        for (var i = 0; i < destination.Length; i++)
            destination[i] = unchecked((int)(bits.Read(chanBits) << shift)) >> shift;
    }


    static void ReadVerbatimPair(ref AlacBitReader bits, Span<int> u, Span<int> v, int chanBits)
    {
        var shift = 32 - chanBits;
        for (var i = 0; i < u.Length; i++)
        {
            u[i] = unchecked((int)(bits.Read(chanBits) << shift)) >> shift;
            v[i] = unchecked((int)(bits.Read(chanBits) << shift)) >> shift;
        }
    }


    // fill element - filler, skipped
    static void SkipFillElement(ref AlacBitReader bits)
    {
        // 4-bit count or (4-bit + 8-bit count) if 4-bit count == 15, minus one
        var count = (int)bits.Read(4);
        if (count == 15)
            count += (int)bits.Read(8) - 1;

        bits.Advance(count * 8);
        if (bits.IsOverrun)
            throw new InvalidDataException("ALAC fill element runs past the frame");
    }


    // data stream element - skipped
    static void SkipDataStreamElement(ref AlacBitReader bits)
    {
        bits.Read(4); // element instance tag
        var byteAlign = bits.Read(1);

        // 8-bit count or (8-bit + 8-bit count) if 8-bit count == 255
        var count = (int)bits.Read(8);
        if (count == 255)
            count += (int)bits.Read(8);

        if (byteAlign != 0)
            bits.ByteAlign();

        bits.Advance(count * 8);
        if (bits.IsOverrun)
            throw new InvalidDataException("ALAC data stream element runs past the frame");
    }


    static bool HasAtom(ReadOnlySpan<byte> cookie, ReadOnlySpan<byte> type)
        => cookie.Length >= 12 + AlacConfig.CookieSize && cookie.Slice(4, 4).SequenceEqual(type);
}
