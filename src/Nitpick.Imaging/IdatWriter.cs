using System.Buffers.Binary;
using System.IO.Compression;

namespace Nitpick.Imaging;

/// <summary>Fills the filtered rows of one block, each starting with its filter type.</summary>
/// <param name="firstRow">The image row that the block starts with.</param>
/// <param name="rows">Exactly the block's rows.</param>
internal delegate void PngRowFilter(int firstRow, Span<byte> rows);

/// <summary>
/// Writes the pixel data of a PNG: one zlib stream, compressed in blocks of rows on several threads. Each block
/// becomes its own IDAT chunk, so a thread can compute the chunk's CRC too.
/// </summary>
internal static class IdatWriter
{
    /// <summary>
    /// Filtered bytes per block. Every block starts without the history that compression builds on, so small blocks
    /// make larger files.
    /// </summary>
    internal const int BlockSize = 1 << 20;

    /// <summary>More threads hardly make a capture faster, but burn much more CPU time.</summary>
    private const int MaximumThreads = 8;

    /// <param name="stride">Bytes of one row without its filter type.</param>
    internal static void Write(Stream stream, int height, int stride, CompressionLevel level, PngRowFilter filter)
    {
        int rowLength = checked(stride + 1);
        int blockRows = Math.Clamp(BlockSize / rowLength, 1, height);
        var blocks = new Block[(height + blockRows - 1) / blockRows];
        int next = -1;

        void CompressBlocks(int worker)
        {
            var rows = new byte[checked(blockRows * rowLength)];
            using var compressed = new MemoryStream();
            int index;
            while ((index = Interlocked.Increment(ref next)) < blocks.Length)
            {
                int firstRow = index * blockRows;
                Span<byte> data = rows.AsSpan(0, Math.Min(blockRows, height - firstRow) * rowLength);
                filter(firstRow, data);
                blocks[index] = Compress(data, compressed, level, isFirst: index == 0, isLast: index == blocks.Length - 1);
            }
        }

        int threads = Math.Min(Math.Min(MaximumThreads, Environment.ProcessorCount), blocks.Length);
        if (threads == 1)
            CompressBlocks(0);
        else
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, CompressBlocks);

        uint adler = blocks[0].Adler;
        for (int i = 1; i < blocks.Length; i++)
            adler = PngChecksum.CombineAdler32(adler, blocks[i].Adler, blocks[i].Length);

        // The checksum of the whole stream is only known now. It ends the last chunk.
        Span<byte> trailer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(trailer, adler);
        for (int i = 0; i < blocks.Length; i++)
        {
            Block block = blocks[i];
            ReadOnlySpan<byte> end = i == blocks.Length - 1 ? trailer : [];
            WriteBigEndian(stream, (uint)(block.Data.Length + end.Length));
            stream.Write("IDAT"u8);
            stream.Write(block.Data);
            stream.Write(end);
            WriteBigEndian(stream, ~PngChecksum.UpdateCrc(block.Crc, end));
        }
    }

    private static Block Compress(ReadOnlySpan<byte> rows, MemoryStream output, CompressionLevel level, bool isFirst, bool isLast)
    {
        output.SetLength(0);
        if (isFirst)
            output.Write([0x78, 0x9C]);

        int length = 0;
        using (var deflate = new DeflateStream(output, level, leaveOpen: true))
        {
            deflate.Write(rows);
            if (!isLast)
            {
                // A sync flush ends on a byte boundary, so the next block can follow. Disposing appends the end
                // of the stream, which only the last block may keep.
                deflate.Flush();
                length = (int)output.Length;
            }
        }

        if (isLast)
            length = (int)output.Length;

        byte[] data = output.GetBuffer().AsSpan(0, length).ToArray();
        uint crc = PngChecksum.UpdateCrc(PngChecksum.UpdateCrc(PngChecksum.CrcStart, "IDAT"u8), data);
        return new Block(data, crc, PngChecksum.Adler32(rows), rows.Length);
    }

    private static void WriteBigEndian(Stream stream, uint value)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, value);
        stream.Write(word);
    }

    /// <param name="Data">The compressed bytes of the block.</param>
    /// <param name="Crc">The CRC state after the chunk type and data.</param>
    /// <param name="Adler">Adler-32 of the uncompressed rows.</param>
    /// <param name="Length">Uncompressed length.</param>
    private readonly record struct Block(byte[] Data, uint Crc, uint Adler, int Length);
}
