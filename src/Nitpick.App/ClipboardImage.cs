using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Nitpick.App;

/// <summary>Puts images on the clipboard.</summary>
internal static class ClipboardImage
{
    private const uint FormatDib = 8;
    private const uint Moveable = 2;
    private const int DibHeaderSize = 40;
    private const int OpenAttempts = 10;

    /// <summary>Copies an SDR image as PNG, and as a bitmap for older apps.</summary>
    /// <param name="owner">A window of the calling thread.</param>
    /// <param name="rgba">8-bit sRGB pixels.</param>
    /// <param name="png">The same image as an encoded PNG, which also carries transparency.</param>
    /// <param name="keepInHistory">Whether Windows may add the image to clipboard history and cloud sync.</param>
    internal static Task SetAsync(nint owner, int width, int height, byte[] rgba, byte[] png, bool keepInHistory) =>
        SetAsync(owner, png, (width, height, rgba), keepInHistory);

    /// <summary>Copies only a PNG, for HDR images that have no bitmap form.</summary>
    internal static Task SetPngAsync(nint owner, byte[] png) => SetAsync(owner, png, bitmap: null, keepInHistory: true);

    private static async Task SetAsync(nint owner, byte[] png, (int Width, int Height, byte[] Rgba)? bitmap, bool keepInHistory)
    {
        // Another app can hold the clipboard for a moment, for example a clipboard manager reading the last copy.
        for (int attempt = 1; !OpenClipboard(owner); attempt++)
        {
            if (attempt == OpenAttempts)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), Strings.ClipboardBlocked);
            await Task.Delay(30);
        }

        try
        {
            Check(EmptyClipboard());
            if (!keepInHistory)
            {
                Set(RegisterClipboardFormat("CanIncludeInClipboardHistory"), [0, 0, 0, 0]);
                Set(RegisterClipboardFormat("CanUploadToCloudClipboard"), [0, 0, 0, 0]);
            }

            Set(RegisterClipboardFormat("PNG"), png);
            if (bitmap is var (width, height, rgba))
                Set(FormatDib, DibHeaderSize + rgba.Length, memory => WriteDib(memory, width, height, rgba));
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Writes a 32-bit bottom-up bitmap without alpha, which every app can read.</summary>
    private static unsafe void WriteDib(nint memory, int width, int height, byte[] rgba)
    {
        var header = new Span<byte>((void*)memory, DibHeaderSize);
        header.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(header, DibHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height);
        BinaryPrimitives.WriteInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[14..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], rgba.Length);
        int stride = width * 4;
        Parallel.For(0, height, y =>
        {
            ReadOnlySpan<byte> source = rgba.AsSpan(y * stride, stride);
            var target = new Span<byte>((byte*)memory + DibHeaderSize + (height - 1 - y) * stride, stride);
            for (int i = 0; i < stride; i += 4)
            {
                target[i] = source[i + 2];
                target[i + 1] = source[i + 1];
                target[i + 2] = source[i];
                target[i + 3] = 0;
            }
        });
    }

    private static void Set(uint format, byte[] data) => Set(format, data.Length, memory => Marshal.Copy(data, 0, memory, data.Length));

    private static void Set(uint format, int length, Action<nint> fill)
    {
        nint memory = GlobalAlloc(Moveable, (nuint)length);
        if (memory == 0)
            throw new OutOfMemoryException();

        fill(GlobalLock(memory));
        GlobalUnlock(memory);

        // Windows owns the memory after a successful call.
        if (SetClipboardData(format, memory) != 0)
            return;

        int error = Marshal.GetLastPInvokeError();
        GlobalFree(memory);
        throw new Win32Exception(error);
    }

    private static void Check(bool succeeded)
    {
        if (!succeeded)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    #region Native declarations

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint size);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);

    #endregion
}
