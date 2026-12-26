using System.Diagnostics;
using System.Globalization;
using System.Media;
using Nitpick.Capture;
using Nitpick.Imaging;
using Nitpick.Recording;
using Nitpick.Recording.Clips;
using Vortice.Direct3D11;

namespace Nitpick.Prototype;

/// <summary>Command-line entry point of the capture and color prototype.</summary>
internal static class Program
{
    private const string Usage = """
        nitpick-prototype <command>

          monitors                 List monitors with their color state.
          check                    Show test windows on the monitors and verify the captured colors.
          show <seconds>           Show the test windows, for example to capture them with the app.
          border                   Capture for 5 seconds each with and without the Windows border, to judge by eye.
          capture [options]        Capture and render every candidate curve.
              --monitor <index>    One monitor. The default is the monitor under the cursor.
              --region <x,y,w,h>   A region in physical desktop pixels. It may span monitors.
              --delay <seconds>    Wait first, for example to switch to a game.
              --dda                Use Desktop Duplication instead of Windows.Graphics.Capture.
          render <file.npraw>      Render the curves again from a saved capture.
          motion <seconds> <load> <interval>
                                   Act like a demanding game on the HDR monitor and print its frame times.
                                   The interval is in monitor refreshes, 0 means unlimited.
          record <seconds> [options]
                                   Record a video of the monitor under the cursor.
              --monitor, --region, --delay as for capture
              --fps <30|60>        The default is 60.
              --sound <none|all|process id>
                                   The default is none.
              --microphone         Also record the default microphone.
          export <in.mp4> <out.mp4> [options]
                                   Export a recording as the clip editor does.
              --preset <name>      A default preset or part of its name. The default is the first one.
              --start <s>, --end <s>
              --crop <x,y,w,h>     In pixels of the recording.
              --mute               Leave the sound out.
              --white <nits>       SDR white of an HDR recording. The default is 200.

        Captures and recordings go to a new folder under captures\.
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        switch (args.FirstOrDefault())
        {
            case "monitors":
                PrintMonitors(MonitorEnumerator.GetMonitors());
                return 0;
            case "check":
                return Check() ? 0 : 1;
            case "show" when args.Length == 2:
                ShowFixtures(TimeSpan.FromSeconds(int.Parse(args[1])));
                return 0;
            case "border":
                ShowBorder();
                return 0;
            case "capture":
                Capture(args[1..]);
                return 0;
            case "render" when args.Length == 2:
                Console.WriteLine(CurveReport.Write(CreateOutput(), RawCapture.Load(args[1])));
                return 0;
            case "motion" when args.Length == 4:
                ShowMotion(TimeSpan.FromSeconds(int.Parse(args[1])), int.Parse(args[2]), int.Parse(args[3]));
                return 0;
            case "record" when args.Length >= 2:
                Record(TimeSpan.FromSeconds(int.Parse(args[1])), args[2..]);
                return 0;
            case "export" when args.Length >= 3:
                Export(args[1], args[2], args[3..]);
                return 0;
            default:
                Console.WriteLine(Usage);
                return 2;
        }
    }

    private static bool Check()
    {
        List<MonitorInfo> monitors = MonitorEnumerator.GetMonitors();
        PrintMonitors(monitors);
        using var device = new GraphicsCaptureDevice();
        string directory = CreateOutput();
        bool passed = new HardwareCheck(device, monitors, directory).RunAsync().GetAwaiter().GetResult();
        Console.WriteLine($"\n{(passed ? "All checks passed" : "Some checks failed")}. Files: {directory}");
        return passed;
    }

    private static void ShowFixtures(TimeSpan time)
    {
        List<MonitorInfo> monitors = MonitorEnumerator.GetMonitors();
        MonitorInfo hdr = monitors.First(m => m.ColorMode == MonitorColorMode.Hdr);
        (int X, int Y, string[] _) seam = HardwareCheck.FindSeam(monitors)
            ?? throw new InvalidOperationException("No HDR and SDR monitor share a vertical edge.");
        const int heartbeat = FixtureForm.HeartbeatHeight;
        var patches = new PixelRect(hdr.Bounds.X + 200, hdr.Bounds.Y + 200, HdrFixtureForm.PatternWidth, HdrFixtureForm.PatchSize + heartbeat);
        var ramps = new PixelRect(
            seam.X - SdrFixtureForm.PanelWidth, seam.Y, SdrFixtureForm.PanelWidth * 2, SdrFixtureForm.PanelHeight + heartbeat);
        FixtureForm.RunWith(() => new HdrFixtureForm(patches), () => FixtureForm.RunWith(() => new SdrFixtureForm(ramps), () =>
        {
            Console.WriteLine($"{patches.X},{patches.Y},{patches.Width},{patches.Height} {ramps.X},{ramps.Y},{ramps.Width},{ramps.Height}");
            Thread.Sleep(time);
        }));
    }

    private static void ShowBorder()
    {
        using var device = new GraphicsCaptureDevice();
        foreach (bool hide in new[] { false, true })
        {
            Console.WriteLine(hide ? "Border hidden: there should be no colored frame." : "Border requested: look for a colored frame around the screen.");
            List<GraphicsCaptureMonitorSession> sessions = [.. MonitorEnumerator.GetMonitors().Select(m => device.Open(m, hide))];
            Thread.Sleep(5000);
            sessions.ForEach(s => s.Dispose());
            Thread.Sleep(1000);
        }
    }

    private static void Capture(string[] args)
    {
        PixelRect? region = null;
        int? monitorIndex = null;
        int delay = 0;
        bool useDuplication = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--monitor":
                    monitorIndex = int.Parse(args[++i]);
                    break;
                case "--region":
                    int[] parts = [.. args[++i].Split(',').Select(int.Parse)];
                    region = new PixelRect(parts[0], parts[1], parts[2], parts[3]);
                    break;
                case "--delay":
                    delay = int.Parse(args[++i]);
                    break;
                case "--dda":
                    useDuplication = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown option {args[i]}.");
            }
        }

        using var device = new GraphicsCaptureDevice();
        Thread.Sleep(TimeSpan.FromSeconds(delay));

        // Read after the delay, because starting or focusing a game can change HDR state and resolution.
        List<MonitorInfo> monitors = MonitorEnumerator.GetMonitors();
        Point cursor = Cursor.Position;
        var cursorPixel = new PixelRect(cursor.X, cursor.Y, 1, 1);
        PixelRect area = region
            ?? (monitorIndex is { } index ? monitors[index] : monitors.First(m => !m.Bounds.Intersect(cursorPixel).IsEmpty)).Bounds;
        var watch = Stopwatch.StartNew();
        LinearImage image = new DesktopCapture(device).Capture(monitors, area, useDuplication);
        Console.WriteLine($"Captured in {watch.ElapsedMilliseconds} ms");
        SystemSounds.Asterisk.Play();

        string directory = CreateOutput();
        RawCapture.Save(Path.Combine(directory, "capture.npraw"), image);
        Console.WriteLine(CurveReport.Write(directory, image));
    }

    private static void ShowMotion(TimeSpan time, int load, int interval)
    {
        MonitorInfo monitor = MonitorEnumerator.GetMonitors().First(m => m.ColorMode == MonitorColorMode.Hdr);
        List<double> times = [];
        FixtureForm.RunWith(
            () =>
            {
                var form = new MotionFixtureForm(monitor.Bounds, load, interval);
                times = form.FrameTimes;
                return form;
            },
            () => Thread.Sleep(time));

        // The first second contains the window animation.
        double elapsed = 0;
        List<double> steady = [.. times.SkipWhile(t => (elapsed += t) < 1000).Order()];
        Console.WriteLine($"process {Environment.ProcessId}, {steady.Count} frames, {1000 / steady.Average():0.0} fps, " +
            $"1% low {1000 / steady[(int)(steady.Count * 0.99)]:0.0} fps, worst frame {steady[^1]:0.0} ms");

        double median = steady[steady.Count / 2];
        elapsed = 0;
        Console.WriteLine("hitches: " + string.Join(", ", times
            .Select(t => (At: elapsed += t, Time: t))
            .Where(f => f.At > 1000 && f.Time > median + 12)
            .Select(f => $"{f.Time:0} ms at {f.At / 1000:0.00} s")));
    }

    private static void Record(TimeSpan time, string[] args)
    {
        PixelRect? region = null;
        int? monitorIndex = null;
        int delay = 0;
        int framesPerSecond = 60;
        string sound = "none";
        bool microphone = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--monitor":
                    monitorIndex = int.Parse(args[++i]);
                    break;
                case "--region":
                    int[] parts = [.. args[++i].Split(',').Select(int.Parse)];
                    region = new PixelRect(parts[0], parts[1], parts[2], parts[3]);
                    break;
                case "--delay":
                    delay = int.Parse(args[++i]);
                    break;
                case "--fps":
                    framesPerSecond = int.Parse(args[++i]);
                    break;
                case "--sound":
                    sound = args[++i];
                    break;
                case "--microphone":
                    microphone = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown option {args[i]}.");
            }
        }

        Thread.Sleep(TimeSpan.FromSeconds(delay));
        List<MonitorInfo> monitors = MonitorEnumerator.GetMonitors();
        Point cursor = Cursor.Position;
        PixelRect wanted = region ?? new PixelRect(cursor.X, cursor.Y, 1, 1);
        MonitorInfo monitor = monitorIndex is { } index ? monitors[index] : monitors.First(m => !m.Bounds.Intersect(wanted).IsEmpty);
        SoundSource source = sound switch
        {
            "none" => SoundSource.None,
            "all" => SoundSource.All,
            _ => SoundSource.App,
        };

        string path = Path.Combine(CreateOutput(), "recording.mp4");
        using var recorder = new ScreenRecorder(new RecordingOptions(monitor, region ?? monitor.Bounds, framesPerSecond,
            Sound: source, ProcessId: source == SoundSource.App ? int.Parse(sound) : null, Microphone: microphone), path);
        var watch = Stopwatch.StartNew();
        recorder.Completion.Wait(time);
        recorder.Stop();
        RecordingStatistics result = recorder.Completion.GetAwaiter().GetResult();
        Console.WriteLine($"{path}\n{result}\nstopped and finished after {watch.Elapsed.TotalSeconds:0.00} s, " +
            $"{new FileInfo(path).Length / 1e6:0.0} MB, CPU {Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds:0.00} s");
    }

    private static void Export(string source, string target, string[] args)
    {
        ExportPreset preset = ExportPreset.Defaults[0];
        TimeSpan? start = null;
        TimeSpan? end = null;
        PixelRect? crop = null;
        bool mute = false;
        float white = 200;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--preset":
                    string name = args[++i];
                    preset = ExportPreset.Defaults.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        ?? ExportPreset.Defaults.FirstOrDefault(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException(
                            $"No preset {name}. There are: {string.Join("; ", ExportPreset.Defaults.Select(p => p.Name))}.");
                    break;
                case "--start":
                    start = TimeSpan.FromSeconds(double.Parse(args[++i], CultureInfo.InvariantCulture));
                    break;
                case "--end":
                    end = TimeSpan.FromSeconds(double.Parse(args[++i], CultureInfo.InvariantCulture));
                    break;
                case "--crop":
                    int[] parts = [.. args[++i].Split(',').Select(int.Parse)];
                    crop = new PixelRect(parts[0], parts[1], parts[2], parts[3]);
                    break;
                case "--mute":
                    mute = true;
                    break;
                case "--white":
                    white = float.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new ArgumentException($"Unknown option {args[i]}.");
            }
        }

        ClipInfo info;
        using (ID3D11Device device = VideoDevice.Create())
        using (var reader = new ClipReader(device, source, white))
            info = reader.Info;

        var edit = new ClipEdit(
            start ?? TimeSpan.Zero, end ?? info.Duration, crop ?? new PixelRect(0, 0, info.Width, info.Height), mute, ToneCurve.Balanced);
        Console.WriteLine($"{info}\n{preset.Name}\n{ExportPlan.Create(info, edit, preset, VideoDevice.FindAv1Frame)}");
        var watch = Stopwatch.StartNew();
        long size = ClipExporter.ExportAsync(source, target, white, edit, preset, null, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"{size:N0} bytes after {watch.Elapsed.TotalSeconds:0.00} s");
    }

    private static string CreateOutput() =>
        Directory.CreateDirectory(Path.Combine("captures", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff"))).FullName;

    private static void PrintMonitors(List<MonitorInfo> monitors)
    {
        for (int i = 0; i < monitors.Count; i++)
        {
            MonitorInfo m = monitors[i];
            Console.WriteLine($"[{i}] {m.FriendlyName} ({m.DeviceName}) {m.Bounds.Width}x{m.Bounds.Height} at {m.Bounds.X},{m.Bounds.Y}, " +
                $"rotated {m.RotationDegrees}, {m.ColorMode}, SDR white {m.SdrWhiteNits:0} nits, peak {m.MaxNits:0} nits");
        }
    }
}
