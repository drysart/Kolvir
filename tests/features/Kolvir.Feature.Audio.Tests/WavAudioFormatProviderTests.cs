namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// What the WAV provider accepts, what it converts on the way in, and what it refuses.
/// </summary>
/// <remarks>
/// The conversion to float is the contract the graph relies on: it renders in planar float at the
/// context's own rate, so a reader that handed back an integer format would put the conversion in
/// every node instead of in one place. The refusals matter for the opposite reason - "no audio
/// device" must not become "no idea whether this file was any good".
/// </remarks>
[TestClass]
public sealed class WavAudioFormatProviderTests
{
    private AudioEngine _engine = null!;

    [TestInitialize]
    public void Setup() => _engine = new AudioEngine(platform: null);

    [TestCleanup]
    public void Cleanup() => _engine.Dispose();

    [TestMethod]
    public async Task PcmSixteenKeepsItsSamplesAndItsLength()
    {
        // Full scale maps to one rather than to the integer, so a clip's samples are in the same units
        // as everything the graph renders - which is the whole reason the reader converts at all.
        short[] samples = [0, 1000, -1000, 32767, -32768, 5];
        using var clip = await _engine.OpenAsync(new MemoryStream(Wav.Pcm(samples)));
        var decoded = Wav.All(clip);

        Assert.AreEqual(8000, clip.SampleRate);
        Assert.AreEqual(1, clip.Channels);
        Assert.AreEqual(samples.Length, decoded.Length);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.AreEqual(samples[i] / 32768f, decoded[i], 1e-7, $"sample {i}");
        }
    }

    [TestMethod]
    public async Task DurationIsFramesOverRate()
    {
        // 800 frames at 8000 Hz is a tenth of a second, counted as frames rather than as samples so a
        // stereo file is not twice as long as the same sound in mono.
        using var clip = await _engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[1600], sampleRate: 8000, channels: 2)));

        Assert.AreEqual(TimeSpan.FromMilliseconds(100), clip.Duration);
    }

    [TestMethod]
    public async Task EightBitSamplesAreUnsignedAndAreWidened()
    {
        // 8-bit WAV is unsigned with 128 as silence; the two ends of the range have to land on the two
        // ends of the float range, not in the middle of it.
        var file = WithData([128, 255, 0, 129], bitsPerSample: 8);
        using var clip = await _engine.OpenAsync(new MemoryStream(file));
        var samples = Wav.All(clip);

        Assert.AreEqual(0f, samples[0], 1e-7, "128 is silence");
        Assert.AreEqual(127 / 128f, samples[1], 1e-7, "255 is just under full scale");
        Assert.AreEqual(-1f, samples[2], 1e-7, "0 is the bottom of the range");
        Assert.AreEqual(1 / 128f, samples[3], 1e-7);
    }

    [TestMethod]
    public async Task TwentyFourBitSamplesKeepTheirSign()
    {
        // -1 in 24-bit is FF FF FF: converting it as if it were unsigned is the classic way to turn a
        // quiet sample into the loudest one in the file. The second sample is zero, and the third is
        // 0x010000 - a small positive value whose top byte has a zero sign bit.
        var file = WithData([0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01], bitsPerSample: 24);
        using var clip = await _engine.OpenAsync(new MemoryStream(file));
        var samples = Wav.All(clip);

        Assert.IsTrue(samples[0] < 0, "a negative 24-bit sample stays negative");
        Assert.AreEqual(-1f / 8388608f, samples[0], 1e-12);
        Assert.AreEqual(0f, samples[1], 1e-7);
        Assert.AreEqual(65536 / 8388608f, samples[2], 1e-7, "the top byte is the one that carries the value");
    }

    [TestMethod]
    public async Task FloatSamplesPassThroughAndOnlyANonFiniteOneBecomesSilence()
    {
        // A float file is already in the graph's format, so it is not clamped on the way in: how loud
        // a sample is allowed to be is the sink's business, and clamping here would quietly rewrite a
        // clip a caller deliberately made hotter than full scale.
        var file = WithFloat([1.5f, -1.5f, 0.5f, float.NaN]);
        using var clip = await _engine.OpenAsync(new MemoryStream(file));
        var samples = Wav.All(clip);

        Assert.AreEqual(1.5f, samples[0], 1e-7);
        Assert.AreEqual(-1.5f, samples[1], 1e-7);
        Assert.AreEqual(0.5f, samples[2], 1e-7);
        Assert.AreEqual(0f, samples[3], 1e-7, "a NaN sample is silence, not a click");
    }

    [TestMethod]
    public async Task TheExtensibleFormIsReadThroughItsSubFormat()
    {
        using var clip = await _engine.OpenAsync(new MemoryStream(Wav.Extensible([100, -100])));
        var samples = Wav.All(clip);

        Assert.AreEqual(100 / 32768f, samples[0], 1e-7);
        Assert.AreEqual(-100 / 32768f, samples[1], 1e-7);
    }

    [TestMethod]
    public async Task AnOddSizedChunkBeforeTheAudioIsSteppedOver()
    {
        using var clip = await _engine.OpenAsync(new MemoryStream(Wav.OddSizedChunkBeforeData([7, 8])));
        var samples = Wav.All(clip);

        Assert.AreEqual(2, samples.Length);
        Assert.AreEqual(7 / 32768f, samples[0], 1e-7);
    }

    [TestMethod]
    public async Task ACompressedFormatIsRefused()
    {
        // 0x55 is MP3 inside a WAV container, which is exactly the sort of file a caller will hand a
        // "WAV reader" and expect to work. The reader's own refusal is the inner exception: the open
        // reports one type and still says which parser made the call.
        var error = await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => _engine.OpenAsync(new MemoryStream(Wav.WithFormatTag(0x55))).AsTask());

        Assert.AreEqual("WAV", error.ProviderName);
        Assert.IsInstanceOfType<NotSupportedException>(error.InnerException);
    }

    [TestMethod]
    public async Task SomethingThatIsNotRiffIsRefused()
    {
        // Nobody claims the bytes at all, so there is no provider to name - which is the different
        // bug report from "the WAV decoder refused this file".
        var error = await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => _engine.OpenAsync(new MemoryStream(Wav.NotRiff())).AsTask());

        Assert.AreEqual(string.Empty, error.ProviderName);
    }

    [TestMethod]
    public async Task AFileWithNoFormatChunkIsRefused()
    {
        var error = await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => _engine.OpenAsync(new MemoryStream(Wav.DataBeforeFormat())).AsTask());

        Assert.AreEqual("WAV", error.ProviderName);
        Assert.IsInstanceOfType<InvalidDataException>(error.InnerException);
    }

    [TestMethod]
    public async Task ATailThatIsNotAWholeFrameIsDropped()
    {
        // One and a half frames: the half frame is not a sample and must not become a click.
        var file = WithData([0, 0, 0, 0, 0x7F], bitsPerSample: 16);
        using var clip = await _engine.OpenAsync(new MemoryStream(file));

        Assert.AreEqual(2, Wav.All(clip).Length);
    }

    /// <summary>A mono file whose data chunk is written as raw bytes, for widths a <c>short</c> cannot express.</summary>
    private static byte[] WithData(byte[] data, int bitsPerSample) => Wav.FromRaw(data, bitsPerSample);

    private static byte[] WithFloat(float[] samples)
    {
        var bytes = new byte[samples.Length * 4];

        for (int i = 0; i < samples.Length; i++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 4, 4), samples[i]);
        }

        return Wav.FromRaw(bytes, bitsPerSample: 32, formatTag: 3);
    }

    [TestMethod]
    public async Task AListInfoChunkBecomesTheClipsTags()
    {
        // A WAV states its fields in a LIST/INFO chunk in front of the audio, which is the only place
        // it does - and the clip carries them the same way an MP3 clip carries its own.
        var file = Wav.PcmWithInfo(
            new short[8],
            sampleRate: 8000,
            ("INAM", "A Title"),
            ("IART", "An Artist"),
            ("IPRD", "An Album"),
            ("ICMT", "A comment"),
            ("ICRD", "2004-05-01"),
            ("IGNR", "Jazz"),
            ("ITRK", "4/9"),
            ("IMUS", "A Composer"));

        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await engine.OpenAsync(new MemoryStream(file));

        Assert.AreEqual("A Title", clip.Tags.Title);
        Assert.AreEqual("An Artist", clip.Tags.Artist);
        Assert.AreEqual("An Album", clip.Tags.Album);
        Assert.AreEqual("A comment", clip.Tags.Comment);
        Assert.AreEqual(2004, clip.Tags.Year);
        Assert.AreEqual("Jazz", clip.Tags.Genre);
        Assert.AreEqual(4, clip.Tags.TrackNumber);
        Assert.AreEqual("A Composer", clip.Tags.Composer);
        Assert.AreEqual(8, Wav.All(clip).Length, "the audio is still where it was");
    }

    [TestMethod]
    public async Task AFileWithNoInfoChunkHasNoTags()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[8])));

        Assert.IsNull(clip.Tags.Title);
        Assert.IsNull(clip.Tags.Artwork);
    }
}
