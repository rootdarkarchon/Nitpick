using Nitpick.Imaging;
using Nitpick.Recording.Clips;
using NUnit.Framework;
using Vortice.Direct3D11;

namespace Nitpick.Recording.Tests;

/// <summary>Fills a replay buffer through the real encoder and checks the files it saves.</summary>
public sealed class ReplayBufferTests
{
    private const int Rate = 60;
    private const int SamplesPerFrame = SoundRecorder.SampleRate / Rate;

    private readonly TestClip _clips = new();

    [OneTimeTearDown]
    public void DeleteFiles() => _clips.Dispose();

    [TestCase(VideoCodec.Hevc, false)]
    [TestCase(VideoCodec.Hevc, true)]
    [TestCase(VideoCodec.Av1, false)]
    [TestCase(VideoCodec.Av1, true)]
    [TestCase(VideoCodec.H264, false)]
    public async Task SaveAsync_LongRecording_KeepsItsEnd(VideoCodec codec, bool hdr)
    {
        using var buffer = new ReplayBuffer(TimeSpan.FromSeconds(1));
        if (codec == VideoCodec.Av1 && !VideoDevice.CanEncode(VideoCodec.Av1))
            Assert.Ignore("No AV1 encoder.");
        Record(buffer, 0, 200, hdr, codec: codec);

        TimeSpan length = await buffer.SaveAsync(_clips.File($"end-{codec}-{hdr}.mp4"));

        List<int> numbers = ReadNumbers($"end-{codec}-{hdr}.mp4", out ClipInfo info);
        Assert.That(info.IsHdr, Is.EqualTo(hdr));
        Assert.That(numbers, Is.EqualTo(Enumerable.Range(200 - numbers.Count, numbers.Count)));
        Assert.That(numbers, Has.Count.InRange(Rate, Rate * 3 / 2));
        Assert.That(length.TotalSeconds, Is.EqualTo(numbers.Count / (double)Rate).Within(0.001));
    }

    [Test]
    public async Task SaveAsync_TwoRecorders_JoinsThemWithMatchingSound()
    {
        using var buffer = new ReplayBuffer(TimeSpan.FromSeconds(10));

        // The tone starts exactly with the second recorder. The first one leaves its sound incomplete.
        Record(buffer, 0, 60, hasSound: true, soundFrames: 50);
        Record(buffer, 60, 60, hasSound: true, level: 0.5f);
        await buffer.SaveAsync(_clips.File("joined.mp4"));

        Assert.That(ReadNumbers("joined.mp4", out _), Is.EqualTo(Enumerable.Range(0, 120)));
        using var sound = new ClipSoundReader(_clips.File("joined.mp4"));
        var samples = new float[3 * SoundRecorder.SampleRate * SoundRecorder.Channels];
        int count = sound.Read(samples) / SoundRecorder.Channels;
        int onset = Enumerable.Range(0, count).First(i => MathF.Abs(samples[i * 2]) > 0.2f);
        Assert.That(onset, Is.EqualTo(SoundRecorder.SampleRate).Within(SoundRecorder.SampleRate / 100));
        Assert.That(count, Is.EqualTo(2 * SoundRecorder.SampleRate).Within(2500));
    }

    [Test]
    public async Task SaveAsync_OtherFormatMeanwhile_KeepsOnlyTheNewOne()
    {
        using var buffer = new ReplayBuffer(TimeSpan.FromSeconds(10));
        Record(buffer, 0, 60);
        Record(buffer, 60, 40, hdr: true);

        await buffer.SaveAsync(_clips.File("format.mp4"));

        Assert.That(ReadNumbers("format.mp4", out ClipInfo info), Is.EqualTo(Enumerable.Range(60, 40)));
        Assert.That(info.IsHdr, Is.True);
    }

    [Test]
    public async Task SaveAsync_WhileRecording_SavesTheMomentOfTheCall()
    {
        using var buffer = new ReplayBuffer(TimeSpan.FromSeconds(1));
        Task<TimeSpan>? saving = null;
        TimeSpan available = default;

        // By the end, everything that is saved was replaced in the buffer.
        Record(buffer, 0, 250, frameDone: frame =>
        {
            if (frame != 100)
                return;
            available = buffer.Available;
            saving = buffer.SaveAsync(_clips.File("while.mp4"));
        });
        TimeSpan length = await saving!;

        List<int> numbers = ReadNumbers("while.mp4", out _);
        Assert.That(length, Is.EqualTo(available).Within(TimeSpan.FromSeconds(0.1)));
        Assert.That(numbers[^1], Is.InRange(80, 101));
        Assert.That(numbers, Is.EqualTo(Enumerable.Range(numbers[0], numbers.Count)));
    }

