using Android.Media;
using Java.Nio;
using Microsoft.Extensions.Logging;

namespace Shiny.ScreenRecorder;


/// <summary>
/// Wraps <see cref="MediaMuxer"/> so two encoders running on two threads can write into one MP4.
/// </summary>
/// <remarks>
/// <para>MediaMuxer has two rules that are easy to break and fail loudly: every track must be added
/// before <c>start()</c>, and nothing may be written before it. But each encoder only learns its
/// real output format part-way through, when MediaCodec emits
/// <c>INFO_OUTPUT_FORMAT_CHANGED</c> - which is also the first moment it has samples to write. So
/// this counts the tracks it is expecting, starts the muxer on the last registration, and makes
/// every writer block until that happens.</para>
/// <para>It is also the only place MediaMuxer is touched, from any thread, under one lock -
/// MediaMuxer is not thread-safe and the video and audio drain loops are genuinely concurrent.</para>
/// </remarks>
internal sealed class MediaMuxerSink : IDisposable
{
    readonly object gate = new();
    readonly MediaMuxer muxer;
    readonly ILogger logger;
    readonly int expectedTracks;

    // samples that arrived before the last track registered - see Write
    readonly List<PendingSample> pending = new();
    const int MaxPendingBytes = 16 * 1024 * 1024;
    int pendingBytes;

    int registeredTracks;
    bool started;
    bool stopped;


    public MediaMuxerSink(string outputPath, int expectedTracks, ILogger logger)
    {
        this.expectedTracks = expectedTracks;
        this.logger = logger;
        this.muxer = new MediaMuxer(outputPath, MuxerOutputType.Mpeg4);
    }


    /// <summary>Whether the muxer has started and samples may be written.</summary>
    public bool IsStarted
    {
        get
        {
            lock (this.gate)
                return this.started;
        }
    }


    /// <summary>
    /// Registers one encoder's output format, starting the muxer once every expected track is in.
    /// </summary>
    public int AddTrack(MediaFormat format)
    {
        lock (this.gate)
        {
            if (this.started)
                throw new ScreenRecorderException("A track was added after the muxer started - this is a bug in the recording pipeline");

            var index = this.muxer.AddTrack(format);
            this.registeredTracks++;

            if (this.registeredTracks == this.expectedTracks)
            {
                this.muxer.Start();
                this.started = true;
                this.FlushPending();
            }

            return index;
        }
    }


    /// <summary>
    /// Writes one encoded sample. Before the muxer starts it is copied and held until the last
    /// track registers; after the muxer stops it is dropped.
    /// </summary>
    /// <remarks>
    /// Holding the leading samples matters for video: the encoder's very first output is the IDR
    /// keyframe, and when the video format arrived before the audio one that keyframe was dropped -
    /// the file then opened on P-frames nothing could decode until the next keyframe two seconds
    /// later. After the muxer stops, anything still in flight belongs to a file that is already
    /// finalised.
    /// </remarks>
    /// <returns>Whether the sample reached the file (or is queued for it).</returns>
    public bool Write(int trackIndex, ByteBuffer buffer, MediaCodec.BufferInfo info)
    {
        lock (this.gate)
        {
            if (this.stopped || trackIndex < 0 || info.Size <= 0)
                return false;

            if (!this.started)
                return this.Hold(trackIndex, buffer, info);

            try
            {
                this.muxer.WriteSampleData(trackIndex, buffer, info);
                return true;
            }
            catch (Exception ex)
            {
                this.logger.MuxerWriteFailed(ex);
                return false;
            }
        }
    }


    bool Hold(int trackIndex, ByteBuffer buffer, MediaCodec.BufferInfo info)
    {
        // a bound on what a muxer that never starts can pin in memory
        if (this.pendingBytes + info.Size > MaxPendingBytes)
            return false;

        var data = new byte[info.Size];
        buffer.Position(info.Offset);
        buffer.Get(data, 0, info.Size);

        this.pending.Add(new PendingSample(trackIndex, data, info.PresentationTimeUs, info.Flags));
        this.pendingBytes += info.Size;
        return true;
    }


    // under the gate, right after Start
    void FlushPending()
    {
        foreach (var sample in this.pending)
        {
            try
            {
                using var wrapped = ByteBuffer.Wrap(sample.Data)!;
                var info = new MediaCodec.BufferInfo();
                info.Set(0, sample.Data.Length, sample.PresentationTimeUs, sample.Flags);
                this.muxer.WriteSampleData(sample.TrackIndex, wrapped, info);
            }
            catch (Exception ex)
            {
                this.logger.MuxerWriteFailed(ex);
            }
        }
        this.pending.Clear();
        this.pendingBytes = 0;
    }


    /// <summary>Finalises the file. Returns false when nothing was ever written.</summary>
    public bool Stop()
    {
        lock (this.gate)
        {
            if (this.stopped)
                return false;

            this.stopped = true;
            this.pending.Clear();
            this.pendingBytes = 0;

            if (!this.started)
                return false;

            try
            {
                this.muxer.Stop();
                return true;
            }
            catch (Exception ex)
            {
                // MediaMuxer.stop() throws when no sample reached it, which leaves an MP4 with no
                // moov atom - unplayable, and worth reporting as a failure rather than a file
                this.logger.MuxerStopFailed(ex);
                return false;
            }
        }
    }


    public void Dispose()
    {
        this.Stop();

        lock (this.gate)
            this.muxer.Release();

        this.muxer.Dispose();
    }


    readonly record struct PendingSample(int TrackIndex, byte[] Data, long PresentationTimeUs, MediaCodecBufferFlags Flags);
}
