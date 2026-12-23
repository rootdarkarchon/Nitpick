using System.Buffers.Binary;

namespace Nitpick.Imaging;

/// <summary>The two checksums of a PNG file: CRC-32 over each chunk and Adler-32 over the compressed data.</summary>
internal static class PngChecksum
{
    /// <summary>The CRC state before any data. Its complement after all data is the checksum.</summary>
    internal const uint CrcStart = uint.MaxValue;

    private const uint AdlerBase = 65521;

    /// <summary>How many bytes Adler-32 can sum before 32 bits overflow.</summary>
    private const int AdlerRun = 5552;

    /// <summary>Tables for eight bytes at a time, which is several times faster than one byte at a time.</summary>
    private static readonly uint[] CrcTables = BuildCrcTables();

    internal static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        uint[] t = CrcTables;
        while (data.Length >= 8)
        {
            uint low = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(data);
            uint high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = t[0x700 + (byte)low] ^ t[0x600 + (byte)(low >> 8)] ^ t[0x500 + (byte)(low >> 16)] ^ t[0x400 + (low >> 24)]
                ^ t[0x300 + (byte)high] ^ t[0x200 + (byte)(high >> 8)] ^ t[0x100 + (byte)(high >> 16)] ^ t[high >> 24];
            data = data[8..];
        }

        foreach (byte value in data)
            crc = t[(byte)(crc ^ value)] ^ (crc >> 8);
        return crc;
    }

    internal static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        while (!data.IsEmpty)
        {
            ReadOnlySpan<byte> run = data[..Math.Min(data.Length, AdlerRun)];
            data = data[run.Length..];
            while (run.Length >= 8)
            {
                a += run[0];
                b += a;
                a += run[1];
                b += a;
                a += run[2];
                b += a;
                a += run[3];
                b += a;
                a += run[4];
                b += a;
                a += run[5];
                b += a;
                a += run[6];
                b += a;
                a += run[7];
                b += a;
                run = run[8..];
            }

            foreach (byte value in run)
            {
                a += value;
                b += a;
            }

            a %= AdlerBase;
            b %= AdlerBase;
        }

        return b << 16 | a;
    }

    /// <summary>
    /// The Adler-32 of two pieces of data one after the other, from their own checksums. Same as zlib's
    /// <c>adler32_combine</c>.
    /// </summary>
    internal static uint CombineAdler32(uint first, uint second, long secondLength)
    {
        uint remainder = (uint)(secondLength % AdlerBase);
        uint a = first & 0xFFFF;
        uint b = remainder * a % AdlerBase;
        a += (second & 0xFFFF) + AdlerBase - 1;
        b += (first >> 16) + (second >> 16) + AdlerBase - remainder;
        return b % AdlerBase << 16 | a % AdlerBase;
    }

    private static uint[] BuildCrcTables()
    {
        var tables = new uint[8 * 256];
        for (uint n = 0; n < 256; n++)
        {
            uint value = n;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            tables[n] = value;
        }

        // Table k is the effect of a byte that k more bytes follow.
        for (int i = 256; i < tables.Length; i++)
            tables[i] = tables[(byte)tables[i - 256]] ^ (tables[i - 256] >> 8);
        return tables;
    }
}
