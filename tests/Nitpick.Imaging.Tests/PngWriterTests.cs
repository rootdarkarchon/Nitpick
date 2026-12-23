using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;

namespace Nitpick.Imaging.Tests;

/// <summary>Reads files back with an independent minimal decoder written from the PNG specification.</summary>
public sealed class PngWriterTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void WritePq_NoisyImage_DecodesToSamePixelsAndIsTaggedPq(bool withTransparency)
    {
        const int width = 37;
        const int height = 23;
        ushort[] rgba = NoiseAndGradient(width, height, withTransparency);
        using var stream = new MemoryStream();

        PngWriter.WritePq(stream, width, height, rgba, CompressionLevel.Fastest);

        Dictionary<string, byte[]> chunks = ReadChunks(stream.ToArray());
        Assert.That(chunks["cICP"], Is.EqualTo(new byte[] { 9, 16, 0, 1 }));
        Assert.That(chunks["IHDR"][8], Is.EqualTo(16));
        Assert.That(chunks["IHDR"][9], Is.EqualTo(withTransparency ? 6 : 2));
        int channels = withTransparency ? 4 : 3;
        byte[] raw = Unfilter(chunks["IDAT"], height, channels * 2);
        for (int i = 0; i < width * height * channels; i++)
        {
            ushort expected = rgba[i / channels * 4 + i % channels];
            Assert.That(BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(i * 2)), Is.EqualTo(expected), $"sample {i}");
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void WriteIndexed_FewColors_DecodesToSamePixels(bool withTransparency)
    {
        const int width = 61;
        const int height = 40;
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int color = i * 7 % 255;
            bool isTransparent = withTransparency && i % 11 == 0;
            byte[] pixel = isTransparent ? [0, 0, 0, 0] : [(byte)color, (byte)(255 - color), (byte)(color * 3), 255];
            pixel.CopyTo(rgba, i * 4);
        }

        Assert.That(Decode(rgba, width, height), Is.EqualTo(rgba));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void WriteNearLossless_NoiseGradientsAndFlatAreas_StaysWithinTheLimit(bool withTransparency)
    {
        const int width = 97;
        const int height = 80;
        var random = new Random(1);
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte alpha = withTransparency ? (byte)random.Next(256) : byte.MaxValue;
                byte[] pixel = (y / 20) switch
                {
                    0 => [(byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), alpha],
                    1 => [(byte)(x * 2), (byte)(255 - x), (byte)(y + x), alpha],
                    2 => [(byte)random.Next(4), (byte)(252 + random.Next(4)), (byte)(x % 2 * 255), alpha],
                    _ => [31, 32, 34, 255],
                };
                pixel.CopyTo(rgba, (y * width + x) * 4);
            }
        }

        using var stream = new MemoryStream();
        PngWriter.WriteNearLossless(stream, width, height, rgba, CompressionLevel.Fastest);

        Dictionary<string, byte[]> chunks = ReadChunks(stream.ToArray());
        int channels = withTransparency ? 4 : 3;
        Assert.That(chunks["IHDR"][9], Is.EqualTo(withTransparency ? 6 : 2));
        byte[] raw = Unfilter(chunks["IDAT"], height, channels);
        int largest = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            (int pixel, int channel) = Math.DivRem(i, channels);
            int error = Math.Abs(raw[i] - rgba[pixel * 4 + channel]);
            bool insideFlatArea = pixel / width > 60 && pixel % width > 0;
            if (channel == 3 || insideFlatArea)
                Assert.That(error, Is.Zero, $"pixel {pixel}, channel {channel}");
            largest = Math.Max(largest, error);
        }

        Assert.That(largest, Is.EqualTo(2));
    }

    /// <summary>Large enough that writing splits these images into several blocks, which must join seamlessly.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void WriteSrgb_SeveralBlocks_DecodesToSamePixels(bool withTransparency)
    {
        const int width = 1000;
        const int height = 1100;
        byte[] rgba = Picture(width, height, withTransparency);
        using var stream = new MemoryStream();

        PngWriter.WriteSrgb(stream, width, height, rgba, CompressionLevel.Fastest);

        AssertExact(stream, rgba, height, withTransparency ? 4 : 3);
    }

    [TestCase(1, 1)]
    [TestCase(37, 1)]
    [TestCase(1, 37)]
    [TestCase(400_000, 3)] // Each row is longer than a block.
    public void WriteSrgbAndNearLossless_UnusualShapes_Decode(int width, int height)
    {
        byte[] rgba = Picture(width, height, withTransparency: false);
        using var exact = new MemoryStream();
        using var near = new MemoryStream();

        PngWriter.WriteSrgb(exact, width, height, rgba, CompressionLevel.Fastest);
        PngWriter.WriteNearLossless(near, width, height, rgba, CompressionLevel.Fastest);

        AssertExact(exact, rgba, height, channels: 3);
        byte[] raw = Unfilter(ReadChunks(near.ToArray())["IDAT"], height, 3);
        Assert.That(raw, Has.Length.EqualTo(width * height * 3));
        Assert.That(Enumerable.Range(0, raw.Length).Max(i => Math.Abs(raw[i] - rgba[i / 3 * 4 + i % 3])), Is.LessThanOrEqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void WritePq_SeveralBlocks_DecodesToSamePixels(bool withTransparency)
    {
        const int width = 700;
        const int height = 800;
        ushort[] rgba = NoiseAndGradient(width, height, withTransparency);
        using var stream = new MemoryStream();

        PngWriter.WritePq(stream, width, height, rgba, CompressionLevel.Fastest);

        int channels = withTransparency ? 4 : 3;
        byte[] raw = Unfilter(ReadChunks(stream.ToArray())["IDAT"], height, channels * 2);
        var expected = new byte[width * height * channels * 2];
        for (int i = 0; i < expected.Length / 2; i++)
            BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(i * 2), rgba[i / channels * 4 + i % channels]);
        Assert.That(raw.AsSpan().SequenceEqual(expected), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void WriteIndexed_SeveralBlocks_DecodesToSamePixels(bool withTransparency)
    {
        const int width = 1500;
        const int height = 1600;
        var random = new Random(1);
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int color = random.Next(200);
            byte[] pixel = withTransparency && color == 0 ? [0, 0, 0, 0] : [(byte)color, (byte)(255 - color), (byte)(color * 3), 255];
            pixel.CopyTo(rgba, i * 4);
        }

        Assert.That(Decode(rgba, width, height).AsSpan().SequenceEqual(rgba), Is.True);
    }

    /// <summary>
    /// The right half is one color across the borders between blocks. The left half repeats from row to row, so filters
    /// that use the row above would win where a block may not use them.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void WriteNearLossless_SeveralBlocks_StaysWithinTheLimitAndKeepsFlatAreas(bool withTransparency)
    {
        const int width = 800;
        const int height = 1500;
        var random = new Random(1);
        byte[] noise = new byte[width * 4];
        random.NextBytes(noise);
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                for (int c = 0; c < 3; c++)
                    rgba[i + c] = x < width / 2 ? (byte)(noise[x * 4 + c] / 2 + y % 7) : (byte)(31 + c);
                rgba[i + 3] = withTransparency && x < width / 2 ? (byte)random.Next(256) : byte.MaxValue;
            }
        }

        using var stream = new MemoryStream();
        PngWriter.WriteNearLossless(stream, width, height, rgba, CompressionLevel.Fastest);

        int channels = withTransparency ? 4 : 3;
        byte[] raw = Unfilter(ReadChunks(stream.ToArray())["IDAT"], height, channels);
        int largest = 0, largestInFlatArea = 0, largestAlpha = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            (int pixel, int channel) = Math.DivRem(i, channels);
            int error = Math.Abs(raw[i] - rgba[pixel * 4 + channel]);
            largest = Math.Max(largest, error);
            if (channel == 3)
                largestAlpha = Math.Max(largestAlpha, error);
            if (pixel >= width && pixel % width > width / 2)
                largestInFlatArea = Math.Max(largestInFlatArea, error);
        }

        Assert.That(largest, Is.EqualTo(2));
        Assert.That(largestInFlatArea, Is.Zero);
        Assert.That(largestAlpha, Is.Zero);
    }

    [TestCase(256, true)]
    [TestCase(257, false)]
    public void TryCreate_ColorCount_DecidesWhetherAPaletteFits(int colors, bool fits)
    {
        var rgba = new byte[colors * 4];
        for (int i = 0; i < colors; i++)
            new byte[] { (byte)i, (byte)(i >> 8), 7, 255 }.CopyTo(rgba, i * 4);

        Assert.That(IndexedImage.TryCreate(colors, 1, rgba) is not null, Is.EqualTo(fits));
    }

    [Test]
    public void TryCreate_PartlyTransparentPixels_IsRefused()
    {
        Assert.That(IndexedImage.TryCreate(1, 1, [255, 0, 0, 128]), Is.Null);
    }

    private static byte[] Decode(byte[] rgba, int width, int height)
    {
        using var stream = new MemoryStream();
        PngWriter.WriteIndexed(stream, IndexedImage.TryCreate(width, height, rgba)!, CompressionLevel.Fastest);

        Dictionary<string, byte[]> chunks = ReadChunks(stream.ToArray());
        Assert.That(chunks["IHDR"][9], Is.EqualTo(3));
        byte[] indices = Unfilter(chunks["IDAT"], height, 1);
        byte[] palette = chunks["PLTE"];
        byte[] alpha = chunks.GetValueOrDefault("tRNS", []);
        return [.. indices.SelectMany(i => new[]
        {
            palette[i * 3], palette[i * 3 + 1], palette[i * 3 + 2], i < alpha.Length ? alpha[i] : byte.MaxValue,
        })];
    }

    private static void AssertExact(MemoryStream stream, byte[] rgba, int height, int channels)
    {
        Dictionary<string, byte[]> chunks = ReadChunks(stream.ToArray());
        Assert.That(chunks["IHDR"][9], Is.EqualTo(channels == 3 ? 2 : 6));
        byte[] raw = Unfilter(chunks["IDAT"], height, channels);
        byte[] expected = [.. rgba.Where((_, i) => i % 4 < channels)];
        Assert.That(raw.AsSpan().SequenceEqual(expected), Is.True);
    }

    /// <summary>Noise, gradients and flat areas in bands of rows.</summary>
    private static byte[] Picture(int width, int height, bool withTransparency)
    {
        var random = new Random(1);
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                for (int c = 0; c < 3; c++)
                {
                    rgba[i + c] = (y / 50 % 3) switch
                    {
                        0 => (byte)random.Next(256),
                        1 => (byte)(x + y * c),
                        _ => 40,
                    };
                }

                rgba[i + 3] = withTransparency ? (byte)random.Next(256) : byte.MaxValue;
            }
        }

        return rgba;
    }

    private static ushort[] NoiseAndGradient(int width, int height, bool withTransparency)
    {
        var random = new Random(1);
        var rgba = new ushort[width * height * 4];
        for (int i = 0; i < rgba.Length; i++)
        {
            int row = i / (width * 4);
            rgba[i] = (row % 3) switch
            {
                0 => (ushort)random.Next(65536),
                1 => (ushort)(i * 11),
                _ => (ushort)(row * 900),
            };
            if (i % 4 == 3)
                rgba[i] = withTransparency && row == 0 ? ushort.MinValue : ushort.MaxValue;
        }

        return rgba;
    }

    /// <summary>Returns the chunks by type, with all IDAT chunks joined, and checks their checksums.</summary>
    private static Dictionary<string, byte[]> ReadChunks(byte[] file)
    {
        var chunks = new Dictionary<string, byte[]>();
        for (int position = 8; position < file.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(position));
            string type = Encoding.ASCII.GetString(file, position + 4, 4);
            byte[] data = file[(position + 8)..(position + 8 + length)];
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(position + 8 + length));
            Assert.That(crc, Is.EqualTo(Crc(file.AsSpan(position + 4, length + 4))), $"checksum of {type}");
            if (type == "IDAT" && chunks.TryGetValue(type, out byte[]? before))
                chunks[type] = [.. before, .. data];
            else
                chunks.Add(type, data);
            position += length + 12;
        }

        return chunks;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }

        return ~crc;
    }

    private static uint Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (byte value in data)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }

        return b << 16 | a;
    }

    private static byte[] Unfilter(byte[] compressed, int height, int pixelBytes)
    {
        using var zlib = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        zlib.CopyTo(decoded);
        byte[] data = decoded.ToArray();
        Assert.That(BinaryPrimitives.ReadUInt32BigEndian(compressed.AsSpan(compressed.Length - 4)), Is.EqualTo(Adler32(data)));
        int stride = data.Length / height - 1;
        var raw = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            int filter = data[y * (stride + 1)];
            for (int x = 0; x < stride; x++)
            {
                int a = x >= pixelBytes ? raw[y * stride + x - pixelBytes] : 0;
                int b = y > 0 ? raw[(y - 1) * stride + x] : 0;
                int c = x >= pixelBytes && y > 0 ? raw[(y - 1) * stride + x - pixelBytes] : 0;
                int p = a + b - c;
                int predictor = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Math.Abs(p - a) <= Math.Abs(p - b) && Math.Abs(p - a) <= Math.Abs(p - c) ? a
                        : Math.Abs(p - b) <= Math.Abs(p - c) ? b : c,
                    _ => throw new InvalidDataException($"Unexpected filter {filter}"),
                };
                raw[y * stride + x] = (byte)(data[y * (stride + 1) + 1 + x] + predictor);
            }
        }

        return raw;
    }
}
