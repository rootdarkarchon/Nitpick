using System.IO.Compression;
using Nitpick.Imaging;

namespace Nitpick.App;

/// <summary>Writes a capture's files. New captures and the editor share this.</summary>
internal static class CaptureFiles
{
    private const int ThumbnailWidth = 728;

    /// <summary>Whether the settings ask for a PQ file of an image with or without HDR content.</summary>
    internal static bool WantsPq(PqMode mode, bool isHdr) => mode == PqMode.Always || (mode == PqMode.Auto && isHdr);

    /// <summary>Writes the SDR and PQ files at the same time. Without a PQ image, a PQ file is removed.</summary>
    /// <param name="sdr">8-bit sRGB RGBA.</param>
    /// <param name="pq">The image for the PQ file, or null if there is none.</param>
    internal static async Task WriteAsync(CaptureFileNames names, int width, int height, byte[] sdr, LinearImage? pq, SdrFormat format)
    {
        Task writeSdr = Task.Run(() => WriteAsync(names.Sdr, stream => WriteSdrAsync(stream, width, height, sdr, format)));
        if (pq is null)
        {
            await writeSdr;
            File.Delete(names.Pq);
            return;
        }

        Task writePq = Task.Run(() => WriteAsync(names.Pq, stream =>
        {
            PngWriter.WritePq(stream, pq.Width, pq.Height, PqRenderer.Render(pq), CompressionLevel.Optimal);
            return Task.CompletedTask;
        }));
        await Task.WhenAll(writeSdr, writePq);
    }

    internal static Task WriteThumbnailAsync(string path, int width, int height, byte[] sdr) =>
        WriteAsync(path, stream => JpegWriter.WriteAsync(stream, width, height, sdr, ThumbnailWidth));

    /// <summary>Encodes a PNG quickly. Saved files are compressed better, because they are kept.</summary>
    internal static byte[] EncodeForClipboard(int width, int height, byte[] sdr)
    {
        using var stream = new MemoryStream();
        PngWriter.WriteSrgb(stream, width, height, sdr, CompressionLevel.Fastest);
        return stream.ToArray();
    }

    /// <summary>Encodes the SDR file in the chosen format.</summary>
    internal static Task WriteSdrAsync(Stream stream, int width, int height, byte[] sdr, SdrFormat format)
    {
        switch (format)
        {
            case SdrFormat.Jpg:
                return JpegWriter.WriteAsync(stream, width, height, sdr);
            case SdrFormat.Png:
                PngWriter.WriteSrgb(stream, width, height, sdr, CompressionLevel.Optimal);
                break;

            // With few colors, a palette is both exact and smaller.
            case SdrFormat.NearLosslessPng when IndexedImage.TryCreate(width, height, sdr) is { } indexed:
                PngWriter.WriteIndexed(stream, indexed, CompressionLevel.SmallestSize);
                break;
            case SdrFormat.NearLosslessPng:
                PngWriter.WriteNearLossless(stream, width, height, sdr, CompressionLevel.Optimal);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, null);
        }

        return Task.CompletedTask;
    }

    /// <summary>Writes to a temporary file first, so a crash cannot leave a partial image.</summary>
    private static async Task WriteAsync(string path, Func<Stream, Task> write)
    {
        string temporary = path + ".tmp";
        try
        {
            await using (FileStream stream = File.Create(temporary))
                await write(stream);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
