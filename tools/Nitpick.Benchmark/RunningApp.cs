using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nitpick.Benchmark;

/// <summary>
/// A candidate app process. It belongs to a job that ends with the benchmark, so a killed benchmark leaves no
/// candidate running. Only ever one at a time.
/// </summary>
internal sealed class RunningApp : IDisposable
{
    private static readonly nint Job = CreateKillingJob();

    private readonly AppProfile _profile;

    private RunningApp(AppProfile profile, Process process, long started)
    {
        _profile = profile;
        Process = process;
        Started = started;
    }

    internal Process Process { get; }

    internal long Started { get; }

    internal static RunningApp Start(AppProfile profile)
    {
        OutputWatcher.Clear(profile.ScreenshotFolder);
        OutputWatcher.Clear(profile.RecordingFolder);
        long started = Timing.Now;
        Process process = Process.Start(profile.StartInfo())
            ?? throw new InvalidOperationException($"{profile.Name} did not start.");
        if (!AssignProcessToJobObject(Job, process.Handle))
            throw new InvalidOperationException($"{profile.Name} could not be tied to the benchmark.");
        return new RunningApp(profile, process, started);
    }

    /// <summary>Exits the app as its menu would. A candidate copy that does not follow is ended.</summary>
    public void Dispose()
    {
        if (!Process.HasExited)
        {
            using Process? request = Process.Start(_profile.ExitInfo());
            request?.WaitForExit(10_000);
            if (!Process.WaitForExit(15_000))
            {
                Console.WriteLine($"{_profile.Name} did not exit on request and was ended.");
                Process.Kill();
                Process.WaitForExit(5_000);
            }
        }

        Process.Dispose();

        // The next app must not find the hotkeys or the graphics memory still taken.
        Thread.Sleep(1000);
    }

    private static nint CreateKillingJob()
    {
        const uint killOnClose = 0x2000;
        const int extendedLimits = 9;
        nint job = CreateJobObject(0, null);
        var limits = new byte[144];
        BitConverter.TryWriteBytes(limits.AsSpan(16), killOnClose);
        if (job == 0 || !SetInformationJobObject(job, extendedLimits, limits, limits.Length))
            throw new InvalidOperationException("A job object for the candidates could not be created.");
        return job;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObject(nint security, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(nint job, int kind, byte[] information, int length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
}
