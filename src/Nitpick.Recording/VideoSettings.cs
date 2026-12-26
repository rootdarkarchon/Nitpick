using Nitpick.Imaging;

namespace Nitpick.Recording;

/// <summary>How the pictures of a clip are encoded.</summary>
/// <param name="IsHdr">Writes 10-bit BT.2020 PQ instead of 8-bit BT.709. Not possible with <see cref="VideoCodec.H264"/>.</param>
/// <param name="BitsPerSecond">Average bit rate.</param>
public sealed record VideoSettings(VideoCodec Codec, int Width, int Height, int FramesPerSecond, bool IsHdr, int BitsPerSecond)
{
    /// <summary>
    /// The part of the frame that players should show, or null for all of it. Only written for <see cref="VideoCodec.Av1"/>,
    /// and many players show the rest anyway.
    /// </summary>
    public PixelRect? Picture { get; init; }

    /// <summary>Time from one frame to the next is this many units of 100 ns, rounded per frame so no drift accumulates.</summary>
    public TimeSpan TimeOf(long frame) => TimeSpan.FromTicks(frame * TimeSpan.TicksPerSecond / FramesPerSecond);
}
