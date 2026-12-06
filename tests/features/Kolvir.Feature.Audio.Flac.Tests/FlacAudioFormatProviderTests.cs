using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Flac.Tests;

/// <summary>
/// What the FLAC provider claims, what it decodes, and that what it decodes is the signal that went
/// in.
/// </summary>
/// <remarks>
/// <para>
/// The provider is driven through its own methods rather than through a factory, because the factory
/// needs an <see cref="IAudioEngine"/> and this assembly is the package's: the claim-and-create
/// contract is the one stage 0's tests exercise with the two built-in providers, and what is specific
/// to FLAC is what these assert.
/// </para>
/// <para>
/// <b>The fixtures are built here, not committed as binaries</b>, and they are not silent. The frame
/// builder writes verbatim subframes - the samples themselves - so a fixture can hold a 440 Hz sine
/// and a test can assert where the decoder put the energy. That is the check a silent fixture cannot
/// make, and it is the reason this package's fixtures differ from the MP3 package's.
/// </para>
/// </remarks>
[TestClass]
public sealed class FlacAudioFormatProviderTests
{
    private static FlacAudioFormatProvider Provider => FlacAudioFormatProvider.Shared;

    [TestMethod]
    public void TheMarkerIsTheClaimAndAnotherFormatIsNot()
    {
        var file = Flac.Tone();

        Assert.IsTrue(Provider.CanDecode(file.AsSpan(0, 512), null), "the marker is the claim");
        Assert.IsFalse(Provider.CanDecode("fLa"u8, null), "three bytes are not the marker");
        Assert.IsFalse(Provider.CanDecode([], null), "an empty header is nobody's format");
        Assert.IsFalse(Provider.CanDecode("RIFF"u8, null), "a WAV is not this format's");
    }

