using Nitpick.Imaging;
using Nitpick.Recording.Clips;
using NUnit.Framework;

namespace Nitpick.Recording.Tests;

public sealed class ExportPlanTests
{
    private static readonly ClipInfo Uhd = new(3840, 2160, 60, TimeSpan.FromSeconds(600), IsHdr: true, HasSound: true);

    [Test]
    public void Create_WithoutLimits_KeepsSizeAndRate()
    {
        ExportPlan plan = Plan(new ExportPreset());

        Assert.That((plan.Width, plan.Height, plan.FramesPerSecond), Is.EqualTo((3840, 2160, 60)));
        Assert.That(plan.Codec, Is.EqualTo(VideoCodec.H264));
        Assert.That(plan.AudioBitsPerSecond, Is.EqualTo(192_000));
    }

    [TestCase(3840, 2160, 1080, 1920, 1080)]
    [TestCase(2560, 1440, 1080, 1920, 1080)]
    [TestCase(3440, 1440, 1080, 2580, 1080)]
    [TestCase(2160, 3840, 1080, 1080, 1920)]
    [TestCase(1920, 1080, 1440, 1920, 1080)]
    [TestCase(1001, 601, 1080, 1000, 600)]
    public void Create_ShortSideLimit_ScalesDownAndNeverUp(int width, int height, int limit, int outWidth, int outHeight)
    {
        ExportPlan plan = Plan(new ExportPreset { MaxShortSide = limit }, crop: new PixelRect(0, 0, width, height));

        Assert.That((plan.Width, plan.Height), Is.EqualTo((outWidth, outHeight)));
    }

    [TestCase(1333, 777, 480)]
    [TestCase(2000, 999, 720)]
    [TestCase(555, 1555, 540)]
    public void Create_AnyCrop_GivesEvenSizesWithItsShape(int width, int height, int limit)
    {
        ExportPlan plan = Plan(new ExportPreset { MaxShortSide = limit }, crop: new PixelRect(10, 10, width, height));

        Assert.That(plan.Width % 2 + plan.Height % 2, Is.Zero);
        Assert.That((double)plan.Width / plan.Height, Is.EqualTo((double)width / height).Within(0.01));
    }

    [TestCase(100, 100, 192, 192)]
    [TestCase(96, 600, 192, 1200)]
    [TestCase(600, 64, 1200, 128)]
    public void Create_CropBelowEncoderMinimum_IsEnlargedJustEnough(int width, int height, int outWidth, int outHeight)
    {
        ExportPlan plan = Plan(new ExportPreset(), crop: new PixelRect(0, 0, width, height));

        Assert.That((plan.Width, plan.Height), Is.EqualTo((outWidth, outHeight)));
    }

    [Test]
    public void Create_ShortSideLimitBelowEncoderMinimum_StaysAtTheMinimum()
    {
        ExportPlan plan = Plan(new ExportPreset { MaxShortSide = 100 });

        Assert.That((plan.Width, plan.Height), Is.EqualTo((228, 128)));
    }

    [Test]
    public void Create_CropWiderThanH264Allows_IsScaledToFit()
    {
        ClipInfo wide = new(5120, 1440, 60, TimeSpan.FromSeconds(10), IsHdr: false, HasSound: false);
        var edit = new ClipEdit(default, wide.Duration, new PixelRect(0, 0, 5120, 1440), false, ToneCurve.Exact);

        ExportPlan h264 = ExportPlan.Create(wide, edit, new ExportPreset(), findAv1Frame: Never);
        ExportPlan hevc = ExportPlan.Create(wide, edit, new ExportPreset { Codec = VideoCodec.Hevc }, findAv1Frame: Never);

        Assert.That((h264.Width, h264.Height), Is.EqualTo((4096, 1152)));
        Assert.That((hevc.Width, hevc.Height), Is.EqualTo((5120, 1440)));
    }

    [Test]
    public void Create_CropOutsideThePicture_Throws() =>
        Assert.That(() => Plan(new ExportPreset(), crop: new PixelRect(4000, 0, 10, 10)), Throws.ArgumentException);

