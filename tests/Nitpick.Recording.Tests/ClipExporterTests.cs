using Nitpick.Imaging;
using Nitpick.Recording.Clips;
using NUnit.Framework;
using Vortice.Direct3D11;

namespace Nitpick.Recording.Tests;

public sealed class ClipExporterTests
{
    private const int Frames = 120;

    private static readonly PixelRect Whole = new(0, 0, TestClip.Width, TestClip.Height);

    private TestClip _clips = null!;
    private string _numbered = null!;

    [OneTimeSetUp]
    public void WriteClip()
    {
        _ = Gpu.Device;
        _clips = new TestClip();
        _numbered = _clips.Write("numbered.mp4", Frames, TestClip.PaintNumber);
    }

    [OneTimeTearDown]
    public void Delete() => _clips?.Dispose();

    [Test]
    public void ExportAsync_Trimmed_HasExactlyTheWantedFrames()
    {
        string file = Export(_numbered, "trim.mp4", new ClipEdit(TimeOf(31), TimeOf(91), Whole, false, ToneCurve.Balanced), new ExportPreset());

        Assert.That(ReadNumbers(file, out ClipInfo info), Is.EqualTo(Enumerable.Range(31, 60)));
        Assert.That(info.Duration.TotalSeconds, Is.EqualTo(1).Within(0.001));
        Assert.That(info.FramesPerSecond, Is.EqualTo(60));
    }

    [TestCase(VideoCodec.H264)]
    [TestCase(VideoCodec.Hevc)]
    [TestCase(VideoCodec.Av1)]
    public void ExportAsync_AnyCodec_KeepsFramesInOrder(VideoCodec codec)
    {
        Gpu.Require(codec);
        string file = Export(
            _numbered, $"order-{codec}.mp4", new ClipEdit(default, TimeOf(Frames), Whole, false, ToneCurve.Balanced),
            new ExportPreset { Codec = codec });

        // The time of each frame, because players show them by it.
        using var reader = new ClipReader(Gpu.Device, file, TestClip.White);
        List<(int Number, int Place)> frames = [];
        while (TestClip.ReadNumber(reader, out TimeSpan time) is { } number)
            frames.Add((number, (int)Math.Round(time.TotalSeconds * 60)));
        Assert.That(frames, Is.EqualTo(Enumerable.Range(0, Frames).Select(i => (i, i))));
    }

    [Test]
    public void ExportAsync_HalfFrameRate_KeepsEverySecondFrame()
    {
        string file = Export(
            _numbered, "half.mp4", new ClipEdit(TimeOf(10), TimeOf(70), Whole, false, ToneCurve.Balanced),
            new ExportPreset { MaxFramesPerSecond = 30 });

        Assert.That(ReadNumbers(file, out ClipInfo info), Is.EqualTo(Enumerable.Range(0, 30).Select(i => 10 + i * 2)));
        Assert.That(info.FramesPerSecond, Is.EqualTo(30));
        Assert.That(info.Duration.TotalSeconds, Is.EqualTo(1).Within(0.001));
    }

    [Test]
    public void ExportAsync_Cropped_KeepsPixelsExactlyInPlace()
    {
        string source = _clips.Write("square.mp4", 2, (_, image) =>
        {
            TestClip.Fill(image, Whole, 0, 0, 0);
            TestClip.Fill(image, new PixelRect(111, 71, 21, 21), 1, 1, 1);
        });
        var crop = new PixelRect(101, 51, 201, 131);

        string file = Export(source, "crop.mp4", new ClipEdit(default, TimeOf(2), crop, false, ToneCurve.Balanced), new ExportPreset());

        (Half[] pixels, ClipInfo info) = ReadFirst(file);
        Assert.That((info.Width, info.Height), Is.EqualTo((200, 130)));
        float At(int x, int y) => (float)pixels[(y * info.Width + x) * 4];
        Assert.That(new[] { At(10, 20), At(30, 20), At(10, 40), At(30, 40), At(20, 30) }, Is.All.GreaterThan(0.6f));
        Assert.That(new[] { At(9, 20), At(31, 20), At(10, 19), At(10, 41), At(31, 41) }, Is.All.LessThan(0.2f));
    }

