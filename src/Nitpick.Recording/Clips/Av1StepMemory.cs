namespace Nitpick.Recording.Clips;

/// <summary>Remembers the step of the AV1 encoder, because finding it takes a noticeable time. Can be used from every thread.</summary>
internal sealed class Av1StepMemory(Func<Av1Step> find)
{
    private readonly Lock _lock = new();
    private volatile Av1Step? _last;

    /// <summary>The last answer, or null before the first one. Never waits.</summary>
    internal Av1Step? Last => _last;

    /// <summary>The last answer, even if it is not certain. Only the first call has to find it.</summary>
    internal Av1Step Get() => _last ?? Find(again: false);

    /// <summary>Finds the step unless it is certain already. Meanwhile, <see cref="Get"/> returns the last answer.</summary>
    internal void Confirm() => Find(again: true);

    private Av1Step Find(bool again)
    {
        lock (_lock)
        {
            if (_last is { } known && (known.IsCertain || !again))
                return known;
            return _last = find();
        }
    }
}
