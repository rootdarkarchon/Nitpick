using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using Windows.UI.Notifications;

namespace Nitpick.Benchmark;

/// <summary>
/// Makes room for the run and undoes it: asks the installed Nitpick to exit and starts it again, and restores the
/// registry keys the apps write. What has to be undone is written to a state file first, so the next start can finish
/// it if this run is killed.
/// </summary>
internal sealed class Sandbox : IDisposable
{
    private const string NotifyIcons = @"Control Panel\NotifyIconSettings";

    private static readonly string StateFile = Path.Combine(Path.GetTempPath(), "nitpick-benchmark", "state.json");

    /// <summary>What Nitpick and Mellowcap write when they simply run.</summary>
    private static readonly string[] Keys =
    [
        @"Software\Classes\mellowcap",
        @"Software\Classes\AppUserModelId\Mellowcap.SnippingTool",
        @"Software\Classes\AppUserModelId\Nitpick",
        @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\Mellowcap.SnippingTool",
        @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\Nitpick",
    ];

    private readonly State _state;
    private readonly Action<string> _log;

    private Sandbox(State state, Action<string> log)
    {
        _state = state;
        _log = log;
    }

    private static string InstalledNitpick => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Nitpick.App\current\Nitpick.exe");

    /// <summary>What the run changed, for the report.</summary>
    internal List<string> Changes { get; } = [];

    /// <param name="work">The folder the candidates run from.</param>
    internal static Sandbox Enter(string work, Action<string> log)
    {
        RestoreLeftovers(log);
        Process[] running = [.. Process.GetProcessesByName("Nitpick")];
        foreach (Process process in running)
        {
            string path = process.MainModule?.FileName ?? "";
            if (!path.Equals(InstalledNitpick, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Another Nitpick is running from {path}. Exit it first.");
        }

        if (Process.GetProcessesByName("mellowcap").Length > 0)
            throw new InvalidOperationException("Mellowcap is running. Exit it first.");

        var state = new State(running.Length > 0, work, [.. Keys.Select(RegistryKeyState.Read)], HashUserSettings());
        Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
        File.WriteAllText(StateFile, JsonSerializer.Serialize(state));
        var sandbox = new Sandbox(state, log);
        if (running.Length > 0)
        {
            log("Asking the installed Nitpick to exit.");
            using Process request = Process.Start(new ProcessStartInfo(InstalledNitpick, "--exit") { UseShellExecute = false })!;
            if (!running.All(process => process.WaitForExit(30_000)))
            {
                File.Delete(StateFile);
                throw new InvalidOperationException("The installed Nitpick did not exit. It may be asking about unsaved work. Nothing was changed.");
            }
        }

        return sandbox;
    }

    /// <summary>Undoes what an earlier run that was killed left behind.</summary>
    internal static void RestoreLeftovers(Action<string> log)
    {
        if (!File.Exists(StateFile))
            return;
        log("Undoing what an earlier run left behind.");
        State state = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile))!;
        new Sandbox(state, log).Dispose();
    }

    public void Dispose()
    {
        foreach (RegistryKeyState before in _state.Registry)
        {
            if (before.DiffersFrom(RegistryKeyState.Read(before.Path)))
            {
                Changes.Add($@"HKCU\{before.Path}: {(before.Exists ? "changed, restored" : "created, removed")}");
                before.Restore();
            }
        }

        RemoveNotifyIcons();
        try
        {
            ToastNotificationManager.History.Clear("Mellowcap.SnippingTool");
            ToastNotificationManager.History.Clear("Nitpick");
        }
        catch (Exception exception)
        {
            // Without a registered sender there is no history to clear.
            _log($"Notification history was not cleared: {exception.Message}");
        }

        if (_state.UserSettings != HashUserSettings())
            _log(@"WARNING: settings.json or editor.json in %LOCALAPPDATA%\Nitpick changed during the run.");
        else
            Changes.Add(@"%LOCALAPPDATA%\Nitpick\settings.json and editor.json: unchanged (checked by hash)");

        if (_state.RestartNitpick && Process.GetProcessesByName("Nitpick").Length == 0)
        {
            _log("Starting the installed Nitpick again.");

            // Through Explorer, so it does not belong to the console or job of the benchmark.
            using Process? explorer = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{InstalledNitpick}\""));
        }

        File.Delete(StateFile);
    }

    /// <summary>Windows remembers every program that showed a tray icon.</summary>
    private void RemoveNotifyIcons()
    {
        using RegistryKey? icons = Registry.CurrentUser.OpenSubKey(NotifyIcons, writable: true);
        foreach (string name in icons?.GetSubKeyNames() ?? [])
        {
            string? path;
            using (RegistryKey? icon = icons!.OpenSubKey(name))
                path = icon?.GetValue("ExecutablePath") as string;
            if (path is not null && path.StartsWith(_state.Work, StringComparison.OrdinalIgnoreCase))
            {
                icons!.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                Changes.Add($@"HKCU\{NotifyIcons}\{name}: tray icon entry of a candidate, removed");
            }
        }
    }

    private static string HashUserSettings()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nitpick");
        return string.Join(';', new[] { "settings.json", "editor.json" }
            .Select(name => Path.Combine(folder, name))
            .Select(path => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "-"));
    }

    private sealed record State(bool RestartNitpick, string Work, List<RegistryKeyState> Registry, string UserSettings);
}
