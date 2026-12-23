using System.Drawing;
using System.Runtime.InteropServices;
using Nitpick.Imaging;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Capture;

/// <summary>
/// Freezes monitors on the GPU as fast as possible. Desktop Duplication and Windows.Graphics.Capture start at the
/// same time, and each monitor takes whichever delivers first: duplication is faster, but says nothing while the
/// screen does not change.
/// </summary>
public static class ScreenGrabber
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Returns one picture per monitor, in the same order. Uses the immediate context of the device, so nothing else
    /// may use it meanwhile.
    /// </summary>
    /// <param name="black">
    /// An earlier attempt that showed nothing, for the same monitors. Each monitor then uses the other API.
    /// </param>
    /// <exception cref="TimeoutException">Windows delivered no picture in time.</exception>
    public static FrozenMonitor[] Grab(
        GraphicsCaptureDevice device, IReadOnlyList<MonitorInfo> monitors, bool includeCursor, IReadOnlyList<FrozenMonitor>? black = null)
    {
        device.WaitForBackground();
        using var normalizer = new TextureNormalizer(device.Device);
        Attempt[] attempts = [.. monitors.Select((m, i) => new Attempt(m, black?[i].Api))];
        try
        {
            Duplicate(device.Device, attempts);
            foreach (Attempt attempt in attempts)
            {
                if (attempt.Avoid != CaptureApi.GraphicsCapture)
                    attempt.Session = Task.Run(() => device.Open(attempt.Monitor, includeCursor: includeCursor));
            }

            Wait(attempts, normalizer, includeCursor);
            return [.. attempts.Select(a => a.Result!)];
        }
        catch
        {
            foreach (Attempt attempt in attempts)
                attempt.Result?.Dispose();
            throw;
        }
        finally
        {
            foreach (Attempt attempt in attempts)
                attempt.StopDuplication();

            // Starting a session takes about 30 ms, which nobody needs to wait for once duplication has delivered.
            Task<GraphicsCaptureMonitorSession>[] sessions = [.. attempts.Select(a => a.Session).OfType<Task<GraphicsCaptureMonitorSession>>()];
            device.Background = Task.WhenAll(sessions).ContinueWith(
                done =>
                {
                    _ = done.Exception;
                    foreach (Task<GraphicsCaptureMonitorSession> session in sessions)
                    {
                        if (session.IsCompletedSuccessfully)
                            session.Result.Dispose();
                    }
                },
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Starts duplication of all monitors before waiting for any. A monitor on another GPU is refused, and then only
    /// Windows.Graphics.Capture remains for it.
    /// </summary>
    private static void Duplicate(ID3D11Device device, Attempt[] attempts) => MonitorEnumerator.ForEachOutput((_, output) =>
    {
        nint handle = output.Description1.Monitor;
        if (Array.Find(attempts, a => a.Monitor.Handle == handle) is { } attempt && attempt.Avoid != CaptureApi.Duplication)
        {
            try
            {
                attempt.Duplication = output.DuplicateOutput1(device, [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm]);
            }
            catch (SharpGenException exception)
            {
                attempt.Problem = exception;
            }
        }

        return false;
    });

    private static void Wait(Attempt[] attempts, TextureNormalizer normalizer, bool includeCursor)
    {
        long deadline = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
        while (true)
        {
            bool waited = false;
            Attempt? pending = null;
            foreach (Attempt attempt in attempts)
            {
                if (attempt.Result is not null)
                    continue;

                // Waiting inside one duplication returns as soon as it has a frame, unlike sleeping.
                if (attempt.Duplication is not null)
                {
                    PollDuplication(attempt, normalizer, includeCursor, waited ? 0u : 1u);
                    waited = true;
                }

                if (attempt.Result is null && attempt.Session is { IsCompleted: true } session)
                    PollSession(attempt, session, normalizer);

                if (attempt.Result is not null)
                    continue;

                if (attempt.Duplication is null && attempt.Session is null or { IsFaulted: true })
                {
                    if (attempt.Session?.Exception?.InnerException is { } failure)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    throw attempt.Problem ?? NoFrame(attempt.Monitor);
                }

                pending = attempt;
            }

            if (pending is null)
                return;
            if (Environment.TickCount64 >= deadline)
                throw NoFrame(pending.Monitor);
            if (!waited)
                Thread.Sleep(1);
        }
    }

    private static TimeoutException NoFrame(MonitorInfo monitor) =>
        new(Strings.FormatNoFrameFrom(monitor.DeviceName, $"{Timeout.TotalMilliseconds:0}"));

    private static void PollSession(Attempt attempt, Task<GraphicsCaptureMonitorSession> session, TextureNormalizer normalizer)
    {
        if (!session.IsCompletedSuccessfully || session.Result.TryTakeFrame() is not { } frame)
            return;

        using (frame)
            attempt.Result = normalizer.Convert(frame.Texture, attempt.Monitor, rotationDegrees: 0, CaptureApi.GraphicsCapture);
        attempt.StopDuplication();
    }

    private static void PollDuplication(Attempt attempt, TextureNormalizer normalizer, bool includeCursor, uint milliseconds)
    {
        IDXGIOutputDuplication duplication = attempt.Duplication!;
        Result result = duplication.AcquireNextFrame(milliseconds, out OutduplFrameInfo info, out IDXGIResource? resource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout)
            return;
        if (result.Failure)
        {
            attempt.Problem = new SharpGenException(result);
            attempt.StopDuplication();
            return;
        }

        bool done = false;
        using (resource)
        {
            try
            {
                // Cursor news can come with a frame that has no picture yet, and is not repeated later.
                attempt.ReadCursor(info, includeCursor);

                // Until something is presented the surface is black or stale.
                if (info.LastPresentTime == 0)
                    return;

                done = true;
                if (attempt.NeedsOtherApiForCursor(includeCursor))
                    return;

                using ID3D11Texture2D texture = resource!.QueryInterface<ID3D11Texture2D>();
                FrozenMonitor frozen = normalizer.Convert(texture, attempt.Monitor, attempt.Monitor.RotationDegrees, CaptureApi.Duplication);
                attempt.Result = frozen;
                if (includeCursor && attempt.CursorVisible)
                    frozen.Draw(attempt.Cursor!, attempt.CursorPosition.X, attempt.CursorPosition.Y);
            }
            finally
            {
                duplication.ReleaseFrame();
                if (done)
                    attempt.StopDuplication();
            }
        }
    }

    /// <summary>What is known so far about one monitor.</summary>
    private sealed class Attempt(MonitorInfo monitor, CaptureApi? avoid)
    {
        internal MonitorInfo Monitor { get; } = monitor;

        internal CaptureApi? Avoid { get; } = avoid;

        internal IDXGIOutputDuplication? Duplication { get; set; }

        internal Task<GraphicsCaptureMonitorSession>? Session { get; set; }

        internal FrozenMonitor? Result { get; set; }

        /// <summary>Why duplication failed.</summary>
        internal Exception? Problem { get; set; }

        /// <summary>Whether duplication says the cursor is on this monitor. Its picture is then <see cref="Cursor"/>.</summary>
        internal bool CursorVisible { get; private set; }

        /// <summary>Top left corner of the cursor's picture, in upright pixels of the monitor.</summary>
        internal Point CursorPosition { get; private set; }

        internal CursorShape? Cursor { get; private set; }

        internal void StopDuplication()
        {
            Duplication?.Dispose();
            Duplication = null;
        }

        /// <param name="withShape">Whether the cursor's picture is wanted, too.</param>
        internal unsafe void ReadCursor(OutduplFrameInfo info, bool withShape)
        {
            if (info.LastMouseUpdateTime != 0)
            {
                CursorVisible = info.PointerPosition.Visible;
                CursorPosition = new Point(info.PointerPosition.Position.X, info.PointerPosition.Position.Y);
            }

            if (!withShape || info.PointerShapeBufferSize == 0)
                return;

            var data = new byte[info.PointerShapeBufferSize];
            OutduplPointerShapeInfo shape;
            fixed (byte* pointer = data)
                Duplication!.GetFramePointerShape((uint)data.Length, (nint)pointer, out _, out shape).CheckError();

            var kind = (CursorKind)shape.Type;
            int height = (int)shape.Height / (kind == CursorKind.Monochrome ? 2 : 1);
            Cursor = new CursorShape(kind, (int)shape.Width, height, (int)shape.Pitch, data);
        }

        /// <summary>
        /// Whether duplication cannot give the wanted picture because of the cursor. Without a cursor of its own on
        /// this monitor, Windows draws it into the picture, also if it was not wanted. And a wanted cursor needs its shape.
        /// </summary>
        internal bool NeedsOtherApiForCursor(bool includeCursor)
        {
            if (CursorVisible)
                return includeCursor && Cursor is null;

            var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            if (!GetCursorInfo(ref info))
                return true;

            const int showing = 1;
            var pixel = new PixelRect(info.Position.X, info.Position.Y, 1, 1);
            return (info.Flags & showing) != 0 && !Monitor.Bounds.Intersect(pixel).IsEmpty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public nint Cursor;
        public Point Position;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo info);
}
