using Nitpick.Imaging;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Recording.Clips;

/// <summary>Writes the edited part of a recording as a new MP4 file.</summary>
public static class ClipExporter
{
    /// <summary>Encodes tried before giving up on a size limit. Rate control usually hits it on the first.</summary>
    private const int Attempts = 5;

    /// <summary>
    /// Exports on a background thread. The file is guaranteed to respect <see cref="ExportPreset.MaxMegabytes"/>.
    /// Cancelling or failing leaves no file behind.
    /// </summary>
    /// <param name="sdrWhiteNits">Brightness of SDR white when the clip was recorded. Unused for SDR recordings.</param>
    /// <param name="progress">Receives 0 to 1.</param>
    /// <returns>The size of the file in bytes.</returns>
    /// <exception cref="InvalidOperationException">The clip does not fit into the size limit.</exception>
    public static Task<long> ExportAsync(
        string source,
        string target,
        float sdrWhiteNits,
        ClipEdit edit,
        ExportPreset preset,
        IProgress<double>? progress,
        CancellationToken cancellation)
    {
        string file = Path.GetFullPath(target);
        if (string.Equals(file, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A recording cannot be exported onto itself.", nameof(target));

        return Task.Factory.StartNew(
            () => Export(source, file, sdrWhiteNits, edit, preset, progress, cancellation),
            cancellation,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static long Export(
        string source,
        string target,
        float sdrWhiteNits,
        ClipEdit edit,
        ExportPreset preset,
        IProgress<double>? progress,
        CancellationToken cancellation)
    {
        // Setting up takes a few hundred milliseconds, so each slow step checks for cancellation first.
        cancellation.ThrowIfCancellationRequested();
        using ID3D11Device device = VideoDevice.Create();
        cancellation.ThrowIfCancellationRequested();
        using var reader = new ClipReader(device, source, sdrWhiteNits);
        ExportPlan plan = ExportPlan.Create(reader.Info, edit, preset, VideoDevice.FindAv1Frame);
        TimeSpan start = TimeSpan.FromTicks(Math.Clamp(edit.Start.Ticks, 0, reader.Info.Duration.Ticks));
        TimeSpan end = TimeSpan.FromTicks(Math.Clamp(edit.End.Ticks, start.Ticks, reader.Info.Duration.Ticks));

        // One curve for the whole clip, because a curve that follows every frame would flicker.
        ToneMapSettings? tone = null;
        if (reader.Info.IsHdr && !plan.Hdr)
        {
            float peak = edit.Curve == ToneCurve.Exact ? 1f : reader.FindPeak(start, end, cancellation);
            tone = new ToneMapSettings(edit.Curve, peak);
        }

        long? limit = preset.MaxMegabytes is { } megabytes ? (long)Math.Floor(megabytes * 1_000_000) : null;

        // The sink writer picks the container by the ending.
        string temporary = Path.Combine(
            Path.GetDirectoryName(target)!, $"{Path.GetFileNameWithoutExtension(target)}.{Path.GetRandomFileName()}.exporting.mp4");
        try
        {
            double budgetShare = 1;
            for (int attempt = 1; ; attempt++)
            {
                Encode(device, reader, temporary, source, edit, plan, tone, sdrWhiteNits, start, end, progress, cancellation);
                Mp4FastStart.Apply(temporary, cancellation);
                long size = new FileInfo(temporary).Length;
                if (limit is null || size <= limit)
                {
                    cancellation.ThrowIfCancellationRequested();
                    File.Move(temporary, target, overwrite: true);
                    progress?.Report(1);
                    return size;
                }

                File.Delete(temporary);

                // Aim lower by what this attempt was too large, and a little more.
                budgetShare *= 0.95 * limit.Value / size;
                ExportPlan next = ExportPlan.Create(reader.Info, edit, preset, VideoDevice.FindAv1Frame, budgetShare);
                if (attempt == Attempts || next == plan)
                    throw new InvalidOperationException(Strings.FormatClipDoesNotFit(preset.MaxMegabytes));
                plan = next;
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void Encode(
        ID3D11Device device,
        ClipReader reader,
        string file,
        string source,
        ClipEdit edit,
        ExportPlan plan,
        ToneMapSettings? tone,
        float sdrWhiteNits,
        TimeSpan start,
        TimeSpan end,
        IProgress<double>? progress,
        CancellationToken cancellation)
    {
        ClipInfo info = reader.Info;
        var video = new VideoSettings(plan.Codec, plan.Frame.Width, plan.Frame.Height, plan.FramesPerSecond, plan.Hdr, plan.VideoBitsPerSecond)
        {
            Picture = plan.Frame == (plan.Width, plan.Height) ? null : plan.Picture,
        };
        using ClipSoundReader? sound = plan.AudioBitsPerSecond > 0 ? new ClipSoundReader(source) : null;
        cancellation.ThrowIfCancellationRequested();
        using var writer = new ClipWriter(file, device, video, plan.AudioBitsPerSecond, ClipPurpose.Sharing);

        // HDR output is PQ, whose 80 nit unit differs from the reader's SDR white.
        using var converter = new FrameConverter(
            device, plan.Frame, plan.Picture, plan.Hdr, plan.Hdr && info.IsHdr ? sdrWhiteNits / ColorMath.ScRgbWhiteNits : 1f);
        using ID3D11Texture2D decoded = CreatePicture(device, info.Width, info.Height);
        using ID3D11ShaderResourceView decodedView = device.CreateShaderResourceView(decoded);
        using var scaler = new AreaScaler(device, SourceRegion(info, edit, plan), plan.Width, plan.Height);
        using var toneMapper = tone is null ? null : new FrameToneMapper(device, sdrWhiteNits);
        using ID3D11Texture2D? mapped = tone is null ? null : CreatePicture(device, plan.Width, plan.Height);
        using ID3D11ShaderResourceView? mappedView = mapped is null ? null : device.CreateShaderResourceView(mapped);
        ID3D11ShaderResourceView result = mappedView ?? scaler.OutputView;
        Action<ID3D11Texture2D, uint> convert = (texture, slice) => converter.Convert(result, texture, slice);

        long frames = Math.Max(1, (long)Math.Round((end - start).TotalSeconds * plan.FramesPerSecond, MidpointRounding.AwayFromZero));
        sound?.Seek(start);
        var samples = new float[(SoundRecorder.SampleRate / plan.FramesPerSecond + 1) * SoundRecorder.Channels];
        long soundWritten = 0;

        cancellation.ThrowIfCancellationRequested();
        reader.Seek(start);
        if (!reader.SkipFrame(out _))
            throw new InvalidDataException(Strings.NoFrameAtStart);

        bool drawn = false;
        int percent = -1;
        for (long frame = 0; frame < frames; frame++)
        {
            cancellation.ThrowIfCancellationRequested();

            // The output shows what the recording showed at its time, which drops frames evenly at a lower frame rate.
            TimeSpan wanted = start + video.TimeOf(frame) + VideoSource.Tolerance;
            while (reader.PeekFrame(out TimeSpan next) && next <= wanted)
            {
                reader.SkipFrame(out _);
                drawn = false;
            }

            if (!drawn)
            {
                reader.DrawCurrent(decoded);
                scaler.Apply(decoded, decodedView);
                toneMapper?.Apply(scaler.Output, mapped!, tone!);
                drawn = true;
            }

            writer.WriteFrameWhenReady(frame, convert, cancellation);
            if (sound is not null)
                WriteSound((frame + 1) * SoundRecorder.SampleRate / plan.FramesPerSecond);

            int done = (int)((frame + 1) * 100 / frames);
            if (done != percent)
            {
                percent = done;

                // The rest is finishing the file.
                progress?.Report(done * 0.0099);
            }
        }

        cancellation.ThrowIfCancellationRequested();
        writer.Complete();

        // Copies the sound up to a sample position. Sound that ends early is continued with silence.
        void WriteSound(long until)
        {
            Span<float> wanted = samples.AsSpan(0, (int)(until - soundWritten) * SoundRecorder.Channels);
            int filled = 0;
            while (filled < wanted.Length)
            {
                int read = sound.Read(wanted[filled..]);
                if (read == 0)
                    break;
                filled += read;
            }

            wanted[filled..].Clear();
            writer.WriteSound(wanted);
            soundWritten = until;
        }
    }

    /// <summary>The part of the recording that fills the output.</summary>
    private static PixelRect SourceRegion(ClipInfo info, ClipEdit edit, ExportPlan plan)
    {
        PixelRect crop = edit.Crop.Intersect(new PixelRect(0, 0, info.Width, info.Height));

        // A size that differs only by the odd row or column the plan cut off is not resized.
        return plan.Width == (crop.Width & ~1) && plan.Height == (crop.Height & ~1)
            ? crop with { Width = plan.Width, Height = plan.Height }
            : crop;
    }

    private static ID3D11Texture2D CreatePicture(ID3D11Device device, int width, int height) => device.CreateTexture2D(new Texture2DDescription(
        Format.R16G16B16A16_Float, (uint)width, (uint)height, mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget));
}
