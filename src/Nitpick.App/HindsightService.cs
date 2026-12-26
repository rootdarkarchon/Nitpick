using Microsoft.Win32;
using Nitpick.Capture;
using Nitpick.Recording;

namespace Nitpick.App;

/// <summary>
/// Hindsight: keeps the last moments of the fullscreen game that has the focus in memory, and saves them on request.
/// It pauses while the software of the graphics card does the same. All members belong to the UI thread.
/// </summary>
internal sealed class HindsightService : IDisposable
{
    /// <summary>How long the last moments of a closed game can still be saved, for example after it crashed.</summary>
    private const int KeepAfterGame = 60_000;

    private const long FreeSpaceToKeep = 1_000_000_000;

    private readonly SettingsService _settings;
    private readonly RecordingService _recordings;
    private readonly ClipLibrary _library;
    private readonly Notifier _notifier;
    private readonly GameLibrary _games = new();
    private readonly HindsightSwitch _switch = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private ForegroundHook? _hook;

    /// <summary>The window that was inspected last, and the game found there.</summary>
    private (nint, Imaging.PixelRect)? _inspected;
    private ActiveGame? _active;
    private bool _checking;

    private ScreenRecorder? _recorder;
    private AppSettings? _used;

    /// <summary>What the buffer shows, and when that game last had the focus.</summary>
    private ActiveGame? _kept;
    private ReplayBuffer? _buffer;
    private TimeSpan _length;
    private long _lastSeen;

    /// <summary>A game that cannot be recorded, so it is not tried again every second.</summary>
    private ActiveGame? _failed;
    private Task _saving = Task.CompletedTask;

    /// <summary>The other replay the user knows about already.</summary>
    private string? _announced;

    internal HindsightService(SettingsService settings, RecordingService recordings, ClipLibrary library, Notifier notifier)
    {
        _settings = settings;
        _recordings = recordings;
        _library = library;
        _notifier = notifier;
        _timer.Tick += (_, _) => Check();
        settings.Changed += ApplySettings;
        recordings.Changed += Check;
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;

        // Someone who always uses both must not be told at every start of Windows.
        _announced = OtherReplay.Find();
        ApplySettings();
    }

    /// <summary>A replay was saved.</summary>
    internal event Action<RecordedClip>? Finished;

    /// <summary>Whether Hindsight records games, or would if <see cref="Blocker"/> did not keep it from working.</summary>
    internal bool IsOn => _switch.IsOn;

    /// <summary>The replay function of another program that keeps Hindsight from working, or null.</summary>
    internal string? Blocker { get; private set; }

    /// <summary>How much <see cref="SaveAsync"/> would save now.</summary>
    internal TimeSpan Available
    {
        get
        {
            TimeSpan available = _buffer?.Available ?? TimeSpan.Zero;
            return available < _length ? available : _length;
        }
    }

    /// <summary>Turns Hindsight on or off until the game closes, or returns to the setting.</summary>
    internal void Toggle()
    {
        _switch.Toggle();
        ApplySwitch();
    }

    /// <summary>Saves the last moments of the current game, or of the previous one if no game has the focus.</summary>
    internal async Task SaveAsync()
    {
        if (!_saving.IsCompleted)
            return;

        if (_buffer is not { } buffer || Available == TimeSpan.Zero)
        {
            _notifier.ShowProblem(Strings.NothingToSaveYet, Strings.NothingToSaveYetDetail);
            return;
        }

        _saving = SaveAsync(buffer, _kept!, _settings.Current);
        await _saving;
    }

