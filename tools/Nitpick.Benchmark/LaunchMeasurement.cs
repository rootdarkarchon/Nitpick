namespace Nitpick.Benchmark;

/// <summary>Process start until the hotkey works, and what the app costs while it waits.</summary>
internal static class LaunchMeasurement
{
    /// <summary>The hotkey is pressed this often, which is also the resolution of the launch time.</summary>
    private const int PressIntervalMilliseconds = 50;

    internal static Sample Launch(Context context, AppProfile app, int round)
    {
        var sample = new Sample(app.Name, "launch", "start to selection", round);
        (_, float[] reference) = context.ShowClear(ContentKind.Sdr, animated: false);
        ScreenWatcher screen = context.Screen;
        using var running = Start(context, app);
        long started = running.Started;
        long nextPress = started;
        long? visible = Timing.Wait<long>(
            () =>
            {
                long? covered = screen.FirstAfter(started, values => screen.IsCovered(values, reference));
                if (covered is null && Timing.Now >= nextPress)
                {
                    nextPress = context.Input.Press(app.Capture) + PressIntervalMilliseconds * System.Diagnostics.Stopwatch.Frequency / 1000;
                }

                return covered;
            },
            TimeSpan.FromSeconds(30),
            context.Abort);
        if (visible is { } at)
            sample.Set("startToSelectionMs", Timing.Milliseconds(started, at));
        else
            sample.Fail("No selection appeared within 30 s.");

        // Presses that were still on their way would open another selection.
        Timing.Sleep(TimeSpan.FromMilliseconds(500), context.Abort);
        context.CancelSelection(reference);
        return sample;
    }

    internal static RunningApp Start(Context context, AppProfile app)
    {
        context.Guard.Swallow(app.SwallowUnhandled ? [app.Capture.Key, app.Record.Key] : []);
        return RunningApp.Start(app);
    }

    internal static Sample Idle(Context context, RunningApp running, AppProfile app, int round)
    {
        var sample = new Sample(app.Name, "idle", $"{context.Options.IdleSeconds} s after start", round);
        TimeSpan before = ResourceSampler.CpuTime(running.Process);
        Timing.Sleep(TimeSpan.FromSeconds(context.Options.IdleSeconds), context.Abort);
        sample.Set("cpuMs", (ResourceSampler.CpuTime(running.Process) - before).TotalMilliseconds);
        (double privateBytes, double workingSet) = ResourceSampler.Read(running.Process);
        sample.Set("privateMB", privateBytes);
        sample.Set("workingSetMB", workingSet);
        return sample;
    }
}
