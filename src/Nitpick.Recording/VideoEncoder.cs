using System.Runtime.InteropServices;
using Nitpick.Imaging;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Nitpick.Recording;

/// <summary>Feeds pictures from the GPU to a sink writer, which encodes them on the same graphics card.</summary>
internal sealed class VideoEncoder : IDisposable
{
    /// <summary>Frames the encoder may hold before new ones are dropped.</summary>
    private const int MaxPendingFrames = 16;

    private const int OutOfSamples = unchecked((int)0xC00D4A3E);

    private readonly VideoSettings _settings;
    private readonly IMFDXGIDeviceManager _manager;
    private readonly IMFVideoSampleAllocatorEx _allocator;
    private readonly int _stream;
    private PreciseTimer? _timer;

    static VideoEncoder() => MediaFactory.MFStartup(useLightVersion: true).CheckError();

    /// <param name="device">Must allow video and use from several threads.</param>
    /// <param name="open">Creates the writer from the type of the encoded video and the writer's options, and returns the video's stream.</param>
    internal VideoEncoder(
        ID3D11Device device, VideoSettings settings, ClipPurpose purpose, Func<IMFMediaType, IMFAttributes, (IMFSinkWriter Writer, int Stream)> open)
    {
        _settings = settings;
        _manager = MediaFactory.MFCreateDXGIDeviceManager();
        _manager.ResetDevice(device).CheckError();

        using IMFAttributes options = MediaFactory.MFCreateAttributes(3);
        options.Set(SinkWriterAttributeKeys.ReadwriteEnableHardwareTransforms, 1u);
        options.Set(SinkWriterAttributeKeys.D3DManager, _manager);

        // Waiting for the encoder would delay the capture. The limited number of frames bounds memory instead.
        options.Set(SinkWriterAttributeKeys.DisableThrottling, 1u);
        using (IMFMediaType encoded = CreateEncodedType(settings))
            (Writer, _stream) = open(encoded, options);

        using IMFMediaType input = CreateType(settings, settings.IsHdr ? VideoFormatGuids.P010 : VideoFormatGuids.NV12);
        using (IMFAttributes encoding = CreateEncoding(purpose))
            Writer.SetInputMediaType(_stream, input, encoding);

        _allocator = new IMFVideoSampleAllocatorEx(MediaFactory.MFCreateVideoSampleAllocatorEx(typeof(IMFVideoSampleAllocatorEx).GUID));
        _allocator.SetDirectXManager(_manager);
        using IMFAttributes textures = MediaFactory.MFCreateAttributes(2);
        textures.Set(EncoderKeys.TextureBindFlags, (uint)(BindFlags.RenderTarget | BindFlags.ShaderResource));
        _allocator.InitializeSampleAllocatorEx(2, MaxPendingFrames, textures, input);
    }

    /// <summary>The caller adds other streams and begins writing.</summary>
    internal IMFSinkWriter Writer { get; }

    /// <summary>The encoder Windows picked.</summary>
    internal string EncoderName
    {
        get
        {
            using IMFSinkWriterEx writer = Writer.QueryInterface<IMFSinkWriterEx>();
            for (int i = 0; ; i++)
            {
                try
                {
                    writer.GetTransformForStream(_stream, i, out Guid category, out IMFTransform transform);
                    using (transform)
                    {
                        if (category == EncoderKeys.VideoEncoderCategory)
                            return transform.Attributes.GetString(EncoderKeys.FriendlyName);
                    }
                }
                catch (SharpGenException)
                {
                    return "unknown";
                }
            }
        }
    }

    /// <summary>Writes one frame. Returns false if the encoder is too far behind, so the frame was dropped.</summary>
    /// <param name="draw">Fills one slice of an NV12 or P010 texture.</param>
    internal bool WriteFrame(long frame, Action<ID3D11Texture2D, uint> draw)
    {
        IMFSample sample;
        try
        {
            sample = _allocator.AllocateSample();
        }
        catch (SharpGenException exception) when (exception.HResult == OutOfSamples)
        {
            return false;
        }

        using (sample)
        {
            using IMFMediaBuffer buffer = sample.GetBufferByIndex(0);
            using IMFDXGIBuffer surface = buffer.QueryInterface<IMFDXGIBuffer>();
            using var texture = new ID3D11Texture2D(surface.GetResource(typeof(ID3D11Texture2D).GUID));
            draw(texture, surface.SubresourceIndex);
            buffer.CurrentLength = buffer.MaxLength;
            TimeSpan time = _settings.TimeOf(frame);
            sample.SampleTime = time.Ticks;
            sample.SampleDuration = (_settings.TimeOf(frame + 1) - time).Ticks;
            Writer.WriteSample(_stream, sample);
        }

        return true;
    }

