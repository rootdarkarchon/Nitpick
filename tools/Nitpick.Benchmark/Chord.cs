namespace Nitpick.Benchmark;

/// <summary>A hotkey: the keys held down, then the key that triggers it.</summary>
internal sealed record Chord(Keys Key, params Keys[] Modifiers)
{
    public override string ToString() => string.Join('+', Modifiers.Append(Key));
}