    [TestCase(60, 60, 60)]
    [TestCase(60, 30, 30)]
    [TestCase(30, 60, 30)]
    public void Create_FrameRate_IsTheLowerOne(int clip, int preset, int expected)
    {
        ClipInfo info = Uhd with { FramesPerSecond = clip };

        ExportPlan plan = ExportPlan.Create(info, Edit(10), new ExportPreset { MaxFramesPerSecond = preset }, findAv1Frame: Never);

        Assert.That(plan.FramesPerSecond, Is.EqualTo(expected));
    }

    [Test]
    public void Create_GoodH264At1080p60_UsesAboutATenthOfABitPerPixel()
    {
        ExportPlan plan = Plan(new ExportPreset { MaxShortSide = 1080 });

        Assert.That(plan.VideoBitsPerSecond / (1920.0 * 1080 * 60), Is.EqualTo(0.1).Within(0.001));
    }

    [TestCase(VideoCodec.H264, ExportQuality.Best, 1.4)]
    [TestCase(VideoCodec.H264, ExportQuality.Small, 0.5)]
    [TestCase(VideoCodec.Hevc, ExportQuality.Good, 0.65)]
    [TestCase(VideoCodec.Av1, ExportQuality.Good, 0.55)]
    public void Create_CodecAndQuality_ScaleTheBitRate(VideoCodec codec, ExportQuality quality, double factor)
    {
        ExportPlan good = Plan(new ExportPreset { MaxShortSide = 1080 });

        ExportPlan plan = Plan(new ExportPreset { MaxShortSide = 1080, Codec = codec, Quality = quality }, canEncodeAv1: true);

        Assert.That((double)plan.VideoBitsPerSecond / good.VideoBitsPerSecond, Is.EqualTo(factor).Within(0.001));
    }

    [TestCase(VideoCodec.H264, false)]
    [TestCase(VideoCodec.Hevc, true)]
    [TestCase(VideoCodec.Av1, true)]
    public void Create_KeepHdr_NotWithH264(VideoCodec codec, bool expected)
    {
        ExportPlan plan = Plan(new ExportPreset { Codec = codec, KeepHdr = true }, canEncodeAv1: true);

        Assert.That(plan.Hdr, Is.EqualTo(expected));
    }

    [TestCase(true, false, VideoCodec.Av1)]
    [TestCase(true, true, VideoCodec.Av1)]
    [TestCase(false, false, VideoCodec.H264)]
    [TestCase(false, true, VideoCodec.Hevc)]
    public void Create_AutomaticCodec_PrefersAv1(bool canEncodeAv1, bool keepHdr, VideoCodec expected)
    {
        ExportPlan plan = Plan(new ExportPreset { KeepHdr = keepHdr }, canEncodeAv1: canEncodeAv1);

        Assert.That((plan.Codec, plan.Hdr), Is.EqualTo((expected, keepHdr)));
    }

    [Test]
    public void Create_SdrClipWithKeepHdr_StaysSdr()
    {
        ExportPlan plan = ExportPlan.Create(Uhd with { IsHdr = false }, Edit(10), new ExportPreset { KeepHdr = true }, findAv1Frame: Always);

        Assert.That(plan.Hdr, Is.False);
    }

    [TestCase(false, false)]
    [TestCase(true, true)]
    public void Create_MutedOrSilent_HasNoSound(bool hasSound, bool mute)
    {
        ExportPlan plan = ExportPlan.Create(Uhd with { HasSound = hasSound }, Edit(10) with { Mute = mute }, new ExportPreset(), findAv1Frame: Never);

        Assert.That(plan.AudioBitsPerSecond, Is.Zero);
    }

    [TestCase(5)]
    [TestCase(20)]
    [TestCase(60)]
    [TestCase(180)]
    [TestCase(600)]
    public void Create_SizeLimit_EstimateStaysBelowIt(int seconds)
    {
        foreach (ExportPreset preset in ExportPreset.Defaults.Where(p => p.MaxMegabytes is not null))
        {
            ExportPlan plan = Plan(preset, seconds, canEncodeAv1: true);

            Assert.That(plan.EstimatedBytes, Is.LessThanOrEqualTo(preset.MaxMegabytes!.Value * 1_000_000), preset.Name);
            Assert.That(plan.AudioBitsPerSecond, Is.EqualTo(128_000));
        }
    }

