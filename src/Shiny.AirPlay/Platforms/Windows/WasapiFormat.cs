using System.Buffers.Binary;

namespace Shiny.AirPlay;


internal enum WasapiSampleType
{
    Float32,
    Int16,
    Int24,
    Int32
}


/// <summary>
/// A shared-mode mix format reduced to what the converters need, plus conversions between it and float32.
/// </summary>
internal readonly record struct WasapiFormat(int SampleRate, int Channels, int BlockAlign, WasapiSampleType SampleType)
{
    public int BytesPerSample => this.BlockAlign / this.Channels;


    /// <summary>Reads a WAVEFORMATEX / WAVEFORMATEXTENSIBLE. Throws for anything that is not PCM or IEEE float.</summary>
    public static unsafe WasapiFormat From(WaveFormatEx* format)
    {
        var tag = format->FormatTag;
        var bits = format->BitsPerSample;
        var isFloat = tag == CoreAudio.WAVE_FORMAT_IEEE_FLOAT;
        var isPcm = tag == CoreAudio.WAVE_FORMAT_PCM;

        if (tag == CoreAudio.WAVE_FORMAT_EXTENSIBLE && format->Size >= 22)
        {
            var subFormat = ((WaveFormatExtensible*)format)->SubFormat;
            isFloat = subFormat == CoreAudio.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            isPcm = subFormat == CoreAudio.KSDATAFORMAT_SUBTYPE_PCM;
        }

        // the container size (wBitsPerSample) decides the layout; a 24-in-32 PCM format is left justified,
        // so reading it as a full 32-bit integer is correct
        WasapiSampleType? type = (isFloat, isPcm, bits) switch
        {
            (true, _, 32) => WasapiSampleType.Float32,
            (_, true, 16) => WasapiSampleType.Int16,
            (_, true, 24) => WasapiSampleType.Int24,
            (_, true, 32) => WasapiSampleType.Int32,
            _ => null
        };

        if (type == null || format->Channels == 0 || format->BlockAlign != format->Channels * bits / 8)
            throw new AirPlayException($"Unsupported audio mix format (tag 0x{tag:X4}, {bits} bits, {format->Channels} channels)");

        return new WasapiFormat((int)format->SamplesPerSec, format->Channels, format->BlockAlign, type.Value);
    }


    /// <summary>Device-format frames to interleaved float32 (same channel count). <paramref name="destination"/> needs frames * Channels.</summary>
    public unsafe void ToFloat(byte* source, int frames, Span<float> destination)
    {
        var samples = frames * this.Channels;
        var bytes = new ReadOnlySpan<byte>(source, samples * this.BytesPerSample);
        switch (this.SampleType)
        {
            case WasapiSampleType.Float32:
                for (var i = 0; i < samples; i++)
                    destination[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(i * 4));
                break;

            case WasapiSampleType.Int16:
                for (var i = 0; i < samples; i++)
                    destination[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(i * 2)) / 32768f;
                break;

            case WasapiSampleType.Int24:
                for (var i = 0; i < samples; i++)
                {
                    var o = i * 3;
                    var v = (bytes[o] << 8) | (bytes[o + 1] << 16) | (bytes[o + 2] << 24); // sign lands in bit 31
                    destination[i] = v / 2147483648f;
                }
                break;

            case WasapiSampleType.Int32:
                for (var i = 0; i < samples; i++)
                    destination[i] = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i * 4)) / 2147483648f;
                break;
        }
    }


    /// <summary>
    /// Interleaved stereo float32 to device-format frames, scaled by <paramref name="gain"/>. Left and right go to
    /// the first two channels (front left / front right in every WASAPI channel mask), the rest are silent; a mono
    /// device gets the average.
    /// </summary>
    public unsafe void FromStereoFloat(ReadOnlySpan<float> stereo, int frames, float gain, byte* destination)
    {
        var bytes = new Span<byte>(destination, frames * this.BlockAlign);
        bytes.Clear();

        var bps = this.BytesPerSample;
        for (var f = 0; f < frames; f++)
        {
            var l = stereo[f * 2] * gain;
            var r = stereo[f * 2 + 1] * gain;
            var frame = bytes.Slice(f * this.BlockAlign);
            if (this.Channels == 1)
            {
                this.WriteSample(frame, (l + r) * 0.5f);
            }
            else
            {
                this.WriteSample(frame, l);
                this.WriteSample(frame.Slice(bps), r);
            }
        }
    }


    void WriteSample(Span<byte> destination, float value)
    {
        var v = Math.Clamp(value, -1f, 1f);
        switch (this.SampleType)
        {
            case WasapiSampleType.Float32:
                BinaryPrimitives.WriteSingleLittleEndian(destination, v);
                break;

            case WasapiSampleType.Int16:
                BinaryPrimitives.WriteInt16LittleEndian(destination, (short)MathF.Round(v * 32767f));
                break;

            case WasapiSampleType.Int24:
                var i24 = (int)MathF.Round(v * 8388607f);
                destination[0] = (byte)i24;
                destination[1] = (byte)(i24 >> 8);
                destination[2] = (byte)(i24 >> 16);
                break;

            case WasapiSampleType.Int32:
                // float can't represent int.MaxValue exactly; go through double so +1.0 doesn't overflow
                BinaryPrimitives.WriteInt32LittleEndian(destination, (int)Math.Round(v * 2147483647.0));
                break;
        }
    }
}
