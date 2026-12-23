using System.Runtime.InteropServices;
using System.Text;

namespace Nitpick.Benchmark;

/// <summary>
/// The whole graphics card through NVIDIA's management library, which <c>nvidia-smi</c> uses too. Per-process
/// counters are wrong for Windows.Graphics.Capture, so only the total is meaningful.
/// </summary>
internal static class Gpu
{
    private static readonly nint Device = Initialize();

    internal static bool IsAvailable => Device != 0;

    internal static double? UsedMegabytes =>
        IsAvailable && nvmlDeviceGetMemoryInfo(Device, out Memory memory) == 0 ? memory.Used / 1048576.0 : null;

    internal static double? EncoderPercent =>
        IsAvailable && nvmlDeviceGetEncoderUtilization(Device, out uint utilization, out _) == 0 ? utilization : null;

    internal static string Description
    {
        get
        {
            if (!IsAvailable)
                return "no NVIDIA card";
            var name = new byte[96];
            var driver = new byte[96];
            _ = nvmlDeviceGetName(Device, name, name.Length);
            _ = nvmlSystemGetDriverVersion(driver, driver.Length);
            return $"{Read(name)}, driver {Read(driver)}";

            static string Read(byte[] text) => Encoding.ASCII.GetString(text, 0, Array.IndexOf(text, (byte)0));
        }
    }

    private static nint Initialize()
    {
        try
        {
            return nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out nint device) == 0 ? device : 0;
        }
        catch (DllNotFoundException)
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [DllImport("nvml.dll")]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetMemoryInfo(nint device, out Memory memory);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetEncoderUtilization(nint device, out uint utilization, out uint period);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetName(nint device, byte[] name, int length);

    [DllImport("nvml.dll")]
    private static extern int nvmlSystemGetDriverVersion(byte[] version, int length);
}
