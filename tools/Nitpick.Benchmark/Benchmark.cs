using System.Runtime.InteropServices;

namespace Nitpick.Benchmark;

/// <summary>Runs the whole measurement and puts the PC back as it was.</summary>
internal sealed class Benchmark(BenchmarkOptions options)
{
    private const uint Continuous = 0x80000000;
    private const uint KeepSystemAndDisplay = 0x00000003;

    internal int Run()
    {
        List<MonitorDetails> monitors = MonitorDetails.Query();
        MonitorDetails monitor = monitors.Find(m => m.IsHdr && m.Rotation == 0)
            ?? monitors.Find(m => m.Bounds.Location == Point.Empty)
            ?? throw new InvalidOperationException("No monitor to measure on.");
        Check(monitor);
        using var guard = new InputGuard();
        WaitForIdle(guard);
        guard.Arm();

        string work = Path.Combine(Path.GetTempPath(), "nitpick-benchmark", "apps");
        var report = new Report(options.Output);
        Sandbox sandbox = Sandbox.Enter(work, Console.WriteLine);
        bool completed = false;
        try
        {
            foreach (AppProfile app in options.Apps)
            {
                app.Prepare(work);
                app.Configure(hdrRecording: false);
            }

            report.Facts.AddRange(EnvironmentFacts.Collect(options, monitors));
            Measure(guard, monitors, monitor, report);
            completed = true;
        }
        catch (OperationCanceledException)
        {
            // The reason is printed below.
        }
        finally
        {
            sandbox.Dispose();
            report.Facts.AddRange(sandbox.Changes.Select(change => $"Side effect: {change}"));
            Console.WriteLine($"Report: {report.Write()}");
        }

        return completed ? 0 : 1;
    }

    private void Check(MonitorDetails monitor)
    {
        using var keyboard = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
        if (keyboard?.GetValue("PrintScreenKeyForSnippingEnabled") is not 0)
            throw new InvalidOperationException("Turn off \"Use the Print screen key to open screen capture\" in Windows first.");
        if (options.Records.Count > 0 && !VideoAnalysis.IsAvailable)
            throw new InvalidOperationException("Recordings need ffmpeg and ffprobe on the path, or use --records none.");
        if (options.Scenarios.Any(s => s.Content == ContentKind.Game) || options.Records.Any(r => r.Content == ContentKind.Game))
        {
            if (!File.Exists(options.GameFile))
                throw new InvalidOperationException($"The game capture {options.GameFile} was not found. Give it with --game.");
        }

        if (!monitor.Bounds.Contains(new Rectangle(monitor.Bounds.X + FixtureContent.Region.Right, monitor.Bounds.Y + FixtureContent.Region.Bottom, 1, 1)))
            throw new InvalidOperationException("The measured monitor is too small for the region.");
    }

    /// <summary>
    /// Waits for 60 s without keys or mouse. The idle time of Windows is not used: a game controller or another HID
    /// device can keep it at zero without any input that would disturb a run.
    /// </summary>
    private void WaitForIdle(InputGuard guard)
    {
        long start = Timing.Now;
        long moved = start;
        Point cursor = Cursor.Position;
        Console.WriteLine("Waiting until there was no input for 60 s. The run takes over screens, keyboard, and mouse.");
        while (Timing.Milliseconds(Math.Max(moved, guard.LastInput), Timing.Now) < 60_000)
        {
            if (Timing.Milliseconds(start, Timing.Now) > options.IdleWait.TotalMilliseconds)
                throw new InvalidOperationException("The PC was never idle for 60 s. Nothing was changed.");
            Thread.Sleep(200);

            // Hooks see nothing while an elevated window has the focus, but the pointer still moves.
            if (Cursor.Position != cursor)
                (cursor, moved) = (Cursor.Position, Timing.Now);
        }
    }

    private void Measure(InputGuard guard, List<MonitorDetails> monitors, MonitorDetails monitor, Report report)
    {
        using var limit = new System.Threading.Timer(
            _ => guard.Cancel("The time limit was reached."), null, options.TimeLimit, Timeout.InfiniteTimeSpan);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            guard.Cancel("Ctrl+C.");
        };
        Point cursor = Cursor.Position;
        using var clipboard = new ClipboardWatcher();
        List<(uint, byte[])> saved = clipboard.Save();
        _ = SetThreadExecutionState(Continuous | KeepSystemAndDisplay);
        Context? context = null;
        try
        {
            using var fixture = new Fixture(monitors, monitor);
            fixture.Show(FixtureContent.Create(ContentKind.Sdr, monitor, options.GameFile), animated: false);
            using var screen = new ScreenWatcher(monitor);
            context = new Context(options, monitor, fixture, screen, clipboard, guard);
            report.Facts.Add($"Windows with the fixture in front: {EnvironmentFacts.NotificationState()}");
            report.Facts.Add($"Screen changes are read with Desktop Duplication, resolution {1000 / monitor.RefreshHz:0.0} ms");
            for (int round = 0; round < options.Rounds; round++)
            {
                // Every app gets every position of the order, so that neighbors in time affect all alike.
                for (int i = 0; i < options.Apps.Count; i++)
                    Session(context, options.Apps[(i + round) % options.Apps.Count], round, report);
            }
        }
        finally
        {
            context?.Input.ReleaseAll();
            clipboard.Restore(saved);
            Cursor.Position = cursor;
            _ = SetThreadExecutionState(Continuous);
            if (guard.Reason is { } reason)
            {
                Console.WriteLine($"Aborted: {reason}");
                report.Facts.Add($"Aborted: {reason}");
            }
        }
    }

    private void Session(Context context, AppProfile app, int round, Report report)
    {
        CaptureScenario[] scenarios =
            [.. options.Scenarios.Where(s => s.Size != SelectionSize.Screen || app.CaptureScreen is not null)];
        if (options.Launch)
        {
            app.Configure(hdrRecording: false);
            report.Add(LaunchMeasurement.Launch(context, app, round));
        }

        if (scenarios.Length > 0 || options.Launch)
        {
            app.Configure(hdrRecording: false);
            using RunningApp running = LaunchMeasurement.Start(context, app);
            Timing.Sleep(TimeSpan.FromSeconds(5), context.Abort);
            if (options.Launch)
                report.Add(LaunchMeasurement.Idle(context, running, app, round));
            try
            {
                if (scenarios.Length > 0)
                    Captures(context, running, app, scenarios, round, report);
            }
            finally
            {
                context.Input.ReleaseAll();
            }
        }

        foreach (RecordScenario scenario in options.Records)
            report.Add(RecordingMeasurement.Run(context, app, scenario, round));
    }

    private static void Captures(
        Context context, RunningApp running, AppProfile app, CaptureScenario[] scenarios, int round, Report report)
    {
        // Every round starts with another scenario, which is also the first capture after the start.
        CaptureScenario first = scenarios[round % scenarios.Length];
        Sample sample = CaptureMeasurement.Run(context, running, app, first, CaptureKind.First, round);
        CaptureMeasurement.Settle(context, running, sample);
        report.Add(sample);
        for (int i = 0; i < scenarios.Length; i++)
        {
            CaptureScenario scenario = scenarios[(i + round) % scenarios.Length];
            report.Add(CaptureMeasurement.Run(context, running, app, scenario, CaptureKind.Later, round));
            Sample rapid = CaptureMeasurement.Run(context, running, app, scenario, CaptureKind.Rapid, round);
            CaptureMeasurement.Settle(context, running, rapid);
            report.Add(rapid);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
