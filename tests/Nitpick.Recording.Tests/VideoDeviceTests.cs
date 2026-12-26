using Nitpick.Recording.Clips;
using NUnit.Framework;
using Vortice.Direct3D11;

namespace Nitpick.Recording.Tests;

public sealed class VideoDeviceTests
{
    // Multiples of 64 by 16, 8 by 2, and 2 by 2, and the sizes exports with a size limit often get.
    [TestCase(320, 208)]
    [TestCase(328, 202)]
    [TestCase(330, 202)]
    [TestCase(832, 704)]
    [TestCase(1600, 896)]
    [TestCase(1656, 1386)]
    [TestCase(1664, 1392)]
    [TestCase(1920, 1080)]
    [TestCase(192, 128)]
    [TestCase(4096, 2162)]
    public void FindAv1Frame_AnySize_CanBeWritten(int width, int height)
    {
        Gpu.Require(VideoCodec.Av1);

        (int Width, int Height) frame = VideoDevice.FindAv1Frame(width, height)!.Value;

        Assert.That(frame.Width, Is.InRange(width, width + 63));
        Assert.That(frame.Height, Is.InRange(height, height + 15));
        Write(frame.Width, frame.Height);
    }

    [Test]
    public void AskForAv1Step_SizeOnTheGrid_CanBeWritten()
    {
        Gpu.Require(VideoCodec.Av1);
        if (VideoDevice.AskForAv1Step() is not { } step)
        {
            Assert.Ignore("The driver does not tell.");
            return;
        }

        int width = VideoDevice.OddMultiple(step.Width, 320);
        int height = VideoDevice.OddMultiple(step.Height, 200);
        Assert.That(VideoDevice.CanEncode(VideoCodec.Av1, width, height), Is.True, $"{step}: {width} x {height}");
        Write(width, height);
    }

    [TestCase(64, 16, 1664, 1392)]
    [TestCase(8, 2, 1656, 1388)]
    [TestCase(2, 2, 1654, 1388)]
    public void FrameFor_AnyStep_IsTheSmallestSizeAround(int stepWidth, int stepHeight, int width, int height) =>
        Assert.That(new Av1Step(stepWidth, stepHeight, IsCertain: true).FrameFor(1654, 1388), Is.EqualTo((width, height)));

    [Test]
    public void FindAv1Step_EncoderTakesAnOddSize_DoesNotAsk() =>
        Assert.That(
            VideoDevice.FindAv1Step((_, _) => true, () => throw new InvalidOperationException()),
            Is.EqualTo(new Av1Step(2, 2, IsCertain: true)));

    [TestCase(64, 16)]
    [TestCase(8, 2)]
    [TestCase(16, 16)]
    public void FindAv1Step_EncoderAgreesWithTheDriver_IsCertain(int width, int height) =>
        Assert.That(
            VideoDevice.FindAv1Step((x, y) => x % width == 0 && y % height == 0, () => (width, height)),
            Is.EqualTo(new Av1Step(width, height, IsCertain: true)));

    // The driver allows the refused size, asks for a smaller step than the encoder, or does not answer.
    [TestCase(1, 1)]
    [TestCase(2, 2)]
    [TestCase(8, 2)]
    [TestCase(32, 16)]
    [TestCase(null, null)]
    public void FindAv1Step_EncoderDisagrees_TakesTheLargestStepForNow(int? width, int? height) =>
        Assert.That(
            VideoDevice.FindAv1Step((x, y) => x % 64 == 0 && y % 16 == 0, () => width is { } x && height is { } y ? (x, y) : null),
            Is.EqualTo(new Av1Step(64, 16, IsCertain: false)));

    [Test]
    public void FindAv1Step_NoPlaceForTheFile_TakesTheLargestStepForNow() =>
        Assert.That(
            VideoDevice.FindAv1Step((_, _) => throw new DirectoryNotFoundException(), () => (64, 16)),
            Is.EqualTo(new Av1Step(64, 16, IsCertain: false)));

    [TestCase(64, 320, 320)]
    [TestCase(16, 200, 208)]
    [TestCase(8, 320, 328)]
    [TestCase(2, 200, 202)]
    [TestCase(1, 200, 202)]
    public void OddMultiple_AnyStep_IsNotAMultipleOfTwiceIt(int step, int least, int expected) =>
        Assert.That(VideoDevice.OddMultiple(step, least), Is.EqualTo(expected));

    private static void Write(int width, int height)
    {
        ID3D11Device device = Gpu.Device;
        string file = Path.Combine(Path.GetTempPath(), $"nitpick-size-{Path.GetRandomFileName()}.mp4");
        try
        {
            var settings = new VideoSettings(VideoCodec.Av1, width, height, 60, IsHdr: false, 2_000_000);
            using (var writer = new ClipWriter(file, device, settings, 0, ClipPurpose.Sharing))
            {
                for (int frame = 0; frame < 3; frame++)
                    writer.WriteFrameWhenReady(frame, (_, _) => { }, CancellationToken.None);
                writer.Complete();
            }

            Assert.That(new FileInfo(file).Length, Is.Positive);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
