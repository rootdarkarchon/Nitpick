namespace Nitpick.Benchmark;

/// <summary>One kind of screenshot to measure.</summary>
internal sealed record CaptureScenario(ContentKind Content, bool Animated, SelectionSize Size)
{
    internal string Name => $"{Content}-{(Animated ? "animated" : "static")}-{Size}".ToLowerInvariant();

    internal static List<CaptureScenario> Parse(string list)
    {
        CaptureScenario[] all =
        [
            .. from content in Enum.GetValues<ContentKind>()
               from animated in new[] { false, true }
               from size in Enum.GetValues<SelectionSize>()
               select new CaptureScenario(content, animated, size),
        ];
        var chosen = new List<CaptureScenario>();
        foreach (string pattern in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = pattern.ToLowerInvariant().Split('-');
            CaptureScenario[] matching =
                [.. all.Where(s => parts.Length == 3 && s.Name.Split('-').Zip(parts).All(p => p.Second == "*" || p.First == p.Second))];
            if (matching.Length == 0)
                throw new ArgumentException($"No scenario matches {pattern}.");
            chosen.AddRange(matching.Except(chosen));
        }

        return chosen;
    }
}