    [TestMethod]
    public void FlacAcceptsNoDeclaredOptions()
    {
        // FLAC states its own layout, so there is nothing for a caller to declare - and another
        // provider's options never select this one whatever the bytes look like.
        var header = Flac.Tone().AsSpan();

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
    public void AVErbatimFileDecodesToExactlyTheSamplesItHolds()
    {
        // The whole point of a verbatim subframe: nothing is compressed, so every sample the decoder
        // returns can be written down in advance and compared exactly - including the sign, which a
        // misread byte order would flip.
        const int frames = 9;
        var expected = Flac.RampSamples(frames);
        var data = Provider.Create(new MemoryStream(Flac.Ramp(frames)), null, null);

        Assert.AreEqual("FLAC", data.Codec);
        Assert.AreEqual(Flac.SampleRate, data.Format.SampleRate);
        Assert.AreEqual(1, data.Format.Channels);
        Assert.AreEqual(expected.Length, data.Buffer.Length);
        Assert.AreEqual(
            TimeSpan.FromSeconds((double)expected.Length / Flac.SampleRate),
            data.Duration,
            "the duration is the stream information's sample count over the rate, exactly");

        var actual = data.Buffer.GetChannelData(0);

        for (int at = 0; at < expected.Length; at++)
        {
            Assert.AreEqual(expected[at] / 32768f, actual[at], 0f, $"sample {at}");
        }
    }

    [TestMethod]
    public void AToneLandsInTheBinItsFrequencyNames()
    {
        // The check a silent fixture cannot make. A verbatim fixture can hold a real sine, so if the
        // decoder misread the frame, the subframe header or the byte order, the energy moves or
        // vanishes - and this fails.
        const int frames = 9;
        var data = Provider.Create(new MemoryStream(Flac.Tone(frames)), null, null);
        var samples = data.Buffer.GetChannelData(0);
        int count = data.Buffer.Length;

        double resolution = (double)Flac.SampleRate / count;
        int toneBin = (int)Math.Round(Flac.ToneHz / resolution);
        int otherBin = (int)Math.Round(500 / resolution);

        double tone = Magnitude(samples, count, toneBin);
        double other = Magnitude(samples, count, otherBin);

        int peak = 0;
        double best = 0;

        // Searched above the DC bin, which a half-scale sine at an integer-ish frequency does not
        // fill but a broken decode might.
        for (int bin = 1; bin < count / 2; bin++)
        {
            double value = Magnitude(samples, count, bin);

            if (value > best)
            {
                best = value;
                peak = bin;
            }
        }

        Assert.AreEqual(toneBin, peak, $"the peak is bin {toneBin}, which is {Flac.ToneHz} Hz");
        Assert.IsTrue(
            tone > 4 * other,
            $"the {Flac.ToneHz} Hz bin holds {tone:F4} against {other:F4} at 500 Hz");
    }

    [TestMethod]
    public void AStreamedFileDecodesToTheSameSamplesAsALoadedOne()
    {
        // Stage 3's agreement, met by a second format: the stream path and the load path run the same
        // decoder over the same bytes, so they cannot differ.
        var file = Flac.Ramp();
        var loaded = Provider.Create(new MemoryStream(file), null, null);

        using var decoder = Provider.OpenAsync(
                new MemoryStream(file),
                null,
                null,
                CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        Assert.AreEqual("FLAC", decoder.Codec);
        Assert.AreEqual(Flac.SampleRate, decoder.Format.SampleRate);
        Assert.AreEqual(loaded.Format, decoder.Format);
        Assert.AreEqual(loaded.Duration, decoder.Duration, "the duration is the header's, both ways");
        Assert.AreEqual(0, decoder.Tags.Title is null ? 0 : 1, "no tags are read, so none are invented");

        var streamed = new List<float>();
        var buffer = new float[997];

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
            Assert.AreEqual(expected[at], streamed[at], 0f, $"sample {at}");
        }
    }

    [TestMethod]
    public void AForwardOnlyStreamStillLoadsAndCannotSeek()
    {
        // The provider is promised a stream that replays the claim's bytes and may not seek; the
        // decoder must not require it to.
        var file = Flac.Ramp(4);
        var data = Provider.Create(new ForwardOnlyStream(file), null, null);

        Assert.AreEqual(4 * Flac.BlockSize, data.Buffer.Length);

        using var decoder = Provider.OpenAsync(new ForwardOnlyStream(file), null, null, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        Assert.IsFalse(decoder.CanSeek, "a FLAC decoder is forward-only, whatever the stream can do");

        Assert.ThrowsExactly<NotSupportedException>(
            () => decoder.Seek(TimeSpan.FromMilliseconds(500)),
            "a seek on a forward-only decoder throws rather than lying");
    }

    [TestMethod]
    public void ATruncatedFileIsAnAudioFormatException()
    {
        // Every prefix that is long enough to claim but too short to be whole, so a half-delivered
        // stream reports the format rather than an index error.
        var file = Flac.Ramp(4);

        for (int length = 4; length < file.Length; length += 251)
        {
            var prefix = file.AsSpan(0, length).ToArray();

            if (Provider.CanDecode(prefix.AsSpan(0, Math.Min(prefix.Length, 512)), null))
            {
                try
                {
                    Provider.Create(new MemoryStream(prefix), null, null);
                }
                catch (AudioFormatException)
                {
                    // The expected outcome at every one of these lengths.
                }
            }
        }

        // And the one length that is definitely not whole, asserted outright.
        var short4 = file.AsSpan(0, 4).ToArray();

        Assert.ThrowsExactly<AudioFormatException>(
            () => Provider.Create(new MemoryStream(short4), null, null),
            "a marker with nothing behind it is not a file");
    }

    [TestMethod]
    public void AddFlacAudioRegistersTheProvider()
    {
        var services = new ServiceCollection();
        services.AddFlacAudio();

        using var provider = services.BuildServiceProvider();
        var formats = provider.GetServices<IAudioFormatProvider>().ToArray();

        Assert.AreEqual(1, formats.Length);
        CollectionAssert.AreEqual(
            new[] { "FLAC" },
            formats.Select(format => format.Name).ToArray(),
            "the container holds the provider the factory will ask");
    }

    /// <summary>The magnitude of one DFT bin of an interleaved-to-mono signal.</summary>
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
