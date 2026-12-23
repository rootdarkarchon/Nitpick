using System.Runtime.InteropServices;
using Nitpick.Imaging;
using Vortice.Direct3D11;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Nitpick.Capture;

/// <summary>A running Windows.Graphics.Capture session for one monitor.</summary>
public sealed class GraphicsCaptureMonitorSession : IDisposable
{
    private const int BufferCount = 3;

    private readonly GraphicsCaptureDevice _device;
    private readonly MonitorInfo _monitor;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private readonly AutoResetEvent _frameArrived = new(false);

    internal GraphicsCaptureMonitorSession(
        GraphicsCaptureDevice device, GraphicsCaptureItem item, MonitorInfo monitor, bool hideBorder, bool includeCursor, bool everyFrame)
    {
        _device = device;
        _monitor = monitor;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            device.WinRtDevice, DirectXPixelFormat.R16G16B16A16Float, BufferCount, item.Size);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(item);
        _session.IsCursorCaptureEnabled = includeCursor;
        _session.IsBorderRequired = !hideBorder;

        // By default Windows skips frames of fast monitors, and not evenly. Older versions cannot turn that off.
        if (everyFrame && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            _session.MinUpdateInterval = TimeSpan.FromMilliseconds(1);
        _session.StartCapture();
    }

    /// <summary>Waits for the next frame and copies it to memory.</summary>
    /// <exception cref="TimeoutException">Windows delivered no frame in time.</exception>
    public MonitorFrame ReadFrame(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            using CapturedTexture? frame = TryTakeFrame();
            if (frame is not null)
            {
                using var normalizer = new TextureNormalizer(_device.Device);
                using FrozenMonitor frozen = normalizer.Convert(frame.Texture, _monitor, rotationDegrees: 0, CaptureApi.GraphicsCapture);
                return frozen.Read(_monitor.Bounds);
            }

            var remaining = (int)Math.Max(deadline - Environment.TickCount64, 0);
            if (!_frameArrived.WaitOne(remaining))
            {
                throw new TimeoutException(Strings.FormatNoFrameFrom(_monitor.DeviceName, $"{timeout.TotalMilliseconds:0}"));
            }
        }
    }

    /// <summary>Signaled when a frame arrives. One signal can stand for several frames.</summary>
    public WaitHandle FrameArrived => _frameArrived;

    /// <summary>Returns the oldest frame that was not taken yet, or null.</summary>
    public CapturedTexture? TryTakeFrame() =>
        _pool.TryGetNextFrame() is { } frame ? new CapturedTexture(frame, GetTexture(frame)) : null;

    public void Dispose()
    {
        _pool.FrameArrived -= OnFrameArrived;
        _session.Dispose();
        _pool.Dispose();

        // Not disposing the event: a callback already in flight may still set it.
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args) => _frameArrived.Set();

    private static ID3D11Texture2D GetTexture(Direct3D11CaptureFrame frame)
    {
        // An open surface keeps the texture and its whole device in GPU memory until the next garbage collection.
        using IDirect3DSurface surface = frame.Surface;
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        Guid iid = typeof(ID3D11Texture2D).GUID;
        return new ID3D11Texture2D(access.GetInterface(in iid));
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(in Guid iid);
    }
}
