using System.Globalization;

namespace Nitpick.Benchmark;

/// <summary>What to measure, from the command line.</summary>
internal sealed record BenchmarkOptions
{
    internal const string Help = """
        Measures screenshot apps from outside: real hotkeys and mouse input, real screen, clipboard and files.
        It takes over the screens and the keyboard. Any real key or mouse input (any key combination) aborts and
        restores everything. The running installed Nitpick is asked to exit and started again at the end.

        Usage: Nitpick.Benchmark run [options]
               Nitpick.Benchmark restore     Undo what a killed run left behind.

        Apps (repeat for any number of candidates):
          --nitpick NAME=FOLDER             A Nitpick build. It is copied to %TEMP% and runs portable there.
          --nitpick-lossless NAME=FOLDER    The same, saving lossless PNG instead of nearly lossless.
          --mellowcap EXE                   A Mellowcap build.

        What and how often:
          --quick               3 rounds, short recordings, a few scenarios. About 15 minutes for two apps.
          --rounds N            Repetitions, apps interleaved. Default 20.
          --scenarios LIST      Comma list of content-motion-size. Content: sdr, hdr, game. Motion: static,
                                animated. Size: region (1200x800), full (dragged), screen (monitor hotkey).
                                A part may be * . Default: all.
          --records LIST        Comma list of content-sound, such as sdr-quiet,hdr-sound. Default: all.
          --no-launch           Skip launch time and idle measurements.
          --record-seconds N    Default 10.
          --idle-seconds N      Default 30.
          --settle-seconds N    Wait before the settled memory is read. Default 10. Below 9, the notification of one
                                capture is still up at the next, which then counts as "later" but is not.
          --game FILE           Raw capture (.npraw) for the game content.
          --out FOLDER          Where report.md and samples.json go.
          --time-limit MINUTES  Aborts after this time. Default 360, with --quick 40.
          --idle-wait MINUTES   How long to wait for 60 s without input before starting. Default 30.
        """;

    internal List<AppProfile> Apps { get; } = [];

    internal bool Quick { get; private init; }

    internal int Rounds { get; private init; } = 20;

    internal List<CaptureScenario> Scenarios { get; private init; } = [];

    internal List<RecordScenario> Records { get; private init; } = [];

    internal bool Launch { get; private init; } = true;

    internal int RecordSeconds { get; private init; } = 10;

    internal int IdleSeconds { get; private init; } = 30;

    internal int SettleSeconds { get; private init; } = 10;

    internal string GameFile { get; private init; } = Path.Combine("captures", "2026-12-21_23-24-56-385", "capture.npraw");

    internal string Output { get; private init; } =
        Path.Combine(Path.GetTempPath(), "nitpick-benchmark", "results", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture));

    internal TimeSpan TimeLimit { get; private init; } = TimeSpan.FromMinutes(360);

    internal TimeSpan IdleWait { get; private init; } = TimeSpan.FromMinutes(30);

    internal string CommandLine { get; private init; } = "";

    internal static BenchmarkOptions Parse(string[] args)
    {
        if (args[0] != "run")
            throw new ArgumentException($"Unknown command {args[0]}.");

        bool quick = args.Contains("--quick");
        var options = new BenchmarkOptions
        {
            Quick = quick,
            CommandLine = string.Join(' ', args),
            Rounds = quick ? 3 : 20,
            RecordSeconds = quick ? 5 : 10,
            IdleSeconds = quick ? 5 : 30,
            TimeLimit = TimeSpan.FromMinutes(quick ? 40 : 360),
        };
        string scenarios = quick ? "sdr-static-region,sdr-animated-region,hdr-static-full,game-static-region,sdr-static-screen" : "*-*-*";
        string records = quick ? "sdr-quiet,hdr-sound" : "sdr-quiet,sdr-sound,hdr-quiet,hdr-sound";
        var apps = new List<AppProfile>();

        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            if (name == "--quick")
                continue;
            if (name == "--no-launch")
            {
                options = options with { Launch = false };
                continue;
            }

            string value = ++i < args.Length ? args[i] : throw new ArgumentException($"{name} needs a value.");
            switch (name)
            {
                case "--nitpick":
                case "--nitpick-lossless":
                    string[] parts = value.Split('=', 2);
                    if (parts.Length != 2)
                        throw new ArgumentException($"{name} takes NAME=FOLDER.");
                    apps.Add(new NitpickProfile(parts[0], Path.GetFullPath(parts[1]), lossless: name == "--nitpick-lossless"));
                    break;
                case "--mellowcap":
                    apps.Add(new MellowcapProfile(Path.GetFullPath(value)));
                    break;
                case "--rounds":
                    options = options with { Rounds = Number(value) };
                    break;
                case "--scenarios":
                    scenarios = value;
                    break;
                case "--records":
                    records = value;
                    break;
                case "--record-seconds":
                    options = options with { RecordSeconds = Number(value) };
                    break;
                case "--idle-seconds":
                    options = options with { IdleSeconds = Number(value) };
                    break;
                case "--settle-seconds":
                    options = options with { SettleSeconds = Number(value) };
                    break;
                case "--game":
                    options = options with { GameFile = value };
                    break;
                case "--out":
                    options = options with { Output = Path.GetFullPath(value) };
                    break;
                case "--time-limit":
                    options = options with { TimeLimit = TimeSpan.FromMinutes(Number(value)) };
                    break;
                case "--idle-wait":
                    options = options with { IdleWait = TimeSpan.FromMinutes(Number(value)) };
                    break;
                default:
                    throw new ArgumentException($"Unknown option {name}.");
            }
        }

        if (apps.Count == 0)
            throw new ArgumentException("Name at least one app.");
        if (apps.Select(app => app.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != apps.Count)
            throw new ArgumentException("App names must differ.");

        options = options with
        {
            Scenarios = CaptureScenario.Parse(scenarios),
            Records = records.Length == 0 || records == "none" ? [] : RecordScenario.Parse(records),
        };
        options.Apps.AddRange(apps);
        return options;
    }

    private static int Number(string value) =>
        int.TryParse(value, CultureInfo.InvariantCulture, out int number) && number > 0
            ? number
            : throw new ArgumentException($"{value} is not a positive number.");
}
