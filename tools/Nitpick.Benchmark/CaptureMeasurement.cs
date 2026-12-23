using System.Diagnostics;

namespace Nitpick.Benchmark;

/// <summary>One screenshot: hotkey, drag, clipboard, files, and the check that they hold the right picture.</summary>
internal static class CaptureMeasurement
{
    private static readonly Dictionary<(ContentKind, Rectangle), int> FileCounts = [];

    internal static Sample Run(Context context, RunningApp running, AppProfile app, CaptureScenario scenario, CaptureKind kind, int round)
    {
        var sample = new Sample(app.Name, "capture", $"{scenario.Name} {kind.ToString().ToLowerInvariant()}", round);
        ScreenWatcher screen = context.Screen;
        InputDriver input = context.Input;
        FixtureContent content;
        float[] reference;
        if (kind == CaptureKind.Rapid)
        {
            (content, reference) = context.Content(scenario.Content);
            bool toast = Timing.Wait<bool>(
                () => screen.HasToast(screen.Current.Values, reference) ? true : null, TimeSpan.FromSeconds(1.5), context.Abort) ?? false;
            sample.Values["toastVisibleAtPress"] = toast ? 1 : 0;
        }
        else
        {
            (content, reference) = context.ShowClear(scenario.Content, scenario.Animated);
        }

        bool drag = scenario.Size != SelectionSize.Screen;
        Size monitor = context.Monitor.Bounds.Size;
        Rectangle area = scenario.Size == SelectionSize.Region ? FixtureContent.Region : new Rectangle(Point.Empty, monitor);
        int files = FileCount(content, area);
        context.Clipboard.Clear();
        OutputWatcher.Clear(app.ScreenshotFolder);
        input.MoveTo(context.Desktop(area.X, area.Y));
        Thread.Sleep(100);

        // Garbage of the previous check must not be collected while the app is measured.
        GC.Collect();
        using var resources = new ResourceSampler(running.Process);
        long pressed = input.Press(drag ? app.Capture : app.CaptureScreen!);
        long origin = pressed;
        double selection = 0;
        if (drag)
        {
            long? visible = Timing.Wait<long>(
                () => screen.FirstAfter(pressed, values => screen.IsCovered(values, reference)), TimeSpan.FromSeconds(8), context.Abort);
            if (visible is not { } at)
            {
                sample.Fail("No selection appeared.");
                return sample;
            }

            selection = Timing.Milliseconds(pressed, at);
            sample.Set("hotkeyToSelectionMs", selection);
            Thread.Sleep(50);

            // Both apps include the pixel under the pointer at each end.
            (_, origin) = input.Drag(context.Desktop(area.Left, area.Top), context.Desktop(area.Right - 1, area.Bottom - 1));
        }

        var written = new List<OutputFile>();
        ClipboardEvent? image = null;
        _ = Timing.Wait<bool>(
            () =>
            {
                OutputWatcher.Poll(app.ScreenshotFolder, ".png", written);
                image ??= context.Clipboard.FirstAfter(pressed);
                return image is not null && written.Count >= files ? true : null;
            },
            TimeSpan.FromSeconds(20),
            context.Abort);

        // A further file that was not expected would arrive right after.
        Thread.Sleep(300);
        OutputWatcher.Poll(app.ScreenshotFolder, ".png", written);
        sample.Set("cpuMs", resources.Stop());
        sample.Set("peakPrivateMB", resources.Peak.Private);
        sample.Set("peakWorkingSetMB", resources.Peak.WorkingSet);
        sample.Set("gpuPeakIncreaseMB", resources.GpuPeak - resources.GpuBefore);

        if (drag)
            SelectionGone(context, sample, scenario, reference, origin);
        else if (screen.FirstAfter(pressed, values => screen.IsCovered(values, reference)) is not null)
            sample.Values["screenWasCovered"] = 1;

        Verify(sample, content, scenario, area, files, image, written, origin, selection);
        if (kind == CaptureKind.Later)
        {
            sample.Values["notificationSeen"] = Timing.Wait<bool>(
                () => screen.HasToast(screen.Current.Values, reference) ? true : null, TimeSpan.FromSeconds(2), context.Abort) is null ? 0 : 1;
        }

        if (sample.Failure is not null)
            context.CancelSelection(reference);
        OutputWatcher.Clear(app.ScreenshotFolder);
        return sample;
    }

    /// <summary>Waits and reads what the app still holds afterwards.</summary>
    internal static void Settle(Context context, RunningApp running, Sample sample)
    {
        double? gpuBefore = Gpu.UsedMegabytes;
        Timing.Sleep(TimeSpan.FromSeconds(context.Options.SettleSeconds), context.Abort);
        (double privateBytes, double workingSet) = ResourceSampler.Read(running.Process);
        sample.Set("settledPrivateMB", privateBytes);
        sample.Set("settledWorkingSetMB", workingSet);
        sample.Set("gpuSettledChangeMB", Gpu.UsedMegabytes - gpuBefore);
        sample.Set("gpuUsedMB", Gpu.UsedMegabytes);
    }