    // Where the picture lies is also in the file, so readers that respect it do not see the bars.
    [TestCase(false)]
    [TestCase(true)]
    public void ExportAsync_Av1InAnySize_StoresWhereThePictureIs(bool hdr)
    {
        Gpu.Require(VideoCodec.Av1);
        string source = _clips.Write($"bars-{hdr}.mp4", 2, (_, image) => TestClip.Fill(image, Whole, 1, 1, 1), hdr: hdr);
        var crop = new PixelRect(20, 20, 198, 134);
        (int Width, int Height) frame = VideoDevice.FindAv1Frame(crop.Width, crop.Height)!.Value;

        string file = Export(
            source, $"barred-{hdr}.mp4", new ClipEdit(default, TimeOf(2), crop, false, ToneCurve.Exact),
            new ExportPreset { Codec = VideoCodec.Av1, KeepHdr = hdr });

        Assert.That(
            VideoFile.Open(file).Picture,
            Is.EqualTo(new PixelRect(((frame.Width - 198) / 2) & ~1, ((frame.Height - 134) / 2) & ~1, 198, 134)));
        (Half[] pixels, ClipInfo info) = ReadFirst(file);
        Assert.That(info.IsHdr, Is.EqualTo(hdr));
        Assert.That(pixels.Where((_, i) => i % 4 == 0).Select(v => (float)v), Is.All.EqualTo(1).Within(0.1));
    }

    [Test]
    public void ExportAsync_ScaledDownFarBelowHalf_AveragesInLinearLight()
    {
        // Lines one pixel wide, which sampling instead of averaging turns into bands.
        string source = _clips.Write("lines.mp4", 2, (_, image) =>
        {
            for (int x = 0; x < image.Width; x++)
                TestClip.Fill(image, new PixelRect(x, 0, 1, image.Height), x % 2, x % 2, x % 2);
        }, width: 1280, height: 768, bitsPerSecond: 60_000_000);
        var preset = new ExportPreset { MaxShortSide = 128, Quality = ExportQuality.Best };

        string file = Export(
            source, "small.mp4", new ClipEdit(default, TimeOf(2), new PixelRect(0, 0, 1280, 768), false, ToneCurve.Balanced), preset);

        (Half[] pixels, ClipInfo info) = ReadFirst(file);
        Assert.That((info.Width, info.Height), Is.EqualTo((214, 128)));
        Assert.That(pixels.Where((_, i) => i % 4 == 0).Select(v => (float)v), Is.All.EqualTo(0.5f).Within(0.08f));
    }

    [Test]
    public void ExportAsync_HdrRecordingToSdr_IsToneMappedWithTheClipsPeak()
    {
        // Gray highlight of 4 times SDR white next to plain gray.
        string source = _clips.Write("bright.mp4", 4, (_, image) =>
        {
            TestClip.Fill(image, Whole, 0.5f, 0.5f, 0.5f);
            TestClip.Fill(image, new PixelRect(0, 0, 160, 192), 4, 4, 4);
        }, hdr: true);

        string file = Export(source, "sdr.mp4", new ClipEdit(default, TimeOf(4), Whole, false, ToneCurve.Soft), new ExportPreset());

        (Half[] pixels, ClipInfo info) = ReadFirst(file);
        Assert.That(info.IsHdr, Is.False);
        var settings = new ToneMapSettings(ToneCurve.Soft, 4);
        Assert.That((float)pixels[(96 * 320 + 80) * 4], Is.EqualTo(SdrRenderer.Map(4, 4, 4, settings, TestClip.White).R).Within(0.02));
        Assert.That((float)pixels[(96 * 320 + 240) * 4], Is.EqualTo(SdrRenderer.Map(0.5f, 0.5f, 0.5f, settings, TestClip.White).R).Within(0.02));
    }

