namespace Nitpick.Benchmark;

/// <summary>How far a picture is from the known one. The unit depends on the comparison.</summary>
/// <param name="Compared">Share of pixels that have a known value.</param>
/// <param name="Bad">The area of pixels beyond the limit, empty if there are none.</param>
internal sealed record PictureError(double Mean, double Max, double Compared, Rectangle Bad);
