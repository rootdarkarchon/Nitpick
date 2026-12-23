using System.Diagnostics;
using System.IO.Compression;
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
    private static readonly TimeSpan WarmUpDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WarmUpRetry = TimeSpan.FromMinutes(1);

    private readonly GameLibrary _games = new();
    private GraphicsCaptureDevice _device = new();
    private Task _processing = Task.CompletedTask;
    private Task _warmUp = Task.CompletedTask;
    private PixelRect? _lastRegion;
    private bool _capturing;

    /// <summary>Whether the capture path has run, so warming it up is pointless or no longer safe.</summary>
    private bool _isWarm;

    /// <summary>The most recent capture of this session.</summary>
    internal EditableCapture? Last { get; private set; }

    internal void EditLast() => Last?.Open(notifier);

    /// <summary>Captures, copies, and saves. Does nothing while another capture is being taken.</summary>
    internal async Task RunAsync(CaptureCommand command, AppSettings settings, TimeSpan delay = default)
    {
        if (_capturing)
            return;

        _capturing = true;
        _isWarm = true;
        Shot? shot;
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay);
            await _warmUp;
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
        _processing = ProcessAsync(previous, new Shot(frame, game, inFullscreenGame: false, DateTime.Now), settings with { OpenEditor = true });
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
        if (await ChooseAreaAsync(command, settings) is not var (chosen, frozen))
            return null;

        frozen ??= await GrabAsync(chosen.Monitors, settings.IncludeCursor);
        LinearImage image = await Task.Run(() => ReadArea(chosen, frozen));
        return new Shot(image, chosen.Game, chosen.InFullscreenGame, DateTime.Now);
    }

    /// <summary>Brings only the chosen area to memory, and releases the pictures on the GPU.</summary>
    private static LinearImage ReadArea(ChosenArea chosen, FrozenMonitor[] frozen)
    {
        MonitorFrame[] frames;
        try
        {
            frames = [.. frozen.Where(f => !f.Monitor.Bounds.Intersect(chosen.Area).IsEmpty).Select(f => f.Read(chosen.Area))];
        }
        finally
        {
            Release(frozen);
        }

        return DesktopCapture.Compose(chosen.Monitors, frames, chosen.Area);
    }

    private static void Release(FrozenMonitor[]? frozen)
    {
        foreach (FrozenMonitor monitor in frozen ?? [])
            monitor.Dispose();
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
        _isWarm = true;
        try
        {
            await _warmUp;
            if (await ChooseAreaAsync(command, settings) is not var (chosen, frozen))
                return null;

            Release(frozen);
            return chosen;
        }
        finally
        {
            _capturing = false;
        }
    }

    /// <summary>Also returns the pictures the user drew the area on, which the caller has to dispose.</summary>
    private async Task<(ChosenArea Area, FrozenMonitor[]? Frozen)?> ChooseAreaAsync(CaptureCommand command, AppSettings settings)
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
        FrozenMonitor[]? frozen = null;
        if (area is null)
        {
            var watch = Stopwatch.StartNew();
            frozen = await GrabAsync(monitors, settings.IncludeCursor);
            decision += $", frozen after {watch.ElapsedMilliseconds} ms by {string.Join(" and ", frozen.Select(f => f.Api))}";
            try
            {
                area = await RegionOverlay.SelectAsync(_device.Device, frozen);
            }
            catch
            {
                Release(frozen);
                throw;
            }

            if (area is null)
            {
                Release(frozen);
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
        return (new ChosenArea(area.Value, monitors, showsGame ? game : null, showsGame ? app!.ProcessId : null, fullscreenGame), frozen);
    }

    private async Task<FrozenMonitor[]> GrabAsync(List<MonitorInfo> monitors, bool includeCursor)
    {
        FrozenMonitor[] frozen;
        try
        {
            frozen = await Task.Run(() => ScreenGrabber.Grab(_device, monitors, includeCursor));
        }
        catch (SharpGenException exception) when (_device.Device.DeviceRemovedReason.Failure)
        {
            // Driver updates and crashes remove the GPU device.
            Log.Write($"GPU device was removed: {exception.Message}");
            _device.Dispose();
            _device = new GraphicsCaptureDevice();
            frozen = await Task.Run(() => ScreenGrabber.Grab(_device, monitors, includeCursor));
        }

        if (!await Task.Run(() => frozen.All(f => f.IsBlack)))
            return frozen;

        // Exclusive fullscreen can bypass one API. The other one sometimes still sees it.
        Log.Write($"The capture by {string.Join(" and ", frozen.Select(f => f.Api))} is black, trying the other way.");
        FrozenMonitor[]? second = null;
        try
        {
            second = await Task.Run(() => ScreenGrabber.Grab(_device, monitors, includeCursor, frozen));
            if (!await Task.Run(() => second.All(f => f.IsBlack)))
            {
                FrozenMonitor[] seen = second;
                second = null;
                return seen;
            }
        }
        catch (TimeoutException exception)
        {
            Log.Write($"The other way failed: {exception.Message}");
        }
        finally
        {
            Release(frozen);
            Release(second);
        }

        throw new InvalidOperationException(Strings.BlackScreen);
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
        (int width, int height, float white) = (shot.Image!.Width, shot.Image.Height, shot.Image.SdrWhiteNits);
        ToneCurve curve = shot.Game is null ? settings.DesktopCurve : shot.Game.Curve ?? settings.GameCurve;
        (HdrContent content, ToneMapSettings tone, byte[] sdr, byte[] png) = await Task.Run(() => Render(shot.Image!, curve));

        // Without HDR content the PNG holds the same picture, and the master image can be freed before the files are
        // encoded. The HDR file of the "always" setting still needs it.
        bool wantsPq = settings.SaveAutomatically && CaptureFiles.WantsPq(settings.PqFiles, content.IsHdr);
        LinearImage? pq = wantsPq ? shot.Image : null;
        StoredSource source = content.IsHdr
            ? StoredSource.Full(new EditorSource(shot.Image!, tone))
            : StoredSource.Png(png, tone, white);
        shot.Image = null;

        // Saving must still happen if another app blocks the clipboard.
        Exception? clipboardProblem = null;
        try
        {
            await ClipboardImage.SetAsync(clipboardOwner.Handle, width, height, sdr, png, keepInHistory: false);
        }
        catch (Exception exception)
        {
            clipboardProblem = exception;
            Log.Write($"Clipboard failed: {exception}");
        }

        long copied = watch.ElapsedMilliseconds;
        var editable = new EditableCapture(shot.Game?.Name, shot.Time, settings, source, service, openSettings);
        if (settings.SaveAutomatically)
        {
            await Task.Run(() => editable.WriteAsync(width, height, sdr, pq));
            pq = null;
            await Task.Run(() => CaptureFiles.WriteThumbnailAsync(AppPaths.Thumbnail, width, height, sdr));
        }

        Last = editable;
        Log.Write($"{width}x{height}, curve {curve}, HDR {content.IsHdr}, peak {content.Peak * white:0} nits, " +
            $"copied after {copied} ms, " + (editable.File is { } file ? $"saved after {watch.ElapsedMilliseconds} ms: {file}" : "not saved"));

        if (clipboardProblem is not null)
            notifier.ShowProblem(editable.IsSaved ? Strings.SavedNotCopied : Strings.NotCopied, clipboardProblem.Message);

        // The editor takes the focus from a fullscreen game, which can minimize it.
        if (settings.OpenEditor && (settings.OpenEditorInGames || !shot.InFullscreenGame))
            editable.Open(notifier);
        else if (settings.ShowNotification && clipboardProblem is null)
        {
            string title = wantsPq
                ? Strings.FormatCapturedHdr(width, height)
                : Strings.FormatCaptured(width, height);
            notifier.ShowCapture(title, editable);
        }
    }

    /// <summary>Tone maps an image and encodes the PNG for the clipboard.</summary>
    private static (HdrContent Content, ToneMapSettings Tone, byte[] Sdr, byte[] Png) Render(LinearImage image, ToneCurve curve)
    {
        HdrContent content = HdrContent.Analyze(image);
        var tone = new ToneMapSettings(curve, content.Peak);
        byte[] sdr = SdrRenderer.Render(image, tone);
        return (content, tone, sdr, CaptureFiles.EncodeForClipboard(image.Width, image.Height, sdr));
    }

    #endregion

    #region Warm-up

    /// <summary>
    /// Runs the capture path once without showing anything, some time after the start. The first capture would
    /// otherwise wait for Direct2D, DirectComposition, and the capture and encoding code to load.
    /// </summary>
    internal async Task WarmUpAsync()
    {
        await Task.Delay(WarmUpDelay);

        // A running game must not stutter.
        while (!_isWarm && _games.FindFullscreenGame(service.Current.Games) is not null)
            await Task.Delay(WarmUpRetry);
        if (_isWarm)
            return;

        // A capture that starts now waits for this, because both use the device.
        _isWarm = true;
        _warmUp = RunWarmUpAsync();
        await _warmUp;
    }

    /// <summary>A failure only costs time later, so it is logged and nothing else.</summary>
    private async Task RunWarmUpAsync()
    {
        try
        {
            List<MonitorInfo> monitors = MonitorEnumerator.GetMonitors();
            _games.Identify(ForegroundApp.Inspect(monitors), service.Current.Games);
            FrozenMonitor[] frozen = await GrabAsync(monitors, includeCursor: true);
            try
            {
                using (var graphics = new OverlayGraphics(_device.Device))
                {
                    // Drawing a selection with its size loads the text rendering, too.
                    PixelRect bounds = frozen[0].Monitor.Bounds;
                    var selection = new RegionSelection();
                    selection.Begin(new Point(bounds.X, bounds.Y));
                    selection.Move(new Point(bounds.X + 100, bounds.Y + 100));
                    new OverlayForm(graphics, frozen[0], selection).Dispose();
                }

                await Task.Run(() => WarmUpProcessing(frozen[0], service.Current.SdrFormat));
            }
            finally
            {
                Release(frozen);
            }

            // A capture that waits for this must not wait for the cleanup, and cleans up itself.
            if (!_capturing)
            {
                MemoryCleaner.Clean();
                _device.FreeReleased();
            }
        }
        catch (Exception exception)
        {
            Log.Write($"Warm-up failed: {exception}");
        }
    }

    /// <summary>Reads back and encodes a tiny picture. Nothing is written anywhere.</summary>
    private static async Task WarmUpProcessing(FrozenMonitor frozen, SdrFormat format)
    {
        const int size = 64;
        PixelRect bounds = frozen.Monitor.Bounds;
        var area = new PixelRect(bounds.X, bounds.Y, size, size);
        _ = DesktopCapture.Compose([frozen.Monitor], [frozen.Read(area)], area);

        var image = new LinearImage(size, size, 200);
        image.Pixels.AsSpan().Fill((Half)2);
        (_, _, byte[] sdr, _) = Render(image, ToneCurve.Balanced);
        using var stream = new MemoryStream();
        await CaptureFiles.WriteSdrAsync(stream, size, size, sdr, format);
        await JpegWriter.WriteAsync(stream, size, size, sdr);
        PngWriter.WritePq(stream, size, size, PqRenderer.Render(image), CompressionLevel.Optimal);
    }

    #endregion

    /// <summary>A capture waiting to be processed.</summary>
    /// <param name="game">The game it shows, or null.</param>
    /// <param name="inFullscreenGame">Whether a fullscreen game had the focus, even if the capture shows something else.</param>
    private sealed class Shot(LinearImage image, GameIdentity? game, bool inFullscreenGame, DateTime time)
    {
        /// <summary>Null once processing no longer needs it here, so it can be freed early.</summary>
        internal LinearImage? Image { get; set; } = image;

        internal GameIdentity? Game { get; } = game;

        internal bool InFullscreenGame { get; } = inFullscreenGame;

        internal DateTime Time { get; } = time;
    }
}
