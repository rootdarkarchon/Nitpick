using Nitpick.Imaging;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace Nitpick.Capture;

/// <summary>Copies half-float GPU textures to memory.</summary>
internal static class TextureReader
{
    /// <param name="area">In pixels of the texture.</param>
    internal static unsafe Half[] Read(ID3D11Texture2D texture, PixelRect area)
    {
        ID3D11Device device = texture.Device;
        using ID3D11Texture2D staging = device.CreateTexture2D(new Texture2DDescription(
            texture.Description.Format, (uint)area.Width, (uint)area.Height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        ID3D11DeviceContext context = device.ImmediateContext;
        context.CopySubresourceRegion(staging, 0, 0, 0, 0, texture, 0, new Box(area.X, area.Y, 0, area.Right, area.Bottom, 1));

        int stride = area.Width * LinearImage.Channels;
        var pixels = GC.AllocateUninitializedArray<Half>(checked(stride * area.Height));
        MappedSubresource mapped = context.Map(staging, 0, MapMode.Read);
        try
        {
            nint data = mapped.DataPointer;
            var pitch = (int)mapped.RowPitch;
            Parallel.For(0, area.Height, y =>
                new ReadOnlySpan<Half>((byte*)data + y * pitch, stride).CopyTo(pixels.AsSpan(y * stride, stride)));
        }
        finally
        {
            context.Unmap(staging, 0);
        }

        return pixels;
    }
}
