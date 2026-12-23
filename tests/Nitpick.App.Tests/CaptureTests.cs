using Nitpick.Capture;
using Nitpick.Editor;
using Nitpick.Imaging;
using NUnit.Framework;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.App.Tests;

/// <summary>The parts of capturing that need no monitor. The GPU parts run on Windows' software renderer.</summary>
public sealed class CaptureTests
{
    #region GPU conversion

    /// <summary>A 3 x 2 upright monitor, whose duplication surface is turned the other way.</summary>
    [TestCase(0)]
    [TestCase(90)]
    [TestCase(180)]
    [TestCase(270)]
    public void Convert_RotatedSurface_IsUpright(int rotation)
    {
        const int width = 3, height = 2;
        (int sourceWidth, int sourceHeight) = rotation is 90 or 270 ? (height, width) : (width, height);
        var surface = new byte[sourceWidth * sourceHeight * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // Where the upright pixel is on a monitor that Windows has rotated.
                (int sx, int sy) = rotation switch
                {
                    90 => (y, width - 1 - x),
                    180 => (width - 1 - x, height - 1 - y),
                    270 => (height - 1 - y, x),
                    _ => (x, y),
                };
                surface[(sy * sourceWidth + sx) * 4 + 2] = (byte)(10 + y * width + x);
            }
        }

        LinearImage image = Convert(surface, sourceWidth, sourceHeight, width, height, rotation, out _);

