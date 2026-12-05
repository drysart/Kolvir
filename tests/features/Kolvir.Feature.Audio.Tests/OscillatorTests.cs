namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The oscillator: exact where a table can be exact, band-limited where a naive waveform would
/// alias, and scheduled like every other source.
/// </summary>
/// <remarks>
/// Everything here renders offline, quantum by quantum, on the calling thread, so the assertions are
/// about samples and never about time. The spectral checks use the direct transform at the bottom of
/// the file rather than the feature's own FFT, which arrives with the convolver and is internal to it.
/// </remarks>
[TestClass]
public sealed class OscillatorTests
{
    private const int Rate = 8000;

    [TestMethod]
    public async Task ASineAtAQuarterOfTheRateIsExact()
    {
        // 2000 Hz at 8000 Hz is four samples per cycle, so the wave lands on 0, 1, 0, -1 and the
        // table's interpolation never has to guess.
        var samples = await Render(oscillator => oscillator.Frequency.Value = 2000, frames: 8);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.AreEqual(ExpectedSine[i % 4], samples[i], 1e-5, $"sample {i}");
        }
    }

    [TestMethod]
    public async Task AWaveformAboveItsCornerIsBandLimitedInsteadOfAliased()
    {
        // A naive sawtooth at 3000 Hz folds its second harmonic down to 1000 Hz, which is heard as a
        // wrong pitch. Band-limiting leaves the fundamental and nothing below it.
        var samples = await Render(
            oscillator => oscillator.Frequency.Value = 3000,
            frames: 512,
            type: OscillatorType.Sawtooth);

        double fundamental = Magnitude(samples, bin: 192, size: 512);
        double folded = Magnitude(samples, bin: 64, size: 512);

        Assert.IsTrue(fundamental > 0.5, $"the fundamental is there: {fundamental}");
        Assert.IsTrue(folded < fundamental / 50, $"and nothing folded below it: {folded} against {fundamental}");
    }

    [TestMethod]
    public async Task APeriodicWavesHarmonicsMatchItsCoefficients()
    {
        // Two harmonics, one twice the other: the rendered spectrum has to have the same ratio, or
        // the coefficients are not what is being played.
        var real = new float[9];
        var imag = new float[9];
        imag[1] = 0.5f;
        imag[3] = 0.25f;

        var samples = await Render(
            oscillator =>
            {
                oscillator.SetPeriodicWave(new PeriodicWave(oscillator.Context, real, imag, disableNormalization: true));
                oscillator.Frequency.Value = 1000;
            },
            frames: 2048);

        double first = Magnitude(samples, bin: 256, size: 2048);
        double third = Magnitude(samples, bin: 768, size: 2048);

        Assert.AreEqual(2.0, first / third, 0.05, "the first harmonic is twice the third, as the coefficients say");
        Assert.AreEqual(0.5, first, 0.02, "and it is the amplitude the coefficient asked for");
    }

    [TestMethod]
    public async Task AnOscillatorIsSilentUntilItsStartTime()
    {
        var samples = await Render(oscillator => oscillator.Start(0.002), frames: 64);

        // 0.002 s at 8000 Hz is 16 frames of scheduled silence, not 16 frames of a late start. The
        // first sounding frame is the second one, because a sine starts at zero.
        for (int i = 0; i < 16; i++)
        {
            Assert.AreEqual(0f, samples[i], 0f, $"frame {i} is before the start time");
        }

        Assert.IsTrue(samples[17] != 0f, "and the frames after the start time are samples of the wave");
    }

    [TestMethod]
    public async Task StoppingAnOscillatorSilencesItAndRaisesEndedOnce()
    {
        int ended = 0;

        var samples = await Render(
            oscillator =>
            {
                oscillator.Ended += () => ended++;
                oscillator.Start();
                oscillator.Stop(0.002);
            },
            frames: 64);

        for (int i = 16; i < samples.Length; i++)
        {
            Assert.AreEqual(0f, samples[i], 0f, $"frame {i} is after the stop time");
        }

        Assert.AreEqual(1, ended, "the end is reported once");
    }

    [TestMethod]
    public async Task DetuneBendsTheFrequencyByCents()
    {
        // 1200 cents is an octave, so a 1000 Hz sine detuned by 1200 is a 2000 Hz sine - and the
        // phase accumulates the same way, so the samples are the same samples.
        var plain = await Render(oscillator => oscillator.Frequency.Value = 2000, frames: 256);
        var bent = await Render(
            oscillator =>
            {
                oscillator.Frequency.Value = 1000;
                oscillator.Detune.Value = 1200;
            },
            frames: 256);

        for (int i = 0; i < plain.Length; i++)
        {
            Assert.AreEqual(plain[i], bent[i], 1e-4, $"frame {i}");
        }
    }

    [TestMethod]
    public void CustomWithoutAWaveIsRefused()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var oscillator = new OscillatorNode(context);

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => oscillator.Type = OscillatorType.Custom);

        Assert.IsTrue(error.Message.Contains("SetPeriodicWave"), "the message says how to give it one");
    }

    [TestMethod]
    public async Task TheStandardWaveformsHaveTheHarmonicsTheirNamesPromise()
    {
        // A square is odd harmonics at 1/n, a sawtooth every harmonic at 1/n, and a triangle odd
        // harmonics at 1/n squared. The second and third harmonics tell the three apart.
        var square = await Harmonics(OscillatorType.Square);
        var sawtooth = await Harmonics(OscillatorType.Sawtooth);
        var triangle = await Harmonics(OscillatorType.Triangle);

        Assert.IsTrue(square.Second < 0.02, $"a square has no even harmonics: {square.Second}");
        Assert.AreEqual(1.0 / 3, square.Third, 0.05, "and its third is a third of its first");

        Assert.AreEqual(0.5, sawtooth.Second, 0.05, "a sawtooth's second is half its first");
        Assert.AreEqual(1.0 / 3, sawtooth.Third, 0.05);

        Assert.IsTrue(triangle.Second < 0.02, $"a triangle has no even harmonics either: {triangle.Second}");
        Assert.AreEqual(1.0 / 9, triangle.Third, 0.02, "and its third is a ninth of its first");
    }

    private static async Task<(double Second, double Third)> Harmonics(OscillatorType type)
    {
        var samples = await Render(oscillator => oscillator.Frequency.Value = 500, frames: 2048, type: type);

        double first = Magnitude(samples, bin: 128, size: 2048);

        return (
            Magnitude(samples, bin: 256, size: 2048) / first,
            Magnitude(samples, bin: 384, size: 2048) / first);
    }


    private static async Task<float[]> Render(
        Action<OscillatorNode> setup,
        int frames,
        int rate = Rate,
        OscillatorType type = OscillatorType.Sine)
    {
        var context = new OfflineAudioContext(1, frames, rate);
        var oscillator = new OscillatorNode(context) { Type = type };

        oscillator.Connect(context.Destination);
        setup(oscillator);

        if (type != OscillatorType.Custom)
        {
            // A setup that did not start the source starts it now, so a test about the waveform is
            // not also a test about scheduling.
            oscillator.Start();
        }

        using var rendered = await context.StartRenderingAsync();

        return rendered.GetChannelData(0).ToArray();
    }

    /// <summary>The amplitude of one bin of a direct transform, which is the spectrum a listener hears.</summary>
    private static double Magnitude(ReadOnlySpan<float> samples, int bin, int size)
    {
        double real = 0;
        double imaginary = 0;

        for (int n = 0; n < size; n++)
        {
            double angle = 2 * Math.PI * bin * n / size;
            real += samples[n] * Math.Cos(angle);
            imaginary -= samples[n] * Math.Sin(angle);
        }

        return 2 * Math.Sqrt((real * real) + (imaginary * imaginary)) / size;
    }

    private static readonly float[] ExpectedSine = [0f, 1f, 0f, -1f];
}