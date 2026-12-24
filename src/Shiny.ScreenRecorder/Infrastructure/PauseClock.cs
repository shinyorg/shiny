namespace Shiny.ScreenRecorder.Infrastructure;


/// <summary>
/// One pause timeline shared by every track of a capture whose tracks are stamped on the same clock (Android's
/// video surface and the audio pump both use CLOCK_MONOTONIC), so each track removes exactly the same time.
/// </summary>
/// <remarks>
/// <para><see cref="PauseTimeline"/> anchors a gap on frames - the first dropped, or the last written, up to the
/// first frame after resume. That is right for one track, but two tracks see different frames: on a static screen
/// the video surface produces nothing for seconds, so video removed far more than the pause while audio removed
/// exactly the pause, and video ran ahead of audio by more after every pause.</para>
/// <para>This records the pauses themselves, as spans of the shared clock taken when Pause and Resume are called.
/// A sample stamped inside a span is dropped, and every sample after it moves back by the span's length - the same
/// amount for every track, whichever frames they happened to receive.</para>
/// <para>Thread-safe: the tracks map from their own drain threads while Pause / Resume come from the app.</para>
/// </remarks>
internal sealed class PauseClock
{
    readonly object gate = new();
    readonly List<(long Start, long End)> spans = new();
    long? pausedAt;


    /// <summary>Whether a pause is open.</summary>
    public bool IsPaused
    {
        get
        {
            lock (this.gate)
                return this.pausedAt != null;
        }
    }


    /// <summary>Opens a pause at <paramref name="now"/>, on the tracks' own clock.</summary>
    public void Pause(long now)
    {
        lock (this.gate)
            this.pausedAt ??= now;
    }


    /// <summary>Closes the open pause at <paramref name="now"/>, on the tracks' own clock.</summary>
    public void Resume(long now)
    {
        lock (this.gate)
        {
            if (this.pausedAt is not { } start)
                return;

            this.pausedAt = null;
            if (now > start)
                this.spans.Add((start, now));
        }
    }


    /// <summary>
    /// Maps one raw timestamp onto the output timeline. False means it was captured while paused and must be dropped.
    /// </summary>
    /// <remarks>
    /// Decided by the sample's own timestamp, not by when it reaches the caller - an encoder hands frames over some
    /// time after they were captured, and a frame captured just before Pause still belongs in the file.
    /// </remarks>
    public bool TryMap(long raw, out long mapped)
    {
        lock (this.gate)
        {
            mapped = 0;
            if (this.pausedAt is { } open && raw >= open)
                return false;

            var removed = 0L;
            foreach (var (start, end) in this.spans)
            {
                if (raw >= start && raw < end)
                    return false;

                if (raw >= end)
                    removed += end - start;
            }

            mapped = raw - removed;
            return true;
        }
    }
}
