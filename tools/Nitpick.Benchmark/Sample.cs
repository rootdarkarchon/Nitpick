namespace Nitpick.Benchmark;

/// <summary>One measurement.</summary>
/// <param name="Category">launch, idle, capture, or record.</param>
/// <param name="Scenario">What was captured, and whether it was the first, a later, or a rapid capture.</param>
internal sealed record Sample(string App, string Category, string Scenario, int Round)
{
    /// <summary>Why the result is wrong or missing. A wrong result counts as a failure, not a time.</summary>
    public string? Failure { get; set; }

    public Dictionary<string, double> Values { get; init; } = [];

    /// <summary>Facts that are not numbers to average, such as file names or codecs.</summary>
    public Dictionary<string, string> Notes { get; init; } = [];

    internal void Set(string name, double? value)
    {
        if (value is { } number && double.IsFinite(number))
            Values[name] = Math.Round(number, 3);
    }

    internal void Fail(string reason) => Failure = Failure is null ? reason : $"{Failure} {reason}";
}
