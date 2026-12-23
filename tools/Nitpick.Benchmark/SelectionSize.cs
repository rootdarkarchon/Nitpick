namespace Nitpick.Benchmark;

/// <summary>How much is captured.</summary>
internal enum SelectionSize
{
    /// <summary>A dragged rectangle of 1200x800.</summary>
    Region,

    /// <summary>The whole monitor, dragged.</summary>
    Full,

    /// <summary>The whole monitor with the app's own hotkey, if it has one.</summary>
    Screen,
}
