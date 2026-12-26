using Nitpick.Imaging;
using Nitpick.Recording.Clips;
using NUnit.Framework;
using Vortice.Direct3D11;

namespace Nitpick.Recording.Tests;

public sealed class ClipWriterTests
{
    // In a size that every AV1 encoder takes, so this also covers the bars on cards whose exports never need them.
    [TestCase(false)]
    [TestCase(true)]
    public void WriteFrame_PictureSmallerThanTheFrame_IsReadWithoutTheBars(bool hdr)
    {
        Gpu.Require(VideoCodec.Av1);
        ID3D11Device device = Gpu.Device;
        var picture = new PixelRect(28, 6, 200, 130);
        var settings = new VideoSettings(VideoCodec.Av1, 256, 144, 60, hdr, 10_000_000) { Picture = picture };
        using ID3D11Texture2D source = Gpu.CreatePicture(picture.Width, picture.Height);
        Gpu.Upload(source, [.. Enumerable.Repeat((Half)1, picture.Width * picture.Height * LinearImage.Channels)]);
        using ID3D11ShaderResourceView view = device.CreateShaderResourceView(source);
        using var clips = new TestClip();
        string file = clips.File("bars.mp4");

        using (var converter = new FrameConverter(
            device, (settings.Width, settings.Height), picture, hdr, hdr ? TestClip.White / ColorMath.ScRgbWhiteNits : 1))
        using (var writer = new ClipWriter(file, device, settings, 0, ClipPurpose.Sharing))
        {
            for (int frame = 0; frame < 3; frame++)
                writer.WriteFrameWhenReady(frame, (texture, slice) => converter.Convert(view, texture, slice), CancellationToken.None);
            writer.Complete();
        }

        Mp4FastStart.Apply(file, CancellationToken.None);

        Assert.That(VideoFile.Open(file).Picture, Is.EqualTo(picture));
        using var reader = new ClipReader(device, file, TestClip.White);
        Assert.That((reader.Info.Width, reader.Info.Height, reader.Info.IsHdr), Is.EqualTo((picture.Width, picture.Height, hdr)));
        using ID3D11Texture2D shown = Gpu.CreatePicture(picture.Width, picture.Height);
        Assert.That(reader.ReadFrame(shown, out _), Is.True);
        Assert.That(Gpu.Download(shown).Where((_, i) => i % 4 == 0).Select(v => (float)v), Is.All.EqualTo(1).Within(0.1));
    }
}
