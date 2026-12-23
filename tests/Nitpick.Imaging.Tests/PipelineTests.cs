using NUnit.Framework;

namespace Nitpick.Imaging.Tests;

/// <summary>Color guarantees of the path from monitor captures to SDR and PQ output.</summary>
public sealed class PipelineTests
{
    private const float HdrWhiteNits = 200f;

    [TestCase(80f)]
    [TestCase(200f)]
    [TestCase(203f)]
    [TestCase(480f)]
    public void ExactCurve_AllSdrLevelsOnHdrMonitor_ReturnUnchanged(float sdrWhiteNits)
    {
        float white = sdrWhiteNits / ColorMath.ScRgbWhiteNits;
        LinearImage image = RegionCompositor.Compose([Ramp(0, white)], new PixelRect(0, 0, 256, 1), sdrWhiteNits);

        byte[] sdr = SdrRenderer.Render(image, new ToneMapSettings(ToneCurve.Exact));

        Assert.That(Reds(sdr), Is.EqualTo(Enumerable.Range(0, 256)));
    }

    [TestCase(ToneCurve.Soft)]
    [TestCase(ToneCurve.Balanced)]
    public void HighlightCurves_SdrOnlyImageWithMeasuredPeak_ReturnUnchanged(ToneCurve curve)
    {
        LinearImage image = RegionCompositor.Compose([Ramp(0, 2.5f)], new PixelRect(0, 0, 256, 1), HdrWhiteNits);

        byte[] sdr = SdrRenderer.Render(image, new ToneMapSettings(curve, HdrContent.Analyze(image).Peak));

        Assert.That(Reds(sdr), Is.EqualTo(Enumerable.Range(0, 256)));
    }

    [Test]
    public void Compose_SameContentOnHdrAndSdrMonitor_MatchesInSdrAndPq()
    {
        MonitorFrame[] frames = [Ramp(0, HdrWhiteNits / ColorMath.ScRgbWhiteNits), Ramp(256, 1f)];

        LinearImage image = RegionCompositor.Compose(frames, new PixelRect(0, 0, 512, 1), HdrWhiteNits);
        int[] sdr = Reds(SdrRenderer.Render(image, new ToneMapSettings(ToneCurve.Soft, Peak: 5f)));
        ushort[] pq = PqRenderer.Render(image);

        Assert.That(sdr[..256], Is.EqualTo(sdr[256..]));
        for (int i = 0; i < 256; i++)
        {
            // Half floats round differently at the two white levels, which may tip a value to the next 12-bit code.
            Assert.That((int)pq[i * 4], Is.EqualTo((int)pq[(256 + i) * 4]).Within(16));
        }

        Assert.That(NitsOfRed(pq, 255), Is.EqualTo(HdrWhiteNits).Within(0.1).Percent);
    }

    [Test]
    public void Compose_RegionWithUncoveredCorner_LeavesItTransparent()
    {
        MonitorFrame[] frames = [Solid(new PixelRect(0, 0, 2, 1), 1f), Solid(new PixelRect(2, -1, 1, 2), 1f)];

        LinearImage image = RegionCompositor.Compose(frames, new PixelRect(0, -1, 3, 2), HdrWhiteNits);
        byte[] sdr = SdrRenderer.Render(image, new ToneMapSettings(ToneCurve.Exact));

        int[] alpha = [.. sdr.Where((_, i) => i % 4 == 3).Select(a => (int)a)];
        Assert.That(alpha, Is.EqualTo(new[] { 0, 0, 255, 255, 255, 255 }));
    }

    [TestCase(ToneCurve.Exact)]
    [TestCase(ToneCurve.Soft)]
    [TestCase(ToneCurve.Balanced)]
    public void Map_IncreasingBrightness_NeverGetsDarkerOrExceedsWhite(ToneCurve curve)
    {
        var settings = new ToneMapSettings(curve, Peak: 5f);
        float previous = 0f;
        for (float value = 0f; value <= 12f; value += 0.01f)
        {
            float mapped = SdrRenderer.Map(value, value, value, settings, HdrWhiteNits).G;
            Assert.That(mapped, Is.GreaterThanOrEqualTo(previous - 1e-5f).And.LessThanOrEqualTo(1f), $"at {value}");
            previous = mapped;
        }

        Assert.That(previous, Is.EqualTo(1f).Within(1e-4f));
    }

    [TestCase(ToneCurve.Soft)]
    [TestCase(ToneCurve.Balanced)]
    public void Map_HighlightCurves_KeepDetailAboveWhite(ToneCurve curve)
    {
        var settings = new ToneMapSettings(curve, Peak: 5f);

        float dimmer = SdrRenderer.Map(1.5f, 1.5f, 1.5f, settings, HdrWhiteNits).G;
        float brighter = SdrRenderer.Map(3f, 3f, 3f, settings, HdrWhiteNits).G;

        Assert.That(ColorMath.EncodeSrgb(brighter) - ColorMath.EncodeSrgb(dimmer), Is.GreaterThan(5f / 255f));
    }

