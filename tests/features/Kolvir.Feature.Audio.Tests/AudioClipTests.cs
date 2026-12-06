namespace Kolvir.Feature.Audio.Tests;

using Kolvir.Undo;

/// <summary>
/// What a clip is now that it is a resource: its format, its nullable duration, its codec and tags,
/// the samples it owns, and the two things a voice gained - a seek and a reason it ended.
/// </summary>
/// <remarks>
/// Every rendering assertion steps the graph by hand through a manual engine, so nothing here depends
/// on how fast the runner is; the clock a voice reads is the test's own.
/// </remarks>
[TestClass]
public sealed class AudioClipTests
{
    private const int Rate = 48_000;

    private TestApplicationBackend _backend = null!;
    private Application _application = null!;
    private TestClock _clock = null!;

    [TestInitialize]
    public void Setup()
    {
        _clock = new TestClock();
        UndoClock.Current = _clock;
        _backend = new TestApplicationBackend();
        _application = new Application(_backend);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _application.Dispose();
        UndoClock.Current = TimeProvider.System;
    }

    [TestMethod]
    public void TheGoldenFileDecodesToExactlyItsSamples()
    {
        // The samples this file was built from, asserted one by one: a decode that drifted - by a
        // scale factor, by a sign, by a dropped frame - fails here rather than in a mixer.
        using var engine = new AudioEngine(platform: null);

        const int count = 200;
        var pcm = new short[count];

        for (int i = 0; i < count; i++)
        {
            pcm[i] = (short)(((i * 137) % 4000) - 2000);
        }

        var clip = engine.Load(new MemoryStream(Wav.Pcm(pcm, sampleRate: 8000, channels: 1)));

        Assert.AreEqual(count, clip.Frames);

        for (int i = 0; i < count; i++)
        {
            Assert.AreEqual(pcm[i] / 32768f, Wav.SampleAt(clip, i), 0f, $"sample {i}");
        }
    }

    [TestMethod]
    public void FormatDurationAndCodecDescribeTheClip()
    {
        using var engine = new AudioEngine(platform: null);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[1600], sampleRate: 8000, channels: 2)));

        Assert.AreEqual(new AudioFormat(8000, 2), clip.Format);
        Assert.AreEqual(8000, clip.SampleRate, "the rate is kept as a forward to the format");
        Assert.AreEqual(2, clip.Channels);
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), clip.Duration);
        Assert.AreEqual("WAV", clip.Codec);
        Assert.AreSame(AudioTags.Empty, clip.Tags, "tags are never null, and a WAV with no LIST chunk has none");
        Assert.IsTrue(clip.CanSeek, "a decoded clip is a random-access array");
        Assert.IsFalse(clip.IsStreamed);
    }

    [TestMethod]
    public void AClipDisposesItsBufferAndNotTheCallersStream()
    {
        using var engine = new AudioEngine(platform: null);

        var file = Wav.Pcm([1, 2, 3, 4]);
        using var stream = new MemoryStream(file);

        var clip = engine.Load(stream);
        var buffer = clip.Buffer!;

        clip.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => buffer.GetChannelData(0));

        clip.Dispose();

        Assert.AreEqual(file.Length, (int)stream.Length, "the caller's stream is untouched by the clip");
        Assert.ThrowsExactly<ObjectDisposedException>(() => clip.Start(), "a disposed clip cannot make a voice");
    }

    [TestMethod]
    public void SeekToHalfASecondRendersTheSamplesFromHalfASecond()
    {
        // The seek is a fade and a restart, so the new material is exact once the fade has arrived.
        // What it must be is the buffer's own samples from the offset, in order, with nothing
        // interpolated or dropped - which is what a decoded clip can promise and a stream cannot.
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = Rate;

        using var engine = new AudioEngine(platform, manual: true);

        var pcm = new short[Rate];

        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (short)(i % 30_000);
        }

        var clip = engine.Load(new MemoryStream(Wav.Pcm(pcm, sampleRate: Rate, channels: 1)));
        using var voice = clip.Start();

        var context = engine.GetContext();
        var sink = platform.Sinks[0];

        TestGraph.Pump(context, 1);

        int seekFrame = sink.BlockCount * AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum;

        voice.Seek(TimeSpan.FromMilliseconds(500));
        TestGraph.Pump(context, 4);

        var samples = sink.Channel(0);
        int offset = Rate / 2;
        int fadeFrames = (int)(0.005 * Rate);

        Assert.AreEqual(0f, samples[seekFrame], 0f, "the restart begins at silence, so the jump is a fade");

        for (int frame = seekFrame + fadeFrames + 1; frame < seekFrame + 700; frame++)
        {
            int expected = offset + (frame - seekFrame);

            Assert.AreEqual(pcm[expected] / 32768f, samples[frame], 0f, $"frame {frame} is buffer frame {expected}");
        }
    }

    [TestMethod]
    public void SeekingAPausedVoiceMovesWhereResumeStarts()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        var voice = clip.Start();

        _clock.Advance(40);
        voice.Pause();
        voice.Seek(TimeSpan.FromMilliseconds(90));

        Assert.AreEqual(TimeSpan.FromMilliseconds(90), voice.Position, "a paused voice moves rather than restarts");

        voice.Resume();
        _clock.Advance(10);

        Assert.AreEqual(TimeSpan.FromMilliseconds(100), voice.Position, "and resumes from there");
    }

    [TestMethod]
    public void SeekClampsToTheClipRatherThanPastIt()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        using var voice = clip.Start();

        voice.Seek(TimeSpan.FromSeconds(5));
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), voice.Position, "the end of the clip is as far as it goes");

        voice.Seek(TimeSpan.FromSeconds(-5));
        Assert.AreEqual(TimeSpan.Zero, voice.Position, "and the beginning is as far back");
    }

    [TestMethod]
    public void EndReasonIsNullUntilTheVoiceEnds()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        using var voice = clip.Start();

        Assert.IsNull(voice.EndReason, "nothing has happened to the voice yet");
        Assert.IsNull(voice.Failure, "and nothing has failed");
    }

    [TestMethod]
    public void EndReasonIsCompletedOnAFinishedVoice()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        _clock.Advance(120);
        TestGraph.PumpFor(engine.GetContext(), TimeSpan.FromMilliseconds(120));
        _backend.Drain();

        Assert.IsTrue(voice.IsFinished);
        Assert.AreEqual(1, finished);
        Assert.AreEqual(PlaybackEndReason.Completed, voice.EndReason);
        Assert.IsNull(voice.Failure);
    }

    [TestMethod]
    public void StoppedIsReportedWithoutAFinishedNotification()
    {
        // The rule the port kept: a stop raises nothing, because the caller who stopped already
        // knows. The reason is still readable afterwards, which is what lets a UI say why the sound
        // ended without a handler that fires for a non-event.
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        voice.Stop();
        _clock.Advance(200);
        TestGraph.PumpFor(engine.GetContext(), TimeSpan.FromMilliseconds(200));
        _backend.Drain();

        Assert.AreEqual(0, finished, "a stop is not a notification");
        Assert.AreEqual(PlaybackEndReason.Stopped, voice.EndReason);

        voice.Dispose();
        Assert.AreEqual(PlaybackEndReason.Stopped, voice.EndReason, "a disposed voice reads as stopped");
    }

    [TestMethod]
    public void AVoiceReportsWhetherItsClipCanBeSeeked()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[8], sampleRate: 8000)));

        using var voice = clip.Start();

        Assert.IsTrue(voice.CanSeek);
        Assert.AreEqual(clip.Duration, voice.Duration);
    }
}
