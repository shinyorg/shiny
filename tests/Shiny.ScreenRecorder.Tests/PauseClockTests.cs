using Shiny.ScreenRecorder.Infrastructure;
using Xunit;

namespace Shiny.ScreenRecorder.Tests;


/// <summary>
/// Android's video and audio tracks share one pause timeline. The bug it replaces: video removed the span from
/// its last frame to its first frame after resume - seconds more than the pause on a static screen - while audio
/// removed exactly the pause, so video drifted ahead of audio after every pause.
/// </summary>
public class PauseClockTests
{
    const long Start = 5_000_000;   // microseconds of uptime, like CLOCK_MONOTONIC


    static long Map(PauseClock clock, long raw)
    {
        Assert.True(clock.TryMap(raw, out var mapped));
        return mapped;
    }


    [Fact]
    public void NoPausePassesTimestampsThrough()
    {
        var clock = new PauseClock();
        Assert.Equal(Start, Map(clock, Start));
        Assert.Equal(Start + 1000, Map(clock, Start + 1000));
    }


    [Fact]
    public void SamplesCapturedWhilePausedAreDropped()
    {
        var clock = new PauseClock();
        clock.Pause(Start + 1_000_000);

        Assert.True(clock.TryMap(Start + 999_999, out _));     // captured before the pause, delivered late
        Assert.False(clock.TryMap(Start + 1_000_000, out _));
        Assert.False(clock.TryMap(Start + 5_000_000, out _));

        clock.Resume(Start + 3_000_000);

        // a frame the encoder hands over after resume but captured during the pause is still dropped
        Assert.False(clock.TryMap(Start + 2_000_000, out _));
    }


    [Fact]
    public void BothTracksRemoveExactlyThePausedTime()
    {
        var clock = new PauseClock();

        // video: last frame at 1s (static screen), next frame at 6s, long after the resume at 3s
        // audio: a chunk every 20ms throughout
        Map(clock, Start + 1_000_000);
        clock.Pause(Start + 2_000_000);
        clock.Resume(Start + 3_000_000);

        var video = Map(clock, Start + 6_000_000);
        var audio = Map(clock, Start + 6_000_000);

        // the same capture instant lands on the same output instant on both tracks: 1s of pause removed
        Assert.Equal(Start + 5_000_000, video);
        Assert.Equal(video, audio);
    }


    [Fact]
    public void PausesAccumulate()
    {
        var clock = new PauseClock();
        clock.Pause(Start + 1_000_000);
        clock.Resume(Start + 2_000_000);
        clock.Pause(Start + 4_000_000);
        clock.Resume(Start + 7_000_000);

        Assert.Equal(Start + 500_000, Map(clock, Start + 500_000));
        Assert.Equal(Start + 2_000_000, Map(clock, Start + 3_000_000));
        Assert.Equal(Start + 4_000_000, Map(clock, Start + 8_000_000));
    }


    [Fact]
    public void OutputStaysStrictlyIncreasingAcrossAPause()
    {
        var clock = new PauseClock();
        var before = Map(clock, Start + 1_999_999);
        clock.Pause(Start + 2_000_000);
        clock.Resume(Start + 3_000_000);
        var after = Map(clock, Start + 3_000_000);

        Assert.True(after > before);
    }


    [Fact]
    public void RepeatedPauseAndResumeCallsAreIgnored()
    {
        var clock = new PauseClock();
        clock.Pause(Start + 1_000_000);
        clock.Pause(Start + 1_500_000);
        Assert.True(clock.IsPaused);

        clock.Resume(Start + 2_000_000);
        clock.Resume(Start + 2_500_000);
        Assert.False(clock.IsPaused);

        Assert.Equal(Start + 2_000_000, Map(clock, Start + 3_000_000));
    }
}