    /// <summary>Waits until a replay that is being saved is complete.</summary>
    internal Task FinishAsync() => _saving.ContinueWith(static _ => { }, TaskScheduler.Default);

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _timer.Dispose();
        _hook?.Dispose();
        _recorder?.Dispose();
        _buffer?.Dispose();
    }

    private async Task SaveAsync(ReplayBuffer buffer, ActiveGame game, AppSettings settings)
    {
        bool inGame = _active is not null;
        string folder = settings.Recording.ScratchFolder;
        RecordedClip clip = _library.Prepare(
            new RecordedClip
            {
                Game = game.Game.Name,
                Time = DateTime.Now - buffer.Available,
                SdrWhiteNits = game.Monitor.SdrWhiteNits,
                Curve = game.Game.Curve ?? settings.GameCurve,
            },
            folder);
        TimeSpan length;
        try
        {
            if (FreeSpace.In(folder) < buffer.Size + FreeSpaceToKeep)
                throw new InvalidOperationException(Strings.FormatNotEnoughSpace(folder));

            // At once, because it confirms which moment is saved.
            if (settings.PlaySound)
                CaptureService.PlaySound(settings.SoundFile);
            length = await buffer.SaveAsync(clip.File);
        }
        catch
        {
            _library.Discard(clip);
            throw;
        }

        Log.Write($"Hindsight saved {length.TotalSeconds:0.0} s of {game.Game.Name}: {clip.File}");
        if (inGame)
            ShowMessage(game.Monitor, HindsightText.Saved(length < _length ? length : _length));
        Finished?.Invoke(_library.Add(clip, length));
    }

    #region Following the game

    private void ApplySettings()
    {
        AppSettings settings = _settings.Current;
        if (settings.Recording != _used?.Recording || settings.Hindsight != _used.Hindsight)
            _recorder?.Stop();
        _switch.Automatic = settings.Hindsight.Automatic;
        ApplySwitch();
    }

    private void ApplySwitch()
    {
        if (!_switch.IsOn)
        {
            _recorder?.Stop();
            _announced = null;
            Blocker = null;
            _settings.UseHindsightKey(false);
            Release();
        }

        _timer.Enabled = _switch.NeedsGames;
        if (_switch.NeedsGames)
        {
            if (_hook is null)
            {
                // Before a game starts, because recorders are created on this thread.
                _ = ScreenRecorder.PrepareAsync();
                _hook = new ForegroundHook(Check);
            }

            Inspect();
        }
        else
        {
            _hook?.Dispose();
            _hook = null;
            _active = null;
        }
    }

    private void OnDisplaysChanged(object? sender, EventArgs e) => Inspect();

    /// <summary>Checks again even if the window is the same.</summary>
    private void Inspect()
    {
        _inspected = null;
        _failed = null;
        Check();
    }

    /// <summary>Starts or stops recording depending on what has the focus.</summary>
    private void Check()
    {
        // Starting a recorder calls into Windows, which can report a new focus before the call returns. A nested check
        // would not know about that recorder yet and start a second one. The timer catches up on what is skipped here.
        if (!_timer.Enabled || _checking)
            return;

        bool switched;
        _checking = true;
        try
        {
            switched = Follow();
        }
        finally
        {
            _checking = false;
        }

        if (switched)
        {
            Log.Write($"Hindsight is {(_switch.IsOn ? "on" : "off")} again after the game");
            ApplySwitch();
        }
    }

    /// <returns>Whether Hindsight was switched on or off because a game closed.</returns>
    private bool Follow()
    {
        if (_switch.IsOn)
            FindBlocker();
        FindGame();
        if (_active is not null && _active.ProcessId == _kept?.ProcessId)
            _lastSeen = Environment.TickCount64;
        else if (_kept is not null && Environment.TickCount64 - _lastSeen > KeepAfterGame && !GameProcess.IsRunning(_kept.ProcessId))
            Release();

        if (_switch.Update(_active?.ProcessId, hasContent: _kept is not null, GameProcess.IsRunning))
            return true;

        // The recorder calls this method again when it has ended.
        bool mayRecord = _switch.IsOn && Blocker is null && !_recordings.IsRecording;
        if (_recorder is not null)
        {
            if (_active != _kept || !mayRecord)
                _recorder.Stop();
        }
        else if (_active is not null && _active != _failed && mayRecord)
        {
            Record(_active, _settings.Current);
        }

        return false;
    }

    /// <summary>Two replays would encode everything twice, and both usually use the same key.</summary>
    private void FindBlocker()
    {
        string? blocker = OtherReplay.Find();
        _settings.UseHindsightKey(blocker is null);
        if (blocker == Blocker)
            return;

        Blocker = blocker;
        Log.Write(blocker is null ? "Hindsight continues" : $"Hindsight is paused by {blocker}");
        if (blocker is null)
            return;

        // Not over the game, because NVIDIA may stop its replay when a window is excluded from capture.
        Release();
        if (blocker != _announced)
            _notifier.ShowProblem(Strings.HindsightPaused, Strings.FormatHindsightPausedDetail(blocker));
        _announced = blocker;
    }

    private void FindGame()
    {
        (nint, Imaging.PixelRect) window = ForegroundApp.Peek();
        if (window == _inspected)
            return;

        _inspected = window;
        _active = null;
        List<MonitorInfo> monitors = MonitorEnumerator.GetMonitors();
        if (ForegroundApp.Inspect(monitors) is not { IsFullscreen: true } app)
            return;

        if (_games.Identify(app, _settings.Current.Games) is { Hindsight: true } game)
            _active = new ActiveGame(app.ProcessId, game, monitors.First(m => app.Bounds.Intersect(m.Bounds) == m.Bounds));
    }

    private async void Record(ActiveGame game, AppSettings settings)
    {
        bool isNew = game.ProcessId != _kept?.ProcessId;
        if (isNew || _length != settings.Hindsight.Length)
        {
            _buffer?.Dispose();
            _length = settings.Hindsight.Length;
            _buffer = new ReplayBuffer(_length);
        }

        _kept = game;
        _used = settings;
        _lastSeen = Environment.TickCount64;
        MemoryCleaner.BeginRecording();
        try
        {
            RecordingSettings recording = settings.Recording;
            var options = new RecordingOptions(
                game.Monitor, game.Monitor.Bounds, recording.FramesPerSecond, recording.IncludeCursor, recording.Sound, game.ProcessId, recording.Microphone,
                game.Game.Curve ?? settings.GameCurve);
            using var recorder = new ScreenRecorder(options, _buffer!);
            _recorder = recorder;
            Log.Write($"Hindsight follows {game.Game.Name}");
            if (isNew)
            {
                string key = settings.Hotkeys.SaveHindsight;
                ShowMessage(game.Monitor, key.Length == 0
                    ? Strings.HindsightIsOn
                    : HindsightText.Started(Hotkey.Parse(key), _length));
            }

            RecordingStatistics statistics = await recorder.Completion;
            Log.Write($"Hindsight paused: {statistics}");

            // For the next game, if the last answer was not certain.
            _ = ScreenRecorder.PrepareAsync();
        }
        catch (Exception exception)
        {
            _failed = game;
            Log.Write($"Hindsight failed for {game.Game.Name}: {exception}");
            _notifier.ShowProblem(Strings.HindsightStopped, exception.Message);
        }
        finally
        {
            _recorder = null;
            MemoryCleaner.EndRecording();
        }

        // The recorder also ends by itself when the resolution changes.
        _inspected = null;
        Check();
    }

    private void Release()
    {
        _buffer?.Dispose();
        _buffer = null;
        _kept = null;
    }

    private void ShowMessage(MonitorInfo monitor, string text)
    {
        if (_settings.Current.Hindsight.Messages)
            GameMessage.Show(monitor, text);
    }

    #endregion

    /// <summary>A fullscreen game with the focus.</summary>
    private sealed record ActiveGame(int ProcessId, GameIdentity Game, MonitorInfo Monitor);
}
