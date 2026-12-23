using Nitpick.Imaging;

namespace Nitpick.Capture;

/// <summary>Takes still captures of one or more monitors.</summary>
public sealed class DesktopCapture(GraphicsCaptureDevice device)
{
    /// <summary>BT.2408 reference white, used when no HDR monitor defines the brightness of SDR white.</summary>
    private const float DefaultWhiteNits = 203f;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    /// <summary>Captures a region that may span monitors.</summary>
    public LinearImage Capture(IReadOnlyList<MonitorInfo> monitors, PixelRect region, bool useDuplication = false)
    {
        List<MonitorInfo> covered = Covered(monitors, region);
        return Compose(covered, CaptureMonitors(covered, useDuplication), region);
    }

    /// <summary>Captures whole monitors, as close together in time as possible.</summary>
    public MonitorFrame[] CaptureMonitors(IReadOnlyList<MonitorInfo> monitors, bool useDuplication = false, bool includeCursor = false)
    {
        if (useDuplication)
            return [.. monitors.Select(m => DuplicationCapture.Capture(m, Timeout))];

        var sessions = new List<GraphicsCaptureMonitorSession>(monitors.Count);
        try
        {
            foreach (MonitorInfo monitor in monitors)
                sessions.Add(device.Open(monitor, includeCursor: includeCursor));
            return [.. sessions.Select(s => s.ReadFrame(Timeout))];
        }
        finally
        {
            foreach (GraphicsCaptureMonitorSession session in sessions)
                session.Dispose();
        }
    }

    /// <summary>
    /// Cuts <paramref name="region"/> out of captured monitors. A single frame that is exactly the region becomes the
    /// image itself, so do not use the frames afterwards.
    /// </summary>
    public static LinearImage Compose(IReadOnlyList<MonitorInfo> monitors, MonitorFrame[] frames, PixelRect region)
    {
        MonitorInfo? hdr = Covered(monitors, region).Find(m => m.ColorMode == MonitorColorMode.Hdr);
        float white = hdr?.SdrWhiteNits ?? DefaultWhiteNits;
        if (frames is not [{ } frame] || frame.Bounds != region)
            return RegionCompositor.Compose(frames, region, white);

        if (frame.SdrWhite != 1f)
            Normalize(frame);
        return new LinearImage(region.Width, region.Height, white, frame.Pixels);
    }

    /// <summary>Scales a frame so SDR white becomes 1.0, as <see cref="RegionCompositor"/> does.</summary>
    private static void Normalize(MonitorFrame frame)
    {
        float scale = 1f / frame.SdrWhite;
        int stride = frame.Bounds.Width * LinearImage.Channels;
        Parallel.For(0, frame.Bounds.Height, y =>
        {
            Span<Half> row = frame.Pixels.AsSpan(y * stride, stride);
            for (int i = 0; i < row.Length; i += LinearImage.Channels)
            {
                row[i] = (Half)((float)row[i] * scale);
                row[i + 1] = (Half)((float)row[i + 1] * scale);
                row[i + 2] = (Half)((float)row[i + 2] * scale);
            }
        });
    }

    /// <summary>Returns the monitors that show part of <paramref name="region"/>.</summary>
    public static List<MonitorInfo> Covered(IReadOnlyList<MonitorInfo> monitors, PixelRect region) =>
        [.. monitors.Where(m => !m.Bounds.Intersect(region).IsEmpty)];
}
