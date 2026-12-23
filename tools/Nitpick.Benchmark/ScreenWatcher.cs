using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Benchmark;

/// <summary>
/// Watches a few points of one monitor with Desktop Duplication. Every presented frame is remembered with its own
/// present time, so "visible on the screen" is known to the refresh, however late this thread reads it.
/// </summary>
internal sealed class ScreenWatcher : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<ScreenFrame> _frames = [];
    private readonly MonitorDetails _monitor;
    private readonly Point[] _points;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private volatile bool _closing;
    private Exception? _failure;

    internal ScreenWatcher(MonitorDetails monitor)
    {
        _monitor = monitor;
        int width = monitor.Bounds.Width;
        int height = monitor.Bounds.Height;
        Rectangle[] probes = FixtureContent.Probes(width, height);
        Rectangle clock = FixtureContent.Clock;
        _points =
        [
            .. probes.Concat(FixtureContent.ToastProbes(width, height)).Select(r => new Point(r.X + r.Width / 2, r.Y + r.Height / 2)),

            // The lowest bits of the clock, which change with every refresh while the picture moves.
            .. Enumerable.Range(0, 8).Select(i => new Point(clock.X + i * FixtureContent.ClockCell + FixtureContent.ClockCell / 2, clock.Y + FixtureContent.ClockCell / 2)),
        ];
        ProbeCount = probes.Length;
        ToastCount = FixtureContent.ToastProbes(width, height).Length;
        _thread = new Thread(Watch) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        bool started = _started.Wait(TimeSpan.FromSeconds(10));
        if (_failure is not null || !started)
            throw new InvalidOperationException($"Desktop Duplication failed: {_failure?.Message ?? "no frame arrived"}");
    }

    private int ProbeCount { get; }

    private int ToastCount { get; }

    /// <summary>The frame on the screen now.</summary>
    internal ScreenFrame Current
    {
        get
        {
            lock (_lock)
                return _frames.Count > 0 ? _frames[^1] : throw new InvalidOperationException("No frame was seen on the screen yet.");
        }
    }

    /// <summary>The frame that was on the screen just before <paramref name="time"/>.</summary>
    internal ScreenFrame LastBefore(long time)
    {
        lock (_lock)
            return _frames.FindLast(frame => frame.Time < time) ?? _frames[0];
    }

    /// <summary>The present time of the first frame after <paramref name="after"/> that matches.</summary>
    internal long? FirstAfter(long after, Predicate<float[]> matches)
    {
        lock (_lock)
        {
            foreach (ScreenFrame frame in _frames)
            {
                if (frame.Time > after && matches(frame.Values))
                    return frame.Time;
            }
        }

        return null;
    }

    /// <summary>Whether the screen is covered or dimmed compared with <paramref name="reference"/>.</summary>
    internal bool IsCovered(float[] values, float[] reference)
    {
        int changed = 0;
        for (int i = 0; i < ProbeCount; i++)
        {
            if (Differs(values[i], reference[i], 0.08f))
                changed++;
        }

        return changed * 5 >= ProbeCount * 3;
    }

    internal bool IsClear(float[] values, float[] reference)
    {
        for (int i = 0; i < ProbeCount; i++)
        {
            if (Differs(values[i], reference[i], 0.03f))
                return false;
        }

        return true;
    }

    /// <summary>Whether something lies in the corner where notifications appear.</summary>
    internal bool HasToast(float[] values, float[] reference)
    {
        for (int i = ProbeCount; i < ProbeCount + ToastCount; i++)
        {
            if (Differs(values[i], reference[i], 0.05f))
                return true;
        }

        return false;
    }

    /// <summary>Whether the clock shows another time, which means that the live screen is visible again.</summary>
    internal bool ClockMoved(float[] values, float[] frozen)
    {
        for (int i = ProbeCount + ToastCount; i < values.Length; i++)
        {
            if (Differs(values[i], frozen[i], 0.3f))
                return true;
        }

        return false;
    }

    public void Dispose()
    {
        _closing = true;
        _thread.Join();
        _started.Dispose();
    }

    private static bool Differs(float value, float reference, float fraction) =>
        MathF.Abs(value - reference) > fraction * MathF.Max(reference, 0.2f);

    private void Watch()
    {
        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            (IDXGIAdapter1 adapter, IDXGIOutput1 output) = FindOutput(factory);
            using (adapter)
            using (output)
            {
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, [], out ID3D11Device? created)
                    .CheckError();
                using ID3D11Device device = created!;
                using IDXGIOutput5 output5 = output.QueryInterface<IDXGIOutput5>();
                while (!_closing)
                    Duplicate(device, output5);
            }
        }
        catch (Exception exception)
        {
            _failure = exception;
        }
        finally
        {
            _started.Set();
        }
    }

    private void Duplicate(ID3D11Device device, IDXGIOutput5 output)
    {
        using IDXGIOutputDuplication duplication = output.DuplicateOutput1(device, [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm]);
        Format format = duplication.Description.ModeDescription.Format;
        bool isFloat = format == Format.R16G16B16A16_Float;
        using ID3D11Texture2D staging = device.CreateTexture2D(new Texture2DDescription(
            format, (uint)_points.Length, 1, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        while (!_closing)
        {
            Result result = duplication.AcquireNextFrame(50, out OutduplFrameInfo info, out IDXGIResource? resource);
            if (result == Vortice.DXGI.ResultCode.WaitTimeout)
                continue;
            if (result.Failure)
            {
                // Mode changes and full-screen switches end a duplication.
                Thread.Sleep(50);
                return;
            }

            using (resource)
            {
                try
                {
                    // Pointer-only updates have no new picture. The very first frame holds the screen as it is, even so.
                    if (info.LastPresentTime == 0 && _started.IsSet)
                        continue;

                    using ID3D11Texture2D desktop = resource!.QueryInterface<ID3D11Texture2D>();
                    for (int i = 0; i < _points.Length; i++)
                    {
                        Point p = _points[i];
                        device.ImmediateContext.CopySubresourceRegion(
                            staging, 0, (uint)i, 0, 0, desktop, 0, new Vortice.Mathematics.Box(p.X, p.Y, 0, p.X + 1, p.Y + 1, 1));
                    }

                    Read(device.ImmediateContext, staging, isFloat, info.LastPresentTime == 0 ? Timing.Now : info.LastPresentTime);
                }
                finally
                {
                    duplication.ReleaseFrame();
                }
            }
        }
    }

    private void Read(ID3D11DeviceContext context, ID3D11Texture2D staging, bool isFloat, long time)
    {
        var values = new float[_points.Length];
        MappedSubresource mapped = context.Map(staging, 0, MapMode.Read);
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = isFloat
                ? (float)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(mapped.DataPointer, i * 8 + 2))
                : Marshal.ReadByte(mapped.DataPointer, i * 4 + 1) / 255f;
        }

        context.Unmap(staging, 0);
        lock (_lock)
        {
            _frames.Add(new ScreenFrame(time, values));

            // About two minutes of a moving picture.
            if (_frames.Count > 16_000)
                _frames.RemoveRange(0, 8_000);
        }

        _started.Set();
    }

    private (IDXGIAdapter1, IDXGIOutput1) FindOutput(IDXGIFactory1 factory)
    {
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
        {
            for (uint o = 0; adapter!.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
            {
                using (output)
                {
                    if (output!.Description.DeviceName == _monitor.Device)
                        return (adapter, output.QueryInterface<IDXGIOutput1>());
                }
            }

            adapter.Dispose();
        }

        throw new InvalidOperationException($"{_monitor.Device} was not found.");
    }
}
