// Ported from Apple's ALAC reference decoder (codec/ag_dec.c, codec/aglib.h), https://github.com/macosforge/alac
//
// Copyright (c) 2001-2011 Apple Inc. All rights reserved.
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
// Modifications: C# port of the decode half only; unsigned 32-bit arithmetic is kept (unchecked)
// so the mean tracking wraps exactly like the C code.

using System.Numerics;

namespace Shiny.AirPlay.Protocol.Audio;


/// <summary>
/// Adaptive Golomb (Rice) entropy decoder for ALAC prediction residuals.
/// </summary>
internal static class AlacAdaptiveGolomb
{
    const int QbShift = 9;
    const uint Qb = 1u << QbShift;
    const int MMulShift = 2;
    const int MDenShift = QbShift - MMulShift - 1;
    const uint MOff = 1u << (MDenShift - 2);
    const int BitOff = 24;
    const int MaxPrefix16 = 9;
    const int MaxPrefix32 = 9;
    const int MaxDatatypeBits16 = 16;
    const uint NMaxMeanClamp = 0xffff;
    const uint NMeanClampVal = 0xffff;


    /// <summary>
    /// Decodes <paramref name="numSamples"/> residuals into <paramref name="output"/> (the C <c>dyn_decomp</c>).
    /// <paramref name="mb0"/>, <paramref name="pb"/> and <paramref name="kb"/> are the element's AG parameters
    /// (<paramref name="pb"/> already scaled by the element's pbFactor); maxRun is unused by the reference decoder.
    /// </summary>
    public static void Decompress(
        ref AlacBitReader bits,
        Span<int> output,
        int numSamples,
        int maxSize,
        uint mb0,
        uint pb,
        uint kb
    )
    {
        var wb = (1u << (int)kb) - 1;
        var mb = mb0;
        uint zmode = 0;
        var c = 0;

        unchecked
        {
            while (c < numSamples)
            {
                if (bits.Position >= bits.TotalBits)
                    throw new InvalidDataException("ALAC frame ended inside the residual data");

                var m = mb >> QbShift;
                var k = (uint)Lg3a((int)m);
                k = Math.Min(k, kb);
                m = (1u << (int)k) - 1;

                var n = DynGet32Bit(ref bits, m, k, maxSize);

                // least significant bit is the sign bit
                var ndecode = n + zmode;
                var multiplier = -(int)(ndecode & 1);
                multiplier |= 1;
                output[c] = (int)(((ndecode + 1) >> 1) * (uint)multiplier);
                c++;

                mb = pb * (n + zmode) + mb - ((pb * mb) >> QbShift);

                // update mean tracking
                if (n > NMaxMeanClamp)
                    mb = NMeanClampVal;

                zmode = 0;
                if ((mb << MMulShift) < Qb && c < numSamples)
                {
                    zmode = 1;
                    var kz = Lead((int)mb) - BitOff + (int)((mb + MOff) >> MDenShift);
                    var mz = ((1u << kz) - 1) & wb;
                    var run = DynGet(ref bits, mz, (uint)kz);

                    if (c + (long)run > numSamples)
                        throw new InvalidDataException("ALAC zero run is longer than the frame");

                    output.Slice(c, (int)run).Clear();
                    c += (int)run;

                    if (run >= 65535)
                        zmode = 0;

                    mb = 0;
                }
            }
        }

        if (bits.IsOverrun)
            throw new InvalidDataException("ALAC frame ended inside the residual data");
    }


    // count of leading zeros of a 32-bit value (32 for zero)
    static int Lead(int m) => BitOperations.LeadingZeroCount((uint)m);


    static int Lg3a(int x) => 31 - Lead(x + 3);


    static uint DynGet(ref AlacBitReader bits, uint m, uint k)
    {
        unchecked
        {
            var tempBits = bits.Position;
            var streamLong = bits.Peek32(tempBits);
            uint result;

            // number of bits in the prefix
            var pre = (uint)Lead((int)~streamLong);

            if (pre >= MaxPrefix16)
            {
                pre = MaxPrefix16;
                tempBits += (int)pre;
                streamLong <<= (int)pre;
                result = streamLong >> (32 - MaxDatatypeBits16);
                tempBits += MaxDatatypeBits16;
            }
            else
            {
                tempBits += (int)pre + 1;
                streamLong <<= (int)pre + 1;
                var v = k == 0 ? 0u : streamLong >> (32 - (int)k);
                tempBits += (int)k;
                result = pre * m + v - 1;

                if (v < 2)
                {
                    result -= v - 1;
                    tempBits -= 1;
                }
            }

            bits.Position = tempBits;
            return result;
        }
    }


    static uint DynGet32Bit(ref AlacBitReader bits, uint m, uint k, int maxBits)
    {
        unchecked
        {
            var tempBits = bits.Position;
            var streamLong = bits.Peek32(tempBits);

            // number of bits in the prefix
            var result = (uint)Lead((int)~streamLong);

            if (result >= MaxPrefix32)
            {
                result = bits.Peek(tempBits + MaxPrefix32, maxBits);
                tempBits += MaxPrefix32 + maxBits;
            }
            else
            {
                tempBits += (int)result + 1;

                if (k != 1)
                {
                    streamLong <<= (int)result + 1;
                    var v = k == 0 ? 0u : streamLong >> (32 - (int)k);
                    tempBits += (int)k - 1;
                    result *= m;

                    if (v >= 2)
                    {
                        result += v - 1;
                        tempBits += 1;
                    }
                }
            }

            bits.Position = tempBits;
            return result;
        }
    }
}
