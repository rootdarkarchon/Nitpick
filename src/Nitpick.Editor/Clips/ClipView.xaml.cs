using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nitpick.Editor.Ui;
using Nitpick.Imaging;
using Nitpick.Recording.Clips;

namespace Nitpick.Editor.Clips;

/// <summary>
/// Trims, crops, previews, and exports one recording. It uses the file and the GPU only while it is active, so many
/// recordings can be open. Exports continue in the background.
/// </summary>
internal sealed partial class ClipView : UserControl
{
    private static readonly float[] ZoomPresets = [0.25f, 0.5f, 1, 2, 4, 8];
    private static readonly PreviewSize[] PreviewSizes = Enum.GetValues<PreviewSize>();

    private readonly IClipHost _host;
    private readonly Action<Exception> _onError;
    private readonly ExportCache _exports = new();
    private readonly DispatcherTimer _pictureTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    private bool _active;
    private Task _loading = Task.CompletedTask;
    private ClipVideo? _video;
    private ClipAnalyzer? _analyzer;
    private ClipCanvas? _canvas;

    // All three exist once the clip is open.
    private ClipInfo? _info;
    private FrameGrid _frames;
    private ClipEditHistory? _history;

    /// <summary>The frame on screen, or the one asked for.</summary>
    private long _frame;

    private bool _playing;
    private int _playback;
    private ClipState _playingState;
    private bool _cropping;
    private PixelRect _cropBeforeShape;
    private ToneCurve _curve;
    private float _peak = 1;
    private (long Start, long End) _peakRange;
    private bool _peakFound;
    private int _pictureRequest;
    private int _picturesMissing;
    private (int Count, int Height) _pictureLayout;

    private IReadOnlyList<ExportPreset> _presets = [];

    /// <summary>The preset the user chose for this clip. Until then, it is the one used last for any clip.</summary>
    private string? _chosenPreset;
    private CancellationTokenSource? _exportCancel;
    private Task<bool> _export = Task.FromResult(true);
    private string? _exportedFile;

    private bool _copyingFrame;
    private bool _updating;
    private bool _onHdrMonitor;
    private nint _monitor;
    private string? _lastFailure;

    private bool _openFailed;
    private bool _released;

    internal ClipView(IClipHost host, Action<Exception> onError)
    {
        _host = host;
        _onError = onError;
        _curve = host.Curve;
        InitializeComponent();
        ConnectControls();
        ConnectLayout();
        SetPresets(host.Presets, host.LastPreset);
        ShowPreviewSize();
        UpdateControls();
    }

    /// <summary>Something the tab shows has changed.</summary>
    internal event Action? StateChanged;

    /// <summary>The user confirmed that the recording can be deleted.</summary>
    internal event Action? Deleted;

    internal bool IsExporting => _exportCancel is not null;

    /// <summary>Progress of the running export from 0 to 1.</summary>
    internal double ExportProgress => Progress.Value;

    internal bool IsExported => !_exports.IsEmpty || _host.IsExported;

    /// <summary>Whether closing loses changes that were never exported.</summary>
    internal bool HasUnsavedEdits => !IsExported && _history is { CanUndo: true };

    private Window Window => Window.GetWindow(this)!;

    /// <summary>Whether the edit can change now.</summary>
    private bool CanEdit => _history is not null && !IsExporting && !_released;

    private PreviewSize SelectedPreviewSize => PreviewSizes[PreviewBox.SelectedIndex];

    private ExportPreset SelectedPreset => _presets[Math.Max(PresetBox.SelectedIndex, 0)];

    /// <summary>How the preview tone maps, or null to show the video as it is.</summary>
    private ToneMapSettings? Tone =>
        _info is not { IsHdr: true } || (_onHdrMonitor && HdrPreview.IsChecked == true) ? null : new ToneMapSettings(_curve, _peak);

    #region Setup

