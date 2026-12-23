using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nitpick.Editor;
using Nitpick.Imaging;

namespace Nitpick.App;

/// <summary>
/// What the editor needs to open a capture again, kept as small as possible. A 4K master image takes 63 MB, but
/// without HDR content its lossless PNG holds the same picture in a fraction of that.
/// </summary>
internal sealed class StoredSource
{
    private readonly EditorSource? _full;
    private readonly byte[]? _png;
    private readonly ToneMapSettings? _tone;
    private readonly float _sdrWhiteNits;

    private StoredSource(EditorSource? full, byte[]? png, ToneMapSettings? tone, float sdrWhiteNits)
    {
        _full = full;
        _png = png;
        _tone = tone;
        _sdrWhiteNits = sdrWhiteNits;
    }

    /// <summary>Whether only the SDR picture is kept.</summary>
    internal bool IsPng => _png is not null;

    /// <summary>Keeps the master image, which HDR content needs.</summary>
    internal static StoredSource Full(EditorSource source) => new(source, null, null, 0);

    /// <param name="png">The SDR version of an image without HDR content, as a lossless PNG.</param>
    internal static StoredSource Png(byte[] png, ToneMapSettings tone, float sdrWhiteNits) => new(null, png, tone, sdrWhiteNits);

    /// <summary>Returns the source for an editor. Decodes the PNG each time.</summary>
    internal EditorSource Open()
    {
        if (_full is { } full)
            return full;

        using var stream = new MemoryStream(_png!);
        var decoder = new PngBitmapDecoder(
            stream, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource bitmap = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        (int width, int height) = (bitmap.PixelWidth, bitmap.PixelHeight);
        int stride = width * 4;
        var sdr = GC.AllocateUninitializedArray<byte>(checked(stride * height));
        bitmap.CopyPixels(sdr, stride, 0);
        Parallel.For(0, height, y =>
        {
            Span<byte> row = sdr.AsSpan(y * stride, stride);
            for (int i = 0; i < row.Length; i += 4)
                (row[i], row[i + 2]) = (row[i + 2], row[i]);
        });
        return new EditorSource(SdrRenderer.Decode(width, height, sdr, _sdrWhiteNits), _tone!, sdr);
    }
}
