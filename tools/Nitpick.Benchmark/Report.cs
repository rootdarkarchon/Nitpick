using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Nitpick.Benchmark;

/// <summary>Writes the raw samples as JSON and their summary as Markdown.</summary>
internal sealed class Report(string folder)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly List<Sample> _samples = [];

    internal List<string> Facts { get; } = [];

    internal string Folder { get; } = Directory.CreateDirectory(folder).FullName;

    internal void Add(Sample sample)
    {
        _samples.Add(sample);
        Console.WriteLine($"{sample.App,-20} {sample.Category,-7} {sample.Scenario,-34} round {sample.Round + 1}: "
            + (sample.Failure is { } failure ? $"FAILED. {failure}" : Summary(sample)));

        // Kept current, so that a killed run still leaves its samples.
        File.WriteAllText(Path.Combine(Folder, "samples.json"), JsonSerializer.Serialize(new { Facts, Samples = _samples }, Indented));
    }

    internal string Write()
    {
        var text = new StringBuilder("# Benchmark\n\n");
        foreach (string fact in Facts)
            text.Append("- ").Append(fact).Append('\n');
        text.Append("""

            Times are milliseconds. "to..." counts from releasing the mouse button, or from the hotkey for the screen
            scenarios; "totalWithoutDrag" adds hotkey to selection. "Selection" times are those of the first presented
            frame that shows the change (one refresh). Each cell: median, 95th percentile, smallest–largest, number of
            samples. The first round is left out of these and shown after "first". Failed or wrong results are not
            times; they are listed at the end.

            """);
        string[] apps = [.. _samples.Select(s => s.App).Distinct()];
        foreach (var group in _samples.GroupBy(s => (s.Category, s.Scenario)).OrderBy(g => g.Key.Category, StringComparer.Ordinal))
        {
            text.Append($"\n## {group.Key.Category}: {group.Key.Scenario}\n\n| Measurement | {string.Join(" | ", apps)} |\n|---|{string.Concat(apps.Select(_ => "---|"))}\n");
            text.Append("| results ok / failed |");
            foreach (string app in apps)
                text.Append($" {group.Count(s => s.App == app && s.Failure is null)} / {group.Count(s => s.App == app && s.Failure is not null)} |");
            text.Append('\n');
            foreach (string note in group.SelectMany(s => s.Notes.Keys).Distinct())
            {
                text.Append($"| {note} |");
                foreach (string app in apps)
                    text.Append($" {string.Join(", ", group.Where(s => s.App == app && s.Notes.ContainsKey(note)).Select(s => s.Notes[note]).Distinct())} |");
                text.Append('\n');
            }

            foreach (string metric in group.SelectMany(s => s.Values.Keys).Distinct())
            {
                text.Append($"| {metric} |");
                foreach (string app in apps)
                    text.Append(' ').Append(Cell([.. group.Where(s => s.App == app && s.Failure is null && s.Values.ContainsKey(metric))], metric)).Append(" |");
                text.Append('\n');
            }
        }

        Sample[] failed = [.. _samples.Where(s => s.Failure is not null)];
        text.Append($"\n## Failures: {failed.Length} of {_samples.Count} samples\n\n");
        foreach (var group in failed.GroupBy(s => (s.App, s.Category, s.Scenario, s.Failure)))
            text.Append($"- {group.Key.App}, {group.Key.Category} {group.Key.Scenario}, {group.Count()}x: {group.Key.Failure}\n");
        string path = Path.Combine(Folder, "report.md");
        File.WriteAllText(path, text.ToString());
        return path;
    }

    private static string Cell(Sample[] samples, string metric)
    {
        double[] first = [.. samples.Where(s => s.Round == 0).Select(s => s.Values[metric])];
        double[] rest = [.. samples.Where(s => s.Round != 0).Select(s => s.Values[metric]).Order()];
        var cell = new StringBuilder();
        if (rest.Length > 0)
        {
            double median = rest.Length % 2 == 1 ? rest[rest.Length / 2] : (rest[rest.Length / 2 - 1] + rest[rest.Length / 2]) / 2;
            double high = rest[(int)Math.Ceiling(0.95 * rest.Length) - 1];
            cell.Append($"{Number(median)} (p95 {Number(high)}, {Number(rest[0])}–{Number(rest[^1])}, n={rest.Length})");
        }

        if (first.Length > 0)
            cell.Append($"{(cell.Length > 0 ? "; " : "")}first {string.Join('/', first.Select(Number))}");
        return cell.Length > 0 ? cell.ToString() : "–";
    }

    private static string Number(double value) =>
        value.ToString(Math.Abs(value) >= 100 ? "0" : Math.Abs(value) >= 10 ? "0.0" : "0.###", CultureInfo.InvariantCulture);

    private static string Summary(Sample sample) => string.Join(", ", sample.Values
        .Where(v => v.Key is "startToSelectionMs" or "privateMB" or "cpuMs" or "hotkeyToSelectionMs" or "toClipboardMs" or "toDoneMs"
            or "stopToPlayableMs" or "confirmToFirstFrameMs" or "clipboardMaxError" or "pictureError8" or "pictureErrorPq10")
        .Select(v => $"{v.Key} {Number(v.Value)}"));
}
