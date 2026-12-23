namespace Nitpick.Benchmark;

/// <summary>What all measurements share.</summary>
internal sealed class Context(
    BenchmarkOptions options, MonitorDetails monitor, Fixture fixture, ScreenWatcher screen, ClipboardWatcher clipboard, InputGuard guard)
{
    private readonly Dictionary<ContentKind, (FixtureContent Content, float[] Reference)> _contents = [];

    internal BenchmarkOptions Options { get; } = options;

    internal MonitorDetails Monitor { get; } = monitor;

    internal Fixture Fixture { get; } = fixture;

    internal ScreenWatcher Screen { get; } = screen;

    internal ClipboardWatcher Clipboard { get; } = clipboard;

    internal InputGuard Guard { get; } = guard;

    internal InputDriver Input { get; } = new();

    internal CancellationToken Abort => Guard.Abort;

    /// <summary>A physical position of the measured monitor in desktop coordinates.</summary>
    internal Point Desktop(int x, int y) => new(Monitor.Bounds.X + x, Monitor.Bounds.Y + y);

    /// <summary>A fixture picture, and what the watched points show while nothing covers them.</summary>
    internal (FixtureContent Content, float[] Reference) Content(ContentKind kind)
    {
        if (!_contents.TryGetValue(kind, out (FixtureContent, float[]) entry))
        {
            var content = FixtureContent.Create(kind, Monitor, Options.GameFile);
            Rectangle[] stationary = content.Stationary();
            float[] reference =
            [
                .. stationary.Select(r =>
                {
                    float green = content.ScRgbAt(r.X + r.Width / 2, r.Y + r.Height / 2, null, stationary).G;

                    // Duplication of an SDR monitor returns sRGB values instead of linear ones.
                    return Monitor.IsHdr ? green : Verification.Srgb(green) / 255f;
                }),
                .. new float[8],
            ];
            entry = (content, reference);
            _contents[kind] = entry;
        }

        return entry;
    }

    /// <summary>Shows a picture and waits until nothing covers it, not even a notification.</summary>
    /// <returns>The reference of the watched points.</returns>
    internal (FixtureContent Content, float[] Reference) ShowClear(ContentKind kind, bool animated)
    {
        (FixtureContent content, float[] reference) = Content(kind);
        Fixture.Show(content, animated);
        _ = Timing.Wait<bool>(
            () => Screen.IsClear(Screen.Current.Values, reference) && !Screen.HasToast(Screen.Current.Values, reference) ? true : null,
            TimeSpan.FromSeconds(20),
            Abort,
            20)
            ?? throw new InvalidOperationException("The fixture stays covered. Is a window or notification in front of it?");
        return (content, reference);
    }

    /// <summary>Cancels a selection that is still on the screen.</summary>
    internal void CancelSelection(float[] reference)
    {
        if (!Screen.IsCovered(Screen.Current.Values, reference))
            return;
        Input.Press(new Chord(Keys.Escape));
        Thread.Sleep(500);
    }
}
