using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Nitpick.Benchmark;

/// <summary>
/// The known picture of the fixture, so every capture and video frame can be compared with it. While animated, it
/// scrolls sideways and a clock drawn into it tells which moment a picture shows. The probe squares and the clock
/// stay in place.
/// </summary>
internal sealed class FixtureContent
{
    internal const int ClockCell = 32;
    internal const int ClockCells = 32;
    private const int ProbeSize = 48;
    private const int TileWidth = 1200;
    private const int TileHeight = 800;

    /// <summary>8-bit BGRA, for SDR content. Otherwise null.</summary>
    internal byte[]? Bgra { get; }

    /// <summary>scRGB RGBA, for HDR content. Otherwise null.</summary>
    internal Half[]? ScRgb { get; }

    internal ContentKind Kind { get; }

    internal int Width { get; }

    internal int Height { get; }

    /// <summary>The scRGB value of SDR white on the monitor.</summary>
    internal float White { get; }

    private FixtureContent(ContentKind kind, int width, int height, float white, byte[]? bgra, Half[]? scRgb)
    {
        Kind = kind;
        Width = width;
        Height = height;
        White = white;
        Bgra = bgra;
        ScRgb = scRgb;
    }

    /// <summary>The dragged region of 1200x800, with the clock in its top left corner.</summary>
    internal static Rectangle Region { get; } = new(600, 600, TileWidth, TileHeight);

    internal static Rectangle Clock { get; } = new(Region.X, Region.Y, ClockCell * ClockCells, ClockCell);

    /// <summary>
    /// Squares that show whether the screen is dimmed. They lie outside the region, the top center where toolbars
    /// appear, and the bottom right corner where notifications appear.
    /// </summary>
    internal static Rectangle[] Probes(int width, int height) =>
    [
        .. new (int X, int Y)[]
        {
            (200, 300), (200, 1000), (200, height - 300), (width / 4, 300), (width / 4, height - 300), (width / 2, height - 300),
            (width * 5 / 8, 700), (width * 3 / 4, 500), (width - 300, 300), (width - 300, height / 2),
        }.Select(p => new Rectangle(p.X - ProbeSize / 2, p.Y - ProbeSize / 2, ProbeSize, ProbeSize)),
    ];

    /// <summary>Squares where a notification covers the picture.</summary>
    internal static Rectangle[] ToastProbes(int width, int height) =>
    [
        .. new (int X, int Y)[] { (width - 120, height - 160), (width - 300, height - 200), (width - 450, height - 170) }
            .Select(p => new Rectangle(p.X - ProbeSize / 2, p.Y - ProbeSize / 2, ProbeSize, ProbeSize)),
    ];

    /// <summary>The number the clock shows: 24 bits of the stamp and a check byte.</summary>
    internal static uint ClockCode(uint stamp)
    {
        uint value = stamp & 0xFFFFFF;
        return value | (uint)Check(value) << 24;
    }

    /// <summary>Returns the stamp of a clock code, or null if the code was damaged.</summary>
    internal static uint? Stamp(uint code) => (byte)(code >> 24) == Check(code & 0xFFFFFF) ? code & 0xFFFFFF : null;

    private static byte Check(uint value) => (byte)(value ^ value >> 8 ^ value >> 16 ^ 0x5A);

    /// <summary>Pixels the picture has moved, 500 per second.</summary>
    internal int Offset(uint stamp) => (int)(stamp / 2 % (uint)Width);

    /// <summary>The position in the picture that is shown at a screen position, or null for the clock.</summary>
    internal Point? Source(int x, int y, uint? stamp, Rectangle[] stationary)
    {
        if (stamp is not { } time)
            return new Point(x, y);
        if (Clock.Contains(x, y))
            return null;
        foreach (Rectangle area in stationary)
        {
            if (area.Contains(x, y))
                return new Point(x, y);
        }

        return new Point((x + Offset(time)) % Width, y);
    }

    /// <summary>All squares that do not scroll.</summary>
    internal Rectangle[] Stationary() => [.. Probes(Width, Height), .. ToastProbes(Width, Height)];