    [TestCase(ToneCurve.Exact)]
    [TestCase(ToneCurve.Soft)]
    [TestCase(ToneCurve.Balanced)]
    public void Map_SaturatedRedSlightlyAboveWhite_StaysRed(ToneCurve curve)
    {
        (float r, float g, float b) = SdrRenderer.Map(1.3f, 0f, 0f, new ToneMapSettings(curve, Peak: 7.5f), HdrWhiteNits);

        Assert.That(r, Is.GreaterThan(0.6f));
        Assert.That(MathF.Max(g, b), Is.LessThan(0.01f));
    }

    [Test]
    public void PqCurve_KnownReferencePoints_MatchSt2084()
    {
        Assert.That(ColorMath.EncodePq(100), Is.EqualTo(0.5081).Within(0.0001));
        Assert.That(ColorMath.EncodePq(1000), Is.EqualTo(0.7518).Within(0.0001));
        Assert.That(ColorMath.EncodePq(10000), Is.EqualTo(1).Within(1e-9));
    }

    [Test]
    public void Analyze_SdrOnlyAndHighlightAndWideGamut_DetectsHdrContent()
    {
        var area = new PixelRect(0, 0, 4, 4);
        LinearImage sdr = RegionCompositor.Compose([Solid(area, 2.5f, sdrWhite: 2.5f)], area, HdrWhiteNits);
        LinearImage highlight = RegionCompositor.Compose([Solid(area, 5f, sdrWhite: 2.5f)], area, HdrWhiteNits);
        LinearImage wideGamut = RegionCompositor.Compose([Solid(area, 0.5f, blue: -0.2f, sdrWhite: 2.5f)], area, HdrWhiteNits);

        Assert.That(HdrContent.Analyze(sdr).IsHdr, Is.False);
        Assert.That(HdrContent.Analyze(highlight).IsHdr, Is.True);
        Assert.That(HdrContent.Analyze(highlight).Peak, Is.EqualTo(2f).Within(0.05f));
        Assert.That(HdrContent.Analyze(wideGamut).IsHdr, Is.True);
    }

    [TestCase(ToneCurve.Exact, 1f, 1f)]
    [TestCase(ToneCurve.Exact, 5f, 1f)]
    [TestCase(ToneCurve.Soft, 1f, 1f)]
    [TestCase(ToneCurve.Balanced, 1f, 1f)]
    [TestCase(ToneCurve.Soft, 5f, 1f)]
    [TestCase(ToneCurve.Balanced, 5f, 1f)]
    [TestCase(ToneCurve.Exact, 1f, 2f)]
    public void Render_EveryHalfValueInEveryChannel_MatchesMap(ToneCurve curve, float peak, float exposure)
    {
        const int values = 0x10000;
        const int rows = 4;
        var image = new LinearImage(values, rows, HdrWhiteNits);
        for (int bits = 0; bits < values; bits++)
        {
            Half v = BitConverter.UInt16BitsToHalf((ushort)bits);
            Half[][] pixels = [[v, v, v, v], [v, Half.Zero, Half.One, Half.One], [(Half)0.25, v, Half.NaN, Half.Zero], [(Half)(-1), (Half)0.5, v, Half.One]];
            for (int y = 0; y < rows; y++)
                pixels[y].CopyTo(image.Row(y)[(bits * 4)..]);
        }

        var settings = new ToneMapSettings(curve, peak, exposure);
        byte[] rendered = SdrRenderer.Render(image, settings);

        var expected = new byte[rendered.Length];
        for (int i = 0; i < expected.Length; i += 4)
        {
            Half[] source = image.Pixels;
            (float r, float g, float b) = SdrRenderer.Map(
                (float)source[i], (float)source[i + 1], (float)source[i + 2], settings, HdrWhiteNits);
            expected[i] = SrgbByte(r);
            expected[i + 1] = SrgbByte(g);
            expected[i + 2] = SrgbByte(b);
            expected[i + 3] = source[i + 3] > Half.Zero ? byte.MaxValue : byte.MinValue;
        }

        Assert.That(rendered.AsSpan().CommonPrefixLength(expected), Is.EqualTo(expected.Length));

        static byte SrgbByte(float linear) => (byte)(ColorMath.EncodeSrgb(Math.Clamp(linear, 0f, 1f)) * 255f + 0.5f);
    }

    private static int[] Reds(byte[] rgba) => [.. rgba.Where((_, i) => i % 4 == 0).Select(v => (int)v)];

    private static double NitsOfRed(ushort[] rgba, int pixel) => ColorMath.DecodePq(rgba[pixel * 4] / 65535.0);

    /// <summary>A 256 x 1 monitor showing every SDR gray level.</summary>
    private static MonitorFrame Ramp(int x, float sdrWhite)
    {
        var pixels = new Half[256 * 4];
        for (int i = 0; i < 256; i++)
        {
            var value = (Half)(ColorMath.DecodeSrgb(i / 255f) * sdrWhite);
            pixels.AsSpan(i * 4, 3).Fill(value);
            pixels[i * 4 + 3] = Half.One;
        }

        return new MonitorFrame(new PixelRect(x, 0, 256, 1), sdrWhite, pixels);
    }

    private static MonitorFrame Solid(PixelRect bounds, float value, float? blue = null, float sdrWhite = 1f)
    {
        var pixels = new Half[bounds.Width * bounds.Height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = pixels[i + 1] = (Half)value;
            pixels[i + 2] = (Half)(blue ?? value);
            pixels[i + 3] = Half.One;
        }

        return new MonitorFrame(bounds, sdrWhite, pixels);
    }
}