    private void ConnectControls()
    {
        UndoButton.Click += (_, _) => Undo();
        RedoButton.Click += (_, _) => Redo();
        DeleteButton.Click += (_, _) => Delete();
        SettingsButton.Click += (_, _) => _host.OpenSettings();
        CropButton.Click += (_, _) => ToggleCrop();
        SoundButton.Click += (_, _) => Edit(state => state with { Mute = !state.Mute });
        FrameButton.Click += async (_, _) => await RunAsync(EditFrameAsync);

        // Accessibility tools change the checked state without a click, so clicks alone are not enough.
        foreach (RadioButton button in Aspects.Children.OfType<RadioButton>())
            button.Checked += (_, _) => OnUser(() => SetAspect(Enum.Parse<CropAspect>((string)button.Tag)));
        ResetCropButton.Click += (_, _) => ResetCrop();
        CancelCropButton.Click += (_, _) => CancelCrop();
        ApplyCropButton.Click += (_, _) => ApplyCrop();

        PlayButton.Click += (_, _) => TogglePlay();
        Strip.TrimStarted += () =>
        {
            ApplyCrop();
            Pause();
        };
        Strip.Trimmed += (start, end, shown) =>
        {
            if (!CanEdit)
                return;

            _history!.Preview(_history.Current with { Start = start, End = end });
            ShowFrame(shown);
        };
        Strip.TrimEnded += () => _history?.Commit();
        Strip.Scrubbed += ShowFrame;
        _pictureTimer.Tick += (_, _) =>
        {
            _pictureTimer.Stop();
            LoadPictures();
        };
        Strip.SizeChanged += (_, _) =>
        {
            _pictureTimer.Stop();
            _pictureTimer.Start();
        };

        PresetBox.SelectionChanged += (_, _) => OnUser(() =>
        {
            _chosenPreset = SelectedPreset.Name;
            UpdateControls();
        });
        PresetsButton.Click += (_, _) => EditPresets();
        SaveButton.Click += (_, _) => Export(copy: false);
        CopyButton.Click += (_, _) => Export(copy: true);
        CancelExportButton.Click += (_, _) => _exportCancel?.Cancel();
        ShowFileButton.Click += (_, _) =>
        {
            if (_exportedFile is { } file)
                _host.ShowInFolder(file);
        };

        ZoomButton.Click += (_, _) => ShowZoomMenu();
        CurveBox.ItemsSource = ToneCurveNames.All;
        CurveBox.SelectedIndex = (int)_curve;
        CurveBox.SelectionChanged += (_, _) => OnUser(() =>
        {
            _curve = (ToneCurve)CurveBox.SelectedIndex;
            UpdateControls();
        });
        PreviewBox.ItemsSource = PreviewSizes.Select(size => Strings.FormatPreviewSize($"{1.0 / (int)size:P0}")).ToList();
        PreviewBox.SelectionChanged += (_, _) => OnUser(() =>
        {
            Pause();
            _video?.Resize(SelectedPreviewSize);
            _host.SavePreviewSize(SelectedPreviewSize);
        });
        HdrPreview.Checked += (_, _) => OnUser(UpdateControls);
        HdrPreview.Unchecked += (_, _) => OnUser(UpdateControls);
    }