    /// <summary>The linear scRGB color shown at a screen position.</summary>
    internal (float R, float G, float B) ScRgbAt(int x, int y, uint? stamp, Rectangle[] stationary)
    {
        if (Source(x, y, stamp, stationary) is not { } p)
        {
            float level = (ClockCode(stamp!.Value) >> (x - Clock.X) / ClockCell & 1) == 0 ? 0 : White;
            return (level, level, level);
        }

        int i = (p.Y * Width + p.X) * 4;
        return ScRgb is { } pixels
            ? ((float)pixels[i], (float)pixels[i + 1], (float)pixels[i + 2])
            : (Linear[Bgra![i + 2]] * White, Linear[Bgra[i + 1]] * White, Linear[Bgra[i]] * White);
    }

    private static readonly float[] Linear =
        [.. Enumerable.Range(0, 256).Select(i => i / 255f).Select(v => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f))];

    internal static FixtureContent Create(ContentKind kind, MonitorDetails monitor, string gameFile)
    {
        int width = monitor.Bounds.Width;
        int height = monitor.Bounds.Height;
        float white = monitor.WhiteScale;
        switch (kind)
        {
            case ContentKind.Sdr:
                byte[] bgra = Desktop(width, height);
                return new FixtureContent(kind, width, height, white, bgra, null);
            case ContentKind.Hdr:
                return new FixtureContent(kind, width, height, white, null, Highlights(Desktop(width, height), width, height, white));
            default:
                return new FixtureContent(kind, width, height, white, null, Game(gameFile, width, height));
        }
    }

    /// <summary>A desktop-like picture, repeated every 1200x800 so that any region holds all kinds of content.</summary>
    private static byte[] Desktop(int width, int height)
    {
        using var tile = new Bitmap(TileWidth, TileHeight, PixelFormat.Format32bppArgb);
        var random = new Random(4211);
        using (Graphics g = Graphics.FromImage(tile))
        {
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.FromArgb(243, 243, 243));
            using var panel = new SolidBrush(Color.FromArgb(32, 32, 32));
            g.FillRectangle(panel, 0, 48, 600, 400);
            using var accent = new SolidBrush(Color.FromArgb(0, 95, 184));
            g.FillRectangle(accent, 0, 0, TileWidth, 40);
            using var font = new Font("Segoe UI", 12);
            for (int line = 0; line < 17; line++)
                g.DrawString($"{line + 1,3}  public static void Line{line}(int value) => Console.WriteLine(value * {random.Next(1000)});", font, Brushes.Gainsboro, 8, 54 + line * 23);
            for (int line = 0; line < 14; line++)
                g.DrawString($"Item {random.Next(100000)} — ordinary dark text on a light background, 0123456789", font, Brushes.Black, 612, 54 + line * 24);
            using var gradient = new LinearGradientBrush(new Rectangle(0, 448, 601, 160), Color.FromArgb(255, 20, 40, 90), Color.FromArgb(255, 250, 200, 120), 15f);
            g.FillRectangle(gradient, 0, 448, 600, 160);
            for (int i = 0; i < 40; i++)
            {
                using var brush = new SolidBrush(Color.FromArgb(random.Next(80, 200), random.Next(256), random.Next(256), random.Next(256)));
                g.FillEllipse(brush, random.Next(600, 1150), random.Next(400, 560), random.Next(20, 120), random.Next(20, 120));
            }
        }

        BitmapData data = tile.LockBits(new Rectangle(0, 0, TileWidth, TileHeight), ImageLockMode.ReadOnly, tile.PixelFormat);
        var pattern = new byte[TileWidth * TileHeight * 4];
        Marshal.Copy(data.Scan0, pattern, 0, pattern.Length);
        tile.UnlockBits(data);

        // A photo-like band: smooth color changes with grain, which compresses as badly as photos and games do.
        for (int y = 608; y < TileHeight; y++)
        {
            for (int x = 0; x < TileWidth; x++)
            {
                int i = (y * TileWidth + x) * 4;
                double wave = Math.Sin(x / 90.0) + Math.Cos((x + y * 2) / 70.0);
                int grain = random.Next(-6, 7);
                pattern[i] = (byte)Math.Clamp(110 + 60 * wave + grain, 0, 255);
                pattern[i + 1] = (byte)Math.Clamp(120 + 50 * Math.Sin(y / 40.0 + wave) + grain, 0, 255);
                pattern[i + 2] = (byte)Math.Clamp(100 + x * 100 / TileWidth + grain, 0, 255);
                pattern[i + 3] = 255;
            }
        }

        var bgra = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += TileWidth)
            {
                pattern.AsSpan(y % TileHeight * TileWidth * 4, Math.Min(TileWidth, width - x) * 4).CopyTo(bgra.AsSpan((y * width + x) * 4));
            }
        }

        foreach (Rectangle probe in (Rectangle[])[.. Probes(width, height), .. ToastProbes(width, height)])
        {
            for (int y = probe.Top; y < probe.Bottom; y++)
            {
                for (int x = probe.Left; x < probe.Right; x++)
                {
                    int i = (y * width + x) * 4;
                    bgra[i] = bgra[i + 1] = bgra[i + 2] = 200;
                    bgra[i + 3] = 255;
                }
            }
        }

        return bgra;
    }

    /// <summary>The desktop picture in scRGB with bright light sources and a ramp up to 1000 nits in every tile.</summary>
    private static Half[] Highlights(byte[] bgra, int width, int height, float white)
    {
        var pixels = new Half[width * height * 4];
        Rectangle[] probes = [.. Probes(width, height), .. ToastProbes(width, height)];
        Parallel.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                float r = Linear[bgra[i + 2]] * white;
                float g = Linear[bgra[i + 1]] * white;
                float b = Linear[bgra[i]] * white;
                int tx = x % TileWidth;
                int ty = y % TileHeight;
                if (!probes.Any(p => p.Contains(x, y)))
                {
                    if (ty is >= 560 and < 600 && tx < 600)
                        r = g = b = (200 + 800f * tx / 600) / 80;
                    else if ((tx - 900) * (tx - 900) + (ty - 660) * (ty - 660) < 80 * 80)
                        (r, g, b) = (600 / 80f, 240 / 80f, 30 / 80f);
                    else if ((tx - 1100) * (tx - 1100) + (ty - 140) * (ty - 140) < 60 * 60)
                        r = g = b = 800 / 80f;
                }

                pixels[i] = (Half)r;
                pixels[i + 1] = (Half)g;
                pixels[i + 2] = (Half)b;
                pixels[i + 3] = Half.One;
            }
        });
        return pixels;
    }

    /// <summary>A raw capture as written by <c>Nitpick.Prototype</c>, at its real brightness.</summary>
    private static Half[] Game(string file, int width, int height)
    {
        using FileStream stream = File.OpenRead(file);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != 0x3152504E)
            throw new InvalidDataException($"{file} is not a raw Nitpick capture.");

        int sourceWidth = reader.ReadInt32();
        int sourceHeight = reader.ReadInt32();
        float scale = reader.ReadSingle() / 80;
        var source = new Half[sourceWidth * sourceHeight * 4];
        using (var zlib = new ZLibStream(stream, CompressionMode.Decompress))
            zlib.ReadExactly(MemoryMarshal.AsBytes(source.AsSpan()));

        var pixels = new Half[width * height * 4];
        Parallel.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                int from = (y % sourceHeight * sourceWidth + x % sourceWidth) * 4;
                int to = (y * width + x) * 4;
                for (int c = 0; c < 3; c++)
                    pixels[to + c] = (Half)((float)source[from + c] * scale);
                pixels[to + 3] = Half.One;
            }
        });
        foreach (Rectangle probe in (Rectangle[])[.. Probes(width, height), .. ToastProbes(width, height)])
        {
            for (int y = probe.Top; y < probe.Bottom; y++)
            {
                pixels.AsSpan((y * width + probe.Left) * 4, probe.Width * 4).Fill((Half)1.2f);
            }
        }

        return pixels;
    }
}
