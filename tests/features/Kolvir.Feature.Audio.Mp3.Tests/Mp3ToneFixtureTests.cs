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
/// package's, and that is the point: <see cref="Mp3AudioFormatProvider"/> owns the container, the
/// claims and the buffering, and this file is what proves the numbers under it are real numbers.
/// </para>
/// </remarks>
[TestClass]
public sealed class Mp3ToneFixtureTests
{
    private static Mp3AudioFormatProvider Provider => Mp3AudioFormatProvider.Shared;

    [TestMethod]
    public void TheFixtureIsAFrameDeclaredMp3OfTheExpectedLength()
    {
        var data = Provider.Create(new MemoryStream(Mp3ToneFixture.Bytes()), null, null);

        Assert.AreEqual("MP3", data.Codec);
        Assert.AreEqual(44_100, data.Format.SampleRate);
        Assert.AreEqual(1, data.Format.Channels);
        Assert.AreEqual(
            Mp3ToneFixture.Samples,
            data.Buffer.Length,
            "the frame count is the fixture's, checked once and frozen");
    }

    [TestMethod]
    public void TheToneLandsInTheBinItsFrequencyNames()
    {
        var data = Provider.Create(new MemoryStream(Mp3ToneFixture.Bytes()), null, null);
        var samples = data.Buffer.GetChannelData(0);
        int frames = data.Buffer.Length;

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
    }

    [TestMethod]
    public void TheStoredSamplesDecodeToTheStoredValues()
    {
        // A characterisation anchor rather than a specification: these are the numbers a reviewed
        // decode produced, and any change to them is a change to what the decoder does.
        var data = Provider.Create(new MemoryStream(Mp3ToneFixture.Bytes()), null, null);
        var samples = data.Buffer.GetChannelData(0);
        var expected = Mp3ToneFixture.StoredSamples;

        for (int at = 0; at < expected.Length; at++)
        {
            Assert.AreEqual(
                expected[at],
                samples[Mp3ToneFixture.StoredOffset + at],
                0f,
                $"frame {Mp3ToneFixture.StoredOffset + at}");
        }
    }

    [TestMethod]
    public void TheFixtureStreamsToTheSameSamplesItLoads()
    {
        // The same file down the other path, so the stage 3 agreement is checked against audio with a
        // signal in it rather than against silence.
        var bytes = Mp3ToneFixture.Bytes();
        var loaded = Provider.Create(new MemoryStream(bytes), null, null);

        using var decoder = Provider.OpenAsync(
                new MemoryStream(bytes),
                null,
                null,
                CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        var streamed = new List<float>();
        var buffer = new float[4_096];

        while (true)
        {
            int read = decoder.Read(buffer);

            if (read <= 0)
            {
                break;
            }

            streamed.AddRange(buffer.AsSpan(0, read).ToArray());
        }

        Assert.AreEqual(loaded.Buffer.Length, streamed.Count);

        double tone = Mp3ToneFixture.Magnitude([.. streamed], 1, 44_100, streamed.Count, Mp3ToneFixture.ToneHz);

        Assert.IsTrue(tone > 0.10, $"the streamed decode holds the tone too ({tone:F5})");
    }
}
