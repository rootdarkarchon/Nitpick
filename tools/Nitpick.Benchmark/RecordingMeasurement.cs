using System.Media;

namespace Nitpick.Benchmark;

/// <summary>One recording of the whole monitor, from the hotkey to a playable file.</summary>
internal static class RecordingMeasurement
{
    internal static Sample Run(Context context, AppProfile app, RecordScenario scenario, int round)
    {
        var sample = new Sample(app.Name, "record", scenario.Name, round);
        app.Configure(hdrRecording: scenario.Content != ContentKind.Sdr);
        using RunningApp running = LaunchMeasurement.Start(context, app);
        Timing.Sleep(TimeSpan.FromSeconds(4), context.Abort);
        (FixtureContent content, float[] reference) = context.ShowClear(scenario.Content, animated: true);
        using SoundPlayer? tone = scenario.Sound ? new SoundPlayer(Tone()) : null;
        tone?.PlayLooping();
        try
        {
            Record(context, running, app, sample, content, reference);
        }
        finally
        {
            tone?.Stop();
            context.CancelSelection(reference);
        }

        return sample;
    }

    private static void Record(
        Context context, RunningApp running, AppProfile app, Sample sample, FixtureContent content, float[] reference)
    {
        ScreenWatcher screen = context.Screen;
        InputDriver input = context.Input;
        Size monitor = context.Monitor.Bounds.Size;
        input.MoveTo(context.Desktop(0, 0));
        Thread.Sleep(100);
        using var resources = new ResourceSampler(running.Process);
        long pressed = input.Press(app.Record);
        long? visible = Timing.Wait<long>(
            () => screen.FirstAfter(pressed, values => screen.IsCovered(values, reference)), TimeSpan.FromSeconds(8), context.Abort);
        if (visible is not { } at)
        {
            sample.Fail("No selection appeared.");
            return;
        }

        sample.Set("hotkeyToSelectionMs", Timing.Milliseconds(pressed, at));
        Thread.Sleep(50);
        (long down, long up) = input.Drag(context.Desktop(0, 0), context.Desktop(monitor.Width - 1, monitor.Height - 1));
        long confirmed = up;
        if (app.CountdownSeconds > 0)
        {
            Thread.Sleep(500);
            confirmed = Timing.Now;
            app.ConfirmRecording(input);
        }

        sample.Values["countdownSeconds"] = app.CountdownSeconds;
        Timing.Sleep(TimeSpan.FromSeconds(app.CountdownSeconds + context.Options.RecordSeconds), context.Abort);
        long stopped = app.StopRecording(input, context.Monitor);
        var written = new List<OutputFile>();
        _ = Timing.Wait<bool>(
            () =>
            {
                OutputWatcher.Poll(app.RecordingFolder, ".mp4", written);
                return written.Count > 0 ? true : null;
            },
            TimeSpan.FromSeconds(30),
            context.Abort,
            10);
        sample.Set("cpuMs", resources.Stop());
        sample.Set("peakPrivateMB", resources.Peak.Private);
        sample.Set("peakWorkingSetMB", resources.Peak.WorkingSet);
        sample.Set("gpuPeakIncreaseMB", resources.GpuPeak - resources.GpuBefore);
        sample.Set("encoderPercent", resources.EncoderPercent);
        if (written.Count == 0)
        {
            sample.Fail("No finished video within 30 s of stopping.");
            return;
        }

        sample.Set("stopToPlayableMs", Timing.Milliseconds(stopped, written[0].Completed));
        uint? first = VideoAnalysis.Analyze(sample, written[0].Path, content);
        if (first is { } stamp)
        {
            // The clock counts from the same moment as these times.
            uint ClockAt(long time) => (uint)(Timing.Milliseconds(0, time) - Fixture.Epoch) & 0xFFFFFF;

            sample.Set("confirmToFirstFrameMs", VideoAnalysis.ClockDifference(ClockAt(confirmed), stamp));
            sample.Set("commandToFirstFrameWithoutDragMs",
                VideoAnalysis.ClockDifference(ClockAt(pressed), stamp) - Timing.Milliseconds(down, up));
        }

        OutputWatcher.Clear(app.RecordingFolder);
    }

    /// <summary>A quiet one second tone at 440 Hz as a WAV file.</summary>
    private static MemoryStream Tone()
    {
        const int rate = 48000;
        var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + rate * 2);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(rate);
            writer.Write(rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(rate * 2);
            for (int i = 0; i < rate; i++)
                writer.Write((short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 0.02 * short.MaxValue));
        }

        stream.Position = 0;
        return stream;
    }
}
