using System.Diagnostics;
using Nitpick.Capture;
using Nitpick.Editor;
using Nitpick.Imaging;
using SharpGen.Runtime;

namespace Nitpick.App;

/// <summary>Runs captures from command to saved files. All members belong to the UI thread.</summary>
/// <param name="openSettings">Shows the settings window. Can be called from any thread.</param>
internal sealed class CaptureService(
    HotkeyWindow clipboardOwner, Notifier notifier, SettingsService service, Action openSettings) : IDisposable
{
    private readonly GameLibrary _games = new();
    private GraphicsCaptureDevice _device = new();
    private Task _processing = Task.CompletedTask;
    private PixelRect? _lastRegion;
    private bool _capturing;

    /// <summary>The most recent capture of this session.</summary>
    internal EditableCapture? Last { get; private set; }

    internal void EditLast() => Last?.Open(notifier);

    /// <summary>Captures, copies, and saves. Does nothing while another capture is being taken.</summary>
    internal async Task RunAsync(CaptureCommand command, AppSettings settings, TimeSpan delay = default)
    {
        if (_capturing)
            return;

        _capturing = true;
        Shot? shot;
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay);
            shot = await TakeAsync(command, settings);
        }
        finally
        {
            _capturing = false;
        }

        if (shot is null)
            return;
        if (settings.PlaySound)
            PlaySound(settings.SoundFile);

        // One at a time, so the clipboard ends up with the newest capture.
        Task previous = _processing;
        _processing = ProcessAsync(previous, shot, settings);
        await _processing;

        // A 4K capture needs hundreds of megabytes, and the next one may be hours away. This runs here because
        // the images stay referenced until ProcessAsync has completed.
        MemoryCleaner.Clean();

        // If another capture is already running, that one does this when it is done.
        if (!_capturing)
            _device.FreeReleased();
    }

    /// <summary>Saves and copies a frame of a recording like a new capture, and opens it in the editor.</summary>
    /// <param name="game">The recorded game, or null.</param>
    internal async Task EditFrameAsync(LinearImage frame, GameIdentity? game, AppSettings settings)
    {
        Task previous = _processing;
        _processing = ProcessAsync(previous, new Shot(frame, game, InFullscreenGame: false, DateTime.Now), settings with { OpenEditor = true });
        await _processing;
    }

    public void Dispose() => _device.Dispose();

    /// <summary>A missing sound file must not prevent the capture from being saved.</summary>
    internal static void PlaySound(string file)
    {
        try
        {
            CaptureSound.Play(file);
        }
        catch (Exception exception)
        {
            Log.Write($"Sound failed: {exception.Message}");
        }
    }

    #region Taking the capture

    private async Task<Shot?> TakeAsync(CaptureCommand command, AppSettings settings)
    {
        if (await ChooseAreaAsync(command, settings) is not { } chosen)
            return null;

        MonitorFrame[] frames = chosen.Frames ?? await GrabAsync(chosen.Monitors, settings.IncludeCursor);
        return new Shot(DesktopCapture.Compose(chosen.Monitors, frames, chosen.Area), chosen.Game, chosen.InFullscreenGame, DateTime.Now);
    }

    /// <summary>
    /// Finds out what a command captures and lets the user draw a region if needed. Returns null if the user
    /// cancelled, or if another capture is being taken.
    /// </summary>
    internal async Task<ChosenArea?> ChooseRecordingAreaAsync(CaptureCommand command, AppSettings settings)
    {
        if (_capturing)
            return null;

        _capturing = true;
        try
        {
            return await ChooseAreaAsync(command, settings);
        }
        finally
        {
            _capturing = false;
        }
    }

    private async Task<ChosenArea?> ChooseAreaAsync(CaptureCommand command, AppSettings settings)
    {
        List<MonitorInfo> monitors = MonitorEnumerator.GetMonitors();
        ForegroundApp? app = ForegroundApp.Inspect(monitors);
        GameIdentity? game = _games.Identify(app, settings.Games);
        bool fullscreenGame = game is not null && app!.IsFullscreen;
        CaptureTarget target = CapturePlan.Choose(command, fullscreenGame, settings.FullScreenInGames, _lastRegion is not null);
        if (target == CaptureTarget.ActiveWindow && app is null)
            target = CaptureTarget.CursorMonitor;

        PixelRect? area = target switch
        {
            CaptureTarget.GameMonitor => MonitorAt(monitors, Center(app!.Bounds)).Bounds,
            CaptureTarget.CursorMonitor => MonitorAt(monitors, Cursor.Position).Bounds,
            CaptureTarget.ActiveWindow => VisiblePart(monitors, app!.Bounds),
            CaptureTarget.LastRegion => _lastRegion,
            _ => null,
        };

        await notifier.HideAsync();
        string decision = $"{command} -> {target}, app {app?.Executable ?? "none"}, fullscreen {app?.IsFullscreen}, game {game?.Name ?? "none"}";
        MonitorFrame[]? frames = null;
        if (area is null)
        {
            frames = await GrabAsync(monitors, settings.IncludeCursor);
            area = await RegionOverlay.SelectAsync(_device.Device, monitors, frames);
            if (area is null)
            {
                Log.Write($"{decision}, canceled");
                return null;
            }

            _lastRegion = area;
        }
        else
        {
            monitors = DesktopCapture.Covered(monitors, area.Value);
        }

        Log.Write($"{decision}, area {area}");

        // A region on the desktop next to a running game does not belong to the game.
        bool showsGame = game is not null && app!.Bounds.Contains(Center(area.Value));
        return new ChosenArea(area.Value, monitors, frames, showsGame ? game : null, showsGame ? app!.ProcessId : null, fullscreenGame);
    }

    private async Task<MonitorFrame[]> GrabAsync(List<MonitorInfo> monitors, bool includeCursor)
    {
        MonitorFrame[]? frames = null;
        try
        {
            frames = await Task.Run(() => new DesktopCapture(_device).CaptureMonitors(monitors, includeCursor: includeCursor));
        }
        catch (TimeoutException exception)
        {
            Log.Write($"Windows.Graphics.Capture failed: {exception.Message}");
        }
        catch (SharpGenException exception) when (_device.Device.DeviceRemovedReason.Failure)
        {
            // Driver updates and crashes remove the GPU device.
            Log.Write($"GPU device was removed: {exception.Message}");
            _device.Dispose();
            _device = new GraphicsCaptureDevice();
            frames = await Task.Run(() => new DesktopCapture(_device).CaptureMonitors(monitors, includeCursor: includeCursor));
        }

        if (frames is not null && !frames.All(IsBlack))
            return frames;

        // Exclusive fullscreen can bypass the first API. The second one sometimes still sees it.
        Log.Write("The capture is missing or black, trying Desktop Duplication.");
        MonitorFrame[] second = await Task.Run(() => new DesktopCapture(_device).CaptureMonitors(monitors, useDuplication: true));
        return second.All(IsBlack)
            ? throw new InvalidOperationException(Strings.BlackScreen)
            : second;
    }

    private static bool IsBlack(MonitorFrame frame)
    {
        ReadOnlySpan<Half> pixels = frame.Pixels;
        for (int i = 0; i < pixels.Length; i += LinearImage.Channels)
        {
            if (pixels[i] > Half.Zero || pixels[i + 1] > Half.Zero || pixels[i + 2] > Half.Zero)
                return false;
        }

        return true;
    }

    private static Point Center(PixelRect area) => new(area.X + area.Width / 2, area.Y + area.Height / 2);

    private static MonitorInfo MonitorAt(List<MonitorInfo> monitors, Point point) =>
        monitors.Find(m => m.Bounds.Contains(point)) ?? monitors[0];

    /// <summary>Cuts off parts of a window that are outside every monitor.</summary>
    private static PixelRect VisiblePart(List<MonitorInfo> monitors, PixelRect window) =>
        monitors.Select(m => m.Bounds.Intersect(window)).Where(part => !part.IsEmpty).Aggregate((a, b) => a.Union(b));

    #endregion

    #region Processing

    private async Task ProcessAsync(Task previous, Shot shot, AppSettings settings)
    {
        // The previous capture reports its own errors.
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);

        var watch = Stopwatch.StartNew();
        LinearImage image = shot.Image;
        ToneCurve curve = shot.Game is null ? settings.DesktopCurve : shot.Game.Curve ?? settings.GameCurve;
        (HdrContent content, ToneMapSettings tone, byte[] sdr, byte[] png) = await Task.Run(() =>
        {
            HdrContent found = HdrContent.Analyze(image);
            var mapping = new ToneMapSettings(curve, found.Peak);
            byte[] rendered = SdrRenderer.Render(image, mapping);
            return (found, mapping, rendered, CaptureFiles.EncodeForClipboard(image.Width, image.Height, rendered));
        });

        // Saving must still happen if another app blocks the clipboard.
        Exception? clipboardProblem = null;
        try
        {
            await ClipboardImage.SetAsync(clipboardOwner.Handle, image.Width, image.Height, sdr, png, keepInHistory: false);
        }
        catch (Exception exception)
        {
            clipboardProblem = exception;
            Log.Write($"Clipboard failed: {exception}");
        }

        long copied = watch.ElapsedMilliseconds;
        var editable = new EditableCapture(shot.Game?.Name, shot.Time, settings, new EditorSource(image, tone), service, openSettings);
        bool hasPq = false;
        if (settings.SaveAutomatically)
        {
            hasPq = await Task.Run(() => editable.WriteAsync(image, sdr));
            await Task.Run(() => CaptureFiles.WriteThumbnailAsync(AppPaths.Thumbnail, image.Width, image.Height, sdr));
        }

        Last = editable;
        Log.Write($"{image.Width}x{image.Height}, curve {curve}, HDR {content.IsHdr}, peak {content.Peak * image.SdrWhiteNits:0} nits, " +
            $"copied after {copied} ms, " + (editable.File is { } file ? $"saved after {watch.ElapsedMilliseconds} ms: {file}" : "not saved"));

        if (clipboardProblem is not null)
            notifier.ShowProblem(editable.IsSaved ? Strings.SavedNotCopied : Strings.NotCopied, clipboardProblem.Message);

        // The editor takes the focus from a fullscreen game, which can minimize it.
        if (settings.OpenEditor && (settings.OpenEditorInGames || !shot.InFullscreenGame))
            editable.Open(notifier);
        else if (settings.ShowNotification && clipboardProblem is null)
        {
            string title = hasPq
                ? Strings.FormatCapturedHdr(image.Width, image.Height)
                : Strings.FormatCaptured(image.Width, image.Height);
            notifier.ShowCapture(title, editable);
        }
    }

    #endregion

    /// <summary>A capture waiting to be processed.</summary>
    /// <param name="Game">The game it shows, or null.</param>
    /// <param name="InFullscreenGame">Whether a fullscreen game had the focus, even if the capture shows something else.</param>
    private sealed record Shot(LinearImage Image, GameIdentity? Game, bool InFullscreenGame, DateTime Time);
}
