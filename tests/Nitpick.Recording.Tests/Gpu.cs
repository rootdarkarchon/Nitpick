using Nitpick.Imaging;
using Nitpick.Recording.Clips;
using NUnit.Framework;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Recording.Tests;

/// <summary>The video device shared by the GPU tests, and pictures moved to and from it.</summary>
internal static class Gpu
{
    private static readonly Lazy<(ID3D11Device? Device, string? Failure)> Shared = new(Open);

    /// <summary>Ignores the calling test on a PC without a hardware video encoder.</summary>
    internal static ID3D11Device Device
    {
        get
        {
            (ID3D11Device? device, string? failure) = Shared.Value;
            if (device is null)
                Assert.Ignore($"No hardware video encoder: {failure}");
            return device!;
        }
    }

    /// <summary>Ignores the calling test on a PC whose graphics card does not encode a format.</summary>
    internal static void Require(VideoCodec codec)
    {
        _ = Device;
        if (!VideoDevice.CanEncode(codec))
            Assert.Ignore($"The graphics card does not encode {codec}.");
    }

    internal static ID3D11Texture2D CreatePicture(int width, int height) => Device.CreateTexture2D(new Texture2DDescription(
        Format.R16G16B16A16_Float, (uint)width, (uint)height, mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget));

    internal static void Upload(ID3D11Texture2D picture, Half[] pixels) => Device.ImmediateContext.UpdateSubresource(
        pixels.AsSpan(), picture, 0, picture.Description.Width * LinearImage.Channels * sizeof(ushort));

    internal static unsafe Half[] Download(ID3D11Texture2D picture)
    {
        Texture2DDescription description = picture.Description;
        int stride = (int)description.Width * LinearImage.Channels;
        description.BindFlags = BindFlags.None;
        description.Usage = ResourceUsage.Staging;
        description.CPUAccessFlags = CpuAccessFlags.Read;
        using ID3D11Texture2D staging = Device.CreateTexture2D(description);
        ID3D11DeviceContext context = Device.ImmediateContext;
        context.CopyResource(staging, picture);

        var pixels = new Half[stride * (int)description.Height];
        MappedSubresource map = context.Map(staging, 0, MapMode.Read);
        for (int y = 0; y < description.Height; y++)
            new ReadOnlySpan<Half>((byte*)map.DataPointer + y * map.RowPitch, stride).CopyTo(pixels.AsSpan(y * stride));
        context.Unmap(staging, 0);
        return pixels;
    }

    private static (ID3D11Device? Device, string? Failure) Open()
    {
        string file = Path.Combine(Path.GetTempPath(), $"nitpick-probe-{Path.GetRandomFileName()}.mp4");
        try
        {
            ID3D11Device device = VideoDevice.Create();
            var settings = new VideoSettings(VideoCodec.Hevc, 320, 192, 60, IsHdr: true, 2_000_000);
            using (new ClipWriter(file, device, settings, 0, ClipPurpose.Master))
            {
            }

            return (device, null);
        }
        catch (SharpGen.Runtime.SharpGenException exception)
        {
            return (null, exception.Message);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
