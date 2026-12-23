using System.Diagnostics;

namespace Nitpick.Recording;

/// <summary>Records sound as one continuous 48 kHz stereo float stream.</summary>
/// <remarks>
/// The devices are those that are the defaults when recording starts; a later change of the default device is not
/// followed. If a device disappears, its part of the rest of the recording is silence.
/// </remarks>
public sealed class SoundRecorder : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    private readonly SoundTimeline _timeline;
    private readonly List<SoundCapture> _captures = [];

    /// <summary>Starts capturing at once. <paramref name="processId"/> is required for <see cref="SoundSource.App"/>.</summary>
    /// <param name="microphone">Mixes in the default input device.</param>
    /// <exception cref="ArgumentNullException"><paramref name="processId"/> is missing.</exception>
    /// <exception cref="InvalidOperationException">A source could not be opened.</exception>
    public SoundRecorder(SoundSource source, int? processId, bool microphone)
    {
        if (source == SoundSource.App)
            ArgumentNullException.ThrowIfNull(processId);

        _timeline = new SoundTimeline((source == SoundSource.None ? 0 : 1) + (microphone ? 1 : 0));
        try
        {
            switch (source)
            {
                case SoundSource.All:
                    Open(() => SoundNative.ActivateDefaultDevice(output: true), loopback: true, "the desktop sound", Strings.FormatCannotRecordDesktop);
                    break;
                case SoundSource.App:
                    int id = processId!.Value;
                    Open(() => SoundNative.ActivateProcessLoopback(id), loopback: true, $"the sound of process {id}", Strings.FormatCannotRecordGame);
                    break;
            }

            if (microphone)
                Open(() => SoundNative.ActivateDefaultDevice(output: false), loopback: false, "the microphone", Strings.FormatCannotRecordMicrophone);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Returns interleaved samples for the time from the previous call's end (the first call: from
    /// <paramref name="start"/>) up to <paramref name="until"/>. Parts without sound are silence. Length is exact:
    /// floor-based sample positions relative to <paramref name="start"/> so no drift accumulates.
    /// </summary>
    /// <param name="start">QPC time the recording starts at. Only the value of the first call counts.</param>
    /// <param name="until">
    /// QPC time. It should lie a few hundred milliseconds in the past: sound that arrives for a part that was already
    /// returned is dropped.
    /// </param>
    /// <returns>Valid until the next call. Only one thread may read.</returns>
    public ReadOnlySpan<float> Read(TimeSpan start, TimeSpan until) => _timeline.Read(start, until);

    /// <inheritdoc cref="SoundTimeline.IsComplete"/>
    internal bool IsComplete(TimeSpan until) => _timeline.IsComplete(until, Stopwatch.GetElapsedTime(0));

    public void Dispose()
    {
        foreach (SoundCapture capture in _captures)
            capture.Dispose();
        _captures.Clear();
    }

    private void Open(Func<SoundNative.IAudioClient> activate, bool loopback, string description, Func<object?, string> describeFailure) =>
        _captures.Add(new SoundCapture(activate, loopback, description, describeFailure, _timeline, _captures.Count));
}
