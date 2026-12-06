using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// What the MP3 provider claims, what it decodes, and where its frame count comes from.
/// </summary>
/// <remarks>
/// The provider is driven through its own methods rather than through a factory, because the factory
/// needs an <see cref="IAudioEngine"/> and this assembly is the package's, not the feature's: the
/// claim-and-open contract is the same one stage 0's tests exercise with the two built-in providers,
/// and what is specific to MP3 is what these assert.
/// </remarks>
[TestClass]
public sealed class Mp3AudioFormatProviderTests
{
    private static Mp3AudioFormatProvider Provider => Mp3AudioFormatProvider.Shared;

    [TestMethod]
    public async Task ACbrFileDecodesToTheSamplesItsFramesAdd()
    {
        const int frames = 20;
        var (decoder, samples) = await Decode(Mp3.Cbr(frames));

        Assert.AreEqual("MP3", decoder.Codec);
        Assert.AreEqual(44_100, decoder.Format.SampleRate);
        Assert.AreEqual(1, decoder.Format.Channels);
        Assert.AreEqual(frames * Mp3.SamplesPerFrame, samples.Length);

        decoder.Dispose();
    }

    [TestMethod]
    public async Task TheRateAndChannelMatrixIsHonoured()
    {
        // The four combinations a decoder meets at the top of the format: two rates the MPEG-1 tables
        // are defined for, and mono against stereo - which also decides where a Xing tag would sit,
        // because the side information is a different size.
        foreach (int rate in new[] { 44_100, 48_000 })
        {
            foreach (bool stereo in new[] { false, true })
            {
                var (decoder, samples) = await Decode(Mp3.Cbr(5, rate, stereo));

                Assert.AreEqual(rate, decoder.Format.SampleRate, $"{rate} Hz, stereo: {stereo}");
                Assert.AreEqual(stereo ? 2 : 1, decoder.Format.Channels, $"{rate} Hz, stereo: {stereo}");
                Assert.AreEqual(5 * Mp3.SamplesPerFrame * (stereo ? 2 : 1), samples.Length, $"{rate} Hz, stereo: {stereo}");

                decoder.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task AnId3v2TagIsTheClaimAndTheFramesAreFoundBehindIt()
    {
        // An ID3v2 tag can be tens of kilobytes, so the claim window holds the tag and no frame sync
        // at all. Claiming the tag is the only way such a file is ever recognised, and finding the
        // frames behind it is NLayer's job - which this asserts by decoding what is there.
        var file = Mp3.WithId3v2(Mp3.Cbr(4));

        Assert.IsTrue(Provider.CanDecode(file.AsSpan(0, 512), null), "the tag is the claim");

        var (decoder, samples) = await Decode(file);

        Assert.AreEqual(4 * Mp3.SamplesPerFrame, samples.Length);

        decoder.Dispose();
    }

    [TestMethod]
    public void ABareFrameSyncIsClaimedAndAPlausibleLookingStreamIsNot()
    {
        var frame = Mp3.Cbr(1);

        Assert.IsTrue(Provider.CanDecode(frame.AsSpan(0, 4), null), "a legal frame header is the claim");
        Assert.IsFalse(Provider.CanDecode(Mp3.NotMp3(), null));
        Assert.IsFalse(Provider.CanDecode([], null), "an empty header is nobody's format");
        Assert.IsFalse(Provider.CanDecode([0xFF, 0xE0], null), "two bytes are not a frame header");
    }

    [TestMethod]
    public void Mp3AcceptsNoDeclaredOptions()
    {
        // MPEG audio announces itself, so there is nothing for a caller to declare - and that means
        // another provider's options never select this one, whatever the bytes look like.
        var header = Mp3.Cbr(1).AsSpan();

        Assert.IsFalse(Provider.CanDecode(header, new WavOptions()));
        Assert.IsFalse(
            Provider.CanDecode(header, new RawPcmOptions
            {
                SampleRate = 8000,
                Channels = 1,
                Encoding = RawPcmEncoding.Int16,
            }));
    }

    [TestMethod]
    public async Task ADurationFromTheXingHeaderIsTheHeadersCount()
    {
        // A header that tells the truth is exactly the stream's length, because the frame carrying the
        // tag is not audio.
        const int audioFrames = 30;
        var truthful = Mp3.VbrWithXing(audioFrames);

        var (decoder, samples) = await Decode(truthful);

        Assert.AreEqual(audioFrames * Mp3.SamplesPerFrame, samples.Length);
        Assert.AreEqual(
            TimeSpan.FromSeconds((double)(audioFrames * Mp3.SamplesPerFrame) / 44_100),
            decoder.Duration,
            "the declaration is the answer, and nothing was scanned to find it");

        decoder.Dispose();

        // A header that lies is how the test knows whose count was used: the decoder believes it, so a
        // stream of thirty frames declared as twenty decodes as twenty.
        var lying = Mp3.VbrWithXing(audioFrames, declaredFrames: 20);
        var (lyingDecoder, lyingSamples) = await Decode(lying);

        Assert.AreEqual(
            20 * Mp3.SamplesPerFrame,
            lyingSamples.Length,
            "the count came from the header rather than from the frames");

        lyingDecoder.Dispose();
    }

    [TestMethod]
    public async Task AVbrFileStreamedForwardsDecodesWithoutASeek()
    {
        // A forward-only stream is the case streaming exists for: no length to read, no way back, and
        // the frames still decode.
        const int frames = 12;
        var (decoder, samples) = await Decode(Mp3.VbrWithoutXing(frames), forwardOnly: true);

        Assert.IsFalse(decoder.CanSeek);
        Assert.IsNull(decoder.Duration, "a stream with no measurable length reports none");
        Assert.AreEqual(frames * Mp3.SamplesPerFrame, samples.Length);

        decoder.Dispose();
    }

    [TestMethod]
    public void AddMp3AudioRegistersTheProvider()
    {
        var services = new ServiceCollection();
        services.AddMp3Audio();

        using var provider = services.BuildServiceProvider();
        var formats = provider.GetServices<IAudioFormatProvider>().ToArray();

        Assert.AreEqual(1, formats.Length);
        CollectionAssert.AreEqual(
            new[] { "MP3" },
            formats.Select(format => format.Name).ToArray(),
            "the container holds the provider the factory will ask");
    }

    /// <summary>Opens a fixture through the provider and reads every sample it produces.</summary>
    private static async Task<(IAudioStreamDecoder Decoder, float[] Samples)> Decode(byte[] file, bool forwardOnly = false)
    {
        var stream = forwardOnly ? (Stream)new ForwardOnlyMemoryStream(file) : new MemoryStream(file);
        var decoder = await Provider.OpenAsync(stream, ".mp3", null, CancellationToken.None);
        var samples = new List<float>();
        var scratch = new float[4_096];

        while (true)
        {
            int read = decoder.Read(scratch);

            if (read <= 0)
            {
                return (decoder, [.. samples]);
            }

            samples.AddRange(scratch.AsSpan(0, read).ToArray());
        }
    }

    /// <summary>
    /// A stream a provider can only read forwards, for the live-source path.
    /// </summary>
    /// <remarks>
    /// It reports a <see cref="Position"/> as it reads, because that is the shape the factory hands a
    /// provider - <c>PrefixStream</c> answers how far it has got while refusing to seek - and NLayer
    /// reads it on every fill. Seeking still throws.
    /// </remarks>
    private sealed class ForwardOnlyMemoryStream(byte[] data) : MemoryStream(data, writable: false)
    {
        private long _delivered;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException("The stream cannot seek.");

        public override long Position
        {
            get => _delivered;
            set => throw new NotSupportedException("The stream cannot seek.");
        }

        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);
            _delivered += read;

            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            _delivered += read;

            return read;
        }

        public override long Seek(long offset, SeekOrigin loc) =>
            throw new NotSupportedException("The stream cannot seek.");
    }
}
