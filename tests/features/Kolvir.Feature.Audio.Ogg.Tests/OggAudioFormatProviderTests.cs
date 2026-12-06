using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Ogg.Tests;

/// <summary>
/// What the Ogg provider claims, what it decodes, and that the tone it decodes is the tone that went
/// in.
/// </summary>
/// <remarks>
/// <para>
/// The fixtures are encoded rather than committed, and the encoder is a separate package from the
/// decoder: a tone that NVorbis decodes back into the 440 Hz bin is one implementation of the
/// specification reading bytes another wrote, which is what makes the assertion mean anything.
/// </para>
/// <para>
/// The provider is driven through its own methods, as the other format packages' suites are: the
/// claim-and-create contract belongs to the seam's own tests, and what is specific to Vorbis is here.
/// </para>
/// </remarks>
[TestClass]
public sealed class OggAudioFormatProviderTests
{
    private static OggAudioFormatProvider Provider => OggAudioFormatProvider.Shared;

    [TestMethod]
    public void TheCapturePatternIsTheClaimAndAnotherContainerIsNot()
    {
        var file = Ogg.Tone(0.2);

        Assert.IsTrue(Provider.CanDecode(file.AsSpan(0, 512), null), "the capture pattern is the claim");
        Assert.IsFalse(Provider.CanDecode("Ogg"u8, null), "three bytes are not the marker");
        Assert.IsFalse(Provider.CanDecode([], null), "an empty header is nobody's format");
        Assert.IsFalse(Provider.CanDecode("fLaC"u8, null), "a FLAC is not this format's");
    }

