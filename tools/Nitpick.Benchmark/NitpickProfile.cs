using System.Diagnostics;
using System.Text.Json;

namespace Nitpick.Benchmark;

/// <summary>
/// A Nitpick build. It runs portable, because a <c>settings.json</c> next to the program keeps all of its files
/// there, so the user's own settings, log, and recordings are never touched.
/// </summary>
internal sealed class NitpickProfile(string name, string source, bool lossless) : AppProfile(name)
{
    private string Program => Path.Combine(Folder, "app");

    internal override string Executable => Path.Combine(Program, "Nitpick.exe");

    internal override string Source => source;

    internal override Chord Capture { get; } = new(Keys.PrintScreen);

    internal override Chord? CaptureScreen { get; } = new(Keys.PrintScreen, Keys.ControlKey, Keys.ShiftKey);

    internal override Chord Record { get; } = new(Keys.PrintScreen, Keys.ControlKey, Keys.Menu);

    internal override string Differences =>
        $"saves {(lossless ? "lossless" : "nearly lossless (colors off by up to 2)")} PNG; " +
        "records an HDR monitor in HDR (there is no SDR original)";

    protected override void Install()
    {
        if (!File.Exists(Path.Combine(source, "Nitpick.exe")))
            throw new ArgumentException($"{source} has no Nitpick.exe.");
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(Program, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    internal override void Configure(bool hdrRecording)
    {
        var settings = new
        {
            folder = ScreenshotFolder,
            saveAutomatically = true,
            sdrFormat = lossless ? "png" : "nearLosslessPng",
            pqFiles = "auto",
            desktopCurve = "exact",
            fullScreenInGames = false,
            includeCursor = false,
            playSound = false,
            showNotification = true,
            openEditor = false,
            updates = "off",
            recording = new
            {
                folder = RecordingFolder,
                framesPerSecond = 60,
                sound = "all",
                microphone = false,
                includeCursor = true,
            },
            hindsight = new { isOn = false },
        };
        File.WriteAllText(Path.Combine(Program, "settings.json"), JsonSerializer.Serialize(settings));

        // Recordings of earlier runs would make the next start show a notification and a list of them.
        string kept = Path.Combine(Program, "Recordings");
        if (Directory.Exists(kept))
            Directory.Delete(kept, recursive: true);
    }

    internal override ProcessStartInfo ExitInfo() => new(Executable, "--exit") { UseShellExecute = false };

    internal override long StopRecording(InputDriver input, MonitorDetails monitor) => input.Press(Record);
}
