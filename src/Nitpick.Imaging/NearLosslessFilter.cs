using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nitpick.Imaging;

/// <summary>
/// Filters PNG rows like a lossless encoder, but rounds the differences between neighboring pixels, which then compress
/// much better. Differences refer to the rounded neighbors, so errors never add up.
/// </summary>
internal static class NearLosslessFilter
{
    /// <summary>How far a color channel may be off. Rounding becomes visible above this in smooth areas.</summary>
    internal const int MaximumError = 2;

    private const int Step = 2 * MaximumError + 1;
    private const int LargestDifference = byte.MaxValue;

    /// <summary>Every possible difference rounded to the nearest multiple of <see cref="Step"/>.</summary>
    private static readonly short[] Rounded =
    [
        .. Enumerable.Range(-LargestDifference, 2 * LargestDifference + 1)
            .Select(difference => (short)((difference + Math.Sign(difference) * MaximumError) / Step * Step)),
    ];

    /// <summary>What a filter predicts a byte to be, from the decoded neighbors.</summary>
    private interface IPredictor
    {
        static abstract byte Type { get; }

        static abstract int Predict(int left, int above, int upLeft);
    }

    /// <summary>
    /// A block filter for <see cref="IdatWriter"/>. A block's first row only uses filters that ignore the row above,
    /// because how that row decodes is up to another block.
    /// </summary>
    /// <param name="rgba">8-bit sRGB RGBA.</param>
    /// <param name="channels">3 to leave out alpha, or 4. Alpha stays exact.</param>
    internal static PngRowFilter Create(byte[] rgba, int width, int channels) =>
        (firstRow, rows) => new Band(rgba, width, channels).Filter(firstRow, rows);

    /// <summary>Encodes one byte and returns its share of the row's cost.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Encode<TFilter>(
        int value, bool exact, ref short rounded, byte[] above, byte[] decoded, byte[] differences, int i, int channels)
        where TFilter : struct, IPredictor
    {
        // The buffers of decoded pixels start with one pixel of zeros, left of the first one.
        int predicted = TFilter.Predict(decoded[i], above[i + channels], above[i]);
        int difference = value - predicted;
        if (!exact)
        {
            int near = Unsafe.Add(ref rounded, difference + LargestDifference);
            if ((uint)(predicted + near) <= byte.MaxValue)
                difference = near;
        }

        decoded[i + channels] = (byte)(predicted + difference);
        differences[i] = (byte)difference;
        return Math.Abs((int)(sbyte)difference);
    }

    /// <summary>Encodes a row with one filter.</summary>
    /// <returns>Sum of absolute differences. The smallest one usually compresses best.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long EncodeRow<TFilter>(
        ReadOnlySpan<byte> rgba, bool[] flat, byte[] above, byte[] decoded, byte[] differences, int channels)
        where TFilter : struct, IPredictor
    {
        ref short rounded = ref MemoryMarshal.GetArrayDataReference(Rounded);
        long cost = 0;
        for (int x = 0, i = 0; x < flat.Length; x++, i += channels)
        {
            bool exact = flat[x];
            int source = x * 4;
            cost += Encode<TFilter>(rgba[source], exact, ref rounded, above, decoded, differences, i, channels);
            cost += Encode<TFilter>(rgba[source + 1], exact, ref rounded, above, decoded, differences, i + 1, channels);
            cost += Encode<TFilter>(rgba[source + 2], exact, ref rounded, above, decoded, differences, i + 2, channels);
            if (channels == 4)
                cost += Encode<TFilter>(rgba[source + 3], exact: true, ref rounded, above, decoded, differences, i + 3, channels);
        }

        return cost;
    }

    /// <summary>The rows of one block, encoded one after the other.</summary>
    private sealed class Band(byte[] rgba, int width, int channels)
    {
        private readonly bool[] _flat = new bool[width];

        /// <summary>The previous row as a viewer will show it.</summary>
        private byte[] _above = new byte[(width + 1) * channels];

        /// <summary>The row as the filter being tried decodes it, and its differences.</summary>
        private byte[] _decoded = new byte[(width + 1) * channels];
        private byte[] _differences = new byte[width * channels];

        /// <summary>The same for the best filter so far.</summary>
        private byte[] _bestDecoded = new byte[(width + 1) * channels];
        private byte[] _bestDifferences = new byte[width * channels];

        private long _bestCost;
        private byte _bestType;

        internal void Filter(int firstRow, Span<byte> rows)
        {
            int stride = width * channels;
            for (int offset = 0, y = firstRow; offset < rows.Length; offset += stride + 1, y++)
            {
                FindFlatPixels(y);
                ReadOnlySpan<byte> row = rgba.AsSpan(y * width * 4, width * 4);
                _bestCost = long.MaxValue;
                Try<None>(row);
                Try<Sub>(row);

                // Above the image is zero for every viewer, but above a later block is not known here.
                if (y > firstRow || y == 0)
                {
                    Try<Up>(row);
                    Try<Average>(row);
                    Try<Paeth>(row);
                }

                rows[offset] = _bestType;
                _bestDifferences.CopyTo(rows[(offset + 1)..]);
                (_above, _bestDecoded) = (_bestDecoded, _above);
            }
        }

        private void Try<TFilter>(ReadOnlySpan<byte> row)
            where TFilter : struct, IPredictor
        {
            long cost = EncodeRow<TFilter>(row, _flat, _above, _decoded, _differences, channels);
            if (cost >= _bestCost)
                return;

            _bestCost = cost;
            _bestType = TFilter.Type;
            (_decoded, _bestDecoded) = (_bestDecoded, _decoded);
            (_differences, _bestDifferences) = (_bestDifferences, _differences);
        }

        /// <summary>
        /// Finds pixels inside areas of a single color. They stay exact, which costs almost nothing. This compares
        /// original pixels, so it also works across blocks.
        /// </summary>
        private void FindFlatPixels(int y)
        {
            if (y == 0)
                return;

            ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(rgba);
            ReadOnlySpan<uint> above = pixels.Slice((y - 1) * width, width);
            ReadOnlySpan<uint> row = pixels.Slice(y * width, width);
            for (int x = 1; x < width; x++)
                _flat[x] = row[x] == row[x - 1] && row[x] == above[x];
        }
    }

    private readonly struct None : IPredictor
    {
        public static byte Type => 0;

        public static int Predict(int left, int above, int upLeft) => 0;
    }

    private readonly struct Sub : IPredictor
    {
        public static byte Type => 1;

        public static int Predict(int left, int above, int upLeft) => left;
    }

    private readonly struct Up : IPredictor
    {
        public static byte Type => 2;

        public static int Predict(int left, int above, int upLeft) => above;
    }

    private readonly struct Average : IPredictor
    {
        public static byte Type => 3;

        public static int Predict(int left, int above, int upLeft) => (left + above) / 2;
    }

    private readonly struct Paeth : IPredictor
    {
        public static byte Type => 4;

        public static int Predict(int left, int above, int upLeft) => LosslessFilter.Paeth(left, above, upLeft);
    }
}
