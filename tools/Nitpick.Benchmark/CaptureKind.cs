namespace Nitpick.Benchmark;

/// <summary>What happened before a capture.</summary>
internal enum CaptureKind
{
    /// <summary>The first one since the app started.</summary>
    First,

    /// <summary>A while after the previous one, when its notification is long gone.</summary>
    Later,

    /// <summary>Right after the previous one was saved, while its notification is still visible.</summary>
    Rapid,
}