        byte[] sdr = SdrRenderer.Encode(image);
        Assert.That(Enumerable.Range(0, width * height).Select(i => sdr[i * 4]), Is.EqualTo(Enumerable.Range(10, width * height)));
    }

    [Test]
    public void Convert_EightBitSurface_KeepsEveryLevelOfEveryChannel()
    {
        var surface = new byte[256 * 3 * 4];
        var expected = new byte[surface.Length];
        for (int channel = 0; channel < 3; channel++)
        {
            for (int level = 0; level < 256; level++)
            {
                int pixel = (channel * 256 + level) * 4;
                surface[pixel + 2 - channel] = (byte)level;
                expected[pixel + channel] = (byte)level;
                expected[pixel + 3] = 255;
            }
        }

        LinearImage image = Convert(surface, 256, 3, 256, 3, 0, out _);

        Assert.That(SdrRenderer.Encode(image), Is.EqualTo(expected));
    }

    [TestCase(0, true)]
    [TestCase(1, false)]
    public void IsBlack_OnlyOnePixelWithColor_DecidesByIt(int blue, bool black)
    {
        const int size = 40;
        var surface = new byte[size * size * 4];
        surface[^4] = (byte)blue;

        _ = Convert(surface, size, size, size, size, 0, out bool isBlack);

        Assert.That(isBlack, Is.EqualTo(black));
    }

    private static LinearImage Convert(
        byte[] bgra, int sourceWidth, int sourceHeight, int width, int height, int rotation, out bool isBlack)
    {
        D3D11.D3D11CreateDevice((IDXGIAdapter?)null, DriverType.Warp, DeviceCreationFlags.BgraSupport, [], out ID3D11Device? created)
            .CheckError();
        using ID3D11Device device = created!;
        var bounds = new PixelRect(0, 0, width, height);
        var monitor = new MonitorInfo(0, "test", "test", bounds, rotation, MonitorColorMode.Sdr, 200, 200);
        using ID3D11Texture2D source = device.CreateTexture2D(
            new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)sourceWidth, (uint)sourceHeight, 1, 1, BindFlags.ShaderResource));
        device.ImmediateContext.UpdateSubresource(bgra, source, 0, (uint)(sourceWidth * 4));
        using var normalizer = new TextureNormalizer(device);
        using FrozenMonitor frozen = normalizer.Convert(source, monitor, rotation, CaptureApi.Duplication);
        isBlack = frozen.IsBlack;
        return new LinearImage(width, height, 200, frozen.Read(bounds).Pixels);
    }

    #endregion

    #region Cursor

    [Test]
    public void Draw_MonochromeCursor_KeepsReplacesAndInverts()
    {
        // Four pixels: black, white, unchanged, inverted. The AND mask comes first, then the XOR mask.
        var cursor = new CursorShape(CursorKind.Monochrome, 4, 1, 1, [0b0011_0000, 0b0101_0000]);
        Half[] pixels = Gray(4, 100);

        CursorPainter.Draw(pixels, 4, 1, cursor, 0, 0, white: 1);

        Assert.That(Levels(pixels, 1), Is.EqualTo(new[] { 0, 255, 100, 155 }));
    }

    [Test]
    public void Draw_ColorCursorOnHdrMonitor_IsAsBrightAsSdrWhite()
    {
        // Opaque white, nothing, and half covering black (colors come already multiplied by alpha).
        var cursor = new CursorShape(CursorKind.Color, 3, 1, 12, [255, 255, 255, 255, 0, 0, 0, 0, 0, 0, 0, 128]);
        Half[] pixels = Gray(3, 200, white: 2.5f);

        CursorPainter.Draw(pixels, 3, 1, cursor, 0, 0, white: 2.5f);

        Assert.That((float)pixels[0], Is.EqualTo(2.5f));
        Assert.That(Levels(pixels, 2.5f).Skip(1), Is.EqualTo(new[] { 200, 100 }));
    }

    [Test]
    public void Draw_MaskedColorCursor_ReplacesOrCombinesByAlpha()
    {
        // Red replaces the screen; 0x0F flips the low bits of it. Both are BGRA.
        var cursor = new CursorShape(CursorKind.MaskedColor, 2, 1, 8, [0, 0, 255, 0, 0x0F, 0x0F, 0x0F, 255]);
        Half[] pixels = Gray(2, 0x50);

        CursorPainter.Draw(pixels, 2, 1, cursor, 0, 0, white: 1);

        byte[] sdr = SdrRenderer.Encode(new LinearImage(2, 1, 200, pixels));
        Assert.That(sdr, Is.EqualTo(new byte[] { 255, 0, 0, 255, 0x5F, 0x5F, 0x5F, 255 }));
    }

    [TestCase(-1, -1, new[] { 255, 100, 100, 100 })]
    [TestCase(1, 1, new[] { 100, 100, 100, 255 })]
    [TestCase(2, 0, new[] { 100, 100, 100, 100 })]
    public void Draw_CursorOverTheEdge_DrawsOnlyWhatIsInside(int left, int top, int[] expected)
    {
        var cursor = new CursorShape(CursorKind.Color, 2, 2, 8, [.. Enumerable.Repeat((byte)255, 16)]);
        Half[] pixels = Gray(4, 100);

        CursorPainter.Draw(pixels, 2, 2, cursor, left, top, white: 1);

        Assert.That(Levels(pixels, 1), Is.EqualTo(expected));
    }

    private static Half[] Gray(int count, int level, float white = 1)
    {
        var value = (Half)(ColorMath.DecodeSrgb(level / 255f) * white);
        return [.. Enumerable.Range(0, count * 4).Select(i => i % 4 == 3 ? Half.One : value)];
    }

    /// <summary>The 8-bit red value of each pixel, relative to SDR white.</summary>
    private static int[] Levels(Half[] pixels, float white) =>
        [.. Enumerable.Range(0, pixels.Length / 4).Select(i => (int)MathF.Round(ColorMath.EncodeSrgb((float)pixels[i * 4] / white) * 255))];

    #endregion

    #region Editor source

    [TestCase(false)]
    [TestCase(true)]
    public void Open_SourceKeptAsPng_GivesBackTheSamePixels(bool transparent)
    {
        const int width = 256, height = 3;
        var sdr = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            (sdr[i * 4], sdr[i * 4 + 1], sdr[i * 4 + 2], sdr[i * 4 + 3]) = ((byte)i, (byte)(255 - i), (byte)(i * 7), 255);
        }

        if (transparent)
            sdr.AsSpan(0, 40).Clear();
        var tone = new ToneMapSettings(ToneCurve.Balanced, 1);

        EditorSource source = StoredSource.Png(CaptureFiles.EncodeForClipboard(width, height, sdr), tone, 240).Open();

        Assert.That(source.Sdr, Is.EqualTo(sdr));
        Assert.That(SdrRenderer.Encode(source.Image), Is.EqualTo(sdr));
        Assert.That((source.Image.Width, source.Image.Height, source.Image.SdrWhiteNits), Is.EqualTo((width, height, 240f)));
        Assert.That(source.Tone, Is.EqualTo(tone));
    }

    #endregion
}
