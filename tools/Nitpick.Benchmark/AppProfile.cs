using System.Diagnostics;

namespace Nitpick.Benchmark;

/// <summary>Everything that differs between the measured apps. Only documented, user-visible behavior.</summary>
internal abstract class AppProfile(string name)
{
    internal string Name { get; } = name;

    /// <summary>Where the app's files and settings go. Set by <see cref="Prepare"/>.</summary>
    protected string Folder { get; private set; } = "";

    internal string ScreenshotFolder => Path.Combine(Folder, "screenshots");

    internal string RecordingFolder => Path.Combine(Folder, "videos");

    internal abstract string Executable { get; }

    /// <summary>The build as given on the command line.</summary>
    internal abstract string Source { get; }

    internal abstract Chord Capture { get; }

    /// <summary>Captures the whole monitor without selecting, or null if the app has no such hotkey.</summary>
    internal abstract Chord? CaptureScreen { get; }

    internal abstract Chord Record { get; }

    /// <summary>Seconds the app counts down before it records.</summary>
    internal virtual int CountdownSeconds => 0;

    /// <summary>
    /// Whether an unhandled hotkey would open a Windows tool, so the benchmark's own keyboard hook has to swallow it
    /// while the app is not listening yet. Only for apps whose keyboard hook sits in front of the benchmark's.
    /// </summary>
    internal virtual bool SwallowUnhandled => false;

    /// <summary>Settings that differ between the apps and cannot be made equal.</summary>
    internal abstract string Differences { get; }

    /// <summary>Copies the build into <paramref name="work"/>, so the original is never touched.</summary>
    internal void Prepare(string work)
    {
        Folder = Path.Combine(work, Name);
        Directory.CreateDirectory(ScreenshotFolder);
        Directory.CreateDirectory(RecordingFolder);
        Install();
    }

    protected abstract void Install();

    /// <summary>Writes the settings for the next start.</summary>
    /// <param name="hdrRecording">Whether an HDR monitor should be recorded in HDR, for apps that offer a choice.</param>
    internal abstract void Configure(bool hdrRecording);

    internal virtual ProcessStartInfo StartInfo() => new(Executable) { UseShellExecute = false, WorkingDirectory = Folder };

    /// <summary>Asks the running app to exit, as its own menu would.</summary>
    internal abstract ProcessStartInfo ExitInfo();

    /// <summary>Confirms a drawn recording region, for apps that do not start on release.</summary>
    internal virtual void ConfirmRecording(InputDriver input)
    {
    }

    /// <returns>The time of the input that stops the recording.</returns>
    internal abstract long StopRecording(InputDriver input, MonitorDetails monitor);
}
