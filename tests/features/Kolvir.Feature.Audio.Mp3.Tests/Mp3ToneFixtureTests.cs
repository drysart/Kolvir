namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// The committed 440 Hz fixture: a real MP3 whose tone has to come back as a tone, and whose samples
/// are frozen as a characterisation anchor.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the test the silent builder could not write.</b> A frame of zeros round-trips through a
/// decoder that gets the Huffman table, the scalefactor or the side information wrong, because there
/// is nothing there to get wrong. A spectral line does not: it arrives at the right frequency, at the
/// right amplitude and with the right samples, or the decoder is broken.
/// </para>
/// <para>
/// The stored samples were reviewed once and then frozen. They are NLayer's arithmetic, not this
/// package's, and that is the point: <see cref="Mp3AudioFormatProvider"/> owns the container and the
/// claims, and this file is what proves the numbers under it are real numbers.
/// </para>
/// </remarks>
[TestClass]
public sealed class Mp3ToneFixtureTests
{
    private static Mp3AudioFormatProvider Provider => Mp3AudioFormatProvider.Shared;

    [TestMethod]
    public async Task TheFixtureIsAFrameDeclaredMp3OfTheExpectedLength()
    {
        var (decoder, samples) = await Decode();

        Assert.AreEqual("MP3", decoder.Codec);
        Assert.AreEqual(44_100, decoder.Format.SampleRate);
        Assert.AreEqual(1, decoder.Format.Channels);
        Assert.AreEqual(
            Mp3ToneFixture.Samples,
            samples.Length,
            "the frame count is the fixture's, checked once and frozen");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task TheToneLandsInTheBinItsFrequencyNames()
    {
        var (decoder, samples) = await Decode();
        int frames = samples.Length;

        double tone = Mp3ToneFixture.Magnitude(samples, 1, 44_100, frames, Mp3ToneFixture.ToneHz);
        double neighbour = Mp3ToneFixture.Magnitude(samples, 1, 44_100, frames, Mp3ToneFixture.NeighbourHz);

        // A clean line at 440 leaves almost nothing at 500: the encoder's own noise floor decides the
        // exact ratio, so the assertion names a margin well under what the fixture actually measures
        // and well over what a broken decode would leave.
        Assert.IsTrue(
            tone > 0.10,
            $"the {Mp3ToneFixture.ToneHz} Hz bin holds the tone ({tone:F5})");

        Assert.IsTrue(
            tone > 20 * neighbour,
            $"the {Mp3ToneFixture.ToneHz} Hz bin ({tone:F5}) is far above {Mp3ToneFixture.NeighbourHz} Hz ({neighbour:F5})");

        // The peak of a scan has to be the 440 bin, not merely loud nearby: a decoder that shifted the
        // spectrum by a band would pass the first two checks and fail this one.
        int window = Math.Min(22_050, frames);
        double best = 0;
        int peak = 0;

        for (double frequency = 400; frequency <= 480; frequency++)
        {
            double value = Mp3ToneFixture.Magnitude(samples, 1, 44_100, window, frequency);

            if (value > best)
            {
                best = value;
                peak = (int)frequency;
            }
        }

        Assert.AreEqual(440, peak, "the loudest frequency between 400 and 480 Hz is the tone");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task TheStoredSamplesDecodeToTheStoredValues()
    {
        // A characterisation anchor rather than a specification: these are the numbers a reviewed
        // decode produced, and any change to them is a change to what the decoder does.
        var (decoder, samples) = await Decode();
        var expected = Mp3ToneFixture.StoredSamples;

        for (int at = 0; at < expected.Length; at++)
        {
            Assert.AreEqual(
                expected[at],
                samples[Mp3ToneFixture.StoredOffset + at],
                0f,
                $"frame {Mp3ToneFixture.StoredOffset + at}");
        }

        decoder.Dispose();
    }

    [TestMethod]
    public async Task TheFixtureStreamsWithTheToneIntact()
    {
        // The stream path, checked against audio with a signal in it rather than against silence.
        var (decoder, samples) = await Decode();

        double tone = Mp3ToneFixture.Magnitude(samples, 1, 44_100, samples.Length, Mp3ToneFixture.ToneHz);

        Assert.IsTrue(tone > 0.10, $"the streamed decode holds the tone too ({tone:F5})");

        decoder.Dispose();
    }

    private static async Task<(IAudioStreamDecoder Decoder, float[] Samples)> Decode()
    {
        var decoder = await Provider.OpenAsync(
            new MemoryStream(Mp3ToneFixture.Bytes()), null, null, CancellationToken.None);

        var all = new List<float>();
        var buffer = new float[4_096];

        while (true)
        {
            int read = decoder.Read(buffer);

            if (read <= 0)
            {
                return (decoder, [.. all]);
            }

            all.AddRange(buffer.AsSpan(0, read).ToArray());
        }
    }
}