    [Test]
    public void Create_GenerousSizeLimit_UsesNoMoreThanBestQuality()
    {
        ExportPlan best = Plan(new ExportPreset { Quality = ExportQuality.Best, MaxShortSide = 1080 }, seconds: 2);

        ExportPlan limited = Plan(new ExportPreset { MaxMegabytes = 500, MaxShortSide = 1080 }, seconds: 2);

        Assert.That(limited.VideoBitsPerSecond, Is.EqualTo(best.VideoBitsPerSecond));
    }

    [TestCase(10, 1080, 60)]
    [TestCase(30, 900, 60)]
    [TestCase(60, 720, 60)]
    [TestCase(90, 720, 30)]
    [TestCase(180, 480, 30)]
    public void Create_LongerClipInto20Megabytes_StepsDownInSizeThenRate(int seconds, int height, int rate)
    {
        ExportPlan plan = Plan(new ExportPreset { MaxMegabytes = 20, MaxShortSide = 1080 }, seconds);

        Assert.That((plan.Height, plan.FramesPerSecond), Is.EqualTo((height, rate)));
    }

    [Test]
    public void Create_EfficientCodec_KeepsMoreResolutionThanH264()
    {
        ExportPlan h264 = Plan(new ExportPreset { MaxMegabytes = 20 }, seconds: 30);

        ExportPlan av1 = Plan(new ExportPreset { MaxMegabytes = 20, Codec = VideoCodec.Av1 }, seconds: 30, canEncodeAv1: true);

        Assert.That(av1.Height, Is.GreaterThan(h264.Height));
    }

    [Test]
    public void Create_TooLongToEverFit_ReportsTheSizeItWouldBe()
    {
        ExportPlan plan = Plan(new ExportPreset { MaxMegabytes = 1 }, seconds: 600);

        Assert.That(plan.EstimatedBytes, Is.GreaterThan(1_000_000));
        Assert.That((plan.Height, plan.FramesPerSecond), Is.EqualTo((480, 30)));
    }

    [Test]
    public void Create_Trimmed_EstimatesOnlyThePartKept()
    {
        var preset = new ExportPreset { MaxShortSide = 1080 };
        ExportPlan whole = ExportPlan.Create(Uhd, Edit(100), preset, findAv1Frame: Never);

        ExportPlan part = ExportPlan.Create(Uhd, Edit(100) with { Start = TimeSpan.FromSeconds(75) }, preset, findAv1Frame: Never);

        Assert.That((double)part.EstimatedBytes / whole.EstimatedBytes, Is.EqualTo(0.25).Within(0.01));
    }

    [Test]
    public void Create_LoweredBudget_LowersTheBitRateEvenWhenBestQualityFits()
    {
        var preset = new ExportPreset { MaxMegabytes = 500, MaxShortSide = 1080 };
        ExportPlan full = ExportPlan.Create(Uhd, Edit(2), preset, findAv1Frame: Never);

        ExportPlan lowered = ExportPlan.Create(Uhd, Edit(2), preset, findAv1Frame: Never, 0.5);

        Assert.That(lowered.VideoBitsPerSecond, Is.EqualTo(full.VideoBitsPerSecond / 2).Within(1));
    }

    // The Radeon RX 7000 series only takes multiples of 64 by 16, and 1920 by 1080.
    [TestCase(1656, 1388, null, false, 1664, 1392)]
    [TestCase(1656, 1388, VideoCodec.Av1, true, 1664, 1392)]
    [TestCase(2560, 1080, null, false, 2560, 1088)]
    [TestCase(330, 202, null, false, 384, 208)]
    [TestCase(1664, 1392, null, false, 1664, 1392)]
    [TestCase(1920, 1080, null, false, 1920, 1080)]
    public void Create_SizeTheAv1EncoderRefuses_GetsALargerFrame(
        int width, int height, VideoCodec? wanted, bool keepHdr, int frameWidth, int frameHeight)
    {
        ExportPlan plan = PlanOnGrid(new ExportPreset { Codec = wanted, KeepHdr = keepHdr }, 10, new PixelRect(0, 0, width, height));

        Assert.That((plan.Codec, plan.Hdr), Is.EqualTo((VideoCodec.Av1, keepHdr)));
        Assert.That((plan.Width, plan.Height), Is.EqualTo((width, height)));
        Assert.That(plan.Frame, Is.EqualTo((frameWidth, frameHeight)));
    }

