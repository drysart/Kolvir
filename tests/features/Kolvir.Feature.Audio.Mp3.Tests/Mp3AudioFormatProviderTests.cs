using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// What the MP3 provider claims, what it decodes, and where its frame count comes from.
/// </summary>
/// <remarks>
/// The provider is driven through its own methods rather than through a factory, because the factory
/// needs an <see cref="IAudioEngine"/> and this assembly is the package's, not the feature's: the
/// claim-and-create contract is the same one stage 0's tests exercise with the two built-in
/// providers, and what is specific to MP3 is what these assert.
/// </remarks>
[TestClass]
public sealed class Mp3AudioFormatProviderTests
{
    private static Mp3AudioFormatProvider Provider => Mp3AudioFormatProvider.Shared;

    [TestMethod]
    public void ACbrFileDecodesToTheSamplesItsFramesAdd()
    {
        const int frames = 20;
        var data = Decode(Mp3.Cbr(frames));

        Assert.AreEqual("MP3", data.Codec);
        Assert.AreEqual(44_100, data.Format.SampleRate);
        Assert.AreEqual(1, data.Format.Channels);
        Assert.AreEqual(frames * Mp3.SamplesPerFrame, data.Buffer.Length);
        Assert.AreEqual(
            TimeSpan.FromSeconds((double)(frames * Mp3.SamplesPerFrame) / 44_100),
            data.Duration,
            "the duration is the frame count over the rate, exactly");
    }

    [TestMethod]
    public void TheRateAndChannelMatrixIsHonoured()
    {
        // The four combinations a decoder meets at the top of the format: two rates the MPEG-1 tables
        // are defined for, and mono against stereo - which also decides where a Xing tag would sit,
        // because the side information is a different size.
        foreach (int rate in new[] { 44_100, 48_000 })
        {
            foreach (bool stereo in new[] { false, true })
            {
                var data = Decode(Mp3.Cbr(5, rate, stereo));

                Assert.AreEqual(rate, data.Format.SampleRate, $"{rate} Hz, stereo: {stereo}");
                Assert.AreEqual(stereo ? 2 : 1, data.Format.Channels, $"{rate} Hz, stereo: {stereo}");
                Assert.AreEqual(5 * Mp3.SamplesPerFrame, data.Buffer.Length, $"{rate} Hz, stereo: {stereo}");
            }
        }
    }

    [TestMethod]
    public void AnId3v2TagIsTheClaimAndTheFramesAreFoundBehindIt()
    {
        // An ID3v2 tag can be tens of kilobytes, so the claim window holds the tag and no frame sync
        // at all. Claiming the tag is the only way such a file is ever recognised, and finding the
        // frames behind it is NLayer's job - which this asserts by decoding what is there.
        var file = Mp3.WithId3v2(Mp3.Cbr(4));

        Assert.IsTrue(Provider.CanDecode(file.AsSpan(0, 512), null), "the tag is the claim");

        var data = Decode(file);

        Assert.AreEqual(4 * Mp3.SamplesPerFrame, data.Buffer.Length);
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
    public void ADurationFromTheXingHeaderIsTheHeadersCount()
    {
        // A header that tells the truth is exactly the stream's length, because the frame carrying the
        // tag is not audio.
        const int audioFrames = 30;
        var truthful = Mp3.VbrWithXing(audioFrames);

        Assert.AreEqual(audioFrames * Mp3.SamplesPerFrame, Decode(truthful).Buffer.Length);

        // A header that lies is how the test knows whose count was used: the decoder believes it, so a
        // stream of thirty frames declared as twenty decodes as twenty.
        var lying = Mp3.VbrWithXing(audioFrames, declaredFrames: 20);

        Assert.AreEqual(
            20 * Mp3.SamplesPerFrame,
            Decode(lying).Buffer.Length,
            "the count came from the header rather than from the frames");
    }

    [TestMethod]
    public void AVbrFileWithoutXingDecodesToItsFrames()
    {
        // No header to declare a count, so the frames are the count - with the scan and without it,
        // because turning the scan off changes what the load costs and not what it produces.
        const int frames = 25;
        var file = Mp3.VbrWithoutXing(frames);

        var scanned = Decode(file);
        var unscanned = Decode(file, new AudioLoadOptions { ScanForDuration = false });

        Assert.AreEqual(frames * Mp3.SamplesPerFrame, scanned.Buffer.Length);
        Assert.AreEqual(scanned.Buffer.Length, unscanned.Buffer.Length);
        Assert.AreEqual(scanned.Duration, unscanned.Duration);
        Assert.AreEqual(
            TimeSpan.FromSeconds((double)(frames * Mp3.SamplesPerFrame) / 44_100),
            scanned.Duration);
    }

    [TestMethod]
    public void AVbrFileStreamedForwardsDecodesWithoutASeek()
    {
        // The provider's other path: with no length to read, the frames are accumulated. A decoder
        // that asked a forward-only stream for its length would throw instead of decoding.
        const int frames = 12;
        var file = Mp3.VbrWithoutXing(frames);

        var data = Provider.Create(new ForwardOnlyMemoryStream(file), null, null);

        Assert.AreEqual(frames * Mp3.SamplesPerFrame, data.Buffer.Length);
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

    /// <summary>Decodes a fixture through the provider, with the options the caller declared.</summary>
    private static AudioClipData Decode(byte[] file, IAudioFormatOptions? options = null) =>
        Provider.Create(new MemoryStream(file), null, options);

    /// <summary>
    /// A stream a provider can only read forwards, for the accumulate path.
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
