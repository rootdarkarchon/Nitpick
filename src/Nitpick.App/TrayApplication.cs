using Nitpick.Editor;

namespace Nitpick.App;

/// <summary>The resident app: tray icon and commands.</summary>
internal sealed class TrayApplication : ApplicationContext
{
    private readonly SynchronizationContext _ui = SynchronizationContext.Current!;
    private readonly HotkeyWindow _hotkeys = new();
    private readonly Notifier _notifier = new();
    private readonly CaptureService _captures;
    private readonly RecordingService _recordings;
    private readonly HindsightService _hindsight;
    private readonly ClipService _clips;
    private readonly NotifyIcon _icon;
    private readonly SettingsService _settings;
    private readonly UpdateService _updates;
    private readonly GameLibrary _games = new();
    private readonly Icon _normalIcon = AppIcon.LoadTrayIcon();
    private readonly Icon _recordingIcon = AppIcon.CreateRecordingIcon();

    /// <param name="isUpdated">Whether this is the first start of a new version.</param>
    internal TrayApplication(bool isUpdated)
    {
        _settings = new SettingsService(_hotkeys, _notifier);
        _captures = new CaptureService(_hotkeys, _notifier, _settings, OpenSettings);
        var library = new ClipLibrary(AppPaths.Recordings);
        _recordings = new RecordingService(_captures, library);
        _recordings.Changed += ShowRecordingState;
        _hotkeys.Pressed += command => Capture(command);
        _hotkeys.ExitRequested += Exit;
        _icon = new NotifyIcon
        {
            Icon = _normalIcon,
            Text = "Nitpick",
            ContextMenuStrip = CreateMenu(),
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                Capture(_recordings.IsRecording ? CaptureCommand.Record : CaptureCommand.Region);
        };

        _clips = new ClipService(library, _captures, _settings, _notifier, OpenSettings);
        _recordings.Finished += _clips.ShowNew;
        _hindsight = new HindsightService(_settings, _recordings, library, _notifier);
        _hindsight.Finished += _clips.ShowNew;
        _updates = new UpdateService(_settings, _notifier, MayNotify, MayRestartAsync, ExitAsync);
        if (HotkeyHelper.IsOutdated)
            _notifier.ShowOutdatedHelper(UpdateHelperAsync);
        else if (isUpdated)
            _notifier.ShowUpdated(UpdateService.Version);
        else
            _clips.ShowUnsaved();
        if (_settings.IsFirstStart && PrintScreenKey.OpensSnippingTool)
            _ui.Post(_ => OfferPrintScreen(), null);
        WarmUp();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _updates.Dispose();
            _settings.Dispose();
            _icon.Dispose();
            _normalIcon.Dispose();
            _recordingIcon.Dispose();
            _hindsight.Dispose();
            _clips.Dispose();
            _recordings.Dispose();
            _captures.Dispose();
            _hotkeys.Dispose();
        }