    [TestCase(VideoCodec.Hevc)]
    [TestCase(VideoCodec.Av1)]
    public void ExportAsync_KeepHdr_StaysPq(VideoCodec codec)
    {
        Gpu.Require(codec);
        string source = _clips.Write($"keep-{codec}.mp4", 4, (_, image) => TestClip.Fill(image, Whole, 4, 2, 0.5f), hdr: true);

        string file = Export(
            source, $"hdr-{codec}.mp4", new ClipEdit(default, TimeOf(4), Whole, false, ToneCurve.Balanced),
            new ExportPreset { Codec = codec, KeepHdr = true });

        (Half[] pixels, ClipInfo info) = ReadFirst(file);
        Assert.That(info.IsHdr, Is.True);
        int at = (96 * 320 + 160) * 4;
        Assert.That((float)pixels[at], Is.EqualTo(4).Within(0.15));
        Assert.That((float)pixels[at + 1], Is.EqualTo(2).Within(0.1));
        Assert.That((float)pixels[at + 2], Is.EqualTo(0.5f).Within(0.08));
    }

    [TestCase(VideoCodec.H264)]
    [TestCase(VideoCodec.Av1)]
    public void ExportAsync_NoisyPictureWithSizeLimit_StaysBelowIt(VideoCodec codec)
    {
        Gpu.Require(codec);
        var random = new Random(1);
        string source = _clips.Write($"noise-{codec}.mp4", 90, (_, image) =>
        {
            foreach (ref Half value in image.Pixels.AsSpan())
                value = (Half)random.NextSingle();
        }, width: 640, height: 384, bitsPerSecond: 80_000_000);
        var preset = new ExportPreset { Codec = codec, MaxMegabytes = 0.4 };

        string file = Export(
            source, $"limited-{codec}.mp4",
            new ClipEdit(default, TimeOf(90), new PixelRect(0, 0, 640, 384), false, ToneCurve.Balanced), preset);

        Assert.That(new FileInfo(file).Length, Is.LessThanOrEqualTo(400_000).And.GreaterThan(100_000));
        ReadNumbers(file, out ClipInfo info);
        Assert.That(info.Duration.TotalSeconds, Is.EqualTo(1.5).Within(0.02));
    }

    [Test]
    public void ExportAsync_LimitNothingFitsInto_FailsAndLeavesNoFile()
    {
        string target = _clips.File("impossible.mp4");

        Assert.That(
            () => Export(
                _numbered, "impossible.mp4", new ClipEdit(default, TimeOf(Frames), Whole, false, ToneCurve.Balanced),
                new ExportPreset { MaxMegabytes = 0.004 }),
            Throws.InvalidOperationException);
        Assert.That(File.Exists(target), Is.False);
        Assert.That(Directory.GetFiles(_clips.Folder, "*.exporting.mp4"), Is.Empty);
    }

    [Test]
    public void ExportAsync_AnyClip_PutsTheIndexInFront()
    {
        string file = Export(_numbered, "faststart.mp4", new ClipEdit(default, TimeOf(30), Whole, false, ToneCurve.Balanced), new ExportPreset());

        byte[] bytes = File.ReadAllBytes(file);
        Assert.That(IndexOf("moov"u8), Is.Positive.And.LessThan(IndexOf("mdat"u8)));

        int IndexOf(ReadOnlySpan<byte> type) => bytes.AsSpan().IndexOf(type);
    }

