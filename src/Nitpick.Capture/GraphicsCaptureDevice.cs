using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Nitpick.Capture;

/// <summary>
/// The GPU device shared by all capture sessions. Draw with <see cref="Device"/> only while no frame is being read,
/// unless the device was made for video.
/// </summary>
public sealed class GraphicsCaptureDevice : IDisposable
{
    /// <param name="forVideo">Lets video encoders use the device, which they do from threads of their own.</param>
    public GraphicsCaptureDevice(bool forVideo = false)
    {
        DeviceCreationFlags flags = DeviceCreationFlags.BgraSupport | (forVideo ? DeviceCreationFlags.VideoSupport : 0);
        D3D11.D3D11CreateDevice((IDXGIAdapter?)null, DriverType.Hardware, flags, [], out ID3D11Device? device).CheckError();
        Device = device!;

        // Capture sessions start and stop on other threads while the context is in use.
        using (ID3D11Multithread threads = Device.ImmediateContext.QueryInterface<ID3D11Multithread>())
            threads.SetMultithreadProtected(true);
        using IDXGIDevice dxgiDevice = Device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out nint inspectable));
        try
        {
            WinRtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally
        {
            Marshal.Release(inspectable);
        }
    }

    public ID3D11Device Device { get; }

    internal IDirect3DDevice WinRtDevice { get; }

    /// <summary>Sessions that are still closing after <see cref="ScreenGrabber"/> returned.</summary>
    internal Task Background { get; set; } = Task.CompletedTask;

    internal void WaitForBackground() => Background.GetAwaiter().GetResult();

    /// <summary>Starts capturing a monitor. Dispose the session to stop.</summary>
    /// <param name="hideBorder">Asks Windows not to draw its capture border.</param>
    /// <param name="includeCursor">Draws the mouse cursor into the captured frames.</param>
    /// <param name="everyFrame">Delivers every frame the monitor shows, if Windows can. Otherwise about 60 per second.</param>
    public GraphicsCaptureMonitorSession Open(MonitorInfo monitor, bool hideBorder = true, bool includeCursor = false, bool everyFrame = false)
    {
        // DisplayId and HMONITOR share the same numeric value.
        GraphicsCaptureItem item = GraphicsCaptureItem.TryCreateFromDisplayId(new Windows.Graphics.DisplayId((ulong)monitor.Handle))
            ?? throw new InvalidOperationException(Strings.FormatCaptureRefused(monitor.DeviceName));
        return new GraphicsCaptureMonitorSession(this, item, monitor, hideBorder, includeCursor, everyFrame);
    }

    /// <summary>
    /// Gives the memory of released textures back to Windows. Direct3D and the driver would keep it until the device
    /// is used again. Never call this while a frame is being read.
    /// </summary>
    public void FreeReleased()
    {
        WaitForBackground();
        ID3D11DeviceContext context = Device.ImmediateContext;
        context.ClearState();
        context.Flush();
        using IDXGIDevice3 dxgiDevice = Device.QueryInterface<IDXGIDevice3>();
        dxgiDevice.Trim();
    }

    public void Dispose()
    {
        WaitForBackground();
        WinRtDevice.Dispose();
        Device.Dispose();
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
