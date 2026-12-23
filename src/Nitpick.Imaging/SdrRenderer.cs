using System.Runtime.CompilerServices;

namespace Nitpick.Imaging;

/// <summary>Tone maps a master image to 8-bit sRGB.</summary>
public static class SdrRenderer
{
    /// <summary>
    /// How far the highlight curves move compressed colors toward white, which conveys brightness SDR cannot show.
    /// <see cref="ToneCurve.Exact"/> moves them fully because it has no other way to show it.
    /// </summary>
    private const float HighlightDesaturation = 0.5f;

    /// <summary>Where <see cref="ToneCurve.Soft"/> starts compressing, relative to SDR white.</summary>
    private const float SoftKnee = 0.5f;

    private static readonly Half[] LinearByByte = [.. Enumerable.Range(0, 256).Select(v => (Half)ColorMath.DecodeSrgb(v / 255f))];

    /// <summary>The sRGB byte for every half-float bit pattern.</summary>
    private static readonly Lazy<byte[]> ByteByLinear = new(() =>
    {
        var table = new byte[0x10000];
        for (int bits = 0; bits < table.Length; bits++)
        {
            var linear = (float)BitConverter.UInt16BitsToHalf((ushort)bits);
            table[bits] = float.IsNaN(linear) ? (byte)0 : ToByte(linear);
        }

        return table;
    });

    /// <summary>Returns interleaved 8-bit sRGB RGBA.</summary>
    public static byte[] Render(LinearImage image, ToneMapSettings settings)
    {
        var output = new byte[image.Pixels.Length];
        int stride = image.Width * LinearImage.Channels;
        byte[] bytes = ByteByLinear.Value;

        // Without exposure or a shoulder below white, the curve leaves everything up to SDR white as it is.
        bool keepsSdr = settings.Exposure == 1f && (settings.Curve == ToneCurve.Exact || settings.Peak <= 1f);
        Parallel.For(0, image.Height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (y) =>
        {
            ReadOnlySpan<Half> source = image.Row(y);
            Span<byte> target = output.AsSpan(y * stride, stride);
            for (int i = 0; i < source.Length; i += LinearImage.Channels)
            {
                ushort red = BitConverter.HalfToUInt16Bits(source[i]);
                ushort green = BitConverter.HalfToUInt16Bits(source[i + 1]);
                ushort blue = BitConverter.HalfToUInt16Bits(source[i + 2]);
                if (keepsSdr && IsUpToWhite(red) && IsUpToWhite(green) && IsUpToWhite(blue))
                {
                    target[i] = bytes[red];
                    target[i + 1] = bytes[green];
                    target[i + 2] = bytes[blue];
                }
                else
                {
                    (float r, float g, float b) = Map(
                        (float)source[i], (float)source[i + 1], (float)source[i + 2], settings, image.SdrWhiteNits);
                    target[i] = ToByte(r);
                    target[i + 1] = ToByte(g);
                    target[i + 2] = ToByte(b);
                }

                target[i + 3] = source[i + 3] > Half.Zero ? byte.MaxValue : byte.MinValue;
            }
        });
        return output;
    }

    /// <summary>Whether the bits of a half float are a number of at most 1: up to 1.0, or negative.</summary>
    private static bool IsUpToWhite(ushort bits) => bits <= 0x3C00 || (uint)(bits - 0x8000) <= 0x7C00;

    /// <summary>Encodes an image that is already tone mapped. Returns interleaved 8-bit sRGB RGBA.</summary>
    public static byte[] Encode(LinearImage image)
    {
        byte[] bytes = ByteByLinear.Value;
        var output = new byte[image.Pixels.Length];
        int stride = image.Width * LinearImage.Channels;
        Parallel.For(0, image.Height, y =>
        {
            ReadOnlySpan<Half> source = image.Row(y);
            Span<byte> target = output.AsSpan(y * stride, stride);
            for (int i = 0; i < source.Length; i++)
            {
                target[i] = i % LinearImage.Channels == 3
                    ? (byte)(Math.Clamp((float)source[i], 0f, 1f) * byte.MaxValue + 0.5f)
                    : bytes[BitConverter.HalfToUInt16Bits(source[i])];
            }
        });
        return output;
    }

