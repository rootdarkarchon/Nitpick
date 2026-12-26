using System.Diagnostics;
using Nitpick.Capture;
using Nitpick.Imaging;
using Nitpick.Recording;

namespace Nitpick.App;

/// <summary>Runs recordings from command to finished original. All members belong to the UI thread.</summary>
internal sealed class RecordingService(CaptureService captures, ClipLibrary library) : IDisposable
{
    /// <summary>A 4K recording needs about 10 MB per second.</summary>
    private const long FreeSpaceToStart = 2_000_000_000;

    private const long FreeSpaceToContinue = 1_000_000_000;

    private ScreenRecorder? _recorder;
    private Task _running = Task.CompletedTask;
    private bool _choosing;

    /// <summary>A recording started or ended.</summary>
    internal event Action? Changed;

    /// <summary>A recording is complete.</summary>
    internal event Action<RecordedClip>? Finished;

    internal bool IsRecording => _recorder is not null;

    /// <summary>Starts a recording, or stops the running one. Completes when that is done.</summary>
    internal async Task ToggleAsync(CaptureCommand command, AppSettings settings)
    {
        if (IsRecording)
        {
            await StopAsync();
            return;
        }

        if (_choosing)
            return;

        _choosing = true;
        Job? job;
        try
        {
            job = await PrepareAsync(command, settings);
        }
        finally
        {
            _choosing = false;
        }

        if (job is not null)
        {
            _running = RunAsync(job, settings);
            await _running;
        }
    }

    /// <summary>Stops the running recording and waits until its file is complete.</summary>
    internal Task StopAsync()
    {
        _recorder?.Stop();

        // Whoever started the recording reports its errors.
        return _running.ContinueWith(static _ => { }, TaskScheduler.Default);
    }

    public void Dispose() => _recorder?.Dispose();

    private async Task<Job?> PrepareAsync(CaptureCommand command, AppSettings settings)
    {
        // Usually done before the user has chosen.
        Task prepared = ScreenRecorder.PrepareAsync();
        if (await captures.ChooseRecordingAreaAsync(command, settings) is not { } chosen)
            return null;
        await prepared;

        MonitorInfo monitor = RecordingArea.ChooseMonitor(chosen.Monitors, chosen.Area);
        PixelRect area = RecordingArea.Fit(chosen.Area, monitor.Bounds);
        var clip = new RecordedClip
        {
            Game = chosen.Game?.Name,
            Time = DateTime.Now,
            SdrWhiteNits = monitor.SdrWhiteNits,
            Curve = chosen.Game is null ? settings.DesktopCurve : chosen.Game.Curve ?? settings.GameCurve,
        };
        return new Job(clip, monitor, area, chosen.GameProcessId, chosen.InFullscreenGame);
    }

    private async Task RunAsync(Job job, AppSettings settings)
    {
        RecordedClip clip = library.Prepare(job.Clip, settings.Recording.ScratchFolder);
        string folder = Path.GetDirectoryName(clip.File)!;
        if (FreeSpace.In(folder) < FreeSpaceToStart)
        {
            library.Discard(clip);
            throw new InvalidOperationException(Strings.FormatRecordingNeedsSpace(folder));
        }

        // Confirms the start even if the game hides the timer.
        if (job.InFullscreenGame && settings.PlaySound)
            CaptureService.PlaySound(settings.SoundFile);

        RecordingSettings recording = settings.Recording;
        SoundSource sound = recording.Sound == SoundSource.App && job.GameProcessId is null ? SoundSource.All : recording.Sound;
        TimeSpan? limit = recording.MaxMinutes == 0 ? null : TimeSpan.FromMinutes(recording.MaxMinutes);
        RecordingStatistics statistics;
        TimeSpan length;
        MemoryCleaner.BeginRecording();
        try
        {
            using var recorder = new ScreenRecorder(new RecordingOptions(
                job.Monitor, job.Area, recording.FramesPerSecond, recording.IncludeCursor, sound, job.GameProcessId, recording.Microphone, clip.Curve), clip.File);
            _recorder = recorder;
            Changed?.Invoke();
            using RecordingIndicator? indicator = Show(job, recorder, recording, limit);
            using Process? game = StopWithGame(job.GameProcessId, recorder);
            using System.Windows.Forms.Timer watchdog = StopAtLimits(limit, folder, recorder);
            statistics = await recorder.Completion;
            length = recorder.Elapsed;
        }
        catch
        {
            library.Discard(clip);
            throw;
        }
        finally
        {
            _recorder = null;
            MemoryCleaner.EndRecording();
            Changed?.Invoke();
        }

        Log.Write($"Recorded {job.Area.Width}x{job.Area.Height}, {recording.FramesPerSecond} fps, sound {sound}, microphone {recording.Microphone}, " +
            $"{statistics}: {clip.File}");
        if (settings.PlaySound)
            CaptureService.PlaySound(settings.SoundFile);
        Finished?.Invoke(library.Add(clip, length));
    }

    /// <summary>Ends the recording with the game, so it does not continue with the desktop.</summary>
    private static Process? StopWithGame(int? processId, ScreenRecorder recorder)
    {
        if (processId is not { } id)
            return null;

        try
        {
            Process process = Process.GetProcessById(id);
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => recorder.Stop();
            return process;
        }
        catch (Exception exception)
        {
            // Protected games refuse access. The user can still stop the recording.
            Log.Write($"The recording will not stop with the game: {exception.Message}");
            return null;
        }
    }

    private static RecordingIndicator? Show(Job job, ScreenRecorder recorder, RecordingSettings settings, TimeSpan? limit)
    {
        if (!job.InFullscreenGame)
            return RecordingIndicator.OnDesktop(job.Area, job.Monitor, () => recorder.Elapsed, limit, recorder.Stop);
        return settings.TimerInGames ? RecordingIndicator.OverGame(job.Monitor, () => recorder.Elapsed, limit) : null;
    }

    /// <summary>Ends a forgotten recording, and one that would fill the drive while it can still be completed.</summary>
    private static System.Windows.Forms.Timer StopAtLimits(TimeSpan? limit, string folder, ScreenRecorder recorder)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 250, Enabled = true };
        timer.Tick += (_, _) =>
        {
            bool full = FreeSpace.In(folder) < FreeSpaceToContinue;
            if (!full && !(recorder.Elapsed >= limit))
                return;

            timer.Stop();
            Log.Write(full ? $"Stopping the recording because the drive of {folder} is almost full" : $"Stopping the recording at the limit of {limit}");
            recorder.Stop();
        };
        return timer;
    }

    /// <param name="Clip">What is known before the recording starts.</param>
    /// <param name="GameProcessId">The recorded game, or null.</param>
    private sealed record Job(RecordedClip Clip, MonitorInfo Monitor, PixelRect Area, int? GameProcessId, bool InFullscreenGame);
}
