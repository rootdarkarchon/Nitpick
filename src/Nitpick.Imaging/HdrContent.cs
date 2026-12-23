using System.Runtime.CompilerServices;

namespace Nitpick.Imaging;

/// <summary>What an image contains beyond SDR.</summary>
/// <param name="IsHdr">Whether any pixel is brighter than SDR white or outside the sRGB gamut.</param>
/// <param name="Peak">Brightest channel value relative to SDR white, ignoring the top 0.01% of pixels.</param>
public readonly record struct HdrContent(bool IsHdr, float Peak)
{
    /// <summary>Allowance for half-float and blending error, about one 8-bit step at SDR white.</summary>
    private const float Tolerance = 0.01f;

    private const int BucketsPerUnit = 64;
    private const int BucketCount = 125 * BucketsPerUnit;

    public static HdrContent Analyze(LinearImage image)
    {
        var histogram = new long[BucketCount];
        bool outsideSdr = false;
        var gate = new Lock();

        Parallel.For(0, image.Height, () => (Counts: new long[BucketCount], Outside: false), (y, _, local) =>
        {
            local.Outside |= Count(image.Row(y), local.Counts);
            return local;
        }, local =>
        {
            lock (gate)
            {
                outsideSdr |= local.Outside;
                for (int i = 0; i < BucketCount; i++)
                    histogram[i] += local.Counts[i];
            }
        });

        long ignored = (long)image.Width * image.Height / 10_000;
        int bucket = BucketCount - 1;
        for (long seen = histogram[bucket]; seen <= ignored && bucket > 0; seen += histogram[bucket])
            bucket--;

        // The bucket's lower edge keeps SDR white at exactly 1.0, so SDR-only images are never compressed.
        return new HdrContent(outsideSdr, bucket / (float)BucketsPerUnit);
    }

    /// <summary>Adds a row's pixels to the histogram.</summary>
    /// <returns>Whether any of them is beyond SDR.</returns>
    /// <remarks>
    /// Compiled with full optimization at once: the runtime would otherwise first profile the loop with counters that
    /// all threads share, which made an early call take about 70 ms instead of 4.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool Count(ReadOnlySpan<Half> row, long[] counts)
    {
        bool outside = false;
        for (int i = 0; i < row.Length; i += LinearImage.Channels)
        {
            float r = (float)row[i], g = (float)row[i + 1], b = (float)row[i + 2];
            float max = MathF.Max(r, MathF.Max(g, b));
            outside |= max > 1f + Tolerance || MathF.Min(r, MathF.Min(g, b)) < -Tolerance;
            counts[Math.Clamp((int)(max * BucketsPerUnit), 0, BucketCount - 1)]++;
        }

        return outside;
    }
}