        base.Dispose(disposing);
    }

    #region Commands

    private async void WarmUp()
    {
        try
        {
            await _captures.WarmUpAsync();
        }
        catch (Exception exception)
        {
            Log.Write($"Warm-up failed: {exception}");
        }
    }

    /// <summary>Runs a capture and reports any failure, because nobody else observes it.</summary>
    private async void Capture(CaptureCommand command, TimeSpan delay = default)
    {
        try
        {
            switch (command)
            {
                case CaptureCommand.EditLast:
                    _captures.EditLast();
                    break;
                case CaptureCommand.Record or CaptureCommand.RecordRegion or CaptureCommand.RecordScreen:
                    await _recordings.ToggleAsync(command, _settings.Current);
                    break;
                case CaptureCommand.SaveHindsight:
                    await _hindsight.SaveAsync();
                    break;
                default:
                    await _captures.RunAsync(command, _settings.Current, delay);
                    break;
            }
        }
        catch (Exception exception)
        {
            Log.Write($"{command} failed: {exception}");
            _notifier.ShowProblem(Strings.CaptureFailed, exception.Message);
        }
    }

    private async void Exit() => await ExitAsync();

    /// <summary>Exits unless the user wants to keep a window with unsaved work open.</summary>
    /// <param name="last">Runs when it is certain that the app exits.</param>
    private async Task ExitAsync(Action? last = null)
    {
        // This can open the clip editor with one more recording.
        await _recordings.StopAsync();
        await _hindsight.FinishAsync();
        if (!await EditorLauncher.CloseAllAsync())
            return;

        last?.Invoke();
        ExitThread();
    }

    private bool MayNotify() => !_recordings.IsRecording && _games.FindFullscreenGame(_settings.Current.Games) is null;

    /// <summary>What Hindsight has kept would be lost, too.</summary>
    private async Task<bool> MayRestartAsync() =>
        MayNotify() && _hindsight.Available == TimeSpan.Zero && !await EditorLauncher.IsInUseAsync();

    private async void Update()
    {
        try
        {
            await _updates.InstallAsync();
        }
        catch (Exception exception)
        {
            Log.Write($"Updating failed: {exception}");
            _notifier.ShowProblem(Strings.UpdateFailed, exception.Message);
        }
    }

    private async Task UpdateHelperAsync()
    {
        if (await HotkeyHelper.InstallAsync(install: true) is { } problem)
            _notifier.ShowProblem(Strings.HelperNotUpdated, problem);
    }

    private void ShowRecordingState()
    {
        _icon.Icon = _recordings.IsRecording ? _recordingIcon : _normalIcon;
        _icon.Text = _recordings.IsRecording ? Strings.IsRecording : "Nitpick";
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            Log.Write($"Menu command failed: {exception}");
            _notifier.ShowProblem(Strings.DidNotWork, exception.Message);
        }
    }

    private TrayMenu CreateMenu()
    {
        var delayed = new TrayMenuItem("", "\uE916", () =>
            Capture(CaptureCommand.Region, TimeSpan.FromSeconds(_settings.Current.DelaySeconds)));
        var editLast = new TrayMenuItem(Strings.EditLastCapture, "\uE70F", () => Capture(CaptureCommand.EditLast));
        var recordRegion = new TrayMenuItem(Strings.RecordRegion, "\uE714", () => Capture(CaptureCommand.RecordRegion));
        var recordScreen = new TrayMenuItem(Strings.RecordScreen, "\uE7F4", () => Capture(CaptureCommand.RecordScreen));
        var stopRecording = new TrayMenuItem(Strings.StopRecording, "\uE71A", () => Capture(CaptureCommand.Record), ThemeColors.Red);
        var openClips = new TrayMenuItem(Strings.OpenClipEditor, "\uE8B2", () => Try(() => _clips.Open()));
        var saveHindsight = new TrayMenuItem("", "\uE74E", () => Capture(CaptureCommand.SaveHindsight));
        var toggleHindsight = new TrayMenuItem("", "\uE81C", () => Try(_hindsight.Toggle));
        var update = new TrayMenuItem("", "\uE896", Update);
        var menu = new TrayMenu();
        menu.Items.AddRange(
        [
            new TrayMenuItem(Strings.CaptureRegion, "\uF407", () => Capture(CaptureCommand.Region)),
            new TrayMenuItem(Strings.CaptureScreen, "\uE740", () => Capture(CaptureCommand.Screen)),
            delayed,
            new ToolStripSeparator(),
            recordRegion,
            recordScreen,
            stopRecording,
            openClips,
            new ToolStripSeparator(),
            saveHindsight,
            toggleHindsight,
            new ToolStripSeparator(),
            editLast,
            new TrayMenuItem(Strings.OpenScreenshotsFolder, "\uE8B9", () => Try(() => Shell.OpenFolder(_settings.Current.Folder))),
            new TrayMenuItem(Strings.OpenVideosFolder, "\uE8B7", () => Try(() => Shell.OpenFolder(_settings.Current.Recording.Folder))),
            new ToolStripSeparator(),
            update,
            new TrayMenuItem(Strings.Settings, "\uE713", OpenSettings),
            new TrayMenuItem(Strings.Exit, "\uE7E8", Exit),
        ]);
        menu.Opening += (_, _) =>
        {
            update.Visible = _updates.NewVersion is not null;
            update.Text = Strings.FormatUpdateTo(_updates.NewVersion);
            delayed.Text = _settings.Current.DelaySeconds == 1
                ? Strings.CaptureRegionInOneSecond
                : Strings.FormatCaptureRegionDelayed(_settings.Current.DelaySeconds);
            editLast.Enabled = _captures.Last is not null;
            recordRegion.Visible = recordScreen.Visible = !_recordings.IsRecording;
            stopRecording.Visible = _recordings.IsRecording;
            TimeSpan available = _hindsight.Available;
            saveHindsight.Visible = _hindsight.IsOn;
            saveHindsight.Enabled = available > TimeSpan.Zero;
            saveHindsight.Text = _hindsight.Blocker is { } blocker
                ? Strings.FormatPausedWhile(blocker)
                : HindsightText.Save(saveHindsight.Enabled ? available : _settings.Current.Hindsight.Length);
            toggleHindsight.Text = (_hindsight.IsOn, _settings.Current.Hindsight.Automatic) switch
            {
                (true, true) => Strings.HindsightOffOnce,
                (false, false) => Strings.HindsightOnOnce,
                (true, false) => Strings.HindsightOff,
                (false, true) => Strings.HindsightOn,
            };
            openClips.Enabled = _clips.Count > 0;
            openClips.Text = _clips.Count > 0 ? Strings.FormatOpenClipEditorCount(_clips.Count) : Strings.OpenClipEditor;
        };
        return menu;
    }

    /// <summary>Can be called from any thread, because the editor has a settings button.</summary>
    private void OpenSettings() => EditorLauncher.Post(() => SettingsWindow.Open(_settings, _updates), exception =>
    {
        Log.Write($"Settings window: {exception}");
        _ui.Post(_ => _notifier.ShowProblem(Strings.SettingsWindowProblem, exception.Message), null);
    });

    private async void OfferPrintScreen()
    {
        var useKey = new TaskDialogButton(Strings.UsePrintScreen);
        var page = new TaskDialogPage
        {
            Caption = "Nitpick",
            Heading = Strings.OfferPrintScreen,
            Text = Strings.OfferPrintScreenDetail,
            Buttons = { useKey, new TaskDialogButton(Strings.NotNow) },
        };
        if (TaskDialog.ShowDialog(page) == useKey && await _settings.UsePrintScreenAsync(forNitpick: true) is { } problem)
            _notifier.ShowProblem(Strings.HotkeysTaken, problem);
    }

    #endregion
}
