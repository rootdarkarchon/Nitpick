using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Nitpick.Benchmark;

/// <summary>
/// Compares captures with the fixture's known pixels. PNGs are decoded by Windows, not by any code of the measured
/// apps.
/// </summary>
internal static class Verification
{
    /// <summary>Linear level up to which every tone curve keeps SDR colors.</summary>
    private const float Untouched = 0.5f;

    /// <summary>Nearly lossless PNG allows 2, and the round trip through linear light 1 more.</summary>
    private const int SdrLimit = 4;

    /// <summary>In 10-bit PQ codes.</summary>
    private const int PqLimit = 8;

    /// <summary>Bytes of 8-bit sRGB or 16-bit values, interleaved BGRA or RGBA.</summary>
    internal static (int Width, int Height, byte[] Pixels) Decode(byte[] png, bool sixteenBit)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(png);
            writer.StoreAsync().AsTask().GetAwaiter().GetResult();
        }

        BitmapDecoder decoder = BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream).AsTask().GetAwaiter().GetResult();
        PixelDataProvider data = decoder.GetPixelDataAsync(
            sixteenBit ? BitmapPixelFormat.Rgba16 : BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
        return ((int)decoder.PixelWidth, (int)decoder.PixelHeight, data.DetachPixelData());
    }

    /// <summary>Whether a PNG holds 16-bit BT.2020 PQ.</summary>
    internal static bool IsPq(byte[] png)
    {
        if (png.Length < 33 || png[24] != 16)
            return false;
        for (int position = 8; position + 12 <= png.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            ReadOnlySpan<byte> type = png.AsSpan(position + 4, 4);
            if (type.SequenceEqual("cICP"u8))
                return png.AsSpan(position + 8, 4).SequenceEqual<byte>([9, 16, 0, 1]);
            if (type.SequenceEqual("IDAT"u8))
                return false;
            position += 12 + length;
        }

        return false;
    }

    /// <summary>Reads the clock of a moving picture out of a capture that starts at <paramref name="origin"/>.</summary>
    internal static uint? ReadClock(Func<int, int, bool> isBright, Point origin, Size size)
    {
        uint code = 0;
        Rectangle clock = FixtureContent.Clock;
        for (int bit = 0; bit < FixtureContent.ClockCells; bit++)
        {
            int x = clock.X - origin.X + bit * FixtureContent.ClockCell + FixtureContent.ClockCell / 2;
            int y = clock.Y - origin.Y + FixtureContent.ClockCell / 2;
            if (x < 0 || y < 0 || x >= size.Width || y >= size.Height)
                return null;
            if (isBright(x, y))
                code |= 1u << bit;
        }

        return FixtureContent.Stamp(code);
    }

    /// <summary>
    /// Error of an SDR picture in levels of 255. For HDR content only pixels well below SDR white have a known value,
    /// because apps map brighter ones differently.
    /// </summary>
    internal static PictureError Sdr(FixtureContent content, byte[] bgra, Size size, Point origin, uint? stamp) =>
        Compare(size, (x, y, stationary) =>
        {
            int sx = origin.X + x;
            int sy = origin.Y + y;
            int i = (y * size.Width + x) * 4;
            int er;
            int eg;
            int eb;
            if (content.Bgra is { } known && content.Source(sx, sy, stamp, stationary) is { } p)
            {
                int k = (p.Y * content.Width + p.X) * 4;
                (eb, eg, er) = (known[k], known[k + 1], known[k + 2]);
            }
            else
            {
                (float r, float g, float b) = content.ScRgbAt(sx, sy, stamp, stationary);
                (r, g, b) = (r / content.White, g / content.White, b / content.White);
                bool isKnown = content.Bgra is not null || (MathF.Min(r, MathF.Min(g, b)) >= 0 && MathF.Max(r, MathF.Max(g, b)) <= Untouched);
                if (!isKnown)
                    return null;
                (er, eg, eb) = (Srgb(r), Srgb(g), Srgb(b));
            }

            return Math.Max(Math.Abs(bgra[i + 2] - er), Math.Max(Math.Abs(bgra[i + 1] - eg), Math.Abs(bgra[i] - eb)));
        }, content, SdrLimit);

    /// <summary>Error of a PQ picture in 10-bit codes, against the brightness the fixture shows.</summary>
    internal static PictureError Pq(FixtureContent content, byte[] rgba16, Size size, Point origin, uint? stamp) =>
        Compare(size, (x, y, stationary) =>
        {
            ReadOnlySpan<ushort> pixel = MemoryMarshal.Cast<byte, ushort>(rgba16.AsSpan((y * size.Width + x) * 8, 6));
            (float er, float eg, float eb) = ExpectedPq(content, origin.X + x, origin.Y + y, stamp, stationary);
            const double codes = 1023.0 / 65535;
            return Math.Max(
                Math.Abs(pixel[0] * codes - er),
                Math.Max(Math.Abs(pixel[1] * codes - eg), Math.Abs(pixel[2] * codes - eb)));
        }, content, PqLimit);

    /// <summary>The 10-bit BT.2020 PQ codes that stand for a screen position.</summary>
    internal static (float R, float G, float B) ExpectedPq(FixtureContent content, int x, int y, uint? stamp, Rectangle[] stationary)
    {
        (float r, float g, float b) = content.ScRgbAt(x, y, stamp, stationary);
        return (
            PqCode((0.627404f * r + 0.329283f * g + 0.043313f * b) * 80),
            PqCode((0.069097f * r + 0.919540f * g + 0.011362f * b) * 80),
            PqCode((0.016391f * r + 0.088013f * g + 0.895595f * b) * 80));
    }

    /// <summary>SMPTE ST 2084.</summary>
    private static float PqCode(float nits)
    {
        float y = MathF.Pow(Math.Clamp(nits / 10000, 0, 1), 2610f / 16384);
        return 1023 * MathF.Pow((3424f / 4096 + 2413f / 128 * y) / (1 + 2392f / 128 * y), 2523f / 32);
    }

    internal static int Srgb(float linear) =>
        (int)MathF.Round(255 * (linear <= 0.0031308f ? 12.92f * linear : 1.055f * MathF.Pow(linear, 1 / 2.4f) - 0.055f));

    private static PictureError Compare(Size size, Func<int, int, Rectangle[], double?> error, FixtureContent content, int limit)
    {
        Rectangle[] stationary = content.Stationary();
        var rows = new (double Sum, double Max, long Count, int Left, int Right)[size.Height];
        Parallel.For(0, size.Height, y =>
        {
            (double sum, double max, long count, int left, int right) = (0, 0, 0, int.MaxValue, -1);
            for (int x = 0; x < size.Width; x++)
            {
                if (error(x, y, stationary) is not { } value)
                    continue;
                sum += value;
                count++;
                max = Math.Max(max, value);
                if (value > limit)
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                }
            }

            rows[y] = (sum, max, count, left, right);
        });

        double total = rows.Sum(r => r.Sum);
        long compared = rows.Sum(r => r.Count);
        int[] bad = [.. Enumerable.Range(0, size.Height).Where(y => rows[y].Right >= 0)];
        Rectangle area = bad.Length == 0
            ? Rectangle.Empty
            : Rectangle.FromLTRB(bad.Min(y => rows[y].Left), bad[0], bad.Max(y => rows[y].Right) + 1, bad[^1] + 1);
        return new PictureError(
            compared == 0 ? 0 : total / compared, rows.Length == 0 ? 0 : rows.Max(r => r.Max), (double)compared / (size.Width * size.Height), area);
    }
}
