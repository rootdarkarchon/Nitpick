using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nitpick.Imaging;

/// <summary>Picks a PNG filter per row by the smallest sum of absolute differences.</summary>
internal static class LosslessFilter
{
    /// <summary>Writes one row of the image as PNG stores it, without a filter type.</summary>
    internal delegate void RowSource(int y, Span<byte> row);

    /// <summary>A block filter for <see cref="IdatWriter"/>. Its blocks can be filtered in any order.</summary>
    /// <param name="stride">Bytes of one row.</param>
    internal static PngRowFilter Create(int stride, int pixelBytes, RowSource source) =>
        (firstRow, rows) => Filter(firstRow, rows, stride, pixelBytes, source);

    internal static int Paeth(int left, int above, int upLeft)
    {
        int estimate = left + above - upLeft;
        int toLeft = Math.Abs(estimate - left);
        int toAbove = Math.Abs(estimate - above);
        int toUpLeft = Math.Abs(estimate - upLeft);
        if (toLeft <= toAbove && toLeft <= toUpLeft)
            return left;
        return toAbove <= toUpLeft ? above : upLeft;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Filter(int firstRow, Span<byte> rows, int stride, int pixelBytes, RowSource source)
    {
        // Zeros in front of each row stand for the pixel left of the first one.
        var above = new byte[pixelBytes + stride];
        var current = new byte[pixelBytes + stride];
        var scratch = new byte[3 * stride];
        if (firstRow > 0)
            source(firstRow - 1, above.AsSpan(pixelBytes));

        for (int offset = 0, y = firstRow; offset < rows.Length; offset += stride + 1, y++)
        {
            source(y, current.AsSpan(pixelBytes));
            ReadOnlySpan<byte> row = current.AsSpan(pixelBytes, stride);
            ReadOnlySpan<byte> left = current.AsSpan(0, stride);
            ReadOnlySpan<byte> up = above.AsSpan(pixelBytes, stride);
            ReadOnlySpan<byte> upLeft = above.AsSpan(0, stride);
            Span<byte> subOut = scratch.AsSpan(0, stride);
            Span<byte> upOut = scratch.AsSpan(stride, stride);
            Span<byte> paethOut = scratch.AsSpan(2 * stride, stride);
            Vector<uint> noneSums = default, subSums = default, upSums = default, paethSums = default;
            int i = 0;
            for (; i <= stride - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                var value = new Vector<byte>(row[i..]);
                var a = new Vector<byte>(left[i..]);
                var b = new Vector<byte>(up[i..]);
                Vector<byte> sub = value - a;
                Vector<byte> vertical = value - b;
                Vector<byte> paeth = value - Paeth(a, b, new Vector<byte>(upLeft[i..]));
                sub.CopyTo(subOut[i..]);
                vertical.CopyTo(upOut[i..]);
                paeth.CopyTo(paethOut[i..]);
                noneSums += Magnitudes(value);
                subSums += Magnitudes(sub);
                upSums += Magnitudes(vertical);
                paethSums += Magnitudes(paeth);
            }

            long noneCost = Vector.Sum(noneSums), subCost = Vector.Sum(subSums);
            long upCost = Vector.Sum(upSums), paethCost = Vector.Sum(paethSums);
            for (; i < stride; i++)
            {
                int value = row[i];
                byte sub = (byte)(value - left[i]);
                byte vertical = (byte)(value - up[i]);
                byte paeth = (byte)(value - Paeth(left[i], up[i], upLeft[i]));
                subOut[i] = sub;
                upOut[i] = vertical;
                paethOut[i] = paeth;
                noneCost += Math.Abs((int)(sbyte)value);
                subCost += Math.Abs((int)(sbyte)sub);
                upCost += Math.Abs((int)(sbyte)vertical);
                paethCost += Math.Abs((int)(sbyte)paeth);
            }

            long best = Math.Min(Math.Min(noneCost, subCost), Math.Min(upCost, paethCost));
            if (best == upCost)
                Emit(rows[offset..], 2, upOut);
            else if (best == subCost)
                Emit(rows[offset..], 1, subOut);
            else if (best == paethCost)
                Emit(rows[offset..], 4, paethOut);
            else
                Emit(rows[offset..], 0, row);
            (above, current) = (current, above);
        }
    }

    /// <summary>
    /// <see cref="Paeth(int, int, int)"/> for many bytes at once, without widening them: the third distance is the sum
    /// of the other two or their difference, and where the sum does not fit a byte, it is the largest anyway.
    /// </summary>
    private static Vector<byte> Paeth(Vector<byte> left, Vector<byte> above, Vector<byte> upLeft)
    {
        Vector<byte> toLeft = Vector.Max(above, upLeft) - Vector.Min(above, upLeft);
        Vector<byte> toAbove = Vector.Max(left, upLeft) - Vector.Min(left, upLeft);
        Vector<byte> sameSide = ~(Vector.GreaterThanOrEqual(left, upLeft) ^ Vector.GreaterThanOrEqual(above, upLeft));
        Vector<byte> toUpLeft = Vector.ConditionalSelect(
            sameSide, Vector.AddSaturate(toLeft, toAbove), Vector.Max(toLeft, toAbove) - Vector.Min(toLeft, toAbove));
        Vector<byte> isLeft = Vector.LessThanOrEqual(toLeft, toAbove) & Vector.LessThanOrEqual(toLeft, toUpLeft);
        return Vector.ConditionalSelect(
            isLeft, left, Vector.ConditionalSelect(Vector.LessThanOrEqual(toAbove, toUpLeft), above, upLeft));
    }

    /// <summary>The absolute values of the bytes read as signed, added up in groups of four.</summary>
    private static Vector<uint> Magnitudes(Vector<byte> differences)
    {
        Vector.Widen(Vector.Min(differences, Vector<byte>.Zero - differences), out Vector<ushort> low, out Vector<ushort> high);
        Vector.Widen(low + high, out Vector<uint> first, out Vector<uint> second);
        return first + second;
    }

    private static void Emit(Span<byte> target, byte type, ReadOnlySpan<byte> data)
    {
        target[0] = type;
        data.CopyTo(target[1..]);
    }
}