    [Test]
    public async Task Dispose_WhileSaving_CompletesTheFile()
    {
        var buffer = new ReplayBuffer(TimeSpan.FromSeconds(10));
        Record(buffer, 0, 120);

        Task<TimeSpan> saving = buffer.SaveAsync(_clips.File("disposed.mp4"));
        buffer.Dispose();
        await saving;

        Assert.That(ReadNumbers("disposed.mp4", out _), Has.Count.EqualTo(120));
        Assert.That(buffer.Size, Is.Zero);
    }

    [Test]
    public void SaveAsync_NothingRecorded_Throws()
    {
        using var buffer = new ReplayBuffer(TimeSpan.FromSeconds(1));

        Assert.That(() => buffer.SaveAsync(_clips.File("empty.mp4")), Throws.InvalidOperationException);
    }

    [Test]
    public void Begin_WhileAnotherRecorderFills_Throws()
    {
        using var buffer = new ReplayBuffer(TimeSpan.FromSeconds(1));
        var settings = new VideoSettings(VideoCodec.Hevc, 64, 64, Rate, false, 1_000_000);
        buffer.Begin(settings, hasSound: false);

        Assert.That(() => buffer.Begin(settings, hasSound: false), Throws.InvalidOperationException);

        buffer.End();
        Assert.That(() => buffer.Begin(settings, hasSound: false), Throws.Nothing);
    }

    [Test]
    public void AddSound_ForALongTime_ReusesItsMemory()
    {
        using var buffer = new ReplayBuffer(TimeSpan.FromSeconds(1));
        var settings = new VideoSettings(VideoCodec.Hevc, 64, 64, Rate, false, 1_000_000);
        var frame = new byte[200_000];
        new byte[] { 0, 0, 0, 1, 19 << 1, 1 }.CopyTo(frame, 0);
        var sound = new short[SamplesPerFrame * SoundRecorder.Channels];
        const long duration = TimeSpan.TicksPerSecond / Rate;

        buffer.Begin(settings, hasSound: true);
        long largest = 0;
        for (int i = 0; i < 6000; i++)
        {
            buffer.AddFrame(i * duration, duration, frame);
            buffer.AddSound(sound);
            largest = Math.Max(largest, buffer.Size);
        }

        // One second needs 12 MB, in chunks of 8 MB of which some are partly used or kept for reuse.
        Assert.That(largest, Is.LessThanOrEqualTo(48 << 20));
        Assert.That(buffer.Available.TotalSeconds, Is.EqualTo(1).Within(0.02));
    }

    private static void Record(
        ReplayBuffer buffer, int first, int count, bool hdr = false, bool hasSound = false, int? soundFrames = null, float level = 0,
        VideoCodec codec = VideoCodec.Hevc, Action<int>? frameDone = null)
    {
        ID3D11Device device = Gpu.Device;
        var settings = new VideoSettings(codec, TestClip.Width, TestClip.Height, Rate, hdr, 10_000_000);
        using var writer = new ReplayWriter(buffer, device, settings, hasSound);
        using var converter = new FrameConverter(device, settings.Width, settings.Height, hdr, hdr ? TestClip.White / ColorMath.ScRgbWhiteNits : 1);
        using ID3D11Texture2D picture = Gpu.CreatePicture(settings.Width, settings.Height);
        using ID3D11ShaderResourceView view = device.CreateShaderResourceView(picture);
        var image = new LinearImage(settings.Width, settings.Height, TestClip.White);
        var samples = new float[SamplesPerFrame * SoundRecorder.Channels];
        for (int i = 0; i < count; i++)
        {
            TestClip.PaintNumber(first + i, image);
            Gpu.Upload(picture, image.Pixels);
            while (!writer.WriteFrame(i, (texture, slice) => converter.Convert(view, texture, slice)))
                Thread.Sleep(1);
            if (hasSound && i < (soundFrames ?? count))
            {
                for (int s = 0; s < samples.Length; s++)
                    samples[s] = level * MathF.Sin((i * SamplesPerFrame + s / SoundRecorder.Channels) * MathF.Tau * 1000 / SoundRecorder.SampleRate + 1.5f);
                writer.WriteSound(samples);
            }

            frameDone?.Invoke(first + i);
        }

        writer.Complete();
    }

    private List<int> ReadNumbers(string name, out ClipInfo info)
    {
        using var reader = new ClipReader(Gpu.Device, _clips.File(name), TestClip.White);
        info = reader.Info;
        var numbers = new List<int>();
        while (TestClip.ReadNumber(reader, out _) is { } number)
            numbers.Add(number);
        return numbers;
    }
}
