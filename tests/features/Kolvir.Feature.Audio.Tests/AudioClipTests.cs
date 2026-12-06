namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// What a clip is now that every clip streams: its format, its nullable duration, its codec and tags,
/// the samples its decoder produces, and the voice that plays it.
/// </summary>
/// <remarks>
/// The samples are read through the clip's own decoder, which is the only place they exist now that
/// there is no decoded buffer. Nothing here starts a feeder thread: a manual engine builds its
/// streamed source with feeding off.
/// </remarks>
[TestClass]
public sealed class AudioClipTests
{
    [TestMethod]
    public async Task TheGoldenFileDecodesToExactlyItsSamples()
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

        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm(pcm)));
        var samples = Wav.All(clip);

        Assert.AreEqual(count, samples.Length);

        for (int i = 0; i < count; i++)
        {
            Assert.AreEqual(pcm[i] / 32768f, samples[i], 0f, $"sample {i}");
        }
    }

    [TestMethod]
    public async Task FormatDurationAndCodecDescribeTheClip()
    {
        using var engine = new AudioEngine(platform: null);
        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[1600], sampleRate: 8000, channels: 2)));

        Assert.AreEqual(new AudioFormat(8000, 2), clip.Format);
        Assert.AreEqual(8000, clip.SampleRate, "the rate is kept as a forward to the format");
        Assert.AreEqual(2, clip.Channels);
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), clip.Duration);
        Assert.AreEqual("WAV", clip.Codec);
        Assert.AreSame(AudioTags.Empty, clip.Tags, "tags are never null, and a WAV with no LIST chunk has none");
        Assert.IsTrue(clip.CanSeek, "a WAV stream can be repositioned");
    }

    [TestMethod]
    public async Task ADisposedClipCannotMakeAVoice()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm([1, 2, 3, 4])));

        clip.Dispose();
        clip.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => clip.Start(), "a disposed clip cannot make a voice");
    }

    [TestMethod]
    public async Task StoppedIsReportedWithoutAFinishedNotification()
    {
        // The rule the port kept: a stop raises nothing, because the caller who stopped already
        // knows. The reason is still readable afterwards, which is what lets a UI say why the sound
        // ended without a handler that fires for a non-event.
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        voice.Stop();

        Assert.AreEqual(0, finished, "a stop is not a notification");
        Assert.AreEqual(PlaybackEndReason.Stopped, voice.EndReason);

        voice.Dispose();
        Assert.AreEqual(PlaybackEndReason.Stopped, voice.EndReason, "a disposed voice reads as stopped");
    }

    [TestMethod]
    public async Task EndReasonIsNullUntilTheVoiceEnds()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        using var voice = clip.Start();

        Assert.IsNull(voice.EndReason, "nothing has happened to the voice yet");
        Assert.IsNull(voice.Failure, "and nothing has failed");
    }

    [TestMethod]
    public async Task AVoiceReportsWhetherItsClipCanBeSeeked()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[8], sampleRate: 8000)));

        using var voice = clip.Start();

        Assert.IsTrue(voice.CanSeek);
        Assert.AreEqual(clip.Duration, voice.Duration);
    }
}
