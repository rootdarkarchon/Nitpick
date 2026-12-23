using Nitpick.Imaging;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Capture;

/// <summary>Captures single frames with DXGI Desktop Duplication.</summary>
public static class DuplicationCapture
{
    private const uint AcquireTimeoutMs = 100;

    /// <summary>Captures one frame.</summary>
    /// <exception cref="TimeoutException">The monitor presented nothing in time, for example because it is static.</exception>
    public static MonitorFrame Capture(MonitorInfo monitor, TimeSpan timeout)
    {
        MonitorFrame? frame = null;
        MonitorEnumerator.ForEachOutput((adapter, output) =>
        {
            if (output.Description1.Monitor != monitor.Handle)
                return false;

            frame = Capture(adapter, output, monitor, timeout);
            return true;
        });
        return frame ?? throw new InvalidOperationException(Strings.FormatNoLongerConnected(monitor.DeviceName));
    }

    private static MonitorFrame Capture(IDXGIAdapter1 adapter, IDXGIOutput6 output, MonitorInfo monitor, TimeSpan timeout)
    {
        // Duplication only works with a device on the adapter that owns the output.
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, [], out ID3D11Device? created).CheckError();
        using ID3D11Device device = created!;
        using IDXGIOutputDuplication duplication = output.DuplicateOutput1(
            device, [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm]);

        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            Result result = duplication.AcquireNextFrame(AcquireTimeoutMs, out OutduplFrameInfo info, out IDXGIResource? resource);
            if (result == Vortice.DXGI.ResultCode.WaitTimeout)
                continue;
            result.CheckError();

            using (resource)
            {
                try
                {
                    // Until something is presented the surface can be black.
                    if (info.LastPresentTime == 0)
                        continue;

                    using ID3D11Texture2D texture = resource!.QueryInterface<ID3D11Texture2D>();
                    using var normalizer = new TextureNormalizer(device);
                    using FrozenMonitor frozen = normalizer.Convert(texture, monitor, monitor.RotationDegrees, CaptureApi.Duplication);
                    return frozen.Read(monitor.Bounds);
                }
                finally
                {
                    duplication.ReleaseFrame();
                }
            }
        }

        throw new TimeoutException(Strings.FormatNothingPresented(monitor.DeviceName, $"{timeout.TotalMilliseconds:0}"));
    }
}
