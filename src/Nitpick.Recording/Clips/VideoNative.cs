using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace Nitpick.Recording.Clips;

/// <summary>
/// The part of Direct3D 12 that tells what a video encoder needs. Nitpick encodes with Media Foundation, which does not.
/// </summary>
internal static class VideoNative
{
    private const int FeatureLevel11 = 0xb000;
    private const int FeatureEncoderOutputResolution = 36;
    private const int CodecAv1 = 2;

    /// <summary>
    /// What the sizes of AV1 videos must be multiples of, or null if the driver does not tell.
    /// </summary>
    internal static unsafe (int Width, int Height)? FindAv1Step(IDXGIAdapter1 adapter)
    {
        Guid deviceId = new("189819f1-1db6-4b57-be54-1821339b85f7");
        if (D3D12CreateDevice(adapter.NativePointer, FeatureLevel11, in deviceId, out nint device) < 0)
            return null;

        object? wrapper = null;
        try
        {
            wrapper = Marshal.GetUniqueObjectForIUnknown(device);
            var resolution = new EncoderOutputResolution { Codec = CodecAv1 };
            if (wrapper is not IVideoDevice video
                || video.CheckFeatureSupport(FeatureEncoderOutputResolution, &resolution, (uint)sizeof(EncoderOutputResolution)) < 0
                || resolution.IsSupported == 0
                || resolution.WidthStep is 0 or > int.MaxValue
                || resolution.HeightStep is 0 or > int.MaxValue)
            {
                return null;
            }

            return ((int)resolution.WidthStep, (int)resolution.HeightStep);
        }
        finally
        {
            if (wrapper is not null)
                Marshal.FinalReleaseComObject(wrapper);
            Marshal.Release(device);
        }
    }

    [DllImport("d3d12.dll")]
    private static extern int D3D12CreateDevice(nint adapter, int minimumFeatureLevel, in Guid interfaceId, out nint device);

    /// <summary><c>D3D12_FEATURE_DATA_VIDEO_ENCODER_OUTPUT_RESOLUTION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderOutputResolution
    {
        public uint Node;
        public int Codec;
        public uint RatioCount;
        public int IsSupported;
        public uint LeastWidth;
        public uint LeastHeight;
        public uint MostWidth;
        public uint MostHeight;
        public uint WidthStep;
        public uint HeightStep;
        public nint Ratios;
    }

    /// <summary>The start of <c>ID3D12VideoDevice</c>.</summary>
    [ComImport, Guid("1F052807-0B46-4ACC-8A89-364F793718A4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVideoDevice
    {
        [PreserveSig]
        unsafe int CheckFeatureSupport(int feature, void* data, uint size);
    }
}
