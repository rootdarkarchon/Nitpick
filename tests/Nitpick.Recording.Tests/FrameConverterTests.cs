using Nitpick.Imaging;
using NUnit.Framework;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Recording.Tests;

public sealed class FrameConverterTests
{
    [Test]
    public void Convert_FrameLargerThanThePicture_IsBlackAroundIt()
    {
        var picture = new PixelRect(4, 2, 8, 6);
        const int width = 16;
        const int height = 12;
        using ID3D11Texture2D source = Gpu.CreatePicture(picture.Width, picture.Height);
        Gpu.Upload(source, [.. Enumerable.Repeat(new[] { (Half)1, (Half)0, (Half)0, (Half)1 }, 8 * 6).SelectMany(p => p)]);
        using ID3D11ShaderResourceView view = Gpu.Device.CreateShaderResourceView(source);
        using var converter = new FrameConverter(Gpu.Device, (width, height), picture, isHdr: false, 1);
        using ID3D11Texture2D target = Gpu.Device.CreateTexture2D(new Texture2DDescription(
            Format.NV12, width, height, mipLevels: 1, bindFlags: BindFlags.RenderTarget));

        converter.Convert(view, target, 0);

        // Pure red in BT.709, and black.
        (byte[] luma, byte[] chroma) = Download(target);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool inside = x >= picture.X && x < picture.Right && y >= picture.Y && y < picture.Bottom;
                int color = (y / 2 * width) + (x & ~1);
                Assert.That(
                    ((int)luma[y * width + x], (int)chroma[color], (int)chroma[color + 1]),
                    Is.EqualTo(inside ? (63, 102, 240) : (16, 128, 128)), $"{x}, {y}");
            }
        }
    }

    private static unsafe (byte[] Luma, byte[] Chroma) Download(ID3D11Texture2D picture)
    {
        Texture2DDescription description = picture.Description;
        int width = (int)description.Width;
        int height = (int)description.Height;
        description.BindFlags = BindFlags.None;
        description.Usage = ResourceUsage.Staging;
        description.CPUAccessFlags = CpuAccessFlags.Read;
        using ID3D11Texture2D staging = Gpu.Device.CreateTexture2D(description);
        ID3D11DeviceContext context = Gpu.Device.ImmediateContext;
        context.CopyResource(staging, picture);

        var rows = new byte[width * height * 3 / 2];
        MappedSubresource map = context.Map(staging, 0, MapMode.Read);
        for (int y = 0; y < height * 3 / 2; y++)
            new ReadOnlySpan<byte>((byte*)map.DataPointer + y * map.RowPitch, width).CopyTo(rows.AsSpan(y * width));
        context.Unmap(staging, 0);
        return (rows[..(width * height)], rows[(width * height)..]);
    }
}
