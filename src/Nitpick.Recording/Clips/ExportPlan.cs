using Nitpick.Imaging;

namespace Nitpick.Recording.Clips;

/// <summary>The exact result a preset gives for one clip, shown before exporting.</summary>
/// <param name="AudioBitsPerSecond">0 without sound.</param>
/// <param name="EstimatedBytes">
/// Expected file size. With a size limit it is at or below the limit, unless the clip is too long to fit at any quality;
/// exporting such a clip can fail.
/// </param>
public sealed record ExportPlan(
    int Width,
    int Height,
    int FramesPerSecond,
    VideoCodec Codec,
    bool Hdr,
    int VideoBitsPerSecond,
    int AudioBitsPerSecond,
    long EstimatedBytes)
{
    /// <summary>The size that is encoded. Larger than the picture if the encoder needs black bars around it.</summary>
    public (int Width, int Height) Frame { get; init; } = (Width, Height);

    /// <summary>Whether players that show the whole frame show black bars.</summary>
    public bool HasBars => Frame != (Width, Height);

    /// <summary>
    /// Where the picture lies in the frame: in the middle, but at even positions, because every 2 by 2 pixels share one
    /// color.
    /// </summary>
    internal PixelRect Picture => new(((Frame.Width - Width) / 2) & ~1, ((Frame.Height - Height) / 2) & ~1, Width, Height);

    #region Thresholds

    // Bit rates come from the bits H.264 needs for each pixel of game footage, about 0.1 at 1080p60 for good quality.
    private const double GoodBitsPerPixel = 0.1;
    private const double SmallFactor = 0.5;
    private const double BestFactor = 1.4;

    // Share of H.264's bits the newer codecs need for the same picture.
    private const double HevcShare = 0.65;
    private const double Av1Share = 0.55;

    // Below this many H.264 bits per pixel, fast motion breaks up into blocks, and a smaller picture looks better.
    // At 30 fps consecutive frames differ more, so each needs more bits.
    private const double LeastBitsPerPixel = 0.04;
    private const double LeastBitsPerPixelAt30 = 0.05;

    // Shorter sides tried in order when a size limit does not allow the wanted one. 60 fps matters more for games than
    // resolution down to 720p; below that, halving the frame rate is the better trade.
    private const int LowestFullRateSide = 720;
    private static readonly int[] FullRateSides = [1440, 1080, 900, LowestFullRateSide];
    private static readonly int[] HalfRateSides = [540, 480];

    // Only tried after an export came out too large, when even these sides' bits are more than the clip can have.
    private static readonly int[] LastResortSides = [360, 240];

    // Share of a size limit left free, because rate control only meets its target on average. Missing the limit costs
    // a second encode. On noisy 4K material NVIDIA's H.264 ran over its target by 4% and its AV1 by 8%.
    private const double LimitMargin = 0.07;
    private const double Av1LimitMargin = 0.10;

    private const int LeastVideoBitsPerSecond = 100_000;
    private const int LimitedSoundBitsPerSecond = 128_000;
    private const int SoundBitsPerSecond = 192_000;

    #endregion

    /// <param name="findAv1Frame"><see cref="VideoDevice.FindAv1Frame(int, int)"/> of this PC.</param>
    public static ExportPlan Create(
        ClipInfo clip, ClipEdit edit, ExportPreset preset, Func<int, int, (int Width, int Height)?> findAv1Frame) =>
        Create(clip, edit, preset, findAv1Frame, 1);

    /// <param name="findAv1Frame"><see cref="VideoDevice.FindAv1Frame(int, int)"/> of this PC.</param>
    /// <param name="budgetShare">
    /// Below 1 to aim lower than the size limit, after an export came out too large. The content is then harder to
    /// encode than assumed, so it also needs more bits per pixel before a size is accepted.
    /// </param>
    internal static ExportPlan Create(
        ClipInfo clip, ClipEdit edit, ExportPreset preset, Func<int, int, (int Width, int Height)?> findAv1Frame, double budgetShare)
    {
        PixelRect crop = edit.Crop.Intersect(new PixelRect(0, 0, clip.Width, clip.Height));
        if (crop.IsEmpty)
            throw new ArgumentException("The crop lies outside the picture.", nameof(edit));

        int frameRate = Math.Min(clip.FramesPerSecond, preset.MaxFramesPerSecond);
        double seconds = Math.Max(1.0 / frameRate, (Clamp(edit.End) - Clamp(edit.Start)).TotalSeconds);

        bool wantsHdr = preset.KeepHdr && clip.IsHdr;
        VideoCodec codec = preset.Codec ?? VideoCodec.Av1;
        if (codec == VideoCodec.Av1 && findAv1Frame(clip.Width, clip.Height) is null)
            codec = wantsHdr ? VideoCodec.Hevc : VideoCodec.H264;
        bool hdr = wantsHdr && codec != VideoCodec.H264;
        bool hasSound = clip.HasSound && !edit.Mute;
        int shortSide = Math.Min(crop.Width, crop.Height);
        int wantedSide = Math.Min(shortSide, preset.MaxShortSide ?? shortSide);
        double share = codec switch
        {
            VideoCodec.Hevc => HevcShare,
            VideoCodec.Av1 => Av1Share,
            _ => 1,
        };

        if (preset.MaxMegabytes is not { } megabytes)
        {
            (int width, int height) = SizeFor(crop, codec, wantedSide);
            double factor = preset.Quality switch
            {
                ExportQuality.Small => SmallFactor,
                ExportQuality.Best => BestFactor,
                _ => 1,
            };
            int video = ToBitRate(GoodBitsPerPixel * factor * share * width * height * frameRate);
            return Plan(width, height, frameRate, video, hasSound ? SoundBitsPerSecond : 0);
        }

        int sound = hasSound ? LimitedSoundBitsPerSecond : 0;
        double limit = Math.Floor(megabytes * 1_000_000);
        double margin = codec == VideoCodec.Av1 ? Av1LimitMargin : LimitMargin;
        double pictureBytes = limit * (1 - margin) - ContainerBytes(seconds, frameRate, hasSound);
        double budget = (pictureBytes * 8 / seconds - sound) * budgetShare;

        (int Width, int Height, int Rate) chosen = default;
        foreach ((int side, int rate) in Candidates(wantedSide, frameRate, budgetShare < 1))
        {
            (int width, int height) = SizeFor(crop, codec, side);
            chosen = (width, height, rate);
            double least = rate > 30 ? LeastBitsPerPixel : LeastBitsPerPixelAt30;
            if (budget * budgetShare >= least * share * width * height * rate)
                break;
        }

        double best = GoodBitsPerPixel * BestFactor * share * chosen.Width * chosen.Height * chosen.Rate * budgetShare;
        ExportPlan plan = Plan(chosen.Width, chosen.Height, chosen.Rate, ToBitRate(Math.Min(budget, best)), sound);

        // Rounding must not put the estimate of a clip that fits above its limit.
        return budget >= LeastVideoBitsPerSecond ? plan with { EstimatedBytes = Math.Min(plan.EstimatedBytes, (long)limit) } : plan;

        TimeSpan Clamp(TimeSpan time) => TimeSpan.FromTicks(Math.Clamp(time.Ticks, 0, clip.Duration.Ticks));

        ExportPlan Plan(int width, int height, int rate, int video, int audio) => new(
            width, height, rate, codec, hdr, video, audio,
            (long)((video + (double)audio) * seconds / 8 + ContainerBytes(seconds, rate, audio > 0)))
        {
            // Black bars take next to no bits, so they change nothing else.
            Frame = codec == VideoCodec.Av1 && findAv1Frame(width, height) is { } frame ? frame : (width, height),
        };
    }

    /// <summary>Size of the parts of an MP4 file that are not picture or sound: a fixed header and an index entry each.</summary>
    internal static double ContainerBytes(double seconds, int frameRate, bool hasSound) =>
        4096 + seconds * (frameRate * 16 + (hasSound ? 47 * 8 : 0));

    private static int ToBitRate(double bitsPerSecond) => (int)Math.Clamp(bitsPerSecond, LeastVideoBitsPerSecond, 800_000_000);

    /// <summary>Sizes and frame rates from the wanted one downward.</summary>
    private static IEnumerable<(int Side, int Rate)> Candidates(int wantedSide, int frameRate, bool lastResort)
    {
        yield return (wantedSide, frameRate);
        foreach (int side in FullRateSides)
        {
            if (side < wantedSide)
                yield return (side, frameRate);
        }

        int halfRate = Math.Min(frameRate, 30);
        if (halfRate < frameRate)
            yield return (Math.Min(wantedSide, LowestFullRateSide), halfRate);
        foreach (int side in lastResort ? [.. HalfRateSides, .. LastResortSides] : HalfRateSides)
        {
            if (side < wantedSide)
                yield return (side, halfRate);
        }
    }

    /// <summary>
    /// Even output size with the crop's shape and at most the given shorter side, but never smaller than encoders accept.
    /// Only a crop below that size is enlarged.
    /// </summary>
    private static (int Width, int Height) SizeFor(PixelRect crop, VideoCodec codec, int shortSide)
    {
        int longestSide = codec == VideoCodec.H264 ? 4096 : 8192;
        double scale = Math.Min(1, (double)shortSide / Math.Min(crop.Width, crop.Height));
        scale = Math.Min(scale, (double)longestSide / Math.Max(crop.Width, crop.Height));
        scale = Math.Max(scale, Math.Max((double)RecordingArea.SmallestWidth / crop.Width, (double)RecordingArea.SmallestHeight / crop.Height));

        // Without resizing, an odd last row or column is cut off, so every other pixel stays exactly where it was.
        int width = scale == 1 ? crop.Width & ~1 : 2 * (int)Math.Round(crop.Width * scale / 2);
        int height = scale == 1 ? crop.Height & ~1 : 2 * (int)Math.Round(crop.Height * scale / 2);
        return (Math.Clamp(width, RecordingArea.SmallestWidth, longestSide), Math.Clamp(height, RecordingArea.SmallestHeight, longestSide));
    }
}
