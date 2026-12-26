using NUnit.Framework;

namespace Nitpick.Recording.Tests;

/// <summary>Checks which format recordings get, depending on what a PC can encode and decode.</summary>
public sealed class MasterFormatTests
{
    private static readonly VideoCodec[] All = [VideoCodec.H264, VideoCodec.Hevc, VideoCodec.Av1];

    [Test]
    public void Choose_EverythingWorks_TakesHevc() => Assert.That(Choose(All, All), Is.EqualTo(VideoCodec.Hevc));

    [Test]
    public void Choose_NoHevcDecoder_TakesAv1() =>
        Assert.That(Choose(All, [VideoCodec.H264, VideoCodec.Av1]), Is.EqualTo(VideoCodec.Av1));

    [Test]
    public void Choose_NoHevcDecoderAndNoAv1Encoder_TakesH264() =>
        Assert.That(Choose([VideoCodec.H264, VideoCodec.Hevc], [VideoCodec.H264, VideoCodec.Av1]), Is.EqualTo(VideoCodec.H264));

    [Test]
    public void Choose_OnlyAv1DecoderMissing_TakesHevc() =>
        Assert.That(Choose(All, [VideoCodec.H264, VideoCodec.Hevc]), Is.EqualTo(VideoCodec.Hevc));

    [TestCase(3840, 2160, 60, VideoCodec.H264)]
    [TestCase(2160, 3840, 60, VideoCodec.H264)]
    [TestCase(4096, 2304, 30, VideoCodec.H264)]
    [TestCase(4096, 2304, 60, VideoCodec.Hevc)]
    [TestCase(5120, 1440, 60, VideoCodec.Hevc)]
    public void Choose_OnlyH264CanBeOpened_KeepsItsLimits(int width, int height, int framesPerSecond, VideoCodec expected) => Assert.That(
        MasterFormat.Choose(width, height, framesPerSecond, _ => true, codec => codec == VideoCodec.H264), Is.EqualTo(expected));

    [Test]
    public void Choose_FormatThatCannotBeOpened_DoesNotAskTheEncoder()
    {
        List<VideoCodec> asked = [];

        MasterFormat.Choose(
            1656, 1388, 60,
            codec =>
            {
                asked.Add(codec);
                return true;
            },
            codec => codec == VideoCodec.H264);

        Assert.That(asked, Is.EqualTo(new[] { VideoCodec.H264 }));
    }

    [TestCase(true, true, true, false)]
    [TestCase(true, false, true, true)]
    [TestCase(false, true, true, true)]
    [TestCase(false, false, false, false)]
    public void Prepare_OnlyWithoutHevc_ConfirmsAv1Sizes(bool encodesHevc, bool decodesHevc, bool decodesAv1, bool expected)
    {
        int asked = 0;

        for (int recording = 1; recording <= 2; recording++)
        {
            MasterFormat.Prepare(
                codec => codec != VideoCodec.Hevc || encodesHevc,
                codec => codec == VideoCodec.Hevc ? decodesHevc : decodesAv1,
                () => asked++);

            Assert.That(asked, Is.EqualTo(expected ? recording : 0));
        }
    }

    private static VideoCodec Choose(VideoCodec[] encoders, VideoCodec[] decoders) =>
        MasterFormat.Choose(1920, 1080, 60, encoders.Contains, decoders.Contains);
}