    [TestMethod]
    public void OggAcceptsNoDeclaredOptions()
    {
        var header = Ogg.Tone(0.2).AsSpan();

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
    public void AToneLandsInTheBinItsFrequencyNames()
    {
        // The check a silent fixture cannot make, and here it is made through a real entropy decoder:
        // the samples came out of residue bands, so a wrong codebook, floor or mapping moves the
        // energy or loses it.
        var data = Provider.Create(new MemoryStream(Ogg.Tone(1.0)), null, null);
        var samples = data.Buffer.GetChannelData(0);
        int count = data.Buffer.Length;

        Assert.AreEqual("Ogg Vorbis", data.Codec);
        Assert.AreEqual(Ogg.SampleRate, data.Format.SampleRate);
        Assert.AreEqual(1, data.Format.Channels);
        Assert.IsTrue(count > Ogg.SampleRate * 0.9, $"about a second of audio arrived ({count} frames)");

        double resolution = (double)Ogg.SampleRate / count;
        int toneBin = (int)Math.Round(Ogg.ToneHz / resolution);
        int neighbourBin = (int)Math.Round(500 / resolution);

        double tone = Magnitude(samples, count, toneBin);
        double neighbour = Magnitude(samples, count, neighbourBin);

        int peak = 1;
        double best = 0;

        for (int bin = 1; bin < count / 2; bin++)
        {
            double value = Magnitude(samples, count, bin);

            if (value > best)
            {
                best = value;
                peak = bin;
            }
        }

        Assert.AreEqual(toneBin, peak, $"the peak is bin {toneBin}, which is {Ogg.ToneHz} Hz");
        Assert.IsTrue(
            tone > 10 * neighbour,
            $"the {Ogg.ToneHz} Hz bin holds {tone:F5} against {neighbour:F5} at 500 Hz");
    }

    [TestMethod]
    public void TheRateAndChannelMatrixIsHonoured()
    {
        foreach (int channels in new[] { 1, 2 })
        {
            var data = Provider.Create(new MemoryStream(Ogg.Tone(0.3, channels)), null, null);

            Assert.AreEqual(channels, data.Format.Channels, $"{channels} channel(s)");
            Assert.AreEqual(Ogg.SampleRate, data.Format.SampleRate, $"{channels} channel(s)");
        }
    }

    [TestMethod]
    public void AStreamedFileDecodesToTheSameSamplesAsALoadedOne()
    {
        var file = Ogg.Tone(0.5);
        var loaded = Provider.Create(new MemoryStream(file), null, null);

        var decoder = Provider.OpenAsync(new MemoryStream(file), null, null, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        using (decoder)
        {
            Assert.AreEqual(loaded.Format, decoder.Format);
            Assert.AreEqual(loaded.Duration, decoder.Duration, "the length is the container's, both ways");
            Assert.IsTrue(decoder.CanSeek, "a seekable source can be jumped in by a Vorbis decoder");

            var streamed = new List<float>();
            var buffer = new float[1_001];

            while (true)
            {
                int read = decoder.Read(buffer);

                if (read <= 0)
                {
                    break;
                }

                streamed.AddRange(buffer.AsSpan(0, read).ToArray());
            }

            var expected = loaded.Buffer.GetChannelData(0);

            Assert.AreEqual(expected.Length, streamed.Count);

            for (int at = 0; at < expected.Length; at++)
            {
                Assert.AreEqual(expected[at], streamed[at], 1e-6f, $"sample {at}");
            }
        }
    }

    [TestMethod]
    public void AStreamedSeekLandsWhereItWasSent()
    {
        // Vorbis carries a granule position on every page, so a jump does not need a pass over what
        // came before. The FLAC package cannot do this, and the difference is the formats'.
        var file = Ogg.Tone(1.0);
        var loaded = Provider.Create(new MemoryStream(file), null, null);

        var decoder = Provider.OpenAsync(new MemoryStream(file), null, null, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        using (decoder)
        {
            var skip = new float[1_024];

            decoder.Read(skip);
            decoder.Seek(TimeSpan.FromMilliseconds(500));

            var after = new float[4_410];
            int read = decoder.Read(after);

            Assert.IsTrue(read > 4_000, $"half a second of audio follows the seek ({read} floats)");

            // Where it landed is asserted exactly rather than by phase: the samples after the seek are
            // compared against the loaded clip's own samples, and the offset that matches must be
            // within one Vorbis block of half a second. A jump to the wrong page does not match at
            // any offset in that window, and a jump to a block boundary does - which is what a block
            // codec can promise.
            int half = Ogg.SampleRate / 2;
            int window = 2_048;
            int found = -1;

            for (int candidate = Math.Max(0, half - window); candidate <= half + window; candidate++)
            {
                if (Matches(loaded.Buffer.GetChannelData(0), candidate, after, 64))
                {
                    found = candidate;
                    break;
                }
            }

            Assert.IsTrue(
                found >= 0,
                $"the samples after the seek match the clip at some offset within a block of frame {half}");
        }
    }

    [TestMethod]
    public void AForwardOnlyStreamLoadsWholeEvenThoughItsLengthIsUnknown()
    {
        // A forward-only source cannot be walked to its last page, so there is no declared length. The
        // load still has to work: the audio is accumulated to its end, which is the same rule the
        // seam states for a stream whose header says nothing.
        var file = Ogg.Tone(0.4);

        var data = Provider.Create(new ForwardOnlyStream(file), null, null);

        Assert.IsTrue(
            data.Buffer.Length > Ogg.SampleRate * 0.3,
            $"most of the audio arrived ({data.Buffer.Length} frames of about {Ogg.SampleRate * 0.4})");

        // The duration of a load is the decoded frame count over the rate, so it is exact whatever the
        // container could not say: the samples are in hand, and nothing is left to guess.
        Assert.AreEqual(
            TimeSpan.FromSeconds((double)data.Buffer.Length / Ogg.SampleRate),
            data.Duration);
    }

    /// <summary>Whether <paramref name="window"/> samples of <paramref name="haystack"/> at an offset match.</summary>
    private static bool Matches(ReadOnlySpan<float> haystack, int offset, ReadOnlySpan<float> window, int count)
    {
        if (offset + count > haystack.Length || count > window.Length)
        {
            return false;
        }

        for (int at = 0; at < count; at++)
        {
            if (Math.Abs(haystack[offset + at] - window[at]) > 1e-6f)
            {
                return false;
            }
        }

        return true;
    }

    [TestMethod]
    public void AForwardOnlyStreamStreamsButReportsThatItCannotSeek()
    {
        var file = Ogg.Tone(0.3);

        var decoder = Provider.OpenAsync(new ForwardOnlyStream(file), null, null, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        using (decoder)
        {
            Assert.IsFalse(decoder.CanSeek, "a jump needs a source to jump in");

            var buffer = new float[1_024];

            Assert.IsTrue(decoder.Read(buffer) > 0, "a forward-only stream still streams");

            Assert.ThrowsExactly<NotSupportedException>(
                () => decoder.Seek(TimeSpan.FromMilliseconds(100)),
                "a seek it cannot perform throws rather than lying");
        }
    }

    [TestMethod]
    public void AnOggContainerHoldingNothingVorbisFailsAsAFormatError()
    {
        // The claim is the container, so this is the case that claim lets through: it must be an
        // AudioFormatException naming this provider rather than an index error from the decoder.
        var file = Ogg.ForeignOgg("OpusHead"u8.ToArray());

        Assert.IsTrue(Provider.CanDecode(file.AsSpan(0, Math.Min(512, file.Length)), null), "it is an Ogg page");

        var error = Assert.ThrowsExactly<AudioFormatException>(
            () => Provider.Create(new MemoryStream(file), null, null));

        StringAssert.Contains(error.Message, "Ogg Vorbis");
    }

    [TestMethod]
    public void EveryTruncationIsAFormatErrorAndNeverAnIndexCrash()
    {
        var file = Ogg.Tone(0.3);

        for (int length = 4; length < file.Length; length += 97)
        {
            var prefix = file.AsSpan(0, length).ToArray();

            try
            {
                Provider.Create(new MemoryStream(prefix), null, null);
            }
            catch (AudioFormatException)
            {
                // The expected outcome at nearly every length.
            }
            catch (Exception ex)
            {
                Assert.Fail($"a {length}-byte prefix threw {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    [TestMethod]
    public void TheCommentsBecomeTagsAndTheArtworkRoundTrips()
    {
        var image = Ogg.TinyPng();
        var tags = new[]
        {
            new KeyValuePair<string, string>("TITLE", "A Four Forty Tone"),
            new KeyValuePair<string, string>("ARTIST", "Kolvir"),
            new KeyValuePair<string, string>("ALBUM", "Test Signals"),
            new KeyValuePair<string, string>("TRACKNUMBER", "4/12"),
            new KeyValuePair<string, string>("DATE", "1997-03-04"),
            new KeyValuePair<string, string>("GENRE", "Electronic"),
            new KeyValuePair<string, string>("METADATA_BLOCK_PICTURE", Ogg.PictureTag(image)),
        };

        var data = Provider.Create(new MemoryStream(Ogg.Tone(0.2, tags: tags)), null, null);
        var read = data.Tags;

        Assert.AreEqual("A Four Forty Tone", read.Title);
        Assert.AreEqual("Kolvir", read.Artist);
        Assert.AreEqual("Test Signals", read.Album);
        Assert.AreEqual(4, read.TrackNumber, "the count before the slash is the track");
        Assert.AreEqual(1997, read.Year, "the year is the first four digits of the date");
        Assert.AreEqual("Electronic", read.Genre);

        Assert.IsNotNull(read.Artwork);
        Assert.AreEqual("image/png", read.Artwork.MimeType);
        Assert.AreEqual(3, read.Artwork.PictureType, "the picture type came out of the block");
        CollectionAssert.AreEqual(image, read.Artwork.Data.ToArray(), "the bytes came back unchanged");
    }

    [TestMethod]
    public void AddOggAudioRegistersTheProvider()
    {
        var services = new ServiceCollection();
        services.AddOggAudio();

        using var provider = services.BuildServiceProvider();
        var formats = provider.GetServices<IAudioFormatProvider>().ToArray();

        Assert.AreEqual(1, formats.Length);
        CollectionAssert.AreEqual(
            new[] { "Ogg Vorbis" },
            formats.Select(format => format.Name).ToArray(),
            "the container holds the provider the factory will ask");
    }

    /// <summary>The magnitude of one DFT bin of a signal.</summary>
    private static double Magnitude(ReadOnlySpan<float> samples, int count, int bin)
    {
        double real = 0;
        double imaginary = 0;

        for (int at = 0; at < count; at++)
        {
            double angle = 2 * Math.PI * bin * at / count;

            real += samples[at] * Math.Cos(angle);
            imaginary -= samples[at] * Math.Sin(angle);
        }

        return Math.Sqrt(real * real + imaginary * imaginary) / count;
    }

    /// <summary>A stream a provider can only read forwards, standing in for the factory's prefix.</summary>
    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException("The stream cannot seek.");

        public override long Position
        {
            get => base.Position;
            set => throw new NotSupportedException("The stream cannot seek.");
        }

        public override long Seek(long offset, SeekOrigin loc) =>
            throw new NotSupportedException("The stream cannot seek.");
    }
}
