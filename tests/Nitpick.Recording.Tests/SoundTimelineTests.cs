using NUnit.Framework;

namespace Nitpick.Recording.Tests;

public sealed class SoundTimelineTests
{
    private const int Rate = SoundRecorder.SampleRate;

    private static readonly TimeSpan Start = TimeSpan.FromHours(700);

    [Test]
    public void Read_PacketsWithJitteringTimes_JoinsThemSeamlessly()
    {
        var timeline = new SoundTimeline(1);
        for (int i = 0; i < 100; i++)
            timeline.Add(0, At(i * 10 + (i % 3 - 1) * 3), Constant(480, 0.5f));

        float[] sound = timeline.Read(Start, At(900)).ToArray();

        Assert.That(sound[(20 * Rate / 1000 * 2)..], Is.All.EqualTo(0.5f));
    }

    [Test]
    public void Read_GapBetweenPackets_IsSilentAndKeepsLaterTimes()
    {
        var timeline = new SoundTimeline(1);
        timeline.Add(0, At(0), Constant(480, 0.5f));
        timeline.Add(0, At(500), Constant(480, 0.25f));

        float[] sound = timeline.Read(Start, At(1000)).ToArray();

        Assert.That(sound, Has.Length.EqualTo(Rate * 2));
        Assert.That(sound[..960], Is.All.EqualTo(0.5f));
        Assert.That(sound[960..Rate], Is.All.Zero);
        Assert.That(sound[Rate..(Rate + 960)], Is.All.EqualTo(0.25f));
    }

    [Test]
    public void Read_TwoTracks_AddsAndLimits()
    {
        var timeline = new SoundTimeline(2);
        timeline.Add(0, At(0), Constant(960, 0.75f));
        timeline.Add(1, At(10), Constant(480, 0.75f));

        float[] sound = timeline.Read(Start, At(20)).ToArray();

        Assert.That(sound[..960], Is.All.EqualTo(0.75f));
        Assert.That(sound[960..], Is.All.EqualTo(1f));
    }

    [Test]
    public void Read_ManyUnevenCalls_ReturnsExactTotal()
    {
        var timeline = new SoundTimeline(1);
        long total = 0;
        for (double ms = 0; ms <= 60000; ms += 16.6667)
            total += timeline.Read(Start, At(ms)).Length;
        total += timeline.Read(Start, At(60000)).Length;

        Assert.That(total, Is.EqualTo(60L * Rate * 2));
    }

    [Test]
    public void IsComplete_EveryTrackReachedTheEnd_DoesNotWait()
    {
        var timeline = new SoundTimeline(2);
        timeline.Add(0, At(990), Constant(480, 0.5f));
        timeline.AddSilence(1, At(995), 480);

        Assert.That(timeline.IsComplete(At(1000), now: At(1000)), Is.True);
    }

    [Test]
    public void IsComplete_OneTrackQuiet_WaitsOnlyTheShorterTime()
    {
        var timeline = new SoundTimeline(2);
        timeline.Add(0, At(100), Constant(480, 0.5f));
        timeline.Add(1, At(995), Constant(480, 0.5f));

        Assert.That(timeline.IsComplete(At(1000), After(1000, SoundTimeline.QuietWait, -1)), Is.False);
        Assert.That(timeline.IsComplete(At(1000), After(1000, SoundTimeline.QuietWait, 0)), Is.True);
    }

    [Test]
    public void IsComplete_TrackWithoutAnyPacket_IsQuiet()
    {
        var timeline = new SoundTimeline(1);

        Assert.That(timeline.IsComplete(At(1000), now: At(1000)), Is.False);
        Assert.That(timeline.IsComplete(At(1000), After(1000, SoundTimeline.QuietWait, 0)), Is.True);
    }

    [Test]
    public void IsComplete_OneTrackLate_WaitsForItsPacket()
    {
        var timeline = new SoundTimeline(2);
        timeline.Add(0, At(995), Constant(480, 0.5f));
        timeline.Add(1, At(960), Constant(480, 0.5f));
        TimeSpan later = After(1000, SoundTimeline.QuietWait, 50);

        Assert.That(timeline.IsComplete(At(1000), later), Is.False);
        timeline.Add(1, At(970), Constant(1440, 0.25f));
        Assert.That(timeline.IsComplete(At(1000), later), Is.True);
        Assert.That(timeline.Read(Start, At(1000))[^1], Is.EqualTo(0.75f));
    }

    [Test]
    public void IsComplete_LateTrackNeverDelivers_GivesUpAfterTheLongestWait()
    {
        var timeline = new SoundTimeline(1);
        timeline.Add(0, At(960), Constant(480, 0.5f));

        Assert.That(timeline.IsComplete(At(1000), After(1000, SoundTimeline.LongestWait, -1)), Is.False);
        Assert.That(timeline.IsComplete(At(1000), After(1000, SoundTimeline.LongestWait, 0)), Is.True);
    }

    private static TimeSpan At(double milliseconds) => Start + TimeSpan.FromMilliseconds(milliseconds);

    private static TimeSpan After(double milliseconds, TimeSpan wait, double offset) => At(milliseconds + offset) + wait;

    private static float[] Constant(int frames, float value) => [.. Enumerable.Repeat(value, frames * SoundRecorder.Channels)];
}
