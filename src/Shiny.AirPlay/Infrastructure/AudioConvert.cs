using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Shiny.AirPlay.Infrastructure;


/// <summary>
/// Sample format helpers shared by every platform's capture and output.
/// </summary>
internal static class AudioConvert
{
    /// <summary>Interleaved float32 [-1, 1] to interleaved s16le. <paramref name="destination"/> needs samples * 2 bytes.</summary>
    public static int FloatToS16(ReadOnlySpan<float> samples, Span<byte> destination)
    {
        var shorts = MemoryMarshal.Cast<byte, short>(destination);
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i] * 32767f;
            shorts[i] = s >= 32767f ? (short)32767 : s <= -32768f ? (short)-32768 : (short)MathF.Round(s);
        }
        if (!BitConverter.IsLittleEndian)
        {
            for (var i = 0; i < samples.Length; i++)
                shorts[i] = BinaryPrimitives.ReverseEndianness(shorts[i]);
        }
        return samples.Length * 2;
    }


    /// <summary>Planar (one array per channel) float32 to interleaved stereo s16le. Mono is duplicated to both channels.</summary>
    public static int PlanarFloatToStereoS16(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<byte> destination)
    {
        var frames = Math.Min(left.Length, right.Length);
        var shorts = MemoryMarshal.Cast<byte, short>(destination);
        for (var i = 0; i < frames; i++)
        {
            shorts[i * 2] = Clamp(left[i]);
            shorts[i * 2 + 1] = Clamp(right[i]);
        }
        return frames * 4;
    }


    /// <summary>
    /// Interleaved float32 with any channel count to interleaved stereo float32. Channels past two are
    /// dropped, mono is duplicated. Returns the number of floats written (frames * 2).
    /// </summary>
    public static int ToStereo(ReadOnlySpan<float> samples, int channels, Span<float> destination)
    {
        if (channels == 2)
        {
            samples.CopyTo(destination);
            return samples.Length;
        }

        var frames = samples.Length / channels;
        for (var i = 0; i < frames; i++)
        {
            var l = samples[i * channels];
            var r = channels == 1 ? l : samples[i * channels + 1];
            destination[i * 2] = l;
            destination[i * 2 + 1] = r;
        }
        return frames * 2;
    }


    /// <summary>Interleaved s16le to interleaved float32.</summary>
    public static void S16ToFloat(ReadOnlySpan<byte> pcm, Span<float> destination)
    {
        var count = pcm.Length / 2;
        for (var i = 0; i < count; i++)
            destination[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i * 2)) / 32768f;
    }


    /// <summary>Scales s16le samples in place by a linear gain.</summary>
    public static void ApplyGain(Span<byte> pcm, double gain)
    {
        if (gain >= 0.9999)
            return;

        var g = (float)Math.Max(0, gain);
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var s = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i)) * g;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(i), (short)s);
        }
    }


    static short Clamp(float f)
    {
        var s = f * 32767f;
        return s >= 32767f ? (short)32767 : s <= -32768f ? (short)-32768 : (short)MathF.Round(s);
    }
}


/// <summary>
/// A streaming stereo float32 resampler (linear interpolation with state carried across calls). Good enough
/// for 48 kHz -> 44.1 kHz system audio; not a mastering-grade converter.
/// </summary>
internal sealed class StereoResampler
{
    readonly double step;
    double position;          // fractional read position into the current input, relative to lastL/lastR at -1
    float lastL, lastR;
    bool primed;

    public StereoResampler(int inputRate, int outputRate)
    {
        this.InputRate = inputRate;
        this.OutputRate = outputRate;
        this.step = (double)inputRate / outputRate;
    }

    public int InputRate { get; }
    public int OutputRate { get; }
    public bool IsPassthrough => this.InputRate == this.OutputRate;


    /// <summary>The most output frames <see cref="Process"/> can write for <paramref name="inputFrames"/>.</summary>
    public int MaxOutputFrames(int inputFrames) => (int)Math.Ceiling(inputFrames / this.step) + 2;


    /// <summary>
    /// Resamples interleaved stereo float32. Returns the number of floats written to <paramref name="output"/>.
    /// </summary>
    public int Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (this.IsPassthrough)
        {
            input.CopyTo(output);
            return input.Length;
        }

        var frames = input.Length / 2;
        if (frames == 0)
            return 0;

        if (!this.primed)
        {
            this.lastL = input[0];
            this.lastR = input[1];
            this.position = 0;
            this.primed = true;
        }

        var written = 0;
        // position is measured in input frames where -1 == (lastL,lastR) and 0 == input[0]
        while (true)
        {
            var idx = (int)Math.Floor(this.position);
            if (idx + 1 >= frames)
                break;

            var frac = (float)(this.position - idx);
            float l0, r0;
            if (idx < 0)
            {
                l0 = this.lastL;
                r0 = this.lastR;
            }
            else
            {
                l0 = input[idx * 2];
                r0 = input[idx * 2 + 1];
            }
            var l1 = input[(idx + 1) * 2];
            var r1 = input[(idx + 1) * 2 + 1];

            output[written++] = l0 + (l1 - l0) * frac;
            output[written++] = r0 + (r1 - r0) * frac;
            this.position += this.step;
        }

        this.lastL = input[(frames - 1) * 2];
        this.lastR = input[(frames - 1) * 2 + 1];
        this.position -= frames;
        return written;
    }
}
