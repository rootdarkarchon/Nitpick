using System.Globalization;
using Nitpick.Recording;
using Nitpick.Recording.Clips;

namespace Nitpick.Editor.Clips;

/// <summary>How the clip window writes times, sizes, and export results.</summary>
internal static class ClipText
{
    /// <summary>Minutes, seconds, and hundredths, such as <c>1:05.20</c>.</summary>
    internal static string Time(TimeSpan time) =>
        time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss\.ff" : @"m\:ss\.ff", CultureInfo.InvariantCulture);

    /// <summary>A file size in decimal units, which is what upload limits use.</summary>
    internal static string FileSize(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1e9:0.00} GB",
        >= 100_000_000 => $"{bytes / 1e6:0} MB",
        >= 100_000 => $"{bytes / 1e6:0.0} MB",
        _ => $"{Math.Ceiling(bytes / 1e3):0} kB",
    };

    internal static string Codec(VideoCodec codec) => codec switch
    {
        VideoCodec.H264 => "H.264",
        VideoCodec.Hevc => "HEVC",
        VideoCodec.Av1 => "AV1",
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
    };

    internal static string Describe(ExportPlan plan) =>
        Strings.FormatExportResult(
            plan.Width, plan.Height, plan.FramesPerSecond, Codec(plan.Codec) + (plan.Hdr ? " HDR" : ""), FileSize(plan.EstimatedBytes)) +
        (plan.HasBars ? $", {Strings.BlackBars}" : "");
}
