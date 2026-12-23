using System.Buffers;

namespace Nitpick.Recording;

/// <summary>
/// Places timestamped sound packets of several tracks on one sample timeline and mixes them. Packets and reads may come
/// from different threads. Only what has not been read yet is kept, and parts without sound take no memory.
/// </summary>
/// <remarks>Positions are in frames (one sample per channel) since QPC time zero.</remarks>
internal sealed class SoundTimeline
{
    /// <summary>How far a timestamp may be off the end of the previous packet and still continue it.</summary>
    private const int JitterFrames = SoundRecorder.SampleRate / 100;

    /// <summary>The same for timestamps the caller had to guess, which include its own delay.</summary>
    private const int EstimateJitterFrames = SoundRecorder.SampleRate / 5;

    /// <summary>
    /// Sound arrives late, so it is read this long after the pictures of the same moment. The end of a recording never
    /// waits longer for it.
    /// </summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Longest wait for a track that stopped delivering before the end, as desktop loopback does while nothing plays.
    /// A packet can only be missing for its own 10 ms and the time until it arrives: measured at most 6 ms for a
    /// microphone and process loopback, and before the sound is even over for desktop loopback. Only the silent packets
    /// of a desktop whose sound just ended take up to about 80 ms.
    /// </summary>
    internal static readonly TimeSpan QuietWait = TimeSpan.FromMilliseconds(100);

    private readonly Lock _lock = new();
    private readonly Track[] _tracks;

    private TimeSpan? _start;
    private long _readFrames;

    /// <summary>What <see cref="Read"/> returns, reused because it is called for every video frame.</summary>
    private float[] _mix = [];

    internal SoundTimeline(int trackCount)
    {
        _tracks = new Track[trackCount];
        for (int i = 0; i < trackCount; i++)
            _tracks[i] = new Track();
    }

    /// <summary>Adds a packet of interleaved samples.</summary>
    /// <param name="time">QPC time of the first frame.</param>
    /// <param name="estimated">The time was not measured by the device.</param>
    internal void Add(int track, TimeSpan time, ReadOnlySpan<float> samples, bool estimated = false)
    {
        int frames = samples.Length / SoundRecorder.Channels;
        lock (_lock)
        {
            long position = Place(_tracks[track], time, frames, estimated);
            if (position + frames <= ReadEnd)
                return;

            // Pooled, because packets arrive a hundred times a second for as long as a recording lasts.
            float[] copy = ArrayPool<float>.Shared.Rent(samples.Length);
            samples.CopyTo(copy);
            _tracks[track].Segments.Add(new Segment(position, frames, copy));
        }
    }

    /// <summary>Adds a silent packet. It stores nothing but lets the next packet continue after it.</summary>
    internal void AddSilence(int track, TimeSpan time, int frames, bool estimated = false)
    {
        lock (_lock)
            Place(_tracks[track], time, frames, estimated);
    }

    /// <summary>
    /// Whether a recording that ends at <paramref name="until"/> can be read up to there: every track has delivered that
    /// far, or those that have not can no longer be expected to.
    /// </summary>
    /// <param name="now">QPC time.</param>
    internal bool IsComplete(TimeSpan until, TimeSpan now)
    {
        TimeSpan waited = now - until;
        if (waited >= LongestWait)
            return true;

        long end = ToFrame(until);
        long quietBefore = ToFrame(until - QuietWait);
        lock (_lock)
        {
            foreach (Track track in _tracks)
            {
                if (track.End >= end)
                    continue;

                // A track that delivered shortly before the end is behind, not quiet.
                if (waited < QuietWait || track.End >= quietBefore)
                    return false;
            }
        }

        return true;
    }

    /// <summary>Mixes and removes everything from the previous read's end up to <paramref name="until"/>.</summary>
    /// <param name="start">Start of the recording. Only the value of the first call counts.</param>
    /// <returns>Valid until the next call. Only one thread may read.</returns>
    internal ReadOnlySpan<float> Read(TimeSpan start, TimeSpan until)
    {
        lock (_lock)
        {
            TimeSpan origin = _start ??= start;

            // Lengths are floored from the start of the recording, not per call, so that they never drift.
            long frames = Math.Max(ToFrame(until - origin) - _readFrames, 0);
            long from = ToFrame(origin) + _readFrames;
            long to = from + frames;
            _readFrames += frames;

            int length = checked((int)(frames * SoundRecorder.Channels));
            if (_mix.Length < length)
                _mix = new float[length];
            Span<float> mix = _mix.AsSpan(0, length);
            mix.Clear();
            foreach (Track track in _tracks)
                track.MixAndRemove(mix, from, to);

            foreach (ref float sample in mix)
                sample = Math.Clamp(sample, -1f, 1f);

            return mix;
        }
    }

    private static long ToFrame(TimeSpan time)
    {
        // Split so that the multiplication cannot overflow after a long uptime.
        (long seconds, long ticks) = Math.DivRem(time.Ticks, TimeSpan.TicksPerSecond);
        return seconds * SoundRecorder.SampleRate + ticks * SoundRecorder.SampleRate / TimeSpan.TicksPerSecond;
    }

    /// <summary>The first frame that has not been returned yet.</summary>
    private long ReadEnd => _start is TimeSpan start ? ToFrame(start) + _readFrames : long.MinValue;

    private long Place(Track track, TimeSpan time, int frames, bool estimated)
    {
        long position = ToFrame(time);
        int tolerance = estimated ? EstimateJitterFrames : JitterFrames;
        if (track.End is long end && Math.Abs(position - end) <= tolerance)
            position = end;
        else if (position + frames <= ReadEnd)
            return position; // Too late to be heard, so it must not drop anything that is still buffered.
        else
            track.Truncate(position);

        track.End = position + frames;
        return position;
    }

    private readonly record struct Segment(long Start, int Frames, float[] Samples)
    {
        public long End => Start + Frames;
    }

    private sealed class Track
    {
        /// <summary>Ordered by start and never overlapping.</summary>
        public List<Segment> Segments { get; } = [];

        /// <summary>Where the last packet ended, silent or not.</summary>
        public long? End { get; set; }

        /// <summary>Drops everything at or after <paramref name="position"/>, so that the newer packet wins an overlap.</summary>
        public void Truncate(long position)
        {
            while (Segments.Count > 0 && Segments[^1].Start >= position)
            {
                ArrayPool<float>.Shared.Return(Segments[^1].Samples);
                Segments.RemoveAt(Segments.Count - 1);
            }

            if (Segments.Count > 0 && Segments[^1].End > position)
                Segments[^1] = Segments[^1] with { Frames = (int)(position - Segments[^1].Start) };
        }

        public void MixAndRemove(Span<float> mix, long from, long to)
        {
            int consumed = 0;
            foreach (Segment segment in Segments)
            {
                if (segment.Start >= to)
                    break;

                long first = Math.Max(segment.Start, from);
                long last = Math.Min(segment.End, to);
                if (last > first)
                {
                    int count = (int)(last - first) * SoundRecorder.Channels;
                    ReadOnlySpan<float> source = segment.Samples.AsSpan((int)(first - segment.Start) * SoundRecorder.Channels, count);
                    Span<float> target = mix.Slice((int)(first - from) * SoundRecorder.Channels, count);
                    for (int i = 0; i < count; i++)
                        target[i] += source[i];
                }

                if (segment.End <= to)
                {
                    ArrayPool<float>.Shared.Return(segment.Samples);
                    consumed++;
                }
            }

            Segments.RemoveRange(0, consumed);
        }
    }
}
