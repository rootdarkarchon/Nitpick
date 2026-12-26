namespace Nitpick.Recording.Clips;

/// <summary>What the sizes of AV1 videos must be multiples of.</summary>
/// <param name="IsCertain">Whether the encoder confirmed it.</param>
internal sealed record Av1Step(int Width, int Height, bool IsCertain)
{
    internal bool Fits(int width, int height) => width % Width == 0 && height % Height == 0;

    /// <summary>The smallest size with this step that a picture fits into.</summary>
    internal (int Width, int Height) FrameFor(int width, int height) =>
        ((width + Width - 1) / Width * Width, (height + Height - 1) / Height * Height);
}