    [TestCase(VideoCodec.H264)]
    [TestCase(VideoCodec.Hevc)]
    public void Create_OtherCodecInASizeAv1Refuses_HasNoBars(VideoCodec codec)
    {
        ExportPlan plan = PlanOnGrid(new ExportPreset { Codec = codec }, 10, new PixelRect(0, 0, 1656, 1388));

        Assert.That((plan.Codec, plan.Frame), Is.EqualTo((codec, (1656, 1388))));
    }

    [TestCase(false, VideoCodec.H264)]
    [TestCase(true, VideoCodec.Hevc)]
    public void Create_Av1WantedWithoutAnEncoder_TakesAnotherCodec(bool keepHdr, VideoCodec expected)
    {
        ExportPlan plan = Plan(new ExportPreset { Codec = VideoCodec.Av1, KeepHdr = keepHdr });

        Assert.That(plan.Codec, Is.EqualTo(expected));
    }

    [TestCase(1656, 1388, 1664, 1392, 4, 2)]
    [TestCase(330, 202, 384, 208, 26, 2)]
    [TestCase(200, 130, 256, 144, 28, 6)]
    [TestCase(1920, 1080, 1920, 1080, 0, 0)]
    public void Picture_LargerFrame_IsInTheMiddleAtEvenPositions(int width, int height, int frameWidth, int frameHeight, int x, int y)
    {
        ExportPlan plan = Plan(new ExportPreset()) with { Width = width, Height = height, Frame = (frameWidth, frameHeight) };

        Assert.That(plan.Picture, Is.EqualTo(new PixelRect(x, y, width, height)));
    }

    [TestCase(null)]
    [TestCase(8)]
    [TestCase(20)]
    [TestCase(50)]
    public void Create_Av1OnlyInSomeSizes_DiffersOnlyInTheFrame(double? megabytes)
    {
        var preset = new ExportPreset { MaxMegabytes = megabytes, MaxShortSide = 1440 };
        bool padded = false;
        foreach ((int width, int height) in new[] { (1656, 1388), (1920, 1080), (2560, 1440), (3440, 1440), (3840, 2160), (367, 1187), (5814, 598) })
        {
            ClipInfo clip = Uhd with { Width = width, Height = height };
            for (int seconds = 5; seconds <= 200; seconds += 5)
            {
                ClipEdit edit = Edit(seconds) with { Crop = new PixelRect(0, 0, width, height) };
                ExportPlan all = ExportPlan.Create(clip, edit, preset, Always);

                ExportPlan some = ExportPlan.Create(clip, edit, preset, OnGrid);

                Assert.That(some with { Frame = all.Frame }, Is.EqualTo(all));
                Assert.That(VideoDevice.IsOnAv1Grid(some.Frame.Width, some.Frame.Height), Is.True, some.ToString());
                Assert.That(some.Frame.Width - some.Width, Is.InRange(0, 63), some.ToString());
                Assert.That(some.Frame.Height - some.Height, Is.InRange(0, 15), some.ToString());
                padded |= some.Frame != all.Frame;
            }
        }

        Assert.That(padded, Is.True);
    }

    private static (int Width, int Height)? Always(int width, int height) => (width, height);

    private static (int Width, int Height)? Never(int width, int height) => null;

    private static (int Width, int Height)? OnGrid(int width, int height) =>
        VideoDevice.IsOnAv1Grid(width, height) ? (width, height) : new Av1Step(64, 16, IsCertain: true).FrameFor(width, height);

    private static ExportPlan PlanOnGrid(ExportPreset preset, int seconds, PixelRect crop) =>
        ExportPlan.Create(Uhd, Edit(seconds) with { Crop = crop }, preset, OnGrid);

    private static ClipEdit Edit(int seconds) =>
        new(default, TimeSpan.FromSeconds(seconds), new PixelRect(0, 0, 3840, 2160), false, ToneCurve.Balanced);

    private static ExportPlan Plan(ExportPreset preset, int seconds = 10, PixelRect? crop = null, bool canEncodeAv1 = false)
    {
        ClipInfo clip = crop is { Width: > 0 } part && (part.Width > 3840 || part.Height > 2160)
            ? Uhd with { Width = part.Width, Height = part.Height }
            : Uhd;
        return ExportPlan.Create(clip, Edit(seconds) with { Crop = crop ?? new PixelRect(0, 0, 3840, 2160) }, preset, canEncodeAv1 ? Always : Never);
    }
}
