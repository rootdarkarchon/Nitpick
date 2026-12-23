namespace Nitpick.Benchmark;

/// <summary>What the fixture shows.</summary>
internal enum ContentKind
{
    /// <summary>An 8-bit window like a desktop: flat areas, text, gradients, and photo-like noise.</summary>
    Sdr,

    /// <summary>The same in a half-float window, with highlights far above SDR white.</summary>
    Hdr,

    /// <summary>A real HDR game capture, shown at its real brightness.</summary>
    Game,
}
