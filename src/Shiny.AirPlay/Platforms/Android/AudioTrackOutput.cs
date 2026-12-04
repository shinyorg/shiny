using Android.Content;
using Android.Media;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// The receiver's speaker output: a streaming AudioTrack with about 150 ms of device buffer.
/// </summary>
/// <remarks>
/// <see cref="Write"/> blocks while the AudioTrack's buffer is full, which is what paces the receiver's playout
/// thread. Every call is serialised on one lock, so a <see cref="Flush"/> or <see cref="Stop"/> waits for at
/// most one buffer's worth of a blocked write.
/// </remarks>
internal sealed class AudioTrackOutput : IAudioOutput
{
    const int BufferMilliseconds = 150;

    readonly AndroidPlatform platform;
    readonly ILogger logger;
    readonly object sync = new();

    AudioTrack? track;
    AudioFocusRequestClass? focusRequest;
    byte[] transfer = [];
    float volume = 1f;
    bool writeFailureLogged;


    public AudioTrackOutput(AndroidPlatform platform, ILogger logger)
    {
        this.platform = platform;
        this.logger = logger;
    }


    public void Start(AirPlayAudioFormat format)
    {
        if (format.BitsPerSample != 16)
            throw new AirPlayNotSupportedException($"The Android audio output plays 16-bit PCM, not {format.BitsPerSample}-bit");

        if (format.Channels is < 1 or > 2)
            throw new AirPlayNotSupportedException($"The Android audio output plays mono or stereo, not {format.Channels} channels");

        lock (this.sync)
        {
            this.ReleaseTrack();

            var mask = format.Channels == 1 ? ChannelOut.Mono : ChannelOut.Stereo;
            var minimum = AudioTrack.GetMinBufferSize(format.SampleRate, mask, Encoding.Pcm16bit);
            var target = format.SampleRate * BufferMilliseconds / 1000 * format.BytesPerFrame;
            var size = Math.Max(minimum, target);

            var attributes = new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.Media)!
                .SetContentType(AudioContentType.Music)!
                .Build()!;

            var audioFormat = new AudioFormat.Builder()
                .SetEncoding(Encoding.Pcm16bit)!
                .SetSampleRate(format.SampleRate)!
                .SetChannelMask(mask)!
                .Build()!;

            var created = new AudioTrack.Builder()
                .SetAudioAttributes(attributes)!
                .SetAudioFormat(audioFormat)!
                .SetBufferSizeInBytes(size)!
                .SetTransferMode(AudioTrackMode.Stream)!
                .Build()
                ?? throw new AirPlayException("Could not create an AudioTrack for AirPlay playback");

            if (created.State != AudioTrackState.Initialized)
            {
                created.Release();
                created.Dispose();
                throw new AirPlayException($"The AudioTrack for {format.SampleRate} Hz / {format.Channels} channel(s) did not initialise");
            }

            this.track = created;
            this.writeFailureLogged = false;
            this.track.SetVolume(this.volume);
            this.RequestFocus(attributes);
            this.track.Play();

            this.logger.AudioOutputStarted(format.SampleRate, format.Channels, size);
        }
    }


    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (this.sync)
        {
            if (this.track == null || pcm.IsEmpty)
                return;

            // the playout thread calls this many times a second, so the Java-side copy source is reused
            if (this.transfer.Length < pcm.Length)
                this.transfer = new byte[pcm.Length];

            pcm.CopyTo(this.transfer);

            var offset = 0;
            var writing = true;
            while (writing && offset < pcm.Length)
            {
                var written = this.track.Write(this.transfer, offset, pcm.Length - offset, WriteMode.Blocking);
                if (written > 0)
                {
                    offset += written;
                }
                else
                {
                    // 0 = paused or stopped underneath us; negative = an error such as ERROR_DEAD_OBJECT after the
                    // audio route died. Either way the rest of this buffer is dropped rather than spun on
                    if (written < 0 && !this.writeFailureLogged)
                    {
                        this.writeFailureLogged = true;
                        this.logger.AudioTrackWriteFailed(written);
                    }
                    writing = false;
                }
            }
        }
    }


    public void SetVolume(double volume)
    {
        lock (this.sync)
        {
            this.volume = (float)Math.Clamp(volume, 0d, 1d);
            this.track?.SetVolume(this.volume);
        }
    }


    public void Flush()
    {
        lock (this.sync)
        {
            if (this.track == null)
                return;

            // flush only drops queued data while paused or stopped
            this.track.Pause();
            this.track.Flush();
            this.track.Play();
        }
    }


    public void Stop()
    {
        lock (this.sync)
        {
            var hadTrack = this.track != null;
            this.ReleaseTrack();
            this.AbandonFocus();

            if (hadTrack)
                this.logger.AudioOutputStopped();
        }
    }


    public void Dispose() => this.Stop();


    void ReleaseTrack()
    {
        var current = this.track;
        this.track = null;
        if (current == null)
            return;

        try
        {
            current.Pause();
            current.Flush();
            current.Stop();
        }
        catch (Exception ex)
        {
            this.logger.AudioOutputReleaseFailed(ex);
        }
        finally
        {
            current.Release();
            current.Dispose();
        }
    }


    void RequestFocus(AudioAttributes attributes)
    {
        this.AbandonFocus();

        var manager = this.platform.AppContext.GetSystemService(Context.AudioService) as AudioManager;
        if (manager == null)
            return;

        var request = new AudioFocusRequestClass.Builder(AudioFocus.Gain)
            .SetAudioAttributes(attributes)!
            .Build()!;

        var result = manager.RequestAudioFocus(request);
        this.focusRequest = request;

        if (result != AudioFocusRequest.Granted)
            this.logger.AudioFocusNotGranted(result.ToString());
    }


    void AbandonFocus()
    {
        var request = this.focusRequest;
        this.focusRequest = null;
        if (request == null)
            return;

        var manager = this.platform.AppContext.GetSystemService(Context.AudioService) as AudioManager;
        manager?.AbandonAudioFocusRequest(request);
    }
}
