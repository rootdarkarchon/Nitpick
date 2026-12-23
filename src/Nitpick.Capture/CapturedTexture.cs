using Nitpick.Imaging;
using Vortice.Direct3D11;
using Vortice.Mathematics;
using Windows.Graphics.Capture;

namespace Nitpick.Capture;

/// <summary>A captured frame that is still on the GPU. Dispose it soon, because Windows only keeps a few.</summary>
public sealed class CapturedTexture : IDisposable
{
    private readonly Direct3D11CaptureFrame _frame;
    private readonly ID3D11Texture2D _texture;

    internal CapturedTexture(Direct3D11CaptureFrame frame, ID3D11Texture2D texture)
    {
        _frame = frame;
        _texture = texture;
    }

    internal ID3D11Texture2D Texture => _texture;

    /// <summary>When Windows showed the frame, on the clock of <see cref="System.Diagnostics.Stopwatch"/>.</summary>
    public TimeSpan Time => _frame.SystemRelativeTime;

    /// <summary>Whether the frame still has the size the monitor had when the capture started.</summary>
    public bool HasSizeOf(MonitorInfo monitor) =>
        _frame.ContentSize.Width == monitor.Bounds.Width && _frame.ContentSize.Height == monitor.Bounds.Height;

    /// <summary>Copies a part of the monitor.</summary>
    /// <param name="target">A half-float texture with the size of <paramref name="area"/>.</param>
    /// <param name="area">In pixels of the monitor.</param>
    public void CopyTo(ID3D11Texture2D target, PixelRect area) => _texture.Device.ImmediateContext.CopySubresourceRegion(
        target, 0, 0, 0, 0, _texture, 0, new Box(area.X, area.Y, 0, area.Right, area.Bottom, 1));

    public void Dispose()
    {
        _texture.Dispose();
        _frame.Dispose();
    }
}
