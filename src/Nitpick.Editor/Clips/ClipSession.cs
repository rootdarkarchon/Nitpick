using System.Diagnostics;
using Nitpick.Imaging;
using Nitpick.Recording;
using Nitpick.Recording.Clips;
using Vortice.Direct3D11;

namespace Nitpick.Editor.Clips;

/// <summary>
/// The open clip on the video thread of a <see cref="ClipVideo"/>: the reader, the pictures on the GPU, and playback.
/// </summary>
internal sealed class ClipSession : IDisposable
{
    private const int SoundChannels = 2;
    private const int SoundRate = 48_000;

    private readonly ClipVideo _video;
    private readonly ClipReader _reader;
    private readonly ClipSurface _surface;
    private readonly ClipSoundReader? _sound;
    private readonly FrameGrid _frames;
    private readonly PreciseTimer _timer = new();
    private readonly WaitHandle[] _waits;
    private readonly Stopwatch _watch = new();

    private ClipScene? _scene;
    private bool _redraw;

    /// <summary>The frame to show while paused, or -1 before the first request.</summary>
    private long _target = -1;

    /// <summary>The frame in the surface, or -1.</summary>
    private long _textureFrame = -1;

    /// <summary>The frame the reader produces next, or -1 if it has to seek first.</summary>
    private long _readerNext = -1;

    private PlayRequest? _playing;
    private SoundPlayer? _player;
    private long _soundLeft;

    /// <summary>A decoded frame that waits for its time.</summary>
    private long? _pending;

    private int _skipped;

    internal ClipSession(ClipVideo video, string file, float sdrWhiteNits, PreviewSize size)
    {
        _video = video;
        VideoDevice.Prepare();
        ID3D11Device device = VideoDevice.Create();
        try
        {
            _reader = new ClipReader(device, file, sdrWhiteNits);
            Info = _reader.Info;
            _frames = new FrameGrid(Info.FramesPerSecond, Info.Duration);
            _surface = new ClipSurface(device, Info, sdrWhiteNits, size);
            _sound = Info.HasSound ? new ClipSoundReader(file) : null;
        }
        catch
        {
            _surface?.Dispose();
            _reader?.Dispose();
            if (_surface is null)
                device.Dispose();
            _timer.Dispose();
            throw;
        }

        _waits = [video.Wake, _timer];
    }

    internal ClipInfo Info { get; }

    /// <summary>Works until the window asks to stop.</summary>
    internal void Run()
    {
        while (true)
        {
            ClipCommands commands = _video.Take();
            if (commands.Stop)
            {
                commands.Copy?.Result.TrySetCanceled();
                return;
            }

            try
            {
                Apply(commands);
                if (_playing is null)
                    Idle();
                else
                    Step(_playing);
            }
            catch (Exception exception)
            {
                // Keeps the window usable, and does not retry the same frame forever.
                if (_playing is { } playing)
                    _video.ReportEnded(playing.Generation);
                StopPlayback();
                _textureFrame = _target;
                _readerNext = -1;
                _redraw = false;
                _video.ReportFailure(exception);
            }
        }
    }

    public void Dispose()
    {
        StopPlayback();
        _sound?.Dispose();
        _reader.Dispose();
        _surface.Dispose();
        _timer.Dispose();
    }

    private void Apply(ClipCommands commands)
    {
        if (commands.Window != 0)
        {
            _surface.Attach(commands.Window);
            _redraw = true;
        }

        if (commands.Scene is { } scene)
        {
            _scene = scene;
            _redraw = true;
        }

        if (commands.Size is { } size && size != _surface.Size)
        {
            StopPlayback();
            _surface.Size = size;
            _textureFrame = -1;
        }

        if (commands.Show is { } frame)
        {
            StopPlayback();
            _target = frame;
        }

        if (commands.Play is { } play)
            Start(play);
        if (commands.Copy is { } copy)
            Copy(copy);
    }

    private void Idle()
    {
        if (_target >= 0 && _target != _textureFrame)
            Decode(_target);
        if (_redraw)
            Draw();
        else
            _video.Wake.WaitOne();
    }

    private void Draw()
    {
        _redraw = false;
        if (_scene is not null)
            _surface.Draw(_scene, _textureFrame >= 0);
    }