    /// <summary>Keeps the tools in the middle and the crop bar below them.</summary>
    private void ConnectLayout()
    {
        Toolbar.SizeChanged += (_, _) =>
        {
            double free = Toolbar.ActualWidth - Commands.ActualWidth - Tools.ActualWidth;
            Balance.Width = Math.Clamp(free, 0, Commands.ActualWidth);
        };

        const double gap = 8;
        CropBar.CustomPopupPlacementCallback = (bar, canvas, _) =>
            [new CustomPopupPlacement(new Point((canvas.Width - bar.Width) / 2, gap * canvas.Width / Math.Max(CanvasPlace.ActualWidth, 1)), PopupPrimaryAxis.None)];
        CanvasPlace.SizeChanged += (_, _) => MoveCropBar();
        CropBar.Opened += (_, _) =>
        {
            // WPF keeps popups above all other apps. This one belongs to its window, like a normal tool window.
            var source = (HwndSource)PresentationSource.FromVisual(CropBar.Child);
            SetWindowPos(source.Handle, NotTopmost, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
        };
    }

    /// <summary>A popup only follows changes of its offset.</summary>
    private void MoveCropBar()
    {
        CropBar.HorizontalOffset = 1;
        CropBar.HorizontalOffset = 0;
    }

    #endregion

    #region Opening

    /// <summary>Shows the clip, or hides it and releases its file and the GPU.</summary>
    internal void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            ShowPreviewSize();

            // Another tab may have changed the presets or used one.
            if (!IsExporting)
                SetPresets(_host.Presets, _chosenPreset ?? _host.LastPreset);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, Root.Focus);
        }
        else
        {
            ApplyCrop();
            Pause();
            _pictureTimer.Stop();
        }

        Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
        if (_loading.IsCompleted)
            _loading = RunAsync(LoadAsync);
    }

    /// <summary>Opens and closes the file until it matches <see cref="_active"/>, which can change meanwhile.</summary>
    private async Task LoadAsync()
    {
        while (true)
        {
            if (_active && _video is null && !_openFailed)
                await OpenAsync();
            else if (!_active && _video is not null)
                await CloseAsync();
            else
                return;
        }
    }

    private async Task OpenAsync()
    {
        _ = RunAsync(FindBarsAsync);
        _video = new ClipVideo(_host.File, _host.SdrWhiteNits, SelectedPreviewSize, Dispatcher);
        _video.Shown += OnShown;
        _video.Ended += OnEnded;
        _video.Failed += OnBackgroundFailure;

        ClipInfo info;
        try
        {
            info = await _video.Opened;
        }
        catch (Exception exception)
        {
            await CloseAsync();
            ShowOpenFailure(exception);
            return;
        }

        if (!_active)
            return;

        _analyzer = new ClipAnalyzer(_host.File, _host.SdrWhiteNits, Dispatcher);
        _analyzer.PeakFound += peak =>
        {
            _peak = peak;
            _peakFound = true;
            UpdateControls();
        };
        _analyzer.ThumbnailReady += OnPictureReady;
        _analyzer.Failed += OnBackgroundFailure;

        if (_canvas is null)
            ShowClip(info);
        else if (_canvas.Handle != 0)
            _video.Attach(_canvas.Handle);
        UpdateMonitor();
        _video.Show(_frame);
        FindPeak();
        LoadPictures();
    }

    /// <summary>Whether an export gets black bars takes a noticeable time to find out, so the window shows it later.</summary>
    private async Task FindBarsAsync()
    {
        await VideoDevice.PrepareAsync();
        UpdateControls();
    }

    /// <summary>Stops the background threads. The edit, the position, and finished previews stay.</summary>
    private async Task CloseAsync()
    {
        (ClipVideo video, ClipAnalyzer? analyzer) = (_video!, _analyzer);
        _video = null;
        _analyzer = null;
        if (analyzer is not null)
            await analyzer.StopAsync();
        await video.StopAsync();
        if (!_peakFound)
            _peakRange = default;
        if (_picturesMissing > 0)
            _pictureLayout = default;
    }

    /// <summary>Sets the view up for an open clip.</summary>
    private void ShowClip(ClipInfo info)
    {
        _info = info;
        _frames = new FrameGrid(info.FramesPerSecond, info.Duration);
        _frame = 0;
        _history = new ClipEditHistory(new ClipState(0, _frames.Count, new PixelRect(0, 0, info.Width, info.Height), Mute: false));
        _history.Changed += UpdateControls;
        _history.Committed += OnCommitted;
        Strip.Frames = _frames;
        HdrOptions.Visibility = info.IsHdr ? Visibility.Visible : Visibility.Collapsed;

        _canvas = new ClipCanvas(info.Width, info.Height, (float)VisualTreeHelper.GetDpi(this).DpiScaleX);
        _canvas.Created += window =>
        {
            _video?.Attach(window);
            UpdateMonitor();
        };
        _canvas.SceneChanged += scene => _video?.Draw(scene);
        _canvas.ViewChanged += UpdateZoomText;
        _canvas.Clicked += () => Root.Focus();
        _canvas.CropDragged += DragCrop;
        CanvasPlace.Child = _canvas;
        UpdateZoomText();
        UpdateControls();
    }

    private void ShowOpenFailure(Exception exception)
    {
        _openFailed = true;
        _onError(exception);
        Status.Text = Strings.CannotOpenRecording;
        CanvasPlace.Child = new TextBlock
        {
            Text = $"{Strings.CannotOpenRecording}\n{exception.Message}",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 13,
            Margin = new Thickness(24),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    #endregion

    #region Controls

    private void UpdateControls()
    {
        _updating = true;
        bool ready = CanEdit;
        bool exporting = IsExporting;
        ClipState state = _history?.Current ?? default;

        UndoButton.IsEnabled = ready && _history!.CanUndo;
        RedoButton.IsEnabled = ready && _history!.CanRedo;
        DeleteButton.IsEnabled = !exporting;
        CropButton.IsEnabled = ready;
        CropButton.IsChecked = _cropping;
        bool hasSound = _info?.HasSound == true;
        SoundButton.IsEnabled = ready && hasSound;
        SoundButton.Content = hasSound && !state.Mute ? "\uE767" : "\uE74F";
        SoundButton.ToolTip = _info is null || hasSound
            ? state.Mute ? Strings.SoundOffHint : Strings.SoundOnHint
            : Strings.NoSoundHint;
        ToolTipService.SetShowOnDisabled(SoundButton, true);
        FrameButton.IsEnabled = ready && !_copyingFrame;
        Strip.IsEnabled = ready;
        PlayButton.IsEnabled = ready;
        PlayButton.Content = _playing ? "\uE769" : "\uE768";
        PlayButton.ToolTip = _playing ? Strings.PauseHint : Strings.PlayHint;

        PresetBox.IsEnabled = !exporting;
        PresetsButton.IsEnabled = !exporting;
        SaveButton.IsEnabled = ready;
        CopyButton.IsEnabled = ready;
        CurveBox.IsEnabled = !exporting;
        ExportChoice.Visibility = exporting ? Visibility.Collapsed : Visibility.Visible;
        ExportRunning.Visibility = exporting ? Visibility.Visible : Visibility.Collapsed;
        HdrPreview.IsEnabled = _onHdrMonitor;

        CropBar.IsOpen = IsVisible && _cropping && ready;
        if (_info is { } info && _history is not null)
        {
            _canvas!.Update(state.Crop, _cropping, Tone);
            CropSize.Text = $"{state.Crop.Width} × {state.Crop.Height}";
            UpdatePosition();
            Length.Text = ClipText.Time(_frames.TimeOf(state.End) - _frames.TimeOf(state.Start));
            ExportPlan plan = ExportPlan.Create(info, state.ToEdit(_frames, _curve), SelectedPreset, VideoDevice.FindKnownAv1Frame);
            Outcome.Text = ClipText.Describe(plan);
            Outcome.ToolTip = plan.HasBars ? Strings.FormatBlackBarsHint(plan.Frame.Width, plan.Frame.Height) : null;
            bool cropped = state.Crop.Width != info.Width || state.Crop.Height != info.Height;
            Status.Text = Strings.FormatVideo(info.Width, info.Height, info.FramesPerSecond) + (info.IsHdr ? ", HDR" : "") +
                (cropped ? $" · {Strings.FormatCroppedTo(state.Crop.Width, state.Crop.Height)}" : "");
        }
        else
        {
            CurrentTime.Text = Length.Text = ClipText.Time(TimeSpan.Zero);
            Outcome.Text = "";
            Status.Text = _openFailed ? Status.Text : Strings.Opening;
        }

        _updating = false;
    }

    /// <summary>The part of <see cref="UpdateControls"/> that changes with every played frame.</summary>
    private void UpdatePosition()
    {
        ClipState state = _history!.Current;
        Strip.Update(state.Start, state.End, _frame);
        CurrentTime.Text = ClipText.Time(_frames.TimeOf(_frame));
    }

    /// <summary>Ignores changes that <see cref="UpdateControls"/> makes itself.</summary>
    private void OnUser(Action action)
    {
        if (!_updating)
            action();
    }

    private void UpdateZoomText() => ZoomButton.Content =
        _canvas!.View.IsFit ? Strings.FormatZoomFits($"{_canvas.View.Zoom:P0}") : $"{_canvas.View.Zoom:P0}";

    private void ShowZoomMenu()
    {
        if (_canvas is not { } canvas)
            return;

        var menu = new ContextMenu { PlacementTarget = ZoomButton, Resources = Resources };
        Add(Strings.FitToWindow, canvas.Fit);
        foreach (float zoom in ZoomPresets)
            Add($"{zoom:P0}", () => canvas.ZoomTo(zoom));
        menu.IsOpen = true;

        void Add(string text, Action action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private void ShowMessage(string message, bool showFile = false)
    {
        Message.Text = message;
        Message.ToolTip = message.Length == 0 ? null : message;
        ShowFileButton.Visibility = showFile ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Delete()
    {
        if (IsExporting || _released)
            return;

        Pause();
        int answer = ChoiceDialog.Ask(
            Window,
            Strings.DeleteRecordingQuestion,
            IsExported ? Strings.DeleteExported : Strings.DeleteNotExported,
            preferred: ChoiceDialog.Cancelled,
            Strings.DeleteRecording);
        if (answer == 0)
            Deleted?.Invoke();
    }

    #endregion

    #region Editing

    /// <summary>Makes one undoable change. A crop that is being chosen is applied first.</summary>
    private void Edit(Func<ClipState, ClipState> change)
    {
        if (!CanEdit)
            return;

        ApplyCrop();
        _history!.Preview(change(_history.Current));
        _history.Commit();
    }

    private void Undo()
    {
        if (CanEdit)
            _history!.Undo();
    }

    private void Redo()
    {
        if (CanEdit)
            _history!.Redo();
    }

    private void OnCommitted()
    {
        ShowMessage("");
        FindPeak();
        if (!_playing)
            return;

        ClipState state = _history!.Current;
        if ((state.Start, state.End, state.Mute) == (_playingState.Start, _playingState.End, _playingState.Mute))
            return;

        // Goes on with the new range and sound, or stops where the range ends now.
        if (_frame >= state.Start && _frame < state.End - 1)
            Play();
        else
            Pause();
    }

    private void ToggleCrop()
    {
        if (_cropping)
        {
            ApplyCrop();
            return;
        }

        if (!CanEdit)
        {
            CropButton.IsChecked = false;
            return;
        }

        _cropping = true;
        _cropBeforeShape = _history!.Current.Crop;
        CropAspect aspect = _canvas!.Aspect;
        _updating = true;
        foreach (RadioButton button in Aspects.Children.OfType<RadioButton>())
            button.IsChecked = (string)button.Tag == aspect.ToString();
        _updating = false;
        UpdateControls();
    }

    private void ApplyCrop()
    {
        if (!_cropping)
            return;

        _cropping = false;
        _history!.Commit();
        UpdateControls();
    }

    private void CancelCrop()
    {
        if (!_cropping)
            return;

        _cropping = false;
        _history!.Revert();
        UpdateControls();
    }

    private void SetCrop(PixelRect crop)
    {
        if (_cropping && CanEdit)
            _history!.Preview(_history.Current with { Crop = crop });
    }

    private void DragCrop(PixelRect crop)
    {
        _cropBeforeShape = crop;
        SetCrop(crop);
    }

    private void ResetCrop()
    {
        if (_info is { } info)
            DragCrop(new PixelRect(0, 0, info.Width, info.Height));
    }

    /// <summary>Shapes follow from the crop the user chose, so trying several does not shrink it step by step.</summary>
    private void SetAspect(CropAspect aspect)
    {
        _canvas!.Aspect = aspect;
        ClipInfo info = _info!;
        SetCrop(CropMath.Reshape(_cropBeforeShape, CropMath.Ratio(aspect, info.Width, info.Height), info.Width, info.Height));
    }

    #endregion

    #region Playback

    private void TogglePlay()
    {
        if (_playing)
            Pause();
        else
            Play();
    }

    private void Play()
    {
        if (!CanEdit || _video is null)
            return;

        ClipState state = _history!.Current;
        _playing = true;
        _playingState = state;
        _frame = PlaybackSchedule.StartFrame(_frame, state);
        _playback = _video.Play(_frame, state.End, !state.Mute);
        UpdateControls();
    }

    private void Pause()
    {
        if (!_playing)
            return;

        _playing = false;
        _video!.Show(_frame);
        UpdateControls();
    }

    /// <summary>Pauses at a frame, which may be outside the trimmed range.</summary>
    private void ShowFrame(long frame)
    {
        if (_history is null || _released)
            return;

        bool wasPlaying = _playing;
        _playing = false;
        _frame = Math.Clamp(frame, 0, _frames.Count - 1);
        _video?.Show(_frame);
        if (wasPlaying)
            UpdateControls();
        else
            UpdatePosition();
    }

    private void Step(long frames)
    {
        if (CanEdit)
            ShowFrame(_frame + frames);
    }

    private void OnShown(int playback, long frame)
    {
        if (!_playing || playback != _playback)
            return;

        _frame = frame;
        UpdatePosition();
    }

    private void OnEnded(int playback)
    {
        if (!_playing || playback != _playback)
            return;

        _playing = false;
        UpdateControls();
    }

    private void OnBackgroundFailure(Exception exception)
    {
        ShowMessage(exception.Message);

        // A broken file or device fails on every request; once is enough for the log.
        if (exception.Message != _lastFailure)
            _onError(exception);
        _lastFailure = exception.Message;
    }

    #endregion

    #region Previews

    /// <summary>Selects the size used last, which another tab may have changed.</summary>
    private void ShowPreviewSize()
    {
        _updating = true;
        PreviewBox.SelectedIndex = Array.IndexOf(PreviewSizes, _host.PreviewSize);
        _updating = false;
    }

    private void FindPeak()
    {
        if (_analyzer is null || _info is not { IsHdr: true })
            return;

        ClipState state = _history!.Current;
        if ((state.Start, state.End) == _peakRange)
            return;

        _peakRange = (state.Start, state.End);
        _peakFound = false;
        _analyzer.FindPeak(_frames.TimeOf(state.Start), _frames.TimeOf(state.End));
    }

    private void LoadPictures()
    {
        TimelineGeometry geometry = Strip.Geometry;
        var height = (int)Math.Ceiling(Strip.PictureHeight * VisualTreeHelper.GetDpi(this).DpiScaleY);
        if (_analyzer is null || Strip.ActualWidth <= 0 || height <= 0)
            return;

        int count = geometry.ThumbnailCount;
        if ((count, height) == _pictureLayout)
            return;

        _pictureLayout = (count, height);
        _picturesMissing = count;
        TimeSpan[] times = [.. Enumerable.Range(0, count).Select(i => _frames.SeekTime(geometry.ThumbnailFrame(i, count, _frames.FramesPerSecond)))];
        Strip.ResetPictures(count);
        _analyzer.LoadThumbnails(++_pictureRequest, times, height);
    }

    private void OnPictureReady(int request, int index, BitmapSource picture)
    {
        if (request != _pictureRequest)
            return;

        _picturesMissing--;
        Strip.SetPicture(index, picture);
    }

    #endregion

    #region Export

    private void SetPresets(IReadOnlyList<ExportPreset> presets, string? selected)
    {
        _updating = true;
        _presets = presets.Count > 0 ? presets : ExportPreset.Defaults;
        PresetBox.ItemsSource = _presets.Select(p => PresetNames.Show(p.Name)).ToList();
        PresetBox.SelectedIndex = Math.Max(_presets.Select(p => p.Name).ToList().IndexOf(selected ?? ""), 0);
        _updating = false;
    }

    private void EditPresets()
    {
        if (IsExporting || _released)
            return;

        Pause();
        if (PresetEditor.Edit(Window, _presets, SelectedPreset.Name) is not { } changed)
            return;

        _chosenPreset = changed.Selected;
        SetPresets(changed.Presets, changed.Selected);
        SavePresets(changed.Selected);
        UpdateControls();
    }

    private void SavePresets(string selected)
    {
        try
        {
            _host.SavePresets(_presets, selected);
        }
        catch (Exception exception)
        {
            // Not being able to remember presets must not stop an export.
            _onError(exception);
            ShowMessage(Strings.FormatPresetsNotSaved(exception.Message));
        }
    }

    private void Export(bool copy)
    {
        if (CanEdit && _export.IsCompleted)
            _export = ExportAsync(copy);
    }

    /// <returns>Whether there is an exported file now, copied if asked for.</returns>
    private async Task<bool> ExportAsync(bool copy)
    {
        ApplyCrop();
        Pause();
        ClipEdit edit = _history!.Current.ToEdit(_frames, _curve);
        ExportPreset preset = SelectedPreset;
        ShowMessage("");

        if (copy && _exports.Find(edit, preset) is { } existing)
            return Copy(existing, new FileInfo(existing).Length);

        string target;
        long bytes;
        using var cancel = new CancellationTokenSource();
        _exportCancel = cancel;
        try
        {
            ShowProgress(0);
            UpdateControls();
            SavePresets(preset.Name);
            target = _host.ChooseExportFile();
            var progress = new Progress<double>(value =>
            {
                if (_exportCancel == cancel)
                    ShowProgress(value);
            });
            bytes = await ClipExporter.ExportAsync(_host.File, target, _host.SdrWhiteNits, edit, preset, progress, cancel.Token);
            _exports.Add(edit, preset, target);
            _exportedFile = target;
            _host.SetExported(target);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            ShowMessage(Strings.ExportCancelled);
            return false;
        }
        catch (Exception exception)
        {
            _onError(exception);
            ShowMessage(Strings.FormatExportFailed(exception.Message));
            return false;
        }
        finally
        {
            _exportCancel = null;
            UpdateControls();
            StateChanged?.Invoke();
        }

        if (copy)
            return Copy(target, bytes);

        ShowMessage(Strings.FormatSavedSize(ClipText.FileSize(bytes)), showFile: true);
        return true;
    }

    private bool Copy(string file, long bytes)
    {
        _exportedFile = file;
        try
        {
            _host.CopyFile(file);
        }
        catch (Exception exception)
        {
            _onError(exception);
            ShowMessage(Strings.FormatCopyingFailed(exception.Message), showFile: true);
            return false;
        }

        ShowMessage(Strings.FormatCopiedSize(ClipText.FileSize(bytes)), showFile: true);
        return true;
    }

    private void ShowProgress(double value)
    {
        Progress.Value = value;
        ProgressText.Text = Strings.FormatExporting($"{value:P0}");
        StateChanged?.Invoke();
    }

    private async Task EditFrameAsync()
    {
        if (!CanEdit || _video is null || _copyingFrame)
            return;

        ApplyCrop();
        Pause();
        _copyingFrame = true;
        UpdateControls();
        try
        {
            LinearImage frame = await _video.CopyFrameAsync(_frame, _history!.Current.Crop);
            await _host.EditFrameAsync(frame);
        }
        catch (OperationCanceledException)
        {
            // The tab was closed or changed meanwhile.
        }
        catch (Exception exception)
        {
            _onError(exception);
            ShowMessage(Strings.FormatFrameNotOpened(exception.Message));
        }
        finally
        {
            _copyingFrame = false;
            UpdateControls();
        }
    }

    #endregion

    #region Keyboard

    /// <summary>Runs the command of a key.</summary>
    /// <returns>Whether there is one.</returns>
    internal bool RunKey(Key key, ModifierKeys modifiers)
    {
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        return modifiers.HasFlag(ModifierKeys.Control) ? RunShortcut(key, shift) : RunPlainKey(key, shift);
    }

    private bool RunShortcut(Key key, bool shift)
    {
        switch (key)
        {
            case Key.Z when shift:
            case Key.Y:
                Redo();
                break;
            case Key.Z:
                Undo();
                break;
            case Key.S:
                Export(copy: false);
                break;
            case Key.C:
                Export(copy: true);
                break;
            case Key.D0 or Key.NumPad0:
                _canvas?.Fit();
                break;
            case Key.D1 or Key.NumPad1:
                _canvas?.ZoomTo(1);
                break;
            case Key.OemPlus or Key.Add:
                _canvas?.ZoomTo(_canvas.View.Zoom * 1.25f);
                break;
            case Key.OemMinus or Key.Subtract:
                _canvas?.ZoomTo(_canvas.View.Zoom / 1.25f);
                break;
            default:
                return false;
        }

        return true;
    }

    private bool RunPlainKey(Key key, bool shift)
    {
        switch (key)
        {
            case Key.Space:
                TogglePlay();
                break;
            case Key.Left:
                Step(shift ? -_frames.FramesPerSecond : -1);
                break;
            case Key.Right:
                Step(shift ? _frames.FramesPerSecond : 1);
                break;
            case Key.Home:
                if (CanEdit)
                    ShowFrame(_history!.Current.Start);
                break;
            case Key.End:
                if (CanEdit)
                    ShowFrame(_history!.Current.End - 1);
                break;
            case Key.I:
                Edit(state => state.StartingAt(_frame, _frames.Count));
                break;
            case Key.O:
                Edit(state => state.EndingAfter(_frame));
                break;
            case Key.C:
                ToggleCrop();
                break;
            case Key.Enter when _cropping:
                ApplyCrop();
                break;
            case Key.Escape when _cropping:
                CancelCrop();
                break;
            default:
                return false;
        }

        return true;
    }

    #endregion

    #region Monitor

    /// <summary>The window was moved. A popup does not follow it by itself.</summary>
    internal void OnWindowMoved()
    {
        MoveCropBar();
        if (MonitorFromWindow(new WindowInteropHelper(Window).Handle, NearestMonitor) != _monitor)
            UpdateMonitor();
    }

    /// <summary>Reads the properties of the monitor again. Windows settings can change them at any time.</summary>
    internal void UpdateMonitor()
    {
        _monitor = MonitorFromWindow(new WindowInteropHelper(Window).Handle, NearestMonitor);
        if (_canvas is null)
            return;

        _onHdrMonitor = _canvas.UpdateMonitor();
        UpdateControls();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_canvas is not null)
            _canvas.Scale = (float)newDpi.DpiScaleX;
        _pictureTimer.Stop();
        _pictureTimer.Start();
    }

    #endregion

    #region Closing

    /// <summary>Asks what happens to a running export and to a recording that was not exported.</summary>
    /// <returns>Whether the recording can be deleted.</returns>
    internal async Task<bool> MayDiscardAsync()
    {
        if (IsExporting)
        {
            if (ChoiceDialog.Ask(Window, Strings.StopExportQuestion, null, preferred: ChoiceDialog.Cancelled, Strings.StopExport) != 0)
                return false;

            await CancelExportAsync();
        }

        // Saving is only possible once the clip is open.
        await _loading;
        if (IsExported)
            return true;

        Pause();
        bool canSave = _history is not null;
        string[] choices = canSave ? [Strings.Save, Strings.DeleteRecording] : [Strings.DeleteRecording];
        int answer = ChoiceDialog.Ask(
            Window, Strings.RecordingNotSaved, Strings.RecordingNotSavedDetail, preferred: canSave ? 0 : ChoiceDialog.Cancelled, choices);
        if (!canSave || answer != 0)
            return answer != ChoiceDialog.Cancelled;

        Export(copy: false);
        return await _export;
    }

    internal async Task CancelExportAsync()
    {
        _exportCancel?.Cancel();
        await _export;
    }

    /// <summary>Completes once nothing uses the file and the GPU any more. The view cannot be used afterwards.</summary>
    internal async Task ReleaseAsync()
    {
        _released = true;
        SetActive(false);
        await CancelExportAsync();
        await _loading;
        _canvas?.Dispose();
    }

    /// <summary>Runs an operation nobody else observes and shows its error.</summary>
    private async Task RunAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception exception)
        {
            _onError(exception);
            ShowMessage(exception.Message);
        }
    }

    #endregion

    #region Native declarations

    private const nint NotTopmost = -2;
    private const uint NoSize = 0x0001;
    private const uint NoMove = 0x0002;
    private const uint NoActivate = 0x0010;
    private const uint NearestMonitor = 2;

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    #endregion
}