    /// <summary>Decodes 8-bit sRGB RGBA to linear. <see cref="Encode"/> returns the same bytes again.</summary>
    public static LinearImage Decode(int width, int height, byte[] rgba, float sdrWhiteNits)
    {
        var image = new LinearImage(width, height, sdrWhiteNits);
        int stride = width * LinearImage.Channels;
        Parallel.For(0, height, y =>
        {
            ReadOnlySpan<byte> source = rgba.AsSpan(y * stride, stride);
            Span<Half> target = image.Row(y);
            for (int i = 0; i < source.Length; i++)
                target[i] = i % LinearImage.Channels == 3 ? (Half)(source[i] / 255f) : LinearByByte[source[i]];
        });
        return image;
    }

    /// <summary>Tone maps one linear color. The result is linear and can be slightly negative outside sRGB.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static (float R, float G, float B) Map(float r, float g, float b, ToneMapSettings settings, float sdrWhiteNits)
    {
        r *= settings.Exposure;
        g *= settings.Exposure;
        b *= settings.Exposure;
        float max = MathF.Max(r, MathF.Max(g, b));
        if (max <= 0f)
            return (r, g, b);

        float mapped = Compress(max, settings, sdrWhiteNits);
        if (mapped == max)
            return (r, g, b);

        // Whitening follows luminance, not the brightest channel, so a saturated red stays red.
        float luminance = ColorMath.Luminance(MathF.Max(r, 0f), MathF.Max(g, 0f), MathF.Max(b, 0f));
        float strength = settings.Curve == ToneCurve.Exact ? 1f : HighlightDesaturation;
        float towardWhite = (1f - Compress(luminance, settings, sdrWhiteNits) / luminance) * strength;

        // Scaling all channels by the same factor keeps the hue; per-channel curves would shift it.
        float scale = mapped / max;
        return (Mix(r * scale), Mix(g * scale), Mix(b * scale));

        float Mix(float channel) => channel + (mapped - channel) * towardWhite;
    }

    /// <summary>Applies the selected curve to one brightness value.</summary>
    private static float Compress(float value, ToneMapSettings settings, float sdrWhiteNits) => settings.Curve switch
    {
        ToneCurve.Soft => Soft(value, settings.Peak),
        ToneCurve.Balanced => Balanced(value, settings.Peak, sdrWhiteNits),
        _ => MathF.Min(value, 1f),
    };

    /// <summary>Extended Reinhard above the knee: slope 1 at the knee, exactly 1.0 at the peak.</summary>
    private static float Soft(float value, float peak)
    {
        if (peak <= 1f || value <= SoftKnee)
            return MathF.Min(value, 1f);

        const float range = 1f - SoftKnee;
        float t = (value - SoftKnee) / range;
        float tPeak = (peak - SoftKnee) / range;
        return MathF.Min(SoftKnee + range * (t * (1f + t / (tPeak * tPeak)) / (1f + t)), 1f);
    }

    /// <summary>The BT.2390 Hermite spline in PQ space, with both black levels at zero.</summary>
    private static float Balanced(float value, float peak, float sdrWhiteNits)
    {
        if (peak <= 1f)
            return MathF.Min(value, 1f);

        double sourcePeak = ColorMath.EncodePq(peak * sdrWhiteNits);
        double targetPeak = ColorMath.EncodePq(sdrWhiteNits) / sourcePeak;
        double knee = 1.5 * targetPeak - 0.5;
        double e = Math.Min(ColorMath.EncodePq(value * sdrWhiteNits) / sourcePeak, 1);
        if (e <= knee)
            return value;

        double t = (e - knee) / (1 - knee);
        double t2 = t * t;
        double t3 = t2 * t;
        double p = (2 * t3 - 3 * t2 + 1) * knee
            + (t3 - 2 * t2 + t) * (1 - knee)
            + (-2 * t3 + 3 * t2) * targetPeak;
        return (float)Math.Min(ColorMath.DecodePq(p * sourcePeak) / sdrWhiteNits, 1);
    }

    private static byte ToByte(float linear) =>
        (byte)(ColorMath.EncodeSrgb(Math.Clamp(linear, 0f, 1f)) * 255f + 0.5f);
}