    [Test]
    public void ExportAsync_WithSound_StartsItExactlyAtTheStartOfTheClip()
    {
        // A tone that starts one second into the recording.
        string source = _clips.Write(
            "tone.mp4", Frames, TestClip.PaintNumber,
            sound: sample => sample < SoundRecorder.SampleRate ? 0 : 0.8f * MathF.Sin(sample * MathF.Tau * 1000 / SoundRecorder.SampleRate));

        string file = Export(source, "sound.mp4", new ClipEdit(TimeOf(30), TimeOf(90), Whole, false, ToneCurve.Balanced), new ExportPreset());

        using var reader = new ClipSoundReader(file);
        var samples = new float[2 * SoundRecorder.SampleRate * SoundRecorder.Channels];
        int count = reader.Read(samples) / SoundRecorder.Channels;
        int onset = Enumerable.Range(0, count).First(i => MathF.Abs(samples[i * 2]) > 0.3f);

        // Half a second in, and as long as the pictures apart from the last block of the encoder.
        Assert.That(onset, Is.EqualTo(SoundRecorder.SampleRate / 2).Within(SoundRecorder.SampleRate / 200));
        Assert.That(count, Is.EqualTo(SoundRecorder.SampleRate).Within(2500));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ExportAsync_Muted_DecidesWhetherThereIsSound(bool mute)
    {
        string source = _clips.Write($"mute-{mute}.mp4", 30, TestClip.PaintNumber, sound: _ => 0.1f);

        string file = Export(source, $"muted-{mute}.mp4", new ClipEdit(default, TimeOf(30), Whole, mute, ToneCurve.Balanced), new ExportPreset());

        ReadNumbers(file, out ClipInfo info);
        Assert.That(info.HasSound, Is.EqualTo(!mute));
    }

    [Test]
    public void ExportAsync_Cancelled_LeavesNoFile()
    {
        string folder = Directory.CreateDirectory(_clips.File("cancel")).FullName;
        using var cancellation = new CancellationTokenSource();

        Task<long> export = ClipExporter.ExportAsync(
            _numbered, Path.Combine(folder, "cancelled.mp4"), TestClip.White,
            new ClipEdit(default, TimeOf(Frames), Whole, false, ToneCurve.Balanced), new ExportPreset(),
            new Immediately(_ => cancellation.Cancel()), cancellation.Token);

        Assert.That(async () => await export, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(Directory.GetFileSystemEntries(folder), Is.Empty);
    }

    [Test]
    public void ExportAsync_Finished_ReportsRisingProgressUpToOne()
    {
        List<double> reported = [];

        ClipExporter.ExportAsync(
            _numbered, _clips.File("progress.mp4"), TestClip.White,
            new ClipEdit(default, TimeOf(60), Whole, false, ToneCurve.Balanced), new ExportPreset(),
            new Immediately(reported.Add), default).GetAwaiter().GetResult();

        Assert.That(reported, Is.Ordered.And.All.InRange(0d, 1d));
        Assert.That(reported[^1], Is.EqualTo(1));
    }

    private static TimeSpan TimeOf(int frame) => TimeSpan.FromTicks(frame * TimeSpan.TicksPerSecond / 60);

    private string Export(string source, string name, ClipEdit edit, ExportPreset preset)
    {
        string file = _clips.File(name);
        long size = ClipExporter.ExportAsync(source, file, TestClip.White, edit, preset, null, default).GetAwaiter().GetResult();
        Assert.That(size, Is.EqualTo(new FileInfo(file).Length));
        return file;
    }

    private static List<int> ReadNumbers(string file, out ClipInfo info)
    {
        using var reader = new ClipReader(Gpu.Device, file, TestClip.White);
        info = reader.Info;
        List<int> numbers = [];
        while (TestClip.ReadNumber(reader, out _) is { } number)
            numbers.Add(number);
        return numbers;
    }

    private static (Half[] Pixels, ClipInfo Info) ReadFirst(string file)
    {
        using var reader = new ClipReader(Gpu.Device, file, TestClip.White);
        using ID3D11Texture2D picture = Gpu.CreatePicture(reader.Info.Width, reader.Info.Height);
        Assert.That(reader.ReadFrame(picture, out _), Is.True);
        return (Gpu.Download(picture), reader.Info);
    }

    /// <summary>Reports on the reporting thread, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class Immediately(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
