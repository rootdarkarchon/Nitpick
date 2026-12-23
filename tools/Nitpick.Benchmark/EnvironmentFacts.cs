using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Nitpick.Benchmark;

/// <summary>The PC and the versions a report belongs to.</summary>
internal static class EnvironmentFacts
{
    internal static List<string> Collect(BenchmarkOptions options, List<MonitorDetails> monitors)
    {
        using RegistryKey? windows = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var facts = new List<string>
        {
            $"Date: {DateTime.Now:yyyy-MM-dd HH:mm}",
            $"Command: {options.CommandLine}",
            $"Windows: build {windows?.GetValue("CurrentBuild")}.{windows?.GetValue("UBR")} ({windows?.GetValue("DisplayVersion")})",
            $"Processor threads: {Environment.ProcessorCount}",
            $"Graphics: {Gpu.Description}",
            $"Power plan: {Output("powercfg", "/getactivescheme")}",
        };
        facts.AddRange(monitors.Select(m => $"Monitor {m}"));
        facts.Add($"Nitpick helper (elevated, forwards Nitpick's hotkeys): {(Process.GetProcessesByName("Nitpick.Helper").Length > 0 ? "running" : "not running")}");
        foreach (AppProfile app in options.Apps)
        {
            var version = FileVersionInfo.GetVersionInfo(app.Executable);
            string commit = app is MellowcapProfile
                ? Output("git", $"-C \"{Path.GetDirectoryName(app.Source)}\" log -1 --format=%H")
                : "";
            facts.Add($"{app.Name}: version {version.ProductVersion ?? version.FileVersion ?? "none"}"
                + $"{(commit.Length > 0 ? $", commit {commit}" : "")}, {Size(app):0.0} MB, {app.Source}");
            facts.Add($"{app.Name}: {app.Capture} to select{(app.CaptureScreen is null ? "" : $", {app.CaptureScreen} for the screen")}, {app.Record} to record; {app.Differences}");
        }

        return facts;
    }

    /// <summary>What Windows would do with a notification now, which a full-screen window can change.</summary>
    internal static string NotificationState() =>
        SHQueryUserNotificationState(out int state) == 0
            ? state switch
            {
                1 => "not present",
                2 => "busy (a full-screen window)",
                3 => "Direct3D full screen",
                4 => "presentation mode",
                5 => "notifications are shown",
                6 => "quiet time",
                _ => $"state {state}",
            }
            : "unknown";

    /// <summary>Megabytes of everything a build consists of, without runtimes installed on the PC.</summary>
    private static double Size(AppProfile app) =>
        (app is NitpickProfile
            ? Directory.EnumerateFiles(app.Source, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
            : new FileInfo(app.Source).Length) / 1e6;

    private static string Output(string program, string arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        string text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 ? text : "";
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
