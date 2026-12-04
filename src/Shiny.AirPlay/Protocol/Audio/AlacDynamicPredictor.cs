// Ported from Apple's ALAC reference decoder (codec/dp_dec.c), https://github.com/macosforge/alac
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
// Modifications: C# port. Only the general-case loop of unpc_block is ported - the C file's
// numactive == 4 and numactive == 8 branches are hand-unrolled copies of the same arithmetic.
// Coefficients stay 16-bit and the arithmetic is unchecked so overflow wraps like the C code.

namespace Shiny.AirPlay.Protocol.Audio;


/// <summary>
/// The ALAC adaptive FIR predictor (decode side).
/// </summary>
internal static class AlacDynamicPredictor
{
    /// <summary>
    /// Runs the predictor over the residuals in <paramref name="pc1"/> into <paramref name="output"/> (the C <c>unpc_block</c>).
    /// <paramref name="pc1"/> and <paramref name="output"/> may be the same buffer when <paramref name="numActive"/> is 0 or 31.
    /// </summary>
    public static void Unpredict(
        Span<int> pc1,
        Span<int> output,
        int num,
        Span<short> coefs,
        int numActive,
        int chanBits,
        int denShift
    )
    {
        if (num <= 0)
            return;

        unchecked
        {
            var chanShift = chanBits >= 32 ? 0 : 32 - chanBits;
            var denHalf = denShift > 0 ? 1 << (denShift - 1) : 0;

            output[0] = pc1[0];

            if (numActive == 0)
            {
                // just copy (in place is a no-op)
                if (num > 1)
                    pc1.Slice(1, num - 1).CopyTo(output.Slice(1, num - 1));
                return;
            }

            if (numActive == 31)
            {
                // first order "running sum" mode - safe in place
                var prev = output[0];
                for (var j = 1; j < num; j++)
                {
                    var d = pc1[j] + prev;
                    prev = (d << chanShift) >> chanShift;
                    output[j] = prev;
                }
                return;
            }

            var warmup = Math.Min(numActive, num - 1);
            for (var j = 1; j <= warmup; j++)
            {
                var d = pc1[j] + output[j - 1];
                output[j] = (d << chanShift) >> chanShift;
            }

            var lim = numActive + 1;
            for (var j = lim; j < num; j++)
            {
                var sum1 = 0;
                var pout = j - 1; // index of out[j - 1]; pout[-k] is output[pout - k]
                var top = output[j - lim];

                for (var k = 0; k < numActive; k++)
                    sum1 += coefs[k] * (output[pout - k] - top);

                var del = pc1[j];
                var del0 = del;
                var sg = SignOf(del);
                del += top + ((sum1 + denHalf) >> denShift);
                output[j] = (del << chanShift) >> chanShift;

                if (sg > 0)
                {
                    var k = numActive - 1;
                    var adapting = true;
                    while (adapting && k >= 0)
                    {
                        var dd = top - output[pout - k];
                        var sgn = SignOf(dd);
                        coefs[k] -= (short)sgn;
                        del0 -= (numActive - k) * ((sgn * dd) >> denShift);
                        adapting = del0 > 0;
                        k--;
                    }
                }
                else if (sg < 0)
                {
                    var k = numActive - 1;
                    var adapting = true;
                    while (adapting && k >= 0)
                    {
                        var dd = top - output[pout - k];
                        var sgn = SignOf(dd);
                        coefs[k] += (short)sgn;
                        del0 -= (numActive - k) * ((-sgn * dd) >> denShift);
                        adapting = del0 < 0;
                        k--;
                    }
                }
            }
        }
    }


    // -1, 0 or 1
    static int SignOf(int i)
    {
        unchecked
        {
            var negishift = (int)((uint)-i >> 31);
            return negishift | (i >> 31);
        }
    }
}
