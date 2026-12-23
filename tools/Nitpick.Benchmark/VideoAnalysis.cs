using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Nitpick.Benchmark;

/// <summary>Reads a recording back with ffmpeg: its clock, its pacing, and how close its picture is to the known one.</summary>
internal static class VideoAnalysis
{
    /// <summary>A step of the clock above this means that a picture is missing at 60 frames per second.</summary>
    private const double DroppedAfterMilliseconds = 25;

    private const int ClockModulus = 1 << 24;

    /// <summary>Every this many frames the picture is compared.</summary>
    private const int PictureEvery = 30;

    internal static bool IsAvailable
    {
        get
        {
            try
            {
                Run("ffmpeg", ["-version"]);
                Run("ffprobe", ["-version"]);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Signed milliseconds from one clock value to another.</summary>
    internal static double ClockDifference(uint from, uint to)
    {
        int difference = (int)((to - from) & (ClockModulus - 1));
        return difference >= ClockModulus / 2 ? difference - ClockModulus : difference;
    }

    /// <returns>The clock value of the first recorded frame that shows the fixture.</returns>
    internal static uint? Analyze(Sample sample, string file, FixtureContent content)
    {
        using JsonDocument probe = JsonDocument.Parse(Run("ffprobe",
            ["-v", "error", "-show_entries", "stream=codec_type,codec_name,width,height,color_transfer:format=duration,size", "-of", "json", file]));
        JsonElement streams = probe.RootElement.GetProperty("streams");
        JsonElement video = streams.EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video");
        JsonElement format = probe.RootElement.GetProperty("format");
        int width = video.GetProperty("width").GetInt32();
        int height = video.GetProperty("height").GetInt32();
        bool isHdr = video.TryGetProperty("color_transfer", out JsonElement transfer) && transfer.GetString() == "smpte2084";
        double duration = double.Parse(format.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        double bytes = double.Parse(format.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
        sample.Notes["video"] = $"{video.GetProperty("codec_name").GetString()} {width}x{height} {(isHdr ? "HDR" : "SDR")}";
        sample.Values["hasSound"] = streams.EnumerateArray().Any(s => s.GetProperty("codec_type").GetString() == "audio") ? 1 : 0;
        sample.Set("lengthSeconds", duration);
        sample.Set("fileMB", bytes / 1e6);
        sample.Set("bitRateMbps", bytes * 8 / duration / 1e6);
        if (width != content.Width || height != content.Height)
        {
            sample.Fail($"The video is {width}x{height} instead of {content.Width}x{content.Height}.");
            return null;
        }

        double[] times =
        [
            .. System.Text.Encoding.ASCII.GetString(Run("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", file]))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => double.Parse(line.TrimEnd(','), CultureInfo.InvariantCulture))
                .Order(),
        ];

        Rectangle clock = FixtureContent.Clock;
        byte[] strips = Run("ffmpeg",
        [
            "-v", "error", "-i", file, "-map", "0:v:0", "-vf", $"crop={clock.Width}:{clock.Height}:{clock.X}:{clock.Y},format=gray",
            "-fps_mode", "passthrough", "-f", "rawvideo", "-",
        ]);
        int stripSize = clock.Width * clock.Height;
        uint?[] stamps =
        [
            .. Enumerable.Range(0, strips.Length / stripSize).Select(frame => Verification.ReadClock(
                (x, y) => strips[frame * stripSize + y * clock.Width + x] > 70, clock.Location, clock.Size)),
        ];
        sample.Values["frames"] = stamps.Length;
        sample.Values["unreadableFrames"] = stamps.Count(s => s is null);
        Pacing(sample, stamps, times);
        Picture(sample, file, content, isHdr);
        return stamps.FirstOrDefault(s => s is not null);
    }

    private static void Pacing(Sample sample, uint?[] stamps, double[] times)
    {
        int repeated = 0;
        int dropped = 0;
        var deviations = new List<double>();
        for (int i = 1; i < Math.Min(stamps.Length, times.Length); i++)
        {
            if (stamps[i - 1] is not { } previous || stamps[i] is not { } current)
                continue;

            double step = ClockDifference(previous, current);
            if (step == 0)
                repeated++;
            else if (step > DroppedAfterMilliseconds)
                dropped += (int)Math.Round(step / (1000.0 / 60)) - 1;
            deviations.Add(Math.Abs(step - (times[i] - times[i - 1]) * 1000));
        }

        if (deviations.Count == 0)
        {
            sample.Fail("No two frames in a row had a readable clock.");
            return;
        }

        deviations.Sort();
        sample.Values["repeatedFrames"] = repeated;
        sample.Values["droppedFrames"] = dropped;

        // How far the time between two frames of the file is from the time between the pictures they show.
        sample.Set("pacingErrorMeanMs", deviations.Average());
        sample.Set("pacingErrorP95Ms", deviations[(int)(0.95 * (deviations.Count - 1))]);
    }

    private static void Picture(Sample sample, string file, FixtureContent content, bool isHdr)
    {
        int width = content.Width;
        int height = content.Height;
        string convert = isHdr
            ? "scale=in_color_matrix=bt2020:in_range=tv:out_range=pc,format=rgb48le"
            : "scale=in_color_matrix=bt709:in_range=tv:out_range=pc,format=rgb24";
        byte[] frames = Run("ffmpeg",
        [
            "-v", "error", "-i", file, "-map", "0:v:0", "-vf", $@"select=not(mod(n\,{PictureEvery})),{convert}",
            "-fps_mode", "passthrough", "-f", "rawvideo", "-",
        ]);
        int bytesPerPixel = isHdr ? 6 : 3;
        int frameSize = width * height * bytesPerPixel;
        Rectangle[] stationary = content.Stationary();
        var errors = new List<double>();
        for (int start = 0; start + frameSize <= frames.Length; start += frameSize)
        {
            int offset = start;
            uint? stamp = Verification.ReadClock(
                isHdr
                    ? (x, y) => BitConverter.ToUInt16(frames, offset + (y * width + x) * 6 + 2) > 20_000
                    : (x, y) => frames[offset + (y * width + x) * 3 + 1] > 128,
                Point.Empty,
                new Size(width, height));
            if (stamp is null)
                continue;

            var rows = new (double Sum, int Count)[height / 4];
            Parallel.For(0, rows.Length, row =>
            {
                int y = row * 4 + 1;
                for (int x = 1; x < width; x += 4)
                {
                    int i = offset + (y * width + x) * bytesPerPixel;
                    double error = 0;
                    if (isHdr)
                    {
                        ReadOnlySpan<ushort> pixel = MemoryMarshal.Cast<byte, ushort>(frames.AsSpan(i, 6));
                        (float r, float g, float b) = Verification.ExpectedPq(content, x, y, stamp, stationary);
                        const double codes = 1023.0 / 65535;
                        error = (Math.Abs(pixel[0] * codes - r) + Math.Abs(pixel[1] * codes - g) + Math.Abs(pixel[2] * codes - b)) / 3;
                    }
                    else
                    {
                        (float r, float g, float b) = content.ScRgbAt(x, y, stamp, stationary);
                        (r, g, b) = (r / content.White, g / content.White, b / content.White);

                        // Brighter and out-of-gamut colors are mapped differently by each app.
                        if (content.Bgra is null && (MathF.Min(r, MathF.Min(g, b)) < 0 || MathF.Max(r, MathF.Max(g, b)) > 0.5f))
                            continue;
                        error = (Math.Abs(frames[i] - Verification.Srgb(r)) + Math.Abs(frames[i + 1] - Verification.Srgb(g))
                            + Math.Abs(frames[i + 2] - Verification.Srgb(b))) / 3.0;
                    }

                    rows[row].Sum += error;
                    rows[row].Count++;
                }
            });
            int count = rows.Sum(r => r.Count);
            if (count > 0)
                errors.Add(rows.Sum(r => r.Sum) / count);
        }

        if (errors.Count == 0)
        {
            sample.Fail("No frame could be compared.");
            return;
        }

        // The first frames can still show the selection, so they are reported apart.
        sample.Set("firstPictureError", errors[0]);
        double mean = errors.Skip(1).DefaultIfEmpty(errors[0]).Average();
        sample.Set(isHdr ? "pictureErrorPq10" : "pictureError8", mean);
        if (mean > (isHdr ? 24 : 8))
            sample.Fail($"The recorded picture is wrong: mean error {mean:0.#}.");
    }

    private static byte[] Run(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        Task<string> errors = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        return process.ExitCode == 0
            ? output.ToArray()
            : throw new InvalidOperationException($"{program} failed: {errors.GetAwaiter().GetResult().Trim()}");
    }
}
