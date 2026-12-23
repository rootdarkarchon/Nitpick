using Nitpick.Imaging;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace Nitpick.Capture;

/// <summary>
/// The picture of one monitor at one moment, still on the GPU: upright, linear scRGB in half floats. Uses the
/// immediate context of its device, so read it only while nothing else does.
/// </summary>
public sealed class FrozenMonitor : IDisposable
{
    private readonly ID3D11Buffer _lit;
    private bool? _isBlack;

    internal FrozenMonitor(MonitorInfo monitor, CaptureApi api, ID3D11Texture2D texture, ID3D11Buffer lit, float sdrWhite)
    {
        Monitor = monitor;
        Api = api;
        Texture = texture;
        SdrWhite = sdrWhite;
        _lit = lit;
    }

    public MonitorInfo Monitor { get; }

    public CaptureApi Api { get; }

    /// <summary>The picture, with the size of the monitor. Owned by this object.</summary>
    public ID3D11Texture2D Texture { get; }

    /// <summary>The value SDR white has in <see cref="Texture"/>.</summary>
    public float SdrWhite { get; }

    /// <summary>Whether no pixel has any color, apart from a cursor drawn on top. Waits for the GPU the first time.</summary>
    public unsafe bool IsBlack
    {
        get
        {
            if (_isBlack is { } known)
                return known;

            ID3D11Device device = Texture.Device;
            using ID3D11Buffer staging = device.CreateBuffer(new BufferDescription(
                sizeof(uint), BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            ID3D11DeviceContext context = device.ImmediateContext;
            context.CopyResource(staging, _lit);
            MappedSubresource mapped = context.Map(staging, 0, MapMode.Read);
            bool black = *(uint*)mapped.DataPointer == 0;
            context.Unmap(staging, 0);
            _isBlack = black;
            return black;
        }
    }

    /// <summary>Copies the part of the picture that <paramref name="area"/> covers to memory.</summary>
    /// <param name="area">In physical desktop pixels. It must overlap the monitor.</param>
    public MonitorFrame Read(PixelRect area)
    {
        PixelRect part = Monitor.Bounds.Intersect(area);
        ArgumentOutOfRangeException.ThrowIfZero(part.Width, nameof(area));
        ArgumentOutOfRangeException.ThrowIfZero(part.Height, nameof(area));
        var local = new PixelRect(part.X - Monitor.Bounds.X, part.Y - Monitor.Bounds.Y, part.Width, part.Height);
        return new MonitorFrame(part, SdrWhite, TextureReader.Read(Texture, local));
    }

    /// <summary>Draws a cursor on the picture.</summary>
    /// <param name="left">Where the cursor's picture starts, in pixels of the monitor. It may stick out.</param>
    internal void Draw(CursorShape cursor, int left, int top)
    {
        var area = new PixelRect(left, top, cursor.Width, cursor.Height)
            .Intersect(new PixelRect(0, 0, Monitor.Bounds.Width, Monitor.Bounds.Height));
        if (area.IsEmpty)
            return;

        Half[] pixels = TextureReader.Read(Texture, area);
        CursorPainter.Draw(pixels, area.Width, area.Height, cursor, left - area.X, top - area.Y, SdrWhite);
        Texture.Device.ImmediateContext.UpdateSubresource(
            pixels, Texture, 0, (uint)(area.Width * LinearImage.Channels * 2), 0,
            new Box(area.X, area.Y, 0, area.Right, area.Bottom, 1));
    }

    public void Dispose()
    {
        _lit.Dispose();
        Texture.Dispose();
    }
}
