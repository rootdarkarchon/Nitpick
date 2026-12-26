using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Nitpick.Recording.Clips;

/// <summary>Creates GPU devices that can decode and encode video and be used from several threads.</summary>
public static class VideoDevice
{
    private static readonly ConcurrentDictionary<VideoCodec, bool> Encoders = new();

    private static readonly Av1StepMemory Av1Step = new(() => FindAv1Step(TryAv1, AskForAv1Step));

    /// <summary>
    /// The size in which the graphics card that <see cref="Create"/> uses can encode a picture as AV1, with black bars if
    /// it is larger than the picture. Null if the card cannot encode AV1.
    /// </summary>
    public static (int Width, int Height)? FindAv1Frame(int width, int height)
    {
        if (!CanEncode(VideoCodec.Av1))
            return null;
        return IsOnAv1Grid(width, height) ? (width, height) : Av1Step.Get().FrameFor(width, height);
    }

    /// <summary>
    /// Like <see cref="FindAv1Frame"/>, but never waits for the graphics card. Leaves out the black bars until
    /// <see cref="PrepareAsync"/> is done.
    /// </summary>
    public static (int Width, int Height)? FindKnownAv1Frame(int width, int height)
    {
        if (!CanEncode(VideoCodec.Av1))
            return null;
        return IsOnAv1Grid(width, height) || Av1Step.Last is not { } step ? (width, height) : step.FrameFor(width, height);
    }

    /// <summary>
    /// Finds out in the background what the graphics card can encode, so the first <see cref="FindAv1Frame"/> does not
    /// take a noticeable time. Asks again if the last answer was not certain.
    /// </summary>
    public static Task PrepareAsync() => Task.Run(ConfirmAv1Sizes);

    public static ID3D11Device Create()
    {
        D3D11.D3D11CreateDevice(
            (IDXGIAdapter?)null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [],
            out ID3D11Device? device).CheckError();
        using ID3D11Multithread multithread = device!.ImmediateContext.QueryInterface<ID3D11Multithread>();
        multithread.SetMultithreadProtected(true);
        return device;
    }

    /// <summary>What <see cref="PrepareAsync"/> does, on this thread.</summary>
    internal static void ConfirmAv1Sizes()
    {
        if (CanEncode(VideoCodec.Av1))
            Av1Step.Confirm();
    }

    /// <summary>Whether the graphics card that <see cref="Create"/> uses can encode a format.</summary>
    internal static bool CanEncode(VideoCodec codec) => Encoders.GetOrAdd(codec, FindEncoder);

    /// <summary>Whether the graphics card that <see cref="Create"/> uses can encode a format in a size.</summary>
    internal static bool CanEncode(VideoCodec codec, int width, int height) =>
        CanEncode(codec) && (codec != VideoCodec.Av1 || IsOnAv1Grid(width, height) || Av1Step.Get().Fits(width, height));

    /// <summary>
    /// Whether every AV1 encoder takes a size. The Radeon RX 7000 series only encodes whole blocks of 64 by 16 pixels.
    /// Its driver makes an exception for 1920 by 1080, to which it adds two black rows.
    /// </summary>
    internal static bool IsOnAv1Grid(int width, int height) =>
        (width % 64 == 0 && height % 16 == 0) || (width == 1920 && height == 1080);

    /// <summary>
    /// Whether Windows can decode a format. Not remembered, because the user can install a decoder at any time.
    /// </summary>
    internal static bool CanDecode(VideoCodec codec)
    {
        MediaFactory.MFStartup(useLightVersion: true).CheckError();
        var input = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoEncoder.FormatOf(codec) };
        const EnumFlag kinds = EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter;
        return Exists(EncoderKeys.VideoDecoderCategory, kinds, input, null, null);
    }

    /// <summary>
    /// The encoder that Nitpick uses does not tell its step, so it first has to refuse a size before the driver's answer
    /// for Direct3D 12 counts, and then to take a size with that step.
    /// </summary>
    /// <param name="canEncode">Encodes a frame in a size.</param>
    /// <param name="ask">Returns the driver's answer, or null without one.</param>
    internal static Av1Step FindAv1Step(Func<int, int, bool> canEncode, Func<(int Width, int Height)?> ask)
    {
        const int width = 330;
        const int height = 202;
        try
        {
            if (canEncode(width, height))
                return new Av1Step(2, 2, IsCertain: true);
            if (ask() is { } answer)
            {
                var step = new Av1Step(answer.Width, answer.Height, IsCertain: true);
                if (!step.Fits(width, height) && canEncode(OddMultiple(step.Width, 320), OddMultiple(step.Height, 200)))
                    return step;
            }
        }
        catch (Exception exception) when (exception is SharpGenException or IOException or UnauthorizedAccessException)
        {
        }

        // The frame may have failed for another reason, such as a full drive or a busy encoder. Until the next try, the
        // largest step known is the safe one.
        return new Av1Step(64, 16, IsCertain: false);
    }

    /// <summary>An odd number of even steps, because a larger power of two would hide a wrong step.</summary>
    internal static int OddMultiple(int step, int least)
    {
        int even = step % 2 == 0 ? step : step * 2;
        return (((least + even - 1) / even) | 1) * even;
    }

    /// <summary>The driver's answer, or null without one.</summary>
    internal static (int Width, int Height)? AskForAv1Step()
    {
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        if (factory.EnumAdapters1(0, out IDXGIAdapter1? adapter).Failure)
            return null;
        using (adapter)
            return VideoNative.FindAv1Step(adapter);
    }

    /// <summary>Encodes a frame. Encoders accept the format in every size and then refuse the frames.</summary>
    private static bool TryAv1(int width, int height)
    {
        string file = Path.Combine(Path.GetTempPath(), $"nitpick-{Path.GetRandomFileName()}.mp4");
        try
        {
            using ID3D11Device device = Create();
            var settings = new VideoSettings(VideoCodec.Av1, width, height, FramesPerSecond: 60, IsHdr: false, BitsPerSecond: 1_000_000);
            using var writer = new ClipWriter(file, device, settings, soundBitsPerSecond: 0, ClipPurpose.Sharing);

            // A file without the frame would prove nothing.
            if (!writer.WriteFrame(0, (_, _) => { }))
                return false;
            writer.Complete();
            return true;
        }
        catch (SharpGenException)
        {
            return false;
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static unsafe bool FindEncoder(VideoCodec codec)
    {
        MediaFactory.MFStartup(useLightVersion: true).CheckError();
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        if (factory.EnumAdapters1(0, out IDXGIAdapter1? adapter).Failure)
            return false;

        // Another card in the PC may have an encoder that this one cannot use.
        using IMFAttributes options = MediaFactory.MFCreateAttributes(1);
        using (adapter)
        {
            Luid id = adapter.Description1.Luid;
            options.SetBlob(EncoderKeys.EnumAdapterLuid, new Span<byte>(&id, sizeof(Luid)));
        }

        var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoEncoder.FormatOf(codec) };
        return Exists(EncoderKeys.VideoEncoderCategory, EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter, null, output, options);
    }

    private static unsafe bool Exists(Guid category, EnumFlag kinds, RegisterTypeInfo? input, RegisterTypeInfo? output, IMFAttributes? options)
    {
        MediaFactory.MFTEnum2(category, (uint)kinds, input, output, options, out nint transforms, out uint count);
        for (int i = 0; i < count; i++)
            Marshal.Release(((nint*)transforms)[i]);
        Marshal.FreeCoTaskMem(transforms);
        return count > 0;
    }
}