    /// <summary>Like <see cref="WriteFrame"/>, but waits for the encoder instead of dropping the frame.</summary>
    internal void WriteFrameWhenReady(long frame, Action<ID3D11Texture2D, uint> draw, CancellationToken cancellation)
    {
        while (!WriteFrame(frame, draw))
        {
            cancellation.ThrowIfCancellationRequested();
            _timer ??= new PreciseTimer();
            _timer.Set(TimeSpan.FromMilliseconds(2));
            _timer.WaitOne();
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        Writer.Dispose();
        _allocator.UninitializeSampleAllocator();
        _allocator.Dispose();
        _manager.Dispose();
    }

    /// <summary>Describes the encoded video.</summary>
    internal static IMFMediaType CreateEncodedType(VideoSettings settings)
    {
        IMFMediaType type = CreateType(settings, FormatOf(settings.Codec));
        type.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)settings.BitsPerSecond);
        if (settings.Codec == VideoCodec.Hevc)
            type.Set(MediaTypeAttributeKeys.Mpeg2Profile, settings.IsHdr ? 2u : 1u);
        else if (settings.Codec == VideoCodec.Av1)
            type.Set(MediaTypeAttributeKeys.Mpeg2Profile, settings.IsHdr ? EncoderKeys.Av1Main10Bit : EncoderKeys.Av1Main8Bit);
        else if (settings.Codec == VideoCodec.H264)
            type.Set(MediaTypeAttributeKeys.Mpeg2Profile, EncoderKeys.H264HighProfile);
        if (settings.Picture is { } picture && settings.Codec == VideoCodec.Av1)
            type.SetBlob(MediaTypeAttributeKeys.MinimumDisplayAperture, ToVideoArea(picture));
        return type;
    }

    /// <summary>The Media Foundation identifier of a format.</summary>
    internal static Guid FormatOf(VideoCodec codec) => codec switch
    {
        VideoCodec.H264 => VideoFormatGuids.H264,
        VideoCodec.Hevc => VideoFormatGuids.Hevc,
        VideoCodec.Av1 => EncoderKeys.Av1,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
    };

    /// <summary>An <c>MFVideoArea</c>: two 16.16 fixed-point offsets and the size.</summary>
    private static byte[] ToVideoArea(PixelRect area)
    {
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(2), (short)area.X);
        BitConverter.TryWriteBytes(bytes.AsSpan(6), (short)area.Y);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), area.Width);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), area.Height);
        return bytes;
    }

    private static IMFMediaType CreateType(VideoSettings settings, Guid format)
    {
        IMFMediaType type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, format);
        type.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        MediaFactory.MFSetAttributeSize(type, MediaTypeAttributeKeys.FrameSize, (uint)settings.Width, (uint)settings.Height).CheckError();
        MediaFactory.MFSetAttributeRatio(type, MediaTypeAttributeKeys.FrameRate, (uint)settings.FramesPerSecond, 1).CheckError();
        MediaFactory.MFSetAttributeRatio(type, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1).CheckError();
        type.Set(MediaTypeAttributeKeys.VideoPrimaries, settings.IsHdr ? 9u : 2u);
        type.Set(MediaTypeAttributeKeys.TransferFunction, settings.IsHdr ? 15u : 5u);
        type.Set(MediaTypeAttributeKeys.YuvMatrix, settings.IsHdr ? 4u : 1u);
        type.Set(MediaTypeAttributeKeys.VideoNominalRange, 2u);
        return type;
    }

    private IMFAttributes CreateEncoding(ClipPurpose purpose)
    {
        uint bits = (uint)_settings.BitsPerSecond;
        IMFAttributes encoding = MediaFactory.MFCreateAttributes(6);
        encoding.Set(EncoderKeys.MeanBitRate, bits);
        if (purpose == ClipPurpose.Master)
        {
            encoding.Set(EncoderKeys.RateControlMode, EncoderKeys.UnconstrainedVbr);

            // Two key frames per second keep scrubbing in the clip editor fast.
            encoding.Set(EncoderKeys.GopSize, (uint)Math.Max(1, _settings.FramesPerSecond / 2));
        }
        else
        {
            encoding.Set(EncoderKeys.RateControlMode, EncoderKeys.PeakConstrainedVbr);
            encoding.Set(EncoderKeys.MaxBitRate, (uint)Math.Min(bits * 3L / 2, uint.MaxValue));
            encoding.Set(EncoderKeys.GopSize, (uint)(_settings.FramesPerSecond * 2));

            // AMD's H.264 encoder delivers B-frames without the order they are shown in, so the file would play them
            // in the order they were encoded.
            if (_settings.Codec != VideoCodec.H264)
                encoding.Set(EncoderKeys.BPictureCount, 2u);

            // The highest preset in practice: measured at 4K on NVIDIA, 100 takes more than twice as long for no
            // gain in quality.
            encoding.Set(EncoderKeys.QualityVsSpeed, 70u);
        }

        return encoding;
    }
}
