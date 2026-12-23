namespace Nitpick.Benchmark;

/// <summary>Green values at the watched points of one presented frame.</summary>
/// <param name="Time">When the frame was presented, on the <see cref="Timing"/> clock.</param>
internal sealed record ScreenFrame(long Time, float[] Values);
