using Nitpick.Imaging;

namespace Nitpick.Capture;

/// <summary>Draws a cursor into linear half-float pixels, which Desktop Duplication leaves to the caller.</summary>
internal static class CursorPainter
{
    /// <param name="pixels">Interleaved RGBA of <paramref name="width"/> x <paramref name="height"/> pixels.</param>
    /// <param name="left">Position of the cursor's picture in these pixels. It may stick out.</param>
    /// <param name="white">The value SDR white has in the pixels. The cursor is as bright as that.</param>
    internal static void Draw(Half[] pixels, int width, int height, CursorShape cursor, int left, int top, float white)
    {
        for (int y = Math.Max(0, -top); y < Math.Min(cursor.Height, height - top); y++)
        {
            for (int x = Math.Max(0, -left); x < Math.Min(cursor.Width, width - left); x++)
            {
                Span<Half> target = pixels.AsSpan(((top + y) * width + left + x) * LinearImage.Channels, 3);
                if (cursor.Kind == CursorKind.Monochrome)
                    Monochrome(target, cursor, x, y, white);
                else
                    Color(target, cursor.Data.AsSpan(y * cursor.Pitch + x * 4, 4), cursor.Kind, white);
            }
        }
    }

    private static void Monochrome(Span<Half> target, CursorShape cursor, int x, int y, float white)
    {
        int bit = 0x80 >> (x % 8);
        bool keeps = (cursor.Data[y * cursor.Pitch + x / 8] & bit) != 0;
        bool flips = (cursor.Data[(cursor.Height + y) * cursor.Pitch + x / 8] & bit) != 0;
        if (!keeps)
        {
            float value = flips ? white : 0f;
            target[0] = target[1] = target[2] = (Half)value;
        }
        else if (flips)
        {
            for (int c = 0; c < 3; c++)
                target[c] = Linear((byte)~Byte(target[c], white), white);
        }
    }

    private static void Color(Span<Half> target, ReadOnlySpan<byte> bgra, CursorKind kind, float white)
    {
        byte alpha = bgra[3];
        if (kind == CursorKind.MaskedColor)
        {
            for (int c = 0; c < 3; c++)
                target[c] = Linear(alpha == 0 ? bgra[2 - c] : (byte)(Byte(target[c], white) ^ bgra[2 - c]), white);
            return;
        }

        if (alpha == 0)
            return;

        float remaining = 1f - alpha / 255f;
        for (int c = 0; c < 3; c++)
        {
            // Windows hands out colors already multiplied by their alpha and blends them in encoded values, as
            // compared with its own captures. Highlights above SDR white are not clipped under soft edges.
            float screen = ColorMath.EncodeSrgb((float)target[c] / white);
            target[c] = (Half)(ColorMath.DecodeSrgb(bgra[2 - c] / 255f + screen * remaining) * white);
        }
    }

    private static byte Byte(Half linear, float white) =>
        (byte)(ColorMath.EncodeSrgb(Math.Clamp((float)linear / white, 0f, 1f)) * 255f + 0.5f);

    private static Half Linear(byte value, float white) => (Half)(ColorMath.DecodeSrgb(value / 255f) * white);
}
