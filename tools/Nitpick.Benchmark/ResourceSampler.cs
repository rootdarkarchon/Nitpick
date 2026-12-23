using System.Diagnostics;

namespace Nitpick.Benchmark;

/// <summary>Follows one app's memory and CPU time, and the graphics card, while something is measured.</summary>
internal sealed class ResourceSampler : IDisposable
{
    private readonly Process _process;
    private readonly Thread _thread;
    private readonly TimeSpan _cpuBefore;
    private volatile bool _stopping;

    internal ResourceSampler(Process process)
    {
        _process = process;
        _cpuBefore = CpuTime(process);
        Before = Read(process);
        GpuBefore = Gpu.UsedMegabytes;
        Peak = Before;
        GpuPeak = GpuBefore;
        _thread = new Thread(Sample) { IsBackground = true };
        _thread.Start();
    }

    internal (double Private, double WorkingSet) Before { get; }

    internal (double Private, double WorkingSet) Peak { get; private set; }

    internal double? GpuBefore { get; }

    internal double? GpuPeak { get; private set; }

    private double EncoderSum { get; set; }

    private int EncoderCount { get; set; }

    internal double? EncoderPercent => EncoderCount > 0 ? EncoderSum / EncoderCount : null;

    /// <summary>Megabytes of private memory and working set.</summary>
    internal static (double Private, double WorkingSet) Read(Process process)
    {
        process.Refresh();
        return (process.PrivateMemorySize64 / 1048576.0, process.WorkingSet64 / 1048576.0);
    }

    internal static TimeSpan CpuTime(Process process)
    {
        process.Refresh();
        return process.TotalProcessorTime;
    }

    /// <summary>Stops sampling.</summary>
    /// <returns>Milliseconds of CPU time the app used since the start.</returns>
    internal double Stop()
    {
        Dispose();
        return (CpuTime(_process) - _cpuBefore).TotalMilliseconds;
    }

    public void Dispose()
    {
        _stopping = true;
        _thread.Join();
    }

    private void Sample()
    {
        for (int i = 0; !_stopping && !_process.HasExited; i++)
        {
            (double privateBytes, double workingSet) = Read(_process);
            Peak = (Math.Max(Peak.Private, privateBytes), Math.Max(Peak.WorkingSet, workingSet));

            // The card changes slowly compared with the process, and each query costs a driver call.
            if (i % 4 == 0 && Gpu.UsedMegabytes is { } used)
                GpuPeak = Math.Max(GpuPeak ?? 0, used);
            if (i % 20 == 0 && Gpu.EncoderPercent is { } encoder)
            {
                EncoderSum += encoder;
                EncoderCount++;
            }

            Thread.Sleep(5);
        }
    }
}
