// Ported from Apple's ALAC reference decoder (codec/ALACBitUtilities.c), https://github.com/macosforge/alac
//
// Copyright (c) 2011 Apple Inc. All rights reserved.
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
// Modifications: C# port. The reader keeps an absolute bit position instead of a byte pointer plus
// bit index, and reads past the end of the buffer as zero bits (the C code over-reads the buffer)
// so a truncated frame fails the decoder's bounds checks instead of reading foreign memory.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Shiny.AirPlay.Protocol.Audio;


/// <summary>
/// Big-endian (MSB first) bit reader over one ALAC frame.
/// </summary>
internal ref struct AlacBitReader
{
    readonly ReadOnlySpan<byte> buffer;


    public AlacBitReader(ReadOnlySpan<byte> buffer)
    {
        this.buffer = buffer;
        this.Position = 0;
    }


    /// <summary>Absolute bit position from the start of the frame.</summary>
    public int Position { get; set; }

    /// <summary>Frame length in bits.</summary>
    public readonly long TotalBits => (long)this.buffer.Length * 8;

    /// <summary>True once the position has run past the end of the frame.</summary>
    public readonly bool IsOverrun => this.Position > this.TotalBits;


    /// <summary>Reads 0 to 32 bits as an unsigned value.</summary>
    public uint Read(int numBits)
    {
        var value = this.Peek(this.Position, numBits);
        this.Position += numBits;
        return value;
    }


    /// <summary>Returns <paramref name="numBits"/> (0 to 32) bits starting at <paramref name="bitPosition"/> without moving.</summary>
    public readonly uint Peek(int bitPosition, int numBits)
    {
        if (numBits == 0)
            return 0;

        var window = this.Window64(bitPosition);
        return (uint)(window >> (64 - numBits));
    }


    /// <summary>
    /// The 32 bits starting at <paramref name="bitPosition"/>, MSB first (the C code's
    /// <c>read32bit(in + (pos &gt;&gt; 3)) &lt;&lt; (pos &amp; 7)</c>, but with the low bits filled from the next byte).
    /// </summary>
    public readonly uint Peek32(int bitPosition) => (uint)(this.Window64(bitPosition) >> 32);


    public void Advance(int numBits) => this.Position += numBits;


    public void ByteAlign()
    {
        var rem = this.Position & 7;
        if (rem != 0)
            this.Position += 8 - rem;
    }


    // 64 bits starting at bitPosition, left aligned; at least 57 of them are valid
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    readonly ulong Window64(int bitPosition)
    {
        var byteIndex = bitPosition >> 3;
        ulong value;
        if ((uint)byteIndex + 8u <= (uint)this.buffer.Length)
        {
            value = BinaryPrimitives.ReadUInt64BigEndian(this.buffer.Slice(byteIndex, 8));
        }
        else
        {
            value = 0;
            for (var i = 0; i < 8; i++)
                value = (value << 8) | this.ByteAt(byteIndex + i);
        }
        return value << (bitPosition & 7);
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    readonly uint ByteAt(int index) => (uint)index < (uint)this.buffer.Length ? this.buffer[index] : 0u;
}
