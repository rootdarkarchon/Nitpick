using System.Buffers.Binary;
using System.IO.Compression;

namespace Nitpick.Imaging;

/// <summary>
/// Writes 8-bit sRGB and 16-bit BT.2020 PQ PNG files. Windows' own encoder cannot write the <c>cICP</c> chunk
/// that marks a PNG as PQ.
/// </summary>
public static class PngWriter
{
    /// <summary>BT.2020 primaries, PQ transfer, RGB (identity matrix), full range.</summary>
    private static ReadOnlySpan<byte> Bt2020PqCicp => [9, 16, 0, 1];

    /// <summary>Writes interleaved 8-bit sRGB RGBA. Alpha is dropped when the image is fully opaque.</summary>
    public static void WriteSrgb(Stream stream, int width, int height, byte[] rgba, CompressionLevel level)
    {
        int channels = IsOpaque(rgba) ? 3 : 4;
        WriteStart(stream, width, height, bitDepth: 8, ColorType(channels));
        WriteChunk(stream, "sRGB"u8, [0]);
        int stride = checked(width * channels);
        WriteEnd(stream, height, stride, level, LosslessFilter.Create(stride, channels, (y, row) =>
        {
            ReadOnlySpan<byte> source = rgba.AsSpan(y * width * 4, width * 4);
            if (channels == 4)
            {
                source.CopyTo(row);
                return;
            }

            for (int from = 0, to = 0; from < source.Length; from += 4, to += 3)
                source.Slice(from, 3).CopyTo(row[to..]);
        }));
    }

    /// <summary>
    /// Writes interleaved 8-bit sRGB RGBA with colors that can be off by <see cref="NearLosslessFilter.MaximumError"/>,
    /// which makes photos and games much smaller. Alpha is exact, and dropped when the image is fully opaque.
    /// </summary>
    public static void WriteNearLossless(Stream stream, int width, int height, byte[] rgba, CompressionLevel level)
    {
        int channels = IsOpaque(rgba) ? 3 : 4;
        WriteStart(stream, width, height, bitDepth: 8, ColorType(channels));
        WriteChunk(stream, "sRGB"u8, [0]);
        WriteEnd(stream, height, checked(width * channels), level, NearLosslessFilter.Create(rgba, width, channels));
    }

    /// <summary>Writes an image with a palette.</summary>
    public static void WriteIndexed(Stream stream, IndexedImage image, CompressionLevel level)
    {
        const byte paletteColor = 3;
        WriteStart(stream, image.Width, image.Height, bitDepth: 8, paletteColor);
        WriteChunk(stream, "sRGB"u8, [0]);
        WriteChunk(stream, "PLTE"u8, image.Palette);
        if (image.TransparentIndex is { } transparent)
        {
            var alpha = new byte[transparent + 1];
            alpha.AsSpan(0, transparent).Fill(byte.MaxValue);
            WriteChunk(stream, "tRNS"u8, alpha);
        }

        // Neighboring palette indices are unrelated, so row filters would only hurt compression.
        int width = image.Width;
        WriteEnd(stream, image.Height, width, level, (firstRow, rows) =>
        {
            for (int offset = 0, y = firstRow; offset < rows.Length; offset += width + 1, y++)
            {
                rows[offset] = 0;
                image.Indices.AsSpan(y * width, width).CopyTo(rows[(offset + 1)..]);
            }
        });
    }

    /// <summary>Writes interleaved 16-bit PQ RGBA. Alpha is dropped when the image is fully opaque.</summary>
    public static void WritePq(Stream stream, int width, int height, ushort[] rgba, CompressionLevel level)
    {
        bool opaque = true;
        for (int i = 3; i < rgba.Length && opaque; i += 4)
            opaque = rgba[i] == ushort.MaxValue;

        int channels = opaque ? 3 : 4;
        WriteStart(stream, width, height, bitDepth: 16, ColorType(channels));
        WriteChunk(stream, "cICP"u8, Bt2020PqCicp);
        int stride = checked(width * channels * 2);
        WriteEnd(stream, height, stride, level, LosslessFilter.Create(stride, channels * 2, (y, row) =>
        {
            ReadOnlySpan<ushort> source = rgba.AsSpan(y * width * 4, width * 4);
            for (int from = 0, to = 0; from < source.Length; from += 4)
            {
                for (int c = 0; c < channels; c++, to += 2)
                    BinaryPrimitives.WriteUInt16BigEndian(row[to..], source[from + c]);
            }
        }));
    }

    private static bool IsOpaque(ReadOnlySpan<byte> rgba)
    {
        for (int i = 3; i < rgba.Length; i += 4)
        {
            if (rgba[i] != byte.MaxValue)
                return false;
        }

        return true;
    }

    /// <summary>What PNG calls RGB and RGBA.</summary>
    private static byte ColorType(int channels) => channels == 3 ? (byte)2 : (byte)6;

    private static void WriteStart(Stream stream, int width, int height, int bitDepth, byte colorType)
    {
        stream.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = (byte)bitDepth;
        header[9] = colorType;
        header[10..].Clear();
        WriteChunk(stream, "IHDR"u8, header);
    }

    private static void WriteEnd(Stream stream, int height, int stride, CompressionLevel level, PngRowFilter filter)
    {
        IdatWriter.Write(stream, height, stride, level, filter);
        WriteChunk(stream, "IEND"u8, []);
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        stream.Write(word);
        stream.Write(type);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~PngChecksum.UpdateCrc(PngChecksum.UpdateCrc(PngChecksum.CrcStart, type), data));
        stream.Write(word);
    }
}
