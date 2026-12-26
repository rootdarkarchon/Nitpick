using Nitpick.Editor.Clips;
using Nitpick.Recording;
using Nitpick.Recording.Clips;
using NUnit.Framework;

namespace Nitpick.Editor.Tests;

[SetCulture("en-US")]
public sealed class ClipTextTests
{
    [TestCase(0, "0:00.00")]
    [TestCase(65.205, "1:05.20")]
    [TestCase(3723.5, "1:02:03.50")]
    public void Time_ShowsHundredthsAndHoursOnlyWhenNeeded(double seconds, string expected) =>
        Assert.That(ClipText.Time(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));

    [TestCase(900, "1 kB")]
    [TestCase(18_900_000, "18.9 MB")]
    [TestCase(19_999_000, "20.0 MB")]
    [TestCase(612_400_000, "612 MB")]
    [TestCase(2_500_000_000, "2.50 GB")]
    public void FileSize_UsesDecimalUnitsLikeUploadLimits(long bytes, string expected) =>
        Assert.That(ClipText.FileSize(bytes), Is.EqualTo(expected));

    [Test]
    public void Describe_HdrPlan_SaysWhatTheFileWillBe()
    {
        var plan = new ExportPlan(2560, 1440, 30, VideoCodec.Hevc, Hdr: true, 8_000_000, 128_000, 18_900_000);

        Assert.That(ClipText.Describe(plan), Is.EqualTo("2560 × 1440, 30 fps, HEVC HDR, about 18.9 MB"));
    }

    [Test]
    public void Describe_FrameLargerThanThePicture_MentionsTheBars()
    {
        var plan = new ExportPlan(1656, 1388, 60, VideoCodec.Av1, Hdr: false, 8_000_000, 128_000, 18_900_000) { Frame = (1664, 1392) };

        Assert.That(ClipText.Describe(plan), Is.EqualTo("1656 × 1388, 60 fps, AV1, about 18.9 MB, black bars"));
    }
}