    private static void SelectionGone(
        Context context, Sample sample, CaptureScenario scenario, float[] reference, long released)
    {
        ScreenWatcher screen = context.Screen;

        // The last picture of the selection before the button was released.
        float[] last = screen.LastBefore(released).Values;
        long? gone;
        if (screen.IsCovered(last, reference) || !screen.IsClear(last, reference))
            gone = screen.FirstAfter(released, values => screen.IsClear(values, reference));
        else if (scenario.Animated)
            gone = screen.FirstAfter(released, values => screen.ClockMoved(values, last));
        else
            return;    // The selection covered every watched point, so its end cannot be seen on a still picture.

        if (gone is { } at)
            sample.Set("releaseToSelectionGoneMs", Timing.Milliseconds(released, at));
        else
            sample.Fail("The selection did not disappear.");
    }

    /// <summary>1, or 2 if the area has highlights that call for an HDR file.</summary>
    private static int FileCount(FixtureContent content, Rectangle area)
    {
        if (content.ScRgb is not { } pixels)
            return 1;
        if (!FileCounts.TryGetValue((content.Kind, area), out int count))
        {
            float limit = content.White * 1.25f;
            count = 1;
            for (int y = area.Top; y < area.Bottom && count == 1; y++)
            {
                for (int i = (y * content.Width + area.Left) * 4; i < (y * content.Width + area.Right) * 4; i += 4)
                {
                    if ((float)pixels[i] > limit || (float)pixels[i + 1] > limit || (float)pixels[i + 2] > limit)
                    {
                        count = 2;
                        break;
                    }
                }
            }

            FileCounts[(content.Kind, area)] = count;
        }

        return count;
    }

    private static void Verify(
        Sample sample, FixtureContent content, CaptureScenario scenario, Rectangle area, int files,
        ClipboardEvent? image, List<OutputFile> written, long origin, double selection)
    {
        if (image is null)
            sample.Fail("No image on the clipboard.");
        else
        {
            sample.Set("toClipboardMs", Timing.Milliseconds(origin, image.Time));
            if (image.ReadTime is { } read)
                sample.Set("toClipboardPngMs", Timing.Milliseconds(origin, read));
            if (image.Png is null)
                sample.Fail("The clipboard image has no PNG.");
            else
            {
                sample.Set("clipboardKB", image.Png.Length / 1024.0);
                Check(sample, "clipboard", content, scenario, area, image.Png, pq: false);
            }
        }

        if (written.Count != files)
            sample.Fail($"{written.Count} files instead of {files}.");
        bool hasSdr = false;
        bool hasHdr = false;
        foreach (OutputFile file in written)
        {
            byte[] png = File.ReadAllBytes(file.Path);
            bool pq = Verification.IsPq(png);
            if (pq ? hasHdr : hasSdr)
                sample.Fail($"Two {(pq ? "HDR" : "SDR")} files.");
            (hasSdr, hasHdr) = (hasSdr || !pq, hasHdr || pq);
            string kind = pq ? "hdrFile" : "file";
            sample.Set(pq ? "toHdrFileMs" : "toFileMs", Timing.Milliseconds(origin, file.Completed));
            sample.Set(kind + "KB", png.Length / 1024.0);
            Check(sample, kind, content, scenario, area, png, pq);
        }

        if (image is not null && written.Count == files)
        {
            double done = Math.Max(
                Timing.Milliseconds(origin, image.ReadTime ?? image.Time),
                written.Count == 0 ? 0 : written.Max(f => Timing.Milliseconds(origin, f.Completed)));
            sample.Set("toDoneMs", done);
            sample.Set("totalWithoutDragMs", selection + done);
        }
    }

    private static void Check(
        Sample sample, string name, FixtureContent content, CaptureScenario scenario, Rectangle area, byte[] png, bool pq)
    {
        (int width, int height, byte[] pixels) = Verification.Decode(png, pq);
        if (width != area.Width || height != area.Height)
        {
            sample.Fail($"The {name} is {width}x{height} instead of {area.Width}x{area.Height}.");
            return;
        }

        var size = new Size(width, height);
        uint? stamp = null;
        if (scenario.Animated)
        {
            stamp = Verification.ReadClock(
                pq
                    ? (x, y) => BitConverter.ToUInt16(pixels, (y * width + x) * 8 + 2) > 20_000
                    : (x, y) => pixels[(y * width + x) * 4 + 1] > 128,
                area.Location,
                size);
            if (stamp is null)
            {
                sample.Fail($"The {name} has no readable clock.");
                return;
            }
        }

        PictureError error = pq
            ? Verification.Pq(content, pixels, size, area.Location, stamp)
            : Verification.Sdr(content, pixels, size, area.Location, stamp);
        sample.Set(name + "MeanError", error.Mean);
        sample.Set(name + "MaxError", error.Max);
        sample.Set(name + "ComparedShare", error.Compared);
        if (!error.Bad.IsEmpty)
            sample.Fail($"The {name} is wrong: errors up to {error.Max:0.#} (mean {error.Mean:0.###}) within {error.Bad}.");
        Debug.Assert(error.Compared > 0, "Nothing of the picture had a known value.");
    }
}
