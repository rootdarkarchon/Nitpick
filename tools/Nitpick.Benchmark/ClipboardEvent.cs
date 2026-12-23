namespace Nitpick.Benchmark;

/// <summary>An image arrived on the clipboard.</summary>
/// <param name="Time">When Windows reported the change.</param>
/// <param name="ReadTime">When the PNG had been read, or null without a PNG.</param>
/// <param name="Png">The PNG data.</param>
internal sealed record ClipboardEvent(long Time, long? ReadTime, byte[]? Png);
