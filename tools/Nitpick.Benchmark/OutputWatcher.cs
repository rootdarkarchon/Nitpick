using System.Buffers.Binary;

namespace Nitpick.Benchmark;

/// <summary>
/// Finds files an app writes. A PNG is complete once it ends with its end chunk, an MP4 once its index (the
/// <c>moov</c> box) is complete.
/// </summary>
internal static class OutputWatcher
{
    private static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true };

    /// <summary>Adds newly completed files of a folder to <paramref name="done"/>.</summary>
    internal static void Poll(string folder, string extension, List<OutputFile> done)
    {
        foreach (string path in Directory.EnumerateFiles(folder, "*" + extension, Recursive))
        {
            if (!done.Exists(f => f.Path == path) && IsComplete(path, extension))
                done.Add(new OutputFile(path, Timing.Now));
        }
    }

    /// <summary>Removes all files, so that the next capture starts with an empty folder.</summary>
    internal static void Clear(string folder)
    {
        foreach (string path in Directory.EnumerateFiles(folder, "*", Recursive))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Still open in the app; the next capture ignores it, because it exists already.
            }
        }
    }

    private static bool IsComplete(string path, string extension)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return extension == ".png" ? EndsPng(stream) : HasIndex(stream);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool EndsPng(FileStream stream)
    {
        if (stream.Length < 57)
            return false;
        Span<byte> end = stackalloc byte[8];
        stream.Seek(-8, SeekOrigin.End);
        stream.ReadExactly(end);
        return end[..4].SequenceEqual("IEND"u8);
    }

    private static bool HasIndex(FileStream stream)
    {
        Span<byte> header = stackalloc byte[16];
        long position = 0;
        while (position + 8 <= stream.Length)
        {
            stream.Position = position;
            stream.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 1)
            {
                if (position + 16 > stream.Length)
                    return false;
                stream.ReadExactly(header[8..]);
                size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
            }

            if (size < 8 || position + size > stream.Length)
                return false;
            if (header[4..8].SequenceEqual("moov"u8))
                return true;
            position += size;
        }

        return false;
    }
}
