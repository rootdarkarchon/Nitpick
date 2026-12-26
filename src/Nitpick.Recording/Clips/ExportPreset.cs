namespace Nitpick.Recording.Clips;

/// <summary>Named export settings. The user can change them and add more.</summary>
public sealed record ExportPreset
{
    public string Name { get; init; } = "";

    /// <summary>
    /// Null picks the most efficient codec this PC can encode: AV1, or without it HEVC for HDR and H.264 for SDR. These
    /// also replace a wanted AV1.
    /// </summary>
    public VideoCodec? Codec { get; init; }

    /// <summary>Largest file in megabytes (1,000,000 bytes), or null for no limit.</summary>
    public double? MaxMegabytes { get; init; }

    public ExportQuality Quality { get; init; } = ExportQuality.Good;

    /// <summary>
    /// Longest allowed shorter side in pixels, such as 1080, or null to keep the resolution. Exports with a size limit
    /// may become smaller than this.
    /// </summary>
    public int? MaxShortSide { get; init; }

    /// <summary>Highest frame rate, 30 or 60.</summary>
    public int MaxFramesPerSecond { get; init; } = 60;

    /// <summary>Keeps HDR when the recording has it. Ignored for <see cref="VideoCodec.H264"/>, which cannot store it.</summary>
    public bool KeepHdr { get; init; }

    public static IReadOnlyList<ExportPreset> Defaults { get; } =
    [
        new() { Name = "Discord, 20 MB", MaxMegabytes = 20, MaxShortSide = 1440 },
        new() { Name = "Discord Nitro Basic, 50 MB", MaxMegabytes = 50, MaxShortSide = 1440 },
        new() { Name = "Discord Nitro, 1 GB", MaxMegabytes = 1000 },
        new() { Name = "High quality", Quality = ExportQuality.Best },
        new() { Name = "HDR", Quality = ExportQuality.Best, KeepHdr = true },
        new() { Name = "Older devices, 20 MB (H.264)", Codec = VideoCodec.H264, MaxMegabytes = 20, MaxShortSide = 1080 },
    ];
}
