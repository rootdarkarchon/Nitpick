using System.Diagnostics;

namespace Nitpick.Benchmark;

/// <summary>
/// Mellowcap, started as it starts at sign-in. <c>MELLOWCAP_DATA</c> moves its settings and log. It registers a
/// notification sender and a protocol in the registry, which the sandbox undoes.
/// </summary>
internal sealed class MellowcapProfile(string source) : AppProfile("mellowcap")
{
    private string Data => Path.Combine(Folder, "data");

    internal override string Executable => Path.Combine(Folder, "app", "mellowcap.exe");

    internal override string Source => source;

    // Print Screen only reaches Mellowcap while Windows' own "Print Screen opens screen capture" switch is on.
    internal override Chord Capture { get; } = new(Keys.S, Keys.LWin, Keys.ShiftKey);

    internal override Chord? CaptureScreen => null;

    internal override Chord Record { get; } = new(Keys.R, Keys.LWin, Keys.ShiftKey);

    internal override int CountdownSeconds => 3;

    internal override bool SwallowUnhandled => true;

    internal override string Differences =>
        "saves lossless PNG; copies to the clipboard history; full-screen capture only through a toolbar button in the " +
        "selection (all monitors), so there is no screen scenario; records with a 3 s countdown and a toolbar button to stop";

    protected override void Install()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Executable)!);
        Directory.CreateDirectory(Data);
        File.Copy(source, Executable, overwrite: true);
    }

    internal override void Configure(bool hdrRecording) => File.WriteAllText(Path.Combine(Data, "settings.ini"), $"""
        auto_copy=true
        auto_save_shots=true
        hdr_shots=true
        auto_save_recordings=true
        hdr_recordings={(hdrRecording ? "true" : "false")}
        take_over_shortcuts=true
        print_key=true
        record_mic=false
        record_audio=true
        shots_folder={ScreenshotFolder}
        recordings_folder={RecordingFolder}
        shape=0

        """);

    internal override ProcessStartInfo StartInfo()
    {
        ProcessStartInfo info = base.StartInfo();
        info.Arguments = "--background";
        info.Environment["MELLOWCAP_DATA"] = Data;
        return info;
    }

    internal override ProcessStartInfo ExitInfo() => new(Executable, "--quit") { UseShellExecute = false };

    internal override void ConfirmRecording(InputDriver input) => input.Press(new Chord(Keys.Enter));

    /// <summary>Clicks the stop button of the recording toolbar, which sits at the top center of the monitor.</summary>
    internal override long StopRecording(InputDriver input, MonitorDetails monitor) => input.Click(new Point(
        monitor.Bounds.X + monitor.Bounds.Width / 2 - (int)MathF.Round(89 * monitor.Scale),
        monitor.Bounds.Y + (int)MathF.Round(38 * monitor.Scale)));
}
