namespace Nitpick.Benchmark;

/// <summary>One kind of recording to measure.</summary>
/// <param name="Sound">Whether the benchmark plays a tone while recording. Apps record system sound either way.</param>
internal sealed record RecordScenario(ContentKind Content, bool Sound)
{
    internal string Name => $"{Content}-{(Sound ? "sound" : "quiet")}".ToLowerInvariant();

    internal static List<RecordScenario> Parse(string list)
    {
        RecordScenario[] all =
            [.. from content in Enum.GetValues<ContentKind>() from sound in new[] { false, true } select new RecordScenario(content, sound)];
        return
        [
            .. list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(name => all.FirstOrDefault(s => s.Name == name.ToLowerInvariant())
                    ?? throw new ArgumentException($"No recording scenario {name}.")),
        ];
    }
}
