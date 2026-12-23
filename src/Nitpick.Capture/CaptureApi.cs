namespace Nitpick.Capture;

/// <summary>The Windows API a picture of a monitor came from.</summary>
public enum CaptureApi
{
    /// <summary>DXGI Desktop Duplication. Fast, but only delivers a picture when the monitor presents one.</summary>
    Duplication,

    /// <summary>Windows.Graphics.Capture.</summary>
    GraphicsCapture,
}
