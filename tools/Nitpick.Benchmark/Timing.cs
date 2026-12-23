using System.Diagnostics;

namespace Nitpick.Benchmark;

/// <summary>The one clock of all measurements: QueryPerformanceCounter, which Desktop Duplication also uses.</summary>
internal static class Timing
{
    internal static long Now => Stopwatch.GetTimestamp();

    internal static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    /// <summary>Polls until <paramref name="condition"/> returns a value, or returns null after the timeout.</summary>
    internal static T? Wait<T>(Func<T?> condition, TimeSpan timeout, CancellationToken abort, int pollMilliseconds = 2)
        where T : struct
    {
        long start = Now;
        while (true)
        {
            abort.ThrowIfCancellationRequested();
            if (condition() is { } result)
                return result;
            if (Milliseconds(start, Now) > timeout.TotalMilliseconds)
                return null;
            Thread.Sleep(pollMilliseconds);
        }
    }

    internal static void Sleep(TimeSpan time, CancellationToken abort)
    {
        if (abort.WaitHandle.WaitOne(time))
            abort.ThrowIfCancellationRequested();
    }
}
