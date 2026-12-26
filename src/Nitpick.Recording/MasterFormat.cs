using Nitpick.Recording.Clips;

namespace Nitpick.Recording;

/// <summary>Chooses how recordings are stored until they are exported.</summary>
internal static class MasterFormat
{
    // What hardware encoders take: the limits of level 5.2, which 4K at 60 fps just fits.
    private const int LongestH264Side = 4096;
    private const int MostH264BlocksPerSecond = 2_073_600;
    private const int BlockSize = 16;

    /// <summary>
    /// Returns the best format this PC can also open again. Windows encodes HEVC with the driver of the graphics card, but
    /// decodes it only with an extension from the Microsoft Store that many PCs do not have.
    /// </summary>
    internal static VideoCodec Choose(int width, int height, int framesPerSecond) =>
        Choose(width, height, framesPerSecond, codec => VideoDevice.CanEncode(codec, width, height), VideoDevice.CanDecode);

    /// <summary>
    /// Finds out what <see cref="Choose(int, int, int)"/> may need and takes a noticeable time. Asks again if the last
    /// answer was not certain.
    /// </summary>
    internal static void Prepare() => Prepare(VideoDevice.CanEncode, VideoDevice.CanDecode, VideoDevice.ConfirmAv1Sizes);

    /// <inheritdoc cref="Prepare()"/>
    internal static void Prepare(Func<VideoCodec, bool> canEncode, Func<VideoCodec, bool> canDecode, Action confirmAv1Sizes)
    {
        // Only recordings that cannot be HEVC use AV1.
        if (!(canEncode(VideoCodec.Hevc) && canDecode(VideoCodec.Hevc)) && canDecode(VideoCodec.Av1))
            confirmAv1Sizes();
    }

    /// <inheritdoc cref="Choose(int, int, int)"/>
    internal static VideoCodec Choose(
        int width, int height, int framesPerSecond, Func<VideoCodec, bool> canEncode, Func<VideoCodec, bool> canDecode)
    {
        if (IsUsable(VideoCodec.Hevc))
            return VideoCodec.Hevc;
        if (IsUsable(VideoCodec.Av1))
            return VideoCodec.Av1;

        // An HEVC file that needs the extension is still better than no recording.
        return FitsH264(width, height, framesPerSecond) && IsUsable(VideoCodec.H264) ? VideoCodec.H264 : VideoCodec.Hevc;

        // Asking the encoder can take a noticeable time, so a format that cannot be opened again is ruled out first.
        bool IsUsable(VideoCodec codec) => canDecode(codec) && canEncode(codec);
    }

    private static bool FitsH264(int width, int height, int framesPerSecond)
    {
        int blocks = ((width + BlockSize - 1) / BlockSize) * ((height + BlockSize - 1) / BlockSize);
        return Math.Max(width, height) <= LongestH264Side && blocks * framesPerSecond <= MostH264BlocksPerSecond;
    }
}