    /// <summary>Puts exactly this frame into the surface.</summary>
    private void Decode(long frame)
    {
        // Passing over a few frames is faster than seeking, which starts at the key frame before.
        if (_readerNext < 0 || frame < _readerNext || frame - _readerNext > _frames.FramesPerSecond / 2)
        {
            _reader.Seek(_frames.SeekTime(frame));
        }
        else
        {
            while (_readerNext < frame && _reader.SkipFrame(out TimeSpan skipped))
                _readerNext = _frames.IndexOf(skipped) + 1;
        }

        _readerNext = _reader.ReadFrame(_surface.Frame, out TimeSpan time, (int)_surface.Size) ? _frames.IndexOf(time) + 1 : -1;
        _textureFrame = frame;
        _surface.FrameChanged();
        _redraw = true;
    }

    private void Copy(FrameCopy copy)
    {
        try
        {
            StopPlayback();
            _target = copy.Frame;
            LinearImage image = ReadFull(copy);
            _surface.FreeReleased();
            copy.Result.TrySetResult(image);
        }
        catch (Exception exception)
        {
            // The caller shows it.
            copy.Result.TrySetException(exception);
        }
    }

    /// <summary>Reads a frame in the resolution of the recording, which the picture on screen may not have.</summary>
    private LinearImage ReadFull(FrameCopy copy)
    {
        using ID3D11Texture2D picture = _surface.CreateTexture(PreviewSize.Full);
        _reader.Seek(_frames.SeekTime(copy.Frame));
        if (!_reader.ReadFrame(picture, out TimeSpan time))
            throw new InvalidOperationException("The recording has no frames.");

        _readerNext = _frames.IndexOf(time) + 1;
        return _surface.Read(picture, copy.Region);
    }

    #region Playback

    private void Start(PlayRequest request)
    {
        StopPlayback();
        _playing = request;
        _target = request.From;
        Decode(request.From);
        Draw();
        _video.ReportShown(request.Generation, request.From);
        _skipped = 0;

        if (request.Sound && _sound is not null)
        {
            TimeSpan start = _frames.TimeOf(request.From);
            _sound.Seek(start);
            _soundLeft = (long)((_frames.TimeOf(request.End) - start).TotalSeconds * SoundRate) * SoundChannels;
            try
            {
                _player = new SoundPlayer(ReadSound);
            }
            catch (InvalidOperationException exception)
            {
                _video.ReportFailure(new InvalidOperationException(Strings.FormatPlayingWithoutSound(exception.Message), exception));
            }
        }

        _watch.Restart();
    }

    private void StopPlayback()
    {
        _playing = null;
        _pending = null;
        _player?.Dispose();
        _player = null;
    }

    /// <summary>Runs on the thread of the sound player, which is the only one using the reader while it exists.</summary>
    private int ReadSound(Span<float> buffer)
    {
        var wanted = (int)Math.Min(buffer.Length & ~1, _soundLeft);
        if (wanted <= 0)
            return 0;

        int count = _sound!.Read(buffer[..wanted]);
        _soundLeft -= count;
        return count;
    }

    private void Step(PlayRequest playing)
    {
        TimeSpan clock = _frames.TimeOf(playing.From) + (_player?.Position ?? _watch.Elapsed);
        long next = _pending ?? (_readerNext < 0 ? playing.End : _readerNext);
        (PlaybackAction action, TimeSpan delay) =
            PlaybackSchedule.Next(clock, _frames, next, playing.End, _pending is not null, _skipped);
        switch (action)
        {
            case PlaybackAction.Decode:
                if (_reader.ReadFrame(_surface.Frame, out TimeSpan time, (int)_surface.Size))
                {
                    _pending = _frames.IndexOf(time);
                    _readerNext = _pending.Value + 1;
                    _textureFrame = _pending.Value;
                    _surface.FrameChanged();
                }
                else
                {
                    _readerNext = -1;
                }

                break;
            case PlaybackAction.Skip:
                if (_reader.SkipFrame(out TimeSpan skipped))
                {
                    _readerNext = _frames.IndexOf(skipped) + 1;
                    _skipped++;
                }
                else
                {
                    _readerNext = -1;
                }

                break;
            case PlaybackAction.Present:
                _target = next;
                _pending = null;
                _skipped = 0;
                Draw();
                _video.ReportShown(playing.Generation, next);
                break;
            case PlaybackAction.Wait:
                if (_redraw)
                    Draw();
                _timer.Set(delay);
                WaitHandle.WaitAny(_waits);
                break;
            case PlaybackAction.Stop:
                StopPlayback();
                _video.ReportEnded(playing.Generation);
                break;
        }
    }

    #endregion
}
