using System.Runtime.InteropServices;
using System.Text;
using Vortice.DXGI;

namespace Nitpick.Benchmark;

/// <summary>A connected monitor as Windows describes it.</summary>
internal sealed record MonitorDetails(
    string Device, Rectangle Bounds, bool IsHdr, float SdrWhiteNits, float MaxNits, double RefreshHz, float Scale, int Rotation)
{
    private const int SourceNameType = 1;
    private const int SdrWhiteType = 11;
    private const uint OnlyActivePaths = 2;

    /// <summary>The factor between SDR white and scRGB 1.0 on this monitor.</summary>
    internal float WhiteScale => IsHdr ? SdrWhiteNits / 80f : 1f;

    public override string ToString() =>
        $"{Device}: {Bounds.Width}x{Bounds.Height} at {Bounds.X},{Bounds.Y}, {(IsHdr ? $"HDR, SDR white {SdrWhiteNits:0} nits, peak {MaxNits:0} nits" : "SDR")}, " +
        $"{RefreshHz:0.##} Hz, scale {Scale:P0}, rotated {Rotation}";

    internal static List<MonitorDetails> Query()
    {
        Dictionary<string, (float White, double Hz)> displays = QueryDisplays();
        var monitors = new List<MonitorDetails>();
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter!.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                {
                    using (output)
                    using (IDXGIOutput6 output6 = output!.QueryInterface<IDXGIOutput6>())
                    {
                        OutputDescription1 d = output6.Description1;
                        if (!d.AttachedToDesktop || !displays.TryGetValue(d.DeviceName, out (float White, double Hz) display))
                            continue;

                        Marshal.ThrowExceptionForHR(GetDpiForMonitor(d.Monitor, 0, out uint dpi, out _));
                        monitors.Add(new MonitorDetails(
                            d.DeviceName,
                            Rectangle.FromLTRB(d.DesktopCoordinates.Left, d.DesktopCoordinates.Top, d.DesktopCoordinates.Right, d.DesktopCoordinates.Bottom),
                            d.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020,
                            display.White,
                            d.MaxLuminance,
                            display.Hz,
                            dpi / 96f,
                            d.Rotation switch { ModeRotation.Rotate90 => 90, ModeRotation.Rotate180 => 180, ModeRotation.Rotate270 => 270, _ => 0 }));
                    }
                }
            }
        }

        return monitors;
    }

    /// <summary>SDR white and refresh rate by device name.</summary>
    private static Dictionary<string, (float White, double Hz)> QueryDisplays()
    {
        const int pathSize = 72;
        const int modeSize = 64;
        Marshal.ThrowExceptionForHR(GetDisplayConfigBufferSizes(OnlyActivePaths, out uint paths, out uint modes));
        var pathData = new byte[paths * pathSize];
        var modeData = new byte[modes * modeSize];
        Marshal.ThrowExceptionForHR(QueryDisplayConfig(OnlyActivePaths, ref paths, pathData, ref modes, modeData, 0));

        var result = new Dictionary<string, (float, double)>();
        for (int i = 0; i < paths; i++)
        {
            ReadOnlySpan<byte> path = pathData.AsSpan(i * pathSize, pathSize);

            // The source and target adapter and id are at the start of each half of the path.
            byte[] name = DeviceInfo(SourceNameType, path[..12], 84);
            byte[] white = DeviceInfo(SdrWhiteType, path.Slice(20, 12), 24);
            uint numerator = MemoryMarshal.Read<uint>(path[48..]);
            uint denominator = MemoryMarshal.Read<uint>(path[52..]);
            string device = Encoding.Unicode.GetString(name, 20, 64);
            device = device[..device.IndexOf('\0')];

            // In 1000ths of 80 nits.
            result[device] = (MemoryMarshal.Read<uint>(white.AsSpan(20)) * 80 / 1000f, (double)numerator / denominator);
        }

        return result;
    }

    private static byte[] DeviceInfo(int type, ReadOnlySpan<byte> adapterAndId, int size)
    {
        var packet = new byte[size];
        MemoryMarshal.Write(packet, in type);
        MemoryMarshal.Write(packet.AsSpan(4), in size);
        adapterAndId.CopyTo(packet.AsSpan(8));
        Marshal.ThrowExceptionForHR(DisplayConfigGetDeviceInfo(packet));
        return packet;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] pathData, ref uint modes, byte[] modeData, nint topology);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(byte[] packet);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
}
